using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using Pitwall.Sdk.Native;

namespace Pitwall.Sdk;

/// <summary>
/// Custom managed reader for iRacing's shared-memory telemetry protocol.
/// Opens the memory map directly using .NET; no third-party iRacing SDK wrapper is used.
/// </summary>
public sealed class IrsdkClient : IIrsdkClient
{
    private readonly object _gate = new();
    private readonly Func<IIrsdkMemory?>? _openMemory;
    private readonly Func<int, bool>? _waitForData;
    private MemoryMappedFile? _mmf;
    private IIrsdkMemory? _view;
    private EventWaitHandle? _dataValidEvent;
    private IrsdkHeader _header;
    private Dictionary<string, VarEntry> _vars = new(StringComparer.Ordinal);
    private string _lastSessionInfoYaml = "";
    private int _lastSessionInfoUpdate = -1;
    private int _varTableUpdate = -1;
    private int _varTableOffset = -1;
    private byte[] _snapshot = Array.Empty<byte>();
    private byte[] _scratch = Array.Empty<byte>();
    private bool _connected;

    public IrsdkClient() { }

    // Isolated protocol tests can provide memory without opening the simulator's map.
    internal IrsdkClient(Func<IIrsdkMemory?> openMemory, Func<int, bool>? waitForData = null)
    {
        _openMemory = openMemory;
        _waitForData = waitForData;
    }

    public bool IsConnected { get { lock (_gate) return _connected; } }
    public int TickRate { get { lock (_gate) return _header.TickRate; } }
    public int TickCount { get; private set; } = -1;
    public string SessionInfoYaml { get { lock (_gate) return _lastSessionInfoYaml; } }

    public readonly struct VarEntry
    {
        public readonly IrsdkVarType Type;
        public readonly int Offset;
        public readonly int Count;
        public readonly string Name;

        public VarEntry(IrsdkVarType type, int offset, int count, string name)
        {
            Type = type; Offset = offset; Count = count; Name = name;
        }
    }

    public bool TryConnect()
    {
        lock (_gate)
        {
            if (_connected)
            {
                if (IsSimActive()) return true;
                Disconnect();
                return false;
            }
            Disconnect();
            try
            {
                if (_openMemory is not null)
                    _view = _openMemory();
                else
                {
                    _mmf = MemoryMappedFile.OpenExisting(IrsdkConstants.MemMapFileName, MemoryMappedFileRights.Read);
                    _view = new MappedIrsdkMemory(_mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read));
                    EventWaitHandle.TryOpenExisting(IrsdkConstants.DataValidEventName, out _dataValidEvent);
                }
                if (_view is null) return false;
                _view.Read(0, out _header);
                if ((_header.Status & 1) == 0 || !ValidHeader(_header))
                {
                    Disconnect();
                    return false;
                }
                _vars = ReadVarTable(_header);
                _varTableOffset = _header.VarHeaderOffset;
                _varTableUpdate = _header.SessionInfoUpdate;
                _connected = true;
                return true;
            }
            catch
            {
                Disconnect();
                return false;
            }
        }
    }

    public bool IsSimActive()
    {
        lock (_gate)
        {
            if (_view is null) return false;
            try
            {
                _view.Read(0, out IrsdkHeader header);
                return (header.Status & 1) != 0;
            }
            catch { return false; }
        }
    }

    public void Disconnect()
    {
        lock (_gate)
        {
            _view?.Dispose();
            _mmf?.Dispose();
            _dataValidEvent?.Dispose();
            _view = null;
            _mmf = null;
            _dataValidEvent = null;
            _vars.Clear();
            _header = default;
            _snapshot = Array.Empty<byte>();
            _scratch = Array.Empty<byte>();
            _lastSessionInfoYaml = "";
            _lastSessionInfoUpdate = -1;
            _varTableUpdate = -1;
            _varTableOffset = -1;
            TickCount = -1;
            _connected = false;
        }
    }

    /// <summary>
    /// Accepts a complete frame into a local snapshot. Getters keep reading that frame until
    /// the next successful call, even while the simulator reuses its ring-buffer slots.
    /// </summary>
    public bool WaitForData(int timeoutMs = 32)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        lock (_gate)
        {
            if (!_connected || _view is null) return false;
            try
            {
                if (_waitForData is not null)
                {
                    if (!_waitForData(timeoutMs)) return false;
                }
                else if (_dataValidEvent is not null)
                {
                    if (!_dataValidEvent.WaitOne(timeoutMs)) return false;
                }
                else if (timeoutMs > 0) Thread.Sleep(Math.Min(timeoutMs, Math.Max(1, 500 / Math.Max(1, _header.TickRate))));

                for (var attempt = 0; attempt < 3; attempt++)
                {
                    _view.Read(0, out IrsdkHeader header);
                    if ((header.Status & 1) == 0 || !ValidHeader(header)) return false;
                    var vars = _vars;
                    if (header.NumVars != vars.Count || header.VarHeaderOffset != _varTableOffset
                        || header.SessionInfoUpdate != _varTableUpdate)
                        vars = ReadVarTable(header);

                    var (latest, index) = SelectLatestBuffer(header);
                    if (latest.TickCount == TickCount) return false;
                    if (!InBounds(latest.BufOffset, header.BufLen)) return false;
                    var tickOffset = 48L + index * 16L;
                    _view.Read(tickOffset, out int before);
                    if (before != latest.TickCount) continue;
                    if (_scratch.Length != header.BufLen) _scratch = new byte[header.BufLen];
                    if (_view.ReadArray(latest.BufOffset, _scratch, 0, _scratch.Length) != _scratch.Length) continue;
                    _view.Read(tickOffset, out int after);
                    _view.Read(0, out IrsdkHeader afterHeader);
                    if (before != after || (afterHeader.Status & 1) == 0
                        || afterHeader.BufLen != header.BufLen || afterHeader.NumVars != header.NumVars
                        || afterHeader.NumBuf != header.NumBuf
                        || BufferAt(afterHeader, index).BufOffset != latest.BufOffset
                        || afterHeader.VarHeaderOffset != header.VarHeaderOffset
                        || afterHeader.SessionInfoUpdate != header.SessionInfoUpdate)
                        continue;

                    if (header.SessionInfoUpdate != _lastSessionInfoUpdate && !LoadSessionInfo(header)) continue;
                    (_snapshot, _scratch) = (_scratch, _snapshot);
                    _vars = vars;
                    _varTableOffset = header.VarHeaderOffset;
                    _varTableUpdate = header.SessionInfoUpdate;
                    TickCount = latest.TickCount;
                    _header = header;
                    return true;
                }
                return false;
            }
            catch
            {
                Disconnect();
                return false;
            }
        }
    }

    private bool InBounds(long offset, long length) =>
        _view is not null && offset >= 0 && length >= 0 && offset <= _view.Capacity - length;

    private bool ValidHeader(IrsdkHeader header) =>
        header.NumBuf is > 0 and <= IrsdkConstants.MaxBufs && header.BufLen > 0
        && header.BufLen <= _view!.Capacity && header.NumVars >= 0
        && InBounds(header.VarHeaderOffset, (long)header.NumVars * Marshal.SizeOf<IrsdkVarHeader>());

    private static (IrsdkVarBuf Buffer, int Index) SelectLatestBuffer(IrsdkHeader header)
    {
        var best = header.VarBuf0;
        var index = 0;
        for (var i = 1; i < header.NumBuf; i++)
        {
            var candidate = BufferAt(header, i);
            if (candidate.TickCount > best.TickCount) { best = candidate; index = i; }
        }
        return (best, index);
    }

    private static IrsdkVarBuf BufferAt(IrsdkHeader header, int index) =>
        index switch { 0 => header.VarBuf0, 1 => header.VarBuf1, 2 => header.VarBuf2, _ => header.VarBuf3 };

    private unsafe Dictionary<string, VarEntry> ReadVarTable(IrsdkHeader header)
    {
        var vars = new Dictionary<string, VarEntry>(header.NumVars, StringComparer.Ordinal);
        var size = Marshal.SizeOf<IrsdkVarHeader>();
        for (var i = 0; i < header.NumVars; i++)
        {
            _view!.Read(header.VarHeaderOffset + (long)i * size, out IrsdkVarHeader vh);
            var nameBytes = new byte[IrsdkConstants.MaxString];
            for (var j = 0; j < nameBytes.Length; j++) nameBytes[j] = vh.Name[j];
            var len = Array.IndexOf(nameBytes, (byte)0);
            var name = Encoding.ASCII.GetString(nameBytes, 0, len < 0 ? nameBytes.Length : len);
            vars[name] = new VarEntry(vh.Type, vh.Offset, vh.Count, name);
        }
        return vars;
    }

    private bool LoadSessionInfo(IrsdkHeader header)
    {
        if (header.SessionInfoLen <= 0)
        {
            _lastSessionInfoYaml = "";
            _lastSessionInfoUpdate = -1;
            return false;
        }
        if (!InBounds(header.SessionInfoOffset, header.SessionInfoLen)) return false;
        var bytes = new byte[header.SessionInfoLen];
        if (_view!.ReadArray(header.SessionInfoOffset, bytes, 0, bytes.Length) != bytes.Length) return false;
        _view.Read(0, out IrsdkHeader after);
        if (after.SessionInfoUpdate != header.SessionInfoUpdate || after.SessionInfoOffset != header.SessionInfoOffset
            || after.SessionInfoLen != header.SessionInfoLen) return false;
        var nul = Array.IndexOf(bytes, (byte)0);
        _lastSessionInfoYaml = Encoding.Latin1.GetString(bytes, 0, nul < 0 ? bytes.Length : nul);
        _lastSessionInfoUpdate = header.SessionInfoUpdate;
        return true;
    }

    public bool TryGetVar(string name, out VarEntry entry)
    {
        lock (_gate) return _vars.TryGetValue(name, out entry);
    }

    private bool TrySlice(string name, IrsdkVarType type, int size, out VarEntry entry) =>
        _vars.TryGetValue(name, out entry) && entry.Type == type && entry.Count > 0
        && entry.Offset >= 0 && entry.Offset <= _snapshot.Length - size;

    public float GetFloat(string name)
    {
        lock (_gate) return TrySlice(name, IrsdkVarType.Float, sizeof(float), out var v)
            ? MemoryMarshal.Read<float>(_snapshot.AsSpan(v.Offset)) : 0f;
    }
    public double GetDouble(string name)
    {
        lock (_gate) return TrySlice(name, IrsdkVarType.Double, sizeof(double), out var v)
            ? MemoryMarshal.Read<double>(_snapshot.AsSpan(v.Offset)) : 0.0;
    }
    public int GetInt(string name)
    {
        lock (_gate) return TrySlice(name, IrsdkVarType.Int, sizeof(int), out var v)
            ? MemoryMarshal.Read<int>(_snapshot.AsSpan(v.Offset)) : 0;
    }
    public bool GetBool(string name)
    {
        lock (_gate) return TrySlice(name, IrsdkVarType.Bool, 1, out var v) && _snapshot[v.Offset] != 0;
    }
    public float[] GetFloatArray(string name)
    {
        lock (_gate)
        {
            if (!TrySlice(name, IrsdkVarType.Float, sizeof(float), out var v)
                || (long)v.Count * sizeof(float) > _snapshot.Length - v.Offset) return Array.Empty<float>();
            return MemoryMarshal.Cast<byte, float>(_snapshot.AsSpan(v.Offset, v.Count * sizeof(float))).ToArray();
        }
    }

    public void Dispose() => Disconnect();
}

using System.Security.Cryptography;
using System.Text;
using Pitwall.Core.Capture;
using Pitwall.Core.Models;
using Pitwall.Sdk;
using Pitwall.Sdk.Native;
using Pitwall.Storage;

namespace Pitwall.Telemetry;

/// <summary>Streaming reader for finalized, little-endian iRacing disk telemetry.</summary>
public sealed class IbtRecording : IDisposable
{
    private readonly FileStream _file;
    private readonly Dictionary<string, (IrsdkVarType Type, int Offset)> _fields = new();
    private readonly byte[] _row;
    private readonly int _start;
    private readonly SessionInfoParser.Info _info;
    public string Fingerprint { get; }
    public int Frames { get; }
    public int Rate { get; }
    public DateTime RecordedUtc { get; }
    public string Preview => $"{_info.TrackName} · {_info.TrackConfig}\n{_info.CarScreenName} · {_info.DriverName}\n{RecordedUtc.ToLocalTime():g} · {Frames:N0} frames at {Rate} Hz\n\nCompleted laps will be imported into a separate session. In-progress laps are omitted.";

    public IbtRecording(string path)
    {
        _file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        try
        {
            byte[] h = new byte[144];
            _file.ReadExactly(h);
            int Read(int i) => BitConverter.ToInt32(h, i);
            int length = Read(36), count = Read(24), table = Read(28), yaml = Read(20), size = Read(16);
            _start = Read(52);
            Rate = Read(8);
            Frames = Read(140);
            if (Read(0) is < 1 or > 3 || Rate is < 1 or > 1000 || count is < 1 or > 4096 ||
                length is < 16 or > 1048576 || table < 144 || size is < 1 or > 8388608 ||
                yaml < 144 || (long)table + 144L * count > _start || (long)yaml + size > _start ||
                (table < (long)yaml + size && yaml < table + 144L * count) ||
                Frames < 1 || _start + (long)Frames * length > _file.Length)
                throw new InvalidDataException("Incomplete or unsupported IBT. Close the recording before importing.");
            RecordedUtc = DateTimeOffset.FromUnixTimeSeconds(BitConverter.ToInt64(h, 112)).UtcDateTime;
            _row = new byte[length];
            _file.Position = yaml;
            var text = new byte[size];
            _file.ReadExactly(text);
            _info = SessionInfoParser.Parse(Encoding.Latin1.GetString(text).Split('\0', 2)[0]);
            if (string.IsNullOrWhiteSpace(_info.TrackName)) throw new InvalidDataException("Missing track information.");
            _file.Position = table;
            for (int i = 0; i < count; i++)
            {
                _file.ReadExactly(h);
                int offset = Read(4), elements = Read(8);
                var type = (IrsdkVarType)Read(0);
                int width = type switch { IrsdkVarType.Char or IrsdkVarType.Bool => 1, IrsdkVarType.Double => 8, _ => 4 };
                if (offset < 0 || elements < 1 || offset + (long)width * elements > length)
                    throw new InvalidDataException("Invalid channel dimensions.");
                string name = Encoding.ASCII.GetString(h, 16, 32).Split('\0', 2)[0];
                if (elements == 1) _fields[name] = (type, offset);
            }
            foreach (var (name, type) in new[] { ("SessionTime",IrsdkVarType.Double), ("Lap",IrsdkVarType.Int),
                     ("LapDistPct",IrsdkVarType.Float), ("Speed",IrsdkVarType.Float) })
                if (!_fields.TryGetValue(name, out var field) || field.Type != type)
                    throw new InvalidDataException($"Missing required channel {name}.");
            _file.Position = 0;
            Fingerprint = Convert.ToHexString(SHA256.HashData(_file));
        }
        catch { _file.Dispose(); throw; }
    }

    private int Int(string key, int fallback = 0) =>
        _fields.TryGetValue(key, out var f) && f.Type == IrsdkVarType.Int ? BitConverter.ToInt32(_row, f.Offset) : fallback;
    private float? Optional(string key)
    {
        if (!_fields.TryGetValue(key, out var f) || f.Type != IrsdkVarType.Float) return null;
        var v = BitConverter.ToSingle(_row, f.Offset);
        return float.IsFinite(v) ? v : null;
    }
    private double Coordinate(string key)
    {
        if (!_fields.TryGetValue(key, out var f)) return 0;
        double v = f.Type == IrsdkVarType.Double ? BitConverter.ToDouble(_row, f.Offset) : F(key);
        return double.IsFinite(v) && Math.Abs(v) <= (key == "Lat" ? 90 : 180) ? v : 0;
    }
    private float F(string key) => Optional(key) ?? 0;

    public IEnumerable<CompletedLap> ReadLaps()
    {
        _file.Position = _start;
        var tracker = new LapTracker { SectorStarts = _info.SectorStartPcts };
        int? session = null;
        double previous = -1;
        for (int i = 0; i < Frames; i++)
        {
            _file.ReadExactly(_row);
            double t = BitConverter.ToDouble(_row, _fields["SessionTime"].Offset);
            if (!double.IsFinite(t) || Optional("LapDistPct") is not float pct || Optional("Speed") is not float speed)
                throw new InvalidDataException($"Invalid recording at frame {i}.");
            if (session != Int("SessionNum") || t < previous)
            {
                if (tracker.Flush() is { } end) yield return end;
                session = Int("SessionNum");
            }
            previous = t;
            bool pit = _fields.TryGetValue("OnPitRoad", out var p) && p.Type == IrsdkVarType.Bool && _row[p.Offset] != 0;
            var s = new TelemetrySample(t, F("LapCurrentLapTime"), pct, Coordinate("Lat"), Coordinate("Lon"), F("Alt"), speed, F("Throttle"), F("Brake"),
                F("Clutch"), F("SteeringWheelAngle"), Int("Gear"), F("RPM"), F("YawRate"), F("LatAccel"), F("LongAccel"),
                (byte)Int("PlayerTrackSurface", 3), pit ? SampleFlags.OnPitRoad : SampleFlags.None);
            var tick = new LapTick(s, Int("Lap"), Optional("LapLastLapTime") ?? -1, Int("PlayerCarMyIncidentCount"),
                Optional("FuelLevel"), Optional("TrackTempCrew") ?? Optional("TrackTemp"), Optional("AirTemp"));
            if (tracker.Process(tick) is { } lap) yield return lap;
        }
        if (tracker.Flush() is { } final) yield return final;
    }

    public bool AlreadyImported(PitwallDataRoot root)
    {
        using var db = root.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM imports WHERE hash=$h";
        cmd.Parameters.AddWithValue("$h", Fingerprint);
        return cmd.ExecuteScalar() != null;
    }

    public Session Import(PitwallDataRoot root)
    {
        if (AlreadyImported(root)) throw new InvalidDataException("This recording was already imported.");
        var session = new Session
        {
            TrackName = _info.TrackName,
            TrackConfig = _info.TrackConfig,
            TrackLengthMeters = _info.TrackLengthKm * 1000,
            CarName = _info.CarScreenName,
            CarPath = _info.CarPath,
            DriverName = _info.DriverName,
            DriverIRating = _info.DriverIRating,
            Type = SessionType.Imported,
            StartedUtc = RecordedUtc,
            EndedUtc = RecordedUtc.AddSeconds((double)Frames / Rate),
            Notes = "Offline IBT recording"
        };
        bool unknown = !_fields.TryGetValue("PlayerTrackSurface", out var surface) || surface.Type != IrsdkVarType.Int ||
            !_fields.TryGetValue("PlayerCarMyIncidentCount", out var incidents) || incidents.Type != IrsdkVarType.Int;
        var rows = new List<Lap>();
        try
        {
            foreach (var completed in ReadLaps())
            {
                var warning = completed.Validity == LapValidity.Valid ?
                    LapQuality.Check(completed.Samples, completed.LapTimeSeconds, completed.SectorTimes, true) : null;
                var row = TelemetryCaptureService.PrepareLap(session, completed);
                row.CapturedUtc = RecordedUtc;
                row.Details = completed.Details with { Source = TimingSource.Imported, Warning = warning };
                if (row.Validity == LapValidity.Valid && (unknown || warning != null)) row.Validity = LapValidity.Invalid;
                rows.Add(row);
                Storage.Blobs.LapBlobCodec.WriteAsync(root.ResolveBlobPath(row.BlobPath), completed.Samples).GetAwaiter().GetResult();
            }
            if (rows.Count == 0) throw new InvalidDataException("No completed laps in this recording.");
            root.InsertRecording(session, rows, Fingerprint);
            return session;
        }
        catch { foreach (var row in rows) root.DeleteBlob(row.BlobPath); throw; }
    }

    public void Dispose() => _file.Dispose();
}

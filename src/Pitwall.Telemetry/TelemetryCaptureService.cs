using Pitwall.Core.Capture;
using Pitwall.Core.Models;
using Pitwall.Sdk;
using Pitwall.Sdk.Native;
using Pitwall.Storage;
using Pitwall.Storage.Blobs;

namespace Pitwall.Telemetry;

public sealed class TelemetryCaptureService : IDisposable, IAsyncDisposable
{
    private readonly IIrsdkClient _client;
    private readonly Func<Session, long> _insertSession;
    private readonly Action<long, DateTime> _updateEndTime;
    private readonly Func<Session, CompletedLap, Lap> _saveLap;
    private readonly LapTracker _tracker = new();
    private readonly object _lifecycleGate = new();
    private readonly object _clientGate = new();
    private readonly object _pendingGate = new();
    private readonly int _pollIntervalMs;
    private const int MaxPendingLapSaves = 3;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(Session Session, CompletedLap Lap)> _pendingSaves = new();
    private int _pendingLapCount;
    private long[] _pendingSessionIds = Array.Empty<long>();
    private string? _storageError;
    private DateTime _nextSaveRetryUtc;
    private Exception? _lastSaveFailure;
    private volatile bool _storagePaused;
    private Task _writer = Task.CompletedTask;
    private int _writerThreadId;
    private int _rateCount;
    private readonly System.Diagnostics.Stopwatch _rateClock = new();
    public bool StoragePaused => _storagePaused;
    public int FramesPerSecond { get; private set; }
    public int? SkippedTicks => _tracker.MissedTicks;
    public double MaxGap => _tracker.LongestGap;
    public float? Fuel { get; private set; }
    public float? TrackTemp { get; private set; }
    public string? MissingChannels { get; private set; }

    private float Finite(string key)
    {
        var value = _client.GetFloat(key);
        return float.IsFinite(value) ? value : 0;
    }

    private float? Optional(string key) =>
        _client.TryGetVar(key, out var v) && v.Type == IrsdkVarType.Float && v.Count > 0 &&
        _client.GetFloat(key) is var value && float.IsFinite(value) ? value : null;
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private Task? _stopAllTask;
    private bool _stoppingAll;
    private bool _disposed;
    private bool _clientDisposed;
    private bool _connected;
    private int _workerThreadId;
    private int _displayUnits = -1;
    private Session? _currentSession;
    private int _currentSessionNum = -1;
    private double? _lastSessionTime;
    private SessionInfoParser.Info? _currentInfo;
    private string? _parsedYaml;
    private Timer? _connectionPoller;

    public event EventHandler<CaptureStateEventArgs>? StateChanged;
    public event EventHandler<ConnectionStateEventArgs>? ConnectionChanged;
    public event EventHandler<DisplayUnitsChangedEventArgs>? DisplayUnitsChanged;
    public event EventHandler<LapCompletedEventArgs>? LapCompleted;
    public event EventHandler<LiveSampleEventArgs>? LiveSample;
    /// <summary>Raised on the capture worker after a session row has been inserted successfully.</summary>
    public event EventHandler<SessionEventArgs>? SessionStarted;

    public bool IsRunning { get { lock (_lifecycleGate) return _worker is { IsCompleted: false }; } }
    public bool IsConnectionPolling { get { lock (_lifecycleGate) return _connectionPoller is not null && !_stoppingAll && !_disposed; } }
    public bool IsStopping { get { lock (_lifecycleGate) return _stoppingAll || (_cts?.IsCancellationRequested == true && _worker is { IsCompleted: false }); } }
    public bool IsDisposed { get { lock (_lifecycleGate) return _disposed; } }
    public int PendingLapCount => Volatile.Read(ref _pendingLapCount);
    public string? StorageError => Volatile.Read(ref _storageError);
    public bool HasPendingLapsForSession(long sessionId) =>
        Array.IndexOf(Volatile.Read(ref _pendingSessionIds), sessionId) >= 0;
    public bool IsConnected => Volatile.Read(ref _connected);
    public Session? CurrentSession => Volatile.Read(ref _currentSession);
    /// <summary>0 = imperial, 1 = metric, null until an accepted telemetry frame supplies DisplayUnits.</summary>
    public int? DisplayUnits
    {
        get { var value = Volatile.Read(ref _displayUnits); return value >= 0 ? value : null; }
    }

    public TelemetryCaptureService(PitwallDataRoot dataRoot, SessionRepository sessions, LapRepository laps)
        : this(new IrsdkClient(), sessions.Insert, sessions.UpdateEndTime,
            (session, completed) => SaveLap(dataRoot, laps, session, completed)) { }

    internal TelemetryCaptureService(IIrsdkClient client, Func<Session, long> insertSession,
        Action<long, DateTime> updateEndTime, Func<Session, CompletedLap, Lap> saveLap,
        int pollIntervalMs = 1500)
    {
        _client = client;
        _insertSession = insertSession;
        _updateEndTime = updateEndTime;
        _saveLap = saveLap;
        _pollIntervalMs = pollIntervalMs;
    }

    public void StartConnectionPolling()
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _stoppingAll) return;
            _connectionPoller ??= new Timer(PollConnection, null, 0, _pollIntervalMs);
        }
    }

    private void PollConnection(object? state)
    {
        lock (_clientGate)
        {
            lock (_lifecycleGate)
                if (_disposed || _stoppingAll || _worker is { IsCompleted: false }) return;
            try
            {
                if (_client.IsConnected && !_client.IsSimActive())
                {
                    _client.Disconnect();
                    ResetConnectionMetadata();
                }
                if (!_client.IsConnected) _client.TryConnect();
                // Continue reading while capture is off, so changes in the simulator's units propagate.
                if (_client.IsConnected && _client.WaitForData(100)) ReadDisplayUnits();
                if (!_client.IsConnected) ResetConnectionMetadata();
                PublishConnectionState();
            }
            catch (Exception ex)
            {
                _client.Disconnect();
                ResetConnectionMetadata();
                PublishConnectionState();
                RaiseState($"Connection error: {ex.Message}");
            }
        }
    }

    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _stoppingAll || _worker is { IsCompleted: false }) return;
            CreateWorker(alreadyCancelled: false);
        }
    }

    // Called under the lifecycle lock. Retry-only workers own the same pending-save queue.
    private void CreateWorker(bool alreadyCancelled)
    {
        _cts?.Dispose();
        var source = new CancellationTokenSource();
        if (alreadyCancelled) source.Cancel();
        _cts = source;
        _worker = Task.Factory.StartNew(() => RunWorker(source.Token), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Cancel capture and asynchronously await the owning worker's final session flush.</summary>
    public async Task StopAsync()
    {
        Task? worker;
        lock (_lifecycleGate)
        {
            if (_worker is not { IsCompleted: false } && PendingLapCount > 0)
                CreateWorker(alreadyCancelled: true);
            worker = _worker;
            _cts?.Cancel();
        }
        if (worker is null) return;
        try { await worker.ConfigureAwait(false); }
        finally
        {
            lock (_lifecycleGate)
            {
                if (ReferenceEquals(_worker, worker))
                {
                    _worker = null;
                    _cts?.Dispose();
                    _cts = null;
                }
            }
        }
    }

    /// <summary>Stops capture and drains every connection-poll callback before disconnecting.</summary>
    public Task StopAllAsync()
    {
        TaskCompletionSource completion;
        Timer? poller;
        Task? worker;
        lock (_lifecycleGate)
        {
            if (_stopAllTask is { IsCompleted: false }) return _stopAllTask;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopAllTask = completion.Task;
            _stoppingAll = true;
            poller = _connectionPoller;
            _connectionPoller = null;
            if (_worker is not { IsCompleted: false } && PendingLapCount > 0)
                CreateWorker(alreadyCancelled: true);
            worker = _worker;
            _cts?.Cancel();
        }
        _ = StopAllCoreAsync(poller, worker, completion);
        return completion.Task;
    }

    private async Task StopAllCoreAsync(Timer? poller, Task? worker, TaskCompletionSource completion)
    {
        Exception? failure = null;
        try
        {
            var pollStopped = poller is null ? Task.CompletedTask : poller.DisposeAsync().AsTask();
            await Task.WhenAll(worker ?? Task.CompletedTask, pollStopped).ConfigureAwait(false);
        }
        catch (Exception ex) { failure = ex; }
        try
        {
            lock (_clientGate)
            {
                _client.Disconnect();
                ResetConnectionMetadata();
                PublishConnectionState();
                if (failure is null && IsDisposed && !_clientDisposed)
                {
                    _client.Dispose();
                    _clientDisposed = true;
                }
            }
        }
        catch (Exception ex) { failure ??= ex; }
        finally
        {
            lock (_lifecycleGate)
            {
                if (ReferenceEquals(_worker, worker))
                {
                    _worker = null;
                    _cts?.Dispose();
                    _cts = null;
                }
                _stoppingAll = false;
                // Publish completion while the lifecycle lock still excludes a restart.
                if (failure is null) completion.TrySetResult();
                else completion.TrySetException(failure);
            }
        }
    }

    // Synchronous compatibility for non-UI callers. UI flows must await the async methods.
    public void Stop() { EnsureNotWorker(); StopAsync().GetAwaiter().GetResult(); }
    public void StopAll() { EnsureNotWorker(); StopAllAsync().GetAwaiter().GetResult(); }
    private void EnsureNotWorker()
    {
        if (Environment.CurrentManagedThreadId == Volatile.Read(ref _workerThreadId) || Environment.CurrentManagedThreadId == Volatile.Read(ref _writerThreadId) || Monitor.IsEntered(_clientGate))
            throw new InvalidOperationException("Use the asynchronous stop method from a capture callback.");
    }

    private void RunWorker(CancellationToken ct)
    {
        Volatile.Write(ref _workerThreadId, Environment.CurrentManagedThreadId);
        try { RunLoop(ct); }
        finally
        {
            try { lock (_clientGate) CloseSession(finalSave: true); }
            finally
            {
                try { RaiseState(PendingLapCount == 0 ? "Capture stopped"
                    : $"Capture stopped with {PendingLapCount} unsaved lap(s). Restore storage and retry stop before closing."); }
                finally { Volatile.Write(ref _workerThreadId, 0); }
            }
        }
    }

    private void RunLoop(CancellationToken ct)
    {
        RaiseState("Capture started — waiting for iRacing data");
        while (!ct.IsCancellationRequested)
        {
            var retryDelay = 0;
            try
            {
                lock (_clientGate)
                {
                    if (ct.IsCancellationRequested) break;
                    ScheduleWriter();
                    if (!_client.IsConnected && !_client.TryConnect()) retryDelay = 1000;
                    PublishConnectionState();
                    if (_client.IsConnected)
                    {
                        if (_client.WaitForData(32))
                        {
                            ReadDisplayUnits();
                            ProcessTick();
                        }
                        else if (!_client.IsSimActive())
                        {
                            _client.Disconnect();
                            CloseSession();
                            ResetConnectionMetadata();
                            PublishConnectionState();
                            RaiseState("iRacing closed — waiting for it to start again");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                RaiseState($"Capture error: {ex.Message}");
                retryDelay = 500;
            }
            if (retryDelay > 0) ct.WaitHandle.WaitOne(retryDelay);
        }
    }

    private void ReadDisplayUnits()
    {
        var value = _client.TryGetVar("DisplayUnits", out var variable)
            && variable.Type == IrsdkVarType.Int && variable.Count > 0 ? _client.GetInt("DisplayUnits") : -1;
        SetDisplayUnits(value is 0 or 1 ? value : -1);
    }

    private void SetDisplayUnits(int value)
    {
        if (Interlocked.Exchange(ref _displayUnits, value) != value)
            DisplayUnitsChanged?.Invoke(this, new DisplayUnitsChangedEventArgs(value >= 0 ? value : null));
    }

    private void ResetConnectionMetadata()
    {
        _rateClock.Reset();
        _rateCount = FramesPerSecond = 0;
        MissingChannels = null;
        Fuel = TrackTemp = null;
        _currentInfo = null;
        _parsedYaml = null;
        _tracker.SectorStarts = Array.Empty<float>();
        SetDisplayUnits(-1);
    }

    private void PublishConnectionState()
    {
        var connected = _client.IsConnected;
        if (Volatile.Read(ref _connected) == connected) return;
        Volatile.Write(ref _connected, connected);
        ConnectionChanged?.Invoke(this, new ConnectionStateEventArgs(connected));
    }
    private void ProcessTick()
    {
        var yaml = _client.SessionInfoYaml;
        if (string.IsNullOrEmpty(yaml)) return;
        if (!ReferenceEquals(yaml, _parsedYaml))
        {
            _currentInfo = SessionInfoParser.Parse(yaml);
            _parsedYaml = yaml;
            if (_client is IrsdkClient)
            {
                var expected = new[] { ("Lap", IrsdkVarType.Int), ("LapDistPct", IrsdkVarType.Float),
                    ("SessionTime", IrsdkVarType.Double), ("Speed", IrsdkVarType.Float),
                    ("PlayerTrackSurface", IrsdkVarType.Int), ("SessionNum", IrsdkVarType.Int) };
                MissingChannels = string.Join(", ", expected.Where(p => !_client.TryGetVar(p.Item1, out var v)
                    || v.Type != p.Item2 || v.Count < 1).Select(p => p.Item1));
            }
        }
        if (!string.IsNullOrEmpty(MissingChannels)) return;
        if (_currentInfo is null || string.IsNullOrEmpty(_currentInfo.TrackName)) return;

        var sessionNum = _client.GetInt("SessionNum");
        var sessionTime = _client.GetDouble("SessionTime");
        if (!double.IsFinite(sessionTime)) return;
        if (_currentSession is null || IsDifferentSession(_currentInfo, sessionNum)
            || (_lastSessionTime is { } previousTime && sessionTime < previousTime))
        {
            CloseSession();
            OpenSession(_currentInfo, sessionNum, yaml);
        }
        // Closing the old session must flush with its original sector boundaries.
        _tracker.SectorStarts = _currentInfo.SectorStartPcts;
        _lastSessionTime = sessionTime;
        if (_pendingSaves.Count + (_tracker.HasPendingLap ? 1 : 0) >= MaxPendingLapSaves)
        {
            if (!_storagePaused)
            {
                // Reserve the final slot for a completed lap awaiting its official time.
                // Flush discards the unfinished lap and cannot grow the save queue past its cap.
                var pending = _tracker.Flush();
                if (pending is not null) QueueLap(pending);
                _storagePaused = true;
                RaiseState($"Storage unavailable — capture paused with {_pendingSaves.Count} completed laps awaiting save.");
            }
            return;
        }
        if (_storagePaused)
        {
            _storagePaused = false;
            RaiseState("Storage recovered — recording resumed");
        }

        if (!_rateClock.IsRunning) _rateClock.Start();
        _rateCount++;
        if (_rateClock.ElapsedMilliseconds >= 1000)
        {
            FramesPerSecond = (int)Math.Round(_rateCount / _rateClock.Elapsed.TotalSeconds);
            _rateClock.Restart();
            _rateCount = 0;
        }
        Fuel = Optional("FuelLevel");
        TrackTemp = Optional("TrackTempCrew") ?? Optional("TrackTemp");
        var flags = _client.GetBool("OnPitRoad") ? SampleFlags.OnPitRoad : SampleFlags.None;
        var sample = new TelemetrySample(
            sessionTime: sessionTime,
            lapTime: Finite("LapCurrentLapTime"),
            lapDistPct: _client.GetFloat("LapDistPct") is float pct && float.IsFinite(pct) ? pct : -1,
            lat: _client.GetDouble("Lat"),
            lon: _client.GetDouble("Lon"),
            altitude: Finite("Alt"),
            speed: Finite("Speed"),
            throttle: Finite("Throttle"),
            brake: Finite("Brake"),
            clutch: Finite("Clutch"),
            steering: Finite("SteeringWheelAngle"),
            gear: _client.GetInt("Gear"),
            rpm: Finite("RPM"),
            yawRate: Finite("YawRate"),
            latAccel: Finite("LatAccel"),
            lonAccel: Finite("LongAccel"),
            trackSurface: (byte)_client.GetInt("PlayerTrackSurface"),
            flags: flags);

        var tick = new LapTick(sample,
            LapNumber: _client.GetInt("Lap"),
            LastLapTime: Finite("LapLastLapTime"),
            Incidents: _client.GetInt("PlayerCarMyIncidentCount"),
            Fuel: Fuel, TrackC: TrackTemp, AirC: Optional("AirTemp"),
            Frame: _client.TickCount >= 0 ? _client.TickCount : null);

        var completed = _tracker.Process(tick);
        if (completed is not null) QueueLap(completed);

        var start = _tracker.CurrentLapStartTime;
        var elapsed = start is { } s ? (float)(sample.SessionTime - s) : (float?)null;
        LiveSample?.Invoke(this, new LiveSampleEventArgs(sample, elapsed));
    }

    private bool IsDifferentSession(SessionInfoParser.Info info, int sessionNum) =>
        _currentSession is null
        || sessionNum != _currentSessionNum
        || !string.Equals(info.TrackName, _currentSession.TrackName, StringComparison.Ordinal)
        || !string.Equals(info.TrackConfig, _currentSession.TrackConfig, StringComparison.Ordinal)
        || (!string.IsNullOrWhiteSpace(info.DriverName) &&
            !string.Equals(info.DriverName, _currentSession.DriverName, StringComparison.OrdinalIgnoreCase))
        || !string.Equals(info.CarPath, _currentSession.CarPath, StringComparison.Ordinal);

    private void OpenSession(SessionInfoParser.Info info, int sessionNum, string yaml)
    {
        var session = new Session
        {
            StartedUtc = DateTime.UtcNow,
            TrackName = info.TrackName,
            TrackConfig = info.TrackConfig,
            TrackLengthMeters = info.TrackLengthKm * 1000f,
            CarName = string.IsNullOrEmpty(info.CarScreenName) ? info.CarPath : info.CarScreenName,
            CarPath = info.CarPath,
            Type = MapSessionType(SessionInfoParser.GetSessionTypeName(yaml, sessionNum)),
            DriverName = info.DriverName,
            DriverIRating = info.DriverIRating,
            DriverLicense = info.DriverLicense
        };
        session.Id = _insertSession(session);
        if (session.Id <= 0) throw new InvalidOperationException("The session insert did not return a persisted session ID.");
        // A failed insert leaves no published session, so the next telemetry frame can retry.
        Volatile.Write(ref _currentSession, session);
        _currentSessionNum = sessionNum;
        _tracker.Reset();
        RaiseState($"Session started: {_currentSession.TrackName} / {_currentSession.CarName}");
        SessionStarted?.Invoke(this, new SessionEventArgs(_currentSession));
    }

    /// <summary>Saves a lap still waiting for its official time and closes the current session.</summary>
    private void CloseSession(bool finalSave = false)
    {
        var pending = _tracker.Flush();
        if (pending is not null && _currentSession is not null)
        {
            QueueLap(pending);
        }

        if (_currentSession is not null)
        {
            try { _updateEndTime(_currentSession.Id, DateTime.UtcNow); }
            catch { /* end time is informational */ }
        }
        Volatile.Write(ref _currentSession, null);
        _currentSessionNum = -1;
        _lastSessionTime = null;
        if (finalSave)
        {
            _writer.GetAwaiter().GetResult();
            TrySavePending(force: true);
            _storagePaused = false;
            _rateClock.Reset();
            _rateCount = FramesPerSecond = 0;
        }
        else ScheduleWriter();
        if (finalSave && _pendingSaves.Count > 0)
            throw new IOException($"{_pendingSaves.Count} completed lap(s) could not be saved. Restore storage and retry stop.", _lastSaveFailure);
    }

    private void QueueLap(CompletedLap completed)
    {
        var session = _currentSession;
        if (session is null) return;

        _pendingSaves.Enqueue((session, completed));
        PublishPendingSaves();
        ScheduleWriter();
    }

    // The reader schedules a single consumer. It never waits here, even if SQLite stalls.
    // Stop joins the writer before the final forced retry and before allowing a restart.
    private void ScheduleWriter()
    {
        if (!_writer.IsCompleted || _pendingSaves.IsEmpty || DateTime.UtcNow < _nextSaveRetryUtc) return;
        _writer = Task.Run(() =>
        {
            Volatile.Write(ref _writerThreadId, Environment.CurrentManagedThreadId);
            try { TrySavePending(); }
            catch (Exception ex) { RaiseState($"Save notification error: {ex.Message}"); }
            finally { Volatile.Write(ref _writerThreadId, 0); }
        });
    }

    private void TrySavePending(bool force = false)
    {
        if (!force && DateTime.UtcNow < _nextSaveRetryUtc) return;
        while (_pendingSaves.TryPeek(out var pending))
        {
            Lap lap;
            try { lap = _saveLap(pending.Session, pending.Lap); }
            catch (Exception ex)
            {
                _lastSaveFailure = ex;
                Volatile.Write(ref _storageError, ex.Message);
                _nextSaveRetryUtc = DateTime.UtcNow.AddMilliseconds(500);
                RaiseState($"Could not save lap {pending.Lap.LapNumber}: {ex.Message}. Retained for retry.");
                return;
            }
            // Remove after persistence but before notifying observers, so notification errors
            // cannot cause a duplicate insert on the next retry.
            _pendingSaves.TryDequeue(out _);
            PublishPendingSaves();
            if (_pendingSaves.Count == 0)
            {
                _lastSaveFailure = null;
                _nextSaveRetryUtc = default;
                Volatile.Write(ref _storageError, null);
            }
            LapCompleted?.Invoke(this, new LapCompletedEventArgs(lap, pending.Session, pending.Lap.Samples));
            RaiseState($"Lap {lap.LapNumber} saved ({lap.LapTimeSeconds:F3}s, {lap.Validity})");
        }
        _lastSaveFailure = null;
        _nextSaveRetryUtc = default;
        Volatile.Write(ref _storageError, null);
    }

    private void PublishPendingSaves()
    {
        // Readers can guard deletion without blocking the UI behind a storage write.
        lock (_pendingGate)
        {
            var items = _pendingSaves.ToArray();
            Volatile.Write(ref _pendingSessionIds, items.Select(p => p.Session.Id).Distinct().ToArray());
            Volatile.Write(ref _pendingLapCount, items.Length);
        }
    }

    internal static Lap PrepareLap(Session session, CompletedLap completed)
    {
        var samples = completed.Samples;
        var avg = 0f; var max = 0f;
        for (var i = 0; i < samples.Length; i++)
        {
            avg += samples[i].Speed;
            if (samples[i].Speed > max) max = samples[i].Speed;
        }
        avg /= samples.Length;

        var blobName = $"session_{session.Id}_lap_{completed.LapNumber}_{Guid.NewGuid():N}.pwtb";
        return new Lap
        {
            SessionId = session.Id,
            LapNumber = completed.LapNumber,
            LapTimeSeconds = completed.LapTimeSeconds,
            Validity = completed.Validity,
            CapturedUtc = completed.CapturedUtc,
            Details = completed.Details with { Source = completed.IsOfficialTime ? TimingSource.Official : TimingSource.Estimated },
            SampleCount = samples.Length,
            AvgSpeedMps = avg,
            MaxSpeedMps = max,
            BlobPath = Path.Combine("laps", blobName),
            SectorTimes = completed.SectorTimes
        };
    }

    public static Lap SaveLap(PitwallDataRoot dataRoot, LapRepository laps, Session session, CompletedLap completed)
    {
        var lap = PrepareLap(session, completed);
        var blobFull = dataRoot.ResolveBlobPath(lap.BlobPath);
        try
        {
            LapBlobCodec.WriteAsync(blobFull, completed.Samples).GetAwaiter().GetResult();
            laps.Insert(lap);
        }
        catch
        {
            try { File.Delete(blobFull); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return lap;
    }

    private static SessionType MapSessionType(string name)
    {
        if (name.Contains("Race", StringComparison.OrdinalIgnoreCase)) return SessionType.Race;
        if (name.Contains("Qualify", StringComparison.OrdinalIgnoreCase)) return SessionType.Qualifying;
        if (name.Contains("Practice", StringComparison.OrdinalIgnoreCase)) return SessionType.Practice;
        if (name.Contains("Warmup", StringComparison.OrdinalIgnoreCase)) return SessionType.Warmup;
        if (name.Contains("Time Trial", StringComparison.OrdinalIgnoreCase)) return SessionType.TimeTrial;
        if (name.Contains("Testing", StringComparison.OrdinalIgnoreCase)) return SessionType.TestSession;
        return SessionType.Unknown;
    }

    private void RaiseState(string message) =>
        StateChanged?.Invoke(this, new CaptureStateEventArgs(message));

    public async ValueTask DisposeAsync()
    {
        lock (_lifecycleGate) _disposed = true;
        var stop = StopAllAsync();
        try { await stop.ConfigureAwait(false); }
        catch
        {
            lock (_lifecycleGate)
                if (ReferenceEquals(_stopAllTask, stop) && !_clientDisposed) _disposed = false;
            throw;
        }
    }

    public void Dispose() { EnsureNotWorker(); DisposeAsync().AsTask().GetAwaiter().GetResult(); }
}

public sealed class CaptureStateEventArgs : EventArgs
{
    public string Message { get; }
    public CaptureStateEventArgs(string message) => Message = message;
}

public sealed class ConnectionStateEventArgs : EventArgs
{
    public bool IsConnected { get; }
    public ConnectionStateEventArgs(bool isConnected) => IsConnected = isConnected;
}

public sealed class DisplayUnitsChangedEventArgs(int? displayUnits) : EventArgs
{
    public int? DisplayUnits { get; } = displayUnits;
}

public sealed class SessionEventArgs : EventArgs
{
    public Session Session { get; }
    public SessionEventArgs(Session session) => Session = session;
}

public sealed class LapCompletedEventArgs : EventArgs
{
    public Lap Lap { get; }
    public Session Session { get; }
    public TelemetrySample[] Samples { get; }
    public LapCompletedEventArgs(Lap lap, Session session, TelemetrySample[] samples)
    {
        Lap = lap; Session = session; Samples = samples;
    }
}

public sealed class LiveSampleEventArgs : EventArgs
{
    public TelemetrySample Sample { get; }
    /// <summary>Seconds since the car crossed the line, or null before the first crossing.</summary>
    public float? LapElapsed { get; }
    public LiveSampleEventArgs(TelemetrySample sample, float? lapElapsed)
    {
        Sample = sample; LapElapsed = lapElapsed;
    }
}

using System.Collections.Concurrent;
using Pitwall.Core.Capture;
using Pitwall.Core.Models;
using Pitwall.Sdk;
using Pitwall.Sdk.Native;
using Pitwall.Telemetry;

namespace Pitwall.Tests;

public class FinalCaptureTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    [Fact]
    public async Task Failed_completed_laps_retry_with_their_original_session_after_a_track_change()
    {
        var client = new Client();
        foreach (var tick in PendingFullLap()) client.Enqueue(new Frame(tick, Yaml("Old", [0, .25f, .75f])));
        var failed = Signal();
        var changed = Signal();
        var saved = new ConcurrentQueue<(string Track, CompletedLap Lap)>();
        var allowSave = false;
        var nextId = 0L;
        await using var capture = new TelemetryCaptureService(client, _ => ++nextId, (_, _) => { }, (session, lap) =>
        {
            if (!Volatile.Read(ref allowSave)) { failed.TrySetResult(); throw new IOException("Temporary storage failure"); }
            saved.Enqueue((session.TrackName, lap));
            return new Lap { Id = saved.Count, SessionId = session.Id, LapNumber = lap.LapNumber };
        });
        capture.SessionStarted += (_, e) => { if (e.Session.TrackName == "New") changed.TrySetResult(); };
        try
        {
            capture.Start();
            await failed.Task.WaitAsync(Timeout);
            client.Enqueue(new Frame(Tick(200, 3, .02f), Yaml("New", [0, .5f])));
            await changed.Task.WaitAsync(Timeout);
            Assert.True(capture.PendingLapCount > 0);
            Assert.True(capture.HasPendingLapsForSession(1));
            Assert.False(capture.HasPendingLapsForSession(2));
            Volatile.Write(ref allowSave, true);
            await capture.StopAsync().WaitAsync(Timeout);
            Assert.Equal(0, capture.PendingLapCount);
            Assert.Null(capture.StorageError);
            Assert.All(saved, item => Assert.Equal("Old", item.Track));
            Assert.Contains(saved, item => item.Lap.LapNumber == 2);
        }
        finally { Volatile.Write(ref allowSave, true); }
    }

    [Fact]
    public async Task The_previous_sessions_last_lap_keeps_its_original_sector_layout()
    {
        var client = new Client();
        foreach (var tick in PendingFullLap()) client.Enqueue(new Frame(tick, Yaml("Old", [0, .25f, .75f])));
        var changed = Signal();
        var saved = new ConcurrentQueue<(string Track, CompletedLap Lap)>();
        await using var capture = new TelemetryCaptureService(client, _ => 1, (_, _) => { }, (session, lap) =>
        {
            saved.Enqueue((session.TrackName, lap));
            return new Lap { Id = saved.Count, SessionId = session.Id, LapNumber = lap.LapNumber };
        });
        capture.SessionStarted += (_, e) => { if (e.Session.TrackName == "New") changed.TrySetResult(); };
        capture.Start();
        client.Enqueue(new Frame(Tick(200, 3, .02f), Yaml("New", [0, .5f])));
        await changed.Task.WaitAsync(Timeout);
        await capture.StopAsync().WaitAsync(Timeout);
        var lastOld = Assert.Single(saved, item => item.Track == "Old" && item.Lap.LapNumber == 2).Lap;
        Assert.Equal(3, lastOld.SectorTimes.Length);
        Assert.Equal(4, lastOld.SectorTimes[0], 2);
        Assert.Equal(8, lastOld.SectorTimes[1], 2);
        Assert.Equal(4, lastOld.SectorTimes[2], 2);
    }

    [Fact]
    public async Task Persistent_save_failure_blocks_disposal_and_retry_preserves_completed_laps()
    {
        var client = new Client();
        foreach (var tick in PendingFullLap()) client.Enqueue(new Frame(tick, Yaml("Track", [])));
        var failed = Signal();
        var allowSave = false;
        var saves = 0;
        var capture = new TelemetryCaptureService(client, _ => 1, (_, _) => { }, (session, lap) =>
        {
            if (!Volatile.Read(ref allowSave)) { failed.TrySetResult(); throw new IOException("Storage offline"); }
            Interlocked.Increment(ref saves);
            return new Lap { Id = saves, SessionId = session.Id, LapNumber = lap.LapNumber };
        });
        try
        {
            capture.Start();
            await failed.Task.WaitAsync(Timeout);
            await Assert.ThrowsAsync<IOException>(async () => await capture.DisposeAsync().AsTask().WaitAsync(Timeout));
            Assert.False(client.Disposed);
            Assert.False(capture.IsDisposed);
            Assert.True(capture.PendingLapCount > 0);
            Assert.True(capture.HasPendingLapsForSession(1));
            Assert.Equal("Storage offline", capture.StorageError);
            Volatile.Write(ref allowSave, true);
            await capture.DisposeAsync().AsTask().WaitAsync(Timeout);
            Assert.True(client.Disposed);
            Assert.Equal(0, capture.PendingLapCount);
            Assert.False(capture.HasPendingLapsForSession(1));
            Assert.Equal(1, client.Disposals);
            Assert.True(saves > 0);
        }
        finally { Volatile.Write(ref allowSave, true); await capture.DisposeAsync(); }
    }

    [Fact]
    public async Task A_long_storage_outage_pauses_capture_with_a_bounded_completed_lap_queue()
    {
        var client = new Client();
        var track = new SyntheticTrack { StartPct = .5, PublishLagTicks = -1 };
        foreach (var tick in track.Ticks(laps: 8)) client.Enqueue(new Frame(tick, Yaml("Track", [])));
        var paused = Signal();
        var allowSave = false;
        var saves = 0;
        var capture = new TelemetryCaptureService(client, _ => 1, (_, _) => { }, (session, lap) =>
        {
            if (!Volatile.Read(ref allowSave)) throw new IOException("Storage offline");
            Interlocked.Increment(ref saves);
            return new Lap { Id = saves, SessionId = session.Id, LapNumber = lap.LapNumber };
        });
        capture.StateChanged += (_, e) => { if (e.Message.Contains("capture paused", StringComparison.Ordinal)) paused.TrySetResult(); };
        try
        {
            capture.Start();
            await paused.Task.WaitAsync(Timeout);
            Assert.Equal(3, capture.PendingLapCount);
            await Assert.ThrowsAsync<IOException>(() => capture.StopAsync());
            Assert.Equal(3, capture.PendingLapCount);
            Volatile.Write(ref allowSave, true);
            await capture.StopAsync().WaitAsync(Timeout);
            Assert.Equal(3, saves);
            Assert.Equal(0, capture.PendingLapCount);
        }
        finally { Volatile.Write(ref allowSave, true); await capture.DisposeAsync(); }
    }

    [Fact]
    public async Task Session_clock_rollback_opens_a_new_session_even_on_the_same_track_and_session_number()
    {
        var client = new Client();
        var yaml = Yaml("Track", []);
        client.Enqueue(new Frame(Tick(100, 1, .5f), yaml));
        client.Enqueue(new Frame(Tick(101, 1, .51f), yaml));
        client.Enqueue(new Frame(Tick(1, 1, .1f), yaml));
        var started = Signal();
        var sessions = new ConcurrentQueue<Session>();
        var nextId = 0L;
        await using var capture = new TelemetryCaptureService(client, _ => ++nextId, (_, _) => { }, (_, _) => new Lap());
        capture.SessionStarted += (_, e) => { sessions.Enqueue(e.Session); if (sessions.Count == 2) started.TrySetResult(); };
        capture.Start();
        await started.Task.WaitAsync(Timeout);
        await capture.StopAsync().WaitAsync(Timeout);
        Assert.Equal(2, sessions.Count);
        Assert.Equal(new long[] { 1, 2 }, sessions.Select(s => s.Id));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task A_lap_number_reset_during_delayed_timing_cannot_overflow_the_save_queue()
    {
        var client = new Client();
        var yaml = Yaml("Track", []);
        var track = new SyntheticTrack { StartPct = .5, PublishLagTicks = -1 };
        var ticks = track.Ticks(laps: 4).ToList();
        var crossing = ticks.FindIndex(t => t.LapNumber == 4);
        foreach (var tick in ticks.Take(crossing + 20)) client.Enqueue(new Frame(tick, yaml));
        var last = ticks[crossing + 19];
        // Reset shortly after crossing, while the third completed lap still awaits timing.
        client.Enqueue(new Frame(Tick(last.Sample.SessionTime + .01, 1, .2f), yaml));
        var paused = Signal();
        var allowSave = false;
        var saves = 0;
        var capture = new TelemetryCaptureService(client, _ => 1, (_, _) => { }, (session, lap) =>
        {
            if (!Volatile.Read(ref allowSave)) throw new IOException("Storage offline");
            Interlocked.Increment(ref saves);
            return new Lap { Id = saves, SessionId = session.Id, LapNumber = lap.LapNumber };
        });
        capture.StateChanged += (_, e) => { if (e.Message.Contains("capture paused", StringComparison.Ordinal)) paused.TrySetResult(); };
        try
        {
            capture.Start();
            await paused.Task.WaitAsync(Timeout);
            await Assert.ThrowsAsync<IOException>(() => capture.StopAsync());
            Assert.Equal(3, capture.PendingLapCount);
            Volatile.Write(ref allowSave, true);
            await capture.StopAsync().WaitAsync(Timeout);
            Assert.Equal(3, saves);
        }
        finally { Volatile.Write(ref allowSave, true); await capture.DisposeAsync(); }
    }
    private static IEnumerable<LapTick> PendingFullLap()
    {
        var track = new SyntheticTrack { StartPct = .5, PublishLagTicks = -1 };
        foreach (var tick in track.Ticks(laps: 1))
        {
            yield return tick;
            if (tick.LapNumber == 3) yield break;
        }
    }
    private static LapTick Tick(double time, int lap, float pct) => new(new TelemetrySample(time, 0, pct,
        0, 0, 0, 50, 1, 0, 0, .1f, 4, 7000, 0, 0, 0, (byte)TrackSurface.OnTrack), lap, -1, 0);
    private static string Yaml(string track, float[] sectors) =>
        $"WeekendInfo:\n  TrackName: {track}\n  TrackLength: 0.8 km\n" +
        "DriverInfo:\n  DriverCarIdx: 0\n  Drivers:\n  - CarIdx: 0\n    CarPath: testcar\n" +
        "SplitTimeInfo:\n  Sectors:\n" + string.Concat(sectors.Select((pct, i) =>
            $"  - SectorNum: {i}\n    SectorStartPct: {pct.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n"));
    private sealed record Frame(LapTick Tick, string Yaml);
    private sealed class Client : IIrsdkClient
    {
        private readonly ConcurrentQueue<Frame> _frames = new();
        private Frame _frame = new(Tick(0, 1, 0), "");
        private int _connected;
        public bool Disposed { get; private set; }
        public int Disposals { get; private set; }
        public void Enqueue(Frame frame) => _frames.Enqueue(frame);
        public bool IsConnected => Volatile.Read(ref _connected) == 1;
        public string SessionInfoYaml => _frame.Yaml;
        public bool TryConnect() { Volatile.Write(ref _connected, 1); return true; }
        public bool IsSimActive() => IsConnected;
        public void Disconnect() => Volatile.Write(ref _connected, 0);
        public bool WaitForData(int timeoutMs = 32)
        {
            if (_frames.TryDequeue(out var frame)) { _frame = frame; return true; }
            Thread.Sleep(Math.Min(timeoutMs, 2));
            return false;
        }
        public bool TryGetVar(string name, out IrsdkClient.VarEntry entry)
        { entry = new(IrsdkVarType.Int, 0, 1, name); return name == "DisplayUnits"; }
        public float GetFloat(string name) => name switch
        {
            "LapDistPct" => _frame.Tick.Sample.LapDistPct, "LapCurrentLapTime" => _frame.Tick.Sample.LapTime,
            "LapLastLapTime" => _frame.Tick.LastLapTime, "Speed" => _frame.Tick.Sample.Speed,
            "Throttle" => _frame.Tick.Sample.Throttle, "SteeringWheelAngle" => _frame.Tick.Sample.Steering,
            _ => 0
        };
        public double GetDouble(string name) => name == "SessionTime" ? _frame.Tick.Sample.SessionTime : 0;
        public int GetInt(string name) => name switch
        { "Lap" => _frame.Tick.LapNumber, "Gear" => 4, "PlayerTrackSurface" => (int)TrackSurface.OnTrack, _ => 0 };
        public bool GetBool(string name) => false;
        public void Dispose() { Disposed = true; Disposals++; Disconnect(); }
    }
}

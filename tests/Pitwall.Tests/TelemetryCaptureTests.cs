using System.Collections.Concurrent;
using Pitwall.Core.Capture;
using Pitwall.Core.Models;
using Pitwall.Sdk;
using Pitwall.Sdk.Native;
using Pitwall.Telemetry;

namespace Pitwall.Tests;

public class TelemetryCaptureTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private const string SessionYaml = "WeekendInfo:\n  TrackName: Test Track\n  TrackConfigName: Full\n  TrackLength: 3.0 km\nDriverInfo:\n  DriverCarIdx: 0\n  Drivers:\n  - CarIdx: 0\n    CarPath: testcar\n    CarScreenName: Test Car\nSessionInfo:\n  Sessions:\n  - SessionNum: 0\n    SessionType: Practice\n";

    [Fact]
    public async Task Stop_waits_for_the_owner_to_flush_a_slow_lap_write_before_allowing_restart()
    {
        var client = new FakeClient();
        for (var i = 0; i <= 20; i++) client.Enqueue(new Frame(i, Lap: 0, Pct: i / 20f * 0.99f));
        client.Enqueue(new Frame(21, Lap: 1));
        var crossed = Signal();
        var saving = Signal();
        using var releaseSample = new ManualResetEventSlim();
        using var releaseSave = new ManualResetEventSlim();
        var saved = 0;
        var sessionsStarted = 0;
        var sampleThread = 0;
        var saveThread = 0;
        var endThread = 0;
        await using var service = new TelemetryCaptureService(client, _ => 1,
            (_, _) => endThread = Environment.CurrentManagedThreadId,
            (session, completed) =>
            {
                saveThread = Environment.CurrentManagedThreadId;
                Interlocked.Increment(ref saved);
                saving.TrySetResult();
                releaseSave.Wait();
                return new Lap { Id = 1, SessionId = session.Id, LapNumber = completed.LapNumber };
            });
        service.SessionStarted += (_, _) => Interlocked.Increment(ref sessionsStarted);
        service.LiveSample += (_, e) =>
        {
            if (e.Sample.SessionTime != 21) return;
            sampleThread = Environment.CurrentManagedThreadId;
            crossed.TrySetResult();
            releaseSample.Wait();
        };
        try
        {
            service.Start();
            await crossed.Task.WaitAsync(Timeout);
            var stop = service.StopAsync();
            Assert.False(stop.IsCompleted);
            Assert.True(service.IsRunning);
            Assert.True(service.IsStopping);
            service.Start();
            Assert.Equal(1, Volatile.Read(ref sessionsStarted));

            releaseSample.Set();
            await saving.Task.WaitAsync(Timeout);
            Assert.False(stop.IsCompleted);
            Assert.True(service.IsRunning);
            Assert.False(client.Disposed);
            releaseSave.Set();
            await stop.WaitAsync(Timeout);
            Assert.False(service.IsRunning);
            Assert.Null(service.CurrentSession);
            Assert.Equal(1, saved);
            Assert.NotEqual(sampleThread, saveThread); // Dedicated writer, drained before stop completes.
            Assert.Equal(sampleThread, endThread);
        }
        finally
        {
            releaseSample.Set();
            releaseSave.Set();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_session_insert_is_not_published_and_the_next_frame_retries(bool throws)
    {
        var client = new FakeClient();
        client.Enqueue(new Frame(0));
        var failed = Signal();
        var started = Signal();
        var attempts = 0;
        var published = 0;
        TelemetryCaptureService? service = null;
        service = new TelemetryCaptureService(client, _ =>
        {
            Assert.Null(service!.CurrentSession);
            if (Interlocked.Increment(ref attempts) == 1)
            {
                failed.TrySetResult();
                if (throws) throw new IOException("Injected insert failure");
                return 0;
            }
            return 42;
        }, (_, _) => { }, (session, completed) => new Lap { SessionId = session.Id });
        await using (service)
        {
            service.SessionStarted += (_, e) =>
            {
                Assert.Equal(42, e.Session.Id);
                Interlocked.Increment(ref published);
                started.TrySetResult();
            };
            service.Start();
            await failed.Task.WaitAsync(Timeout);
            Assert.Null(service.CurrentSession);
            client.Enqueue(new Frame(1));
            await started.Task.WaitAsync(Timeout);
            Assert.Equal(42, service.CurrentSession!.Id);
            Assert.Equal(2, Volatile.Read(ref attempts));
            Assert.Equal(1, Volatile.Read(ref published));
            await service.StopAsync().WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task Polling_reads_live_display_units_and_detects_changes_without_capture()
    {
        var client = new FakeClient();
        // YAML contains no DisplayUnits; the authoritative value is the Int telemetry variable.
        client.Enqueue(new Frame(0, Units: 1, Yaml: ""));
        var metric = Signal();
        var imperial = Signal();
        await using var service = CreateService(client, pollIntervalMs: 10);
        service.DisplayUnitsChanged += (_, e) =>
        {
            if (e.DisplayUnits == 1) metric.TrySetResult();
            if (e.DisplayUnits == 0) imperial.TrySetResult();
        };
        service.StartConnectionPolling();
        await metric.Task.WaitAsync(Timeout);
        Assert.Equal(1, service.DisplayUnits);
        Assert.False(service.IsRunning);
        Assert.True(service.IsConnectionPolling);
        client.Enqueue(new Frame(1, Units: 0, Yaml: ""));
        await imperial.Task.WaitAsync(Timeout);
        Assert.Equal(0, service.DisplayUnits);
        await service.StopAllAsync().WaitAsync(Timeout);
        Assert.False(service.IsConnectionPolling);
        Assert.Null(service.DisplayUnits);
    }

    [Fact]
    public async Task Disposal_drains_an_in_flight_poller_before_disposing_the_client()
    {
        var client = new FakeClient();
        var polling = Signal();
        using var releasePoll = new ManualResetEventSlim();
        client.BeforeWait = () =>
        {
            polling.TrySetResult();
            releasePoll.Wait();
        };
        await using var service = CreateService(client, pollIntervalMs: 10);
        try
        {
            service.StartConnectionPolling();
            await polling.Task.WaitAsync(Timeout);
            var disposal = service.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            Assert.True(service.IsDisposed);
            Assert.True(service.IsStopping);
            Assert.False(service.IsConnectionPolling);
            Assert.False(client.Disposed);
            service.Start();
            Assert.False(service.IsRunning);
            releasePoll.Set();
            await disposal.WaitAsync(Timeout);
            Assert.True(client.Disposed);
            Assert.Equal(1, client.DisposeCount);
        }
        finally { releasePoll.Set(); }
        // DisposeAsync is also safe to call again after the owner has shut down.
        await service.DisposeAsync();
        Assert.Equal(1, client.DisposeCount);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TelemetryCaptureService CreateService(FakeClient client, int pollIntervalMs = 1500) =>
        new(client, _ => 1, (_, _) => { }, (session, _) => new Lap { SessionId = session.Id }, pollIntervalMs);

    private sealed record Frame(double Time, int Lap = 0, float Pct = 0, int Units = 1, string Yaml = SessionYaml);

    private sealed class FakeClient : IIrsdkClient
    {
        private readonly ConcurrentQueue<Frame> _frames = new();
        private Frame _frame = new(0);
        private int _connected;
        private int _disposed;
        public Action? BeforeWait;
        public int DisposeCount;
        public bool IsConnected => Volatile.Read(ref _connected) == 1;
        public bool Disposed => Volatile.Read(ref _disposed) == 1;
        public string SessionInfoYaml => _frame.Yaml;
        public void Enqueue(Frame frame) => _frames.Enqueue(frame);
        public bool TryConnect() { Volatile.Write(ref _connected, 1); return true; }
        public bool IsSimActive() => IsConnected;
        public void Disconnect() => Volatile.Write(ref _connected, 0);
        public bool WaitForData(int timeoutMs = 32)
        {
            Interlocked.Exchange(ref BeforeWait, null)?.Invoke();
            if (_frames.TryDequeue(out var frame)) { _frame = frame; return true; }
            Thread.Sleep(Math.Min(timeoutMs, 5));
            return false;
        }
        public bool TryGetVar(string name, out IrsdkClient.VarEntry entry)
        {
            entry = new IrsdkClient.VarEntry(IrsdkVarType.Int, 0, 1, name);
            return name == "DisplayUnits";
        }
        public float GetFloat(string name) => name switch
        {
            "LapDistPct" => _frame.Pct,
            "LapCurrentLapTime" => (float)_frame.Time,
            "Speed" => 20,
            _ => 0
        };
        public double GetDouble(string name) => name == "SessionTime" ? _frame.Time : 0;
        public int GetInt(string name) => name switch
        {
            "Lap" => _frame.Lap,
            "DisplayUnits" => _frame.Units,
            "PlayerTrackSurface" => (int)TrackSurface.OnTrack,
            _ => 0
        };
        public bool GetBool(string name) => false;
        public void Dispose()
        {
            Interlocked.Increment(ref DisposeCount);
            Volatile.Write(ref _disposed, 1);
            Disconnect();
        }
    }
}

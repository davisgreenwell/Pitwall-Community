using System.IO;
using Microsoft.Data.Sqlite;
using Pitwall.App.Infrastructure;
using Pitwall.App.ViewModels;
using Pitwall.Core.Analysis;
using Pitwall.Core.Capture;
using Pitwall.Core.Models;
using Pitwall.Core.TrackMaps;
using Pitwall.Storage;
using Pitwall.Storage.Blobs;

using Pitwall.Sdk;
using Pitwall.Sdk.Native;
using Pitwall.Telemetry;
using System.Reflection;

namespace Pitwall.Tests;

public sealed class ReleaseRegressionTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "pitwall-probes-" + Guid.NewGuid().ToString("N"));
    static TelemetrySample Sample(double time, float pct) => new(time, 0, pct, 0, 0, 0, 50, 1, 0, 1, 0, 3, 6000, 0, 0, 0, (byte)TrackSurface.OnTrack);
    static TelemetrySample[] Full() => Enumerable.Range(0, 101).Select(i => Sample(100 + i, i / 100f)).ToArray();
    PitwallDataRoot root = null!;
    LapRepository laps = null!;
    SessionRepository sessions = null!;
    Session session = null!;
    Lap lap = null!;
    void Setup()
    {
        root = new PitwallDataRoot(dir); root.EnsureSchema();
        laps = new(root); sessions = new(root);
        session = new Session { StartedUtc = DateTime.UtcNow, TrackName = "test", TrackConfig = "oval", CarPath = "car", TrackLengthMeters = 1000 };
        sessions.Insert(session);
        lap = new Lap { SessionId = session.Id, LapNumber = 1, LapTimeSeconds = 100, Validity = LapValidity.Valid, CapturedUtc = DateTime.UtcNow, BlobPath = "laps/example.pwtb", SampleCount = 101 };
        LapBlobCodec.WriteAsync(root.ResolveBlobPath(lap.BlobPath), Full()).GetAwaiter().GetResult(); laps.Insert(lap);
    }
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();

        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
    [Fact]
    public void DiagnosticsFailure()
    {
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "prior.zip");
        File.WriteAllText(file, "ORIGINAL");
        using var log = new FileStream(Path.Combine(dir, "pitwall-a.log"), FileMode.Create, FileAccess.Write, FileShare.None);
        Assert.ThrowsAny<IOException>(() => Diagnostics.Export(file, dir, Path.Combine(dir, "settings.json"), "summary"));
        Assert.Equal("ORIGINAL", File.ReadAllText(file));
    }
    [Fact]
    public void BrowserRefresh()
    {
        Setup(); var browser = new SessionBrowserViewModel(sessions, laps);
        browser.OnLapCompleted(lap);
        Assert.Single(browser.Laps); Assert.Equal(1, browser.SelectedSession?.LapCount);
    }
    [Fact]
    public async Task BrokenMap()
    {
        Setup(); var path = KmlTrackParser.GetStoragePath(dir, session.TrackName, session.TrackConfig);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "{}");
        var vm = new LapCompareViewModel(laps, root, l => Task.FromResult(Full()));
        var ok = await vm.LoadLapAsync(lap);
        Assert.True(ok, vm.StatusMessage); Assert.Single(vm.LoadedLaps);
    }
    [Fact]
    public async Task SyncSurvives()
    {
        Setup(); var vm = new LapCompareViewModel(laps, root, l => Task.FromResult(Full()));
        Assert.True(await vm.LoadLapAsync(lap), vm.StatusMessage);
        vm.SetDeltaSync(250, 500); vm.RemoveLapById(lap.Id);
        var empty = vm.HasDeltaSync;
        session.Id = 0; session.SessionGuid = Guid.NewGuid(); session.TrackName = "other"; sessions.Insert(session);
        lap.Id = 0; lap.SessionId = session.Id; laps.Insert(lap);
        Assert.True(await vm.LoadLapAsync(lap), vm.StatusMessage);
        Assert.False(empty); Assert.Null(vm.DeltaSync);
    }
    LiveReferenceLoader Loader() => new(laps, l => LapBlobCodec.ReadAsync(root.ResolveBlobPath(l.BlobPath)));
    [Theory]
    [InlineData(1, false)]
    [InlineData(60, true)]
    public async Task Share(float seconds, bool partial)
    {
        Setup(); var loader = Loader(); await loader.ReloadAsync(session, DeltaReference.AllTimeBest); Assert.NotNull(loader.Reference);
        var blob = Path.Combine(dir, "test.pwtb"); var share = Path.Combine(dir, "test.pwtshare");
        await LapBlobCodec.WriteAsync(blob, partial ? Full()[20..81] : Full());
        lap.LapTimeSeconds = seconds; await LapShareCodec.ExportAsync(share, lap, session, blob);
        var imported = await new LapShareService(root, sessions, laps).ImportAsync(share);
        await loader.ReloadAsync(session, DeltaReference.AllTimeBest);
        Assert.Equal(LapValidity.Invalid, imported.Lap.Validity); Assert.Equal(100, loader.Reference!.ReferenceLapTime);
    }
    [Fact]
    public async Task MissingFastest()
    {
        Setup(); var loader = Loader(); await loader.ReloadAsync(session, DeltaReference.SessionBest); Assert.NotNull(loader.Reference);
        laps.Insert(new Lap { SessionId = session.Id, LapNumber = 2, LapTimeSeconds = 99, Validity = LapValidity.Valid, CapturedUtc = DateTime.UtcNow, BlobPath = "laps/missing.pwtb", SampleCount = 101 });
        await loader.ReloadAsync(session, DeltaReference.SessionBest);
        Assert.Equal(100, loader.Reference!.ReferenceLapTime);
    }
    [Fact]
    public void Boundary()
    {
        var s = new[] { Sample(99, .99f) }.Concat(Full()).ToArray();
        var est = LapTiming.EstimateLapTime(s, null, null);
        Assert.Equal(100, est, 3); Assert.Equal(new float[] { 50, 50 }, LapTiming.SectorTimes(s, new float[] { 0, .5f }, 100, null));
        var tr = new LapTracker();
        for (int i = 0; i < 200; i++) tr.Process(new LapTick(Sample(100 + i, (i % 100) / 100f), 1, -1, 0));
        var lap2 = tr.Process(new LapTick(Sample(300, 0), 2, 100, 0));
        Assert.Equal(LapValidity.Incomplete, lap2?.Validity);
        tr.Reset(); tr.Process(new LapTick(Sample(50, .5f), 5, -1, 0)); tr.Process(new LapTick(Sample(51, .51f), 1, -1, 0));
        var live = new LiveDelta(LapResampler.Resample(1, Full(), 0, 0, 100, isFullLap: true), 1, "test");
        Assert.Null(tr.CurrentLapStartTime); Assert.True(float.IsNaN(live.ReferenceTimeAt(float.NaN)));
    }
    [Fact]
    public void Sectors()
    {
        var a = new Lap { LapTimeSeconds = 90, Validity = LapValidity.Valid, SectorTimes = [45, 45] };
        var b = new Lap { LapTimeSeconds = 90, Validity = LapValidity.Valid, SectorTimes = [30, 30, 30] };
        Assert.Null(TheoreticalBest.Compute([a, b])); Assert.Null(TheoreticalBest.Compute([b, a]));
    }
    [Fact]
    public void MissingMetadata()
    {
        var fakeType = typeof(Pitwall.Tests.IrsdkSnapshotTests).GetNestedType("FakeMemory", BindingFlags.NonPublic)!;
        var mem = (IIrsdkMemory)Activator.CreateInstance(fakeType, "TrackName: First", 1, 10f, .1f)!;
        using var client = new IrsdkClient(() => mem, _ => true);
        Assert.True(client.TryConnect()); Assert.True(client.WaitForData(0));
        var field = fakeType.GetField("_header", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var header = (IrsdkHeader)field.GetValue(mem)!;
        header.SessionInfoUpdate++; header.SessionInfoLen = 0;
        field.SetValue(mem, header);
        fakeType.GetMethod("SetFrame")!.Invoke(mem, [2, 25f, .7f]);
        var got = client.WaitForData(0);
        Assert.False(got); Assert.Empty(client.SessionInfoYaml);
    }
    [Fact]
    public async Task MarkPartial()
    {
        Setup(); laps.SetReference(lap.Id, true);
        var loader = Loader(); await loader.ReloadAsync(session, DeltaReference.MarkedReference); Assert.NotNull(loader.Reference);
        var part = new Lap { SessionId = session.Id, LapNumber = 2, LapTimeSeconds = 60, Validity = LapValidity.Incomplete, CapturedUtc = DateTime.UtcNow, BlobPath = "laps/part.pwtb", SampleCount = 61 };
        await LapBlobCodec.WriteAsync(root.ResolveBlobPath(part.BlobPath), Full()[20..81]); laps.Insert(part);
        var browser = new SessionBrowserViewModel(sessions, laps);
        await browser.ToggleReferenceCommand.ExecuteAsync(browser.Laps.Single(l => l.Id == part.Id));
        await loader.ReloadAsync(session, DeltaReference.MarkedReference);
        Assert.True(laps.Get(lap.Id)!.IsReference); Assert.False(laps.Get(part.Id)!.IsReference); Assert.NotNull(loader.Reference);
    }
    [Fact]
    public void FolderChoice()
    {
        Setup(); var dest = Path.Combine(dir, "other"); Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "pitwall.db"), "bad database");
        var existing = PitwallDataRoot.ContainsData(dest);
        var error = Record.Exception(() => PitwallDataRoot.ValidateExisting(dest));
        SqliteConnection.ClearAllPools();
        var locked = Record.Exception(() => { using var exclusive = File.Open(Path.Combine(dest, "pitwall.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None); });
        Assert.True(existing); Assert.IsType<SqliteException>(error); Assert.Null(locked);
    }
    [Fact]
    public async Task CsvLabels()
    {
        Setup(); var vm = new LapCompareViewModel(laps, root, l => Task.FromResult(Full()));
        Assert.True(await vm.LoadLapAsync(lap));
        var second = new Session { StartedUtc = DateTime.UtcNow, TrackName = "test", TrackConfig = "oval", CarPath = "car", TrackLengthMeters = 1000 };
        sessions.Insert(second);
        var other = new Lap { SessionId = second.Id, LapNumber = 1, LapTimeSeconds = 100, Validity = LapValidity.Valid, CapturedUtc = DateTime.UtcNow, BlobPath = "laps/other.pwtb", SampleCount = 101, Label = "Second day" };
        laps.Insert(other); Assert.True(await vm.LoadLapAsync(other));
        var columns = Pitwall.Core.Export.CsvExporter.ExportMultiLap(vm.LoadedLaps.Select(l => (l.Label, l.Data)).ToList(), vm.GetReferenceLap()!.Data).Split('\n')[0].Trim().Split(',');
        Assert.Equal(columns.Length, columns.Distinct().Count());
    }
    [Fact]
    public async Task LatestTickDuringSave()
    {
        var client = new Latest();
        using var blocked = new ManualResetEventSlim(); using var resume = new ManualResetEventSlim();
        var seen = new System.Collections.Concurrent.ConcurrentQueue<double>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var capture = new TelemetryCaptureService(client, s => 1, (_, _) => { }, (session, lap) =>
        {
            blocked.Set(); resume.Wait(3000); return new Lap { Id = 1, SessionId = 1, LapNumber = 1 };
        });
        capture.LiveSample += (_, e) => { seen.Enqueue(e.Sample.SessionTime); if (e.Sample.SessionTime >= 130) done.TrySetResult(); };
        capture.Start();
        Assert.True(blocked.Wait(3000)); var count = seen.Count;
        for (int i = 101; i <= 130; i++) { Volatile.Write(ref client.available, i); SpinWait.SpinUntil(() => seen.Contains((double)i), 50); }
        var whileSaving = seen.Count - count;
        resume.Set(); await done.Task.WaitAsync(TimeSpan.FromSeconds(3)); await capture.StopAsync();
        Assert.True(whileSaving >= 25); Assert.Contains(130d, seen);
    }
    [Fact]
    public void LockedDeletion()
    {
        Setup(); var path = root.ResolveBlobPath(lap.BlobPath);
        using (var handle = File.OpenRead(path)) { laps.Delete(lap); }
        Assert.Null(laps.Get(lap.Id)); Assert.True(File.Exists(path));
        var copy = dir + "-copy";
        try
        {
            root.CopyTo(copy);
            Assert.False(File.Exists(Path.Combine(copy, lap.BlobPath))); root.PurgeExpired(); Assert.False(File.Exists(path));
        }
        finally { if (Directory.Exists(copy)) Directory.Delete(copy, true); }

    }
    [Fact]
    public async Task DriverSwap()
    {
        var client = new Latest { Swap = true }; client.available = 100;
        var drivers = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var capture = new TelemetryCaptureService(client, s => { drivers.Enqueue(s.DriverName); return drivers.Count; }, (_, _) => { }, (session, lap) => new Lap { Id = 1, SessionId = session.Id, LapNumber = 1 });
        capture.LiveSample += (_, e) => { if (e.Sample.SessionTime == 100) captured.TrySetResult(); };
        capture.Start(); await captured.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal("B", capture.CurrentSession?.DriverName); Assert.Equal(new[] { "A", "B" }, drivers);
        await capture.StopAsync();
    }
    class Latest : IIrsdkClient
    {
        public bool Swap;
        public int available = 100;
        int frame = -1;
        public bool IsConnected { get; private set; }
        public bool TryConnect() => IsConnected = true;
        public bool IsSimActive() => IsConnected;
        public void Disconnect() => IsConnected = false;
        public void Dispose() => Disconnect();
        const string Info = "WeekendInfo:\n  TrackName: Test\n  TrackLength: 1.0 km\nDriverInfo:\n  DriverCarIdx: 0\n  Drivers:\n  - CarIdx: 0\n    CarPath: custom\n    UserName: ";
        public string SessionInfoYaml => !Swap || frame < 50 ? Info + "A" : Info + "B";
        public bool WaitForData(int timeoutMs = 32)
        {
            if (frame < 100) { frame++; return true; }
            int next = Volatile.Read(ref available);
            if (frame == next) { Thread.Sleep(1); return false; }
            frame = next; return true;
        }
        public bool TryGetVar(string name, out IrsdkClient.VarEntry entry) { entry = default; return false; }
        public float GetFloat(string name) => name switch { "LapDistPct" => (frame % 100) / 100f, "LapLastLapTime" => frame >= 100 ? 100 : -1, "Speed" => 10, _ => 0 };
        public double GetDouble(string name) => name == "SessionTime" ? frame : 0;
        public int GetInt(string name) => name switch { "Lap" => 1 + frame / 100, "PlayerTrackSurface" => 3, _ => 0 };
        public bool GetBool(string name) => false;
    }
}

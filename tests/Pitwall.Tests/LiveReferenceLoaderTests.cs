using Microsoft.Data.Sqlite;
using Pitwall.App.Infrastructure;
using Pitwall.Core.Models;
using Pitwall.Storage;

namespace Pitwall.Tests;

public sealed class LiveReferenceLoaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pitwall-reference-tests-" + Guid.NewGuid().ToString("N"));
    private readonly SessionRepository _sessions;
    private readonly LapRepository _laps;

    public LiveReferenceLoaderTests()
    {
        var root = new PitwallDataRoot(_folder);
        root.EnsureSchema();
        _sessions = new SessionRepository(root);
        _laps = new LapRepository(root);
    }

    private Session AddSession()
    {
        var session = new Session { StartedUtc = DateTime.UtcNow, TrackName = "bristol", CarPath = "mustang" };
        _sessions.Insert(session);
        return session;
    }

    private Lap AddLap(Session session, float seconds)
    {
        var lap = new Lap { SessionId = session.Id, LapNumber = _laps.GetForSession(session.Id).Count + 1,
            LapTimeSeconds = seconds, Validity = LapValidity.Valid, CapturedUtc = DateTime.UtcNow,
            BlobPath = "unused.pwtb", SampleCount = 101, AvgSpeedMps = 50, MaxSpeedMps = 50 };
        _laps.Insert(lap);
        return lap;
    }

    private static TelemetrySample[] Samples(Lap lap) => Enumerable.Range(0, 101).Select(i =>
        new TelemetrySample(100 + lap.LapTimeSeconds * i / 100.0, lap.LapTimeSeconds * i / 100,
            i / 100f, 0, 0, 0, 50, 1, 0, 1, 0, 3, 6000, 0, 0, 0, (byte)TrackSurface.OnTrack)).ToArray();

    [Fact]
    public async Task Switching_to_session_best_loads_that_sessions_fastest_and_keeps_it_after_a_slower_lap()
    {
        var earlier = AddSession();
        var allTime = AddLap(earlier, 80);
        var current = AddSession();
        var best = AddLap(current, 90);
        var loader = new LiveReferenceLoader(_laps, lap => Task.FromResult(Samples(lap)));

        Assert.True(await loader.ReloadAsync(current, DeltaReference.AllTimeBest));
        Assert.Equal(allTime.Id, loader.Reference!.ReferenceLapId);
        Assert.True(await loader.ReloadAsync(current, DeltaReference.SessionBest));
        Assert.Equal(best.Id, loader.Reference!.ReferenceLapId);

        var slower = AddLap(current, 95);
        Assert.True(await loader.ReloadAsync(current, DeltaReference.SessionBest, slower, Samples(slower)));
        Assert.Equal(best.Id, loader.Reference!.ReferenceLapId);
        Assert.Equal(90f, loader.Reference.ReferenceLapTime);
    }

    [Fact]
    public async Task Marking_changing_unmarking_and_deleting_references_are_reflected_on_reload()
    {
        var session = AddSession();
        var a = AddLap(session, 90);
        var b = AddLap(session, 91);
        var loader = new LiveReferenceLoader(_laps, lap => Task.FromResult(Samples(lap)));
        _laps.SetReference(a.Id, true);
        await loader.ReloadAsync(session, DeltaReference.MarkedReference);
        Assert.Equal(a.Id, loader.Reference!.ReferenceLapId);
        _laps.SetReference(b.Id, true);
        await loader.ReloadAsync(session, DeltaReference.MarkedReference);
        Assert.Equal(b.Id, loader.Reference!.ReferenceLapId);
        _laps.SetReference(b.Id, false);
        await loader.ReloadAsync(session, DeltaReference.MarkedReference);
        Assert.Null(loader.Reference);
        _laps.SetReference(a.Id, true);
        await loader.ReloadAsync(session, DeltaReference.MarkedReference);
        _laps.Delete(a);
        await loader.ReloadAsync(session, DeltaReference.MarkedReference);
        Assert.Null(loader.Reference);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_superseded_load_or_failure_cannot_replace_the_new_sessions_reference(bool failOldLoad)
    {
        var a = AddSession();
        var lapA = AddLap(a, 90);
        var b = AddSession();
        var lapB = AddLap(b, 95);
        var oldRead = new TaskCompletionSource<TelemetrySample[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new LiveReferenceLoader(_laps, lap => lap.Id == lapA.Id ? oldRead.Task : Task.FromResult(Samples(lap)));
        var pendingA = loader.ReloadAsync(a, DeltaReference.SessionBest);
        Assert.True(await loader.ReloadAsync(b, DeltaReference.SessionBest));
        if (failOldLoad) oldRead.SetException(new IOException("old reference disappeared"));
        else oldRead.SetResult(Samples(lapA));
        Assert.False(await pendingA);
        Assert.Equal(lapB.Id, loader.Reference!.ReferenceLapId);
        Assert.DoesNotContain("Couldn't", loader.Description);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }
}

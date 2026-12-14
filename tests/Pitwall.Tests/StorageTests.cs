using Pitwall.Core.Models;
using Pitwall.Storage;
using Pitwall.Storage.Blobs;

namespace Pitwall.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pitwall-tests-" + Guid.NewGuid().ToString("N"));
    private readonly PitwallDataRoot _root;
    private readonly SessionRepository _sessions;
    private readonly LapRepository _laps;

    public StorageTests()
    {
        _root = new PitwallDataRoot(Path.Combine(_dir, "data"));
        _root.EnsureSchema();
        _sessions = new SessionRepository(_root);
        _laps = new LapRepository(_root);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private Session AddSession(string track = "bristol", string car = "mustang")
    {
        var s = new Session { StartedUtc = DateTime.UtcNow, TrackName = track, TrackConfig = "", CarName = car, CarPath = car };
        _sessions.Insert(s);
        return s;
    }

    private async Task<Lap> AddLap(Session s, int number, float time)
    {
        var blob = Path.Combine("laps", $"t_{s.Id}_{number}.pwtb");
        var samples = Enumerable.Range(0, 20)
            .Select(i => new TelemetrySample(i / 60.0, 0, i / 20f, 0, 0, 0, 40, 1, 0, 1, 0, 3, 6000, 0.5f, 0, 0, 3))
            .ToArray();
        await LapBlobCodec.WriteAsync(_root.ResolveBlobPath(blob), samples);
        var lap = new Lap { SessionId = s.Id, LapNumber = number, LapTimeSeconds = time, CapturedUtc = DateTime.UtcNow,
                            SectorTimes = new[] { time / 2, time / 2 }, BlobPath = blob, SampleCount = samples.Length };
        _laps.Insert(lap);
        return lap;
    }

    [Fact]
    public async Task Deleting_a_session_removes_its_laps_and_blob_files()
    {
        var s = AddSession();
        var lap = await AddLap(s, 1, 15f);
        Assert.True(File.Exists(_root.ResolveBlobPath(lap.BlobPath)));

        _sessions.Delete(s.Id);

        Assert.Null(_sessions.Get(s.Id));
        Assert.Null(_laps.Get(lap.Id));
        Assert.False(File.Exists(_root.ResolveBlobPath(lap.BlobPath)));
    }

    [Fact]
    public async Task Only_one_reference_lap_per_track_and_car()
    {
        var s1 = AddSession();
        var s2 = AddSession();
        var other = AddSession(car: "camaro");
        var a = await AddLap(s1, 1, 15f);
        var b = await AddLap(s2, 2, 14.9f);
        var c = await AddLap(other, 1, 15.2f);

        _laps.SetReference(a.Id, true);
        _laps.SetReference(c.Id, true);
        _laps.SetReference(b.Id, true);

        Assert.False(_laps.Get(a.Id)!.IsReference);
        Assert.True(_laps.Get(b.Id)!.IsReference);
        Assert.True(_laps.Get(c.Id)!.IsReference); // different car keeps its own reference
        Assert.Equal(b.Id, _laps.GetReferenceFor("bristol", "", "mustang")!.Id);
    }

    [Fact]
    public async Task Repair_recalculates_laps_saved_with_the_previous_laps_time()
    {
        // Laps recorded the old way: split at each crossing, but each stored with the lap before's time.
        var track = new Pitwall.Tests.SyntheticTrack { LapSpeeds = new double[] { 50, 50, 52, 47, 51 }, StartPct = 0.5 };
        var laps = Pitwall.Tests.SyntheticTrack.Run(new Pitwall.Core.Capture.LapTracker(), track.Ticks(laps: 4));
        var s = AddSession();
        var ids = new List<long>();
        for (var i = 0; i < laps.Count; i++)
        {
            var blob = Path.Combine("laps", $"old_{i}.pwtb");
            await LapBlobCodec.WriteAsync(_root.ResolveBlobPath(blob), laps[i].Samples);
            var wrongTime = i == 0 ? 0f : (float)(i >= 2 ? track.TrueLapTimes[i - 2] : 15f);
            var lap = new Lap { SessionId = s.Id, LapNumber = i, LapTimeSeconds = wrongTime, Validity = LapValidity.Valid,
                                CapturedUtc = DateTime.UtcNow, BlobPath = blob, SampleCount = laps[i].Samples.Length };
            _laps.Insert(lap);
            ids.Add(lap.Id);
        }
        Execute("UPDATE laps SET timing_version = 0");

        var result = await LapTimingRepair.RunAsync(_root);

        Assert.Equal(laps.Count, result.LapsRepaired);
        Assert.True(File.Exists(result.BackupPath));
        Assert.Equal(LapValidity.Incomplete, _laps.Get(ids[0])!.Validity); // started mid-lap
        for (var i = 1; i < laps.Count; i++)
        {
            var fixedLap = _laps.Get(ids[i])!;
            Assert.Equal(track.TrueLapTimes[i - 1], fixedLap.LapTimeSeconds, 3);
            Assert.Equal(LapValidity.Valid, fixedLap.Validity);
        }

        var again = await LapTimingRepair.RunAsync(_root);
        Assert.Equal(0, again.LapsRepaired); // runs once
    }

    private void Execute(string sql)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task Copying_the_data_folder_brings_sessions_laps_and_blobs()
    {
        var s = AddSession();
        var lap = await AddLap(s, 3, 15.1f);
        var target = Path.Combine(_dir, "moved");

        _root.CopyTo(target);

        var copy = new PitwallDataRoot(target);
        var copiedLap = new LapRepository(copy).Get(lap.Id);
        Assert.NotNull(new SessionRepository(copy).Get(s.Id));
        Assert.NotNull(copiedLap);
        Assert.True(File.Exists(copy.ResolveBlobPath(copiedLap!.BlobPath)));
        Assert.True(File.Exists(_root.ResolveBlobPath(lap.BlobPath))); // source untouched
    }

    [Fact]
    public async Task Share_export_and_import_round_trip()
    {
        var s = AddSession();
        s.TrackLengthMeters = 828f;
        var lap = await AddLap(s, 7, 14.85f);
        var service = new LapShareService(_root, _sessions, _laps);
        var file = Path.Combine(_dir, "lap.pwtshare");

        await service.ExportAsync(file, lap, s);
        var (importedSession, importedLap) = await service.ImportAsync(file);

        Assert.Equal(SessionType.Imported, importedSession.Type);
        Assert.Equal("bristol", importedSession.TrackName);
        Assert.Equal(828f, importedSession.TrackLengthMeters);
        Assert.Equal(7, importedLap.LapNumber);
        Assert.Equal(14.85f, importedLap.LapTimeSeconds);
        Assert.Equal(lap.SectorTimes, importedLap.SectorTimes);
        var samples = await LapBlobCodec.ReadAsync(_root.ResolveBlobPath(importedLap.BlobPath));
        Assert.Equal(20, samples.Length);
    }
}

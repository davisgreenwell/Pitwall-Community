using Microsoft.Data.Sqlite;
using Pitwall.Core.Capture;
using Pitwall.Core.Models;
using Pitwall.Storage;
using Pitwall.Storage.Blobs;

namespace Pitwall.Tests;

public sealed class FinalStorageTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pitwall-final-storage-" + Guid.NewGuid().ToString("N"));
    private readonly PitwallDataRoot _root;
    private readonly SessionRepository _sessions;
    private readonly LapRepository _laps;
    private readonly Session _session;

    public FinalStorageTests()
    {
        _root = new PitwallDataRoot(Path.Combine(_directory, "data"));
        _root.EnsureSchema();
        _sessions = new SessionRepository(_root);
        _laps = new LapRepository(_root);
        _session = new Session { StartedUtc = DateTime.UtcNow, TrackName = "track", TrackLengthMeters = 1000,
            CarPath = "car", CarName = "car", Type = SessionType.Practice };
        _sessions.Insert(_session);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    private static TelemetrySample[] Samples(bool unavailable = false, float speed = 40) =>
        Enumerable.Range(0, 25).Select(i => new TelemetrySample(i / 60.0, unavailable ? -1 : i / 60f,
            unavailable ? -1 : i / 24f, 0, 0, 0, speed, 1, 0, 1, 0, -1, 6000, 0, 0, 0,
            unavailable ? (byte)TrackSurface.NotInWorld : (byte)TrackSurface.OnTrack)).ToArray();

    private async Task<Lap> AddLap(string name, TelemetrySample[]? samples = null, int number = 1)
    {
        samples ??= Samples();
        var relative = Path.Combine("laps", name + ".pwtb");
        await LapBlobCodec.WriteAsync(_root.ResolveBlobPath(relative), samples);
        var lap = new Lap { SessionId = _session.Id, LapNumber = number, LapTimeSeconds = 30,
            CapturedUtc = DateTime.UtcNow, BlobPath = relative, SampleCount = samples.Length };
        _laps.Insert(lap);
        return lap;
    }

    private void Execute(string sql)
    {
        using var connection = _root.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private int TimingVersion(long id)
    {
        using var connection = _root.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT timing_version FROM laps WHERE id = @id";
        command.Parameters.AddWithValue("@id", id);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private Task Export(string target, Lap lap, CancellationToken ct = default) =>
        LapShareCodec.ExportAsync(target, lap, _session, _root.ResolveBlobPath(lap.BlobPath), ct);

    [Fact]
    public async Task Failed_export_preserves_the_previous_share_and_leaves_no_temporary_files()
    {
        var lap = await AddLap("missing");
        File.Delete(_root.ResolveBlobPath(lap.BlobPath));
        var target = Path.Combine(_directory, "reference.pwtshare");
        File.WriteAllText(target, "previous reference share");
        await Assert.ThrowsAsync<FileNotFoundException>(() => Export(target, lap));
        Assert.Equal("previous reference share", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(_directory, ".pitwall-share-*.tmp"));
    }

    [Fact]
    public async Task Export_cannot_overwrite_the_lap_telemetry_it_is_exporting()
    {
        var lap = await AddLap("source");
        var source = _root.ResolveBlobPath(lap.BlobPath);
        var original = await File.ReadAllBytesAsync(source);
        await Assert.ThrowsAsync<IOException>(() => Export(source, lap));
        Assert.Equal(original, await File.ReadAllBytesAsync(source));
        Assert.Equal(25, (await LapBlobCodec.ReadAsync(source)).Length);
    }

    [Fact]
    public async Task Cancelled_export_preserves_an_existing_share()
    {
        var lap = await AddLap("cancelled");
        var target = Path.Combine(_directory, "reference.pwtshare");
        File.WriteAllText(target, "previous share");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Export(target, lap, cancellation.Token));
        Assert.Equal("previous share", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(_directory, ".pitwall-share-*.tmp"));
    }

    [Fact]
    public async Task Export_rejects_metadata_whose_encoded_size_exceeds_the_import_limit()
    {
        var lap = await AddLap("long-metadata");
        var text = new string('\u2603', 4096);
        _session.TrackName = _session.TrackConfig = _session.CarName = _session.CarPath = _session.DriverName = text;
        lap.Label = text;
        var target = Path.Combine(_directory, "reference.pwtshare");
        File.WriteAllText(target, "previous share");
        await Assert.ThrowsAsync<InvalidDataException>(() => Export(target, lap));
        Assert.Equal("previous share", File.ReadAllText(target));
    }

    [Fact]
    public async Task Export_rejects_sample_data_that_the_importer_cannot_accept()
    {
        var lap = await AddLap("nonfinite", Samples(speed: float.NaN));
        var target = Path.Combine(_directory, "reference.pwtshare");
        File.WriteAllText(target, "previous share");
        await Assert.ThrowsAsync<InvalidDataException>(() => Export(target, lap));
        Assert.Equal("previous share", File.ReadAllText(target));
    }

    [Fact]
    public async Task Simulator_unavailable_position_and_time_sentinels_still_share_successfully()
    {
        var lap = await AddLap("unavailable", Samples(unavailable: true));
        lap.Validity = LapValidity.Incomplete;
        var target = Path.Combine(_directory, "unavailable.pwtshare");
        await Export(target, lap);
        var sharing = new LapShareService(_root, _sessions, _laps);
        var imported = await sharing.ImportAsync(target);
        var samples = await LapBlobCodec.ReadAsync(_root.ResolveBlobPath(imported.Lap.BlobPath));
        Assert.Equal(LapValidity.Incomplete, imported.Lap.Validity);
        Assert.All(samples, sample =>
        {
            Assert.Equal(-1f, sample.LapTime);
            Assert.Equal(-1f, sample.LapDistPct);
            Assert.Equal(-1, sample.Gear);
            Assert.Equal((byte)TrackSurface.NotInWorld, sample.TrackSurface);
        });
    }

    [Fact]
    public async Task Deletion_uses_the_persisted_blob_path_and_stale_deletion_cannot_remove_another_lap()
    {
        var first = await AddLap("first");
        var other = await AddLap("other");
        var firstPath = _root.ResolveBlobPath(first.BlobPath);
        first.BlobPath = other.BlobPath;
        _laps.Delete(first);
        Assert.False(File.Exists(firstPath));
        Assert.True(File.Exists(_root.ResolveBlobPath(other.BlobPath)));
        _laps.Delete(first);
        Assert.NotNull(_laps.Get(other.Id));
        Assert.True(File.Exists(_root.ResolveBlobPath(other.BlobPath)));
    }

    [Fact]
    public async Task Read_only_blob_cleanup_does_not_fail_after_the_lap_and_annotations_are_deleted()
    {
        var lap = await AddLap("readonly");
        var annotations = new AnnotationRepository(_root);
        annotations.Insert(new LapAnnotation { LapId = lap.Id, LapDistPct = 0.5f, Text = "brake", CreatedUtc = DateTime.UtcNow });
        var path = _root.ResolveBlobPath(lap.BlobPath);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            _laps.Delete(lap);
            Assert.Null(_laps.Get(lap.Id));
            Assert.Empty(annotations.GetForLap(lap.Id));
        }
        finally { if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public void Blob_cleanup_cannot_delete_the_database_or_throw_on_a_malformed_stored_path()
    {
        _root.DeleteBlob(_root.DatabasePath);
        _root.DeleteBlob("invalid\0blob.pwtb");
        Assert.True(File.Exists(_root.DatabasePath));
        Assert.NotNull(_sessions.Get(_session.Id));
    }

    [Fact]
    public async Task Timing_repair_keeps_locked_blobs_pending_without_creating_unnecessary_backups()
    {
        var lap = await AddLap("locked");
        Execute("UPDATE laps SET timing_version = 0");
        LapTimingRepair.Result first;
        using (var locked = new FileStream(_root.ResolveBlobPath(lap.BlobPath), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            first = await LapTimingRepair.RunAsync(_root);
            Assert.Equal(0, first.LapsRepaired);
            Assert.Null(first.BackupPath);
            Assert.Equal(0, TimingVersion(lap.Id));
        }
        Assert.Empty(Directory.GetFiles(_root.RootPath, "pitwall.before-lap-repair-*.db"));
        var retry = await LapTimingRepair.RunAsync(_root);
        Assert.Equal(1, retry.LapsRepaired);
        Assert.Equal(PitwallDataRoot.CurrentTimingVersion, TimingVersion(lap.Id));
        Assert.True(File.Exists(retry.BackupPath));
    }

    [Fact]
    public async Task Timing_repair_rolls_back_all_updates_in_a_session_if_one_update_fails()
    {
        var first = await AddLap("first", number: 1);
        var second = await AddLap("second", number: 2);
        Execute("UPDATE laps SET timing_version = 0");
        Execute($"CREATE TRIGGER reject_repair BEFORE UPDATE OF timing_version ON laps WHEN OLD.id = {second.Id} BEGIN SELECT RAISE(ABORT, 'forced repair failure'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => LapTimingRepair.RunAsync(_root));
        Assert.Equal(0, TimingVersion(first.Id));
        Assert.Equal(0, TimingVersion(second.Id));
        Assert.Equal(30f, _laps.Get(first.Id)!.LapTimeSeconds);
        var firstBackup = Assert.Single(Directory.GetFiles(_root.RootPath, "pitwall.before-lap-repair-*.db"));
        var originalBackup = await File.ReadAllBytesAsync(firstBackup);
        Execute("DROP TRIGGER reject_repair");
        var retry = await LapTimingRepair.RunAsync(_root);
        Assert.Equal(2, retry.LapsRepaired);
        Assert.NotEqual(firstBackup, retry.BackupPath);
        Assert.Equal(originalBackup, await File.ReadAllBytesAsync(firstBackup));
    }

    [Fact]
    public async Task Timing_repair_uses_already_repaired_neighbours_when_retrying_a_lap()
    {
        // Neighbouring crossing ticks use a different speed from the lap's own boundary ticks.
        var before = new TelemetrySample(-0.01, 0, 0.995f, 0, 0, 0, 40, 1, 0, 1, 0, 3, 6000, 0, 0, 0, 3);
        var own = Enumerable.Range(0, 25).Select(i => new TelemetrySample(i / 60.0, 0, 0.003f + i / 24f * 0.994f,
            0, 0, 0, 40, 1, 0, 1, 0, 3, 6000, 0, 0, 0, 3)).ToArray();
        var after = new TelemetrySample(own[^1].SessionTime + 0.01, 0, 0.004f, 0, 0, 0, 40, 1, 0, 1, 0, 3, 6000, 0, 0, 0, 3);
        await AddLap("before", Enumerable.Repeat(before, 10).ToArray(), number: 1);
        var middle = await AddLap("middle", own, number: 2);
        await AddLap("after", Enumerable.Repeat(after, 10).ToArray(), number: 3);
        Execute($"UPDATE laps SET timing_version = 0 WHERE id = {middle.Id}");
        var expected = LapTiming.EstimateLapTime(own, before, after);
        Assert.NotEqual(expected, LapTiming.EstimateLapTime(own, null, null));
        Assert.Equal(1, (await LapTimingRepair.RunAsync(_root)).LapsRepaired);
        Assert.Equal(expected, _laps.Get(middle.Id)!.LapTimeSeconds);
    }

    [Fact]
    public async Task Legacy_import_timing_migration_preserves_metadata_time_and_unknown_cleanliness()
    {
        var lap = await AddLap("imported");
        Execute($"UPDATE sessions SET session_type = {(int)SessionType.Imported}; UPDATE laps SET timing_version = 0;");
        var result = await LapTimingRepair.RunAsync(_root);
        var repaired = _laps.Get(lap.Id)!;
        Assert.Equal(1, result.LapsRepaired);
        Assert.Equal(30f, repaired.LapTimeSeconds);
        Assert.Equal(LapValidity.Invalid, repaired.Validity);
        Assert.Null(_laps.GetFastestForSession(_session.Id));
    }
}

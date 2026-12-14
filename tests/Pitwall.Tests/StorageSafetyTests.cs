using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Pitwall.Core.Models;
using Pitwall.Storage;
using Pitwall.Storage.Blobs;

namespace Pitwall.Tests;

public sealed class StorageSafetyTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pitwall-storage-safety-" + Guid.NewGuid().ToString("N"));
    private readonly PitwallDataRoot _root;
    private readonly SessionRepository _sessions;
    private readonly LapRepository _laps;
    private readonly LapShareService _sharing;

    public StorageSafetyTests()
    {
        _root = new PitwallDataRoot(Path.Combine(_directory, "source"));
        _root.EnsureSchema();
        _sessions = new SessionRepository(_root);
        _laps = new LapRepository(_root);
        _sharing = new LapShareService(_root, _sessions, _laps);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    private static TelemetrySample Sample(double time, float pct, float speed = 40) =>
        new(time, (float)time, pct, 0, 0, 0, speed, 1, 0, 1, 0, 3, 6000, 0, 0, 0, 3);

    private static TelemetrySample[] Samples(float speed = 40) =>
        Enumerable.Range(0, 20).Select(i => Sample(i / 60.0, i / 19f, speed)).ToArray();

    private Session Session()
    {
        var session = new Session { StartedUtc = DateTime.UtcNow, TrackName = "track", CarPath = "car", CarName = "car", TrackLengthMeters = 1000 };
        _sessions.Insert(session);
        return session;
    }

    private async Task<Lap> Lap(Session session, string name, float time = 30, LapValidity validity = LapValidity.Valid)
    {
        var relative = Path.Combine("laps", name + ".pwtb");
        await LapBlobCodec.WriteAsync(_root.ResolveBlobPath(relative), Samples());
        var lap = new Lap { SessionId = session.Id, LapNumber = 1, CapturedUtc = DateTime.UtcNow,
            BlobPath = relative, LapTimeSeconds = time, Validity = validity, SampleCount = 20 };
        _laps.Insert(lap);
        return lap;
    }

    private static LapShareCodec.ShareMetadata Metadata(LapValidity? validity = LapValidity.Valid) => new()
    {
        TrackName = "track", CarName = "car", CarPath = "car", TrackLengthMeters = 1000,
        LapTimeSeconds = 30, Validity = validity
    };

    private async Task<string> Share(TelemetrySample[]? samples = null, LapShareCodec.ShareMetadata? metadata = null)
    {
        var blob = Path.Combine(_directory, "input.pwtb");
        await LapBlobCodec.WriteAsync(blob, samples ?? Samples());
        return ShareBytes(await File.ReadAllBytesAsync(blob), JsonSerializer.Serialize(metadata ?? Metadata()));
    }

    private string ShareBytes(byte[] blob, string metadata)
    {
        var path = Path.Combine(_directory, "input.pwtshare");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var output = archive.CreateEntry("metadata.json", CompressionLevel.SmallestSize).Open())
            output.Write(Encoding.UTF8.GetBytes(metadata));
        using (var output = archive.CreateEntry("samples.pwtb", CompressionLevel.SmallestSize).Open())
            output.Write(blob);
        return path;
    }

    private static byte[] Header(uint count, bool gzip = false)
    {
        var header = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(header, LapBlobCodec.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), LapBlobCodec.CurrentVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)(gzip ? 1 : 0));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), count);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), (ushort)Marshal.SizeOf<TelemetrySample>());
        return header;
    }

    private void Execute(string sql)
    {
        using var connection = _root.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void AssertNoImportState()
    {
        Assert.Empty(_sessions.GetAll());
        Assert.Empty(Directory.GetFiles(_root.BlobsPath));
    }

    [Theory]
    [InlineData(LapValidity.OffTrack)]
    [InlineData(LapValidity.Incomplete)]
    [InlineData(LapValidity.Incident)]
    [InlineData(LapValidity.Spin)]
    [InlineData(LapValidity.OutLap)]
    public async Task Sharing_preserves_invalid_lap_status_and_excludes_it_from_best_laps(LapValidity validity)
    {
        var session = Session();
        var lap = await Lap(session, "invalid", validity: validity);
        var file = Path.Combine(_directory, "invalid.pwtshare");
        await _sharing.ExportAsync(file, lap, session);
        var imported = await _sharing.ImportAsync(file);
        Assert.Equal(validity, imported.Lap.Validity);
        Assert.Null(_laps.GetFastestFor("track", "", "car"));
        Assert.Null(_laps.GetFastestForSession(imported.Session.Id));
    }

    [Fact]
    public async Task Legacy_share_without_validity_is_not_promoted_to_a_clean_lap()
    {
        var blob = Path.Combine(_directory, "legacy.pwtb");
        await LapBlobCodec.WriteAsync(blob, Samples());
        var file = ShareBytes(await File.ReadAllBytesAsync(blob), "{\"TrackName\":\"track\",\"CarPath\":\"car\",\"LapTimeSeconds\":30}");
        var imported = await _sharing.ImportAsync(file);
        Assert.Equal(LapValidity.Invalid, imported.Lap.Validity);
        Assert.Null(_laps.GetFastestFor("track", "", "car"));
        Assert.Equal(20, (await LapBlobCodec.ReadAsync(_root.ResolveBlobPath(imported.Lap.BlobPath))).Length);
    }

    [Theory]
    [InlineData(uint.MaxValue)]
    [InlineData(10_000_000u)]
    [InlineData((uint)LapBlobCodec.MaxSampleCount + 1)]
    public async Task Tiny_blob_with_large_or_wrapping_count_is_rejected_before_allocation(uint count)
    {
        var file = Path.Combine(_directory, "count.pwtb");
        await File.WriteAllBytesAsync(file, Header(count));
        await Assert.ThrowsAsync<InvalidDataException>(() => LapBlobCodec.ReadAsync(file));
        var share = ShareBytes(Header(count), JsonSerializer.Serialize(Metadata()));
        await Assert.ThrowsAsync<InvalidDataException>(() => _sharing.ImportAsync(share));
        AssertNoImportState();
    }

    [Fact]
    public async Task Gzip_payload_larger_than_its_declared_count_is_rejected()
    {
        var file = Path.Combine(_directory, "extra.pwtb");
        await LapBlobCodec.WriteAsync(file, Samples());
        var bytes = await File.ReadAllBytesAsync(file);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 19);
        await File.WriteAllBytesAsync(file, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => LapBlobCodec.ReadAsync(file));
    }

    [Fact]
    public async Task Gzip_decompression_bomb_stops_at_the_small_declared_payload()
    {
        var file = Path.Combine(_directory, "bomb.pwtb");
        await using (var output = File.Create(file))
        {
            await output.WriteAsync(Header(20, gzip: true));
            await using var gzip = new GZipStream(output, CompressionLevel.SmallestSize);
            var zeros = new byte[64 * 1024];
            for (var i = 0; i < 128; i++) await gzip.WriteAsync(zeros);
        }
        Assert.True(new FileInfo(file).Length < 64 * 1024);
        await Assert.ThrowsAsync<InvalidDataException>(() => LapBlobCodec.ReadAsync(file));
    }

    [Fact]
    public async Task Maximum_supported_capture_round_trips_without_being_rejected()
    {
        var samples = Enumerable.Range(0, LapBlobCodec.MaxSampleCount)
            .Select(i => Sample(i / 60.0, i / (float)(LapBlobCodec.MaxSampleCount - 1))).ToArray();
        var file = Path.Combine(_directory, "maximum.pwtb");
        await LapBlobCodec.WriteAsync(file, samples);
        var read = await LapBlobCodec.ReadAsync(file);
        Assert.Equal(samples.Length, read.Length);
        Assert.Equal(samples[^1].SessionTime, read[^1].SessionTime);
        Assert.Equal(1f, read[^1].LapDistPct);
    }

    [Fact]
    public async Task Oversized_zip_blob_is_rejected_even_when_it_compresses_to_a_small_file()
    {
        var share = ShareBytes(new byte[LapBlobCodec.MaxBlobBytes + 1], JsonSerializer.Serialize(Metadata()));
        Assert.True(new FileInfo(share).Length < 64 * 1024);
        await Assert.ThrowsAsync<InvalidDataException>(() => _sharing.ImportAsync(share));
        AssertNoImportState();
    }

    [Fact]
    public async Task Oversized_metadata_is_rejected_before_deserialization()
    {
        var file = ShareBytes(Header(20), "{\"Label\":\"" + new string('x', 64 * 1024) + "\"}");
        await Assert.ThrowsAsync<InvalidDataException>(() => _sharing.ImportAsync(file));
        AssertNoImportState();
    }

    [Fact]
    public async Task Archive_with_extra_entries_is_rejected_before_processing_metadata()
    {
        var share = await Share();
        using (var archive = ZipFile.Open(share, ZipArchiveMode.Update)) archive.CreateEntry("unexpected.txt");
        await Assert.ThrowsAsync<InvalidDataException>(() => _sharing.ImportAsync(share));
        AssertNoImportState();
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(-1f)]
    public async Task Invalid_sample_values_are_rejected_before_persistence(float speed)
    {
        var share = await Share(Samples(speed));
        await Assert.ThrowsAsync<InvalidDataException>(() => _sharing.ImportAsync(share));
        AssertNoImportState();
    }

    [Fact]
    public async Task Unordered_sample_timestamps_are_rejected()
    {
        var samples = Samples();
        samples[5] = Sample(0, 0.2f);
        var share = await Share(samples);
        await Assert.ThrowsAsync<InvalidDataException>(() => _sharing.ImportAsync(share));
        AssertNoImportState();
    }

    [Fact]
    public async Task Unknown_validity_metadata_is_rejected()
    {
        var share = await Share(metadata: Metadata((LapValidity)999));
        await Assert.ThrowsAsync<InvalidDataException>(() => _sharing.ImportAsync(share));
        AssertNoImportState();
    }

    [Fact]
    public async Task Failed_lap_insert_rolls_back_the_session_and_removes_its_blob()
    {
        Execute("CREATE TRIGGER reject_import BEFORE INSERT ON laps BEGIN SELECT RAISE(ABORT, 'forced lap failure'); END;");
        var share = await Share();
        await Assert.ThrowsAsync<SqliteException>(() => _sharing.ImportAsync(share));
        AssertNoImportState();
        Execute("DROP TRIGGER reject_import");
        var imported = await _sharing.ImportAsync(share);
        Assert.Single(_sessions.GetAll());
        Assert.Single(_laps.GetForSession(imported.Session.Id));
        Assert.Single(Directory.GetFiles(_root.BlobsPath));
    }

    [Fact]
    public async Task Interrupted_copy_is_not_usable_at_startup_and_can_be_retried()
    {
        var session = Session();
        var first = await Lap(session, "a");
        var second = await Lap(session, "b");
        var target = Path.Combine(_directory, "destination");
        using (var locked = new FileStream(_root.ResolveBlobPath(second.BlobPath), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => _root.CopyTo(target));
            Assert.True(PitwallDataRoot.ContainsIncompleteCopy(target));
            Assert.False(PitwallDataRoot.ContainsData(target));
            Assert.False(File.Exists(Path.Combine(target, "pitwall.db")));
            Assert.Single(Directory.GetFiles(target, "a.pwtb", SearchOption.AllDirectories));
            Assert.Throws<InvalidDataException>(() => new PitwallDataRoot(target).EnsureSchema());
        }
        _root.CopyTo(target);
        Assert.True(PitwallDataRoot.ContainsData(target));
        Assert.False(PitwallDataRoot.ContainsIncompleteCopy(target));
        var copied = new PitwallDataRoot(target);
        Assert.Equal(2, new LapRepository(copied).GetForSession(session.Id).Count);
        foreach (var lap in new[] { first, second })
        {
            Assert.Equal(20, (await LapBlobCodec.ReadAsync(copied.ResolveBlobPath(lap.BlobPath))).Length);
            Assert.True(File.Exists(_root.ResolveBlobPath(lap.BlobPath)));
        }
    }

    [Fact]
    public async Task Copy_collision_preserves_existing_file_and_retry_completes_after_it_is_removed()
    {
        var session = Session();
        var lap = await Lap(session, "a");
        var target = Path.Combine(_directory, "destination");
        Directory.CreateDirectory(Path.Combine(target, "laps"));
        var collision = Path.Combine(target, lap.BlobPath);
        File.WriteAllText(collision, "unrelated existing file");
        Assert.Throws<IOException>(() => _root.CopyTo(target));
        Assert.Equal("unrelated existing file", File.ReadAllText(collision));
        Assert.False(PitwallDataRoot.ContainsData(target));
        File.Delete(collision);
        _root.CopyTo(target);
        Assert.True(PitwallDataRoot.ContainsData(target));
        Assert.Equal(20, (await LapBlobCodec.ReadAsync(collision)).Length);
    }

    [Fact]
    public async Task Copy_reuses_verified_blobs_after_a_real_partial_promotion()
    {
        var session = Session();
        var lap = await Lap(session, "promoted");
        var maps = Path.Combine(_root.RootPath, "TrackMaps");
        Directory.CreateDirectory(maps);
        File.WriteAllText(Path.Combine(maps, "track.kml"), "track map fixture");
        var target = Path.Combine(_directory, "destination");
        Directory.CreateDirectory(target);
        var blockedMaps = Path.Combine(target, "TrackMaps");
        File.WriteAllText(blockedMaps, "blocks creation of the map directory");
        Assert.ThrowsAny<IOException>(() => _root.CopyTo(target));
        Assert.True(File.Exists(Path.Combine(target, lap.BlobPath)));
        Assert.False(File.Exists(Path.Combine(target, "pitwall.db")));
        Assert.False(PitwallDataRoot.ContainsData(target));
        File.Delete(blockedMaps);
        _root.CopyTo(target);
        Assert.True(PitwallDataRoot.ContainsData(target));
        Assert.Equal("track map fixture", File.ReadAllText(Path.Combine(target, "TrackMaps", "track.kml")));
        Assert.Equal(20, (await LapBlobCodec.ReadAsync(Path.Combine(target, lap.BlobPath))).Length);
    }

    [Fact]
    public async Task Copy_rewrites_legacy_absolute_blob_paths_only_in_the_destination()
    {
        var session = Session();
        var lap = await Lap(session, "absolute");
        var absolute = _root.ResolveBlobPath(lap.BlobPath);
        using (var connection = _root.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE laps SET blob_path = @path WHERE id = @id";
            command.Parameters.AddWithValue("@path", absolute);
            command.Parameters.AddWithValue("@id", lap.Id);
            command.ExecuteNonQuery();
        }
        var target = Path.Combine(_directory, "destination");
        _root.CopyTo(target);
        var copy = new PitwallDataRoot(target);
        var copiedLap = new LapRepository(copy).Get(lap.Id)!;
        Assert.False(Path.IsPathRooted(copiedLap.BlobPath));
        Assert.True(File.Exists(copy.ResolveBlobPath(copiedLap.BlobPath)));
        Assert.Equal(absolute, _laps.Get(lap.Id)!.BlobPath);
    }

    [Fact]
    public void Blob_deletion_cannot_escape_to_a_sibling_with_the_same_prefix()
    {
        var sibling = _root.RootPath + "-extra";
        Directory.CreateDirectory(sibling);
        var file = Path.Combine(sibling, "keep.pwtb");
        File.WriteAllText(file, "keep");
        _root.DeleteBlob(file);
        _root.DeleteBlob(Path.GetRelativePath(_root.RootPath, file));
        Assert.True(File.Exists(file));
        var owned = Path.Combine(_root.BlobsPath, "delete.pwtb");
        File.WriteAllText(owned, "delete");
        _root.DeleteBlob(Path.Combine("laps", ".", "delete.pwtb"));
        Assert.False(File.Exists(owned));
    }

    [Fact]
    public async Task Session_best_query_ignores_other_sessions_invalid_laps_and_zero_times()
    {
        var session = Session();
        var best = await Lap(session, "best", time: 30);
        await Lap(session, "slower", time: 35);
        await Lap(session, "invalid", time: 20, validity: LapValidity.OffTrack);
        await Lap(session, "zero", time: 0);
        await Lap(Session(), "other", time: 10);
        Assert.Equal(best.Id, _laps.GetFastestForSession(session.Id)!.Id);
    }
}

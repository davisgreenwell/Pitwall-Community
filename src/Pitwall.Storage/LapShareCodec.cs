using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Pitwall.Core.Models;
using Pitwall.Storage.Blobs;

namespace Pitwall.Storage;

/// <summary>
/// Exports a lap + metadata to a .pwtshare file (zip containing metadata.json + the blob).
/// Users can trade reference laps without needing the full database.
/// </summary>
public static class LapShareCodec
{
    private const string MetadataEntry = "metadata.json";
    private const string BlobEntry = "samples.pwtb";

    public sealed class ShareMetadata
    {
        public string? TrackName { get; set; }
        public string? TrackConfig { get; set; }
        public string? CarName { get; set; }
        public string? CarPath { get; set; }
        public float LapTimeSeconds { get; set; }
        public string? DriverName { get; set; }
        public int DriverIRating { get; set; }
        public string? Label { get; set; }
        public DateTime CapturedUtc { get; set; }
        public float[] SectorTimes { get; set; } = Array.Empty<float>();
        // Added after the first release; older share files read these as 0.
        public int LapNumber { get; set; }
        public float TrackLengthMeters { get; set; }
        // Older files have no status. Their incident history cannot be recovered from samples.
        public LapValidity? Validity { get; set; }
    }

    public static async Task ExportAsync(string outputPath, Lap lap, Session session, string blobFullPath, CancellationToken ct = default, bool anonymous = false)
    {
        outputPath = Path.GetFullPath(outputPath);
        blobFullPath = Path.GetFullPath(blobFullPath);
        if (string.Equals(outputPath, blobFullPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a share file different from the lap's telemetry file.");
        var meta = new ShareMetadata
        {
            TrackName = session.TrackName,
            TrackConfig = session.TrackConfig,
            CarName = session.CarName,
            CarPath = session.CarPath,
            LapTimeSeconds = lap.LapTimeSeconds,
            DriverName = anonymous ? "" : session.DriverName,
            DriverIRating = anonymous ? 0 : session.DriverIRating,
            Label = anonymous ? null : lap.Label,
            CapturedUtc = anonymous ? default : lap.CapturedUtc,
            SectorTimes = lap.SectorTimes,
            LapNumber = lap.LapNumber,
            TrackLengthMeters = session.TrackLengthMeters,
            Validity = lap.Validity
        };
        LapImportValidation.Metadata(meta);
        var metadataBytes = JsonSerializer.SerializeToUtf8Bytes(meta, new JsonSerializerOptions { WriteIndented = true });
        if (metadataBytes.Length > LapImportValidation.MaxMetadataBytes)
            throw new InvalidDataException("The shared lap metadata exceeds the supported size.");
        // Validate the same data that import accepts, before touching an existing share file.
        await using var source = new FileStream(blobFullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        LapImportValidation.Samples(await LapBlobCodec.ReadAsync(source, ct));
        source.Position = 0;
        var temporaryPath = Path.Combine(Path.GetDirectoryName(outputPath)!, $".pitwall-share-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var fs = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                using var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true);
                var metaEntry = archive.CreateEntry(MetadataEntry, CompressionLevel.Fastest);
                await using (var metaStream = metaEntry.Open())
                    await metaStream.WriteAsync(metadataBytes, ct);
                var blobEntryZ = archive.CreateEntry(BlobEntry, CompressionLevel.NoCompression);
                await using (var blobStream = blobEntryZ.Open())
                    await source.CopyToAsync(blobStream, ct);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporaryPath, outputPath, overwrite: true);
        }
        finally { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
    }

    public static async Task<(ShareMetadata metadata, TelemetrySample[] samples)> ImportAsync(string inputPath, CancellationToken ct = default)
    {
        await using var fs = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length > LapBlobCodec.MaxBlobBytes + LapImportValidation.MaxMetadataBytes + 1024 * 1024)
            throw new InvalidDataException("The shared lap exceeds the supported file size.");
        ValidateArchiveDirectory(fs);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Read);
        if (archive.Entries.Count != 2 || archive.Entries.Count(e => e.FullName == MetadataEntry) != 1
            || archive.Entries.Count(e => e.FullName == BlobEntry) != 1)
            throw new InvalidDataException("A shared lap must contain exactly one metadata and telemetry entry.");

        var metaEntry = archive.GetEntry(MetadataEntry)
            ?? throw new InvalidDataException("Missing metadata.json in share file.");
        await using var metaStream = metaEntry.Open();
        var metadataBytes = await ReadBoundedAsync(metaStream, metaEntry.Length, LapImportValidation.MaxMetadataBytes, ct);
        var meta = JsonSerializer.Deserialize<ShareMetadata>(metadataBytes)
            ?? throw new InvalidDataException("Invalid metadata.json.");
        LapImportValidation.Metadata(meta);

        var blobEntryZ = archive.GetEntry(BlobEntry)
            ?? throw new InvalidDataException("Missing samples.pwtb in share file.");

        await using var blobStream = blobEntryZ.Open();
        var blobBytes = await ReadBoundedAsync(blobStream, blobEntryZ.Length, LapBlobCodec.MaxBlobBytes, ct);
        using var input = new MemoryStream(blobBytes, writable: false);
        var samples = await LapBlobCodec.ReadAsync(input, ct);
        LapImportValidation.Samples(samples);
        return (meta, samples);
    }

    private static void ValidateArchiveDirectory(FileStream input)
    {
        // Read the small ZIP footer before ZipArchive allocates its central-directory entry list.
        // This format has two entries and is far below the size requiring ZIP64 or split archives.
        var tailLength = (int)Math.Min(input.Length, 22 + ushort.MaxValue);
        var tail = new byte[tailLength];
        input.Position = input.Length - tailLength;
        input.ReadExactly(tail);
        input.Position = 0;
        for (var offset = tail.Length - 22; offset >= 0; offset--)
        {
            var footer = tail.AsSpan(offset);
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer) != 0x06054b50
                || 22 + BinaryPrimitives.ReadUInt16LittleEndian(footer[20..]) != footer.Length) continue;
            var directoryBytes = BinaryPrimitives.ReadUInt32LittleEndian(footer[12..]);
            var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(footer[16..]);
            if (BinaryPrimitives.ReadUInt16LittleEndian(footer[4..]) != 0
                || BinaryPrimitives.ReadUInt16LittleEndian(footer[6..]) != 0
                || BinaryPrimitives.ReadUInt16LittleEndian(footer[8..]) != 2
                || BinaryPrimitives.ReadUInt16LittleEndian(footer[10..]) != 2
                || directoryBytes > 64 * 1024
                || (long)directoryOffset + directoryBytes > input.Length)
                throw new InvalidDataException("The shared lap has an unsupported ZIP directory.");
            return;
        }
        throw new InvalidDataException("The shared lap has an invalid ZIP footer.");
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream input, long declaredLength, int limit, CancellationToken ct)
    {
        if (declaredLength < 0 || declaredLength > limit)
            throw new InvalidDataException("A shared lap entry exceeds the supported decompressed size.");
        using var output = new MemoryStream((int)declaredLength);
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) != 0)
        {
            if (output.Length + read > limit)
                throw new InvalidDataException("A shared lap entry exceeds the supported decompressed size.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        if (output.Length != declaredLength)
            throw new InvalidDataException("A shared lap entry has an incorrect decompressed size.");
        return output.ToArray();
    }
}

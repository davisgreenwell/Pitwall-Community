using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Pitwall.Core.Capture;
using Pitwall.Core.Models;

namespace Pitwall.Storage.Blobs;

/// <summary>
/// Binary format for persisting a lap's telemetry sample stream.
///
/// File layout:
///   [magic u32 = 0x50575442 "PWTB"]
///   [version u16]
///   [flags u16]   bit 0 = gzip compressed
///   [sample count u32]
///   [sample size u16]
///   [reserved u16]
///   [gzipped payload: count × TelemetrySample structs in Pitwall.Core layout]
///
/// Versioning lets us evolve the sample struct without breaking old captures.
/// </summary>
public static class LapBlobCodec
{
    public const uint Magic = 0x50575442; // "PWTB"
    public const ushort CurrentVersion = 1;
    private const ushort FlagGzip = 1 << 0;
    public const int MaxSampleCount = LapTracker.MaxSamplesPerLap;
    public static int MaxPayloadBytes => checked(MaxSampleCount * Marshal.SizeOf<TelemetrySample>());
    public static int MaxBlobBytes => checked(16 + MaxPayloadBytes + 64 * 1024);

    public static async Task WriteAsync(string path, IReadOnlyList<TelemetrySample> samples, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var raw = SerializeSamples(samples, out var sampleSize);
        var header = BuildHeader((uint)samples.Count, (ushort)sampleSize);

        await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
        await fs.WriteAsync(header, ct);

        await using var gz = new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: true);
        await gz.WriteAsync(raw, ct);
    }

    public static async Task<TelemetrySample[]> ReadAsync(string path, CancellationToken ct = default)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        return await ReadAsync(fs, ct);
    }

    internal static async Task<TelemetrySample[]> ReadAsync(Stream input, CancellationToken ct = default)
    {
        if (input.CanSeek && input.Length - input.Position > MaxBlobBytes)
            throw new InvalidDataException("The telemetry blob exceeds the supported size.");
        var header = new byte[16];
        await input.ReadExactlyAsync(header, ct);

        ParseHeader(header, out var count, out var sampleSize, out var isGzipped);

        var rawBytes = new byte[checked(count * sampleSize)];
        if (isGzipped)
        {
            await using var gz = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
            await gz.ReadExactlyAsync(rawBytes, ct);
            await RequireEndAsync(gz, ct);
        }
        else
        {
            await input.ReadExactlyAsync(rawBytes, ct);
            await RequireEndAsync(input, ct);
        }

        return DeserializeSamples(rawBytes, count, sampleSize);
    }

    private static async Task RequireEndAsync(Stream input, CancellationToken ct)
    {
        // Read through the gzip footer as well, validating its checksum and rejecting surplus samples.
        if (await input.ReadAsync(new byte[1], ct) != 0)
            throw new InvalidDataException("The telemetry payload is larger than its declared sample count.");
    }

    // --- Sync helpers that use Span (not allowed inside async methods in C# 12) ---

    private static byte[] SerializeSamples(IReadOnlyList<TelemetrySample> samples, out int sampleSize)
    {
        sampleSize = Marshal.SizeOf<TelemetrySample>();
        if (samples.Count > MaxSampleCount)
            throw new InvalidDataException($"A lap may contain at most {MaxSampleCount} telemetry samples.");
        var raw = new byte[checked(sampleSize * samples.Count)];
        var rawSpan = raw.AsSpan();
        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            var slice = rawSpan.Slice(i * sampleSize, sampleSize);
            MemoryMarshal.Write(slice, in s);
        }
        return raw;
    }

    private static byte[] BuildHeader(uint sampleCount, ushort sampleSize)
    {
        var header = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4, 2), CurrentVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6, 2), FlagGzip);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), sampleCount);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12, 2), sampleSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14, 2), 0);
        return header;
    }

    private static void ParseHeader(byte[] header, out int count, out int sampleSize, out bool isGzipped)
    {
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (magic != Magic) throw new InvalidDataException($"Not a Pitwall lap blob (bad magic: 0x{magic:X8}).");

        var version = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4, 2));
        if (version != CurrentVersion) throw new InvalidDataException($"Unsupported blob version {version}.");

        var flags = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6, 2));
        var unsignedCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        if (unsignedCount > MaxSampleCount)
            throw new InvalidDataException($"A lap may contain at most {MaxSampleCount} telemetry samples.");
        count = checked((int)unsignedCount);
        sampleSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(12, 2));
        isGzipped = (flags & FlagGzip) != 0;
        if ((flags & ~FlagGzip) != 0)
            throw new InvalidDataException("The telemetry blob uses unsupported flags.");

        var expected = Marshal.SizeOf<TelemetrySample>();
        if (sampleSize != expected)
            throw new InvalidDataException($"Sample size mismatch (file: {sampleSize}, current: {expected}).");
    }

    private static TelemetrySample[] DeserializeSamples(byte[] rawBytes, int count, int sampleSize)
    {
        var result = new TelemetrySample[count];
        var span = rawBytes.AsSpan();
        for (var i = 0; i < count; i++)
            result[i] = MemoryMarshal.Read<TelemetrySample>(span.Slice(i * sampleSize, sampleSize));
        return result;
    }
}

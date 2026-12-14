using Pitwall.Core.Models;
using Pitwall.Storage.Blobs;

namespace Pitwall.Storage;

/// <summary>Exports laps to .pwtshare files and imports them as new sessions.</summary>
public sealed class LapShareService
{
    private readonly PitwallDataRoot _root;
    private readonly SessionRepository _sessions;
    private readonly LapRepository _laps;

    public LapShareService(PitwallDataRoot root, SessionRepository sessions, LapRepository laps)
    {
        _root = root;
        _sessions = sessions;
        _laps = laps;
    }

    public Task ExportAsync(string outputPath, Lap lap, Session session, bool anonymous = false) =>
        LapShareCodec.ExportAsync(outputPath, lap, session, _root.ResolveBlobPath(lap.BlobPath), anonymous: anonymous);

    /// <summary>Imports a shared lap as its own session (type Imported) so it shows up in the Browser.</summary>
    public async Task<(Session Session, Lap Lap)> ImportAsync(string path)
    {
        var (meta, samples) = await LapShareCodec.ImportAsync(path);

        var trackName = meta.TrackName ?? "unknown";
        var trackConfig = meta.TrackConfig ?? "";
        var trackLength = meta.TrackLengthMeters > 0
            ? meta.TrackLengthMeters
            : _sessions.GetKnownTrackLength(trackName, trackConfig);
        if (trackLength <= 0) trackLength = DistanceTravelled(samples);
        if (!float.IsFinite(trackLength) || trackLength < 0 || trackLength > 1_000_000)
            throw new InvalidDataException("The shared lap has an invalid inferred track length.");

        var session = new Session
        {
            StartedUtc = DateTime.UtcNow,
            EndedUtc = DateTime.UtcNow,
            TrackName = trackName,
            TrackConfig = trackConfig,
            TrackLengthMeters = trackLength,
            CarName = meta.CarName ?? "",
            CarPath = meta.CarPath ?? "",
            Type = SessionType.Imported,
            DriverName = meta.DriverName ?? "",
            DriverIRating = meta.DriverIRating,
            Notes = $"Imported from {Path.GetFileName(path)}"
        };
        var blobName = $"imported_{session.SessionGuid:N}.pwtb";
        var blobFullPath = Path.Combine(_root.BlobsPath, blobName);

        var warning = LapQuality.Check(samples, meta.LapTimeSeconds, meta.SectorTimes, meta.Validity == LapValidity.Valid);
        var lap = new Lap
        {
            LapNumber = meta.LapNumber > 0 ? meta.LapNumber : 1,
            LapTimeSeconds = meta.LapTimeSeconds,
            // Legacy shares did not record validity, including incident history absent from samples.
            // Keep those laps usable in Compare without treating them as clean best laps.
            Validity = warning != null && meta.Validity == LapValidity.Valid ? LapValidity.Invalid : meta.Validity ?? LapValidity.Invalid,
            Details = new(TimingSource.Imported, Warning: warning),
            CapturedUtc = meta.CapturedUtc == default ? DateTime.UtcNow : meta.CapturedUtc,
            SectorTimes = meta.SectorTimes ?? Array.Empty<float>(),
            SampleCount = samples.Length,
            AvgSpeedMps = samples.Average(s => s.Speed),
            MaxSpeedMps = samples.Max(s => s.Speed),
            BlobPath = Path.Combine("laps", blobName),
            Label = string.IsNullOrWhiteSpace(meta.Label) ? meta.DriverName : meta.Label
        };
        try
        {
            // Write first, then publish both rows in one short database transaction.
            await LapBlobCodec.WriteAsync(blobFullPath, samples);
            using var conn = _root.OpenConnection();
            using var transaction = conn.BeginTransaction();
            _sessions.Insert(session, conn, transaction);
            lap.SessionId = session.Id;
            _laps.Insert(lap, conn, transaction);
            transaction.Commit();
            return (session, lap);
        }
        catch (Exception importError)
        {
            try { File.Delete(blobFullPath); }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                throw new IOException("The import failed and its telemetry file could not be removed.",
                    new AggregateException(importError, cleanupError));
            }
            throw;
        }
    }

    private static float DistanceTravelled(TelemetrySample[] samples)
    {
        var distance = 0.0;
        for (var i = 1; i < samples.Length; i++)
            distance += samples[i].Speed * (samples[i].SessionTime - samples[i - 1].SessionTime);
        return (float)distance;
    }
}

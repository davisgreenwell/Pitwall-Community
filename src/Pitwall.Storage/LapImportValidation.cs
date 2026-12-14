using Pitwall.Core.Models;

namespace Pitwall.Storage;

/// <summary>Limits shared data before it reaches storage or analysis.</summary>
internal static class LapImportValidation
{
    internal const int MaxMetadataBytes = 64 * 1024;
    private const float MaxLapSeconds = 24 * 60 * 60;
    private const int MaxTextLength = 4096;

    internal static void Metadata(LapShareCodec.ShareMetadata metadata)
    {
        foreach (var text in new[] { metadata.TrackName, metadata.TrackConfig, metadata.CarName,
                     metadata.CarPath, metadata.DriverName, metadata.Label })
            if (text?.Length > MaxTextLength)
                throw new InvalidDataException("Shared lap metadata contains excessively long text.");
        Range(metadata.LapTimeSeconds, 0, MaxLapSeconds, "lap time");
        Range(metadata.TrackLengthMeters, 0, 1_000_000, "track length");
        if (metadata.LapNumber < 0 || metadata.DriverIRating < 0 || metadata.DriverIRating > 1_000_000)
            throw new InvalidDataException("Shared lap metadata contains invalid lap or driver values.");
        if (metadata.Validity is { } validity && !Enum.IsDefined(validity))
            throw new InvalidDataException("The shared lap has an unknown validity status.");
        if (metadata.Validity == LapValidity.Valid && metadata.LapTimeSeconds <= 0)
            throw new InvalidDataException("A valid shared lap must have a positive lap time.");
        var sectors = metadata.SectorTimes ?? Array.Empty<float>();
        if (sectors.Length > 64)
            throw new InvalidDataException("The shared lap has too many sectors.");
        foreach (var sector in sectors) Range(sector, 0, MaxLapSeconds, "sector time");
    }

    internal static void Samples(TelemetrySample[] samples)
    {
        if (samples.Length < 10)
            throw new InvalidDataException("The shared lap has no telemetry.");
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            if (!double.IsFinite(sample.SessionTime)
                || (i > 0 && sample.SessionTime < samples[i - 1].SessionTime))
                throw new InvalidDataException("Shared telemetry timestamps must be finite and ordered.");
            Range(sample.LapTime, -1, MaxLapSeconds, "sample lap time");
            // -1 is iRacing's unavailable-position sentinel, including in incomplete/out laps.
            Range(sample.LapDistPct, -1, 1, "track position");
            Range(sample.Lat, -90, 90, "latitude");
            Range(sample.Lon, -180, 180, "longitude");
            Range(sample.Altitude, -100_000, 100_000, "altitude");
            Range(sample.Speed, 0, 1000, "speed");
            Range(sample.Throttle, 0, 1, "throttle");
            Range(sample.Brake, 0, 1, "brake");
            Range(sample.Clutch, 0, 1, "clutch");
            Range(sample.Steering, -100, 100, "steering");
            Range(sample.Rpm, 0, 1_000_000, "RPM");
            Range(sample.YawRate, -1000, 1000, "yaw rate");
            Range(sample.LatAccel, -100_000, 100_000, "lateral acceleration");
            Range(sample.LonAccel, -100_000, 100_000, "longitudinal acceleration");
            if (sample.Gear < -1 || sample.Gear > 20 || !Enum.IsDefined((TrackSurface)sample.TrackSurface)
                || (sample.Flags & ~SampleFlags.OnPitRoad) != 0)
                throw new InvalidDataException("Shared telemetry contains unsupported gear, surface, or flag values.");
        }
        var duration = samples[^1].SessionTime - samples[0].SessionTime;
        if (!double.IsFinite(duration) || duration <= 0 || duration > MaxLapSeconds)
            throw new InvalidDataException("The shared telemetry has an invalid duration.");
    }

    private static void Range(double value, double minimum, double maximum, string name)
    {
        if (!double.IsFinite(value) || value < minimum || value > maximum)
            throw new InvalidDataException($"The shared lap contains an invalid {name}.");
    }
}

using Pitwall.Core.Models;
using Pitwall.Core.TrackMaps;
using Pitwall.Core.Capture;

namespace Pitwall.Core.Analysis;

/// <summary>
/// A lap resampled to a fixed grid of N evenly-spaced track positions (0..1).
/// </summary>
public sealed class ResampledLap
{
    public int LapId { get; init; }
    public int Bins { get; init; }

    /// <summary>Complete laps use the common 0..1 grid; partial laps keep their recorded coverage.</summary>
    public bool IsFullLap { get; init; } = true;
    /// <summary>False when the samples contain a tow, a position jump, or time outside the world.</summary>
    public bool HasContinuousCoverage { get; init; } = true;
    public float CoverageStartPct => LapDistPct.Length > 0 ? LapDistPct[0] : 0;
    public float CoverageEndPct => LapDistPct.Length > 0 ? LapDistPct[^1] : 0;

    public required float[] LapDistPct { get; init; }
    public required float[] ElapsedTime { get; init; }
    public required float[] Speed { get; init; }
    public required float[] Throttle { get; init; }
    public required float[] Brake { get; init; }
    public required float[] Steering { get; init; }
    public required int[] Gear { get; init; }
    public required float[] Rpm { get; init; }
    public required float[] X { get; init; }
    public required float[] Y { get; init; }

    /// <summary>iRacing-reported lap time if available, otherwise computed from elapsed.</summary>
    public float IracingLapTime { get; init; }
    public float LapTimeSeconds => IracingLapTime > 0 ? IracingLapTime : (ElapsedTime.Length > 0 ? ElapsedTime[^1] : 0);
}

public static class LapResampler
{
    public const int DefaultBinCount = 1000;

    public static ResampledLap Resample(
        int lapId,
        IReadOnlyList<TelemetrySample> samples,
        double originLat,
        double originLon,
        float iracingLapTime = 0,
        int bins = DefaultBinCount,
        bool? isFullLap = null)
    {
        if (samples.Count < 2)
            throw new ArgumentException("Need at least two samples to resample a lap.", nameof(samples));
        if (bins < 2)
            throw new ArgumentOutOfRangeException(nameof(bins), "Need at least two position bins.");
        if (!float.IsFinite(iracingLapTime))
            throw new ArgumentOutOfRangeException(nameof(iracingLapTime), "Lap time must be finite.");
        if (!double.IsFinite(originLat) || !double.IsFinite(originLon) || originLat is < -90 or > 90 || originLon is < -180 or > 180)
            throw new ArgumentException("The projection origin must contain valid latitude and longitude.");

        var continuous = true;
        for (var i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            if (!double.IsFinite(sample.SessionTime) || !float.IsFinite(sample.LapDistPct)
                || sample.LapDistPct is < 0 or > 1)
                throw new ArgumentException("Samples must have finite timestamps and positions within 0..1.", nameof(samples));
            if (!double.IsFinite(sample.Lat) || !double.IsFinite(sample.Lon) || sample.Lat is < -90 or > 90 || sample.Lon is < -180 or > 180
                || !float.IsFinite(sample.Speed) || !float.IsFinite(sample.Throttle) || !float.IsFinite(sample.Brake)
                || !float.IsFinite(sample.Steering) || !float.IsFinite(sample.Rpm) || !float.IsFinite(sample.YawRate))
                throw new ArgumentException("Telemetry channels and map coordinates must be finite and valid.", nameof(samples));
            if (sample.TrackSurface == (byte)TrackSurface.NotInWorld) continuous = false;
            if (i == 0) continue;
            if (sample.SessionTime < samples[i - 1].SessionTime
                || (sample.SessionTime == samples[i - 1].SessionTime && sample.LapDistPct != samples[i - 1].LapDistPct))
                throw new ArgumentException("Sample timestamps must advance when track position changes.", nameof(samples));
            if (Math.Abs(LapTiming.PctStep(samples[i - 1].LapDistPct, sample.LapDistPct)) > 0.05)
                continuous = false;
            // Crossing the line backwards is not a forward lap wrap. Treat that stream as
            // discontinuous rather than turning it into nearly a whole lap of forward travel.
            if (sample.LapDistPct - samples[i - 1].LapDistPct > 0.5f) continuous = false;
        }
        // Metadata can rule out a complete lap even when a nearly-full partial capture happens
        // to meet the position heuristic. Metadata alone cannot invent missing sample coverage.
        var fullLap = continuous && isFullLap != false && LapTracker.CoversFullLap(samples);

        // Step 1: Build a monotonically increasing (pct, sampleIndex) stream.
        // We track both the unwrapped pct AND the original sample index so that
        // when we interpolate in Step 2 we read the right sample data.
        // We use SessionTime (absolute, always reliable) for elapsed time,
        // NOT LapCurrentLapTime which can be 0 or unreliable.
        var n = samples.Count;
        var filteredPct = new double[n];
        var filteredSessionTime = new double[n];
        var filteredIdx = new int[n]; // original index into samples[]
        var unwrap = 0.0;
        var lastRaw = samples[0].LapDistPct;
        // Some captures include a tick just before the start line. Put that tick before 0,
        // so interpolation at 0 uses the actual crossing instead of shifting the whole lap.
        var positionOffset = fullLap && samples[0].LapDistPct > 0.5f ? -1.0 : 0.0;
        filteredPct[0] = samples[0].LapDistPct + positionOffset;
        filteredSessionTime[0] = samples[0].SessionTime;
        filteredIdx[0] = 0;
        var writeCount = 1;

        for (var i = 1; i < n; i++)
        {
            var raw = samples[i].LapDistPct;
            if (raw < lastRaw - 0.5f) unwrap += 1.0;
            var unwrapped = raw + unwrap + positionOffset;
            if (unwrapped <= filteredPct[writeCount - 1])
            {
                if (unwrapped == filteredPct[writeCount - 1])
                {
                    // Waiting at a position must remain in the elapsed-time curve. Keep the
                    // latest visit, while preserving the original start timestamp separately.
                    filteredSessionTime[writeCount - 1] = samples[i].SessionTime;
                    filteredIdx[writeCount - 1] = i;
                }
                lastRaw = raw;
                continue;
            }
            filteredPct[writeCount] = unwrapped;
            filteredSessionTime[writeCount] = samples[i].SessionTime;
            filteredIdx[writeCount] = i;
            writeCount++;
            lastRaw = raw;
        }

        if (writeCount < 2)
            throw new InvalidOperationException("Lap has no usable monotonic segment.");
        if (!fullLap && filteredPct[writeCount - 1] > 1.0)
            throw new InvalidOperationException("A partial lap crossing the line has incompatible coverage; use a continuous partial segment or a complete lap.");

        // Per-sample positions. Live iRacing telemetry has no GPS, so unless the samples carry
        // Lat/Lon (e.g. imported from elsewhere) the path is reconstructed from speed and yaw rate.
        var hasGps = false;
        for (var i = 0; i < n && !hasGps; i++) hasGps = samples[i].Lat != 0 || samples[i].Lon != 0;
        double[] posX, posY;
        if (hasGps)
        {
            posX = new double[n];
            posY = new double[n];
            for (var i = 0; i < n; i++)
                (posX[i], posY[i]) = GeoProjection.LatLonToLocalMeters(samples[i].Lat, samples[i].Lon, originLat, originLon);
        }
        else
        {
            (posX, posY) = DeadReckoning.Integrate(samples, closeLoop: fullLap);
        }

        // Step 2: build the destination grid.
        var outPct = new float[bins];
        var outTime = new float[bins];
        var outSpeed = new float[bins];
        var outThrottle = new float[bins];
        var outBrake = new float[bins];
        var outSteering = new float[bins];
        var outGear = new int[bins];
        var outRpm = new float[bins];
        var outX = new float[bins];
        var outY = new float[bins];

        var pctStart = fullLap ? 0.0 : filteredPct[0];
        var pctEnd = fullLap ? 1.0 : filteredPct[writeCount - 1];
        var span = pctEnd - pctStart;
        if (span <= 0) throw new InvalidOperationException("Degenerate lap span.");

        double TimeAt(double position)
        {
            var index = 0;
            while (index < writeCount - 2 && filteredPct[index + 1] < position) index++;
            var fraction = (position - filteredPct[index]) / (filteredPct[index + 1] - filteredPct[index]);
            return Lerp(filteredSessionTime[index], filteredSessionTime[index + 1], fraction);
        }

        double EdgeRate(bool start)
        {
            var index = start ? 0 : n - 2;
            var dt = samples[index + 1].SessionTime - samples[index].SessionTime;
            return dt > 0 ? LapTiming.PctStep(samples[index].LapDistPct, samples[index + 1].LapDistPct) / dt : 0;
        }

        double ObservedStartCrossing()
        {
            // Search raw ticks: a later wait at position 0 must not replace the moment the
            // car first crossed the line, even though the position curve keeps latest visits.
            for (var i = 1; i < n; i++)
            {
                if (samples[i].LapDistPct == 1) return samples[i].SessionTime;
                if (samples[i].LapDistPct < samples[i - 1].LapDistPct - 0.5f)
                    return LapTiming.CrossingTime(samples[i - 1], samples[i]);
            }
            return TimeAt(0);
        }

        // Use adjacent raw edge ticks for extrapolation. Distinct-position ticks can be seconds
        // apart when the car waits near the line, and must not invent that wait before the lap.
        var firstPosition = filteredPct[0];
        var lastPosition = filteredPct[writeCount - 1];
        var startRate = EdgeRate(start: true);
        var endRate = EdgeRate(start: false);
        var knownStart = firstPosition <= 0 || startRate > 0;
        var knownEnd = lastPosition >= 1 || endRate > 0;
        var timeOrigin = samples[0].SessionTime;
        var timeEnd = TimeAt(pctEnd);
        if (fullLap)
        {
            timeOrigin = firstPosition < 0 ? ObservedStartCrossing()
                : startRate > 0 ? samples[0].SessionTime - firstPosition / startRate : samples[0].SessionTime;
            timeEnd = lastPosition >= 1 ? TimeAt(1)
                : endRate > 0 ? samples[^1].SessionTime + (1 - lastPosition) / endRate : samples[^1].SessionTime;
            if (iracingLapTime > 0)
            {
                if (!knownStart && knownEnd) timeOrigin = timeEnd - iracingLapTime;
                else if (!knownEnd) timeEnd = timeOrigin + iracingLapTime;
            }
        }

        // Keep absolute timestamps in double precision until the origin has been subtracted.
        var duration = timeEnd - timeOrigin;
        if (duration <= 0 || !double.IsFinite(duration))
            throw new InvalidOperationException("Lap has no usable time span.");
        var timeScale = fullLap && iracingLapTime > 0 ? iracingLapTime / duration : 1.0;

        var cursor = 0;
        for (var b = 0; b < bins; b++)
        {
            var target = pctStart + span * ((double)b / (bins - 1));
            while (cursor < writeCount - 2 && filteredPct[cursor + 1] < target) cursor++;

            var p0 = filteredPct[cursor];
            var p1 = filteredPct[cursor + 1];
            var t = p1 > p0 ? (target - p0) / (p1 - p0) : 0.0;

            // Use the ORIGINAL sample indices for data interpolation
            var s0 = samples[filteredIdx[cursor]];
            var s1 = samples[filteredIdx[cursor + 1]];

            outPct[b] = (float)target;
            var interpolatedTime = Lerp(filteredSessionTime[cursor], filteredSessionTime[cursor + 1], t);
            if (fullLap && target < firstPosition)
                interpolatedTime = Lerp(timeOrigin, filteredSessionTime[0], target / firstPosition);
            else if (fullLap && target > lastPosition)
                interpolatedTime = Lerp(filteredSessionTime[writeCount - 1], timeEnd, (target - lastPosition) / (1 - lastPosition));
            outTime[b] = (float)((interpolatedTime - timeOrigin) * timeScale);
            // Only time is extrapolated to the line. Hold controls and geometry at the nearest
            // recorded edge instead of extrapolating throttle, gear, or coordinates.
            var dataFraction = Math.Clamp(t, 0.0, 1.0);
            outSpeed[b] = (float)Lerp(s0.Speed, s1.Speed, dataFraction);
            outThrottle[b] = (float)Lerp(s0.Throttle, s1.Throttle, dataFraction);
            outBrake[b] = (float)Lerp(s0.Brake, s1.Brake, dataFraction);
            outSteering[b] = (float)Lerp(s0.Steering, s1.Steering, dataFraction);
            outGear[b] = dataFraction < 0.5 ? s0.Gear : s1.Gear;
            outRpm[b] = (float)Lerp(s0.Rpm, s1.Rpm, dataFraction);

            outX[b] = (float)Lerp(posX[filteredIdx[cursor]], posX[filteredIdx[cursor + 1]], dataFraction);
            outY[b] = (float)Lerp(posY[filteredIdx[cursor]], posY[filteredIdx[cursor + 1]], dataFraction);
        }

        outTime[0] = 0;
        if (fullLap && iracingLapTime > 0) outTime[^1] = iracingLapTime;

        return new ResampledLap
        {
            LapId = lapId,
            Bins = bins,
            IsFullLap = fullLap,
            HasContinuousCoverage = continuous,
            LapDistPct = outPct,
            ElapsedTime = outTime,
            Speed = outSpeed,
            Throttle = outThrottle,
            Brake = outBrake,
            Steering = outSteering,
            Gear = outGear,
            Rpm = outRpm,
            X = outX,
            Y = outY,
            IracingLapTime = iracingLapTime
        };
    }

    /// <summary>Equal indices are comparable only when they describe the same continuous coverage.</summary>
    public static bool AreCompatible(ResampledLap reference, ResampledLap compared)
    {
        if (!reference.HasContinuousCoverage || !compared.HasContinuousCoverage
            || reference.IsFullLap != compared.IsFullLap || reference.Bins < 2
            || reference.Bins != compared.Bins || !HasValidShape(reference) || !HasValidShape(compared))
            return false;
        if (reference.IsFullLap && (reference.CoverageStartPct != 0 || reference.CoverageEndPct != 1))
            return false;
        for (var i = 0; i < reference.Bins; i++)
        {
            if (reference.LapDistPct[i] != compared.LapDistPct[i]) return false;
            if (!float.IsFinite(reference.LapDistPct[i]) || reference.LapDistPct[i] is < 0 or > 1
                || (i > 0 && reference.LapDistPct[i] <= reference.LapDistPct[i - 1]))
                return false;
            if (!ValidChannels(reference, i) || !ValidChannels(compared, i)) return false;
        }
        return true;
    }

    public static void EnsureCompatible(ResampledLap reference, ResampledLap compared)
    {
        if (!AreCompatible(reference, compared))
            throw new ArgumentException("Laps must cover the same continuous track positions. Use complete laps, or partial laps with matching coverage and position grids.");
    }

    private static bool HasValidShape(ResampledLap lap) => lap.LapDistPct.Length == lap.Bins
        && lap.ElapsedTime.Length == lap.Bins && lap.Speed.Length == lap.Bins
        && lap.Throttle.Length == lap.Bins && lap.Brake.Length == lap.Bins
        && lap.Steering.Length == lap.Bins && lap.Gear.Length == lap.Bins
        && lap.Rpm.Length == lap.Bins && lap.X.Length == lap.Bins && lap.Y.Length == lap.Bins;

    private static bool ValidChannels(ResampledLap lap, int index) => float.IsFinite(lap.ElapsedTime[index])
        && lap.ElapsedTime[index] >= 0 && (index == 0 || lap.ElapsedTime[index] >= lap.ElapsedTime[index - 1])
        && float.IsFinite(lap.Speed[index]) && float.IsFinite(lap.Throttle[index]) && float.IsFinite(lap.Brake[index])
        && float.IsFinite(lap.Steering[index]) && float.IsFinite(lap.Rpm[index])
        && float.IsFinite(lap.X[index]) && float.IsFinite(lap.Y[index]);

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
}

public static class GeoProjection
{
    private const double EarthRadiusM = 6_378_137.0;

    public static (double x, double y) LatLonToLocalMeters(double lat, double lon, double originLat, double originLon)
    {
        var dLat = (lat - originLat) * Math.PI / 180.0;
        var dLon = (lon - originLon) * Math.PI / 180.0;
        var meanLat = (lat + originLat) * 0.5 * Math.PI / 180.0;
        var x = dLon * Math.Cos(meanLat) * EarthRadiusM;
        var y = dLat * EarthRadiusM;
        return (x, y);
    }
}

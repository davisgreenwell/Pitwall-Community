using Pitwall.Core.Models;

namespace Pitwall.Core.Capture;

/// <summary>
/// Timing math on raw sample streams: line-crossing times, lap time estimates, and sector splits.
/// </summary>
public static class LapTiming
{
    /// <summary>
    /// Session time at which the car crossed the start/finish line between two consecutive
    /// samples (before.LapDistPct near 1, after.LapDistPct near 0), interpolated by track position.
    /// </summary>
    public static double CrossingTime(in TelemetrySample before, in TelemetrySample after)
    {
        var toLine = 1.0 - before.LapDistPct;
        var span = toLine + after.LapDistPct;
        var t = span > 1e-9 ? toLine / span : 0.5;
        return before.SessionTime + (after.SessionTime - before.SessionTime) * t;
    }

    /// <summary>
    /// Estimates a lap time from its samples. Uses the neighbouring samples on either side of the
    /// line when available, otherwise extrapolates from the lap's own first/last samples.
    /// </summary>
    public static float EstimateLapTime(IReadOnlyList<TelemetrySample> samples, TelemetrySample? before, TelemetrySample? after)
    {
        if (samples.Count < 2) return 0f;
        var start = StartTime(samples, before);
        var end = EndTime(samples, after);
        return (float)(end - start);
    }

    /// <summary>Wrap-aware change in track position between two samples (handles 0.999 → 0.001).</summary>
    public static double PctStep(float from, float to)
    {
        double d = to - from;
        if (d < -0.5) d += 1.0;
        else if (d > 0.5) d -= 1.0;
        return d;
    }

    /// <summary>
    /// Splits a complete lap into sector times using iRacing's sector start positions
    /// (SplitTimeInfo, first entry 0.0). The last sector absorbs any rounding so the
    /// sectors always sum to <paramref name="lapTime"/>. Returns empty if it can't split cleanly.
    /// </summary>
    public static float[] SectorTimes(IReadOnlyList<TelemetrySample> samples, IReadOnlyList<float> sectorStarts,
        float lapTime, TelemetrySample? before)
    {
        var boundaries = sectorStarts.Where(p => p > 0.001f && p < 0.999f).OrderBy(p => p).ToArray();
        if (boundaries.Length == 0 || samples.Count < 2 || lapTime <= 0) return Array.Empty<float>();

        var lapStart = StartTime(samples, before);
        var splits = new double[boundaries.Length];
        var next = 0;
        for (var i = 1; i < samples.Count && next < boundaries.Length; i++)
        {
            var p0 = samples[i - 1].LapDistPct;
            var p1 = samples[i].LapDistPct;
            // A wrap back to ~0 inside a lap means the samples aren't a clean lap; ignore that step.
            if (p1 < p0 - 0.5f) continue;
            while (next < boundaries.Length && p0 < boundaries[next] && p1 >= boundaries[next])
            {
                var t = (boundaries[next] - p0) / Math.Max(p1 - p0, 1e-9);
                splits[next] = samples[i - 1].SessionTime + (samples[i].SessionTime - samples[i - 1].SessionTime) * t;
                next++;
            }
        }
        if (next < boundaries.Length) return Array.Empty<float>();

        var result = new float[boundaries.Length + 1];
        var prev = lapStart;
        for (var k = 0; k < boundaries.Length; k++)
        {
            result[k] = (float)(splits[k] - prev);
            prev = splits[k];
        }
        result[^1] = lapTime - (float)(prev - lapStart);
        return result.All(t => t > 0) ? result : Array.Empty<float>();
    }

    public static bool CrossesLine(in TelemetrySample a, in TelemetrySample b) =>
        a.LapDistPct is >= 0.95f and <= 1 && b.LapDistPct is >= 0 and <= 0.05f &&
        b.SessionTime >= a.SessionTime && PctStep(a.LapDistPct, b.LapDistPct) <= 0.05;

    private static double StartTime(IReadOnlyList<TelemetrySample> s, TelemetrySample? before)
    {
        if (before is { } b && CrossesLine(b, s[0])) return CrossingTime(b, s[0]);
        if (s[0].LapDistPct > 0.95f)
            for (var i = 1; i < s.Count; i++)
                if (CrossesLine(s[i - 1], s[i])) return CrossingTime(s[i - 1], s[i]);
        return ExtrapolateStart(s);
    }

    private static double EndTime(IReadOnlyList<TelemetrySample> s, TelemetrySample? after)
    {
        if (after is { } a && CrossesLine(s[^1], a)) return CrossingTime(s[^1], a);
        if (s[^1].LapDistPct < 0.05f)
            for (var i = s.Count - 1; i > 0; i--)
                if (CrossesLine(s[i - 1], s[i])) return CrossingTime(s[i - 1], s[i]);
        return ExtrapolateEnd(s);
    }

    private static double ExtrapolateStart(IReadOnlyList<TelemetrySample> s)
    {
        var rate = PctRate(s[0], s[1]);
        return rate > 0 ? s[0].SessionTime - s[0].LapDistPct / rate : s[0].SessionTime;
    }

    private static double ExtrapolateEnd(IReadOnlyList<TelemetrySample> s)
    {
        var rate = PctRate(s[^2], s[^1]);
        return rate > 0 ? s[^1].SessionTime + (1.0 - s[^1].LapDistPct) / rate : s[^1].SessionTime;
    }

    private static double PctRate(in TelemetrySample a, in TelemetrySample b)
    {
        var dt = b.SessionTime - a.SessionTime;
        return dt > 0 ? PctStep(a.LapDistPct, b.LapDistPct) / dt : 0;
    }
}

namespace Pitwall.Core.Analysis;

/// <summary>
/// Computes a "consistency heatmap" — standard deviation of speed at each track position
/// across many laps. High std dev means you don't know that corner yet. Low std dev means
/// your muscle memory is locked in. Useful for identifying where to focus practice.
/// </summary>
public static class ConsistencyAnalyzer
{
    public sealed class Result
    {
        public required int Bins { get; init; }
        public required float[] LapDistPct { get; init; }
        public required float[] MeanSpeed { get; init; }
        public required float[] StdDevSpeed { get; init; }
        /// <summary>
        /// Normalized inconsistency score per bin: stddev / mean (coefficient of variation).
        /// Higher = more inconsistent at this track position.
        /// </summary>
        public required float[] InconsistencyScore { get; init; }
        public int LapCount { get; init; }
    }

    public static Result? Compute(IReadOnlyList<ResampledLap> laps)
    {
        if (laps.Count < 2) return null;
        for (var i = 1; i < laps.Count; i++) LapResampler.EnsureCompatible(laps[0], laps[i]);

        var bins = laps[0].Bins;
        var mean = new float[bins];
        var stddev = new float[bins];
        var score = new float[bins];

        // Pass 1: mean
        for (var b = 0; b < bins; b++)
        {
            var sum = 0f;
            for (var l = 0; l < laps.Count; l++) sum += laps[l].Speed[b];
            mean[b] = sum / laps.Count;
        }

        // Pass 2: variance
        for (var b = 0; b < bins; b++)
        {
            var sumSqDev = 0f;
            for (var l = 0; l < laps.Count; l++)
            {
                var diff = laps[l].Speed[b] - mean[b];
                sumSqDev += diff * diff;
            }
            stddev[b] = MathF.Sqrt(sumSqDev / laps.Count);
            score[b] = mean[b] > 0.1f ? stddev[b] / mean[b] : 0f;
        }

        return new Result
        {
            Bins = bins,
            LapDistPct = laps[0].LapDistPct,
            MeanSpeed = mean,
            StdDevSpeed = stddev,
            InconsistencyScore = score,
            LapCount = laps.Count
        };
    }
}

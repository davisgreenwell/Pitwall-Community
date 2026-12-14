using Pitwall.Core.Models;

namespace Pitwall.Core.Analysis;

/// <summary>
/// Computes a "theoretical best" lap by taking the fastest recorded sector
/// from each sector across a group of laps. This is what an engineer shows
/// a driver to say "you have this pace, you just need to put it together."
/// </summary>
public static class TheoreticalBest
{
    public sealed class Result
    {
        public required float TotalTimeSeconds { get; init; }
        public required float[] BestSectorTimes { get; init; }
        public required long[] SourceLapIds { get; init; }
    }

    public static Result? Compute(IReadOnlyList<Lap> laps)
    {
        var validLaps = laps.Where(l => l.Validity == LapValidity.Valid && l.SectorTimes.Length > 0).ToList();
        if (validLaps.Count == 0) return null;

        var sectorCount = validLaps[0].SectorTimes.Length;
        if (validLaps.Any(l => l.SectorTimes.Length != sectorCount ||
            l.Details.SectorLayout != validLaps[0].Details.SectorLayout ||
            l.SectorTimes.Any(t => !float.IsFinite(t) || t <= 0) ||
            Math.Abs(l.SectorTimes.Sum() - l.LapTimeSeconds) > 0.1f)) return null;
        var bestTimes = new float[sectorCount];
        var bestLaps = new long[sectorCount];

        for (var s = 0; s < sectorCount; s++)
        {
            var bestTime = float.MaxValue;
            var bestLapId = 0L;
            foreach (var lap in validLaps)
            {
                if (lap.SectorTimes.Length <= s) continue;
                var t = lap.SectorTimes[s];
                if (t > 0 && t < bestTime)
                {
                    bestTime = t;
                    bestLapId = lap.Id;
                }
            }
            bestTimes[s] = bestTime == float.MaxValue ? 0 : bestTime;
            bestLaps[s] = bestLapId;
        }

        return new Result
        {
            TotalTimeSeconds = bestTimes.Sum(),
            BestSectorTimes = bestTimes,
            SourceLapIds = bestLaps
        };
    }
}

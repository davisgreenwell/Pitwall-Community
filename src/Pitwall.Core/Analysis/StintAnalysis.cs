using Pitwall.Core.Models;

namespace Pitwall.Core.Analysis;

public sealed record StintPoint(Lap Lap, float Median, bool Outlier);
public sealed record Stint(int Number, IReadOnlyList<StintPoint> Points, float Mean, double Spread, float? Burn, float? Range)
{
    public Lap Best => Points.MinBy(p => p.Lap.LapTimeSeconds)!.Lap;
    public Lap Typical
    {
        get
        {
            var best = Best;
            return Points.Where(p => p.Lap.Id != best.Id).MinBy(p => Math.Abs(p.Lap.LapTimeSeconds - Mean))?.Lap ?? best;
        }
    }
}

public static class StintAnalysis
{
    public static List<Stint> Analyze(IEnumerable<Lap> source, float? track = null)
    {
        var rows = new List<Lap>();
        var result = new List<Stint>();
        void End()
        {
            if (rows.Count == 0) return;
            var points = new List<StintPoint>();
            var times = rows.Select(l => l.LapTimeSeconds).ToArray();
            for (int i = 0; i < times.Length; i++)
            {
                var sorted = times[Math.Max(0, i - 4)..(i + 1)].Order().ToArray();
                float median = (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
                points.Add(new(rows[i], median, sorted.Length >= 3 && Math.Abs(times[i] - median) > median * .03f));
            }
            float mean = times.Average();
            double spread = Math.Sqrt(times.Average(t => Math.Pow(t - mean, 2)));
            var burn = rows.Where(l => l.Details.FuelUsed > 0).Select(l => l.Details.FuelUsed).Average();
            result.Add(new(result.Count + 1, points, mean, spread, burn, rows[^1].Details.FuelRemaining / burn));
            rows.Clear();
        }
        int last = -1;
        foreach (var lap in source.OrderBy(l => l.Id))
        {
            if (lap.LapNumber <= last || lap.Validity is LapValidity.InLap or LapValidity.OutLap or LapValidity.Incomplete) End();
            last = lap.LapNumber;
            if (lap.Validity == LapValidity.Valid && lap.LapTimeSeconds >= 5 &&
                (track is null || lap.Details.TrackC is float c && Math.Abs(c - track.Value) <= 3)) rows.Add(lap);
        }
        End();
        return result;
    }
}

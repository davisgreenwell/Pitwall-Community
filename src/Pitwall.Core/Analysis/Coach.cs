namespace Pitwall.Core.Analysis;

public sealed record SectionResult(double Start, double End, double Loss, double? BrakeShift,
    double? ThrottleShift, double MinimumSpeedChange, double EntryChange, double ExitChange);

public static class Coach
{
    // Use valleys in the reference speed trace to divide the circuit into independent
    // approach / apex / exit sections. Never double count time lost in adjacent sections.
    public static IReadOnlyList<SectionResult> Rank(ResampledLap reference, ResampledLap target)
    {
        LapResampler.EnsureCompatible(reference, target);
        if (!reference.HasContinuousCoverage || !target.HasContinuousCoverage) return [];
        int n = reference.Bins;
        int radius = Math.Max(2, n / 40);
        var turns = new List<int>();
        var speed = reference.Speed;
        for (int i = radius; i < n - radius; i++)
        {
            if (speed[i] > speed[i - 1] || speed[i] >= speed[i + 1]) continue;
            if (speed[i - radius] - speed[i] < .6 || speed[i + radius] - speed[i] < .6) continue;
            if (turns.Count > 0 && i - turns[^1] < radius * 2)
            {
                if (speed[i] < speed[turns[^1]]) turns[^1] = i;
            }
            else turns.Add(i);
        }
        var cuts = new List<int> { 0 };
        if (turns.Count == 0)
        {
            for (int j = 1; j < 10 && n >= 20; j++) cuts.Add(j * (n - 1) / 10);
        }
        else
        {
            for (int j = 1; j < turns.Count; j++) cuts.Add((turns[j - 1] + turns[j]) / 2);
        }
        cuts.Add(n - 1);
        return cuts.Zip(cuts.Skip(1), (a, b) => Measure(reference, target, a, b))
            .Where(r => r.Loss > .005).OrderByDescending(r => r.Loss).Take(3).ToList();
    }

    public static SectionResult Measure(ResampledLap a, ResampledLap b, int start, int end)
    {
        LapResampler.EnsureCompatible(a, b);
        if (start < 0 || start >= end || end >= a.Bins) throw new ArgumentOutOfRangeException(nameof(start));
        int Apex(ResampledLap l)
        {
            int min = start;
            for (int i = start + 1; i <= end; i++) if (l.Speed[i] < l.Speed[min]) min = i;
            return min;
        }
        double? Change(ResampledLap lap, bool braking)
        {
            int from = braking ? start + 1 : Apex(lap);
            int until = braking ? Apex(lap) : end;
            var values = braking ? lap.Brake : lap.Throttle;
            float threshold = braking ? .08f : .95f;
            for (int i = Math.Max(1, from); i + 2 <= until; i++)
                if (values[i - 1] < threshold && values[i] >= threshold && values[i + 1] >= threshold && values[i + 2] >= threshold)
                    return lap.LapDistPct[i];
            return null;
        }
        double Duration(ResampledLap lap) => lap.ElapsedTime[end] - lap.ElapsedTime[start];
        return new(a.LapDistPct[start], a.LapDistPct[end], Duration(b) - Duration(a),
            Change(b, true) - Change(a, true), Change(b, false) - Change(a, false),
            b.Speed[Apex(b)] - a.Speed[Apex(a)], b.Speed[start] - a.Speed[start], b.Speed[end] - a.Speed[end]);
    }
}

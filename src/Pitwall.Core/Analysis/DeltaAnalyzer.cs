namespace Pitwall.Core.Analysis;

public sealed record LapDelta
{
    public required int ReferenceLapId { get; init; }
    public required int ComparedLapId { get; init; }
    public required int Bins { get; init; }
    public required float[] LapDistPct { get; init; }
    public required float[] CumulativeDelta { get; init; }
    public required float[] LocalDelta { get; init; }
    public required float[] SpeedDelta { get; init; }
    public float TotalDeltaSeconds => CumulativeDelta[^1];
}

public static class DeltaAnalyzer
{
    public static LapDelta Compare(ResampledLap reference, ResampledLap compared)
    {
        LapResampler.EnsureCompatible(reference, compared);

        var bins = reference.Bins;
        var cumulative = new float[bins];
        var local = new float[bins];
        var speedDelta = new float[bins];

        for (var i = 0; i < bins; i++)
        {
            cumulative[i] = compared.ElapsedTime[i] - reference.ElapsedTime[i];
            speedDelta[i] = compared.Speed[i] - reference.Speed[i];
        }

        local[0] = cumulative[0];
        for (var i = 1; i < bins; i++)
            local[i] = cumulative[i] - cumulative[i - 1];

        return new LapDelta
        {
            ReferenceLapId = reference.LapId,
            ComparedLapId = compared.LapId,
            Bins = bins,
            LapDistPct = reference.LapDistPct,
            CumulativeDelta = cumulative,
            LocalDelta = local,
            SpeedDelta = speedDelta
        };
    }

    public static LapDelta SyncAt(LapDelta delta, float anchorPct)
    {
        var idx = FindBinByPct(delta.LapDistPct, anchorPct);
        var offset = delta.CumulativeDelta[idx];
        var rebased = new float[delta.Bins];
        for (var i = 0; i < delta.Bins; i++)
            rebased[i] = delta.CumulativeDelta[i] - offset;

        return delta with { CumulativeDelta = rebased };
    }

    public static LapDelta SyncSection(LapDelta delta, float startPct, float endPct)
    {
        var startIdx = FindBinByPct(delta.LapDistPct, startPct);
        var endIdx = FindBinByPct(delta.LapDistPct, endPct);
        if (endIdx <= startIdx) return delta;

        var offset = delta.CumulativeDelta[startIdx];
        var rebased = new float[delta.Bins];
        for (var i = 0; i < delta.Bins; i++)
        {
            if (i < startIdx) rebased[i] = 0f;
            else if (i > endIdx) rebased[i] = delta.CumulativeDelta[endIdx] - offset;
            else rebased[i] = delta.CumulativeDelta[i] - offset;
        }

        return delta with { CumulativeDelta = rebased };
    }

    private static int FindBinByPct(float[] pct, float target)
    {
        if (!float.IsFinite(target)) throw new ArgumentOutOfRangeException(nameof(target));
        var index = Array.BinarySearch(pct, target);
        if (index >= 0) return index;
        var hi = ~index;
        if (hi == 0) return 0;
        if (hi == pct.Length) return pct.Length - 1;
        return target - pct[hi - 1] < pct[hi] - target ? hi - 1 : hi;
    }
}

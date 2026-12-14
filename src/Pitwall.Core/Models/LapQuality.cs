using Pitwall.Core.Capture;

namespace Pitwall.Core.Models;

public static class LapQuality
{
    public static string? Check(TelemetrySample[] data, float time, float[]? sectors, bool clean)
    {
        if (data.Length < 10 || !LapTracker.CoversFullLap(data)) return "Incomplete track coverage";
        if (!float.IsFinite(time) || time < LapTracker.MinLapSeconds) return "Invalid lap time";
        var estimate = LapTiming.EstimateLapTime(data, null, null);
        // Allow interpolation near the line and an official timing correction.
        if (!float.IsFinite(estimate) || Math.Abs(time - estimate) > Math.Max(.5f, time * .02f))
            return "Recorded duration differs from the supplied time";
        if (sectors is { Length: > 0 } && (sectors.Any(t => !float.IsFinite(t) || t <= 0) ||
            Math.Abs(sectors.Sum() - time) > .1)) return "Sector times disagree with lap time";
        if (clean && LapTracker.DetermineValidity(data, true, time, 0) != LapValidity.Valid)
            return "Recorded track conditions contradict clean status";
        return null;
    }
}

using Pitwall.Core.Capture;
using Pitwall.Core.Models;

namespace Pitwall.Tests;

/// <summary>
/// Generates 60 Hz telemetry for a car lapping a circular track, mimicking how iRacing reports
/// laps: <c>Lap</c> increments on the crossing tick, <c>LapLastLapTime</c> is published
/// <see cref="PublishLagTicks"/> ticks later (or never, when negative).
/// </summary>
public sealed class SyntheticTrack
{
    public const double Dt = 1.0 / 60.0;

    public double Length { get; init; } = 800;
    public double Radius => Length / (2 * Math.PI);
    /// <summary>Speed (m/s) for each lap index; the last entry repeats.</summary>
    public double[] LapSpeeds { get; init; } = { 50 };
    /// <summary>Where the car starts, as a fraction of the lap (0 = on the line).</summary>
    public double StartPct { get; init; }
    public int PublishLagTicks { get; init; } = 5;
    /// <summary>Scales the reported yaw rate, e.g. 0.93 to mimic banking under-reading the heading change.</summary>
    public double YawRateScale { get; init; } = 1.0;
    /// <summary>Optional per-tick override of the sample (lap index, pct within lap) → surface/flags.</summary>
    public Func<int, double, (byte Surface, SampleFlags Flags)>? Conditions { get; init; }

    /// <summary>True lap times from line crossing to line crossing (index 0 = first full lap).</summary>
    public List<double> TrueLapTimes { get; } = new();

    public IEnumerable<LapTick> Ticks(int laps)
    {
        var distance = StartPct * Length;
        var time = 100.0;
        var lapIndex = 0; // completed crossings
        var lapNumber = 1;
        double? lastCrossing = null;
        var lastLapTime = -1f;
        var publishAt = -1;
        var pendingTime = -1f;
        var tick = 0;

        while (lapIndex <= laps)
        {
            var speed = LapSpeeds[Math.Min(lapIndex, LapSpeeds.Length - 1)];
            var before = distance;
            distance += speed * Dt;
            time += Dt;

            if (Math.Floor(distance / Length) > Math.Floor(before / Length))
            {
                var lineAt = Math.Floor(distance / Length) * Length;
                var crossing = time - (distance - lineAt) / speed;
                if (lastCrossing is { } prev)
                {
                    TrueLapTimes.Add(crossing - prev);
                    pendingTime = (float)(crossing - prev);
                    publishAt = PublishLagTicks >= 0 ? tick + PublishLagTicks : -1;
                }
                lastCrossing = crossing;
                lapIndex++;
                lapNumber++;
            }
            if (publishAt == tick) lastLapTime = pendingTime;

            var pct = (float)(distance / Length - Math.Floor(distance / Length));
            var (surface, flags) = Conditions?.Invoke(lapIndex, pct) ?? ((byte)TrackSurface.OnTrack, SampleFlags.None);
            var sample = new TelemetrySample(time, 0f, pct, 0, 0, 0, (float)speed, 1f, 0f, 1f, 0.1f, 4, 7000,
                (float)(speed / Radius * YawRateScale), 0, 0, surface, flags);
            yield return new LapTick(sample, lapNumber, lastLapTime, Incidents: 0);
            tick++;
        }

        // Keep the car moving a little past the last crossing so the final lap can be timed.
        for (var i = 0; i < 180; i++)
        {
            distance += LapSpeeds[^1] * Dt;
            time += Dt;
            if (publishAt == tick) lastLapTime = pendingTime;
            var pct = (float)(distance / Length - Math.Floor(distance / Length));
            var sample = new TelemetrySample(time, 0f, pct, 0, 0, 0, (float)LapSpeeds[^1], 1f, 0f, 1f, 0.1f, 4, 7000,
                (float)(LapSpeeds[^1] / Radius * YawRateScale), 0, 0, (byte)TrackSurface.OnTrack);
            yield return new LapTick(sample, lapNumber, lastLapTime, Incidents: 0);
            tick++;
        }
    }

    public static List<CompletedLap> Run(LapTracker tracker, IEnumerable<LapTick> ticks)
    {
        var laps = new List<CompletedLap>();
        foreach (var t in ticks)
            if (tracker.Process(t) is { } lap) laps.Add(lap);
        return laps;
    }
}

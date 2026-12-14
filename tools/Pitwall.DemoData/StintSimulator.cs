using Pitwall.Core.Capture;
using Pitwall.Core.Models;

namespace Pitwall.DemoData;

/// <summary>A point-mass car: power-limited acceleration, a grip circle, and a gearbox for the RPM trace.</summary>
public sealed record DemoCar(
    string Name, string Path, double TopSpeed, double PowerPerMass, double TractionAccel,
    double LateralGrip, double BrakeDecel, double[] GearTopSpeeds, double Redline,
    double Wheelbase, double SteeringRatio)
{
    /// <summary>Drag coefficient (per meter) that makes all the power go into drag at top speed.</summary>
    public double Drag => PowerPerMass / Math.Pow(TopSpeed, 3);
    public double EngineAccel(double v) => Math.Min(TractionAccel, PowerPerMass / Math.Max(v, 1));
}

public enum EventKind { OffTrack, Spin, HeldUp }

/// <summary>Something that happens on flying lap <paramref name="Lap"/> (1-based) at <paramref name="Corner"/>.</summary>
public sealed record LapEvent(int Lap, int Corner, EventKind Kind, int Incidents = 0);

public sealed class StintPlan
{
    public int FlyingLaps { get; init; }
    /// <summary>Start from a standstill on the grid (a race) instead of the pit box.</summary>
    public bool StandingStart { get; init; }
    public double GridPct { get; init; } = 0.90;
    /// <summary>Fraction of the car's grip the driver uses on the first flying lap and once warmed up.</summary>
    public double PaceStart { get; init; } = 0.95;
    public double PaceEnd { get; init; } = 0.985;
    /// <summary>Lap-to-lap scatter of corner speeds, braking, and throttle application.</summary>
    public double Scatter { get; init; } = 0.012;
    /// <summary>A corner the driver hasn't figured out: slower on average and less consistent.</summary>
    public int WeakCorner { get; init; } = -1;
    public double WeakPenalty { get; init; } = 0.03;
    public IReadOnlyList<LapEvent> Events { get; init; } = [];
    public int Seed { get; init; }
}

/// <summary>Simulator state that carries across stints within one iRacing session.</summary>
public sealed class SessionState
{
    public double Time { get; set; } = 120;
    public int LapNumber { get; set; } = 1;
    public double? LastCrossing { get; set; }
    public float LastLapTime { get; set; } = -1;
    public int Incidents { get; set; }
    internal float PendingLapTime { get; set; }
    internal int PublishIn { get; set; } = -1;
}

/// <summary>
/// Drives a car around a <see cref="DemoTrack"/> and emits 60 Hz ticks shaped like iRacing's telemetry:
/// Lap increments on the crossing tick and LapLastLapTime follows a few ticks later.
/// </summary>
public static class StintSimulator
{
    public const double Dt = 1.0 / 60.0;
    private const int PublishLagTicks = 5;

    /// <summary>The car sits still (in the pit box, or on the grid) for a while.</summary>
    public static IEnumerable<LapTick> Wait(DemoTrack track, SessionState state, double pct, double seconds, bool inPitBox)
    {
        var surface = inPitBox ? TrackSurface.InPitStall : TrackSurface.OnTrack;
        var flags = inPitBox ? SampleFlags.OnPitRoad : SampleFlags.None;
        for (var t = 0.0; t < seconds; t += Dt)
        {
            state.Time += Dt;
            Publish(state);
            var lapTime = (float)(state.Time - (state.LastCrossing ?? state.Time));
            var sample = new TelemetrySample(state.Time, lapTime, (float)pct, 0, 0, Altitude(pct),
                0, 0, inPitBox ? 0 : 0.2f, 1, 0, inPitBox ? 0 : 1, 900, 0, 0, 0, (byte)surface, flags);
            yield return new LapTick(sample, state.LapNumber, state.LastLapTime, state.Incidents);
        }
    }

    /// <summary>
    /// One run: leave the pit box (or start from the grid), drive the flying laps, then an in-lap
    /// back to the pit box. Laps in the stint: 0 = out-lap or partial start lap, 1..N flying, N+1 in-lap.
    /// </summary>
    public static IEnumerable<LapTick> Run(DemoTrack track, DemoCar car, StintPlan plan, SessionState state)
    {
        var rng = new Random(plan.Seed);
        var L = track.Length;
        var ds = track.Ds;
        var inLap = plan.FlyingLaps + 1;
        var startDist = (plan.StandingStart ? plan.GridPct : track.BoxPct) * L;
        var endDist = (inLap + 1 + track.BoxPct) * L;
        var pitEntry = (inLap + track.PitEntryPct) * L;
        var pitExit = plan.StandingStart ? double.NegativeInfinity : track.PitExitPct * L;
        var m = (int)Math.Ceiling((endDist - startDist) / ds) + 1;

        // Per-lap, per-corner driver factors: lateral grip used, braking effort, throttle on exit.
        var laps = inLap + 1;
        var lat = new double[laps, track.CornerCount];
        var brake = new double[laps, track.CornerCount];
        var exit = new double[laps, track.CornerCount];
        for (var lap = 0; lap < laps; lap++)
        {
            var pace = lap == 0 && !plan.StandingStart ? 0.90
                : lap == inLap ? 0.80
                : plan.PaceEnd - (plan.PaceEnd - plan.PaceStart) * Math.Exp(-(Math.Max(lap, 1) - 1) / 3.0);
            pace *= 1 + Gaussian(rng) * plan.Scatter / 3;
            for (var c = 0; c < track.CornerCount; c++)
            {
                var weak = c == plan.WeakCorner;
                var scatter = plan.Scatter * (weak ? 2 : 1);
                lat[lap, c] = Math.Clamp(pace * (1 + Gaussian(rng) * scatter) - (weak ? plan.WeakPenalty : 0), 0.7, 1.0);
                brake[lap, c] = Math.Clamp(pace * (1 + Gaussian(rng) * scatter * 1.5) - (weak ? plan.WeakPenalty : 0), 0.65, 1.0);
                exit[lap, c] = Math.Clamp(pace * (1 + Gaussian(rng) * scatter * 2), 0.7, 1.0);
            }
        }
        var windows = new List<(int Start, int End, int Mid, LapEvent Event)>();
        foreach (var e in plan.Events)
        {
            var lapStart = e.Lap * L - startDist;
            switch (e.Kind)
            {
                case EventKind.HeldUp:
                    for (var c = e.Corner; c < Math.Min(e.Corner + 3, track.CornerCount); c++)
                    {
                        lat[e.Lap, c] *= 0.9;
                        exit[e.Lap, c] *= 0.85;
                    }
                    break;
                case EventKind.OffTrack:
                    lat[e.Lap, e.Corner] = 1.03; // carried too much speed in
                    windows.Add(((int)((lapStart + track.CornerEnd[e.Corner] - 8) / ds),
                        (int)((lapStart + track.CornerEnd[e.Corner] + 45) / ds), 0, e));
                    break;
                case EventKind.Spin:
                    var mid = (track.CornerStart[e.Corner] + track.CornerEnd[e.Corner]) / 2;
                    windows.Add(((int)((lapStart + mid - 20) / ds), (int)((lapStart + mid + 30) / ds),
                        (int)((lapStart + mid + 6) / ds), e));
                    break;
            }
        }

        // Speed profile: the cornering limit everywhere, then accelerate forward and brake backward.
        var kappa = new double[m];
        var latLimit = new double[m];
        var brakeLimit = new double[m];
        var exitFactor = new double[m];
        var v = new double[m];
        for (var j = 0; j < m; j++)
        {
            var d = startDist + j * ds;
            var lap = Math.Min((int)(d / L), inLap + 1);
            var factorLap = Math.Min(lap, inLap);
            var i = track.IndexAt(d);
            kappa[j] = track.Curvature[i];
            var corner = track.CornerAt[i];
            latLimit[j] = car.LateralGrip * track.GripScale * (corner >= 0 ? lat[factorLap, corner] : 1);
            brakeLimit[j] = car.BrakeDecel * brake[factorLap, track.NextCorner[i]];
            exitFactor[j] = exit[factorLap, track.PrevCorner[i]];
            var cap = d < pitExit || d >= pitEntry ? track.PitSpeed : car.TopSpeed;
            v[j] = Math.Abs(kappa[j]) > 1e-6 ? Math.Min(cap, Math.Sqrt(latLimit[j] / Math.Abs(kappa[j]))) : cap;
        }
        v[0] = 0;
        v[m - 1] = 0;
        ForwardPass(v, kappa, latLimit, exitFactor, car, ds);
        for (var j = m - 2; j >= 0; j--)
        {
            var vn = v[j + 1];
            var f = Math.Sqrt(Math.Max(0.2, 1 - Math.Pow(vn * vn * Math.Abs(kappa[j + 1]) / latLimit[j + 1], 2)));
            v[j] = Math.Min(v[j], Math.Sqrt(vn * vn + 2 * ds * (brakeLimit[j] * f + car.Drag * vn * vn)));
        }
        foreach (var (start, end, mid, e) in windows)
        {
            var entry = v[Math.Max(start, 0)];
            for (var j = Math.Max(start, 0); j <= Math.Min(end, m - 1); j++)
            {
                var target = e.Kind == EventKind.Spin
                    ? (j <= mid ? entry + (4 - entry) * (j - start) / (double)(mid - start) : 4)
                    : v[j] * 0.8;
                v[j] = Math.Min(v[j], target);
            }
        }
        ForwardPass(v, kappa, latLimit, exitFactor, car, ds);

        // Drive the profile in time.
        var d0 = startDist;
        var t0 = state.Time;
        var dist = d0;
        var lapIndex = (int)(dist / L);
        var gear = 1;
        double throttle = 0, brakePedal = 0, prevSpeed = 0;
        var wobble = rng.NextDouble() * 10;
        var incidentsAdded = new HashSet<LapEvent>();
        while (true)
        {
            double SpeedAt(double d)
            {
                var x = Math.Clamp((d - d0) / ds, 0, m - 1.000001);
                var j0 = (int)x;
                return v[j0] + (v[j0 + 1] - v[j0]) * (x - j0);
            }

            var before = dist;
            var vMid = Math.Max(SpeedAt(dist + Math.Max(SpeedAt(dist), 0.8) * Dt / 2), 0.8);
            dist += vMid * Dt;
            state.Time += Dt;
            if (dist >= endDist - 0.5) break;

            var newLap = (int)(dist / L);
            if (newLap != lapIndex)
            {
                var crossing = state.Time - Dt + (newLap * L - before) / (dist - before) * Dt;
                if (state.LastCrossing is { } prev)
                {
                    state.PendingLapTime = (float)(crossing - prev);
                    state.PublishIn = PublishLagTicks;
                }
                state.LastCrossing = crossing;
                state.LapNumber += newLap - lapIndex;
                lapIndex = newLap;
            }
            Publish(state);

            var jj = (int)Math.Clamp((dist - d0) / ds, 0, m - 2);
            var speed = SpeedAt(dist);
            var k = kappa[jj];
            var need = (v[jj + 1] * v[jj + 1] - v[jj] * v[jj]) / (2 * ds) + car.Drag * speed * speed;
            double throttleTarget = 0, brakeTarget = 0;
            if (need >= 0) throttleTarget = Math.Clamp(need / car.EngineAccel(speed), 0, 1);
            else if (-need > 1.2) brakeTarget = Math.Clamp((-need - 1.2) / car.BrakeDecel, 0, 1);
            throttle += (throttleTarget - throttle) * Math.Min(1, Dt / 0.06);
            brakePedal += (brakeTarget - brakePedal) * Math.Min(1, Dt / 0.04);

            if (gear < car.GearTopSpeeds.Length && speed > car.GearTopSpeeds[gear - 1] * 0.985) gear++;
            else if (gear > 1 && speed < car.GearTopSpeeds[gear - 2] * 0.78) gear--;
            var rpm = Math.Max(car.Redline * speed / car.GearTopSpeeds[gear - 1], gear == 1 && throttle > 0.5 ? 4000 : 1100);

            var yaw = speed * k;
            var steer = Math.Atan(car.Wheelbase * k) * car.SteeringRatio
                        + 0.012 * Math.Sin(state.Time * 2.3 + wobble) + 0.006 * Math.Sin(state.Time * 7.1);
            var surface = TrackSurface.OnTrack;
            var flags = SampleFlags.None;
            if (dist < pitExit || dist >= pitEntry)
            {
                var nearBox = Math.Abs(dist - track.BoxPct * L) < 8 || endDist - dist < 8;
                surface = nearBox ? TrackSurface.InPitStall : TrackSurface.AproachingPits;
                flags = SampleFlags.OnPitRoad;
            }
            foreach (var (start, end, mid, e) in windows)
            {
                if (jj < start || jj > end) continue;
                if (incidentsAdded.Add(e)) state.Incidents += e.Incidents;
                if (e.Kind == EventKind.OffTrack)
                {
                    surface = TrackSurface.OffTrack;
                    continue;
                }
                var phase = (jj - start) / (double)(end - start);
                yaw += 4.4 * Math.Sin(2 * Math.PI * phase);
                steer -= 2.4 * Math.Sin(2 * Math.PI * phase);
                // A spin that collects incidents ends up off the track; a clean save stays on it.
                if (jj > mid && e.Incidents > 0) surface = TrackSurface.OffTrack;
            }

            var pct = dist / L - Math.Floor(dist / L);
            var sample = new TelemetrySample(state.Time, (float)(state.Time - (state.LastCrossing ?? t0)), (float)pct,
                0, 0, Altitude(pct), (float)speed, (float)throttle, (float)brakePedal, 1, (float)steer,
                gear, (float)rpm, (float)yaw, (float)(speed * speed * k), (float)((speed - prevSpeed) / Dt),
                (byte)surface, flags);
            prevSpeed = speed;
            yield return new LapTick(sample, state.LapNumber, state.LastLapTime, state.Incidents);
        }
    }

    private static void ForwardPass(double[] v, double[] kappa, double[] latLimit, double[] exitFactor, DemoCar car, double ds)
    {
        for (var j = 0; j < v.Length - 1; j++)
        {
            var vj = v[j];
            var f = Math.Sqrt(Math.Max(0.15, 1 - Math.Pow(vj * vj * Math.Abs(kappa[j]) / latLimit[j], 2)));
            var a = Math.Max(0, car.EngineAccel(vj) * exitFactor[j] - car.Drag * vj * vj) * f;
            v[j + 1] = Math.Min(v[j + 1], Math.Sqrt(vj * vj + 2 * ds * a));
        }
    }

    private static void Publish(SessionState state)
    {
        if (state.PublishIn < 0) return;
        if (state.PublishIn-- == 0) state.LastLapTime = state.PendingLapTime;
    }

    private static float Altitude(double pct) =>
        (float)(180 + 6 * Math.Sin(2 * Math.PI * pct) + 3 * Math.Sin(6 * Math.PI * pct + 1));

    private static double Gaussian(Random rng) =>
        Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
}

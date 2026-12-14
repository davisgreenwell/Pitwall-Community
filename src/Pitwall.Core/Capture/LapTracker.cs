using Pitwall.Core.Models;

namespace Pitwall.Core.Capture;

/// <summary>One telemetry tick as seen by the lap tracker.</summary>
/// <param name="LapNumber">iRacing <c>Lap</c>.</param>
/// <param name="LastLapTime">iRacing <c>LapLastLapTime</c> (seconds, ≤ 0 when there isn't one).</param>
/// <param name="Incidents">iRacing <c>PlayerCarMyIncidentCount</c>.</param>
public readonly record struct LapTick(TelemetrySample Sample, int LapNumber, float LastLapTime, int Incidents,
    float? Fuel = null, float? TrackC = null, float? AirC = null, int? Frame = null);

public sealed class CompletedLap
{
    public DateTime CapturedUtc { get; init; } = DateTime.UtcNow;
    public LapDetails Details { get; init; } = new();
    public required int LapNumber { get; init; }
    public required float LapTimeSeconds { get; init; }
    /// <summary>True when the time came from iRacing's LapLastLapTime, false when estimated from samples.</summary>
    public required bool IsOfficialTime { get; init; }
    public required LapValidity Validity { get; init; }
    public required TelemetrySample[] Samples { get; init; }
    public required float[] SectorTimes { get; init; }
}

/// <summary>
/// Splits a stream of telemetry ticks into laps, times them, and decides whether each is valid.
/// Pure logic with no iRacing or storage dependencies so the rules can be unit tested.
///
/// Timing: iRacing increments <c>Lap</c> on the tick the car crosses the line but publishes the new
/// <c>LapLastLapTime</c> a few ticks later, so reading it on the crossing tick returns the previous
/// lap's time. A finished lap is therefore held as pending until LapLastLapTime changes, falling back
/// to a sample-based estimate if it doesn't change within <see cref="OfficialTimeWaitSeconds"/>.
/// </summary>
public sealed class LapTracker
{
    /// <summary>Longest lap kept in full: 20 minutes at 60 Hz. Longer laps are trimmed and marked incomplete.</summary>
    public const int MaxSamplesPerLap = 60 * 60 * 20;
    public const double OfficialTimeWaitSeconds = 2.0;
    /// <summary>Yaw rate above which a lap is flagged as containing a spin (rad/s).</summary>
    public const float SpinYawRate = 3.0f;
    public const float MinLapSeconds = 5f;

    private sealed record PendingLap(
        int LapNumber, TelemetrySample[] Samples, TelemetrySample? Before, TelemetrySample After,
        int IncidentDelta, bool Truncated, float LastLapTimeBefore, double CrossedAt, LapDetails Details, float[] Layout);
    private LapTick _start, _last;
    private int _missed;
    private double _gap;
    public int? MissedTicks => _start.Frame.HasValue ? _missed : null;
    public double LongestGap => _gap;
    private float[] _layout = [];
    private LapDetails Details()
    {
        var used = _start.Fuel - _last.Fuel;
        return new(FuelUsed: used >= 0 ? used : null, FuelRemaining: _last.Fuel, TrackC: _last.TrackC,
            AirC: _last.AirC, MissedTicks: MissedTicks, LongestGap: _gap,
            SectorLayout: _layout.Length == 0 ? null : string.Join(",", _layout.Select(x => x.ToString("R", System.Globalization.CultureInfo.InvariantCulture))));
    }

    private readonly List<TelemetrySample> _buffer = new(8192);
    private int _lapNumber = -1;
    private int _incidentsAtLapStart;
    private bool _truncated;
    private TelemetrySample? _sampleBeforeLap;
    private float _prevLastLapTime;
    private PendingLap? _pending;

    /// <summary>Sector start positions from the session info (first entry 0.0). Empty = no sector times.</summary>
    public IReadOnlyList<float> SectorStarts { get; set; } = Array.Empty<float>();

    /// <summary>Session time the current lap started (line crossing), or null before the first crossing.</summary>
    public double? CurrentLapStartTime { get; private set; }

    public int CurrentLapNumber => _lapNumber;
    /// <summary>A finished lap awaiting its official time; excludes the lap in progress.</summary>
    public bool HasPendingLap => _pending is not null;

    /// <summary>Feeds one tick. Returns a lap when one is finalized (at most one per tick).</summary>
    public CompletedLap? Process(in LapTick tick)
    {
        CompletedLap? completed = null;
        var sample = tick.Sample;

        if (_lapNumber == -1)
        {
            StartLap(tick, crossedAt: null);
        }
        else if (tick.LapNumber != _lapNumber)
        {
            // A lap still waiting for its official time when the next one starts (e.g. a reset) uses the estimate.
            if (_pending is not null) completed = Finalize(_pending, officialTime: null);

            var crossing = tick.LapNumber == _lapNumber + 1 && _buffer.Count > 0 && LapTiming.CrossesLine(_buffer[^1], sample);
            var crossedAt = crossing ? LapTiming.CrossingTime(_buffer[^1], sample) : sample.SessionTime;
            _pending = new PendingLap(_lapNumber, _buffer.ToArray(), _sampleBeforeLap, sample,
                tick.Incidents - _incidentsAtLapStart, _truncated, _prevLastLapTime, crossedAt, Details(), _layout);
            StartLap(tick, crossing ? crossedAt : null);
        }

        if (_buffer.Count != 0)
        {
            _gap = Math.Max(_gap, sample.SessionTime - _last.Sample.SessionTime);
            if (tick.Frame is int f && _last.Frame is int prev && f > prev)
                _missed += f - prev - 1;
            if (CurrentLapStartTime is null && _buffer.Count < 10 && LapTiming.CrossesLine(_last.Sample, sample))
                CurrentLapStartTime = LapTiming.CrossingTime(_last.Sample, sample);
        }
        _last = tick;
        Append(sample);

        if (_pending is not null && completed is null)
        {
            if (tick.LastLapTime != _pending.LastLapTimeBefore)
                completed = Finalize(_pending, tick.LastLapTime > 0 ? tick.LastLapTime : null);
            else if (sample.SessionTime - _pending.CrossedAt > OfficialTimeWaitSeconds)
                completed = Finalize(_pending, officialTime: null);
        }

        _prevLastLapTime = tick.LastLapTime;
        return completed;
    }

    /// <summary>
    /// Finalizes a lap still waiting for its official time (using the estimate) and clears all state.
    /// Call when the session ends or iRacing disconnects. The lap in progress is discarded.
    /// </summary>
    public CompletedLap? Flush()
    {
        var completed = _pending is not null ? Finalize(_pending, officialTime: null) : null;
        Reset();
        return completed;
    }

    public void Reset()
    {
        _buffer.Clear();
        _pending = null;
        _lapNumber = -1;
        _truncated = false;
        _sampleBeforeLap = null;
        CurrentLapStartTime = null;
    }

    private void StartLap(in LapTick tick, double? crossedAt)
    {
        _start = tick;
        _gap = _missed = 0;
        _layout = SectorStarts.ToArray();
        _sampleBeforeLap = crossedAt.HasValue && _buffer.Count > 0 ? _buffer[^1] : null;
        _buffer.Clear();
        _lapNumber = tick.LapNumber;
        _incidentsAtLapStart = tick.Incidents;
        _truncated = false;
        CurrentLapStartTime = crossedAt;
    }

    private void Append(in TelemetrySample sample)
    {
        if (_buffer.Count >= MaxSamplesPerLap)
        {
            // Drop a large chunk at once so a car parked for hours doesn't shift the list every tick.
            _buffer.RemoveRange(0, MaxSamplesPerLap / 4);
            _truncated = true;
        }
        _buffer.Add(sample);
    }

    private CompletedLap? Finalize(PendingLap lap, float? officialTime)
    {
        _pending = null;
        var samples = lap.Samples;
        if (samples.Length < 10) return null;

        var lapTime = officialTime ?? LapTiming.EstimateLapTime(samples, lap.Before, lap.After);
        if (!float.IsFinite(lapTime) || lapTime < 0) lapTime = 0;
        var complete = !lap.Truncated && CoversFullLap(samples);
        var validity = DetermineValidity(samples, complete, lapTime, lap.IncidentDelta);
        var sectors = complete ? LapTiming.SectorTimes(samples, lap.Layout, lapTime, lap.Before) : Array.Empty<float>();

        return new CompletedLap
        {
            LapNumber = lap.LapNumber,
            LapTimeSeconds = lapTime,
            IsOfficialTime = officialTime.HasValue,
            Details = lap.Details with { Source = officialTime.HasValue ? TimingSource.Official : TimingSource.Estimated },
            Validity = validity,
            Samples = samples,
            SectorTimes = sectors
        };
    }

    /// <summary>
    /// A full lap starts and ends at the line, keeps the car in the world, never jumps along the
    /// track (tow/reset), and travels roughly one lap's distance.
    /// </summary>
    public static bool CoversFullLap(IReadOnlyList<TelemetrySample> samples)
    {
        if (samples.Count < 2) return false;
        if (!NearLine(samples[0].LapDistPct) || !NearLine(samples[^1].LapDistPct)) return false;

        var progress = 0.0;
        for (var i = 0; i < samples.Count; i++)
        {
            if (!float.IsFinite(samples[i].LapDistPct) || samples[i].LapDistPct is < 0 or > 1 ||
                !double.IsFinite(samples[i].SessionTime) || samples[i].TrackSurface == (byte)TrackSurface.NotInWorld) return false;
            if (i == 0) continue;
            var step = LapTiming.PctStep(samples[i - 1].LapDistPct, samples[i].LapDistPct);
            if (samples[i].SessionTime < samples[i-1].SessionTime ||
                (samples[i].SessionTime == samples[i-1].SessionTime && step != 0) ||
                samples[i].LapDistPct - samples[i-1].LapDistPct > .5 || Math.Abs(step) > 0.05) return false;
            progress += step;
        }
        return progress is > 0.9 and < 1.1;
    }

    private static bool NearLine(float pct) => pct < 0.05f || pct > 0.95f;

    public static LapValidity DetermineValidity(IReadOnlyList<TelemetrySample> samples, bool complete, float lapTime, int incidentDelta)
    {
        // Pit laps first: an out-lap that started in the garage is still most usefully an out-lap.
        var firstPit = -1;
        for (var i = 0; i < samples.Count && firstPit < 0; i++)
            if (samples[i].InPitArea) firstPit = i;
        if (firstPit >= 0)
        {
            if (samples[0].InPitArea) return LapValidity.OutLap;
            if (samples[^1].InPitArea) return LapValidity.InLap;
            return firstPit < samples.Count / 2 ? LapValidity.OutLap : LapValidity.InLap;
        }

        if (!complete) return LapValidity.Incomplete;
        if (!float.IsFinite(lapTime) || lapTime < MinLapSeconds) return LapValidity.Invalid;
        if (incidentDelta > 0) return LapValidity.Incident;

        var maxYaw = 0f;
        for (var i = 0; i < samples.Count; i++)
        {
            if (samples[i].TrackSurface == (byte)TrackSurface.OffTrack) return LapValidity.OffTrack;
            var yaw = Math.Abs(samples[i].YawRate);
            if (yaw > maxYaw) maxYaw = yaw;
        }
        return maxYaw > SpinYawRate ? LapValidity.Spin : LapValidity.Valid;
    }
}

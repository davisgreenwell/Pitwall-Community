using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pitwall.App.Infrastructure;
using Pitwall.App.Views;
using Pitwall.Core.Analysis;
using Pitwall.Storage;

namespace Pitwall.App.ViewModels;

public sealed record CoachRow(string Title, string Detail, double Start, double End, long Id = 0);

public partial class LapCompareViewModel
{
    [ObservableProperty] private IReadOnlyList<CoachRow> _losses = [];
    [ObservableProperty] private IReadOnlyList<CoachRow> _goals = [];
    [ObservableProperty] private string _coachHint = "Load two laps to rank time losses.";
    [ObservableProperty] private bool _loopSection;
    [ObservableProperty] private int _rateIndex = 2;
    public string RateLabel => Rates[RateIndex];
    partial void OnRateIndexChanged(int value) => OnPropertyChanged(nameof(RateLabel));
    [RelayCommand]
    private void CycleRate() => RateIndex = (RateIndex + 1) % Rates.Length;
    public string[] Rates { get; } = ["Overview", "0.5×", "1×", "2×"];
    public event EventHandler<CoachRow>? SectionRequested;
    private readonly Stopwatch _clock = new();
    private double _playTime;
    private bool _advancing;

    private void RefreshCoaching()
    {
        Losses = Goals = [];
        CoachHint = "Load two laps to rank time losses.";
        if (GetReferenceLap() is not { Session: { } session } reference) return;
        var other = FocusedLap is { IsReference: false } f && LoadedLaps.Contains(f) ? f : LoadedLaps.FirstOrDefault(x => !x.IsReference);
        string Speed(double value) => $"{Units.Speed((float)value):+0.0;-0.0;0} {Units.SpeedUnit}";
        string Position(double? pct) => pct == null ? "—" : session.TrackLengthMeters > 0 ?
            $"{pct * session.TrackLengthMeters:+0;-0;0} m" : $"{pct * 100:+0.0;-0.0;0}%";
        string Describe(SectionResult r) => $"Brake {Position(r.BrakeShift)}   ·   Full throttle {Position(r.ThrottleShift)}\nMin speed {Speed(r.MinimumSpeedChange)}";
        try
        {
            if (other != null)
            {
                bool gap = new[] { reference, other }.Any(l => l.Meta.Details.LongestGap > .25 ||
                    l.Meta.Details.Warning != null || !l.Data.HasContinuousCoverage);
                if (gap) CoachHint = "Check timing or gaps before ranking sections.";
                else
                {
                    Losses = Coach.Rank(reference.Data, other.Data).Select(r =>
                        new CoachRow($"+{r.Loss:0.000} s   ·   {r.Start:P0} – {r.End:P0}", Describe(r), r.Start, r.End)).ToList();
                    CoachHint = Losses.Count == 0 ? "No measurable losses to this reference." :
                        $"{other.Label} vs {reference.Label}\n− earlier   /   + later   ·   click to zoom";
                }
            }
            var goals = new List<CoachRow>();
            foreach (var g in _dataRoot.Goals(session))
            {
                if (g.Start < reference.Data.CoverageStartPct || g.End > reference.Data.CoverageEndPct) continue;
                int a = BinAtPct(reference.Data, g.Start), b = BinAtPct(reference.Data, g.End);
                if (a >= b) continue;
                string details = g.Goal;
                if (other != null)
                {
                    var r = Coach.Measure(reference.Data, other.Data, a, b);
                    details += $"\n{r.Loss:+0.000;-0.000;0} s · Entry {Speed(r.EntryChange)}\nMin {Speed(r.MinimumSpeedChange)} · Exit {Speed(r.ExitChange)}";
                }
                goals.Add(new(g.Name, details, g.Start, g.End, g.Id));
            }
            Goals = goals;
        }
        catch (Exception ex) { CoachHint = $"Coaching unavailable. {ex.Message}"; }
    }

    [RelayCommand]
    private void ZoomSection(CoachRow row)
    {
        if (GetReferenceLap() is not { } reference) return;
        DeltaSync = new(row.Start, row.End);
        CursorPosition = XAtPct(reference, row.Start);
        SectionRequested?.Invoke(this, row);
    }

    [RelayCommand]
    private void SaveSection()
    {
        if (DeltaSync is not { IsPoint: false } sync || GetReferenceLap()?.Session is not { } session)
        {
            StatusMessage = "Ctrl-drag a section of the delta graph first.";
            return;
        }
        var name = PitwallDialog.Prompt("Name section", $"Save {sync.StartPct:P1}–{sync.EndPct:P1} for this layout.");
        if (string.IsNullOrWhiteSpace(name)) return;
        var goal = PitwallDialog.Prompt("Practice goal", "What would you like to repeat here?");
        if (goal == null) return;
        try { _dataRoot.SaveGoal(session, new(0, name, sync.StartPct, sync.EndPct, goal)); RefreshCoaching(); }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    [RelayCommand]
    private void RemoveSection(CoachRow row)
    {
        try { _dataRoot.RemoveGoal(row.Id); RefreshCoaching(); }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    private (double Start, double End) PlaybackBounds(LoadedLap lap)
    {
        var data = lap.Data;
        if (DeltaSync is { IsPoint: false } sync)
            return (data.ElapsedTime[BinAtPct(data, sync.StartPct)], data.ElapsedTime[BinAtPct(data, sync.EndPct)]);
        return (data.ElapsedTime[0], data.ElapsedTime[^1]);
    }

    private void ReadCursor()
    {
        if (_advancing || GetReferenceLap() is not { } lap) return;
        _playTime = XAxisMode == XAxisMode.Time ? CursorPosition - lap.XOffset :
            Interpolate(lap.Data.LapDistPct.Select(x => (double)x).ToArray(), lap.Data.ElapsedTime, PctAtX(lap, CursorPosition));
    }

    private void MoveCursor(LoadedLap lap, double time)
    {
        _playTime = time;
        _advancing = true;
        try
        {
            CursorPosition = XAxisMode == XAxisMode.Time ? time + lap.XOffset :
                Interpolate(lap.Data.ElapsedTime.Select(x => (double)x).ToArray(), lap.Data.LapDistPct, time) * DistanceScale + lap.XOffset;
        }
        finally { _advancing = false; }
    }

    [RelayCommand]
    private void StepFrame(string direction)
    {
        if (GetReferenceLap() is not { } lap) return;
        if (IsPlaying) TogglePlayback();
        ReadCursor();
        var (start, end) = PlaybackBounds(lap);
        // Move one recorded frame on the reference timeline, even on a long lap
        // with more source ticks than resampled plot points.
        var samples = lap.Samples;
        if (samples.Length < 2) return;
        double span = samples[^1].SessionTime - samples[0].SessionTime;
        if (span <= 0) return;
        double duration = lap.Data.ElapsedTime[^1] - lap.Data.ElapsedTime[0];
        if (duration <= 0) return;
        double FrameTime(int i) => lap.Data.ElapsedTime[0] +
            (samples[i].SessionTime - samples[0].SessionTime) / span * duration;
        int lo = 0, hi = samples.Length;
        bool backward = direction == "-";
        while (lo < hi)
        {
            int i = lo + (hi - lo) / 2;
            if (FrameTime(i) < _playTime + (backward ? -.00001 : .00001)) lo = i + 1;
            else hi = i;
        }
        int frame = Math.Clamp(backward ? lo - 1 : lo, 0, samples.Length - 1);
        MoveCursor(lap, Math.Clamp(FrameTime(frame), start, end));
    }

    private void PlayTick(object? sender, EventArgs e)
    {
        if (!IsPlaying || GetReferenceLap() is not { } lap) return;
        var (start, end) = PlaybackBounds(lap);
        var speed = RateIndex switch { 0 => (end - start) / 10, 1 => .5, 3 => 2, _ => 1 };
        double next = Math.Max(start, _playTime) + _clock.Elapsed.TotalSeconds * speed;
        _clock.Restart();
        if (end <= start || next >= end)
        {
            if (!LoopSection || end <= start) { _playTimer?.Stop(); IsPlaying = false; next = end; }
            else next = start + (next - start) % (end - start);
        }
        MoveCursor(lap, next);
    }
}

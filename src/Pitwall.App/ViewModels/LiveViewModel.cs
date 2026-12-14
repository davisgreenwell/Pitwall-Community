using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Pitwall.App.Infrastructure;
using Pitwall.Core.Analysis;
using Pitwall.Core.Models;
using Pitwall.Storage.Blobs;
using Pitwall.Telemetry;

namespace Pitwall.App.ViewModels;

public partial class LiveViewModel : ObservableObject
{
    /// <summary>Delta bar range in seconds either side of zero.</summary>
    public const double DeltaBarRange = 2.0;

    private readonly TelemetryCaptureService _capture;
    private readonly LiveReferenceLoader _referenceLoader;
    private DateTime _lastUiUpdate = DateTime.MinValue;

    [ObservableProperty] private string _speedDisplay = "0";
    [ObservableProperty] private string _speedUnit = Units.SpeedUnit;
    [ObservableProperty] private string _gear = "N";
    [ObservableProperty] private string _rpm = "0";
    [ObservableProperty] private double _throttle;
    [ObservableProperty] private double _brake;
    /// <summary>Steering angle in radians, raw from iRacing. Negative = left, Positive = right.</summary>
    [ObservableProperty] private double _steeringAngle;
    /// <summary>Max observed absolute steering angle for scaling the bar. Starts at pi/2 and adapts.</summary>
    [ObservableProperty] private double _steeringMax = Math.PI / 2;
    [ObservableProperty] private string _steeringDisplay = "0°";
    [ObservableProperty] private string _currentLapTime = "--:--.---";
    [ObservableProperty] private string _lastLapTime = "--:--.---";
    [ObservableProperty] private string _bestLapTime = "--:--.---";
    [ObservableProperty] private string _sessionBestDisplay = "No clean laps yet";
    [ObservableProperty] private double _lapProgress;
    [ObservableProperty] private string _trackDisplay = "—";
    [ObservableProperty] private string _carDisplay = "—";

    // Live delta
    [ObservableProperty] private string _deltaDisplay = "--.---";
    /// <summary>Seconds vs the reference; positive = slower. NaN when there's no delta.</summary>
    [ObservableProperty] private double _deltaValue = double.NaN;
    [ObservableProperty] private string _predictedLapTime = "--:--.---";
    [ObservableProperty] private string _deltaReferenceDisplay = "Waiting for a session";
    /// <summary>Delta text color: the Delta color scheme's gaining/losing ends, dim when even or unavailable.</summary>
    [ObservableProperty] private Brush _deltaBrush = DimBrush;

    private static readonly Brush DimBrush = (Brush)Application.Current.FindResource("TextDim");
    private Brush _gainingBrush = Frozen(ColorSchemes.Gaining);
    private Brush _losingBrush = Frozen(ColorSchemes.Losing);

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public ObservableCollection<LapItem> RecentLaps { get; } = new();

    private float _bestLapSeconds = float.MaxValue;
    private Session? _session;
    private LiveDelta? _delta;

    public LiveViewModel(TelemetryCaptureService capture)
    {
        _capture = capture;
        _referenceLoader = new LiveReferenceLoader(App.LapRepo,
            lap => LapBlobCodec.ReadAsync(App.DataRoot.ResolveBlobPath(lap.BlobPath)));
        _capture.LiveSample += OnLiveSample;
        _capture.SessionStarted += (_, e) => Application.Current.Dispatcher.BeginInvoke(() => OnSessionStarted(e.Session));
        _capture.DisplayUnitsChanged += (_, e) => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (e.DisplayUnits is { } units && units != App.Settings.LastIracingDisplayUnits)
            {
                App.Settings.LastIracingDisplayUnits = units;
                App.Settings.TrySave();
            }
            Units.NotifyChanged();
        });
        Units.Changed += (_, _) => SpeedUnit = Units.SpeedUnit;
        ColorSchemes.Changed += (_, _) =>
        {
            _gainingBrush = Frozen(ColorSchemes.Gaining);
            _losingBrush = Frozen(ColorSchemes.Losing);
            DeltaBrush = BrushFor(DeltaValue);
        };
    }

    private Brush BrushFor(double delta) =>
        double.IsNaN(delta) || Math.Abs(delta) < 0.001 ? DimBrush
        : delta < 0 ? _gainingBrush : _losingBrush;

    private void OnLiveSample(object? sender, LiveSampleEventArgs e)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastUiUpdate).TotalMilliseconds < 50) return;
        _lastUiUpdate = now;

        var s = e.Sample;
        var elapsed = e.LapElapsed;
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            SpeedDisplay = Units.Speed(s.Speed).ToString("0");
            SpeedUnit = Units.SpeedUnit;

            Gear = s.Gear switch { -1 => "R", 0 => "N", _ => s.Gear.ToString() };
            Rpm = ((int)s.Rpm).ToString();
            Throttle = s.Throttle;
            Brake = s.Brake;

            // Steering — raw radians, track max for scaling
            SteeringAngle = s.Steering;
            SteeringDisplay = $"{Units.Degrees(s.Steering):0}°";
            var absSteer = Math.Abs(s.Steering);
            if (absSteer > SteeringMax) SteeringMax = absSteer * 1.1; // pad 10%

            CurrentLapTime = LapTimeConverter.FormatLapTime(s.LapTime);
            LapProgress = float.IsFinite(s.LapDistPct) ? Math.Clamp(s.LapDistPct, 0, 1) : 0;
            UpdateDelta(s, elapsed);
        });
    }

    private void UpdateDelta(in TelemetrySample s, float? elapsed)
    {
        // No delta until the current lap started at the line, or while in the pit lane.
        if (_delta is null || elapsed is not { } t || !float.IsFinite(t) || t < 0 || s.InPitArea ||
            s.TrackSurface == (byte)TrackSurface.NotInWorld || !float.IsFinite(s.LapDistPct) || s.LapDistPct is < 0 or > 1)
        {
            DeltaValue = double.NaN;
            DeltaBrush = DimBrush;
            DeltaDisplay = "--.---";
            PredictedLapTime = "--:--.---";
            return;
        }
        var delta = _delta.DeltaAt(s.LapDistPct, t);
        DeltaValue = delta;
        DeltaBrush = BrushFor(delta);
        DeltaDisplay = DeltaConverter.FormatDelta(delta);
        PredictedLapTime = LapTimeConverter.FormatLapTime(_delta.PredictedLapTime(s.LapDistPct, t));
    }

    private void OnSessionStarted(Session session)
    {
        _session = session;
        _delta = null;
        var track = TitleCaseHelper.ToTitleCase(session.TrackName);
        var config = TitleCaseHelper.ToTitleCase(session.TrackConfig);
        TrackDisplay = string.IsNullOrEmpty(config) ? track : $"{track} — {config}";
        CarDisplay = TitleCaseHelper.ToTitleCase(session.CarName);

        RecentLaps.Clear();
        _bestLapSeconds = float.MaxValue;
        LastLapTime = BestLapTime = "--:--.---";
        SessionBestDisplay = "No clean laps yet";
        SteeringMax = Math.PI / 2;

        if (_capture.DisplayUnits is { } du && du != App.Settings.LastIracingDisplayUnits)
        {
            App.Settings.LastIracingDisplayUnits = du;
            App.Settings.TrySave();
            Units.NotifyChanged();
        }

        _ = LoadReferenceAsync(session);
    }

    /// <summary>Reloads the delta reference after the setting changes.</summary>
    public void ReloadReference()
    {
        if (_session is not null) _ = LoadReferenceAsync(_session);
    }

    private async Task LoadReferenceAsync(Session session, Lap? capturedLap = null, TelemetrySample[]? capturedSamples = null)
    {
        var pending = _referenceLoader.ReloadAsync(session, App.Settings.DeltaReference, capturedLap, capturedSamples);
        _delta = _referenceLoader.Reference;
        DeltaReferenceDisplay = _referenceLoader.Description;
        if (!await pending || !ReferenceEquals(session, _session)) return;
        _delta = _referenceLoader.Reference;
        DeltaReferenceDisplay = _referenceLoader.Description;
    }

    public void RefreshAfterDelete()
    {
        if (_session is null) return;
        var laps = App.LapRepo.GetForSession(_session.Id).OrderByDescending(l => l.Id).ToArray();
        RecentLaps.Clear();
        foreach (var lap in laps.Take(15)) RecentLaps.Add(new LapItem(lap));
        var best = laps.Where(l => l.Validity == LapValidity.Valid).MinBy(l => l.LapTimeSeconds);
        _bestLapSeconds = best?.LapTimeSeconds ?? float.MaxValue;
        LastLapTime = laps.Length == 0 ? "--:--.---" : LapTimeConverter.FormatLapTime(laps[0].LapTimeSeconds);
        BestLapTime = best is null ? "--:--.---" : LapTimeConverter.FormatLapTime(best.LapTimeSeconds);
        SessionBestDisplay = best is null ? "No clean laps yet" : $"Session best: L{best.LapNumber}";
        ReloadReference();
    }

    public void OnLapCompleted(Lap lap, TelemetrySample[] samples)
    {
        // A recovered save can belong to a session that ended while storage was unavailable.
        if (_session?.Id != lap.SessionId || RecentLaps.Any(l => l.Id == lap.Id)) return;
        LastLapTime = LapTimeConverter.FormatLapTime(lap.LapTimeSeconds);
        RecentLaps.Insert(0, new LapItem(lap));
        while (RecentLaps.Count > 15) RecentLaps.RemoveAt(RecentLaps.Count - 1);

        if (lap.Validity != LapValidity.Valid) return;

        if (lap.LapTimeSeconds < _bestLapSeconds)
        {
            _bestLapSeconds = lap.LapTimeSeconds;
            BestLapTime = LapTimeConverter.FormatLapTime(lap.LapTimeSeconds);
            SessionBestDisplay = $"Session best: L{lap.LapNumber}";
        }

        // Query the persisted best so changing modes cannot promote a slower newly completed lap.
        if (_session is not null && App.Settings.DeltaReference != DeltaReference.MarkedReference)
            _ = LoadReferenceAsync(_session, lap, samples);
    }
}

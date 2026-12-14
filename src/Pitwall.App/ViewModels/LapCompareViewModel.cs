using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pitwall.App.Infrastructure;
using Pitwall.App.Views;
using Pitwall.Core.Analysis;
using Pitwall.Core.Models;
using Pitwall.Core.TrackMaps;
using Pitwall.Storage;
using Pitwall.Storage.Blobs;

namespace Pitwall.App.ViewModels;

public enum XAxisMode { Distance, Time }

public enum MapColorMode { Speed, Delta, Throttle, Brake, Consistency }

/// <summary>Track positions (0..1) the delta is synced over; StartPct == EndPct syncs from a single point.</summary>
public sealed record DeltaSyncRange(double StartPct, double EndPct)
{
    public bool IsPoint => StartPct == EndPct;
}

public sealed partial class LoadedLap : ObservableObject
{
    public required ResampledLap Data { get; init; }
    public required Lap Meta { get; init; }
    public required Session? Session { get; init; }
    public TelemetrySample[] Samples { get; init; } = Array.Empty<TelemetrySample>();
    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _subtitle = "";
    /// <summary>Slot in the lap color palette (Settings → Colors → Laps).</summary>
    public required int ColorIndex { get; init; }

    public ScottPlot.Color PlotColor
    {
        get
        {
            var c = ColorSchemes.LapColor(ColorIndex);
            return new ScottPlot.Color(c.R, c.G, c.B);
        }
    }

    /// <summary>Call after the palette changes so bindings to <see cref="PlotColor"/> refresh.</summary>
    public void NotifyColorChanged() => OnPropertyChanged(nameof(PlotColor));

    [ObservableProperty] private bool _isReference;
    /// <summary>The lap Shift+drag offsets and the track map colors apply to.</summary>
    [ObservableProperty] private bool _isFocused;
    /// <summary>X-axis offset to align this lap with others, in the current axis units.</summary>
    [ObservableProperty] private double _xOffset;

    partial void OnXOffsetChanged(double value)
    {
        if (!double.IsFinite(value)) XOffset = 0;
    }
}

/// <summary>A coach note pinned to a track position on one of the loaded laps.</summary>
public sealed class NoteItem
{
    public required LapAnnotation Annotation { get; init; }
    public required LoadedLap Lap { get; init; }
    public required int Number { get; init; }
    public string Text => Annotation.Text;
    public ScottPlot.Color PlotColor => Lap.PlotColor;
    public string PositionText => $"{Annotation.LapDistPct * 100:0}%";
}

public partial class LapCompareViewModel : ObservableObject
{
    private readonly LapRepository _lapRepo;
    private readonly PitwallDataRoot _dataRoot;
    private readonly SessionRepository _sessionRepo;
    private readonly AnnotationRepository _annotationRepo;
    private readonly Func<Lap, Task<TelemetrySample[]>> _readSamples;
    private readonly Func<Task>? _beforeLoad;

    public ObservableCollection<LoadedLap> LoadedLaps { get; } = new();
    public ObservableCollection<NoteItem> Notes { get; } = new();

    [ObservableProperty] private string _statusMessage = "Load laps from the Browser tab.";
    [ObservableProperty] private XAxisMode _xAxisMode = XAxisMode.Distance;
    [ObservableProperty] private string _xAxisLabel = "Distance (m)";

    [ObservableProperty] private bool _showTrackMap = true;
    [ObservableProperty] private bool _showSpeed = true;
    [ObservableProperty] private bool _showThrottle = true;
    [ObservableProperty] private bool _showBrake = true;
    [ObservableProperty] private bool _showSteering = true;
    [ObservableProperty] private bool _showGear = true;
    [ObservableProperty] private bool _showDelta = true;
    [ObservableProperty] private bool _showConsistency = true;

    /// <summary>Track map: an imported KML if there is one, otherwise drawn from the reference lap.</summary>
    [ObservableProperty] private TrackMapData? _trackMap;
    [ObservableProperty] private MapColorMode _mapColorMode = MapColorMode.Speed;
    [ObservableProperty] private string _trackMapSource = "";

    // Playback cursor, in x-axis units
    [ObservableProperty] private double _cursorPosition;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private double _minCursorValue;
    [ObservableProperty] private double _maxCursorValue = 1.0;
    [ObservableProperty] private bool _zoomTogether;

    [ObservableProperty] private LoadedLap? _focusedLap;

    /// <summary>
    /// Delta sync: zero the delta at a track position (Start == End) or measure only a section,
    /// so an early mistake doesn't hide how the rest of the lap compares.
    /// </summary>
    [ObservableProperty] private DeltaSyncRange? _deltaSync;
    public bool HasDeltaSync => DeltaSync is not null;

    public bool HasLaps => LoadedLaps.Count > 0;
    public bool HasNotes => Notes.Count > 0;

    public event EventHandler? DataChanged;
    public event EventHandler? CursorMoved;
    public event EventHandler<long>? LapRemoved;
    public event EventHandler? ZoomResetRequested;

    private DispatcherTimer? _playTimer;
    private sealed class PendingLapLoad
    {
        public required int Generation { get; init; }
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly Dictionary<long, PendingLapLoad> _loadingLaps = new();
    private int _loadGeneration;

    public LapCompareViewModel(LapRepository lapRepo, PitwallDataRoot dataRoot,
        Func<Lap, Task<TelemetrySample[]>>? readSamples = null, Func<Task>? beforeLoad = null)
    {
        _lapRepo = lapRepo;
        _dataRoot = dataRoot;
        _sessionRepo = new SessionRepository(dataRoot);
        _annotationRepo = new AnnotationRepository(dataRoot);
        _readSamples = readSamples ?? (lap => LapBlobCodec.ReadAsync(_dataRoot.ResolveBlobPath(lap.BlobPath)));
        _beforeLoad = beforeLoad;
        Units.Changed += (_, _) => { RequestZoomReset(); RaiseDataChanged(); };
        ColorSchemes.Changed += (_, _) =>
        {
            foreach (var lap in LoadedLaps) lap.NotifyColorChanged();
            RaiseDataChanged();
        };
        LoadedLaps.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasLaps));
        Notes.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNotes));
    }

    private void RaiseDataChanged() => DataChanged?.Invoke(this, EventArgs.Empty);
    private void RequestZoomReset()
    {
        RefreshCoaching();
        ReadCursor();
        ZoomResetRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnXAxisModeChanged(XAxisMode value)
    {
        // Offsets are in axis units, so they don't carry over between distance and time.
        foreach (var lap in LoadedLaps) lap.XOffset = 0;
        UpdateAxisLabel();
        UpdateMaxCursor();
        CursorPosition = MinCursorValue;
        RequestZoomReset();
        RaiseDataChanged();
    }

    partial void OnMapColorModeChanged(MapColorMode value) => RaiseDataChanged();

    partial void OnDeltaSyncChanged(DeltaSyncRange? value)
    {
        OnPropertyChanged(nameof(HasDeltaSync));
        RaiseDataChanged();
    }

    /// <summary>Sets the delta sync from two X positions on the delta graph (equal = sync from a point).</summary>
    public void SetDeltaSync(double x1, double x2)
    {
        var reference = GetReferenceLap();
        if (reference is null) return;
        var start = PctAtX(reference, Math.Min(x1, x2));
        var end = x1 == x2 ? start : PctAtX(reference, Math.Max(x1, x2));
        DeltaSync = new DeltaSyncRange(start, BinAtPct(reference.Data, start) == BinAtPct(reference.Data, end) ? start : end);
    }

    [RelayCommand]
    private void ClearDeltaSync() => DeltaSync = null;

    partial void OnFocusedLapChanged(LoadedLap? value)
    {
        RefreshCoaching();
        foreach (var lap in LoadedLaps) lap.IsFocused = ReferenceEquals(lap, value);
        RaiseDataChanged();
    }

    partial void OnCursorPositionChanged(double value)
    {
        ReadCursor();
        CursorMoved?.Invoke(this, EventArgs.Empty);
    }

    public bool HasLapOrPendingLoad(long lapId) => _loadingLaps.ContainsKey(lapId) || LoadedLaps.Any(l => l.Meta.Id == lapId);

    public Task<bool> LoadLapAsync(Lap lap)
    {
        if (_loadingLaps.TryGetValue(lap.Id, out var existing)) return existing.Completion.Task;
        var pending = new PendingLapLoad { Generation = _loadGeneration };
        _loadingLaps.Add(lap.Id, pending);
        _ = CompleteLapLoadAsync(lap, pending);
        return pending.Completion.Task;
    }

    private bool IsCurrentLoad(long lapId, PendingLapLoad pending) => pending.Generation == _loadGeneration
        && _loadingLaps.TryGetValue(lapId, out var current) && ReferenceEquals(current, pending);

    private async Task CompleteLapLoadAsync(Lap lap, PendingLapLoad pending)
    {
        var success = false;
        LoadedLap? added = null;
        var oldReference = GetReferenceLap();
        var oldFocus = FocusedLap;
        try
        {
            if (LoadedLaps.Any(l => l.Meta.Id == lap.Id))
            {
                StatusMessage = $"Lap {lap.LapNumber} is already loaded.";
                success = true;
                return;
            }

            StatusMessage = $"Loading lap {lap.LapNumber}...";
            if (_beforeLoad is not null)
            {
                await _beforeLoad();
                if (!IsCurrentLoad(lap.Id, pending)) return;
            }
            var samples = await _readSamples(lap);
            if (!IsCurrentLoad(lap.Id, pending)) return;
            // A browser delete or a metadata repair can happen while the blob read is pending.
            var currentLap = _lapRepo.Get(lap.Id);
            if (currentLap is null)
            {
                StatusMessage = "This lap was deleted while it was loading.";
                return;
            }
            lap = currentLap;
            if (samples.Length < 10)
            {
                StatusMessage = "Lap has too few samples.";
                return;
            }

            var resampled = LapResampler.Resample((int)lap.Id, samples, samples[0].Lat, samples[0].Lon, lap.Details.Warning == null ? lap.LapTimeSeconds : 0,
                isFullLap: lap.Validity is not (LapValidity.Incomplete or LapValidity.InProgress));
            if (!LapResampler.AreCompatible(resampled, resampled))
            {
                StatusMessage = "This lap has discontinuous or invalid telemetry and cannot be plotted as a continuous trace.";
                return;
            }
            var session = _sessionRepo.Get(lap.SessionId);
            foreach (var existing in LoadedLaps)
            {
                if (LapComparisonPolicy.Incompatibility(existing.Session, existing.Data, session, resampled) is { } reason)
                {
                    StatusMessage = reason;
                    return;
                }
            }

            var loaded = new LoadedLap
            {
                Data = resampled,
                Meta = lap,
                Session = session,
                Samples = samples,
                Label = $"L{lap.LapNumber}  {LapTimeConverter.FormatLapTime(lap.LapTimeSeconds)}",
                Subtitle = Subtitle(lap, session),
                ColorIndex = NextColorIndex()
            };
            var annotations = _annotationRepo.GetForLap(lap.Id);
            loaded.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(LoadedLap.XOffset))
                {
                    UpdateMaxCursor();
                    RaiseDataChanged();
                }
            };
            oldReference = GetReferenceLap();
            oldFocus = FocusedLap;
            added = loaded;
            LoadedLaps.Add(loaded);

            // The first lap is the reference, or a lap marked as reference in the Browser takes over.
            if (LoadedLaps.Count == 1 || lap.IsReference) MakeReference(loaded);
            if (!loaded.IsReference) FocusedLap = loaded;
            else FocusedLap ??= loaded;

            foreach (var note in annotations) AddNoteItem(note, loaded);

            UpdateAxisLabel();
            UpdateMaxCursor();
            UpdateTrackMap();
            UpdatePanelVisibility();
            StatusMessage = $"{LoadedLaps.Count} lap(s) loaded.";
            RequestZoomReset();
            RaiseDataChanged();
            success = true;
        }
        catch (Exception ex)
        {
            if (added is not null && LoadedLaps.Remove(added))
            {
                _axes.Remove(added);
                foreach (var note in Notes.Where(n => n.Lap == added).ToArray()) Notes.Remove(note);
                if (oldReference != null && LoadedLaps.Contains(oldReference)) MakeReference(oldReference);
                FocusedLap = oldFocus;
                UpdateMaxCursor();
                UpdateAxisLabel();
                UpdatePanelVisibility();
            }
            if (IsCurrentLoad(lap.Id, pending)) StatusMessage = $"Load failed: {ex.Message}";
        }
        finally
        {
            if (IsCurrentLoad(lap.Id, pending)) _loadingLaps.Remove(lap.Id);
            pending.Completion.TrySetResult(success);
        }
    }

    private bool CancelLapLoad(long lapId)
    {
        if (!_loadingLaps.Remove(lapId, out var pending)) return false;
        pending.Completion.TrySetResult(false);
        return true;
    }

    public void RefreshLapMetadata(long lapId)
    {
        var loaded = LoadedLaps.FirstOrDefault(l => l.Meta.Id == lapId);
        var current = _lapRepo.Get(lapId);
        if (loaded is null || current is null) return;
        loaded.Meta.Label = current.Label;
        loaded.Subtitle = Subtitle(loaded.Meta, loaded.Session);
        RaiseDataChanged();
    }

    private static string Subtitle(Lap lap, Session? session)
    {
        if (session is null) return "";
        var track = TitleCaseHelper.ToTitleCase(session.TrackName);
        var when = session.Type == SessionType.Imported
            ? (string.IsNullOrEmpty(session.DriverName) ? "imported" : session.DriverName)
            : session.StartedUtc.ToLocalTime().ToString("MMM d");
        var label = string.IsNullOrEmpty(lap.Label) || lap.Label == session.DriverName ? "" : $" · {lap.Label}";
        return $"{track} · {when}{label}";
    }

    /// <summary>First palette slot not already used, so removing a lap frees its color.</summary>
    private int NextColorIndex()
    {
        for (var i = 0; i < ColorSchemes.LapColorCount; i++)
            if (LoadedLaps.All(l => l.ColorIndex != i)) return i;
        return LoadedLaps.Count % ColorSchemes.LapColorCount;
    }

    [RelayCommand]
    private void RemoveLap(LoadedLap? lap)
    {
        if (lap is null || !LoadedLaps.Contains(lap)) return;
        var id = lap.Meta.Id;
        CancelLapLoad(id);
        LoadedLaps.Remove(lap);
        _axes.Remove(lap);
        if (LoadedLaps.Count == 0) DeltaSync = null;
        foreach (var note in Notes.Where(n => n.Lap == lap).ToList()) Notes.Remove(note);
        RenumberNotes();
        if (lap.IsReference && LoadedLaps.Count > 0) MakeReference(LoadedLaps[0]);
        if (ReferenceEquals(FocusedLap, lap))
            FocusedLap = LoadedLaps.LastOrDefault(l => !l.IsReference) ?? LoadedLaps.FirstOrDefault();
        UpdateMaxCursor();
        UpdateAxisLabel();
        UpdateTrackMap();
        UpdatePanelVisibility();
        LapRemoved?.Invoke(this, id);
        StatusMessage = LoadedLaps.Count == 0 ? "Load laps from the Browser tab." : $"{LoadedLaps.Count} lap(s) loaded.";
        RequestZoomReset();
        RaiseDataChanged();
    }

    public void RemoveLapById(long lapId)
    {
        var cancelled = CancelLapLoad(lapId);
        var lap = LoadedLaps.FirstOrDefault(l => l.Meta.Id == lapId);
        if (lap is not null) RemoveLap(lap);
        else if (cancelled) LapRemoved?.Invoke(this, lapId);
    }

    [RelayCommand]
    private void ClearAllLaps()
    {
        _loadGeneration++;
        var ids = LoadedLaps.Select(l => l.Meta.Id).Concat(_loadingLaps.Keys).Distinct().ToList();
        foreach (var pending in _loadingLaps.Values) pending.Completion.TrySetResult(false);
        _loadingLaps.Clear();
        LoadedLaps.Clear();
        _axes.Clear();
        Notes.Clear();
        FocusedLap = null;
        DeltaSync = null;
        TrackMap = null;
        TrackMapSource = "";
        UpdateMaxCursor();
        UpdateAxisLabel();
        UpdatePanelVisibility();
        foreach (var id in ids) LapRemoved?.Invoke(this, id);
        StatusMessage = "All laps cleared.";
        RequestZoomReset();
        RaiseDataChanged();
    }

    [RelayCommand]
    private void SetReference(LoadedLap? lap)
    {
        if (lap is null || lap.IsReference || !LoadedLaps.Contains(lap)) return;
        MakeReference(lap);
        if (ReferenceEquals(FocusedLap, lap))
            FocusedLap = LoadedLaps.LastOrDefault(l => !l.IsReference) ?? lap;
        UpdateAxisLabel();
        UpdateMaxCursor();
        UpdateTrackMap();
        RequestZoomReset();
        RaiseDataChanged();
    }

    private void MakeReference(LoadedLap lap)
    {
        foreach (var l in LoadedLaps) l.IsReference = ReferenceEquals(l, lap);
    }

    [RelayCommand]
    private void ResetOffset(LoadedLap? lap)
    {
        if (lap is null) return;
        lap.XOffset = 0;
    }

    /// <summary>Called by the view during Shift+drag to update the focused lap's offset in real time.</summary>
    public void ApplyOffsetDelta(double deltaX)
    {
        if (FocusedLap is null || !double.IsFinite(deltaX)) return;
        FocusedLap.XOffset += deltaX;
    }

    [RelayCommand]
    private void TogglePlayback()
    {
        if (IsPlaying)
        {
            _playTimer?.Stop();
            IsPlaying = false;
        }
        else
        {
            if (LoadedLaps.Count == 0) return;
            _playTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) }; // ~30fps
            _playTimer.Tick -= PlayTick;
            _playTimer.Tick += PlayTick;
            ReadCursor();
            if (GetReferenceLap() is { } lap)
            {
                var (start,end) = PlaybackBounds(lap);
                if (_playTime < start || _playTime >= end) MoveCursor(lap,start);
            }
            _clock.Restart();
            IsPlaying = true;
            _playTimer.Start();
        }
    }

    [RelayCommand]
    private void ResetZoom() { RequestZoomReset(); RaiseDataChanged(); }

    [RelayCommand]
    private void ExportCsv()
    {
        if (LoadedLaps.Count == 0) { StatusMessage = "No laps loaded."; return; }
        var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "CSV files (*.csv)|*.csv", FileName = "pitwall_export.csv" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var refLap = GetReferenceLap() ?? LoadedLaps[0];
            var csv = LoadedLaps.Count == 1
                ? Core.Export.CsvExporter.ExportSamples(refLap.Samples, refLap.Label)
                : Core.Export.CsvExporter.ExportMultiLap(LoadedLaps.Select(l => ($"{l.Label} #{l.Meta.Id}{(l.IsReference ? " REF" : "")}", l.Data)).ToList(), refLap.Data);
            Core.Export.CsvExporter.WriteAtomic(dlg.FileName, csv);
            StatusMessage = $"Exported to {Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex) { StatusMessage = $"Export failed: {ex.Message}"; }
    }

    // ============ X axis ============

    /// <summary>Meters per unit of LapDistPct for the reference lap's track, or 100 (percent) if unknown.</summary>
    private double DistanceScale
    {
        get
        {
            var length = GetReferenceLap()?.Session?.TrackLengthMeters ?? 0;
            return length > 0 ? length : 100.0;
        }
    }

    private bool DistanceInMeters => (GetReferenceLap()?.Session?.TrackLengthMeters ?? 0) > 0;

    private void UpdateAxisLabel() =>
        XAxisLabel = XAxisMode == XAxisMode.Time ? "Elapsed Time (s)"
                   : DistanceInMeters ? "Distance (m)" : "Track Position (%)";

    private readonly Dictionary<LoadedLap,(XAxisMode Mode,double Offset,double Scale,double[] X)> _axes = new();
    public double[] GetXValues(LoadedLap lap)
    {
        var scale = DistanceScale;
        if (!_axes.TryGetValue(lap,out var axis) || axis.Mode != XAxisMode || axis.Offset != lap.XOffset || axis.Scale != scale)
            _axes[lap] = axis = (XAxisMode, lap.XOffset, scale, GetXValues(lap.Data, lap.XOffset));
        return axis.X;
    }

    /// <summary>Derived delta and consistency values share the reference's track-position axis.</summary>
    public double[] GetComparisonXValues() => GetReferenceLap() is { } reference ? GetXValues(reference) : Array.Empty<double>();

    public double[] GetXValues(ResampledLap lap, double offset)
    {
        var dst = new double[lap.Bins];
        if (XAxisMode == XAxisMode.Distance)
        {
            var scale = DistanceScale;
            for (var i = 0; i < dst.Length; i++) dst[i] = lap.LapDistPct[i] * scale + offset;
        }
        else
        {
            for (var i = 0; i < dst.Length; i++) dst[i] = lap.ElapsedTime[i] + offset;
        }
        return dst;
    }

    /// <summary>X position of a track position on a lap (including its offset).</summary>
    public double XAtPct(LoadedLap lap, double pct)
    {
        if (XAxisMode == XAxisMode.Distance) return pct * DistanceScale + lap.XOffset;
        return Interpolate(lap.Data.LapDistPct.Select(p => (double)p).ToArray(), lap.Data.ElapsedTime, pct) + lap.XOffset;
    }

    /// <summary>Track position at an X value on a lap's trace.</summary>
    public double PctAtX(LoadedLap lap, double x)
    {
        return Interpolate(GetXValues(lap), lap.Data.LapDistPct, x);
    }

    private static double Interpolate(double[] xs, float[] values, double target)
    {
        if (xs.Length == 0 || !double.IsFinite(target)) return 0;
        if (target <= xs[0]) return values[0];
        if (target >= xs[^1]) return values[^1];
        var index = Array.BinarySearch(xs, target);
        if (index >= 0) return values[index];
        var hi = ~index;
        var lo = hi - 1;
        var span = xs[hi] - xs[lo];
        return span > 0 ? values[lo] + (values[hi] - values[lo]) * (target - xs[lo]) / span : values[lo];
    }

    /// <summary>Nearest resampled bin for a track position (bins are evenly spaced in position).</summary>
    public static int BinAtPct(ResampledLap lap, double pct)
    {
        if (lap.Bins == 0 || !double.IsFinite(pct)) return 0;
        var index = Array.BinarySearch(lap.LapDistPct, (float)pct);
        if (index >= 0) return index;
        var hi = ~index;
        if (hi == 0) return 0;
        if (hi == lap.Bins) return lap.Bins - 1;
        return pct - lap.LapDistPct[hi - 1] < lap.LapDistPct[hi] - pct ? hi - 1 : hi;
    }

    public static double MapValueAtPct(ResampledLap lap, float[] values, double pct) =>
        !double.IsFinite(pct) || pct < lap.CoverageStartPct || pct > lap.CoverageEndPct
            ? double.NaN : values[BinAtPct(lap, pct)];

    public LoadedLap? GetReferenceLap() => LoadedLaps.FirstOrDefault(l => l.IsReference);

    private void UpdateMaxCursor()
    {
        if (LoadedLaps.Count == 0)
        {
            _playTimer?.Stop();
            IsPlaying = false;
            MinCursorValue = 0;
            MaxCursorValue = 1;
            CursorPosition = 0;
            return;
        }
        var axes = LoadedLaps.Select(GetXValues).ToArray();
        MinCursorValue = axes.Min(xs => xs[0]);
        MaxCursorValue = axes.Max(xs => xs[^1]);
        CursorPosition = Math.Clamp(CursorPosition, MinCursorValue, MaxCursorValue);
    }

    /// <summary>Delta and consistency need at least two laps; hide them when there's only one.</summary>
    private void UpdatePanelVisibility()
    {
        ShowDelta = LoadedLaps.Count >= 2;
        ShowConsistency = LoadedLaps.Count >= 2;
    }

    /// <summary>Get the bin index for a given cursor X value.</summary>
    public int GetBinForCursor(LoadedLap lap, double cursorX)
    {
        var xs = GetXValues(lap);
        if (xs.Length == 0) return 0;
        if (!double.IsFinite(cursorX)) return 0;
        var index = Array.BinarySearch(xs, cursorX);
        if (index >= 0) return index;
        var hi = ~index;
        if (hi == 0) return 0;
        if (hi == xs.Length) return xs.Length - 1;
        return cursorX - xs[hi - 1] < xs[hi] - cursorX ? hi - 1 : hi;
    }

    // ============ Consistency ============

    /// <summary>Speed spread across the loaded laps at each track position, or null with fewer than two laps.</summary>
    public ConsistencyAnalyzer.Result? ComputeConsistency() =>
        LoadedLaps.Count >= 2 ? ConsistencyAnalyzer.Compute(LoadedLaps.Select(l => l.Data).ToList()) : null;

    // ============ Notes ============

    /// <summary>Adds a note at an X position on the reference lap (the one notes are compared against).</summary>
    public void AddNoteAt(double x)
    {
        var lap = GetReferenceLap();
        if (lap is null) return;
        var pct = (float)PctAtX(lap, x);
        var text = PitwallDialog.Prompt("Add note",
            $"Note at {pct * 100:0}% of the lap on {lap.Label.Replace("  ", " ")}, e.g. \"brake at the 100 board\".");
        if (string.IsNullOrWhiteSpace(text)) return;

        if (!LoadedLaps.Contains(lap)) return;
        try
        {
            var annotation = new LapAnnotation { LapId = lap.Meta.Id, LapDistPct = pct, Text = text, CreatedUtc = DateTime.UtcNow };
            _annotationRepo.Insert(annotation);
            AddNoteItem(annotation, lap);
            RaiseDataChanged();
        }
        catch (Exception ex) { StatusMessage = $"Couldn't save note: {ex.Message}"; }
    }

    [RelayCommand]
    private void DeleteNote(NoteItem? note)
    {
        if (note is null) return;
        try
        {
            _annotationRepo.Delete(note.Annotation.Id);
            // Renumbering replaces NoteItem objects. A menu opened before renumbering still
            // holds the old item, so remove by the persistent annotation ID.
            foreach (var item in Notes.Where(n => n.Annotation.Id == note.Annotation.Id).ToList()) Notes.Remove(item);
            RenumberNotes();
            RaiseDataChanged();
        }
        catch (Exception ex) { StatusMessage = $"Couldn't delete note: {ex.Message}"; }
    }

    private void AddNoteItem(LapAnnotation annotation, LoadedLap lap)
    {
        if (!float.IsFinite(annotation.LapDistPct) || annotation.LapDistPct is < 0 or > 1) return;
        Notes.Add(new NoteItem { Annotation = annotation, Lap = lap, Number = 0 });
        RenumberNotes();
    }

    /// <summary>Numbers notes in track order so the map pins and list match.</summary>
    private void RenumberNotes()
    {
        var ordered = Notes.OrderBy(n => n.Annotation.LapDistPct).ToList();
        Notes.Clear();
        for (var i = 0; i < ordered.Count; i++)
            Notes.Add(new NoteItem { Annotation = ordered[i].Annotation, Lap = ordered[i].Lap, Number = i + 1 });
    }

    // ============ Track map ============

    [RelayCommand]
    private void ImportTrackMap()
    {
        var session = GetReferenceLap()?.Session;
        if (session is null)
        {
            StatusMessage = "Load at least one lap first so Pitwall knows which track this is.";
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "KML files (*.kml)|*.kml|All files (*.*)|*.*",
            Title = "Import Track Map KML"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            StatusMessage = "Parsing KML...";
            var mapData = KmlTrackParser.Parse(dlg.FileName, session.TrackName, session.TrackConfig);
            KmlTrackParser.Save(mapData, KmlTrackParser.GetStoragePath(_dataRoot.RootPath, session.TrackName, session.TrackConfig));
            UpdateTrackMap();
            StatusMessage = $"Track map imported for {TitleCaseHelper.ToTitleCase(session.TrackName)}.";
            RaiseDataChanged();
        }
        catch (Exception ex)
        {
            StatusMessage = $"KML import failed: {ex.Message}";
        }
    }

    /// <summary>Uses an imported KML for the track if there is one, otherwise draws the map from the reference lap.</summary>
    private void UpdateTrackMap()
    {
        var reference = GetReferenceLap();
        if (reference is null)
        {
            TrackMap = null;
            TrackMapSource = "";
            return;
        }

        var session = reference.Session;
        if (session is not null)
        {
            try
            {
                var imported = KmlTrackParser.TryLoadForTrack(_dataRoot.RootPath, session.TrackName, session.TrackConfig);
                if (imported is not null)
                {
                    TrackMap = imported;
                    TrackMapSource = "From imported KML";
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                // A broken cached map falls back to the lap-drawn one.
            }
        }

        if (!reference.Data.IsFullLap || !reference.Data.HasContinuousCoverage)
        {
            TrackMap = null;
            TrackMapSource = "A complete lap or imported KML is needed to draw the track map.";
            return;
        }
        TrackMap = TrackMapBuilder.FromLap(reference.Data, session?.TrackName ?? "", session?.TrackConfig ?? "");
        TrackMapSource = TrackMap is null
            ? "Couldn't draw a map from this lap"
            : $"Drawn from {reference.Label.Split(' ')[0]}'s telemetry · import a KML for the exact layout";
    }
}

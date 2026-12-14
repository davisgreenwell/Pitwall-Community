using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pitwall.App.Infrastructure;
using Pitwall.App.Views;
using Pitwall.Core.Analysis;
using Pitwall.Core.Models;
using Pitwall.Storage;

namespace Pitwall.App.ViewModels;

public partial class SessionBrowserViewModel : ObservableObject
{
    private readonly SessionRepository _sessionRepo;
    private readonly LapRepository _lapRepo;

    public ObservableCollection<SessionItem> Sessions { get; } = new();
    public ICollectionView SessionsView { get; }
    public ObservableCollection<LapItem> Laps { get; } = new();

    [ObservableProperty] private SessionItem? _selectedSession;
    [ObservableProperty] private LapItem? _selectedLap;
    [ObservableProperty] private string _sessionFilter = "";
    [ObservableProperty] private string _theoreticalBestDisplay = "—";
    [ObservableProperty] private string _theoreticalBestDetail = "";
    [ObservableProperty] private string _bestLapDisplay = "—";
    [ObservableProperty] private string _consistencyDisplay = "—";
    [ObservableProperty] private string _consistencyDetail = "";
    [ObservableProperty] private string _lapCountDisplay = "—";

    public event EventHandler<Lap>? LapOpenRequested;
    public event EventHandler<Lap>? LapRemoveRequested;
    /// <summary>Raised when sessions or laps are added, deleted, or imported.</summary>
    public event EventHandler? DataChanged;
    public event EventHandler? DeletionChanged;
    [ObservableProperty] private string _browserNotice = "";
    [RelayCommand]
    private void UndoDelete()
    {
        try
        {
            if (!_lapRepo.Root.Undo()) { BrowserNotice = "No recent deletion."; return; }
            Refresh();
            BrowserNotice = "Restored.";
            DataChanged?.Invoke(this, EventArgs.Empty);
            DeletionChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) { PitwallDialog.Show("Undo", ex.Message); }
    }
    /// <summary>Raised when a marked reference or a persisted best-lap candidate changes.</summary>
    public event EventHandler? ReferenceChanged;
    public event EventHandler<long>? LapMetadataChanged;

    /// <summary>Set of lap IDs currently loaded in the compare tab, for showing X buttons.</summary>
    private readonly HashSet<long> _comparedLapIds = new();

    public SessionBrowserViewModel(SessionRepository sessionRepo, LapRepository lapRepo)
    {
        _sessionRepo = sessionRepo;
        _lapRepo = lapRepo;
        SessionsView = CollectionViewSource.GetDefaultView(Sessions);
        SessionsView.Filter = o => o is SessionItem s && s.Matches(SessionFilter);
        Refresh();
    }

    partial void OnSessionFilterChanged(string value) => SessionsView.Refresh();

    /// <summary>Reloads the session list, keeping the selection if it still exists (else the newest).</summary>
    public void Refresh(long? selectSessionId = null)
    {
        var keep = selectSessionId ?? SelectedSession?.Id;
        var summaries = _sessionRepo.GetLapSummaries();
        var sessions = _sessionRepo.GetAll();
        Sessions.Clear();
        foreach (var s in sessions)
        {
            var item = new SessionItem(s);
            if (summaries.TryGetValue(s.Id, out var sum))
            {
                item.LapCount = sum.LapCount;
                item.BestValidTime = sum.BestValidTime;
            }
            Sessions.Add(item);
        }
        SelectedSession = Sessions.FirstOrDefault(s => s.Id == keep) ?? Sessions.FirstOrDefault();
    }

    partial void OnSelectedSessionChanged(SessionItem? value) => ReloadLaps();

    private void ReloadLaps()
    {
        Laps.Clear();
        if (SelectedSession is null) { RecomputeAnalysis(); return; }
        foreach (var l in _lapRepo.GetForSession(SelectedSession.Id))
            Laps.Add(new LapItem(l) { IsCompared = _comparedLapIds.Contains(l.Id) });
        RecomputeAnalysis();
    }

    private void RecomputeAnalysis()
    {
        var laps = Laps.Select(l => l.Model).ToList();
        var valid = laps.Where(l => l.Validity == LapValidity.Valid && l.LapTimeSeconds >= 5f).ToList();

        LapCountDisplay = laps.Count == 0 ? "—" : $"{laps.Count} total · {valid.Count} clean";
        if (SelectedSession is not null)
        {
            SelectedSession.LapCount = laps.Count;
            SelectedSession.BestValidTime = valid.Count > 0 ? valid.Min(l => l.LapTimeSeconds) : null;
        }

        var best = valid.OrderBy(l => l.LapTimeSeconds).FirstOrDefault();
        var tb = valid.Count > 0 && valid.All(l => l.SectorTimes.Length == 0 || l.Details.SectorLayout != null) ? TheoreticalBest.Compute(valid) : null;
        var bestSectors = tb?.BestSectorTimes;

        foreach (var item in Laps)
        {
            item.IsBest = best is not null && item.Id == best.Id;
            item.Sectors = item.Model.SectorTimes
                .Select((t, i) => new SectorCell(t.ToString("0.000"),
                    item.Validity == LapValidity.Valid && bestSectors is not null && i < bestSectors.Length
                    && Math.Abs(t - bestSectors[i]) < 0.0005f))
                .ToList();
        }

        if (best is null)
        {
            BestLapDisplay = TheoreticalBestDisplay = ConsistencyDisplay = laps.Count == 0 ? "—" : "No clean laps";
            TheoreticalBestDetail = ConsistencyDetail = "";
            return;
        }

        BestLapDisplay = $"L{best.LapNumber}  {LapTimeConverter.FormatLapTime(best.LapTimeSeconds)}";

        if (tb is null || tb.TotalTimeSeconds <= 0)
        {
            TheoreticalBestDisplay = "—";
            TheoreticalBestDetail = "Needs known, matching sector boundaries.";
        }
        else
        {
            var delta = tb.TotalTimeSeconds - best.LapTimeSeconds;
            TheoreticalBestDisplay = $"{LapTimeConverter.FormatLapTime(tb.TotalTimeSeconds)}   ({DeltaConverter.FormatDelta(delta)})";
            var lapNumbers = tb.SourceLapIds.Select(id => laps.FirstOrDefault(l => l.Id == id)?.LapNumber.ToString() ?? "?");
            TheoreticalBestDetail = "Best sectors from L" + string.Join(" · L", lapNumbers);
        }

        if (valid.Count < 2)
        {
            ConsistencyDisplay = "—";
            ConsistencyDetail = "Needs two or more clean laps.";
        }
        else
        {
            var mean = valid.Average(l => l.LapTimeSeconds);
            var stdDev = Math.Sqrt(valid.Average(l => Math.Pow(l.LapTimeSeconds - mean, 2)));
            ConsistencyDisplay = $"±{stdDev:0.000} s";
            ConsistencyDetail = $"Spread of {valid.Count} clean laps around their {LapTimeConverter.FormatLapTime(mean)} average.";
        }
    }

    [RelayCommand]
    private void OpenLap(LapItem? lap)
    {
        if (lap is null) return;
        _comparedLapIds.Add(lap.Id);
        lap.IsCompared = true;
        LapOpenRequested?.Invoke(this, lap.Model);
    }

    [RelayCommand]
    private void RemoveFromCompare(LapItem? lap)
    {
        if (lap is null) return;
        _comparedLapIds.Remove(lap.Id);
        lap.IsCompared = false;
        LapRemoveRequested?.Invoke(this, lap.Model);
    }

    public void MarkLapRemoved(long lapId)
    {
        _comparedLapIds.Remove(lapId);
        foreach (var item in Laps)
        {
            if (item.Id == lapId) item.IsCompared = false;
        }
    }

    [RelayCommand]
    private async Task ToggleReferenceAsync(LapItem? lap)
    {
        if (lap is null) return;
        var mark = !lap.IsReference;
        if (mark)
        {
            try
            {
                var data = await Storage.Blobs.LapBlobCodec.ReadAsync(_lapRepo.Root.ResolveBlobPath(lap.Model.BlobPath));
                LiveReferenceLoader.Build(lap.Model, data, "Marked");
                if (!Laps.Contains(lap) || _lapRepo.Get(lap.Id) is null) return;
            }
            catch (Exception ex)
            {
                BrowserNotice = $"Reference unchanged. {ex.Message}";
                return;
            }
        }
        if (!TryPersist(() => _lapRepo.SetReference(lap.Id, mark), "Reference lap")) return;
        // Only one reference per track/car, and every lap in a session shares that combo.
        foreach (var item in Laps) item.IsReference = mark && item.Id == lap.Id;
        ReferenceChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RenameLap(LapItem? lap)
    {
        if (lap is null) return;
        var name = PitwallDialog.Prompt("Rename lap", $"Label for lap {lap.LapNumber}, e.g. \"new brake points\". Leave empty to clear.", lap.Label);
        if (name is null) return;
        if (!TryPersist(() => _lapRepo.SetLabel(lap.Id, string.IsNullOrEmpty(name) ? null : name), "Rename lap")) return;
        lap.Label = name;
        LapMetadataChanged?.Invoke(this, lap.Id);
    }

    [RelayCommand]
    private void DeleteLap(LapItem? lap)
    {
        if (lap is null) return;
        if (!PitwallDialog.Confirm("Delete lap",
                $"Delete lap {lap.LapNumber} ({LapTimeConverter.FormatLapTime(lap.LapTimeSeconds)}) and its telemetry? Undo is available for 5 minutes or until the next delete.",
                "Delete", danger: true)) return;

        if (!TryPersist(() => _lapRepo.Root.Trash(lap.Id, false), "Delete lap")) return;
        if (lap.IsCompared) RemoveFromCompare(lap);
        Laps.Remove(lap);
        RecomputeAnalysis();
        DataChanged?.Invoke(this, EventArgs.Empty);
        BrowserNotice = "Deleted · Undo for 5 min";
        DeletionChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void DeleteSession(SessionItem? session)
    {
        if (session is null) return;
        if (App.Capture.CurrentSession?.Id == session.Id || App.Capture.HasPendingLapsForSession(session.Id))
        {
            PitwallDialog.Show("Delete session", "This session is recording or has unsaved laps. Stop capture and finish saving before deleting it.");
            return;
        }
        if (!PitwallDialog.Confirm("Delete session",
                $"Delete {session.TrackDisplay} · {session.CarDisplay} from {session.Date}, including {session.SummaryDisplay.ToLowerInvariant()}? Undo is available for 5 minutes or until the next delete.",
                "Delete", danger: true)) return;

        List<Lap> compared = new();
        if (!TryPersist(() =>
            {
                compared = _lapRepo.GetForSession(session.Id).Where(l => _comparedLapIds.Contains(l.Id)).ToList();
                _lapRepo.Root.Trash(session.Id, true);
            }, "Delete session")) return;
        foreach (var lap in compared)
        {
            _comparedLapIds.Remove(lap.Id);
            LapRemoveRequested?.Invoke(this, lap);
        }
        Refresh();
        DataChanged?.Invoke(this, EventArgs.Empty);
        BrowserNotice = "Deleted · Undo for 5 min";
        DeletionChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task ExportLap(LapItem? lap)
    {
        if (lap is null || SelectedSession is null) return;
        var session = SelectedSession;
        var hide = App.Settings.AnonymousShares;
        var identity = hide ? "Name, iRating, lap label and capture date omitted" :
            $"{session.Model.DriverName} · iRating {session.Model.DriverIRating} · {lap.Label} · {lap.Model.CapturedUtc.ToLocalTime():g}";
        if (!PitwallDialog.Confirm("Review shared lap",
            $"{session.TrackDisplay} · {session.CarDisplay} · L{lap.LapNumber}\n{identity}\n\nIncludes telemetry, validity and times. Change privacy in Settings.", "Choose file")) return;
        var name = $"{session.TrackDisplay} {session.CarDisplay} L{lap.LapNumber} {LapTimeConverter.FormatLapTime(lap.LapTimeSeconds)}";
        var safe = string.Concat(name.Split(Path.GetInvalidFileNameChars())).Replace(':', '.').Replace("—", "-");
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Share lap",
            Filter = "Pitwall lap (*.pwtshare)|*.pwtshare",
            FileName = safe + ".pwtshare"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            await App.Sharing.ExportAsync(dlg.FileName, lap.Model, session.Model, hide);
        }
        catch (Exception ex)
        {
            PitwallDialog.Show("Share lap", $"Couldn't export the lap: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ImportIbtAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Import offline recording", Filter = "iRacing telemetry (*.ibt)|*.ibt" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            BrowserNotice = "Reading recording…";
            using var recording = await Task.Run(() => new Telemetry.IbtRecording(dlg.FileName));
            if (recording.AlreadyImported(_lapRepo.Root)) { BrowserNotice = "Already imported."; return; }
            BrowserNotice = "";
            if (!PitwallDialog.Confirm("Offline recording", recording.Preview, "Import")) return;
            BrowserNotice = "Importing…";
            var session = await Task.Run(() => recording.Import(_lapRepo.Root));
            SessionFilter = "";
            Refresh(session.Id);
            DataChanged?.Invoke(this, EventArgs.Empty);
            BrowserNotice = $"Imported {Laps.Count} laps.";
        }
        catch (Exception ex) { BrowserNotice = "Import failed"; PitwallDialog.Show("Offline recording", ex.Message); }
    }

    [RelayCommand]
    private async Task ImportLap()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import a shared lap",
            Filter = "Pitwall lap (*.pwtshare)|*.pwtshare|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var (session, _) = await App.Sharing.ImportAsync(dlg.FileName);
            SessionFilter = "";
            Refresh(session.Id);
            DataChanged?.Invoke(this, EventArgs.Empty);
            ReferenceChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            PitwallDialog.Show("Import lap", $"Couldn't import {Path.GetFileName(dlg.FileName)}: {ex.Message}");
        }
    }

    public void OnLapCompleted(Lap lap)
    {
        if (SelectedSession?.Id == lap.SessionId)
        {
            if (Laps.Any(l => l.Id == lap.Id)) return;
            Laps.Add(new LapItem(lap));
            RecomputeAnalysis();
        }
        else if (Sessions.FirstOrDefault(s => s.Id == lap.SessionId) is { } session)
        {
            var stored = _lapRepo.GetForSession(lap.SessionId);
            session.LapCount = stored.Count;
            session.BestValidTime = stored.Where(l => l.Validity == LapValidity.Valid && l.LapTimeSeconds >= 5)
                .Select(l => (float?)l.LapTimeSeconds).Min();
        }
        else
        {
            Refresh();
        }
        DataChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Called when the capture service opens a new session, so it shows up straight away.</summary>
    public void OnSessionStarted(Session session) => Refresh(session.Id);

    private static bool TryPersist(Action action, string title)
    {
        try { action(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            PitwallDialog.Show(title, $"Couldn't save this change: {ex.Message}");
            return false;
        }
    }
}

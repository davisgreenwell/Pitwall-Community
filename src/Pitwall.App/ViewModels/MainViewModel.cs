using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pitwall.App.Infrastructure;
using Pitwall.Storage;
using Pitwall.Telemetry;

namespace Pitwall.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly TelemetryCaptureService _capture;
    private Task _timingRepairTask = Task.CompletedTask;

    [ObservableProperty] private string _statusMessage = "Idle";
    [ObservableProperty] private bool _isCapturing;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private int _selectedTabIndex;

    public LiveViewModel Live { get; }
    public SessionBrowserViewModel Browser { get; }
    public LapCompareViewModel Compare { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty] private string _health = "";
    private readonly System.Windows.Threading.DispatcherTimer _healthTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _seconds;
    private void CheckHealth()
    {
        Health = !_capture.IsRunning ? "" : !_capture.IsConnected ? "Waiting for simulator" : _capture.StoragePaused ? $"CAPTURE PAUSED · {_capture.PendingLapCount} unsaved" :
            !string.IsNullOrEmpty(_capture.MissingChannels) ? $"Missing channels · {_capture.MissingChannels}" :
            $"{_capture.FramesPerSecond} Hz   ·   {_capture.SkippedTicks ?? 0} skipped   ·   {_capture.MaxGap * 1000:0} ms max gap   ·   {_capture.PendingLapCount} pending" +
            (_capture.Fuel is float fuel ? $"   ·   {fuel:0.0} L" : "") +
            (_capture.TrackTemp is float track ? $"   ·   {track:0.#} °C track" : "");
        if (++_seconds % 60 == 0 && !Settings.IsMovingData)
            _ = Task.Run(() => { try { App.DataRoot.PurgeExpired(); } catch (Exception ex) { AppLog.Warn("Cleanup deferred", ex); } });
    }

    public bool CanCapture => !App.IsDemo;
    [RelayCommand]
    private void OpenDemo()
    {
        try
        {
            var process = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            process.ArgumentList.Add("--demo");
            System.Diagnostics.Process.Start(process);
        }
        catch (Exception ex) { Views.PitwallDialog.Show("Demo", ex.Message); }
    }

    public async Task StartDemoAsync()
    {
        var laps = Browser.Laps.Where(l => l.Validity == Core.Models.LapValidity.Valid).OrderBy(l => l.LapTimeSeconds).ToList();
        if (laps.Count < 2) return;
        foreach (var lap in new[] { laps.First(), laps.Last() })
        {
            Browser.OpenLapCommand.Execute(lap);
            await Compare.LoadLapAsync(lap.Model);
        }
        SelectedTabIndex = 2;
        StatusMessage = "DEMO   ·   Select a time loss, then press Play to study that section.";
    }

    public string VersionText => App.VersionText;
    public string CaptureButtonText => !_capture.IsRunning && _capture.PendingLapCount > 0
        ? "RETRY SAVE" : IsCapturing ? "STOP CAPTURE" : "START CAPTURE";

    public MainViewModel()
    {
        _capture = App.Capture;
        Live = new LiveViewModel(_capture);
        Browser = new SessionBrowserViewModel(App.SessionRepo, App.LapRepo);
        Compare = new LapCompareViewModel(App.LapRepo, App.DataRoot, beforeLoad: () => _timingRepairTask);
        Settings = new SettingsViewModel();

        _capture.StateChanged += OnStateChanged;
        _capture.ConnectionChanged += OnConnectionChanged;
        _capture.LapCompleted += OnLapCompleted;
        _capture.SessionStarted += (_, e) =>
            Application.Current.Dispatcher.BeginInvoke(() => Browser.OnSessionStarted(e.Session));

        // Start polling for iRacing connection immediately (before user presses capture)
        if (!App.IsDemo) _capture.StartConnectionPolling();

        Browser.LapOpenRequested += async (s, lap) =>
        {
            if (!await Compare.LoadLapAsync(lap) && !Compare.HasLapOrPendingLoad(lap.Id))
                Browser.MarkLapRemoved(lap.Id);
        };

        Browser.LapRemoveRequested += (s, lap) =>
        {
            Compare.RemoveLapById(lap.Id);
        };

        Compare.LapRemoved += (s, lapId) =>
        {
            Browser.MarkLapRemoved(lapId);
        };

        Browser.DataChanged += (_, _) => { if (SelectedTabIndex == 3) Settings.RefreshDataInfo(); };
        Browser.DeletionChanged += (_, _) => Live.RefreshAfterDelete();
        Settings.DeltaReferenceChanged += (_, _) => Live.ReloadReference();
        Browser.ReferenceChanged += (_, _) => Live.ReloadReference();
        Browser.LapMetadataChanged += (_, lapId) => Compare.RefreshLapMetadata(lapId);
        App.Settings.SaveFailed += (_, e) =>
            StatusMessage = $"Couldn't save settings: {e.Exception.Message} Changes apply for this run.";

        _timingRepairTask = RepairOldLapsAsync();
        _healthTimer.Tick += (_, _) => CheckHealth();
        _healthTimer.Start();
    }

    /// <summary>Corrects laps recorded by versions that saved each lap with the previous lap's time (runs once).</summary>
    private async Task RepairOldLapsAsync()
    {
        try
        {
            var result = await Task.Run(() => LapTimingRepair.RunAsync(App.DataRoot));
            if (result.LapsRepaired == 0) return;
            Browser.Refresh();
            Live.ReloadReference();
            StatusMessage = $"Corrected the times of {result.LapsRepaired} lap{(result.LapsRepaired == 1 ? "" : "s")} recorded by an older version " +
                            $"(backup: {System.IO.Path.GetFileName(result.BackupPath)})";
        }
        catch (Exception ex)
        {
            AppLog.Error("Lap time repair failed", ex);
            StatusMessage = $"Couldn't correct old lap times: {ex.Message}";
        }
    }

    /// <summary>The status bar reports capture, connection, and saving events, so it doubles as the event log.</summary>
    partial void OnStatusMessageChanged(string value)
    {
        if (value.StartsWith("Couldn't", StringComparison.Ordinal) || value.Contains("error", StringComparison.OrdinalIgnoreCase))
            AppLog.Warn($"Status: {value}");
        // Session, lap and driver summaries remain local to the interface.
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == 3) Settings.RefreshDataInfo();
        if (value == 4) RefreshRuns();
    }

    [RelayCommand]
    private async Task ToggleCaptureAsync()
    {
        try
        {
            if (_capture.IsRunning || _capture.PendingLapCount > 0)
            {
                StatusMessage = "Saving recorded laps...";
                await _capture.StopAsync();
            }
            else
            {
                _capture.Start();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Couldn't finish recording", ex);
            StatusMessage = $"Couldn't finish recording: {ex.Message}";
            Views.PitwallDialog.Show("Save recording", $"Couldn't save the recording: {ex.Message}\n\nKeep Pitwall open, check the data folder is writable and has free space, then press capture again to retry saving.");
        }
        finally { UpdateCaptureState(); }
    }

    [RelayCommand]
    private void RefreshBrowser() => Browser.Refresh();

    private void OnConnectionChanged(object? sender, ConnectionStateEventArgs e)
    {
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            IsConnected = e.IsConnected;
            if (_capture.PendingLapCount > 0)
                StatusMessage = $"{_capture.PendingLapCount} lap(s) awaiting save: {_capture.StorageError}";
            else if (e.IsConnected)
                StatusMessage = "iRacing detected";
            else
                StatusMessage = "iRacing not running";

            if (e.IsConnected && App.Settings.AutoCapture && _capture.IsConnectionPolling && !_capture.IsRunning
                && _capture.PendingLapCount == 0)
            {
                _capture.Start();
            }
            UpdateCaptureState();
        });
    }

    private void OnStateChanged(object? sender, CaptureStateEventArgs e)
    {
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            StatusMessage = e.Message;
            UpdateCaptureState();
        });
    }

    private void UpdateCaptureState()
    {
        IsCapturing = _capture.IsRunning || _capture.PendingLapCount > 0;
        OnPropertyChanged(nameof(CaptureButtonText));
    }

    private void OnLapCompleted(object? sender, LapCompletedEventArgs e)
    {
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (App.LapRepo.Get(e.Lap.Id) == null) return;
            Browser.OnLapCompleted(e.Lap);
            Live.OnLapCompleted(e.Lap, e.Samples);
            if (SelectedTabIndex == 4) RefreshRuns();
        });
    }
}

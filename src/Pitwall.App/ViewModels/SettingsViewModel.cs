using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using Pitwall.App.Infrastructure;
using Pitwall.App.Views;
using Pitwall.Storage;

namespace Pitwall.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _settings = App.Settings;

    /// <summary>Raised when the delta reference choice changes so the Live view can reload it.</summary>
    public event EventHandler? DeltaReferenceChanged;

    [ObservableProperty] private UnitPreference _units;
    [ObservableProperty] private bool _autoCapture;
    [ObservableProperty] private DeltaReference _deltaReference;
    [ObservableProperty] private string _dataFolder = "";
    [ObservableProperty] private string _dataSummary = "";

    [ObservableProperty] private bool _anonymousShares;
    [ObservableProperty] private bool _minimalDiagnostics = true;
    partial void OnAnonymousSharesChanged(bool value) { _settings.AnonymousShares = value; _settings.TrySave(); }
    public bool DataFolderLocked => App.DataRootFromEnvironment;
    public bool CanMoveDataFolder => !DataFolderLocked && !IsMovingData;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMoveDataFolder))]
    private bool _isMovingData;
    public string DataFolderLockedReason => $"Set by the {App.DataRootEnvVar} environment variable.";
    public bool IsCustomDataFolder => _settings.DataFolder is not null && !DataFolderLocked;
    public string VersionText => App.VersionText;

    public IReadOnlyList<ColorSchemeItem> ColorSchemeItems { get; } =
        ColorSchemes.All.Select(s => new ColorSchemeItem(s)).ToList();

    /// <summary>Line colors for the 1st–8th lap loaded in Compare.</summary>
    public IReadOnlyList<ColorStopItem> LapColorItems { get; } =
        Enumerable.Range(0, ColorSchemes.LapColorCount)
            .Select(i => new ColorStopItem { Index = i, Label = $"Lap {i + 1}" })
            .ToList();

    public SettingsViewModel()
    {
        _units = _settings.Units;
        _anonymousShares = _settings.AnonymousShares;
        _autoCapture = _settings.AutoCapture;
        _deltaReference = _settings.DeltaReference;
        RefreshDataInfo();
        RefreshLapColors();
        ColorSchemes.Changed += (_, _) =>
        {
            foreach (var item in ColorSchemeItems) item.Refresh();
            RefreshLapColors();
        };
    }

    private void RefreshLapColors()
    {
        var hex = ColorSchemes.GetLapHex();
        foreach (var item in LapColorItems) item.Hex = hex[item.Index];
    }

    public void SetStopColor(ColorStopItem stop, System.Windows.Media.Color color)
    {
        if (stop.Mode is { } mode) ColorSchemes.Set(mode, stop.Index, color);
        else ColorSchemes.SetLapColor(stop.Index, color);
    }

    [RelayCommand]
    private void ResetLapColors() => ColorSchemes.ResetLapColors();

    [RelayCommand]
    private void ResetScheme(ColorSchemeItem? item)
    {
        if (item is not null) ColorSchemes.Reset(item.Scheme.Mode);
    }

    [RelayCommand]
    private void ResetAllColors() => ColorSchemes.ApplyPreset(colorblindFriendly: false);

    [RelayCommand]
    private void ColorblindFriendlyColors() => ColorSchemes.ApplyPreset(colorblindFriendly: true);

    partial void OnUnitsChanged(UnitPreference value)
    {
        _settings.Units = value;
        _settings.TrySave();
        Infrastructure.Units.NotifyChanged();
    }

    partial void OnAutoCaptureChanged(bool value)
    {
        _settings.AutoCapture = value;
        _settings.TrySave();
    }

    partial void OnDeltaReferenceChanged(DeltaReference value)
    {
        _settings.DeltaReference = value;
        _settings.TrySave();
        DeltaReferenceChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshDataInfo()
    {
        DataFolder = App.DataRoot.RootPath;
        var (sessions, laps) = App.DataRoot.Counts();
        DataSummary = $"{sessions} session{(sessions == 1 ? "" : "s")} · {laps} lap{(laps == 1 ? "" : "s")}";
    }

    [RelayCommand]
    private void OpenDataFolder() =>
        Process.Start(new ProcessStartInfo { FileName = App.DataRoot.RootPath, UseShellExecute = true });

    // ============ Support ============

    public string LogFolder => AppLog.Folder;

    [RelayCommand]
    private void OpenLogFolder()
    {
        Directory.CreateDirectory(AppLog.Folder);
        Process.Start(new ProcessStartInfo { FileName = AppLog.Folder, UseShellExecute = true });
    }

    [RelayCommand]
    private void ExportDiagnostics()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export diagnostics",
            Filter = "Zip file (*.zip)|*.zip",
            FileName = Diagnostics.SuggestedFileName
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            AppLog.Info("Exporting diagnostics");
            var summary = Diagnostics.SystemSummary(MinimalDiagnostics ? [] : DiagnosticDetails());
            var contents = MinimalDiagnostics ? "System summary only" :
                "Includes settings and logs. These may include folder paths, driver details and old lap summaries.";
            if (!PitwallDialog.Confirm("Review diagnostics", contents + "\n\n" + summary, "Export")) return;
            if (MinimalDiagnostics) Diagnostics.Export(dlg.FileName, "", "", summary);
            else Diagnostics.Export(dlg.FileName, summary);
            PitwallDialog.Show("Export diagnostics",
                $"Saved {Path.GetFileName(dlg.FileName)}.\n\nAttach it to your support request. {contents}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AppLog.Error("Couldn't export diagnostics", ex);
            PitwallDialog.Show("Export diagnostics", $"Couldn't save the diagnostics file: {ex.Message}");
        }
    }

    private IEnumerable<(string, string)> DiagnosticDetails()
    {
        yield return ("Data folder", App.DataRoot.RootPath + (App.DataRootFromEnvironment ? $" (from {App.DataRootEnvVar})" : ""));
        string summary, dbSize;
        try
        {
            RefreshDataInfo();
            summary = DataSummary;
            dbSize = $"{new FileInfo(App.DataRoot.DatabasePath).Length / 1024} KB";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            summary = dbSize = $"unavailable ({ex.Message})";
        }
        yield return ("Data", summary);
        yield return ("Database size", dbSize);
        yield return ("iRacing connected", App.Capture.IsConnected.ToString());
        yield return ("Recording", App.Capture.IsRunning.ToString());
        yield return ("Units setting", _settings.Units.ToString());
        yield return ("Auto-record", _settings.AutoCapture.ToString());
        yield return ("Delta reference", _settings.DeltaReference.ToString());
    }

    // ============ About & legal ============

    public string CopyrightText => $"© {DateTime.Now.Year} Green Delta Systems.";
    public string IracingDisclaimer => LegalDocuments.IracingDisclaimer;

    [RelayCommand]
    private void ShowDocument(string? name)
    {
        if (name is not null) DocumentWindow.ShowDocument(name);
    }

    [RelayCommand]
    private async Task ChangeDataFolderAsync()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose where Pitwall keeps your sessions and laps" };
        if (dlg.ShowDialog() != true) return;
        await MoveDataToAsync(dlg.FolderName);
    }

    [RelayCommand]
    private Task UseDefaultDataFolderAsync() => MoveDataToAsync(AppSettings.DefaultDataFolder);

    [RelayCommand]
    private async Task InspectLibraryAsync()
    {
        try
        {
            var report = await Task.Run(() => App.DataRoot.InspectAsync());
            PitwallDialog.Show("Library health", report + "\n\nUnreferenced files are left in place. Pending deletions are retried automatically.");
        }
        catch (Exception ex) { PitwallDialog.Show("Library health", ex.Message); }
    }

    [RelayCommand]
    private async Task BackupAsync()
    {
        if (IsMovingData) return;
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a parent folder for a new backup" };
        if (dlg.ShowDialog() != true) return;
        var target = Path.Combine(dlg.FolderName, $"Pitwall-backup-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..5]}");
        try
        {
            IsMovingData = true;
            var report = await Task.Run(async () =>
            {
                App.DataRoot.CopyTo(target);
                PitwallDataRoot.ValidateExisting(target);
                return await new PitwallDataRoot(target).InspectAsync();
            });
            PitwallDialog.Show(report.Missing + report.Unreadable == 0 ? "Backup verified" : "Backup needs attention",
                $"{target}\n\n{report}\n\nIncludes recordings, notes, goals and maps at snapshot time. Excludes settings and deleted laps.");
        }
        catch (Exception ex) { PitwallDialog.Show("Backup failed", ex.Message); }
        finally { IsMovingData = false; }
    }

    [RelayCommand]
    private async Task RestoreAsync()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Select a Pitwall backup to preview" };
        if (!CanMoveDataFolder || dlg.ShowDialog() != true) return;
        string target;
        try
        {
            IsMovingData = true;
            var backup = await Task.Run(async () =>
            {
                PitwallDataRoot.ValidateExisting(dlg.FolderName);
                return await new PitwallDataRoot(dlg.FolderName).InspectAsync();
            });
            if (backup.Missing + backup.Unreadable > 0) throw new InvalidDataException(backup.ToString());
            if (!PitwallDialog.Confirm("Restore a copy", backup + "\n\nChoose where to create a new library. Your current data and backup will be kept.", "Choose parent")) return;
            var parent = new Microsoft.Win32.OpenFolderDialog { Title = "Parent folder for the restored copy" };
            if (parent.ShowDialog() != true) return;
            target = Path.Combine(parent.FolderName, $"Pitwall-restored-{Guid.NewGuid():N}");
            await Task.Run(() => new PitwallDataRoot(dlg.FolderName).CopyTo(target));
        }
        catch (Exception ex) { PitwallDialog.Show("Restore failed", ex.Message); return; }
        finally { IsMovingData = false; }
        await MoveDataToAsync(target);
    }

    private async Task MoveDataToAsync(string target)
    {
        if (!CanMoveDataFolder) return;
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(App.DataRoot.RootPath));
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase)) return;
        if (target.StartsWith(current + "\\", StringComparison.OrdinalIgnoreCase))
        {
            PitwallDialog.Show("Data folder", "Pick a folder outside the current data folder.");
            return;
        }

        var useExisting = PitwallDataRoot.ContainsData(target);
        var incomplete = PitwallDataRoot.ContainsIncompleteCopy(target);
        var message = useExisting
            ? $"{target} already has Pitwall data. Switch to it? Your current data stays in {current}.\n\nPitwall will restart."
            : incomplete
            ? $"The copy to {target} did not finish. Retry copying your sessions and laps? Your current data stays in {current}.\n\nPitwall will restart after the copy succeeds."
            : $"Copy your sessions and laps to {target}? The originals stay in {current} until you delete them.\n\nPitwall will restart.";
        if (!PitwallDialog.Confirm("Data folder", message, useExisting ? "Switch" : "Copy and restart")) return;

        var wasCapturing = App.Capture.IsRunning;
        var previousFolder = _settings.DataFolder;
        var window = Application.Current.MainWindow;
        IsMovingData = true;
        if (window is not null) window.IsEnabled = false;
        try
        {
            await App.Capture.StopAllAsync();
            if (!useExisting) await Task.Run(() => App.DataRoot.CopyTo(target));
            await Task.Run(() => PitwallDataRoot.ValidateExisting(target));
            SqliteConnection.ClearAllPools();

            var isDefault = string.Equals(target, Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppSettings.DefaultDataFolder)),
                StringComparison.OrdinalIgnoreCase);
            _settings.PreviousFolder = current;
            _settings.DataFolder = isDefault ? null : target;
            _settings.Save();
        }
        catch (Exception ex)
        {
            _settings.DataFolder = previousFolder;
            App.Capture.StartConnectionPolling();
            if (wasCapturing) App.Capture.Start();
            IsMovingData = false;
            if (window is not null) window.IsEnabled = true;
            PitwallDialog.Show("Data folder", $"Couldn't finish copying your data: {ex.Message}\n\nYour original data remains in {current}. Select the destination again to retry an unfinished copy.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = Environment.ProcessPath!, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            IsMovingData = false;
            if (window is not null) window.IsEnabled = true;
            _settings.DataFolder = previousFolder;
            if (!_settings.TrySave())
            {
                PitwallDialog.Show("Data folder", $"Pitwall couldn't restart or restore the original folder setting: {ex.Message}\n\nThe selected folder is still saved. Pitwall will close; restart it manually to use {target}. Your original data remains in {current}.");
                Application.Current.Shutdown();
                return;
            }
            App.Capture.StartConnectionPolling();
            if (wasCapturing) App.Capture.Start();
            PitwallDialog.Show("Data folder", $"Pitwall couldn't restart: {ex.Message}\n\nThe original data folder remains active. Select {target} again to switch to the copied data.");
            return;
        }
        Application.Current.Shutdown();
    }
}

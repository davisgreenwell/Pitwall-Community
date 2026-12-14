using System.Reflection;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using Pitwall.App.Infrastructure;
using Pitwall.App.Views;
using Pitwall.Storage;
using Pitwall.Telemetry;

namespace Pitwall.App;

public partial class App : Application
{
    /// <summary>Overrides the data folder (for development and testing against a copy of real data).</summary>
    public const string DataRootEnvVar = "PITWALL_DATA_ROOT";

    /// <summary>
    /// Held while Pitwall runs. The uninstaller (installer\Pitwall.iss) looks for it, so it won't remove
    /// files from under a running Pitwall. The Global copy covers Pitwall running in another Windows session.
    /// </summary>
    public const string RunningMutexName = "GreenDeltaSystems.Pitwall.Running";
    private static IReadOnlyList<Mutex> _runningMutexes = [];

    /// <summary>Three unexpected UI errors this close together means the app is stuck failing; close instead.</summary>
    private static readonly TimeSpan CrashLoopWindow = TimeSpan.FromSeconds(30);
    private const int CrashLoopLimit = 3;
    private readonly Queue<DateTime> _recentUiErrors = new();

    public static AppSettings Settings { get; private set; } = new();
    public static PitwallDataRoot DataRoot { get; private set; } = null!;
    public static SessionRepository SessionRepo { get; private set; } = null!;
    public static LapRepository LapRepo { get; private set; } = null!;
    public static AnnotationRepository AnnotationRepo { get; private set; } = null!;
    public static LapShareService Sharing { get; private set; } = null!;
    public static TelemetryCaptureService Capture { get; private set; } = null!;

    public static bool IsDemo { get; private set; }
    public static bool DataRootFromEnvironment { get; private set; }

    public static string VersionText =>
        "v" + (typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");

    protected override void OnStartup(StartupEventArgs e)
    {
        IsDemo = e.Args.Contains("--demo");
        if (IsDemo)
            Environment.SetEnvironmentVariable(DataRootEnvVar, Path.Combine(Path.GetTempPath(), $"Pitwall-Demo-{Guid.NewGuid():N}"));
        AppLog.Initialize();
        _runningMutexes = HoldRunningMutexes();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        base.OnStartup(e);
        Settings = AppSettings.Load();
        Settings.SaveFailed += (_, args) => AppLog.Warn("Couldn't save settings", args.Exception);
        AppLog.Info(AppLog.DisplayDescription());

        var envRoot = Environment.GetEnvironmentVariable(DataRootEnvVar);
        DataRootFromEnvironment = !string.IsNullOrWhiteSpace(envRoot);
        var root = DataRootFromEnvironment ? envRoot : Settings.DataFolder;

        while (true)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(root) && !DataRootFromEnvironment && !PitwallDataRoot.ContainsData(root))
                    throw new InvalidDataException("The saved library is missing or incomplete.");
                DataRoot = new PitwallDataRoot(string.IsNullOrWhiteSpace(root) ? null : root);
                DataRoot.EnsureSchema();
                if (IsDemo) Task.Run(() => DemoLibrary.Seed(DataRoot)).GetAwaiter().GetResult();
                SessionRepo = new SessionRepository(DataRoot);
                LapRepo = new LapRepository(DataRoot);
                AnnotationRepo = new AnnotationRepository(DataRoot);
                Sharing = new LapShareService(DataRoot, SessionRepo, LapRepo);
                Capture = new TelemetryCaptureService(DataRoot, SessionRepo, LapRepo);
                AppLog.Info($"Data folder: {DataRoot.RootPath}{(DataRootFromEnvironment ? $" (from {DataRootEnvVar})" : "")}");
                break;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or SqliteException or ArgumentException or NotSupportedException)
            {
                AppLog.Error($"Couldn't open the data folder {root ?? AppSettings.DefaultDataFolder}", ex);
                if (!DataRootFromEnvironment && MessageBox.Show(
                    $"Unable to open {root ?? AppSettings.DefaultDataFolder}.\n{ex.Message}\n\nChoose another existing Pitwall library?",
                    "Recover library", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                {
                    var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose an existing Pitwall library" };
                    if (Settings.PreviousFolder is { } previous && Directory.Exists(previous)) dlg.InitialDirectory = previous;
                    if (dlg.ShowDialog() == true)
                    {
                        try
                        {
                            PitwallDataRoot.ValidateExisting(dlg.FolderName);
                            root = Settings.DataFolder = dlg.FolderName;
                            Settings.TrySave();
                        }
                        catch (Exception failed) { MessageBox.Show(failed.Message, "Cannot use library"); }
                        continue;
                    }
                }
                MessageBox.Show($"Pitwall couldn't open its data folder:\n{root ?? AppSettings.DefaultDataFolder}\n\n{ex.Message}\n\nCheck that the folder is available and writable. Keep the existing data when resolving the error.",
                    "Pitwall startup", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }

        }
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        foreach (var mutex in _runningMutexes) mutex.Dispose();
        Capture?.Dispose();
        AppLog.Info($"Pitwall exiting (code {e.ApplicationExitCode})");
        base.OnExit(e);
    }

    /// <summary>Creates the mutexes that say "Pitwall is running". They last until disposed (or the process ends).</summary>
    internal static IReadOnlyList<Mutex> HoldRunningMutexes()
    {
        var held = new List<Mutex>();
        foreach (var name in new[] { RunningMutexName, @"Global\" + RunningMutexName })
        {
            try
            {
                held.Add(new Mutex(initiallyOwned: false, name));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                AppLog.Warn($"Couldn't create the {name} mutex", ex);
            }
        }
        return held;
    }

    // ============ Unexpected errors ============

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("Unexpected error on the UI thread", e.Exception);
        e.Handled = true;

        var now = DateTime.UtcNow;
        _recentUiErrors.Enqueue(now);
        while (_recentUiErrors.Count > 0 && now - _recentUiErrors.Peek() > CrashLoopWindow) _recentUiErrors.Dequeue();
        var fatal = _recentUiErrors.Count >= CrashLoopLimit;

        CrashDialog.ShowFor(e.Exception, fatal);
        if (fatal)
        {
            AppLog.Error($"{CrashLoopLimit} errors within {CrashLoopWindow.TotalSeconds:0} s; closing");
            Shutdown(2);
        }
    }

    /// <summary>An error on a background thread: the runtime is about to end the process, so log it first.</summary>
    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var error = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown error");
        AppLog.Error($"Unexpected error on a background thread (terminating: {e.IsTerminating})", error);
        if (!e.IsTerminating) return;
        try
        {
            MessageBox.Show($"Pitwall hit an error it can't recover from and needs to close:\n\n{error.Message}\n\nDetails were saved to the log in:\n{AppLog.Folder}",
                "Pitwall", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch { /* the process is going down regardless */ }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Warn("Unobserved background task error", e.Exception);
        e.SetObserved();
    }
}

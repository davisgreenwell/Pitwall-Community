using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace Pitwall.App.Infrastructure;

/// <summary>
/// Plain-text diagnostic log: one file per day in the logs folder next to settings.json, kept for
/// <see cref="KeepDays"/> days. Records app events and errors only, never telemetry. Logging never
/// throws; if the folder isn't writable, entries are dropped.
/// </summary>
public static class AppLog
{
    public const int KeepDays = 14;
    /// <summary>Stop writing informational lines to a day's file past this size; errors still go through.</summary>
    public const long MaxFileBytes = 10 * 1024 * 1024;

    private static readonly object Gate = new();
    private static string? _folderOverride;

    public static string Folder => _folderOverride ?? Path.Combine(AppSettings.ConfigFolder, "logs");

    public static string CurrentFile => Path.Combine(Folder, $"pitwall-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>Creates the folder, deletes logs older than <see cref="KeepDays"/>, and writes a startup header.</summary>
    public static void Initialize(string? folderOverride = null)
    {
        _folderOverride = folderOverride;
        try
        {
            Directory.CreateDirectory(Folder);
            foreach (var file in Directory.EnumerateFiles(Folder, "pitwall-*.log"))
                if (File.GetLastWriteTime(file) < DateTime.Now.AddDays(-KeepDays))
                    File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        Info($"Pitwall {App.VersionText} starting · {RuntimeInformation.OSDescription} · {RuntimeInformation.FrameworkDescription}");
    }

    public static void Info(string message) => Write("INFO ", message, null);
    public static void Warn(string message, Exception? ex = null) => Write("WARN ", message, ex);
    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        var line = new StringBuilder()
            .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(" [").Append(level).Append("] ")
            .Append(message.Replace("\r", "").Replace("\n", " | "));
        if (ex is not null)
            line.AppendLine().Append("    ").Append(ex.ToString().Replace("\n", "\n    "));
        line.AppendLine();

        lock (Gate)
        {
            try
            {
                var file = CurrentFile;
                if (level == "INFO " && File.Exists(file) && new FileInfo(file).Length > MaxFileBytes) return;
                Directory.CreateDirectory(Folder);
                File.AppendAllText(file, line.ToString(), Encoding.UTF8);
            }
            catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Screen and DPI details for support (logged at startup and included in diagnostics).</summary>
    public static string DisplayDescription()
    {
        var area = SystemParameters.WorkArea;
        return string.Create(CultureInfo.InvariantCulture,
            $"primary screen {SystemParameters.PrimaryScreenWidth:0}x{SystemParameters.PrimaryScreenHeight:0} DIP, work area {area.Width:0}x{area.Height:0} DIP");
    }
}

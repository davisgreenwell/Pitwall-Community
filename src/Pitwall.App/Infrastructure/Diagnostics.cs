using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace Pitwall.App.Infrastructure;

/// <summary>
/// Bundles what support needs into one zip: the logs, settings.json, and a system summary.
/// Never includes telemetry, laps, or the database (see legal\PRIVACY.txt).
/// </summary>
public static class Diagnostics
{
    public static string SuggestedFileName => $"pitwall-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.zip";

    public static void Export(string zipPath, string systemSummary) =>
        Export(zipPath, AppLog.Folder, AppSettings.FilePath, systemSummary);

    public static void Export(string zipPath, string logFolder, string settingsPath, string systemSummary)
    {
        var tmp = Path.GetFullPath(zipPath) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteArchive(tmp, logFolder, settingsPath, systemSummary);
            File.Move(tmp, zipPath, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private static void WriteArchive(string path, string logFolder, string settingsPath, string systemSummary)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        if (Directory.Exists(logFolder))
            foreach (var log in Directory.EnumerateFiles(logFolder, "pitwall-*.log").OrderBy(f => f))
                AddFile(zip, log, "logs/" + Path.GetFileName(log));

        if (File.Exists(settingsPath))
            AddFile(zip, settingsPath, "settings.json");

        var entry = zip.CreateEntry("system-info.txt");
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(systemSummary);
    }

    /// <summary>Reads with sharing so a log being written right now can still be copied.</summary>
    private static void AddFile(ZipArchive zip, string path, string entryName)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = zip.CreateEntry(entryName, CompressionLevel.Optimal).Open();
        source.CopyTo(target);
    }

    /// <summary>Plain-text system summary for support. <paramref name="extra"/> adds app-state lines.</summary>
    public static string SystemSummary(IEnumerable<(string Name, string Value)> extra)
    {
        var sb = new StringBuilder();
        void Line(string name, object? value) => sb.Append(name).Append(": ").AppendLine(Convert.ToString(value, CultureInfo.InvariantCulture));

        Line("Pitwall", App.VersionText);
        Line("Created", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
        Line("Windows", RuntimeInformation.OSDescription);
        Line("Architecture", RuntimeInformation.OSArchitecture);
        Line(".NET", RuntimeInformation.FrameworkDescription);
        Line("Processors", Environment.ProcessorCount);
        Line("Culture", CultureInfo.CurrentCulture.Name);
        Line("Time zone", TimeZoneInfo.Local.Id);
        Line("Display", AppLog.DisplayDescription());
        foreach (var (name, value) in extra) Line(name, value);
        return sb.ToString();
    }
}

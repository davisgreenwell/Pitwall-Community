using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pitwall.App.Infrastructure;

namespace Pitwall.Tests;

[Collection("AppLog")]
public sealed class SupportAndLegalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pitwall-support-" + Guid.NewGuid().ToString("N"));

    public SupportAndLegalTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Pitwall.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray());
    }

    [Fact]
    public void Log_writes_entries_and_removes_logs_older_than_the_retention_window()
    {
        var logs = Path.Combine(_dir, "logs");
        Directory.CreateDirectory(logs);
        var stale = Path.Combine(logs, "pitwall-20200101.log");
        File.WriteAllText(stale, "old");
        File.SetLastWriteTime(stale, DateTime.Now.AddDays(-(AppLog.KeepDays + 1)));

        AppLog.Initialize(logs);
        AppLog.Error("something broke", new InvalidOperationException("boom"));

        Assert.False(File.Exists(stale));
        var text = File.ReadAllText(AppLog.CurrentFile);
        Assert.Contains("starting", text);
        Assert.Contains("[ERROR] something broke", text);
        Assert.Contains("InvalidOperationException: boom", text);
    }

    [Fact]
    public void Diagnostics_zip_has_logs_settings_and_system_info_but_no_lap_data()
    {
        var logs = Path.Combine(_dir, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "pitwall-20261010.log"), "log line");
        var settings = Path.Combine(_dir, "settings.json");
        File.WriteAllText(settings, "{}");
        // Data that must never be bundled.
        File.WriteAllText(Path.Combine(_dir, "pitwall.db"), "db");
        Directory.CreateDirectory(Path.Combine(_dir, "laps"));
        File.WriteAllText(Path.Combine(_dir, "laps", "lap.pwtb"), "lap");

        var zipPath = Path.Combine(_dir, "diag.zip");
        Diagnostics.Export(zipPath, logs, settings, "Pitwall: test");

        using var zip = ZipFile.OpenRead(zipPath);
        var names = zip.Entries.Select(e => e.FullName).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "logs/pitwall-20261010.log", "settings.json", "system-info.txt" }, names);
    }

    [Fact]
    public void The_uninstaller_looks_for_the_mutexes_Pitwall_holds_while_it_runs()
    {
        var names = new[] { Pitwall.App.App.RunningMutexName, @"Global\" + Pitwall.App.App.RunningMutexName };
        var script = File.ReadAllText(RepoFile("installer", "Pitwall.iss"));
        Assert.Contains($"RunningMutexes = '{string.Join(",", names)}';", script);
        Assert.Contains("function InitializeUninstall(): Boolean;", script);
        Assert.Contains("while CheckForMutexes(RunningMutexes) do", script);

        // Preserve the old file for users who reinstall an earlier version.
        Assert.Contains("LegacyActivationFile = 'license.dat';", script);
        Assert.Contains("DeleteDataButKeepLegacyActivation(DataDir);", script);
        Assert.DoesNotContain("DelTree(DataDir,", script);

        AppLog.Initialize(Path.Combine(_dir, "logs"));
        var held = Pitwall.App.App.HoldRunningMutexes();
        try
        {
            Assert.Equal(2, held.Count);
            foreach (var name in names)
            {
                Assert.True(Mutex.TryOpenExisting(name, out var found), name);
                found!.Dispose();
            }
        }
        finally
        {
            foreach (var mutex in held) mutex.Dispose();
        }
    }

    [Fact]
    public void Upgrading_from_the_paid_app_preserves_preferences_without_requiring_acceptance()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """{"AcceptedEulaVersion":"2026-10-27.1","Units":"Imperial","AutoCapture":false,"DataFolder":"D:\\Laps"}""");
        var settings = AppSettings.Load(path);
        settings.Save(path);
        var saved = AppSettings.Load(path);
        Assert.Equal(UnitPreference.Imperial, saved.Units);
        Assert.False(saved.AutoCapture);
        Assert.Equal(@"D:\Laps", saved.DataFolder);
        Assert.DoesNotContain("AcceptedEulaVersion", File.ReadAllText(path));
    }

    [Fact]
    public void Third_party_notices_cover_every_bundled_package()
    {
        // Regenerate with legal\make_notices.py whenever this fails after a dependency change.
        var notices = File.ReadAllText(RepoFile("legal", "THIRD-PARTY-NOTICES.txt"));
        using var assets = JsonDocument.Parse(File.ReadAllText(RepoFile("src", "Pitwall.App", "obj", "project.assets.json")));
        var target = assets.RootElement.GetProperty("targets").EnumerateObject().First(t => t.Name.EndsWith("win-x64"));
        var skip = new Regex(@"^(Microsoft\.NET\.ILLink\.Tasks|.*\.NativeAssets\.(Linux|macOS).*)$", RegexOptions.IgnoreCase);

        var missing = target.Value.EnumerateObject()
            .Where(p => p.Value.GetProperty("type").GetString() == "package")
            .Select(p => p.Name.Split('/'))
            .Where(p => !skip.IsMatch(p[0]))
            .Where(p => !notices.Contains($"{p[0]} {p[1]}"))
            .Select(p => $"{p[0]} {p[1]}")
            .ToList();
        Assert.Empty(missing);
    }
}

using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pitwall.App.Infrastructure;

public enum UnitPreference { Auto, Metric, Imperial }

public enum DeltaReference { AllTimeBest, SessionBest, MarkedReference }

/// <summary>
/// User preferences, stored as JSON in a fixed location (not the data folder, since the data
/// folder itself is one of the settings).
/// </summary>
public sealed class AppSettings
{
    public UnitPreference Units { get; set; } = UnitPreference.Auto;
    public bool AnonymousShares { get; set; } = true;
    public string? PreviousFolder { get; set; }
    public bool AutoCapture { get; set; } = true;
    public DeltaReference DeltaReference { get; set; } = DeltaReference.AllTimeBest;
    /// <summary>Custom data folder, or null for the default under %LOCALAPPDATA%.</summary>
    public string? DataFolder { get; set; }
    /// <summary>iRacing's DisplayUnits the last time it was seen (0 = imperial), so Auto works offline.</summary>
    public int? LastIracingDisplayUnits { get; set; }
    /// <summary>Color ramps for the track map modes (hex, low → high). Delta also colors the live delta.</summary>
    public Dictionary<string, string[]> MapColors { get; set; } = new();
    /// <summary>Line colors for the 1st, 2nd, … lap loaded in Compare (hex), or null for the defaults.</summary>
    public string[]? LapColors { get; set; }

    public static string DefaultDataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GreenDelta", "Pitwall");

    /// <summary>
    /// Where settings and logs live: always the default folder, except when PITWALL_DATA_ROOT points
    /// the app at another data folder (testing), so test runs never touch the real settings or logs.
    /// </summary>
    public static string ConfigFolder
    {
        get
        {
            var root = Environment.GetEnvironmentVariable(App.DataRootEnvVar);
            return string.IsNullOrWhiteSpace(root) ? DefaultDataFolder : root;
        }
    }

    public static string FilePath => Path.Combine(ConfigFolder, "settings.json");

    public event EventHandler<SettingsSaveFailedEventArgs>? SaveFailed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AppSettings Load() => Load(FilePath);

    public static AppSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions) ?? new AppSettings();
                settings.MapColors ??= new();
                foreach (var key in settings.MapColors.Where(p => p.Value is null).Select(p => p.Key).ToArray())
                    settings.MapColors.Remove(key);
                if (!Enum.IsDefined(settings.Units)) settings.Units = UnitPreference.Auto;
                if (!Enum.IsDefined(settings.DeltaReference)) settings.DeltaReference = DeltaReference.AllTimeBest;
                if (settings.LastIracingDisplayUnits is not (0 or 1)) settings.LastIracingDisplayUnits = null;
                if (string.IsNullOrWhiteSpace(settings.DataFolder)) settings.DataFolder = null;
                return settings;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Unreadable settings shouldn't stop the app; fall back to defaults.
        }
        return new AppSettings();
    }

    public void Save() => Save(FilePath);

    public void Save(string path)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);
        path = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, ".settings-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public bool TrySave() => TrySave(FilePath);

    public bool TrySave(string path)
    {
        try { Save(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SaveFailed?.Invoke(this, new SettingsSaveFailedEventArgs(ex));
            return false;
        }
    }
}

public sealed class SettingsSaveFailedEventArgs(Exception exception) : EventArgs
{
    public Exception Exception { get; } = exception;
}

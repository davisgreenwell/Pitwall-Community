using System.Windows.Media;
using Pitwall.App.ViewModels;

namespace Pitwall.App.Infrastructure;

/// <summary>
/// User-configurable color ramps for the track map modes. Each ramp runs low → high
/// (slow → fast, gaining → losing, off → full, steady → varies). The delta ramp's ends
/// also color the live delta on the Live tab.
/// </summary>
public static class ColorSchemes
{
    /// <summary>Raised when any ramp changes so views can redraw.</summary>
    public static event EventHandler? Changed;

    public sealed record Scheme(MapColorMode Mode, string Name, string[] StopLabels, string[] Defaults, string[] ColorblindFriendly);

    public static readonly IReadOnlyList<Scheme> All = new[]
    {
        new Scheme(MapColorMode.Speed, "Speed", new[] { "Slow", "Mid", "Fast" },
            new[] { "#FF4B5C", "#FFB547", "#00D88A" }, new[] { "#4A6FE3", "#A8A39D", "#FDE74C" }),
        new Scheme(MapColorMode.Delta, "Delta", new[] { "Gaining", "Even", "Losing" },
            new[] { "#00D88A", "#2B3949", "#FF4B5C" }, new[] { "#3F9BF5", "#2B3949", "#F28E2B" }),
        new Scheme(MapColorMode.Throttle, "Throttle", new[] { "Off", "Full" },
            new[] { "#2B3949", "#00D88A" }, new[] { "#2B3949", "#3F9BF5" }),
        new Scheme(MapColorMode.Brake, "Brake", new[] { "Off", "Full" },
            new[] { "#2B3949", "#FF4B5C" }, new[] { "#2B3949", "#F28E2B" }),
        new Scheme(MapColorMode.Consistency, "Consistency", new[] { "Steady", "Mid", "Varies" },
            new[] { "#2B3949", "#FFB547", "#FF4B5C" }, new[] { "#2B3949", "#A8A39D", "#FDE74C" }),
    };

    public static Scheme For(MapColorMode mode) => All.First(s => s.Mode == mode);

    /// <summary>The ramp for a mode, falling back to the defaults if the saved one is missing or malformed.</summary>
    public static Color[] Get(MapColorMode mode)
    {
        var scheme = For(mode);
        if (App.Settings.MapColors.TryGetValue(mode.ToString(), out var saved)
            && saved is not null && saved.Length == scheme.Defaults.Length
            && saved.All(h => TryParse(h, out _)))
            return saved.Select(Parse).ToArray();
        return scheme.Defaults.Select(Parse).ToArray();
    }

    public static string[] GetHex(MapColorMode mode) => Get(mode).Select(ToHex).ToArray();

    public static void Set(MapColorMode mode, int index, Color color)
    {
        var hex = GetHex(mode);
        hex[index] = ToHex(color);
        Save(mode, hex);
    }

    public static void Reset(MapColorMode mode)
    {
        App.Settings.MapColors.Remove(mode.ToString());
        App.Settings.TrySave();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void ApplyPreset(bool colorblindFriendly)
    {
        App.Settings.MapColors.Clear();
        App.Settings.LapColors = colorblindFriendly ? ColorblindLapColors.ToArray() : null;
        if (colorblindFriendly)
            foreach (var s in All) App.Settings.MapColors[s.Mode.ToString()] = s.ColorblindFriendly.ToArray();
        App.Settings.TrySave();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    // ============ Lap line colors (Compare) ============

    public static readonly string[] DefaultLapColors =
        { "#00D88A", "#3FC9F5", "#FFB547", "#FF4B5C", "#BB86FC", "#FFE082", "#00BFA5", "#FF7997" };

    /// <summary>Okabe-Ito palette, with its dark blue lightened so it shows on the dark background.</summary>
    public static readonly string[] ColorblindLapColors =
        { "#56B4E9", "#E69F00", "#F0E442", "#009E73", "#CC79A7", "#D55E00", "#5B8FD9", "#FFFFFF" };

    public static int LapColorCount => DefaultLapColors.Length;

    /// <summary>Line color for the lap in palette slot <paramref name="index"/> (wraps past the last slot).</summary>
    public static Color LapColor(int index) =>
        TryParse(GetLapHex()[index % LapColorCount], out var c) ? c : Colors.Gray;

    public static string[] GetLapHex()
    {
        var saved = App.Settings.LapColors;
        return saved is not null && saved.Length == LapColorCount && saved.All(h => TryParse(h, out _))
            ? saved.ToArray()
            : DefaultLapColors.ToArray();
    }

    public static void SetLapColor(int index, Color color)
    {
        var hex = GetLapHex();
        hex[index] = ToHex(color);
        App.Settings.LapColors = hex;
        App.Settings.TrySave();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void ResetLapColors()
    {
        App.Settings.LapColors = null;
        App.Settings.TrySave();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static void Save(MapColorMode mode, string[] hex)
    {
        App.Settings.MapColors[mode.ToString()] = hex;
        App.Settings.TrySave();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Live delta color when faster than the reference.</summary>
    public static Color Gaining => Get(MapColorMode.Delta)[0];
    /// <summary>Live delta color when slower than the reference.</summary>
    public static Color Losing => Get(MapColorMode.Delta)[^1];

    public static Brush GradientBrush(MapColorMode mode)
    {
        var stops = Get(mode);
        var brush = new LinearGradientBrush { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(1, 0) };
        for (var i = 0; i < stops.Length; i++)
            brush.GradientStops.Add(new GradientStop(stops[i], (double)i / (stops.Length - 1)));
        brush.Freeze();
        return brush;
    }

    public static bool TryParse(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var text = hex.Trim();
        if (!text.StartsWith('#')) text = "#" + text;
        if (text.Length != 7) return false; // #RRGGBB only; the map has no use for alpha
        try
        {
            color = (Color)ColorConverter.ConvertFromString(text);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static Color Parse(string hex) => TryParse(hex, out var c) ? c : Colors.Gray;

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}

using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Pitwall.App.Infrastructure;

namespace Pitwall.App.ViewModels;

/// <summary>One editable color ramp in Settings (e.g. Speed: slow / mid / fast).</summary>
public sealed partial class ColorSchemeItem : ObservableObject
{
    public ColorSchemes.Scheme Scheme { get; }
    public string Name => Scheme.Name;
    public ObservableCollection<ColorStopItem> Stops { get; } = new();

    [ObservableProperty] private Brush _preview = Brushes.Transparent;

    public ColorSchemeItem(ColorSchemes.Scheme scheme)
    {
        Scheme = scheme;
        for (var i = 0; i < scheme.StopLabels.Length; i++)
            Stops.Add(new ColorStopItem { Mode = scheme.Mode, Index = i, Label = scheme.StopLabels[i] });
        Refresh();
    }

    public void Refresh()
    {
        var hex = ColorSchemes.GetHex(Scheme.Mode);
        for (var i = 0; i < Stops.Count; i++) Stops[i].Hex = hex[i];
        Preview = ColorSchemes.GradientBrush(Scheme.Mode);
    }
}

/// <summary>One color swatch in Settings: a stop of a map ramp, or (Mode null) a slot in the lap palette.</summary>
public sealed partial class ColorStopItem : ObservableObject
{
    /// <summary>The map ramp this stop belongs to, or null for a Compare lap color.</summary>
    public MapColorMode? Mode { get; init; }
    public required int Index { get; init; }
    public required string Label { get; init; }

    [ObservableProperty] private string _hex = "#000000";

    public Color Color => ColorSchemes.TryParse(Hex, out var c) ? c : Colors.Gray;
    public Brush Brush => new SolidColorBrush(Color);

    partial void OnHexChanged(string value)
    {
        OnPropertyChanged(nameof(Color));
        OnPropertyChanged(nameof(Brush));
    }
}

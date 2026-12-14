using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Pitwall.App.Infrastructure;
using Pitwall.App.ViewModels;

namespace Pitwall.App.Views;

public partial class SettingsView : UserControl
{
    /// <summary>Picker presets: cool, warm, then neutrals (including the theme's own colors).</summary>
    private static readonly string[] Presets =
    {
        "#00D88A", "#00BFA5", "#76D275", "#3F9BF5", "#3FC9F5", "#4A6FE3", "#7C4DFF", "#BB86FC",
        "#FDE74C", "#FFE082", "#FFB547", "#F28E2B", "#FF6D00", "#FF4B5C", "#F50057", "#FF7997",
        "#FFFFFF", "#E8EEF6", "#A8A39D", "#8FA0B6", "#5A6A80", "#2B3949", "#1A222E", "#0A0D12",
    };

    public SettingsView()
    {
        InitializeComponent();
    }

    /// <summary>Opens a small dark color picker under the clicked swatch: presets plus a hex field.</summary>
    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ColorStopItem stop } swatch || DataContext is not SettingsViewModel vm) return;

        var popup = new Popup
        {
            PlacementTarget = swatch,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
            StaysOpen = false,
            AllowsTransparency = true
        };

        void Pick(Color color)
        {
            vm.SetStopColor(stop, color);
            popup.IsOpen = false;
        }

        var grid = new WrapPanel { Width = 8 * 26 };
        foreach (var hex in Presets)
        {
            ColorSchemes.TryParse(hex, out var color);
            var button = new Button
            {
                Width = 22, Height = 22, Margin = new Thickness(2),
                Background = new SolidColorBrush(color),
                Style = (Style)FindResource("Swatch"),
                ToolTip = hex
            };
            if (string.Equals(hex, stop.Hex, StringComparison.OrdinalIgnoreCase))
                button.BorderBrush = (Brush)FindResource("Accent");
            button.Click += (_, _) => Pick(color);
            grid.Children.Add(button);
        }

        var hexBox = new TextBox { Text = stop.Hex, Width = 100, FontFamily = new FontFamily("Consolas"), Padding = new Thickness(6, 3, 6, 3) };
        var apply = new Button { Content = "SET", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0), FontSize = 10 };
        void ApplyHex()
        {
            if (ColorSchemes.TryParse(hexBox.Text, out var color)) Pick(color);
            else hexBox.BorderBrush = (Brush)FindResource("Danger");
        }
        apply.Click += (_, _) => ApplyHex();
        hexBox.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter) ApplyHex();
            else if (args.Key == Key.Escape) popup.IsOpen = false;
        };

        popup.Child = new Border
        {
            Background = (Brush)FindResource("BgElevated"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = stop.Label.ToUpperInvariant(), FontSize = 10, FontWeight = FontWeights.SemiBold,
                                    Foreground = (Brush)FindResource("TextSecondary"), Margin = new Thickness(2, 0, 0, 6) },
                    grid,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Margin = new Thickness(2, 8, 0, 0),
                        Children = { hexBox, apply }
                    }
                }
            }
        };
        popup.Opened += (_, _) => { hexBox.Focus(); hexBox.SelectAll(); };
        popup.IsOpen = true;
    }
}

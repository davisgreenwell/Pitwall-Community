using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Pitwall.App.ViewModels;

namespace Pitwall.App.Views;

public partial class SessionBrowserView : UserControl
{
    public SessionBrowserView()
    {
        InitializeComponent();
    }

    private SessionBrowserViewModel? Vm => DataContext as SessionBrowserViewModel;

    // ============ Adaptive layout ============

    /// <summary>Width the three-column layout needs: sessions 320 + laps with sectors ~560 + analysis 260 + gaps.</summary>
    private const double ThreeColumnMinWidth = 1160;
    private const double Gap = 12;

    private void LayoutRoot_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyLayout(e.NewSize.Width);

    private void ApplyLayout(double width)
    {
        var compact = width < ThreeColumnMinWidth;
        var sessionsWidth = compact ? 250 : 320;
        SessionsColumn.Width = new GridLength(sessionsWidth);
        AnalysisColumn.Width = new GridLength(compact ? 0 : 260);
        LapsCard.Margin = new Thickness(0, 0, compact ? 0 : Gap, 0);

        Grid.SetRow(AnalysisHost, compact ? 1 : 0);
        Grid.SetColumn(AnalysisHost, compact ? 1 : 2);
        Grid.SetRowSpan(AnalysisHost, compact ? 1 : 2);
        AnalysisHost.Margin = new Thickness(0, compact ? Gap : 0, 0, 0);
        AnalysisHost.VerticalScrollBarVisibility = compact ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        AnalysisCards.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;

        // Side by side the cards share the laps column's width; stacked they fill the analysis column.
        var cards = AnalysisCards.Children.OfType<Border>().ToList();
        var available = width - sessionsWidth - Gap;
        var cardWidth = compact ? Math.Max(120, (available - Gap * (cards.Count - 1)) / cards.Count) : double.NaN;
        for (var i = 0; i < cards.Count; i++)
        {
            var last = i == cards.Count - 1;
            cards[i].Width = cardWidth;
            cards[i].Margin = compact ? new Thickness(0, 0, last ? 0 : Gap, 0) : new Thickness(0, 0, 0, last ? 0 : Gap);
        }
    }

    private void LapList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Ignore double-clicks on the row's buttons.
        if (e.OriginalSource is DependencyObject d && FindAncestor<ButtonBase>(d) is not null) return;
        if (Vm is { SelectedLap: { } lap } vm && !lap.IsCompared)
            vm.OpenLapCommand.Execute(lap);
    }

    /// <summary>The ⋯ button opens the same menu as right-clicking the row.</summary>
    private void LapMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement button) return;
        var menu = (ContextMenu)FindResource("LapMenu");
        menu.DataContext = button.DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private static LapItem? LapOf(object sender) => (sender as FrameworkElement)?.DataContext as LapItem;

    private void CompareLap_Click(object sender, RoutedEventArgs e) => Vm?.OpenLapCommand.Execute(LapOf(sender));
    private void ToggleReference_Click(object sender, RoutedEventArgs e) => Vm?.ToggleReferenceCommand.Execute(LapOf(sender));
    private void RenameLap_Click(object sender, RoutedEventArgs e) => Vm?.RenameLapCommand.Execute(LapOf(sender));
    private void ExportLap_Click(object sender, RoutedEventArgs e) => Vm?.ExportLapCommand.Execute(LapOf(sender));
    private void DeleteLap_Click(object sender, RoutedEventArgs e) => Vm?.DeleteLapCommand.Execute(LapOf(sender));

    private void DeleteSession_Click(object sender, RoutedEventArgs e) =>
        Vm?.DeleteSessionCommand.Execute((sender as FrameworkElement)?.DataContext as SessionItem);

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null and not T)
            d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }
}

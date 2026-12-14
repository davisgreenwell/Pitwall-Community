using System.ComponentModel;
using System.Windows;
using Pitwall.App.Infrastructure;

namespace Pitwall.App.Views;

public partial class MainWindow : Window
{
    private bool _shutdownStarted;
    private bool _shutdownCompleted;

    /// <summary>Smallest size the layout is designed for (a 1366×768 laptop at 125% scaling is about 1093×583).</summary>
    private const double DesignMinWidth = 1024;
    private const double DesignMinHeight = 600;

    public MainWindow()
    {
        InitializeComponent();
        DarkTitleBar.Attach(this);
        FitToWorkArea();
        Closing += OnClosing;
        if (App.IsDemo)
        {
            Title = "Pitwall  ·  Demo library";
            Loaded += async (_, _) => await ((ViewModels.MainViewModel)DataContext).StartDemoAsync();
        }
    }

    /// <summary>
    /// Opens at the preferred 1500×900 when it fits the screen; otherwise shrinks to fit, and on small
    /// screens opens maximized. The minimum size never exceeds the screen.
    /// </summary>
    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(DesignMinWidth, area.Width);
        MinHeight = Math.Min(DesignMinHeight, area.Height);
        Width = Math.Max(MinWidth, Math.Min(Width, area.Width * 0.95));
        Height = Math.Max(MinHeight, Math.Min(Height, area.Height * 0.95));
        if (area.Width < 1280 || area.Height < 720) WindowState = WindowState.Maximized;
        AppLog.Info($"Main window {Width:0}x{Height:0}{(WindowState == WindowState.Maximized ? " (maximized)" : "")}");
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_shutdownCompleted) return;
        e.Cancel = true;
        if (_shutdownStarted) return;
        _shutdownStarted = true;
        IsEnabled = false;
        try
        {
            await App.Capture.DisposeAsync();
            _shutdownCompleted = true;
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            _shutdownStarted = false;
            IsEnabled = true;
            PitwallDialog.Show("Finish recording", $"Couldn't finish recording: {ex.Message}\n\nPitwall is keeping unsaved laps in memory. Check the data folder is writable and has free space, then close again to retry.");
        }
    }
}

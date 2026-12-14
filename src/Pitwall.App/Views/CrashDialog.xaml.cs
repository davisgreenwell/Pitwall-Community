using System.Diagnostics;
using System.IO;
using System.Windows;
using Pitwall.App.Infrastructure;

namespace Pitwall.App.Views;

/// <summary>Shown when an unexpected error reaches the app-wide handlers. The error is already logged.</summary>
public partial class CrashDialog : Window
{
    private CrashDialog(Exception error, bool fatal)
    {
        InitializeComponent();
        DarkTitleBar.Attach(this);
        MessageText.Text = (fatal
                ? "Pitwall hit an error it can't recover from and needs to close."
                : "Pitwall hit an unexpected error. You can keep going, but if anything looks wrong, restart Pitwall.")
            + " Laps that were already saved aren't affected. If this keeps happening, use Settings → Export diagnostics and include the file with your support request.";
        DetailsBox.Text = $"{error.GetType().Name}: {error.Message}{Environment.NewLine}{Environment.NewLine}{error}";
        PrimaryButton.Content = fatal ? "CLOSE PITWALL" : "KEEP GOING";
        var owner = Application.Current?.MainWindow;
        if (owner is not null && !ReferenceEquals(owner, this) && owner.IsVisible) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    /// <summary>Shows the dialog; falls back to a plain message box if the themed window can't be created.</summary>
    public static void ShowFor(Exception error, bool fatal)
    {
        try
        {
            new CrashDialog(error, fatal).ShowDialog();
        }
        catch (Exception dialogError)
        {
            AppLog.Error("Couldn't show the crash dialog", dialogError);
            MessageBox.Show($"Pitwall hit an unexpected error:\n\n{error.Message}\n\nDetails were saved to the log in:\n{AppLog.Folder}",
                "Pitwall", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(DetailsBox.Text); }
        catch (System.Runtime.InteropServices.COMException) { /* clipboard busy; the log has it anyway */ }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppLog.Folder);
        Process.Start(new ProcessStartInfo { FileName = AppLog.Folder, UseShellExecute = true });
    }

    private void Primary_Click(object sender, RoutedEventArgs e) => Close();
}

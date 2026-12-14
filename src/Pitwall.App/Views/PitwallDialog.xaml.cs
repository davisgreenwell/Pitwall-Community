using System.Windows;
using Pitwall.App.Infrastructure;

namespace Pitwall.App.Views;

/// <summary>Dark-themed replacement for MessageBox and a simple text prompt.</summary>
public partial class PitwallDialog : Window
{
    private PitwallDialog(string title, string message, string okText, bool danger)
    {
        InitializeComponent();
        DarkTitleBar.Attach(this);
        Title = title;
        MessageText.Text = message;
        OkButton.Content = okText;
        if (danger)
        {
            OkButton.Background = (System.Windows.Media.Brush)FindResource("Danger");
            OkButton.BorderBrush = OkButton.Background;
        }
        Owner = Application.Current.MainWindow;
    }

    /// <summary>Asks a yes/no question. Returns true if the user confirmed.</summary>
    public static bool Confirm(string title, string message, string okText = "OK", bool danger = false)
    {
        var dlg = new PitwallDialog(title, message, okText, danger);
        return dlg.ShowDialog() == true;
    }

    /// <summary>Shows a message with a single OK button. These are mostly problems, so they're logged.</summary>
    public static void Show(string title, string message)
    {
        AppLog.Info($"Dialog \"{title}\": {message}");
        var dlg = new PitwallDialog(title, message, "OK", danger: false);
        dlg.CancelButton.Visibility = Visibility.Collapsed;
        dlg.ShowDialog();
    }

    /// <summary>Asks for a line of text. Returns null if cancelled.</summary>
    public static string? Prompt(string title, string message, string initial = "")
    {
        var dlg = new PitwallDialog(title, message, "Save", danger: false);
        dlg.InputBox.Visibility = Visibility.Visible;
        dlg.InputBox.Text = initial;
        dlg.Loaded += (_, _) => { dlg.InputBox.Focus(); dlg.InputBox.SelectAll(); };
        return dlg.ShowDialog() == true ? dlg.InputBox.Text.Trim() : null;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}

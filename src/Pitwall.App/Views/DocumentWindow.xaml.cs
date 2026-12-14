using System.Windows;
using System.Windows.Media;
using Pitwall.App.Infrastructure;

namespace Pitwall.App.Views;

/// <summary>Read-only viewer for the embedded legal documents.</summary>
public partial class DocumentWindow : Window
{
    private DocumentWindow(string name)
    {
        InitializeComponent();
        DarkTitleBar.Attach(this);
        Title = $"Pitwall · {LegalDocuments.Title(name)}";
        DocumentText.Text = LegalDocuments.Load(name);
        // The notices are mostly license texts laid out for a fixed-width font.
        if (name == LegalDocuments.ThirdPartyNotices)
        {
            DocumentText.FontFamily = new FontFamily("Consolas");
            DocumentText.TextWrapping = TextWrapping.NoWrap;
            DocumentText.HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;
        }
        var owner = Application.Current.MainWindow;
        if (owner is { IsVisible: true }) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    public static void ShowDocument(string name) => new DocumentWindow(name).ShowDialog();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

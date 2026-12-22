using System.Diagnostics;
using System.Windows;
using MyPanel.Core;
using MyPanel.Core.Engine;
using MyPanel.Localization;

namespace MyPanel.App.Views;

public partial class AboutWindow : Window
{
    private readonly PanelEngine _engine;

    public AboutWindow(PanelEngine engine)
    {
        InitializeComponent();
        WindowCorners.Apply(this);
        _engine = engine;
        VersionText.Text = L.T($"版本 {AppInfo.VersionText}");
        CopyrightText.Text = $"© {DateTime.Now.Year} MyPanel";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(_engine.Paths.Root) { UseShellExecute = true }); }
        catch { /* 忽略 */ }
    }
}

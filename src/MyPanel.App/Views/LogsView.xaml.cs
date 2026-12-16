using System.Windows.Controls;
using MyPanel.App.ViewModels;

namespace MyPanel.App.Views;

public partial class LogsView : UserControl
{
    public LogsView() => InitializeComponent();

    private void LogBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (DataContext is LogsViewModel { AutoScroll: true }) LogBox.ScrollToEnd();
    }
}

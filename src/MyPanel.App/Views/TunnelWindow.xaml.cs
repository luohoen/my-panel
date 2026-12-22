using System.Windows;
using System.Windows.Threading;
using MyPanel.App.ViewModels;
using MyPanel.Core.Engine;
using MyPanel.Core.Models;

namespace MyPanel.App.Views;

/// <summary>站点「外网访问」对话框：状态、公网地址复制、二维码与一键开关。</summary>
public partial class TunnelWindow : Window
{
    private readonly TunnelViewModel _vm;
    private readonly DispatcherTimer _timer;

    public TunnelWindow(PanelEngine engine, SiteDefinition site)
    {
        InitializeComponent();
        WindowCorners.Apply(this);
        _vm = new TunnelViewModel(engine, site);
        DataContext = _vm;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _timer.Tick += (_, _) => _vm.Refresh();
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

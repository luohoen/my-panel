using System.Windows;
using System.Windows.Threading;
using MyPanel.App.ViewModels;
using MyPanel.Core.Engine;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.Views;

/// <summary>
/// 「已安装的应用」详情与配置窗口。总览页点击应用卡片后弹出；
/// 服务类应用（Nginx / Redis / MySQL / PostgreSQL）的端口、账号与启停也在这里配置。
/// </summary>
public partial class AppDetailWindow : Window
{
    private readonly AppDetailViewModel _vm;
    private readonly DispatcherTimer _timer;

    public AppDetailWindow(PanelEngine engine, RuntimeInstance instance, Action? onChanged = null)
    {
        InitializeComponent();
        WindowCorners.Apply(this);
        _vm = new AppDetailViewModel(engine, instance, Close, onChanged);
        DataContext = _vm;

        // 服务状态与默认版本标记跟随主面板刷新，窗口打开时也保持实时
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => _vm.RefreshState();
        _timer.Start();
        Closed += (_, _) => { _timer.Stop(); _vm.Dispose(); };
    }

    /// <summary>视觉回归截图：把详情窗口滚到指定位置，便于单独展示下半部分的配置项。</summary>
    public void ScrollTo(double offset)
    {
        DetailScroll.ScrollToVerticalOffset(offset);
        DetailScroll.UpdateLayout();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => CaptionBar.ToggleMaximize(this, MaxButton);
}

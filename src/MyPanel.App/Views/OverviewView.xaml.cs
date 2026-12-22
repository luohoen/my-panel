using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MyPanel.App.ViewModels;
using MyPanel.Localization;

namespace MyPanel.App.Views;

public partial class OverviewView : UserControl
{
    public OverviewView() => InitializeComponent();

    /// <summary>开发期视觉回归：把「已安装的应用」滚到指定位置，便于拍到靠下的分组。</summary>
    public void ScrollTo(double offset)
    {
        Root.UpdateLayout();
        Root.ScrollToVerticalOffset(offset);
    }

    /// <summary>
    /// 整张卡片点击打开详情。卡片内的「启动 / 停止」按钮由 ButtonBase 自己处理鼠标抬起事件
    /// （Handled=true 后不会冒泡到这里），这里再按 OriginalSource 兜一层，避免误弹详情窗口。
    /// </summary>
    private void AppCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        if (FindParent<Button>(e.OriginalSource as DependencyObject) is not null) return;
        if (sender is not FrameworkElement card || card.DataContext is not InstalledApp app) return;
        (DataContext as OverviewViewModel)?.OpenAppCommand.Execute(app);
        e.Handled = true;
    }

    private static T? FindParent<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }
}

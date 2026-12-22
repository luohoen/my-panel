using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MyPanel.Localization;

namespace MyPanel.App;

/// <summary>
/// Windows 11 风格标题栏按钮的共用逻辑：最大化/还原切换、图标同步。
/// 图标画在 10×10 坐标系里，以 1px 描边绘制；Tag 必须是 Geometry 对象，
/// 因为 ControlTemplate 里的 TemplateBinding 不做 string → Geometry 的转换。
/// </summary>
public static class CaptionBar
{
    public static readonly Geometry MaximizeGlyph = Freeze("M0.5,0.5 L9.5,0.5 L9.5,9.5 L0.5,9.5 Z");
    public static readonly Geometry RestoreGlyph = Freeze("M3.5,0.5 L9.5,0.5 L9.5,6.5 M0.5,3.5 L6.5,3.5 L6.5,9.5 L0.5,9.5 Z");

    /// <summary>在最大化与还原之间切换，并同步按钮图标与提示。</summary>
    public static void ToggleMaximize(Window window, Button? button)
    {
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
        Sync(window, button);
    }

    /// <summary>按当前窗口状态刷新按钮图标。</summary>
    public static void Sync(Window window, Button? button)
    {
        if (button is null) return;
        var maximized = window.WindowState == WindowState.Maximized;
        button.Tag = maximized ? RestoreGlyph : MaximizeGlyph;
        button.ToolTip = maximized ? L.T("还原") : L.T("最大化");
    }

    private static Geometry Freeze(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }
}

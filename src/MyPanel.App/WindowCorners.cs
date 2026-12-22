using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyPanel.Localization;

namespace MyPanel.App;

/// <summary>
/// 窗口圆角。Windows 11 用 DWM 的 WINDOW_CORNER_PREFERENCE（8px，带抗锯齿，
/// 最大化时系统自动切直角）；Windows 10 没有这个 API，退回 WindowChrome.CornerRadius
/// 的窗口区域裁剪，虽然边缘略硬，但至少不是直角。
/// 必须在窗口句柄创建之后调用，所以这里挂在 SourceInitialized 上。
/// </summary>
public static class WindowCorners
{
    /// <summary>圆角半径，与 Win11 系统窗口默认的 8px 一致。</summary>
    public const double Radius = 8;

    private static ImageSource? _windowIcon;

    /// <summary>
    /// 窗口共用的任务栏 / Alt+Tab 图标。WPF 的 Window 不读 exe 内嵌图标，不显式设置 Icon
    /// 时任务栏会显示通用空白文档图标；这个文件在主程序和安装程序里共用，图标从各自
    /// 运行目录下的 Assets/app.ico 读取，读不到就安静地返回 null，不影响任何功能。
    /// </summary>
    public static ImageSource? WindowIcon => _windowIcon ??= LoadWindowIcon();

    private static ImageSource? LoadWindowIcon()
    {
        try
        {
            var file = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            return File.Exists(file)
                ? BitmapFrame.Create(new Uri(file), BitmapCreateOptions.None, BitmapCacheOption.OnLoad)
                : null;
        }
        catch { return null; }
    }

    /// <summary>窗口显示前调用一次即可，重复调用无副作用。</summary>
    public static void ApplyIcon(Window window)
    {
        if (window.Icon is null && WindowIcon is { } icon) window.Icon = icon;
    }

    private const int DwmWindowCornerPreference = 33;
    private const int DwmcpRound = 2;

    /// <summary>给窗口套上圆角。可重复调用，已套过的窗口会被重新应用一次。</summary>
    public static void Apply(Window window)
    {
        if (window is null) return;
        // 统一任务栏 / Alt+Tab 图标；WPF 默认窗口图标是通用空白文档，必须显式设置
        ApplyIcon(window);
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            ApplyTo(handle, window);
            return;
        }
        window.SourceInitialized += OnSourceInitialized;
    }

    private static void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (sender is not Window window) return;
        window.SourceInitialized -= OnSourceInitialized;
        ApplyTo(new WindowInteropHelper(window).Handle, window);
    }

    private static void ApplyTo(IntPtr handle, Window window)
    {
        if (handle == IntPtr.Zero) return;

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            var preference = DwmcpRound;
            // 老系统上 DwmSetWindowAttribute 会返回非 0，忽略即可，不影响窗口功能
            _ = DwmSetWindowAttribute(handle, DwmWindowCornerPreference, ref preference, sizeof(int));
            return;
        }

        if (System.Windows.Shell.WindowChrome.GetWindowChrome(window) is { } chrome)
            chrome.CornerRadius = new CornerRadius(Radius);
    }

    /// <summary>取一个与窗口同尺寸的圆角裁剪几何，供截图时把四角抠成透明。</summary>
    public static Geometry RoundedClip(Rect bounds, double radius = Radius) =>
        new RectangleGeometry(bounds, radius, radius);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

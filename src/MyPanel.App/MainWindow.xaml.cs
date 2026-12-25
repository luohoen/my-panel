using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using MyPanel.App.ViewModels;
using MyPanel.App.Views;
using MyPanel.Core;
using MyPanel.Core.Engine;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App;

public partial class MainWindow : Window
{
    private readonly PanelEngine _engine;
    private System.Windows.Forms.NotifyIcon? _tray;
    private System.Windows.Forms.ToolStripMenuItem? _trayShowItem;
    private System.Windows.Forms.ToolStripMenuItem? _trayExitItem;
    private bool _forceClose;

    public MainWindow(PanelEngine engine)
    {
        InitializeComponent();
        WindowCorners.Apply(this);
        _engine = engine;
        FitToWorkArea();
        DataContext = new MainViewModel(engine);
        VersionLabel.Text = AppInfo.Display;
        StatusVersionText.Text = $"MyPanel {AppInfo.VersionText}";
        InitializeTray();
        StateChanged += OnStateChanged;
        Closing += OnClosing;
        Closed += OnClosed;
        // 语言切换后同步最大化/还原按钮的提示文字（OnStateChanged 会覆盖 XAML 绑定）。
        L.Changed += () => CaptionBar.Sync(this, MaxButton);
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    /// <summary>小屏幕（如 1366×768）上把默认窗口尺寸收进工作区，避免标题栏被顶出屏幕。</summary>
    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        var maxWidth = area.Width - 24;
        var maxHeight = area.Height - 24;
        if (Width > maxWidth) Width = Math.Max(MinWidth, maxWidth);
        if (Height > maxHeight) Height = Math.Max(MinHeight, maxHeight);
    }

    /// <summary>生成圆角矩形路径（用于托盘兜底图标绘制）。</summary>
    private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(System.Drawing.RectangleF r, float radius)
    {
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private void InitializeTray()
    {
        try
        {
            // 优先用 exe 自带的图标（Assets/app.ico），取不到再画一个
            System.Drawing.Icon? icon = null;
            try
            {
                if (Environment.ProcessPath is { } exe)
                    icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
            }
            catch { /* 忽略，走兜底绘制 */ }
            if (icon is null)
            {
                using var bitmap = new System.Drawing.Bitmap(64, 64);
                using (var g = System.Drawing.Graphics.FromImage(bitmap))
                {
                    // 兜底图标：与 app.ico 同一套几何（蓝渐变底 + 白色窗口线框）
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    var area = new System.Drawing.RectangleF(1, 1, 62, 62);
                    using var tile = RoundedRect(area, 15f);
                    using var fill = new System.Drawing.Drawing2D.LinearGradientBrush(
                        area,
                        System.Drawing.Color.FromArgb(0x00, 0x43, 0xB2),
                        System.Drawing.Color.FromArgb(0x0A, 0x96, 0xF5),
                        System.Drawing.Drawing2D.LinearGradientMode.ForwardDiagonal);
                    g.FillPath(fill, tile);

                    using var pen = new System.Drawing.Pen(System.Drawing.Color.White, 3.2f)
                    {
                        StartCap = System.Drawing.Drawing2D.LineCap.Flat,
                        EndCap = System.Drawing.Drawing2D.LineCap.Flat,
                        LineJoin = System.Drawing.Drawing2D.LineJoin.Round
                    };
                    using var frame = RoundedRect(new System.Drawing.RectangleF(14, 14, 36, 36), 5f);
                    g.DrawPath(pen, frame);
                    g.DrawLine(pen, 14, 22.6f, 50, 22.6f);   // 标题栏
                    g.DrawLine(pen, 36.8f, 22.6f, 36.8f, 50); // 右侧分栏
                    using var dot = new System.Drawing.SolidBrush(System.Drawing.Color.White);
                    g.FillEllipse(dot, 40.1f, 42.2f, 5.2f, 5.2f);
                }
                icon = System.Drawing.Icon.FromHandle(bitmap.GetHicon());
            }
            var menu = new System.Windows.Forms.ContextMenuStrip();
            _trayShowItem = new System.Windows.Forms.ToolStripMenuItem(L.T("显示主窗口"), null, (_, _) => ShowWindow());
            _trayExitItem = new System.Windows.Forms.ToolStripMenuItem(L.T("退出 MyPanel"), null, (_, _) => ForceClose());
            menu.Items.Add(_trayShowItem);
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(_trayExitItem);
            _tray = new System.Windows.Forms.NotifyIcon
            {
                Icon = icon,
                Text = "MyPanel",
                Visible = true,
                ContextMenuStrip = menu
            };
            _tray.DoubleClick += (_, _) => ShowWindow();
            L.Changed += () =>
            {
                if (_trayShowItem is not null) _trayShowItem.Text = L.T("显示主窗口");
                if (_trayExitItem is not null) _trayExitItem.Text = L.T("退出 MyPanel");
            };
        }
        catch (Exception ex)
        {
            PanelLog.Warn("Failed to initialize tray icon: " + L.En(ex.Message));
        }
    }

    /// <summary>从托盘（或重复启动时的第二个实例）把主窗口唤回前台。</summary>
    public void ShowWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        // 已在前台时 Activate 可能不抢焦点，这里短暂置顶一次确保窗口浮到最前
        Topmost = true;
        Topmost = false;
        Focus();
    }

    /// <summary>真正退出：绕过「关闭即收进托盘」。托盘退出菜单、更新安装、系统关机都走这里。</summary>
    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void MinButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxButton_Click(object sender, RoutedEventArgs e) => CaptionBar.ToggleMaximize(this, MaxButton);

    private void OnStateChanged(object? sender, EventArgs e)
    {
        // 托盘常驻：最小化即收进托盘，程序继续在后台托管站点与服务
        if (WindowState == WindowState.Minimized)
        {
            Hide();
            return;
        }

        // WindowStyle=None + WindowChrome 在最大化时会多出不可见的调整边框，补偿内边距避免内容被裁掉
        var maximized = WindowState == WindowState.Maximized;
        Shell.Margin = maximized ? new Thickness(8) : new Thickness(0);
        MaxButton.Tag = maximized ? CaptionBar.RestoreGlyph : CaptionBar.MaximizeGlyph;
        MaxButton.ToolTip = maximized ? L.T("还原") : L.T("最大化");
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // 只有托盘菜单 / 菜单里的「退出」才会真正结束进程，关窗口一律静默收进托盘
        if (_forceClose) return;
        e.Cancel = true;
        Hide();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_tray is null) return;
        _tray.Visible = false;
        _tray.Dispose();
        _tray = null;
    }

    // ================= 菜单 =================

    private void CloseMenus()
    {
        FileMenu.IsChecked = false;
        RunMenu.IsChecked = false;
        ToolMenu.IsChecked = false;
        WindowMenu.IsChecked = false;
        HelpMenu.IsChecked = false;
    }

    private void MenuCloseOnly_Click(object sender, RoutedEventArgs e) => CloseMenus();

    private void MenuNavigate_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var page = ((sender as FrameworkElement)?.Tag as string) switch
        {
            "1" => "Overview",
            "2" => "Sites",
            "3" => "Runtimes",
            "4" => "Tools",
            "5" => "Logs",
            "6" => "Settings",
            _ => "Overview"
        };
        Vm?.NavigateCommand.Execute(page);
    }

    private void MenuNewSite_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        Vm?.NavigateCommand.Execute("Sites");
        Vm?.Sites.NewSiteCommand.Execute(null);
    }

    private void MenuOpenWww_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        OpenPath(_engine.Paths.WwwDir);
    }

    private void MenuOpenRoot_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        OpenPath(_engine.Paths.Root);
    }

    private void MenuOpenConfig_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        EditFile(_engine.Paths.ConfigFile);
    }

    private void MenuHideToTray_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        // 走窗口关闭路径 → 收进托盘；真正的退出只保留在托盘右键菜单里
        Close();
    }

    private async void MenuReloadNginx_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var ok = await _engine.ReloadNginxAsync();
        if (Vm is not null)
            Vm.StatusText = ok ? L.T("Nginx 配置已重载") : L.T("Nginx 未运行，配置已重新生成，下次启动生效");
        if (!ok) _engine.RegenerateNginx(false);
    }

    private void MenuSyncHosts_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var message = _engine.SyncHostsNow();
        MessageBox.Show(L.T(message), L.T("hosts 同步"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void MenuDbx_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var instance = _engine.Runtimes.Resolve(RuntimeKind.Dbx);
        if (instance is null)
        {
            Vm?.NavigateCommand.Execute("Runtimes");
            MessageBox.Show(L.T("还没有安装 DBX，已切换到「运行环境 → 工具」，安装后即可直接打开。"),
                "MyPanel", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var (ok, message) = ToolLauncher.Launch(instance, _engine.Paths);
        if (!ok) MessageBox.Show(L.T(message), "DBX", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void MenuPhpExtensions_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        OpenPhpExtensions();
    }

    /// <summary>
    /// 有传入实例时（从「已安装的应用 → 详情 → PHP 扩展管理」进来）就以该版本为准，
    /// 绝不退回 Resolve() 的默认版本；菜单入口不传实例时才用默认版本。
    /// 以后新增的「按运行时实例打开」的窗口都沿用这条规则。
    /// </summary>
    public void OpenPhpExtensions(RuntimeInstance? instance = null)
    {
        var php = instance ?? _engine.Runtimes.Resolve(RuntimeKind.Php);
        if (php is null)
        {
            Vm?.NavigateCommand.Execute("Runtimes");
            MessageBox.Show(L.T("请先在「运行环境」安装一个 PHP 版本，然后再管理扩展。"),
                L.T("PHP 扩展"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        new PhpExtensionsWindow(_engine, php) { Owner = this }.ShowDialog();
    }

    private void MenuOpenHosts_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var dir = Path.GetDirectoryName(HostsFile.HostsPath);
        if (dir is not null) OpenPath(dir);
    }

    private void MenuOpenNginxConf_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        EditFile(_engine.Paths.NginxMainConf);
    }

    private void MenuClearLogs_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (MessageBox.Show(L.T("清空 logs 目录下的所有日志文件？"), "MyPanel",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_engine.Paths.LogsDir, "*.log"))
                PanelLog.ClearFile(file);
            PanelLog.Clear();
            Vm?.Logs.Refresh();
            if (Vm is not null) Vm.StatusText = L.T("日志已清空");
        }
        catch (Exception ex) { MessageBox.Show(L.T(ex.Message), "MyPanel"); }
    }

    private void MenuMinimize_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        WindowState = WindowState.Minimized;
    }

    private void MenuMaximize_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void MenuHelp_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        // 文件名不随界面语言翻译，否则英文模式下找不到实际随包发布的「使用说明.md」
        var guide = Path.Combine(_engine.Paths.AppDir, "使用说明.md");
        if (File.Exists(guide)) OpenPath(guide);
        else OpenPath(_engine.Paths.Root);
    }

    private void MenuOpenLogs_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        OpenPath(_engine.Paths.LogsDir);
    }

    private void NavDonate_Click(object sender, RoutedEventArgs e)
    {
        new Views.DonateWindow { Owner = this }.ShowDialog();
    }

    private void MenuCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        // 后台自动更新还在下载时，更新窗口直接接力显示同一份进度，不取消后台下载
        new UpdateWindow(_engine, Vm) { Owner = this }.ShowDialog();
    }

    /// <summary>
    /// 点击顶部「帮助」后面的更新提示：后台自动下载完成后直接停止站点与服务、启动安装程序；
    /// 还在下载时打开更新窗口接力显示同一份下载进度（不打断下载），下载完成后即可安装。
    /// </summary>
    private bool _updateClickBusy;

    private async void AppUpdate_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (_updateClickBusy || Vm is null) return;
        _updateClickBusy = true;
        try
        {
            var installer = await Vm.PrepareAppUpdateAsync();
            if (installer is null)
            {
                new UpdateWindow(_engine, Vm) { Owner = this }.ShowDialog();
                return;
            }
            try
            {
                Vm.StatusText = L.T("正在停止站点与服务，随后自动开始更新安装…");
                try { await _engine.StopAllAsync(); }
                catch (Exception ex) { PanelLog.Warn("Error stopping services before update: " + L.En(ex.Message)); }
                _engine.Updates.StartInstaller(installer);
                await Task.Delay(450);
                App.ExitApp();
            }
            catch (Exception ex)
            {
                Vm.ReportError(ex);
            }
        }
        finally { _updateClickBusy = false; }
    }

    private void MenuAbout_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        new AboutWindow(_engine) { Owner = this }.ShowDialog();
    }

    private void OpenPath(string path)
    {
        try
        {
            if (!Directory.Exists(path) && !File.Exists(path)) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(L.T(ex.Message), "MyPanel"); }
    }

    private void EditFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                MessageBox.Show(L.T("找不到文件：") + path, "MyPanel", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Process.Start("notepad.exe", path);
        }
        catch (Exception ex) { MessageBox.Show(L.T(ex.Message), "MyPanel"); }
    }
}

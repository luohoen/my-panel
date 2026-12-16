using System.Diagnostics;
using System.Windows;
using MyPanel.Localization;

namespace MyPanel.Setup;

public partial class SetupWindow : Window
{
    private readonly bool _uninstallMode;
    private readonly bool _removeData;
    private readonly bool _desktop;
    private readonly bool _startMenu;
    private bool _busy;
    private bool _done;
    private string _targetDir = "";

    public SetupWindow(bool uninstallMode, bool removeData, string initialDir, bool desktop, bool startMenu)
    {
        InitializeComponent();
        MyPanel.App.WindowCorners.Apply(this);
        _uninstallMode = uninstallMode;
        _removeData = removeData;
        _desktop = desktop;
        _startMenu = startMenu;

        PathBox.Text = initialDir;
        _targetDir = initialDir;
        DesktopCheck.IsChecked = desktop;
        StartMenuCheck.IsChecked = startMenu;
        VersionText.Text = L.T($"版本 {SetupEngine.Version}");

        if (uninstallMode)
        {
            TitleText.Text = L.T("卸载 MyPanel");
            PrimaryButton.Content = L.T("立即卸载");
            OptionsPanel.Visibility = Visibility.Collapsed;
            PathHint.Text = L.T("只卸载程序本身，站点与运行环境数据默认保留。");
        }

        var installed = SetupEngine.InstalledDir;
        if (!string.IsNullOrWhiteSpace(installed) && Directory.Exists(installed) && !uninstallMode)
        {
            InstalledBanner.Visibility = Visibility.Visible;
            InstalledText.Text = L.T("检测到已安装，继续安装将覆盖程序文件（站点与运行环境数据不受影响）。");
            PrimaryButton.Content = L.T("重新安装");
            if (Directory.Exists(installed)) { PathBox.Text = installed; _targetDir = installed; }
        }
        else if (uninstallMode)
        {
            PathBox.Text = installed ?? PathBox.Text;
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = L.T("选择 MyPanel 安装目录"),
            InitialDirectory = Directory.Exists(PathBox.Text) ? PathBox.Text : Path.GetPathRoot(PathBox.Text)!
        };
        if (dialog.ShowDialog(this) == true) PathBox.Text = dialog.FolderName;
    }

    private async void Primary_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_done)
        {
            Launch();
            return;
        }

        var dir = PathBox.Text.Trim();
        if (dir.Length == 0)
        {
            MessageBox.Show(this, L.T("请填写安装路径。"), "MyPanel", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try { dir = Path.GetFullPath(dir); }
        catch (Exception ex)
        {
            MessageBox.Show(this, L.T("路径无效：") + L.T(ex.Message), "MyPanel", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _targetDir = dir;
        PathBox.Text = dir;
        if (_uninstallMode) { await UninstallAsync(dir); return; }

        // 清单已要求管理员权限，正常情况下这里直接通过；仍保留兜底：
        // 万一被以普通权限绕过清单启动，就提权重启；确实已提权却还写不进去时，
        // 明确报错并让用户换目录，而不是硬着头皮装到一半失败。
        if (!SetupEngine.CanWriteDirectory(dir, out var reason))
        {
            if (!SetupEngine.IsElevated)
            {
                var answer = MessageBox.Show(this,
                    L.T($"没有写入权限：{reason}\n\n是否以管理员身份重新启动安装程序？"),
                    L.T("需要管理员权限"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;
                RelaunchElevated($"/dir=\"{dir}\"{(DesktopCheck.IsChecked == true ? "" : " /nodesktop")}" +
                                 $"{(StartMenuCheck.IsChecked == true ? "" : " /nostartmenu")}");
                Close();
                return;
            }

            MessageBox.Show(this, L.T($"无法写入安装目录：{reason}\n\n请更换一个目录后重试。"),
                "MyPanel", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 在 UI 线程先取值，后台线程不能访问控件
        var desktop = DesktopCheck.IsChecked == true;
        var startMenu = StartMenuCheck.IsChecked == true;
        await RunAsync(L.T("正在安装…"), () => SetupEngine.Install(dir, desktop, startMenu, LogSilent, ReportProgress), dir);
    }

    private async Task UninstallAsync(string dir)
    {
        if (!SetupEngine.IsElevated)
        {
            var answer = MessageBox.Show(this,
                L.T("卸载会写入注册表（「应用和功能」登记），需要管理员权限。\n\n是否以管理员身份重新启动？"),
                L.T("需要管理员权限"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
            {
                RelaunchElevated($"/uninstall /dir=\"{dir}\"" + (_removeData ? " /removedata" : ""));
                Close();
            }
            return;
        }

        var extra = _removeData ? L.T("\n\n（数据目录将被删除）") : L.T("\n\n数据目录（站点、运行环境、数据库）会保留。");
        if (MessageBox.Show(this, L.T("确定卸载以下目录中的 MyPanel？") + "\n" + dir + extra, "MyPanel",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        await RunAsync(L.T("正在卸载…"), () => SetupEngine.Uninstall(dir, _removeData, LogSilent, ReportProgress),
            dir, uninstalled: true);
    }

    private async Task RunAsync(string status, Action work, string dir, bool uninstalled = false)
    {
        _busy = true;
        SetControlsEnabled(false);
        Bar.Visibility = Visibility.Visible;
        PercentText.Visibility = Visibility.Visible;
        Bar.IsIndeterminate = false;
        Bar.Value = 0;
        PercentText.Text = "0%";
        StatusText.Text = status;

        try
        {
            await Task.Run(work);
            Bar.Value = 100;
            PercentText.Text = "100%";

            if (uninstalled)
            {
                StatusText.Text = L.T("卸载完成，窗口关闭后程序目录会被清理。");
                PrimaryButton.Content = L.T("关闭");
                _done = true;
                _busy = false;
                SetControlsEnabled(true);
                PrimaryButton.Click -= Primary_Click;
                PrimaryButton.Click += (_, _) => Close();
                return;
            }

            _done = true;
            StatusText.Text = L.T("安装完成，可以直接启动。");
            PrimaryButton.Content = L.T("启动 MyPanel");
            PathBox.IsEnabled = false;
            OptionsPanel.IsEnabled = false;
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("失败：") + L.T(ex.Message);
            SetupEngine.LogToFile("UI install failed: " + ex);
            MessageBox.Show(this, L.T(ex.Message), L.T("安装失败"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            SetControlsEnabled(true);
        }
    }

    /// <summary>后台线程上报进度：只更新一句阶段说明、进度条与百分比。</summary>
    private void ReportProgress(int percent, string phase)
    {
        var value = Math.Clamp(percent, 0, 100);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            Bar.Value = value;
            PercentText.Text = value + "%";
            if (!string.IsNullOrWhiteSpace(phase)) StatusText.Text = phase;
        }));
    }

    /// <summary>安装细节只落到临时日志文件，界面不再显示解压代码。</summary>
    private static void LogSilent(string message) => SetupEngine.LogToFile("  " + message);

    private void SetControlsEnabled(bool enabled)
    {
        BrowseButton.IsEnabled = enabled;
        PrimaryButton.IsEnabled = enabled;
        CancelButton.IsEnabled = enabled;
        DesktopCheck.IsEnabled = enabled && !_done;
        StartMenuCheck.IsEnabled = enabled && !_done;
        if (!_done) PathBox.IsEnabled = enabled;
    }

    private void Launch()
    {
        try
        {
            // 用安装时规范化过的目录，而不是可能被改过的输入框文本
            SetupEngine.LaunchInstalled(string.IsNullOrWhiteSpace(_targetDir) ? PathBox.Text.Trim() : _targetDir);
            Close();
        }
        catch (Exception ex)
        {
            SetupEngine.LogToFile("Launch failed: " + ex);
            StatusText.Text = L.T("启动失败：") + L.T(ex.Message);
            MessageBox.Show(this, L.T(ex.Message), L.T("启动失败"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        var dir = PathBox.Text.Trim();
        if (dir.Length == 0) dir = SetupEngine.InstalledDir ?? SetupEngine.DefaultInstallDir;
        await UninstallAsync(dir);
    }

    private void RelaunchElevated(string arguments)
    {
        if (!SetupEngine.RelaunchElevated(arguments))
            MessageBox.Show(this, L.T("无法以管理员身份启动，请右键选择「以管理员身份运行」。"),
                "MyPanel", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

}

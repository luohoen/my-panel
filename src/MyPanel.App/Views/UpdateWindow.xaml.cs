using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MyPanel.App.ViewModels;
using MyPanel.Core.Engine;
using MyPanel.Core.Infrastructure;
using MyPanel.Localization;

namespace MyPanel.App.Views;

/// <summary>
/// 检查更新对话框：检查 → 有新版本 → 下载（带进度）→ 校验 → 平滑切入安装动画。
/// 安装包由 MyPanelSetup.exe /silent /restart 接管，安装器会显示重新安装动画并自动拉起面板。
/// </summary>
public partial class UpdateWindow : Window
{
    private enum Stage { Checking, UpToDate, Available, Downloading, Ready, Installing, Failed }

    private readonly PanelEngine _engine;
    private readonly MainViewModel? _host;
    private bool _followingHost;
    private bool _hostCancelRequested;
    // 用户点过「取消」后重新下载必须换一个新的 token，否则重试会立刻被已取消的 token 打断
    private CancellationTokenSource _cts = new();
    private Stage _stage = Stage.Checking;
    private UpdateCheck? _check;
    private string? _installer;

    /// <param name="engine">面板引擎。</param>
    /// <param name="host">
    /// 主窗口视图模型：后台自动更新正在下载或已下载完成时传入，窗口会接力显示同一份下载进度，
    /// 不会取消或重启后台下载；为 null 时走独立的检查 / 下载流程。
    /// </param>
    public UpdateWindow(PanelEngine engine, MainViewModel? host = null)
    {
        InitializeComponent();
        WindowCorners.Apply(this);
        _engine = engine;
        _host = host;
        // 文字切换时做轻微上浮淡入，状态切换更顺滑
        StatusText.RenderTransform = new TranslateTransform();
        DetailText.RenderTransform = new TranslateTransform();
        CurrentVersionText.Text = L.T($"当前版本 {UpdateService.CurrentVersion.ToString(3)}");
        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) =>
        {
            if (_host is not null) _host.PropertyChanged -= OnHostUpdateChanged;
            CancelWork();
        };
    }

    private static void AnimateIn(FrameworkElement element)
    {
        if (element.Visibility != Visibility.Visible) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        if (element.RenderTransform is TranslateTransform shift)
            shift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(7, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
    }

    private void CancelWork()
    {
        try { if (!_cts.IsCancellationRequested) _cts.Cancel(); } catch { /* 已释放 */ }
    }

    private CancellationTokenSource FreshToken()
    {
        if (_cts.IsCancellationRequested)
        {
            try { _cts.Dispose(); } catch { /* 已释放 */ }
            _cts = new CancellationTokenSource();
        }
        return _cts;
    }

    // ---------------- 接力后台自动更新（点击更新提示时不打断下载） ----------------

    private async Task StartAsync()
    {
        if (_host is not null && (_host.IsUpdateReady || _host.IsAutoUpdateRunning))
        {
            await FollowAutoUpdateAsync();
            return;
        }
        await CheckAsync();
    }

    /// <summary>
    /// 显示后台自动更新的同一份进度：不取消也不重启下载，下载完成后直接进入「更新已就绪」。
    /// </summary>
    private async Task FollowAutoUpdateAsync()
    {
        var host = _host!;
        if (host.IsUpdateReady)
        {
            _installer = host.AppUpdateInstallerPath;
            ShowReady();
            return;
        }

        _followingHost = true;
        _hostCancelRequested = false;
        SetStage(Stage.Downloading, L.T("正在下载更新…"), "", indeterminate: true,
            primary: null, secondary: L.T("取消"));
        NotesBox.Visibility = Visibility.Collapsed;
        host.PropertyChanged += OnHostUpdateChanged;
        SyncHostProgress();
        try { await host.AutoUpdateTask; }
        catch { /* 后台任务自己记日志 */ }
        finally
        {
            host.PropertyChanged -= OnHostUpdateChanged;
            _followingHost = false;
        }
        if (!IsVisible) return;

        if (host.IsUpdateReady)
        {
            _installer = host.AppUpdateInstallerPath;
            ShowReady();
            return;
        }
        if (_hostCancelRequested)
        {
            _hostCancelRequested = false;
            await CheckAsync();
            if (IsVisible && _stage == Stage.Available) BackToAvailable(L.T("已取消下载。"));
            return;
        }
        // 后台下载失败或没有可用更新：退回常规检查流程，让用户在这里重试
        await CheckAsync();
    }

    private void OnHostUpdateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_followingHost || _stage != Stage.Downloading) return;
        SyncHostProgress();
    }

    private void SyncHostProgress()
    {
        if (_host is null) return;
        var percent = _host.AppUpdatePercent;
        if (percent >= 0)
        {
            Bar.IsIndeterminate = false;
            Bar.Value = Math.Clamp(percent, 0, 100);
        }
        else
        {
            Bar.IsIndeterminate = true;
        }
        var text = _host.AppUpdateText;
        ProgressText.Text = text.Length > 0 ? text : L.T("正在连接下载服务器…");
    }

    private void ShowReady()
    {
        ProgressBox.Visibility = Visibility.Collapsed;
        SetStage(Stage.Ready, L.T("更新已就绪"),
            L.T("安装包已下载并通过校验。点击「立即重启并安装」后将自动停止站点与服务，并显示更新安装动画。"),
            primary: L.T("立即重启并安装"), secondary: L.T("稍后"));
    }

    // ---------------- 检查 ----------------

    private async Task CheckAsync()
    {
        SetStage(Stage.Checking, L.T("正在检查更新…"), L.T("正在获取更新清单，请稍候。"), indeterminate: true,
            primary: null, secondary: L.T("取消"));
        try
        {
            _check = await _engine.Updates.CheckAsync(FreshToken().Token);
        }
        catch (OperationCanceledException)
        {
            if (IsVisible) Close();
            return;
        }

        if (!IsVisible) return;

        if (_check.Manifest is null || _check.Latest is null)
        {
            SetStage(Stage.Failed, L.T("检查更新失败"), L.T(_check.Message), primary: L.T("重试"), secondary: L.T("关闭"));
            return;
        }

        if (!_check.Available)
        {
            SetStage(Stage.UpToDate, L.T("已是最新版本"),
                L.T($"当前版本 {UpdateService.CurrentVersion.ToString(3)}，没有可用的更新。"),
                primary: null, secondary: L.T("关闭"));
            return;
        }

        var manifest = _check.Manifest;
        var size = manifest.Size > 0 ? L.T($"，安装包 {FormatSize(manifest.Size)}") : "";
        SetStage(Stage.Available, L.T($"发现新版本 {_check.Latest.ToString(3)}"),
            L.T($"当前版本 {UpdateService.CurrentVersion.ToString(3)}，建议更新到最新版本{size}。"),
            primary: L.T("立即更新"), secondary: manifest.Mandatory ? null : L.T("稍后"));

        if (!string.IsNullOrWhiteSpace(manifest.Notes))
        {
            NotesText.Text = manifest.Notes.Trim();
            NotesBox.Visibility = Visibility.Visible;
        }
    }

    // ---------------- 下载 ----------------

    private async Task DownloadAsync()
    {
        if (_check?.Manifest is null) return;
        SetStage(Stage.Downloading, L.T("正在下载更新…"), "", indeterminate: true,
            primary: null, secondary: L.T("取消"));
        NotesBox.Visibility = Visibility.Collapsed;

        var progress = new Progress<InstallProgress>(p =>
        {
            ProgressText.Text = L.T(p.Message);
            if (p.Percent >= 0)
            {
                Bar.IsIndeterminate = false;
                Bar.Value = Math.Clamp(p.Percent, 0, 100);
            }
            else
            {
                Bar.IsIndeterminate = true;
            }
        });

        try
        {
            // 自动检查更新已经下载并校验过同一版本时直接复用，不必再下一遍
            _installer = await _engine.Updates.FindCachedInstallerAsync(_check.Manifest, FreshToken().Token)
                         ?? await _engine.Updates.DownloadAsync(_check.Manifest, progress, FreshToken().Token);
            if (!IsVisible) return;
            SetStage(Stage.Ready, L.T("更新已就绪"),
                L.T("安装包已下载并通过校验。点击「立即重启并安装」后将自动停止站点与服务，并显示更新安装动画。"),
                primary: L.T("立即重启并安装"), secondary: L.T("稍后"));
            ProgressBox.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            if (!IsVisible) return;
            BackToAvailable(L.T("已取消下载。"));
        }
        catch (Exception ex)
        {
            if (!IsVisible) return;
            SetStage(Stage.Failed, L.T("下载失败"), L.T(ex.Message), primary: L.T("重试"), secondary: L.T("关闭"));
        }
    }

    private void BackToAvailable(string detail)
    {
        var version = _check?.Latest?.ToString(3) ?? "";
        SetStage(Stage.Available, L.T($"发现新版本 {version}"), detail, primary: L.T("立即更新"), secondary: L.T("稍后"));
    }

    // ---------------- 安装 ----------------

    private async Task InstallAsync()
    {
        if (string.IsNullOrEmpty(_installer)) return;
        if (!File.Exists(_installer))
        {
            SetStage(Stage.Failed, L.T("安装包已不存在"), L.T("请重新下载更新安装包。"),
                primary: L.T("重新下载"), secondary: L.T("关闭"));
            return;
        }

        // 不再弹系统确认框：直接在窗口内平滑切到安装准备状态，接着由安装器的动画窗口接管
        SetStage(Stage.Installing, L.T("正在准备重新安装…"),
            L.T("正在停止站点与服务，随后自动开始安装…"), indeterminate: true);

        try
        {
            await _engine.StopAllAsync();
        }
        catch (Exception ex)
        {
            PanelLog.Warn("Error stopping services before update: " + L.En(ex.Message));
        }

        if (!IsVisible) return;

        ProgressText.Text = L.T("正在启动安装程序…");
        DetailText.Text = L.T("正在启动安装程序，如出现权限提示请点「是」…");
        AnimateIn(DetailText);

        try
        {
            _engine.Updates.StartInstaller(_installer);
        }
        catch (Exception ex)
        {
            SetStage(Stage.Failed, L.T("无法启动安装程序"), L.T(ex.Message),
                primary: L.T("重试"), secondary: L.T("关闭"));
            return;
        }

        // 稍等安装动画窗口出现后再退出，衔接更自然
        await Task.Delay(450);
        App.ExitApp();
    }

    // ---------------- 交互 ----------------

    private async void Primary_Click(object sender, RoutedEventArgs e)
    {
        switch (_stage)
        {
            case Stage.Available:
                await DownloadAsync();
                break;
            case Stage.Ready:
                await InstallAsync();
                break;
            case Stage.Failed:
                // 安装包已就绪时直接重试安装（不用重新下载）；否则按原逻辑续传下载或重新检查
                if (!string.IsNullOrEmpty(_installer) && File.Exists(_installer)) await InstallAsync();
                else if (_check?.Manifest is not null) await DownloadAsync();
                else await CheckAsync();
                break;
            case Stage.UpToDate:
                await CheckAsync();
                break;
        }
    }

    private void Secondary_Click(object sender, RoutedEventArgs e)
    {
        if (_stage == Stage.Downloading)
        {
            // 正在接力后台下载时，明确点「取消」才取消后台下载；只是点击顶部提示/关闭窗口不会打断
            if (_followingHost && _host is not null)
            {
                _hostCancelRequested = true;
                _ = _host.CancelAutoUpdateAsync();
                return;
            }
            CancelWork();
            return;
        }
        if (_stage == Stage.Installing) return;
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_stage == Stage.Installing) return;
        Close();
    }

    // ---------------- 视图状态 ----------------

    private void SetStage(Stage stage, string status, string detail, bool indeterminate = false,
        string? primary = null, string? secondary = null)
    {
        _stage = stage;
        StatusText.Text = status;
        DetailText.Text = detail;
        DetailText.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        AnimateIn(StatusText);
        AnimateIn(DetailText);

        CloseButton.IsEnabled = stage != Stage.Installing;
        CloseButton.Opacity = stage == Stage.Installing ? 0.35 : 1;

        PrimaryAction.Visibility = primary is null ? Visibility.Collapsed : Visibility.Visible;
        if (primary is not null) PrimaryAction.Content = primary;
        PrimaryAction.IsEnabled = primary is not null;

        SecondaryAction.Visibility = secondary is null ? Visibility.Collapsed : Visibility.Visible;
        if (secondary is not null) SecondaryAction.Content = secondary;
        SecondaryAction.IsEnabled = secondary is not null;

        var showProgress = stage is Stage.Checking or Stage.Downloading or Stage.Installing;
        ProgressBox.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
        if (showProgress)
        {
            Bar.IsIndeterminate = indeterminate;
            Bar.Value = 0;
            ProgressText.Text = stage == Stage.Checking ? L.T("正在获取更新清单…")
                : stage == Stage.Installing ? L.T("正在准备更新…")
                : L.T("正在连接下载服务器…");
        }

        if (stage is Stage.UpToDate) NotesBox.Visibility = Visibility.Collapsed;
    }

    private static string FormatSize(long bytes)
    {
        const double mb = 1024 * 1024;
        return bytes >= mb ? $"{bytes / mb:F1} MB" : $"{Math.Max(1, bytes / 1024)} KB";
    }
}

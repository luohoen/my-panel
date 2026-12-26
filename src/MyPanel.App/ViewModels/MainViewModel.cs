using System.IO;
using System.Windows.Threading;
using MyPanel.Core.Engine;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private readonly DispatcherTimer _timer;
    private string _currentPage = "Overview";
    private object? _currentView;
    private string _statusText = L.T("正在初始化…");
    private string _errorText = "";
    private bool _isBusy;
    private bool _refreshing;

    public PanelEngine Engine { get; }

    public OverviewViewModel Overview { get; }
    public SitesViewModel Sites { get; }
    public RuntimesViewModel Runtimes { get; }
    public RuntimesViewModel Tools { get; }
    public LogsViewModel Logs { get; }
    public SettingsViewModel Settings { get; }

    public string CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (!Set(ref _currentPage, value)) return;
            OnPropertyChanged(nameof(PageTitle));
            OnPropertyChanged(nameof(PageSubtitle));
            OnPropertyChanged(nameof(ShowPageSubtitle));
        }
    }

    public object? CurrentView
    {
        get => _currentView;
        private set => Set(ref _currentView, value);
    }

    public string PageTitle => _currentPage switch
    {
        "Overview" => L.T("总览"),
        "Sites" => L.T("网站"),
        "Runtimes" => L.T("运行环境"),
        "Tools" => L.T("工具软件"),
        "Logs" => L.T("日志"),
        "Settings" => L.T("设置"),
        _ => "MyPanel"
    };

    /// <summary>网站页用概览条呈现信息，不再叠一行说明文案；其它页面保留副标题。</summary>
    public bool ShowPageSubtitle => _currentPage != "Sites";

    public string PageSubtitle => _currentPage switch
    {
        "Overview" => L.T("本地开发环境一眼可见"),
        "Sites" => L.T("托管 PHP / Python / Node.js / Go / Java / 静态站点"),
        "Runtimes" => L.T("下载或导入运行时，随时切换版本"),
        "Tools" => L.T("基础工具、包管理器、编辑器与 Agent 工具"),
        "Logs" => L.T("面板与进程输出"),
        "Settings" => L.T("端口、目录与启动行为"),
        _ => ""
    };

    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }
    public string ErrorText { get => L.T(_errorText); set => Set(ref _errorText, value); }
    public bool IsBusy { get => _isBusy; set => Set(ref _isBusy, value); }

    private bool _isAnyRunning;
    private string _titleStatus = L.T("已停止");

    /// <summary>标题栏状态灯：有任意站点/服务在跑即为 true；同时驱动页头启停切换按钮。</summary>
    public bool IsAnyRunning
    {
        get => _isAnyRunning;
        private set
        {
            if (!Set(ref _isAnyRunning, value)) return;
            OnPropertyChanged(nameof(RunMode));
            OnPropertyChanged(nameof(RunButtonText));
        }
    }

    /// <summary>供按钮模板里的 DataTrigger 判定配色（字符串避免 bool 类型转换问题）。</summary>
    public string RunMode => IsAnyRunning ? "Running" : "Idle";

    /// <summary>未启动显示「一键启动」，有任意站点/服务在跑显示「一键停止」。</summary>
    public string RunButtonText => IsAnyRunning ? L.T("一键停止") : L.T("一键启动");

    public string TitleStatus { get => _titleStatus; private set => Set(ref _titleStatus, value); }

    public RelayCommand NavigateCommand { get; }
    /// <summary>页头 / 菜单栏共用的启停切换命令，执行期间自动禁用避免连点。</summary>
    public AsyncCommand ToggleRunCommand { get; }
    public RelayCommand RefreshCommand { get; }
    /// <summary>顶部错误提示的关闭按钮：手动清掉当前错误文案。</summary>
    public RelayCommand DismissErrorCommand { get; }

    // ---------- 自动检查更新（启动后静默检查并下载，完成后在顶部「帮助」后面提示） ----------

    private bool _hasAppUpdate;
    private string _latestAppVersion = "";
    private int _appUpdatePercent = -1;
    private bool _appUpdateDownloading;
    private string? _appUpdateInstaller;
    private CancellationTokenSource? _updateCts;
    private Task? _autoUpdateTask;

    /// <summary>发现新版本时显示顶部更新提示；没有更新或还在检查时保持隐藏。</summary>
    public bool HasAppUpdate { get => _hasAppUpdate; private set => Set(ref _hasAppUpdate, value); }

    /// <summary>顶部更新提示文案：下载中显示进度，下载并校验完成后提示点击更新。</summary>
    public string AppUpdateText
    {
        get
        {
            if (string.IsNullOrEmpty(_latestAppVersion)) return "";
            if (IsUpdateReady) return FormatUpdate("新版本 {version} 已就绪，点击更新");
            if (_appUpdateDownloading)
                return _appUpdatePercent >= 0
                    ? FormatUpdate("发现新版本 {version}，正在下载 {percent}%", _appUpdatePercent)
                    : FormatUpdate("发现新版本 {version}，正在下载…");
            // 下载失败 / 已取消时也给出可点击的提示，点开由更新窗口重新下载
            return FormatUpdate("发现新版本 {version}，点击更新");
        }
    }

    private string FormatUpdate(string template, int percent = -1)
    {
        var text = L.T(template).Replace("{version}", _latestAppVersion);
        return percent >= 0 ? text.Replace("{percent}", percent.ToString()) : text;
    }

    /// <summary>安装包已下载并校验完成：此时顶部提示与更新窗口都可以直接进入安装。</summary>
    public bool IsUpdateReady => _appUpdateInstaller is not null && File.Exists(_appUpdateInstaller);

    /// <summary>后台自动更新仍在进行（检查清单或下载安装包），更新窗口可接力显示同一份进度。</summary>
    public bool IsAutoUpdateRunning => _autoUpdateTask is { IsCompleted: false };

    /// <summary>后台自动更新任务；完成后若 <see cref="IsUpdateReady"/> 为真则可直接安装。</summary>
    public Task AutoUpdateTask => _autoUpdateTask ?? Task.CompletedTask;

    /// <summary>后台下载进度（0-100，-1 表示未知）；已就绪时固定为 100。</summary>
    public int AppUpdatePercent => IsUpdateReady ? 100 : (_appUpdateDownloading ? _appUpdatePercent : -1);

    /// <summary>已下载校验完成的安装包路径；尚未就绪时为空串。</summary>
    public string AppUpdateInstallerPath => IsUpdateReady ? _appUpdateInstaller! : "";

    public MainViewModel(PanelEngine engine)
    {
        Engine = engine;

        // 导航命令必须先建好：OverviewViewModel 在构造时直接持有这个命令实例，
        // 之前放在子 VM 之后初始化，导致总览卡片拿到的 Command 是 null，点了没反应。
        NavigateCommand = new RelayCommand(p => Navigate(p as string ?? "Overview"));

        Overview = new OverviewViewModel(engine, this);
        Sites = new SitesViewModel(engine, ReportError);
        Runtimes = new RuntimesViewModel(engine, ReportError);
        Tools = new RuntimesViewModel(engine, ReportError, toolsOnly: true);
        Logs = new LogsViewModel(engine);
        Settings = new SettingsViewModel(engine, ReportError);
        ToggleRunCommand = new AsyncCommand(async () =>
        {
            IsBusy = true; ErrorText = "";
            if (IsAnyRunning) await Engine.StopAllAsync();
            else
            {
                await Engine.StartAllAsync();
                ErrorText = Engine.LastError ?? "";
            }
            // RefreshAsync 可能被 2 秒轮询占着（_refreshing 守卫），这里无条件重算一次状态，
            // 保证按钮点完立刻切成「一键停止 / 一键启动」，不用等下一轮定时器。
            await Engine.RefreshAsync();
            SyncRunState();
            await RefreshAsync();
            IsBusy = false;
        }, ex => { IsBusy = false; ReportError(ex); });
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        DismissErrorCommand = new RelayCommand(() => ErrorText = "");

        Navigate("Overview");
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        // 语言切换后立刻刷新所有由 L.T 计算出的属性（页头「一键启动/一键停止」、标题状态、
        // 状态栏以及子页面里缓存的文案），不用等下一轮定时刷新。
        L.Changed += OnLanguageChanged;
        // 串行启动：先自动一键启动（服务 + 站点），再刷新一次状态。
        // 之前两个任务并行跑，AutoStart 还没拉完就被 Refresh 写成「未启动」。
        _ = BootAsync();
    }

    private void OnLanguageChanged()
    {
        OnPropertyChanged(string.Empty);
        SyncRunState();
        Overview.RefreshLanguage();
        Sites.RefreshLanguage();
        Runtimes.RefreshLanguage();
        Tools.RefreshLanguage();
        Logs.RefreshSources();
        Settings.RefreshLanguage();
        OnPropertyChanged(nameof(AppUpdateText));
    }

    /// <summary>启动面板后自动一键启动并同步状态；失败只记日志，不打断界面。</summary>
    private async Task BootAsync()
    {
        // 检查更新与自动启动并行进行，更新提示不用等所有服务启动完才出现
        _autoUpdateTask = AutoUpdateAsync();
        try { await Engine.AutoStartAsync().ConfigureAwait(true); }
        catch (Exception ex) { PanelLog.Warn("Auto-start failed: " + L.En(ex.Message)); }
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// 自动检查更新：有新版本就显示顶部提示并静默下载、校验安装包；
    /// 完成后提示变成「已就绪，点击更新」，任何失败都只记日志不影响使用。
    /// </summary>
    private async Task AutoUpdateAsync()
    {
        try
        {
            var check = await Engine.Updates.CheckAsync().ConfigureAwait(true);
            if (!check.Available || check.Manifest is null || check.Latest is null) return;

            _latestAppVersion = check.Latest.ToString(3);
            _appUpdatePercent = -1;
            HasAppUpdate = true;
            NotifyAutoUpdate();

            // 上次已经下载并校验过同一版本时直接复用，避免每次启动都重新下载安装包
            var cached = await Engine.Updates.FindCachedInstallerAsync(check.Manifest).ConfigureAwait(true);
            if (cached is not null)
            {
                _appUpdateInstaller = cached;
                _appUpdatePercent = 100;
                NotifyAutoUpdate();
                return;
            }

            _updateCts = new CancellationTokenSource();
            _appUpdateDownloading = true;
            NotifyAutoUpdate();
            try
            {
                var progress = new Progress<InstallProgress>(p =>
                {
                    if (!_appUpdateDownloading) return;
                    _appUpdatePercent = p.Percent >= 0 ? (int)Math.Round(ClampPercent(p.Percent)) : -1;
                    NotifyAutoUpdate();
                });
                _appUpdateInstaller = await Engine.Updates
                    .DownloadAsync(check.Manifest, progress, _updateCts.Token).ConfigureAwait(true);
                _appUpdatePercent = 100;
            }
            finally
            {
                _appUpdateDownloading = false;
                NotifyAutoUpdate();
            }
        }
        catch (OperationCanceledException) { /* 用户在更新窗口点取消时取消后台下载 */ }
        catch (Exception ex) { PanelLog.Warn("Auto update failed: " + L.En(ex.Message)); }
    }

    /// <summary>后台自动更新的文案与进度同时通知界面。</summary>
    private void NotifyAutoUpdate()
    {
        OnPropertyChanged(nameof(AppUpdateText));
        OnPropertyChanged(nameof(AppUpdatePercent));
    }

    private static double ClampPercent(double value) => Math.Clamp(value, 0, 100);

    /// <summary>
    /// 取消后台自动下载并等它结束（只在用户于更新窗口明确点「取消」时调用）。
    /// 正常点击顶部更新提示不会走这里，避免把正在下载的安装包打断。
    /// </summary>
    public async Task CancelAutoUpdateAsync()
    {
        try { _updateCts?.Cancel(); } catch { /* 已释放 */ }
        if (_autoUpdateTask is not null)
        {
            try { await _autoUpdateTask.ConfigureAwait(true); } catch { /* 已在上方记日志 */ }
        }
    }

    /// <summary>
    /// 点击顶部更新提示前的准备：安装包已下载校验完成则返回本地路径供直接安装；
    /// 仍在后台下载时返回 null（不取消下载），交给更新窗口接力显示同一份下载进度。
    /// </summary>
    public Task<string?> PrepareAppUpdateAsync() =>
        Task.FromResult(IsUpdateReady ? _appUpdateInstaller : null);

    private void Navigate(string page)
    {
        CurrentPage = page;
        CurrentView = page switch
        {
            "Sites" => Sites,
            "Runtimes" => Runtimes,
            "Tools" => Tools,
            "Logs" => Logs,
            "Settings" => Settings,
            _ => Overview
        };
        // 后台轮询只刷新当前显示的页面，切页时在这里补一次刷新，保证进来看到的就是最新状态
        switch (page)
        {
            case "Sites": Sites.Refresh(); break;
            case "Runtimes": Runtimes.Refresh(); break;
            case "Tools": Tools.Refresh(); Tools.RefreshSelectedLatest(); break;
            case "Logs": Logs.RefreshSources(); break;
        }
    }

    public void ReportError(Exception ex) =>
        ReportError(string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message);

    public void ReportError(string message)
    {
        ErrorText = message ?? "";
        // 空消息被用来清除状态栏错误（如 VS Code 检测成功），不能写成空 ERROR 日志
        if (!string.IsNullOrEmpty(message))
            PanelLog.Error("UI: " + L.En(message));
    }

    public async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            await Engine.RefreshAsync();
            // 总览常驻；其余页面只刷新当前可见的那一页：隐藏页不再每 2 秒重建列表 / 读日志文件
            Overview.Refresh();
            switch (CurrentPage)
            {
                case "Sites": Sites.Refresh(); break;
                case "Runtimes": Runtimes.Refresh(); break;
                case "Tools": Tools.Refresh(); break;
                case "Logs": Logs.Refresh(); break;
            }
            SyncRunState();
        }
        catch (Exception ex) { ReportError(L.T(ex.Message)); }
        finally { _refreshing = false; }
    }

    /// <summary>标题栏状态灯、状态栏文案与页头启停按钮的唯一计算入口。</summary>
    public void SyncRunState()
    {
        var services = ServiceCatalog.All;
        var runningSites = Engine.Config.Sites.Count(s => RunState.Running == Engine.SiteState(s));
        var runningServices = services.Count(k => Engine.ServiceState(k) == RunState.Running);
        IsAnyRunning = runningSites > 0 || runningServices > 0;
        TitleStatus = L.T(IsAnyRunning ? L.T($"运行中 · 站点 {runningSites} / 服务 {runningServices}") : L.T("未启动"));
        StatusText = L.T(
            L.T($"Nginx :{Engine.Config.HttpPort}  ·  站点 {runningSites}/{Engine.Config.Sites.Count} 运行中  ·  ") +
            L.T($"服务 {runningServices}/{services.Count} 运行中  ·  已装运行时 {Engine.Runtimes.Installed.Count} 个  ·  ") +
            L.T($"更新于 {DateTime.Now:HH:mm:ss}"));
    }
}

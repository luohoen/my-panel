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

    public MainViewModel(PanelEngine engine)
    {
        Engine = engine;

        // 导航命令必须先建好：OverviewViewModel 在构造时直接持有这个命令实例，
        // 之前放在子 VM 之后初始化，导致总览卡片拿到的 Command 是 null，点了没反应。
        NavigateCommand = new RelayCommand(p => Navigate(p as string ?? "Overview"));

        Overview = new OverviewViewModel(engine, this);
        Sites = new SitesViewModel(engine, ReportError);
        Runtimes = new RuntimesViewModel(engine, ReportError);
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
        Logs.RefreshSources();
        Settings.RefreshLanguage();
    }

    /// <summary>启动面板后自动一键启动并同步状态；失败只记日志，不打断界面。</summary>
    private async Task BootAsync()
    {
        try { await Engine.AutoStartAsync().ConfigureAwait(true); }
        catch (Exception ex) { PanelLog.Warn("Auto-start failed: " + L.En(ex.Message)); }
        await RefreshAsync().ConfigureAwait(true);
    }

    private void Navigate(string page)
    {
        CurrentPage = page;
        CurrentView = page switch
        {
            "Sites" => Sites,
            "Runtimes" => Runtimes,
            "Logs" => Logs,
            "Settings" => Settings,
            _ => Overview
        };
        if (page == "Logs") Logs.RefreshSources();
    }

    public void ReportError(Exception ex) => ReportError(ex.Message);

    public void ReportError(string message)
    {
        ErrorText = message;
        PanelLog.Error("UI: " + L.En(message));
    }

    public async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            await Engine.RefreshAsync();
            Overview.Refresh();
            Sites.Refresh();
            Runtimes.Refresh();
            Logs.Refresh();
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

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using MyPanel.App.Views;
using MyPanel.Core.Engine;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.ViewModels;

public sealed class SiteRow : ObservableObject
{
    private RunState _state = RunState.Stopped;
    private string _accessPortText = "";
    private string _accessUrl = "";
    private string _portTooltip = "";
    private bool _isToggling;
    private bool _toggleStarting;
    private TunnelState _tunnelState = TunnelState.Stopped;
    private string _tunnelUrl = "";
    private bool _tunnelEnabled;

    public SiteRow(SiteDefinition site) => Site = site;

    public SiteDefinition Site { get; }
    public string Name => Site.Name;
    public SiteKind Kind => Site.Kind;
    public string KindName => L.T(KindText.Site(Site.Kind));

    /// <summary>站点图标方块里的短标识。</summary>
    public string KindShort => Site.Kind switch
    {
        SiteKind.Php => "PHP",
        SiteKind.Python => "PY",
        SiteKind.NodeJs => "JS",
        SiteKind.Go => "GO",
        SiteKind.Java => "JV",
        _ => L.T("静")
    };

    public string Domains => Site.Domains;
    public string RootPath => Site.RootPath;

    /// <summary>浏览器实际访问的统一入口端口（Nginx HttpPort），与「打开」按钮的目标一致。</summary>
    public string AccessPortText { get => _accessPortText; private set => Set(ref _accessPortText, value); }
    public string AccessUrl { get => _accessUrl; private set => Set(ref _accessUrl, value); }

    /// <summary>把「内部进程端口」和「浏览器入口」的关系讲清楚，避免误以为端口显示错了。</summary>
    public string PortTooltip { get => _portTooltip; private set => Set(ref _portTooltip, value); }

    public string RuntimeText => Site.Kind == SiteKind.Static ? L.T("Nginx 直接托管") :
        string.IsNullOrWhiteSpace(Site.RuntimeVersion) ? L.T("自动选择") : Site.RuntimeVersion;

    public RunState State { get => _state; set => Set(ref _state, value); }
    public bool IsRunning => State == RunState.Running;

    /// <summary>
    /// 只有本行正在启停时为 true。按钮文字、状态徽标与行内动画全部绑各自的 IsToggling，
    /// 点击一个站点不会让其它网站一起变灰 / 一起转圈，也不会阻塞其它站点的启停。
    /// </summary>
    public bool IsToggling
    {
        get => _isToggling;
        private set
        {
            if (!Set(ref _isToggling, value)) return;
            OnPropertyChanged(nameof(CanToggle));
            OnPropertyChanged(nameof(ActionText));
        }
    }

    public bool CanToggle => !_isToggling;
    public string ActionText => _isToggling
        ? (_toggleStarting ? L.T("启动中…") : L.T("停止中…"))
        : (IsRunning ? L.T("停止") : L.T("启动"));

    /// <summary>外网访问（Cloudflare Tunnel）状态，供行内「外网」按钮显示。</summary>
    public TunnelState TunnelState => _tunnelState;
    public bool TunnelRunning => _tunnelState is TunnelState.Running or TunnelState.Starting or TunnelState.Reconnecting;
    public string TunnelUrl => _tunnelUrl;
    public string TunnelButtonText => _tunnelState switch
    {
        TunnelState.Running => L.T("外网已开"),
        TunnelState.Starting => L.T("外网启动中"),
        TunnelState.Reconnecting => L.T("外网重连中"),
        TunnelState.Error => L.T("外网异常"),
        _ => L.T("外网")
    };
    public string TunnelTooltip => _tunnelState == TunnelState.Running && _tunnelUrl.Length > 0
        ? _tunnelUrl
        : L.T("外网访问");

    /// <summary>开始本行启停：立刻切到过渡状态，只影响这一行。</summary>
    public void BeginToggle(bool starting)
    {
        _toggleStarting = starting;
        IsToggling = true;
        State = starting ? RunState.Starting : RunState.Stopping;
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(ActionText));
    }

    /// <summary>结束本行启停，随后由调用方只刷新这一行的真实状态。</summary>
    public void EndToggle()
    {
        IsToggling = false;
        OnPropertyChanged(nameof(ActionText));
    }

    public void Update(PanelEngine engine)
    {
        // 启停过程中轮询会反复回来，别把本行的「启动中 / 停止中」动画冲掉
        if (IsToggling) return;
        var wasRunning = IsRunning;
        State = engine.SiteState(Site);
        AccessPortText = engine.PreviewPort(Site).ToString();
        AccessUrl = engine.PreviewUrl(Site);
        // 同名站点无法靠域名区分，独立端口是「点哪个站点就到哪个站点」的保证
        var dedicated = Site.AccessPort > 0
            ? L.T("\n与其它站点域名重复，已分配独立访问端口；请点「打开」访问，只输域名会落到第一个站点")
            : "";
        PortTooltip = Site.Kind == SiteKind.Static
            ? L.T($"浏览器访问 {AccessUrl}\n静态站点由 Nginx 直接托管，没有独立进程端口") + dedicated
            : L.T($"浏览器访问 {AccessUrl}\n站点进程监听 :{Site.ListenPort}，由 Nginx 反向代理到统一入口") + dedicated;
        // 只有真正变了才通知，避免 2 秒一次的全表刷新让所有网站同时重绘
        if (wasRunning != IsRunning)
        {
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(ActionText));
        }
        var tunnel = engine.Tunnel.GetStatus(Site);
        if (_tunnelState != tunnel.State || _tunnelUrl != tunnel.Url || _tunnelEnabled != Site.TunnelEnabled)
        {
            _tunnelState = tunnel.State;
            _tunnelUrl = tunnel.Url;
            _tunnelEnabled = Site.TunnelEnabled;
            OnPropertyChanged(nameof(TunnelState));
            OnPropertyChanged(nameof(TunnelRunning));
            OnPropertyChanged(nameof(TunnelUrl));
            OnPropertyChanged(nameof(TunnelButtonText));
            OnPropertyChanged(nameof(TunnelTooltip));
        }
    }

    /// <summary>站点定义被编辑后，只通知本行的展示字段。</summary>
    public void NotifyDefinitionChanged()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(KindName));
        OnPropertyChanged(nameof(Domains));
        OnPropertyChanged(nameof(RootPath));
        OnPropertyChanged(nameof(RuntimeText));
        UpdateNotifyState();
    }

    private void UpdateNotifyState()
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(ActionText));
    }
}

public sealed class SitesViewModel : ObservableObject
{
    private readonly PanelEngine _engine;
    private readonly Action<string> _error;
    private SiteRow? _selected;
    private string? _vsCodeExe;

    public SitesViewModel(PanelEngine engine, Action<string> error)
    {
        _engine = engine;
        _error = error;
        NewSiteCommand = new RelayCommand(NewSite);
        // 编辑站点可能要停旧版本的 php-cgi、重建 vhost 再重启，走异步命令避免卡住界面
        EditCommand = new AsyncCommand(async p => await EditAsync(p as SiteRow).ConfigureAwait(true),
            ex => _error(ex.Message));
        DeleteCommand = new AsyncCommand(async p =>
        {
            if (p is not SiteRow row) return;
            var answer = MessageBox.Show(
                L.T($"确定删除站点「{row.Name}」吗？\n\n站点目录 {row.RootPath} 中的文件会保留，仅移除面板配置。"),
                L.T("删除站点"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
            await _engine.DeleteSiteAsync(row.Site);
            Refresh();
        }, ex => _error(ex.Message));
        // 启停不用共享的 AsyncCommand：那个命令一执行就会把绑定到它的所有行按钮一起禁用，
        // 视觉上变成「多个网站同时变化」。改成逐行命令 + 逐行忙碌状态，各行互不影响、可分别启停。
        ToggleCommand = new RelayCommand(p =>
        {
            if (p is SiteRow row && row.CanToggle) _ = ToggleAsync(row);
        });
        OpenTunnelCommand = new RelayCommand(p =>
        {
            if (p is not SiteRow row) return;
            var window = new TunnelWindow(_engine, row.Site)
            {
                Owner = Application.Current.MainWindow
            };
            window.ShowDialog();
            Refresh();
        });
        OpenCommand = new RelayCommand(p =>
        {
            if (p is not SiteRow row) return;
            try
            {
                Process.Start(new ProcessStartInfo(_engine.PreviewUrl(row.Site)) { UseShellExecute = true });
            }
            catch (Exception ex) { _error(ex.Message); }
        });
        BrowseCommand = new RelayCommand(p =>
        {
            if (p is not SiteRow row || !Directory.Exists(row.RootPath)) return;
            try { Process.Start("explorer.exe", row.RootPath); } catch (Exception ex) { _error(ex.Message); }
        });
        LogCommand = new RelayCommand(p =>
        {
            if (p is not SiteRow row) return;
            var file = _engine.LogPath(PanelEngine.SiteKey(row.Site));
            try { Process.Start("notepad.exe", file); } catch (Exception ex) { _error(ex.Message); }
        });
        OpenVsCodeCommand = new RelayCommand(p =>
        {
            if (p is not SiteRow row) return;
            var (ok, message) = VsCodeLocator.OpenFolder(_vsCodeExe, row.RootPath);
            if (!ok) _error(message); else _error("");
        });
        RefreshCommand = new RelayCommand(Refresh);
        Refresh();
    }

    public ObservableCollection<SiteRow> Rows { get; } = [];

    public SiteRow? SelectedRow { get => _selected; set => Set(ref _selected, value); }

    public RelayCommand NewSiteCommand { get; }
    public AsyncCommand EditCommand { get; }
    public AsyncCommand DeleteCommand { get; }
    public RelayCommand ToggleCommand { get; }
    public RelayCommand OpenTunnelCommand { get; }
    public RelayCommand OpenCommand { get; }
    public RelayCommand BrowseCommand { get; }
    public RelayCommand LogCommand { get; }
    public RelayCommand OpenVsCodeCommand { get; }
    public RelayCommand RefreshCommand { get; }

    // 顶部概览条：用数据代替冗长的说明文案
    public string SiteCountText => L.T($"{Rows.Count} 个站点");
    public string RunningCountText => L.T($"{Rows.Count(r => r.IsRunning)} 个运行中");
    public string EntryPortText => L.T($"统一入口 :{_engine.Config.HttpPort}");
    public bool HasNoSites => Rows.Count == 0;

    /// <summary>检测到面板安装或系统已安装的 VS Code 时，网站列表才显示对应按钮。</summary>
    public bool HasVsCode => !string.IsNullOrWhiteSpace(_vsCodeExe);

    public void RefreshLanguage()
    {
        foreach (var row in Rows) row.OnPropertyChanged(string.Empty);
        Refresh();
        OnPropertyChanged(string.Empty);
    }

    public void Refresh()
    {
        // 运行中刚装好 VS Code 也能立刻出现按钮
        _vsCodeExe = VsCodeLocator.Resolve(_engine);
        OnPropertyChanged(nameof(HasVsCode));
        var known = Rows.ToDictionary(r => r.Site.Id);
        var current = _engine.Config.Sites.Select(s => s.Id).ToHashSet();
        foreach (var stale in Rows.Where(r => !current.Contains(r.Site.Id)).ToList()) Rows.Remove(stale);
        foreach (var site in _engine.Config.Sites)
        {
            if (known.TryGetValue(site.Id, out var row)) row.Update(_engine);
            else { row = new SiteRow(site); row.Update(_engine); Rows.Add(row); }
        }
        OnPropertyChanged(nameof(HasNoSites));
        OnPropertyChanged(nameof(SiteCountText));
        OnPropertyChanged(nameof(RunningCountText));
        OnPropertyChanged(nameof(EntryPortText));
    }

    /// <summary>
    /// 单站点启停：过渡动画只加在被点击的这一行，结束后也只刷新这一行；
    /// 其它行不会因为这次点击被禁用或重绘，多个站点也可以分别同时启停。
    /// </summary>
    private async Task ToggleAsync(SiteRow row)
    {
        var starting = !row.IsRunning;
        row.BeginToggle(starting);
        try
        {
            if (starting)
            {
                var started = await _engine.StartSiteAsync(row.Site);
                // 已开启外网访问的站点重新启动后自动恢复隧道（后台进行，地址会重新生成）
                if (started && row.Site.TunnelEnabled)
                    _ = _engine.Tunnel.EnsureRunningAsync(row.Site);
            }
            else await _engine.StopSiteAsync(row.Site);
            if (_engine.LastError is { } msg) _error(msg);
            await _engine.RefreshAsync();
        }
        catch (Exception ex) { _error(ex.Message); }
        finally
        {
            row.EndToggle();
            row.Update(_engine);
            OnPropertyChanged(nameof(RunningCountText));
        }
    }

    private void NewSite()
    {
        var draft = new SiteDefinition
        {
            Name = L.T("我的站点"),
            Kind = SiteKind.Static,
            Domains = "localhost",
            RootPath = "",
            ListenPort = 0,
            EntryPoint = "",
            StartCommand = ""
        };
        var window = new SiteEditWindow(draft, _engine, isNew: true)
        {
            Owner = Application.Current.MainWindow
        };
        if (window.ShowDialog() == true)
        {
            _engine.AddSite(window.Result, window.CreateSample);
            ReportHostsIssue();
            Refresh();
        }
    }

    private async Task EditAsync(SiteRow? row)
    {
        if (row is null) return;
        // 记录编辑前的 PHP 版本 / 端口与运行状态，保存后才能判断要不要切换 php-cgi
        var previousVersion = row.Site.Kind == SiteKind.Php ? _engine.EffectivePhpVersion(row.Site) : "";
        var previousPort = row.Site.PhpCgiPort;
        var wasRunning = _engine.SiteState(row.Site) == RunState.Running;
        var copy = row.Site.Clone();
        var window = new SiteEditWindow(copy, _engine, isNew: false)
        {
            Owner = Application.Current.MainWindow
        };
        if (window.ShowDialog() != true) return;
        var edited = window.Result;
        row.Site.Name = edited.Name;
        row.Site.Kind = edited.Kind;
        row.Site.RootPath = edited.RootPath;
        row.Site.Domains = edited.Domains;
        row.Site.ListenPort = edited.ListenPort;
        row.Site.RuntimeVersion = edited.RuntimeVersion;
        row.Site.EntryPoint = edited.EntryPoint;
        row.Site.StartCommand = edited.StartCommand;
        row.Site.EnvironmentText = edited.EnvironmentText;
        row.Site.RewritePreset = edited.RewritePreset;
        row.Site.RewriteRules = edited.RewriteRules;
        row.Site.AutoStart = edited.AutoStart;
        row.Site.Enabled = edited.Enabled;
        row.Site.TunnelEnabled = edited.TunnelEnabled;
        row.NotifyDefinitionChanged();
        await _engine.UpdateSiteAsync(row.Site, previousVersion, previousPort, wasRunning)
            .ConfigureAwait(true);
        if (wasRunning && _engine.SiteState(row.Site) != RunState.Running && _engine.LastError is { } err)
            _error(err);
        ReportHostsIssue();
        Refresh();
    }

    /// <summary>hosts 写入失败/被取消时，用红色提示条告诉用户域名需要手动解析。</summary>
    private void ReportHostsIssue()
    {
        var message = _engine.LastHostsMessage;
        if (string.IsNullOrWhiteSpace(message)) return;
        if (message.Contains("失败", StringComparison.Ordinal) || message.Contains("取消", StringComparison.Ordinal))
            _error(message + "　可以手动把域名指向 127.0.0.1，或在「设置 → hosts」里重试。");
    }
}

public static class SiteCloneExtensions
{
    public static SiteDefinition Clone(this SiteDefinition s) => new()
    {
        Id = s.Id,
        Name = s.Name,
        Kind = s.Kind,
        RootPath = s.RootPath,
        Domains = s.Domains,
        ListenPort = s.ListenPort,
        PhpCgiPort = s.PhpCgiPort,
        AccessPort = s.AccessPort,
        RuntimeVersion = s.RuntimeVersion,
        EntryPoint = s.EntryPoint,
        StartCommand = s.StartCommand,
        EnvironmentText = s.EnvironmentText,
        RewritePreset = s.RewritePreset,
        RewriteRules = s.RewriteRules,
        AutoStart = s.AutoStart,
        Enabled = s.Enabled,
        TunnelEnabled = s.TunnelEnabled,
        CreatedSample = s.CreatedSample
    };
}

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using MyPanel.App.Converters;
using MyPanel.Core.Engine;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.ViewModels;

/// <summary>下拉框里的已保存隧道选项（Id 为空表示「粘贴新的 Token」）。</summary>
public sealed record TunnelCredentialOption(string Id, string Label);

/// <summary>
/// 站点「外网访问」小窗口的视图模型：展示 Cloudflare Tunnel 状态、公网地址与二维码，
/// 提供一键开启 / 关闭；支持快速隧道（临时地址）与自有域名命名隧道（固定地址）两种通道，
/// 窗口打开期间由 DispatcherTimer 定时调用 Refresh() 跟随隧道状态。
/// </summary>
public sealed class TunnelViewModel : ObservableObject
{
    private readonly PanelEngine _engine;
    private readonly SiteDefinition _site;
    private TunnelStatus _status = new();
    private string _lastQrUrl = "";
    private ImageSource? _qrImage;
    private bool _busy;
    private string _errorText = "";
    private bool _copied;

    // ---- 自有域名配置表单 ----
    private bool _configuring;
    private bool _savingConfig;
    private TunnelCredentialOption? _selectedCredential;
    private string _tokenInput = "";
    private string _hostnameInput = "";
    private string _tokenStatus = "";
    private bool _tokenValid;
    private string _hostnameStatus = "";
    private bool _hostnameValid;
    private string _configError = "";
    private string _localAddress = "";
    private bool _localCopied;
    private bool _portWasZero;

    public TunnelViewModel(PanelEngine engine, SiteDefinition site)
    {
        _engine = engine;
        _site = site;
        // 不用 AsyncCommand：开启/下载途中按钮要能立刻响应「取消」，不能被命令自身的运行锁挡住
        ToggleCommand = new RelayCommand(() => _ = ToggleAsync());
        CopyCommand = new RelayCommand(Copy);
        ModeLinkCommand = new RelayCommand(() => _ = ModeLinkAsync());
        OpenConfigCommand = new RelayCommand(OpenConfig);
        CancelConfigCommand = new RelayCommand(CancelConfig);
        SaveConfigCommand = new AsyncCommand(SaveConfigAsync, ex => SetConfigError(L.T(ex.Message)));
        CopyLocalCommand = new RelayCommand(CopyLocal);
        OpenConsoleCommand = new RelayCommand(OpenConsole);
        DeleteConfigCommand = new RelayCommand(() => _ = DeleteConfigAsync());
        Refresh();
    }

    public string WindowTitle => $"{L.T("外网访问")} · {_site.Name}";
    public string SiteName => _site.Name;

    public RelayCommand ToggleCommand { get; }
    public RelayCommand CopyCommand { get; }
    public RelayCommand ModeLinkCommand { get; }
    public RelayCommand OpenConfigCommand { get; }
    public RelayCommand CancelConfigCommand { get; }
    public AsyncCommand SaveConfigCommand { get; }
    public RelayCommand CopyLocalCommand { get; }
    public RelayCommand OpenConsoleCommand { get; }
    public RelayCommand DeleteConfigCommand { get; }

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (!Set(ref _busy, value)) return;
            OnPropertyChanged(nameof(PrimaryText));
            OnPropertyChanged(nameof(CanToggle));
            OnPropertyChanged(nameof(CanModeLink));
            OnPropertyChanged(nameof(CanEditConfig));
        }
    }

    /// <summary>正在下载 / 等待公网地址时也允许点击按钮，用来随时取消本次开启。</summary>
    public bool CanToggle => !_busy || _status.State == TunnelState.Starting;
    public bool CanModeLink => !_busy && !_savingConfig;
    public bool CanEditConfig => !_busy && !_savingConfig;

    public string PrimaryText =>
        _status.State == TunnelState.Starting
            ? (ShowProgress ? L.T("取消下载") : L.T("取消"))
            : _busy ? L.T("处理中…")
            : _status.State is TunnelState.Running or TunnelState.Reconnecting
                ? L.T("关闭外网访问")
                : L.T("开启外网访问");

    public string StatusText => _status.State switch
    {
        TunnelState.Running => L.T("运行中"),
        TunnelState.Starting => L.T("启动中"),
        TunnelState.Reconnecting => L.T("重连中"),
        TunnelState.Error => L.T("异常"),
        _ => _site.TunnelEnabled ? L.T("已暂停") : L.T("未开启")
    };

    public string StatusDetail
    {
        get
        {
            var detail = _status.State switch
            {
                TunnelState.Running => _status.Message.Length > 0
                    ? L.T(_status.Message)
                    : L.T("公网地址已生成，外网可直接访问"),
                TunnelState.Starting => _status.Message.Length > 0 ? L.T(_status.Message) : L.T("正在获取外网地址…"),
                TunnelState.Reconnecting => L.T("连接中断，正在自动重连…"),
                TunnelState.Error => _status.Message.Length > 0 ? L.T(_status.Message) : L.T("开启外网访问失败，请检查网络连接"),
                _ => _site.TunnelEnabled
                    ? L.T("站点未运行，启动站点后会自动恢复外网访问")
                    : L.T("开启后会生成一个临时公网地址")
            };
            return detail;
        }
    }

    public Brush StatusBrush => _status.State switch
    {
        TunnelState.Running when _status.Message.Length > 0 => UiPalette.Amber,
        TunnelState.Running => UiPalette.Green,
        TunnelState.Starting or TunnelState.Reconnecting => UiPalette.Amber,
        TunnelState.Error => UiPalette.Red,
        _ => UiPalette.Gray
    };

    public Brush StatusSoftBrush => _status.State switch
    {
        TunnelState.Running when _status.Message.Length > 0 => UiPalette.AmberSoft,
        TunnelState.Running => UiPalette.GreenSoft,
        TunnelState.Starting or TunnelState.Reconnecting => UiPalette.AmberSoft,
        TunnelState.Error => UiPalette.RedSoft,
        _ => UiPalette.GraySoft
    };

    /// <summary>蓝色标题栏上的状态圆点：用高亮色保证对比度。</summary>
    public Brush HeroDotBrush => _status.State switch
    {
        TunnelState.Running when _status.Message.Length > 0 => UiPalette.AmberSoft,
        TunnelState.Running => UiPalette.White,
        TunnelState.Starting or TunnelState.Reconnecting => UiPalette.AmberSoft,
        TunnelState.Error => Freeze("#FFB3A7"),
        _ => Freeze("#C8D6E5")
    };

    private static Brush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    public string Url => _status.State == TunnelState.Running ? _status.Url : "";
    public bool HasUrl => Url.Length > 0;

    public double Progress => _status.Progress >= 0 ? Math.Clamp(_status.Progress, 0, 100) : 0;
    public bool ShowProgress => _status.State == TunnelState.Starting && _status.Progress >= 0;
    public string ProgressText => ShowProgress
        ? L.T($"正在下载 Cloudflare Tunnel {Progress:0}%")
        : "";

    public ImageSource? QrImage
    {
        get => _qrImage;
        private set
        {
            if (!Set(ref _qrImage, value)) return;
            OnPropertyChanged(nameof(HasQr));
        }
    }

    public bool HasQr => _qrImage is not null;

    public string CopyText => _copied ? L.T("已复制") : L.T("复制地址");

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (!Set(ref _errorText, value)) return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => _errorText.Length > 0;

    public string Note => _site.UsesNamedTunnel
        ? L.T("自有域名地址固定，面板重启后不变")
        : L.T("临时公网地址，面板重启后会变化");

    // ---- 主界面：标题栏 / 模式入口 / 429 引导 / 地址标签 ----

    public string HeroCaption => L.T("外网访问 · Cloudflare Tunnel");
    public string QrCaption => L.T("手机扫码打开");
    public string ChannelSectionTitle => L.T("外网通道");
    public string QuickTabText => L.T("临时地址");
    public string QuickTabHint => L.T("免账号 · 每次地址变化");
    public string NamedTabText => L.T("自有域名");
    public string NamedTabHint => L.T("固定地址 · 不受限流");
    public string ConfigSubtitle => L.T("接入 Cloudflare 隧道后，地址固定、不受快速隧道限流");
    public string ServiceHint => L.T("在 Cloudflare 的 Public Hostname 里把 Service 设为上述本地地址");

    public string ChannelTagText => _site.UsesNamedTunnel ? L.T("自有域名") : L.T("临时地址");
    public bool IsQuickMode => !_site.UsesNamedTunnel;
    public string LocalForwardText => _site.UsesNamedTunnel && _site.AccessPort > 0
        ? L.T("转发至") + " http://127.0.0.1:" + _site.AccessPort
        : "";
    public bool ShowLocalForward => LocalForwardText.Length > 0;

    public bool HasNamedConfig => _site.HasNamedConfig;
    public bool IsNamedMode => _site.UsesNamedTunnel;
    public bool ShowManageNamed => _site.HasNamedConfig;

    /// <summary>主界面底部通道链接：未配置→打开配置；已配置→在临时地址 / 自有域名之间切换。</summary>
    public string ModeLinkText => !_site.HasNamedConfig
        ? L.T("使用自有域名（地址固定，不受限流）")
        : _site.UsesNamedTunnel ? L.T("改用临时地址") : L.T("改用自有域名");

    public string ManageNamedText => L.T("管理自有域名");

    /// <summary>快速隧道被限流（429）时，在错误卡片上直接给「改用自有域名」入口。</summary>
    public bool Show429Hint => _status.State == TunnelState.Error && _status.Message.Contains("429", StringComparison.Ordinal);
    public string UseNamedText => L.T("改用自有域名");

    public string UrlTagText => _site.UsesNamedTunnel && HasUrl ? L.T("自有域名") : "";
    public bool ShowUrlTag => UrlTagText.Length > 0;

    // ---- 自有域名配置表单 ----

    public bool IsConfiguring
    {
        get => _configuring;
        private set
        {
            if (!Set(ref _configuring, value)) return;
            OnPropertyChanged(nameof(ShowMain));
            OnPropertyChanged(nameof(ConfigTitle));
        }
    }

    public bool ShowMain => !_configuring;
    public string ConfigTitle => L.T("配置自有域名");
    public string ConfigBackText => "← " + L.T("返回");
    public string ConfigStep1 => L.T("在 Cloudflare 创建隧道并复制 Tunnel Token");
    public string ConfigStep2 => L.T("在 Public Hostname 填域名，Service 填本地地址");
    public string OpenConsoleText => L.T("打开 Cloudflare 控制台");
    public string CopyLocalText => _localCopied ? L.T("已复制") : L.T("复制本地地址");
    public string TokenLabel => L.T("Tunnel Token");
    public string HostnameLabel => L.T("公网域名");
    public string HostnamePlaceholder => "demo.example.com";
    public string SaveConfigText => L.T("保存并开启");
    public string DeleteConfigText => L.T("删除配置");
    public string NoDomainHint => L.T("需要把域名接入 Cloudflare（免费账号即可）；没有域名可继续使用临时地址");
    public bool IsEditingNamed => _site.HasNamedConfig;

    public ObservableCollection<TunnelCredentialOption> SavedTunnels { get; } = [];

    public bool ShowCredentialPicker => SavedTunnels.Any(o => o.Id.Length > 0);
    public bool ShowTokenInput => SelectedCredential is null || SelectedCredential.Id.Length == 0;

    public TunnelCredentialOption? SelectedCredential
    {
        get => _selectedCredential;
        set
        {
            if (!Set(ref _selectedCredential, value)) return;
            ValidateToken();
            OnPropertyChanged(nameof(ShowTokenInput));
        }
    }

    public string TokenInput
    {
        get => _tokenInput;
        set
        {
            if (!Set(ref _tokenInput, value)) return;
            ValidateToken();
        }
    }

    public string TokenStatus
    {
        get => _tokenStatus;
        private set
        {
            if (!Set(ref _tokenStatus, value)) return;
            OnPropertyChanged(nameof(HasTokenStatus));
            OnPropertyChanged(nameof(TokenStatusIcon));
        }
    }

    public bool TokenValid
    {
        get => _tokenValid;
        private set
        {
            if (!Set(ref _tokenValid, value)) return;
            OnPropertyChanged(nameof(TokenStatusBrush));
        }
    }

    public bool HasTokenStatus => _tokenStatus.Length > 0;
    public Brush TokenStatusBrush => _tokenValid ? UiPalette.Green : UiPalette.Red;
    public string TokenStatusIcon => !HasTokenStatus ? "" : _tokenValid ? "✓" : "✕";

    public string HostnameInput
    {
        get => _hostnameInput;
        set
        {
            if (!Set(ref _hostnameInput, value)) return;
            ValidateHostname();
        }
    }

    public string HostnameStatus
    {
        get => _hostnameStatus;
        private set
        {
            if (!Set(ref _hostnameStatus, value)) return;
            OnPropertyChanged(nameof(HasHostnameStatus));
            OnPropertyChanged(nameof(HostnameStatusIcon));
        }
    }

    public bool HostnameValid
    {
        get => _hostnameValid;
        private set
        {
            if (!Set(ref _hostnameValid, value)) return;
            OnPropertyChanged(nameof(HostnameStatusBrush));
        }
    }

    public bool HasHostnameStatus => _hostnameStatus.Length > 0;
    public Brush HostnameStatusBrush => _hostnameValid ? UiPalette.Green : UiPalette.Red;
    public string HostnameStatusIcon => !HasHostnameStatus ? "" : _hostnameValid ? "✓" : "✕";

    public string LocalAddress
    {
        get => _localAddress;
        private set
        {
            if (!Set(ref _localAddress, value)) return;
            OnPropertyChanged(nameof(HasLocalAddress));
        }
    }

    public bool HasLocalAddress => _localAddress.Length > 0;

    public string ConfigError
    {
        get => _configError;
        private set
        {
            if (!Set(ref _configError, value)) return;
            OnPropertyChanged(nameof(HasConfigError));
        }
    }

    public bool HasConfigError => _configError.Length > 0;

    /// <summary>定时与操作后调用：把引擎里的最新隧道状态同步到界面绑定。</summary>
    public void Refresh()
    {
        _status = _engine.Tunnel.GetStatus(_site);
        var url = Url;
        if (url != _lastQrUrl)
        {
            _lastQrUrl = url;
            QrImage = url.Length > 0 ? BuildQr(url) : null;
        }
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(StatusSoftBrush));
        OnPropertyChanged(nameof(HeroDotBrush));
        OnPropertyChanged(nameof(Url));
        OnPropertyChanged(nameof(HasUrl));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(PrimaryText));
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(Note));
        OnPropertyChanged(nameof(HasNamedConfig));
        OnPropertyChanged(nameof(IsNamedMode));
        OnPropertyChanged(nameof(ShowManageNamed));
        OnPropertyChanged(nameof(ModeLinkText));
        OnPropertyChanged(nameof(Show429Hint));
        OnPropertyChanged(nameof(UrlTagText));
        OnPropertyChanged(nameof(ShowUrlTag));
        OnPropertyChanged(nameof(ChannelTagText));
        OnPropertyChanged(nameof(IsQuickMode));
        OnPropertyChanged(nameof(LocalForwardText));
        OnPropertyChanged(nameof(ShowLocalForward));
        OnPropertyChanged(nameof(IsEditingNamed));
    }

    private void OpenConfig()
    {
        if (_busy || _savingConfig) return;
        SetError("");
        SetConfigError("");
        PrepareConfigForm();
        IsConfiguring = true;
    }

    private void PrepareConfigForm()
    {
        _portWasZero = _site.AccessPort <= 0;
        _engine.EnsureTunnelAccessPort(_site);
        LocalAddress = _site.AccessPort > 0 ? $"http://127.0.0.1:{_site.AccessPort}" : "";
        _localCopied = false;
        OnPropertyChanged(nameof(CopyLocalText));

        SavedTunnels.Clear();
        foreach (var cred in _engine.Config.TunnelCredentials)
            SavedTunnels.Add(new TunnelCredentialOption(cred.Id, $"{L.T(cred.Name)} · {TunnelTokens.ShortId(cred.TunnelId)}"));
        if (SavedTunnels.Count > 0)
            SavedTunnels.Add(new TunnelCredentialOption("", L.T("粘贴新的 Tunnel Token")));

        var currentId = _site.TunnelCredentialId;
        _selectedCredential = SavedTunnels.FirstOrDefault(o =>
                o.Id.Length > 0 && string.Equals(o.Id, currentId, StringComparison.OrdinalIgnoreCase))
            ?? SavedTunnels.FirstOrDefault(o => o.Id.Length > 0);
        OnPropertyChanged(nameof(SelectedCredential));
        OnPropertyChanged(nameof(ShowCredentialPicker));
        OnPropertyChanged(nameof(ShowTokenInput));

        _tokenInput = "";
        _hostnameInput = _site.TunnelHostname;
        OnPropertyChanged(nameof(TokenInput));
        OnPropertyChanged(nameof(HostnameInput));
        ValidateToken();
        ValidateHostname();
        OnPropertyChanged(nameof(IsEditingNamed));
    }

    private void CancelConfig()
    {
        IsConfiguring = false;
        SetConfigError("");
        // 只是打开配置页就提前分配的端口，取消后还原，避免留下没用的端口占用
        if (_portWasZero && !_site.TunnelEnabled && !_site.HasNamedConfig) _site.AccessPort = 0;
        Refresh();
    }

    private void ValidateToken()
    {
        if (SelectedCredential is { Id.Length: > 0 })
        {
            TokenValid = true;
            TokenStatus = "";
            return;
        }
        if (string.IsNullOrWhiteSpace(TokenInput))
        {
            TokenValid = false;
            TokenStatus = "";
            return;
        }
        if (TunnelTokens.TryParse(TokenInput, out var info, out var error))
        {
            TokenValid = true;
            TokenStatus = L.T("Token 已识别") + " · " + TunnelTokens.ShortId(info.TunnelId);
        }
        else
        {
            TokenValid = false;
            TokenStatus = L.T(error);
        }
    }

    private void ValidateHostname()
    {
        if (string.IsNullOrWhiteSpace(HostnameInput))
        {
            HostnameValid = false;
            HostnameStatus = "";
            return;
        }
        if (TunnelTokens.TryNormalizeHostname(HostnameInput, out var host, out var error))
        {
            HostnameValid = true;
            HostnameStatus = L.T("将使用") + " https://" + host;
        }
        else
        {
            HostnameValid = false;
            HostnameStatus = L.T(error);
        }
    }

    private void CopyLocal()
    {
        if (LocalAddress.Length == 0) return;
        try
        {
            Clipboard.SetText(LocalAddress);
            SetConfigError("");
            _localCopied = true;
            OnPropertyChanged(nameof(CopyLocalText));
            _ = ResetLocalCopyLabelAsync();
        }
        catch (Exception ex) { SetConfigError(L.T(ex.Message)); }
    }

    private async Task ResetLocalCopyLabelAsync()
    {
        await Task.Delay(1600).ConfigureAwait(true);
        _localCopied = false;
        OnPropertyChanged(nameof(CopyLocalText));
    }

    private void OpenConsole()
    {
        var account = "";
        if (SelectedCredential is { Id.Length: > 0 } option)
            account = _engine.Config.TunnelCredentials
                .FirstOrDefault(c => string.Equals(c.Id, option.Id, StringComparison.OrdinalIgnoreCase))?.AccountTag ?? "";
        else if (TunnelTokens.TryParse(TokenInput, out var info, out _))
            account = info.AccountTag;
        var url = account.Length > 0
            ? $"https://one.dash.cloudflare.com/{account}/networks/tunnels"
            : "https://one.dash.cloudflare.com/";
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { SetConfigError(L.T(ex.Message)); }
    }

    private async Task SaveConfigAsync()
    {
        if (_savingConfig || _busy) return;
        SetConfigError("");
        var credId = SelectedCredential?.Id ?? "";
        if (credId.Length == 0)
        {
            if (string.IsNullOrWhiteSpace(TokenInput))
            {
                SetConfigError(L.T("请粘贴 Cloudflare Tunnel Token"));
                return;
            }
            if (!TunnelTokens.TryParse(TokenInput, out _, out var tokenError))
            {
                SetConfigError(L.T(tokenError));
                return;
            }
        }
        if (!TunnelTokens.TryNormalizeHostname(HostnameInput, out _, out var hostError))
        {
            SetConfigError(L.T(hostError));
            return;
        }

        _savingConfig = true;
        IsBusy = true;
        try
        {
            var (ok, message) = _engine.Tunnel.SaveNamedConfig(_site, credId, TokenInput, HostnameInput);
            if (!ok)
            {
                SetConfigError(L.T(message));
                return;
            }
            _engine.EnsureTunnelAccessPort(_site);
            _engine.NormalizeSiteAccessPorts();
            _engine.Save();
            _engine.RegenerateNginx();
            IsConfiguring = false;
            Refresh();
            if (_engine.Tunnel.HasSession(_site.Id))
                await _engine.Tunnel.ReloadAsync(_site).ConfigureAwait(true);
            else
                await _engine.Tunnel.EnableAsync(_site).ConfigureAwait(true);
            var status = _engine.Tunnel.GetStatus(_site);
            if (status.State == TunnelState.Error)
                SetError(status.Message.Length == 0 ? L.T("开启外网访问失败，请检查网络连接") : "");
        }
        catch (OperationCanceledException)
        {
            // 用户在开启途中点了取消：安静回到未开启状态
        }
        catch (Exception ex)
        {
            SetConfigError(L.T(ex.Message));
        }
        finally
        {
            _savingConfig = false;
            IsBusy = false;
            Refresh();
        }
    }

    private async Task DeleteConfigAsync()
    {
        if (_busy || _savingConfig) return;
        var answer = MessageBox.Show(
            L.T("确定删除自有域名配置吗？删除后该站点将改用临时公网地址。"),
            L.T("删除自有域名配置"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        SetConfigError("");
        IsBusy = true;
        try
        {
            _engine.Tunnel.RemoveNamedConfig(_site);
            _engine.NormalizeSiteAccessPorts();
            _engine.Save();
            _engine.RegenerateNginx();
            IsConfiguring = false;
            Refresh();
            if (_site.TunnelEnabled)
            {
                if (_engine.Tunnel.HasSession(_site.Id))
                    await _engine.Tunnel.ReloadAsync(_site).ConfigureAwait(true);
                else if (_engine.SiteState(_site) == RunState.Running)
                    await _engine.Tunnel.EnsureRunningAsync(_site).ConfigureAwait(true);
            }
            var status = _engine.Tunnel.GetStatus(_site);
            if (status.State == TunnelState.Error)
                SetError(status.Message.Length == 0 ? L.T("开启外网访问失败，请检查网络连接") : "");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetConfigError(L.T(ex.Message)); }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private async Task ModeLinkAsync()
    {
        if (_busy || _savingConfig) return;
        if (!_site.HasNamedConfig)
        {
            OpenConfig();
            return;
        }
        SetError("");
        var target = _site.UsesNamedTunnel ? "quick" : "named";
        _engine.Tunnel.SetTunnelMode(_site, target);
        IsBusy = true;
        Refresh();
        try
        {
            if (_site.TunnelEnabled)
            {
                if (_engine.Tunnel.HasSession(_site.Id))
                    await _engine.Tunnel.ReloadAsync(_site).ConfigureAwait(true);
                else if (_engine.SiteState(_site) == RunState.Running)
                    await _engine.Tunnel.EnsureRunningAsync(_site).ConfigureAwait(true);
            }
            var status = _engine.Tunnel.GetStatus(_site);
            if (status.State == TunnelState.Error)
                SetError(status.Message.Length == 0 ? L.T("开启外网访问失败，请检查网络连接") : "");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetError(L.T(ex.Message)); }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private async Task ToggleAsync()
    {
        if (_busy)
        {
            // 正在开启 / 下载客户端：此时按钮是「取消下载」，立即中止本次开启，由原任务负责收尾
            if (_status.State == TunnelState.Starting) _engine.Tunnel.CancelEnable(_site);
            return;
        }
        SetError("");
        IsBusy = true;
        Refresh();
        try
        {
            var state = _engine.Tunnel.GetStatus(_site).State;
            if (state is TunnelState.Starting or TunnelState.Running or TunnelState.Reconnecting)
            {
                // 关闭外网访问会先取消正在进行的下载 / 开启，再立刻收回端口
                await _engine.Tunnel.DisableAsync(_site).ConfigureAwait(true);
            }
            else
            {
                var ok = await _engine.Tunnel.EnableAsync(_site).ConfigureAwait(true);
                if (!ok)
                {
                    var status = _engine.Tunnel.GetStatus(_site);
                    // 引擎已把失败原因写进状态卡，不再重复显示一份红字
                    SetError(status.Message.Length == 0
                        ? L.T("开启外网访问失败，请检查网络连接")
                        : "");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 用户在下载途中点了取消：安静回到未开启状态，不弹错误
        }
        catch (Exception ex)
        {
            SetError(L.T(ex.Message));
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private void Copy()
    {
        var url = Url;
        if (url.Length == 0) return;
        try
        {
            Clipboard.SetText(url);
            SetError("");
            _copied = true;
            OnPropertyChanged(nameof(CopyText));
            _ = ResetCopyLabelAsync();
        }
        catch (Exception ex) { SetError(L.T(ex.Message)); }
    }

    private async Task ResetCopyLabelAsync()
    {
        await Task.Delay(1600).ConfigureAwait(true);
        _copied = false;
        OnPropertyChanged(nameof(CopyText));
    }

    private void SetError(string message)
    {
        ErrorText = message;
    }

    private void SetConfigError(string message)
    {
        ConfigError = message;
    }

    /// <summary>把公网地址画成二维码（纯托管生成矩阵，按行合并深色块绘制，边缘清晰）。</summary>
    public static ImageSource? BuildQr(string text)
    {
        try
        {
            var matrix = QrCode.Encode(text);
            var n = matrix.GetLength(0);
            // 二维码规范要求四周留 4 个模块的空白区，手机相机才能稳定识别
            const int quiet = 4;
            var total = n + quiet * 2;
            var group = new DrawingGroup();

            var background = new GeometryDrawing(Brushes.White, null,
                new RectangleGeometry(new Rect(0, 0, total, total)));
            group.Children.Add(background);

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                for (var row = 0; row < n; row++)
                {
                    var col = 0;
                    while (col < n)
                    {
                        if (!matrix[row, col]) { col++; continue; }
                        var start = col;
                        while (col < n && matrix[row, col]) col++;
                        var width = col - start;
                        var rect = new Rect(start + quiet, row + quiet, width, 1);
                        ctx.BeginFigure(rect.TopLeft, true, true);
                        ctx.LineTo(rect.TopRight, true, false);
                        ctx.LineTo(rect.BottomRight, true, false);
                        ctx.LineTo(rect.BottomLeft, true, false);
                    }
                }
            }
            geometry.Freeze();
            var dark = new SolidColorBrush(Color.FromRgb(0x17, 0x18, 0x1A));
            dark.Freeze();
            group.Children.Add(new GeometryDrawing(dark, null, geometry));
            group.Freeze();
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }
}

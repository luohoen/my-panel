using System.Diagnostics;
using System.Windows;
using MyPanel.Core.Engine;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.ViewModels;

/// <summary>总览「已安装的应用」网格中的一张卡片，也是详情窗口的数据源。</summary>
public sealed class InstalledApp : ObservableObject
{
    private bool _isDefault;
    private RunState _serviceState = RunState.Stopped;

    public InstalledApp(RuntimeInstance instance, bool isDefault, RunState? serviceState = null)
    {
        Instance = instance;
        _isDefault = isDefault;
        _serviceState = serviceState ?? RunState.Stopped;
    }

    public RuntimeInstance Instance { get; }
    public RuntimeDescriptor Descriptor => RuntimeCatalog.Get(Instance.Kind);
    public RuntimeKind Kind => Instance.Kind;
    public string Name => KindText.Runtime(Kind);
    public string Version => Instance.Version;
    public string DisplayName => Instance.DisplayName;
    public string CategoryName => Descriptor.Category == RuntimeCategory.Tool
        ? L.T(KindText.ToolGroupName(Descriptor.ToolGroup))
        : L.T(KindText.Category(Descriptor.Category));
    public RuntimeCategory Category => Descriptor.Category;
    public string Description => L.T(Descriptor.Description);
    public string Glyph => GlyphOf(Kind);
    public string Source => Instance.Imported ? L.T("本机导入") : L.T("面板安装");
    public string InstalledAtText => Instance.InstalledAt.ToString("yyyy-MM-dd HH:mm");
    public string InstallPath => Instance.InstallPath;
    public string ExecutablePath => Instance.ExecutablePath;
    public string Homepage => Descriptor.Homepage;
    public bool IsImported => Instance.Imported;
    public bool IsDesktopApp => Descriptor.DesktopApp;
    public bool IsPhp => Kind == RuntimeKind.Php;
    public bool IsService => ServiceKindOf(Kind) is not null;
    public bool HasHomepage => !string.IsNullOrWhiteSpace(Homepage);

    public bool IsDefault
    {
        get => _isDefault;
        set
        {
            if (!Set(ref _isDefault, value)) return;
            OnPropertyChanged(nameof(IsDefaultText));
        }
    }

    public string IsDefaultText => _isDefault ? L.T("默认版本") : "";

    private string _updateBadge = "";
    private string _updateTip = "";

    /// <summary>
    /// 总览卡片上的更新提示。卡片很窄，只放「可更新」三个字，
    /// 具体版本号和兼容范围放在 <see cref="UpdateTip"/> 里由悬停提示展示。
    /// </summary>
    public string UpdateBadge
    {
        get => _updateBadge;
        set
        {
            if (!Set(ref _updateBadge, value)) return;
            OnPropertyChanged(nameof(HasUpdate));
        }
    }

    public string UpdateTip
    {
        get => _updateTip;
        set => Set(ref _updateTip, value);
    }

    public bool HasUpdate => _updateBadge.Length > 0;

    public RunState ServiceState
    {
        get => _serviceState;
        set
        {
            if (!Set(ref _serviceState, value)) return;
            OnPropertyChanged(nameof(ServiceStateText));
            OnPropertyChanged(nameof(StateLabel));
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(RunMode));
            OnPropertyChanged(nameof(ToggleText));
            OnPropertyChanged(nameof(CanToggle));
        }
    }

    public string ServiceStateText => L.T(KindText.State(_serviceState));

    /// <summary>总览卡片上的运行标识：服务类显示「运行中 / 未启动 / 启动中…」。</summary>
    public string StateLabel => _serviceState switch
    {
        RunState.Running => L.T("运行中"),
        RunState.Starting => L.T("启动中"),
        RunState.Stopping => L.T("停止中"),
        RunState.Failed => L.T("异常"),
        _ => L.T("未启动")
    };

    public bool IsRunning => _serviceState == RunState.Running;

    /// <summary>卡片启停按钮的配色开关（字符串避免 DataTrigger 的 bool 类型转换问题）。</summary>
    public string RunMode => IsRunning ? "Running" : "Idle";
    public string ToggleText => IsRunning ? L.T("停止") : L.T("启动");
    public bool CanToggle => IsService && _serviceState is RunState.Running or RunState.Stopped or RunState.Failed;

    /// <summary>是否是可托管的后台服务，由 RuntimeCatalog 统一登记，新增服务无需再补 case。</summary>
    public static ServiceKind? ServiceKindOf(RuntimeKind kind) => ServiceCatalog.For(kind);

    public static string GlyphOf(RuntimeKind kind) => kind switch
    {
        RuntimeKind.Php => "PHP",
        RuntimeKind.Python => "Py",
        RuntimeKind.NodeJs => "JS",
        RuntimeKind.Go => "Go",
        RuntimeKind.Java => "Jv",
        RuntimeKind.Nginx => "Nx",
        RuntimeKind.Redis => "Rd",
        RuntimeKind.MySql => "My",
        RuntimeKind.PostgreSql => "Pg",
        RuntimeKind.Dbx => "DB",
        RuntimeKind.Rust => "Rs",
        RuntimeKind.VsCode => "VS",
        RuntimeKind.Composer => "Co",
        RuntimeKind.Maven => "Mv",
        RuntimeKind.Git => "Gt",
        RuntimeKind.Apache => "Ap",
        RuntimeKind.Caddy => "Cd",
        RuntimeKind.Tomcat => "Tc",
        RuntimeKind.DotNet => ".N",
        RuntimeKind.Ruby => "Rb",
        RuntimeKind.MongoDB => "Mo",
        RuntimeKind.MariaDB => "Ma",
        RuntimeKind.SqlServer => "MS",
        RuntimeKind.Oracle => "Or",
        RuntimeKind.Cloudflared => "CF",
        RuntimeKind.Gradle => "Gr",
        RuntimeKind.OpenIdea => "OI",
        RuntimeKind.OpenCode => "OC",
        RuntimeKind.WorkBuddy => "WB",
        RuntimeKind.Trae => "TR",
        RuntimeKind.Qoder => "Qd",
        RuntimeKind.Zcode => "Zc",
        RuntimeKind.MiniMaxCode => "MM",
        RuntimeKind.ClaudeCode => "Cl",
        RuntimeKind.Codex => "Cx",
        RuntimeKind.Cursor => "Cu",
        _ => "·"
    };
}

/// <summary>应用详情 / 配置窗口：基本信息、默认版本、服务参数、配置文件、快捷操作、卸载。</summary>
public sealed class AppDetailViewModel : ObservableObject, IDisposable
{
    private readonly PanelEngine _engine;
    private readonly Action _close;
    private readonly Action? _onChanged;
    private bool _isDefault;
    private string _status = "";
    private string _versionOutput = "";
    private string _configPath = "";
    private string _configMessage = "";
    private string _latestVersion = "";
    private string _updateStateText = "";
    private bool _updateBusy;
    private double _updatePercent = -1;
    private string _updateBusyText = L.T("检查中…");
    private FileSystemWatcher? _configWatcher;

    public AppDetailViewModel(PanelEngine engine, RuntimeInstance instance, Action close, Action? onChanged = null)
    {
        _engine = engine;
        _close = close;
        _onChanged = onChanged;
        App = new InstalledApp(instance, engine.Runtimes.IsPathVersion(instance), CurrentServiceState(instance));
        _isDefault = App.IsDefault;

        var sk = InstalledApp.ServiceKindOf(instance.Kind);
        Service = sk is null ? null : new ServiceCard(engine, engine.Config.Service(sk.Value), SetStatus);

        SetDefaultCommand = new RelayCommand(() =>
        {
            var r = engine.Runtimes.SetDefaultVersion(App.Instance);
            SetStatus(r.AllOk
                ? L.T($"已把 {App.DisplayName} 设为默认版本（{r.Summary}），新开的终端生效")
                : L.T($"已设为默认版本，但环境变量写入不完整：{r.Summary}"));
            SyncState();
        }, () => !IsDefault && !App.IsDesktopApp);

        ClearPathCommand = new RelayCommand(() =>
        {
            var r = engine.Runtimes.ClearPathVersion(App.Kind);
            SetStatus(r.AllOk ? L.T($"已把 {App.Name} 移出用户 + 系统 PATH") : L.T($"移出环境变量不完整：{r.Summary}"));
            SyncState();
        }, () => IsDefault && !App.IsDesktopApp);

        OpenPathCommand = new RelayCommand(p => OpenPath(p as string ?? "install"));
        OpenHomepageCommand = new RelayCommand(() => Start(App.Homepage));
        LaunchCommand = new RelayCommand(() =>
        {
            var (ok, msg) = ToolLauncher.Launch(App.Instance, engine.Paths);
            SetStatus(msg);
            if (!ok) MessageBox.Show(msg, App.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
        }, () => App.IsDesktopApp);
        PhpExtensionsCommand = new RelayCommand(() =>
        {
            // 从哪个版本的详情点进来，扩展窗口就默认选中哪个版本；
            // 之前无参调用会用 Resolve() 取「版本号最大」的默认 PHP，管 8.3 的扩展却打开 8.5。
            if (Application.Current.MainWindow is MainWindow main) main.OpenPhpExtensions(App.Instance);
        }, () => App.IsPhp);

        TestVersionCommand = new AsyncCommand(async () => await TestVersionAsync().ConfigureAwait(true),
            ex => SetStatus(L.T("版本自检失败：") + L.T(ex.Message)));

        OpenConfigCommand = new RelayCommand(OpenConfig, () => HasConfig);
        OpenConfigFolderCommand = new RelayCommand(OpenConfigFolder, () => HasConfig);
        CreateConfigCommand = new RelayCommand(CreateConfig, () => CanCreateConfig);

        // 头部「检查更新」按钮一条龙：第一次点拉版本列表，发现同线补丁后按钮变成
        // 「更新到 x.y.z」再点就下载安装。进度、忙碌动画全部画在这个按钮上，
        // 不再单独铺「版本更新」卡片；版本更新卡片已按用户要求移除。
        CheckUpdateCommand = new AsyncCommand(async () =>
        {
            if (HasUpdate) await RunUpdateAsync();
            else await RunCheckAsync();
        }, ex =>
        {
            UpdateStateText = L.T("操作失败：") + L.T(ex.Message);
            SetStatus(UpdateStateText);
        });
        UpdateCommand = new AsyncCommand(async () => await RunUpdateAsync(), ex =>
        {
            UpdateStateText = L.T("更新失败：") + L.T(ex.Message);
            SetStatus(UpdateStateText);
        });

        // 服务的启动 / 停止合并为一个按钮，按运行状态切换文案与颜色
        ToggleServiceCommand = new AsyncCommand(async () =>
        {
            if (Service is null || !App.CanToggle) return;
            var kind = InstalledApp.ServiceKindOf(App.Kind);
            if (kind is null) return;
            if (App.IsRunning)
            {
                await _engine.StopServiceAsync(kind.Value);
                SetStatus(L.T($"{Name} 服务已停止"));
            }
            else
            {
                await _engine.StartServiceAsync(kind.Value);
                SetStatus(_engine.LastError is { } err ? L.T(err) : L.T($"{Name} 服务已启动"));
            }
            await _engine.RefreshAsync();
            SyncState();
        }, ex => SetStatus(L.T("服务启停失败：") + L.T(ex.Message)));

        UninstallCommand = new RelayCommand(Uninstall);
        CloseCommand = new RelayCommand(() => _close());

        LocateConfig();
        LoadCachedUpdate();
    }

    public InstalledApp App { get; }
    public ServiceCard? Service { get; }
    public bool HasService => Service is not null;
    public string Name => App.Name;
    public string Version => App.Version;
    public string DisplayName => App.DisplayName;
    public string Glyph => App.Glyph;
    public string CategoryName => App.CategoryName;
    public string Description => L.T(App.Description);
    public RuntimeKind Kind => App.Kind;
    public string InstallPath => App.InstallPath;
    public string ExecutablePath => App.ExecutablePath;
    public string Source => App.Source;
    public string InstalledAtText => App.InstalledAtText;
    public bool IsImported => App.IsImported;
    public bool IsDesktopApp => App.IsDesktopApp;
    /// <summary>工具软件（基础工具 / 包管理器 / 编辑器 / Agent 工具）不绑定版本线，可直接更新到官方最新版。</summary>
    public bool IsTool => App.Category == RuntimeCategory.Tool;
    public bool IsPhp => App.IsPhp;
    public bool HasHomepage => App.HasHomepage;

    public bool IsDefault
    {
        get => _isDefault;
        private set
        {
            if (!Set(ref _isDefault, value)) return;
            App.IsDefault = value;
            OnPropertyChanged(nameof(CanSetDefault));
            OnPropertyChanged(nameof(CanClearPath));
            OnPropertyChanged(nameof(PathStatusText));
            SetDefaultCommand.RaiseCanExecuteChanged();
            ClearPathCommand.RaiseCanExecuteChanged();
        }
    }

    public bool CanSetDefault => !IsDefault && !IsDesktopApp;
    public bool CanClearPath => IsDefault && !IsDesktopApp;
    public string PathStatusText => IsDesktopApp
        ? L.T("桌面工具不参与 PATH")
        : IsDefault ? L.T("当前默认版本 · 已写入用户 + 系统 PATH") : L.T("非默认版本 · 未写入 PATH");

    public string Status { get => _status; private set => Set(ref _status, value); }
    public string VersionOutput { get => _versionOutput; private set => Set(ref _versionOutput, value); }
    public string ConfigPath { get => _configPath; private set => Set(ref _configPath, value); }
    public string ConfigMessage { get => _configMessage; private set => Set(ref _configMessage, value); }
    public bool HasConfig => !string.IsNullOrWhiteSpace(ConfigPath);
    public bool CanCreateConfig => !HasConfig && !string.IsNullOrWhiteSpace(ConfigTemplatePath);

    /// <summary>配置文件内容不在窗口里展示，统一交给记事本打开、修改、保存。</summary>
    public string ConfigHint => HasConfig
        ? L.T("点「用记事本打开」，改完在记事本里保存即可；服务类配置需重启对应服务后生效。")
        : CanCreateConfig
            ? L.T("未找到主配置文件，可先基于官方模板创建一份，再用记事本编辑。")
            : L.T("该应用没有可编辑的主配置文件，仍可在上方管理默认版本与服务参数。");

    private string ConfigTemplatePath { get; set; } = "";

    /// <summary>同一兼容线内可升级到的最高补丁版本；空字符串表示没有更新。</summary>
    public string LatestVersion
    {
        get => _latestVersion;
        private set
        {
            if (!Set(ref _latestVersion, value)) return;
            OnPropertyChanged(nameof(HasUpdate));
            OnPropertyChanged(nameof(CanUpdate));
            OnPropertyChanged(nameof(UpdateButtonText));
            OnPropertyChanged(nameof(HeaderUpdateText));
            OnPropertyChanged(nameof(CheckUpdateText));
        }
    }

    public string UpdateStateText { get => _updateStateText; private set => Set(ref _updateStateText, value); }

    public bool UpdateBusy
    {
        get => _updateBusy;
        private set
        {
            if (!Set(ref _updateBusy, value)) return;
            OnPropertyChanged(nameof(CanUpdate));
            OnPropertyChanged(nameof(CanCheckUpdate));
            OnPropertyChanged(nameof(CheckUpdateText));
        }
    }

    /// <summary>按钮底边那条进度条：&lt; 0 时跑不确定动画，否则按百分比填充。</summary>
    public double UpdateProgressValue => _updatePercent < 0 ? 0 : _updatePercent;
    public bool UpdateProgressIndeterminate => _updatePercent < 0;

    public bool HasUpdate => !IsImported && !string.IsNullOrWhiteSpace(_latestVersion);
    public bool CanUpdate => HasUpdate && !_updateBusy;
    public bool CanCheckUpdate => !IsImported && !_updateBusy;
    /// <summary>本机导入的版本不接管更新，整个右上区域都不显示。</summary>
    public bool CanUseUpdate => !IsImported;
    /// <summary>按钮文案：检查 / 检查中 / 下载 45% / 更新到 x.y.z，全部在同一个按钮上切换。</summary>
    public string CheckUpdateText => _updateBusy ? _updateBusyText
        : HasUpdate ? L.T($"更新到 {_latestVersion}") : L.T("检查更新");
    /// <summary>头部按钮下方的短徽标。</summary>
    public string HeaderUpdateText => HasUpdate ? L.T($"有新版 {_latestVersion}") : "";
    public string UpdateButtonText => HasUpdate ? L.T($"更新到 {_latestVersion}") : L.T("暂无更新");
    public string CompatibilityLineText => RuntimeVersionRules.CompatibilityLine(Version);

    /// <summary>只保留「设为默认版本」入口；桌面工具不参与 PATH，整张卡片都不显示。</summary>
    public bool ShowDefaultVersion => !IsDesktopApp;
    /// <summary>服务配置与配置文件合并成一张卡片；两者都没有时不显示空卡片。</summary>
    public bool ShowServiceOrConfig => HasService || HasConfig || CanCreateConfig;
    public bool ShowConfigSection => HasConfig || CanCreateConfig;
    public bool ShowConfigSeparator => HasService && ShowConfigSection;

    private void SetUpdateProgress(double percent, string label)
    {
        _updatePercent = percent;
        _updateBusyText = label;
        OnPropertyChanged(nameof(UpdateProgressValue));
        OnPropertyChanged(nameof(UpdateProgressIndeterminate));
        OnPropertyChanged(nameof(CheckUpdateText));
    }

    private async Task RunCheckAsync()
    {
        UpdateBusy = true;
        SetUpdateProgress(-1, L.T("检查中…"));
        UpdateStateText = L.T($"正在检查 {Name} 的官方版本列表…");
        try
        {
            var info = await _engine.Runtimes.CheckUpdateAsync(App.Instance,
                new Progress<string>(m =>
                {
                    UpdateStateText = L.T(m);
                    Status = L.T(m);
                    SetUpdateProgress(-1, L.T("检查中…"));
                }));
            LatestVersion = info.HasUpdate ? info.LatestVersion! : "";
            UpdateStateText = L.T(info.Summary) + (IsTool
                ? L.T("（工具软件可直接更新到官方最新版本；再点按钮即可更新）")
                : L.T($"（只做 {info.CompatibilityLine} 版本线内的补丁更新，不会跨大版本；再点按钮即可更新）"));
            SetStatus($"{DisplayName}：{UpdateStateText}");
        }
        catch (Exception ex)
        {
            UpdateStateText = L.T("检查更新失败：") + L.T(ex.Message);
            SetStatus(UpdateStateText);
        }
        finally
        {
            UpdateBusy = false;
            SetUpdateProgress(-1, L.T("检查中…"));
        }
    }

    private async Task RunUpdateAsync()
    {
        if (!HasUpdate) return;
        var target = LatestVersion;
        var line = RuntimeVersionRules.CompatibilityLine(App.Version);
        var packageTip = App.Kind is RuntimeKind.Php or RuntimeKind.Python or RuntimeKind.NodeJs or RuntimeKind.Rust
            ? L.T("已安装的扩展 / 依赖包会自动同步到新版本。\n")
            : "";
        var answer = MessageBox.Show(
            L.T($"将 {DisplayName} 更新到 {target}。\n\n")
            + (IsTool
                ? L.T("将安装官方最新版本并替换当前版本，桌面快捷方式会同步到新版本。\n")
                : L.T($"只在 {line} 版本线内更新，不会跨大版本；更新完成后会删除旧版本 {App.Version}，")
                  + L.T("绑定旧版本的站点会自动切到新版本并重启，网站继续可用。\n"))
            + packageTip
            + L.T("\n是否继续？"),
            L.T("更新应用"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        UpdateBusy = true;
        SetUpdateProgress(-1, L.T("准备中…"));
        var progress = new Progress<InstallProgress>(p =>
        {
            var text = p.Percent < 0 ? L.T(p.Message) : L.T(p.Message) + $" ({p.Percent:F0}%)";
            UpdateStateText = text;
            Status = text;
            SetUpdateProgress(p.Percent, p.Percent < 0 ? L.T("处理中…") : L.T($"更新 {p.Percent:F0}%"));
        });
        try
        {
            var installed = await _engine.UpdateRuntimeReplacingOldAsync(App.Instance, target, progress);
            LatestVersion = "";
            var packageResult = !string.IsNullOrWhiteSpace(_engine.LastPackageSyncMessage)
                ? L.T("\n\n已装包：") + L.T(_engine.LastPackageSyncMessage)
                : "";
            UpdateStateText = L.T($"{installed.DisplayName} 更新完成，旧版本 {App.Version} 已删除");
            SetStatus(UpdateStateText);
            _onChanged?.Invoke();
            MessageBox.Show(
                IsTool
                    ? L.T($"已更新到 {installed.DisplayName}。\n\n旧版本 {App.Version} 已删除，桌面快捷方式已同步。")
                    : L.T($"已更新到 {installed.DisplayName}。\n\n旧版本 {App.Version} 已删除，")
                      + L.T("原绑定旧版本的站点已自动切到新版本并重启。")
                      + packageResult,
                L.T("更新完成"), MessageBoxButton.OK, MessageBoxImage.Information);
            _close();
        }
        catch (Exception ex)
        {
            UpdateStateText = L.T("更新失败：") + L.T(ex.Message);
            SetStatus(UpdateStateText);
            MessageBox.Show(UpdateStateText, L.T("更新应用"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            UpdateBusy = false;
            SetUpdateProgress(-1, L.T("检查中…"));
        }
    }

    /// <summary>详情里合并后的服务启停按钮：运行中=停止（红），未启动=启动（蓝）。</summary>
    public string ToggleServiceText => App.IsRunning ? L.T("停止服务") : L.T("启动服务");
    public string RunMode => App.RunMode;
    public bool CanToggleService => App.CanToggle;

    public RelayCommand SetDefaultCommand { get; }
    public RelayCommand ClearPathCommand { get; }
    public RelayCommand OpenPathCommand { get; }
    public RelayCommand OpenHomepageCommand { get; }
    public RelayCommand LaunchCommand { get; }
    public RelayCommand PhpExtensionsCommand { get; }
    public AsyncCommand TestVersionCommand { get; }
    public RelayCommand OpenConfigCommand { get; }
    public RelayCommand OpenConfigFolderCommand { get; }
    public RelayCommand CreateConfigCommand { get; }
    public RelayCommand UninstallCommand { get; }
    public RelayCommand CloseCommand { get; }
    public AsyncCommand CheckUpdateCommand { get; }
    public AsyncCommand UpdateCommand { get; }
    public AsyncCommand ToggleServiceCommand { get; }

    public void Dispose() => StopWatching();

    private void StopWatching()
    {
        if (_configWatcher is null) return;
        _configWatcher.EnableRaisingEvents = false;
        _configWatcher.Changed -= OnConfigFileChanged;
        _configWatcher.Dispose();
        _configWatcher = null;
    }

    /// <summary>由窗口的定时器调用，刷新服务运行状态与默认版本标记。</summary>
    public void RefreshState() => SyncState();

    private void SyncState()
    {
        IsDefault = _engine.Runtimes.IsPathVersion(App.Instance);
        var state = CurrentServiceState(App.Instance);
        if (state is not null) App.ServiceState = state.Value;
        OnPropertyChanged(nameof(ServiceStateText));
        OnPropertyChanged(nameof(ToggleServiceText));
        OnPropertyChanged(nameof(RunMode));
        OnPropertyChanged(nameof(CanToggleService));
        Service?.Refresh(_engine);
    }

    public string ServiceStateText => L.T(KindText.State(App.ServiceState));

    /// <summary>
    /// 打开详情时先用上次保存的版本列表给出提示，不联网；
    /// 只有点「检查更新」才请求官方站点，并且只查当前这一个应用。
    /// </summary>
    /// <summary>开发期视觉回归截图：注入一个同版本线内的可更新版本，正常运行时不会被调用。</summary>
    public void ApplyDemoUpdate(string version)
    {
        LatestVersion = version;
        UpdateStateText = L.T($"{CompatibilityLineText} 线内可升级到 {version}")
                          + L.T("（只做同一主.次版本线内的补丁更新，不会跨大版本）");
    }

    /// <summary>开发期视觉回归：把「下载 45%」与按钮底边进度条渲染出来，正常运行时不会被调用。</summary>
    public void ApplyDemoUpdateProgress(double percent, string label)
    {
        LatestVersion = "";
        UpdateBusy = true;
        SetUpdateProgress(percent, $"{label} {percent:F0}%");
        UpdateStateText = L.T($"{label}（{percent:F0}%）· 只更新当前版本线内的补丁");
    }

    private void LoadCachedUpdate()
    {
        if (IsImported)
        {
            UpdateStateText = IsTool
                ? L.T("这是本机导入的版本，面板不接管它的安装目录，不提供自动更新；如需新版本请在「工具软件」里手动安装。")
                : L.T("这是本机导入的版本，面板不接管它的安装目录，不提供自动更新；如需新版本请在「运行环境」里手动安装。");
            return;
        }
        try
        {
            var key = RuntimeUpdatePlanner.KeyOf(App.Kind, App.Version);
            var info = _engine.Runtimes.PlanUpdatesFromCache().FirstOrDefault(i => i.Key == key);
            if (info is not null && info.HasUpdate)
            {
                LatestVersion = info.LatestVersion!;
                UpdateStateText = L.T(info.Summary) + L.T("（基于上次获取的版本列表，点「检查更新」可刷新）");
            }
            else
            {
                UpdateStateText = IsTool
                    ? L.T($"当前 {App.Version} · 暂未发现新版本；") + L.T("点「检查更新」拉取官方版本。")
                    : L.T($"当前 {App.Version} · {CompatibilityLineText} 版本线内暂未发现新补丁；")
                      + L.T("点「检查更新」拉取官方版本。");
            }
        }
        catch (Exception ex)
        {
            UpdateStateText = L.T("读取更新缓存失败，可点「检查更新」重新拉取：") + L.T(ex.Message);
        }
    }

    private RunState? CurrentServiceState(RuntimeInstance instance)
    {
        var sk = InstalledApp.ServiceKindOf(instance.Kind);
        return sk is null ? null : _engine.ServiceState(sk.Value);
    }

    private void SetStatus(string message)
    {
        Status = message;
        if (!string.IsNullOrWhiteSpace(message)) PanelLog.Info("App details: " + L.En(message));
    }

    private void OpenPath(string which)
    {
        var path = which switch
        {
            "exe" => Path.GetDirectoryName(ExecutablePath) ?? InstallPath,
            "data" => Service is null ? InstallPath : _engine.Paths.ServiceDataDir(Service.Kind),
            _ => InstallPath
        };
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            Process.Start("explorer.exe", path);
        }
        catch (Exception ex) { SetStatus(L.T("打开目录失败：") + L.T(ex.Message)); }
    }

    private static void Start(string target, string? args = null)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target)
            {
                Arguments = args ?? "",
                UseShellExecute = true
            });
        }
        catch (Exception ex) { MessageBox.Show(L.T(ex.Message), "MyPanel", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async Task TestVersionAsync()
    {
        if (App.IsDesktopApp)
        {
            VersionOutput = L.T("桌面工具不通过命令行做版本自检，可直接点「启动应用」。");
            return;
        }
        if (!File.Exists(ExecutablePath))
        {
            VersionOutput = L.T("可执行文件不存在，可能已被移动或卸载：") + ExecutablePath;
            return;
        }
        var d = App.Descriptor;
        VersionOutput = L.T($"正在执行 {Path.GetFileName(ExecutablePath)} {d.VersionArguments} …");
        try
        {
            var psi = new ProcessStartInfo(ExecutablePath)
            {
                Arguments = d.VersionArguments,
                WorkingDirectory = Path.GetDirectoryName(ExecutablePath) ?? InstallPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) { VersionOutput = L.T("启动进程失败"); return; }
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(true); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(true); } catch { /* 已退出 */ }
                VersionOutput = L.T("版本自检超时（8 秒），进程已结束。");
                return;
            }
            var text = ((await stdout).Trim() + Environment.NewLine + (await stderr).Trim()).Trim();
            VersionOutput = string.IsNullOrWhiteSpace(text) ? L.T("命令已执行，但没有输出。") : text;
        }
        catch (Exception ex) { VersionOutput = L.T("版本自检失败：") + L.T(ex.Message); }
    }

    /// <summary>按应用类型定位主配置文件；同时记录可用来创建的模板。</summary>
    private void LocateConfig()
    {
        var root = InstallPath;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        var exeDir = Path.GetDirectoryName(ExecutablePath) ?? root;
        string[] candidates = App.Kind switch
        {
            RuntimeKind.Php => ["php.ini", "php.ini-development", "php.ini-production"],
            RuntimeKind.Nginx => ["conf/nginx.conf", "nginx.conf"],
            RuntimeKind.Redis => ["redis.windows.conf", "redis.conf"],
            RuntimeKind.MySql => ["my.ini", "my.cnf"],
            RuntimeKind.PostgreSql => ["data/postgresql.conf", "postgresql.conf"],
            _ => []
        };
        if (candidates.Length == 0) return;

        var dirs = new[] { exeDir, root }.Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string? found = null;
        foreach (var rel in candidates)
        {
            var file = rel.Replace('/', Path.DirectorySeparatorChar);
            foreach (var dir in dirs)
            {
                var full = Path.Combine(dir, file);
                if (!File.Exists(full)) continue;
                if (found is null) found = full;
                if (!file.Contains("development", StringComparison.OrdinalIgnoreCase) &&
                    !file.Contains("production", StringComparison.OrdinalIgnoreCase)) { found = full; break; }
                ConfigTemplatePath = full;
            }
            if (found is not null && !Path.GetFileName(found).Contains("development", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(found).Contains("production", StringComparison.OrdinalIgnoreCase)) break;
        }
        // 只找到模板时，不把它当成主配置，避免误编辑官方样例
        if (found is not null &&
            (Path.GetFileName(found).Contains("development", StringComparison.OrdinalIgnoreCase) ||
             Path.GetFileName(found).Contains("production", StringComparison.OrdinalIgnoreCase)))
        {
            ConfigTemplatePath = found;
            found = null;
        }
        ConfigPath = found ?? "";
        OnPropertyChanged(nameof(HasConfig));
        OnPropertyChanged(nameof(CanCreateConfig));
        OnPropertyChanged(nameof(ConfigHint));
        OpenConfigCommand.RaiseCanExecuteChanged();
        OpenConfigFolderCommand.RaiseCanExecuteChanged();
        CreateConfigCommand.RaiseCanExecuteChanged();
    }

    /// <summary>配置文件不在面板里铺开，统一交给记事本打开、修改、保存。</summary>
    private void OpenConfig()
    {
        if (!HasConfig || !File.Exists(ConfigPath))
        {
            SetStatus(L.T("配置文件不存在：") + ConfigPath);
            return;
        }
        try
        {
            WatchConfigFile();
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{ConfigPath}\"")
            {
                UseShellExecute = true
            });
            ConfigMessage = L.T("已用记事本打开。修改后在记事本里保存即可；服务类配置需重启对应服务生效。");
            SetStatus(L.T("已用记事本打开 ") + Path.GetFileName(ConfigPath));
        }
        catch (Exception ex)
        {
            ConfigMessage = L.T("打开记事本失败：") + L.T(ex.Message);
            SetStatus(ConfigMessage);
        }
    }

    private void OpenConfigFolder()
    {
        var dir = Path.GetDirectoryName(ConfigPath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            SetStatus(L.T("配置目录不存在：") + dir);
            return;
        }
        try { Process.Start("explorer.exe", $"/select,\"{ConfigPath}\""); }
        catch (Exception ex) { SetStatus(L.T("打开目录失败：") + L.T(ex.Message)); }
    }

    /// <summary>记事本里保存后给一句明确反馈，不必在面板里刷新大段文本。</summary>
    private void WatchConfigFile()
    {
        StopWatching();
        var dir = Path.GetDirectoryName(ConfigPath);
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            _configWatcher = new FileSystemWatcher(dir, Path.GetFileName(ConfigPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true
            };
            _configWatcher.Changed += OnConfigFileChanged;
        }
        catch (Exception ex) { SetStatus(L.T("无法监听配置文件：") + L.T(ex.Message)); }
    }

    private void OnConfigFileChanged(object sender, FileSystemEventArgs e)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            ConfigMessage = L.T($"已检测到配置文件保存（{stamp}）；服务类配置需重启对应服务生效。");
            SetStatus(L.T("配置文件已更新：") + Path.GetFileName(ConfigPath));
        }));
    }

    private void CreateConfig()
    {
        if (string.IsNullOrWhiteSpace(ConfigTemplatePath) || !File.Exists(ConfigTemplatePath)) return;
        var dir = Path.GetDirectoryName(ExecutablePath) ?? InstallPath;
        var target = Path.Combine(dir, App.Kind == RuntimeKind.Php ? "php.ini" : Path.GetFileName(ConfigTemplatePath));
        if (File.Exists(target))
        {
            ConfigPath = target;
            ConfigMessage = L.T("配置文件已存在：") + target;
            RefreshConfigCommands();
            return;
        }
        try
        {
            File.Copy(ConfigTemplatePath, target);
            ConfigPath = target;
            ConfigTemplatePath = "";
            ConfigMessage = L.T("已基于官方模板创建 ") + target + "，现在可以用记事本打开编辑。";
            RefreshConfigCommands();
        }
        catch (Exception ex) { ConfigMessage = L.T("创建配置文件失败：") + L.T(ex.Message); }
    }

    private void RefreshConfigCommands()
    {
        OnPropertyChanged(nameof(HasConfig));
        OnPropertyChanged(nameof(CanCreateConfig));
        OnPropertyChanged(nameof(ConfigHint));
        OpenConfigCommand.RaiseCanExecuteChanged();
        OpenConfigFolderCommand.RaiseCanExecuteChanged();
        CreateConfigCommand.RaiseCanExecuteChanged();
    }

    private void Uninstall()
    {
        var extra = IsImported
            ? L.T("这是本机导入的目录，只会从面板移除登记，不会删除你的文件。")
            : IsTool
                ? L.T("这会从面板卸载该工具并删除桌面快捷方式；若程序装在系统默认位置，程序文件会保留。")
                : L.T("这会删除面板安装的运行时目录；若它是默认版本，剩余版本会自动接任并同步系统 PATH。");
        var answer = MessageBox.Show(
            L.T($"确定要卸载 {DisplayName} 吗？\n\n{extra}"),
            L.T("卸载应用"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        // 先停掉正在使用该版本的站点 / 服务 / PHP-CGI 再删目录，避免文件被占用导致删除失败
        var result = _engine.RemoveRuntime(App.Instance);
        _onChanged?.Invoke();
        MessageBox.Show(L.T(result.Message), L.T("卸载应用"), MessageBoxButton.OK,
            result.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        if (result.Ok) _close();
    }
}

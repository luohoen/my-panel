using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Data;
using MyPanel.Core.Engine;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.ViewModels;

public sealed class RuntimeRow : ObservableObject
{
    private int _installedCount;
    private string _installedVersions = L.T("未安装");
    private string _activeVersion = "—";

    public RuntimeRow(RuntimeDescriptor descriptor) => Descriptor = descriptor;

    public RuntimeDescriptor Descriptor { get; }
    public RuntimeKind Kind => Descriptor.Kind;
    public string Name => Descriptor.Name;
    public string Description => L.T(Descriptor.Description);

    /// <summary>分组头：运行环境按 语言运行时 / Web 服务器 / 数据库，工具软件页按 基础工具 / 包管理器 / 编辑器 / Agent 工具。</summary>
    public string CategoryName => L.T(Descriptor.Category == RuntimeCategory.Tool
        ? KindText.ToolGroupName(Descriptor.ToolGroup)
        : KindText.Category(Descriptor.Category));
    public bool IsDesktopApp => Descriptor.DesktopApp;
    public string Glyph => Descriptor.Kind switch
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

    public int InstalledCount { get => _installedCount; set => Set(ref _installedCount, value); }
    public string InstalledVersions { get => _installedVersions; set => Set(ref _installedVersions, value); }
    public string ActiveVersion { get => _activeVersion; set => Set(ref _activeVersion, value); }
    public bool IsInstalled => InstalledCount > 0;
}

public sealed class RuntimeInstanceItem : ObservableObject
{
    public RuntimeInstanceItem(RuntimeInstance instance, bool active, bool inPath)
    {
        Instance = instance;
        IsActive = active;
        IsInPath = inPath;
    }

    public RuntimeInstance Instance { get; }
    public string Version => Instance.Version;
    public string Path => Instance.ExecutablePath;
    public string Source => Instance.Imported ? L.T("本地导入") : L.T("面板安装");
    public bool IsDesktopApp => RuntimeCatalog.Get(Instance.Kind).DesktopApp;
    public bool IsPhp => Instance.Kind == RuntimeKind.Php;
    public bool IsActive { get; set; }

    /// <summary>该版本是否为默认版本（已写入用户 + 系统 PATH）。</summary>
    public bool IsInPath { get; }

    /// <summary>非默认版本可以「设为默认」；桌面工具不参与 PATH。</summary>
    public bool CanSetDefault => !IsInPath && !IsDesktopApp;

    /// <summary>默认版本可以「移出环境变量」。</summary>
    public bool CanClearPath => IsInPath && !IsDesktopApp;

    public string PathActionText => L.T("移出环境变量");
}

public sealed class RuntimesViewModel : ObservableObject
{
    private readonly PanelEngine _engine;
    private readonly Action<string> _error;
    private readonly bool _toolsOnly;
    private RuntimeRow? _selected;
    private string _versionText = "";
    private string _customUrl = "";
    private string _progressMessage = "准备就绪";
    private string _itemsSignature = "";
    private bool _busy;
    private CancellationTokenSource? _toolRefreshCts;

    /// <summary>基础工具展示顺序：Git 永远排第一位，其次 Cloudflare Tunnel、DBX。</summary>
    private static int ToolSortRank(RuntimeDescriptor descriptor) => descriptor.ToolGroup == ToolGroup.Basic
        ? descriptor.Kind switch
        {
            RuntimeKind.Git => 0,
            RuntimeKind.Cloudflared => 1,
            RuntimeKind.Dbx => 2,
            _ => 9
        }
        : 0;

    public RuntimesViewModel(PanelEngine engine, Action<string> error, bool toolsOnly = false)
    {
        _engine = engine;
        _error = error;
        _toolsOnly = toolsOnly;
        // 运行环境页按「语言运行时 → Web 服务器 → 数据库」分组；
        // 工具软件页只放工具，并按「基础工具 → 包管理器 → 编辑器 → Agent 工具」分组。
        var ordered = RuntimeCatalog.All
            .Where(descriptor => (descriptor.Category == RuntimeCategory.Tool) == toolsOnly)
            .Select((descriptor, index) => (descriptor, index))
            .OrderBy(x => toolsOnly
                ? (int)x.descriptor.ToolGroup
                : (int)x.descriptor.Category)
            // 基础工具固定按「Git → Cloudflare Tunnel → DBX」展示，其余工具保持目录登记顺序
            .ThenBy(x => toolsOnly ? ToolSortRank(x.descriptor) : 0)
            .ThenBy(x => x.index)
            .Select(x => x.descriptor);
        foreach (var descriptor in ordered)
        {
            var row = new RuntimeRow(descriptor) { ActiveVersion = "" };
            Rows.Add(row);
            // 上次获取的在线版本列表已经随 panel.json 持久化，重启后直接用，不重新联网
            IEnumerable<string> initial = _engine.Config.CachedVersions(descriptor.Kind)
                ?? (descriptor.FallbackVersions.Length > 0
                    ? descriptor.FallbackVersions
                    : new[] { descriptor.DefaultVersion });
            VersionsByKind[descriptor.Kind] = new ObservableCollection<string>(initial);
        }
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        RowsView.GroupDescriptions?.Add(new PropertyGroupDescription(nameof(RuntimeRow.CategoryName)));
        _selected = Rows.FirstOrDefault();
        if (_selected is not null)
        {
            Versions.ReplaceWith(VersionsByKind[_selected.Kind]);
            _versionText = Versions.FirstOrDefault() ?? _selected.Descriptor.DefaultVersion;
        }

        FetchVersionsCommand = new AsyncCommand(async () =>
        {
            if (Selected is null) return;
            var kind = Selected.Kind;
            var name = Selected.Name;
            var channel = Selected.Descriptor.VersionChannel;
            Busy = true;
            ProgressMessage = $"正在获取 {name} 最新官方版本（{channel}）…";
            var online = await RuntimeCatalog.TryFetchVersionsAsync(kind);
            if (online is not { Count: > 0 })
            {
                // 在线获取失败：保留当前列表（上次缓存或内置列表），不要把备用列表当成
                // 在线结果写进缓存并刷新时间戳。
                Busy = false;
                ProgressMessage = "获取在线版本列表失败，已保留当前版本列表；请检查网络后重试";
                return;
            }
            IReadOnlyList<string> list = online;
            VersionsByKind[kind] = new ObservableCollection<string>(list);
            Versions.ReplaceWith(list);
            if (list.Count > 0) VersionText = list[0];
            _engine.Config.SetCachedVersions(kind, list);
            _engine.Save();                       // 落盘：退出重进后版本列表仍在
            OnPropertyChanged(nameof(VersionCacheText));
            ProgressMessage = $"已获取并保存 {list.Count} 个版本（{channel}），下次启动直接可用";
            Busy = false;
        }, ex => { Busy = false; _error(ex.Message); });

        InstallCommand = new AsyncCommand(EnqueueToolDownloadAsync, ex => _error(ex.Message));

        PauseDownloadCommand = new RelayCommand(p =>
        {
            if (p is RuntimeDownloadTask task) _engine.Downloads.Pause(task);
        });
        ResumeDownloadCommand = new RelayCommand(p =>
        {
            if (p is RuntimeDownloadTask task) _engine.Downloads.Resume(task);
        });
        CancelDownloadCommand = new RelayCommand(p =>
        {
            if (p is RuntimeDownloadTask task) _engine.Downloads.Cancel(task);
        });
        RemoveDownloadCommand = new RelayCommand(p =>
        {
            if (p is RuntimeDownloadTask task) _engine.Downloads.Remove(task);
        });
        ClearDownloadsCommand = new RelayCommand(() => _engine.Downloads.ClearFinished());
        TogglePathCommand = new RelayCommand(p =>
        {
            if (p is not RuntimeInstanceItem item) return;
            try
            {
                var result = _engine.Runtimes.ClearPathVersion(item.Instance.Kind);
                ProgressMessage = $"{item.Instance.DisplayName} 已移出环境变量 · {result.Summary}";
                _error(result.AllOk ? "" : (result.MachineMessage ?? "系统环境变量写入失败"));
            }
            catch (Exception ex)
            {
                _error($"移出环境变量失败：{ex.Message}");
            }
            Refresh();
        });

        ImportCommand = new RelayCommand(Import);
        DetectCommand = new RelayCommand(() =>
        {
            var count = _engine.Runtimes.DetectInstalled();
            ProgressMessage = count == 0 ? "未发现新的本机运行时" : $"已导入 {count} 个本机运行时";
            Refresh();
        });
        SetActiveCommand = new RelayCommand(p =>
        {
            if (p is not RuntimeInstanceItem item) return;
            try
            {
                // 设为默认 = 把用户 PATH 与系统 PATH 里该应用的所有旧版本目录直接替换成本版本
                var result = _engine.Runtimes.SetActive(item.Instance.Kind, item.Instance.Version);
                ProgressMessage = $"{item.Instance.DisplayName} 已设为默认版本 · {result.Summary}（新开的终端生效）";
                _error(result.AllOk ? "" : (result.MachineMessage ?? "系统环境变量写入失败"));
            }
            catch (Exception ex) { _error($"设置默认版本失败：{ex.Message}"); }
            Refresh();
        });
        RemoveCommand = new AsyncCommand(async p =>
        {
            if (p is not RuntimeInstanceItem item) return;
            var isTool = RuntimeCatalog.Get(item.Instance.Kind).Category == RuntimeCategory.Tool;
            var inPanel = item.Instance.InstallPath.StartsWith(
                _engine.Paths.RuntimesDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
            var message = item.Instance.Imported
                ? L.T($"从面板移除「{item.Instance.DisplayName}」？\n本机目录不会被删除。")
                : !inPanel
                    ? L.T($"确定卸载 {item.Instance.DisplayName} 吗？\n\n")
                      + L.T($"程序目录保留在 {item.Instance.InstallPath}，只从面板移除登记；")
                      + (isTool ? L.T("桌面快捷方式会一并删除。\n") : "")
                      + L.T("如果它是默认版本，会自动把剩余版本设为默认并同步更新系统环境变量。")
                    : L.T($"确定卸载并删除「{item.Instance.DisplayName}」吗？\n\n")
                      + L.T($"将删除运行时目录 {item.Instance.InstallPath} 下的全部文件；")
                      + (isTool ? L.T("桌面快捷方式会一并删除。\n") : "")
                      + L.T("如果它是默认版本，会自动把剩余版本设为默认并同步更新系统环境变量。");
            if (MessageBox.Show(message, L.T("卸载运行时"), MessageBoxButton.YesNo,
                    MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            // 先停掉正在使用这个版本的站点 / 服务 / PHP-CGI，再删目录，避免文件被占用删不干净
            var result = await _engine.RemoveRuntimeAsync(item.Instance).ConfigureAwait(true);
            ProgressMessage = result.Message;
            if (!result.Ok) _error(result.Message); else _error("");
            Refresh();
        });
        OpenHomeCommand = new RelayCommand(() =>
        {
            if (Selected is null) return;
            try { Process.Start(new ProcessStartInfo(Selected.Descriptor.Homepage) { UseShellExecute = true }); }
            catch (Exception ex) { _error(ex.Message); }
        });
        LaunchCommand = new RelayCommand(p =>
        {
            if (Selected is null) return;
            var instance = p is RuntimeInstanceItem item ? item.Instance : _engine.Runtimes.Resolve(Selected.Kind);
            if (instance is null)
            {
                _error($"请先安装 {Selected.Name}");
                return;
            }
            var (ok, message) = ToolLauncher.Launch(instance, _engine.Paths);
            ProgressMessage = message;
            if (!ok) _error(message); else _error("");
        });
        OpenFolderCommand = new RelayCommand(p =>
        {
            if (p is not RuntimeInstanceItem item) return;
            var dir = Path.GetDirectoryName(item.Path);
            if (dir is not null && Directory.Exists(dir))
                try { Process.Start("explorer.exe", dir); } catch { }
        });
        OpenExtensionsCommand = new RelayCommand(p =>
        {
            var php = p is RuntimeInstanceItem item && item.Instance.Kind == RuntimeKind.Php
                ? item.Instance
                : _engine.Runtimes.Resolve(RuntimeKind.Php, string.IsNullOrWhiteSpace(VersionText) ? null : VersionText)
                  ?? _engine.Runtimes.Resolve(RuntimeKind.Php);
            if (php is null)
            {
                _error("请先在「运行环境」安装或导入一个 PHP 版本，然后再管理扩展。");
                return;
            }
            new Views.PhpExtensionsWindow(_engine, php) { Owner = Application.Current.MainWindow }.ShowDialog();
        });
        _engine.Downloads.Changed += OnDownloadsChanged;
        SyncDownloads();
        Refresh();
    }

    public ObservableCollection<RuntimeRow> Rows { get; } = [];
    public ICollectionView RowsView { get; }
    public ObservableCollection<RuntimeInstanceItem> InstalledItems { get; } = [];
    public ObservableCollection<RuntimeDownloadTask> Downloads { get; } = [];
    public ObservableCollection<string> Versions { get; } = [];
    private Dictionary<RuntimeKind, ObservableCollection<string>> VersionsByKind { get; } = [];

    public bool IsToolsPage => _toolsOnly;

    /// <summary>进入工具软件页时刷新当前选中工具的最新版本列表（缓存 10 分钟内不重复联网）。</summary>
    public void RefreshSelectedLatest()
    {
        if (!_toolsOnly || Selected is null) return;
        _ = RefreshToolLatestAsync(Selected.Kind);
    }

    /// <summary>左栏标题：运行环境页为「全部运行时」，工具软件页为「工具软件」。</summary>
    public string ListTitle => L.T(_toolsOnly ? "工具软件" : "全部运行时");

    public string CatalogSummary => _toolsOnly
        ? L.T($"{Rows.Count} 项 · 基础工具 {Rows.Count(r => r.Descriptor.ToolGroup == ToolGroup.Basic)}") +
          L.T($" / 包管理器 {Rows.Count(r => r.Descriptor.ToolGroup == ToolGroup.PackageManager)}") +
          L.T($" / 编辑器 {Rows.Count(r => r.Descriptor.ToolGroup == ToolGroup.Editor)}") +
          L.T($" / Agent 工具 {Rows.Count(r => r.Descriptor.ToolGroup == ToolGroup.Agent)}")
        : L.T($"{Rows.Count} 项 · 语言 {Rows.Count(r => r.Descriptor.Category == RuntimeCategory.Language)}") +
          L.T($" / Web 服务器 {Rows.Count(r => r.Descriptor.Category == RuntimeCategory.WebServer)}") +
          L.T($" / 数据库 {Rows.Count(r => r.Descriptor.Category == RuntimeCategory.Database)}");

    public RuntimeRow? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value) || value is null) return;
            Versions.ReplaceWith(VersionsByKind[value.Kind]);
            VersionText = Versions.FirstOrDefault() ?? value.Descriptor.DefaultVersion;
            OnPropertyChanged(nameof(VersionCacheText));
            OnPropertyChanged(nameof(Note));
            OnPropertyChanged(nameof(VersionChannel));
            OnPropertyChanged(nameof(Description));
            OnPropertyChanged(nameof(Homepage));
            OnPropertyChanged(nameof(IsDesktopApp));
            OnPropertyChanged(nameof(IsInstaller));
            OnPropertyChanged(nameof(ShowPortableDesktopHint));
            OnPropertyChanged(nameof(ShowShortcutHint));
            OnPropertyChanged(nameof(CanLaunch));
            OnPropertyChanged(nameof(IsPhp));
            OnPropertyChanged(nameof(LaunchButtonText));
            Refresh();
            // 工具软件不绑定版本线：选中工具时静默拉取一次官方最新版本列表，避免旧缓存挡住最新版
            if (_toolsOnly && value.Descriptor.Category == RuntimeCategory.Tool)
                _ = RefreshToolLatestAsync(value.Kind);
        }
    }

    /// <summary>
    /// 工具软件永远以官方最新版为准：缓存超过 10 分钟（或从未获取）时，选中后自动在线刷新版本列表。
    /// 只刷新当前选中的工具，且用户手动改过版本号时不覆盖输入；失败时保留原列表。
    /// </summary>
    private async Task RefreshToolLatestAsync(RuntimeKind kind)
    {
        try
        {
            var at = _engine.Config.CachedVersionsAt(kind);
            if (at is { } time && DateTime.Now - time < TimeSpan.FromMinutes(10)) return;

            _toolRefreshCts?.Cancel();
            var cts = new CancellationTokenSource();
            _toolRefreshCts = cts;
            var online = await RuntimeCatalog.TryFetchVersionsAsync(kind, cts.Token);
            if (cts.IsCancellationRequested || online is not { Count: > 0 }) return;
            if (Selected?.Kind != kind) return;

            var previous = VersionsByKind[kind];
            var previousTop = previous.FirstOrDefault();
            var current = VersionText;
            VersionsByKind[kind] = new ObservableCollection<string>(online);
            Versions.ReplaceWith(online);
            // 只有用户还停在旧的默认最新版（或输入为空）时才自动切到新的最新版
            if (string.IsNullOrWhiteSpace(current) ||
                string.Equals(current.Trim(), previousTop, StringComparison.OrdinalIgnoreCase))
                VersionText = online[0];
            _engine.Config.SetCachedVersions(kind, online);
            _engine.Save();
            OnPropertyChanged(nameof(VersionCacheText));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PanelLog.Warn($"Auto refresh tool versions failed for {kind}: {ex.Message}"); }
    }

    public string VersionText { get => _versionText; set => Set(ref _versionText, value); }
    public string CustomUrl { get => _customUrl; set => Set(ref _customUrl, value); }
    public string ProgressMessage { get => L.T(_progressMessage); set => Set(ref _progressMessage, value); }
    public bool Busy { get => _busy; set => Set(ref _busy, value); }

    public bool HasDownloads => Downloads.Count > 0;
    public bool HasFinishedDownloads => Downloads.Any(t => t.IsFinished);

    public string DownloadSummary
    {
        get
        {
            var downloading = Downloads.Count(t => t.State == DownloadState.Downloading);
            var queued = Downloads.Count(t => t.State == DownloadState.Queued);
            var paused = Downloads.Count(t => t.State == DownloadState.Paused);
            var parts = new List<string>();
            if (downloading > 0) parts.Add(L.T($"下载中 {downloading}"));
            if (queued > 0) parts.Add(L.T($"排队 {queued}"));
            if (paused > 0) parts.Add(L.T($"暂停 {paused}"));
            return string.Join(" · ", parts);
        }
    }

    public string VersionChannel => L.T(Selected?.Descriptor.VersionChannel ?? "仅稳定版");

    /// <summary>告诉用户当前下拉框里是上次保存的在线版本，还是内置备用列表。</summary>
    public string VersionCacheText
    {
        get
        {
            if (Selected is null) return "";
            var at = _engine.Config.CachedVersionsAt(Selected.Kind);
            return at is { } time
                ? L.T($"已保存 {time:MM-dd HH:mm} 获取的最新版本，重启后仍可用 · 可点右侧按钮刷新")
                : L.T("当前为内置版本列表 · 点「获取最新版本」拉取官方版本并保存");
        }
    }

    public bool HasNoInstalled => InstalledItems.Count == 0;
    public string Note => L.T(Selected?.Descriptor.Note ?? "");
    public string Description => L.T(Selected?.Descriptor.Description ?? "");
    public string Homepage => Selected?.Descriptor.Homepage ?? "";
    public bool IsDesktopApp => Selected?.Descriptor.DesktopApp ?? false;
    public bool IsInstaller => Selected?.Descriptor.InstallerExe ?? false;
    /// <summary>便携解压型桌面工具的提示（安装器型单独显示安装提示）。</summary>
    public bool ShowPortableDesktopHint => IsDesktopApp && !IsInstaller;
    /// <summary>编辑器 / Agent 工具安装后会创建桌面快捷方式，页面给出提示。</summary>
    public bool ShowShortcutHint => Selected?.Descriptor.CreateDesktopShortcut ?? false;
    public bool IsPhp => Selected?.Kind == RuntimeKind.Php;
    public string LaunchButtonText => Selected is null ? L.T("打开") : L.T($"打开 {Selected.Name}");
    public bool CanLaunch => IsDesktopApp && Selected is not null &&
                             _engine.Runtimes.Resolve(Selected.Kind) is not null;

    public AsyncCommand FetchVersionsCommand { get; }
    public AsyncCommand InstallCommand { get; }
    public RelayCommand PauseDownloadCommand { get; }
    public RelayCommand ResumeDownloadCommand { get; }
    public RelayCommand CancelDownloadCommand { get; }
    public RelayCommand RemoveDownloadCommand { get; }
    public RelayCommand ClearDownloadsCommand { get; }
    public RelayCommand TogglePathCommand { get; }
    public RelayCommand ImportCommand { get; }
    public RelayCommand DetectCommand { get; }
    public RelayCommand SetActiveCommand { get; }
    public AsyncCommand RemoveCommand { get; }
    public RelayCommand OpenHomeCommand { get; }
    public RelayCommand LaunchCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand OpenExtensionsCommand { get; }

    public void RefreshLanguage()
    {
        var selected = Selected;
        foreach (var row in Rows) row.OnPropertyChanged(string.Empty);
        // 分组头（语言运行时 / 数据库 / Web 服务器 / 工具软件）的 Name 来自分组时的
        // CategoryName 快照，必须让分组视图重新分组才会变成新语言。
        RowsView.Refresh();
        if (selected is not null) Selected = selected;
        foreach (var item in InstalledItems) item.OnPropertyChanged(string.Empty);
        foreach (var task in Downloads) task.NotifyLanguageChanged();
        OnPropertyChanged(nameof(ProgressMessage));
        Refresh();
        OnPropertyChanged(string.Empty);
    }

    public void Refresh()
    {
        foreach (var row in Rows)
        {
            var installed = _engine.Runtimes.Installed.Where(r => r.Kind == row.Kind).ToList();
            row.InstalledCount = installed.Count;
            row.InstalledVersions = installed.Count == 0
                ? L.T("未安装")
                : string.Join(" / ", installed.Select(i => i.Version));
            row.ActiveVersion = _engine.Config.ActiveVersion(row.Kind) ?? L.T("自动");
            row.OnPropertyChanged(nameof(RuntimeRow.IsInstalled));
        }
        if (Selected is null) return;
        OnPropertyChanged(nameof(CanLaunch));
        var active = _engine.Config.ActiveVersion(Selected.Kind);
        var pathVersion = _engine.Config.PathVersion(Selected.Kind);
        var signature = string.Join("|", _engine.Runtimes.Installed
            .Where(r => r.Kind == Selected.Kind)
            .Select(r => r.Version + ":" + r.ExecutablePath + ":" + (r.Version == active) + ":" +
                         string.Equals(r.Version, pathVersion, StringComparison.OrdinalIgnoreCase)));
        if (signature == _itemsSignature) return;
        _itemsSignature = signature;
        InstalledItems.ReplaceWith(_engine.Runtimes.Installed
            .Where(r => r.Kind == Selected.Kind)
            .Select(r => new RuntimeInstanceItem(r, r.Version == active,
                string.Equals(r.Version, pathVersion, StringComparison.OrdinalIgnoreCase))));
        OnPropertyChanged(nameof(HasNoInstalled));
    }

    private void OnDownloadsChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            SyncDownloads();
            Refresh();
        }));
    }

    /// <summary>把下载中心的任务同步到界面集合（只在 UI 线程调用）；工具软件页只显示工具类任务。</summary>
    private void SyncDownloads()
    {
        var tasks = _engine.Downloads.Tasks;
        static bool IsTool(RuntimeKind kind) => RuntimeCatalog.Get(kind).Category == RuntimeCategory.Tool;
        foreach (var task in tasks)
            if (IsTool(task.Kind) == _toolsOnly && !Downloads.Contains(task)) Downloads.Add(task);
        for (var i = Downloads.Count - 1; i >= 0; i--)
            if (!tasks.Contains(Downloads[i]) || IsTool(Downloads[i].Kind) != _toolsOnly) Downloads.RemoveAt(i);
        OnPropertyChanged(nameof(HasDownloads));
        OnPropertyChanged(nameof(HasFinishedDownloads));
        OnPropertyChanged(nameof(DownloadSummary));
    }

    /// <summary>工具软件页点「下载安装」前先在线确认一次最新版，避免旧缓存导致装到旧版或解析不到地址。</summary>
    private async Task EnqueueToolDownloadAsync()
    {
        if (Selected is null || string.IsNullOrWhiteSpace(VersionText)) return;
        if (_toolsOnly && string.IsNullOrWhiteSpace(CustomUrl))
        {
            var kind = Selected.Kind;
            var online = await RuntimeCatalog.TryFetchVersionsAsync(kind);
            if (Selected?.Kind != kind) return;
            if (online is { Count: > 0 })
            {
                var previousTop = Versions.FirstOrDefault();
                var current = VersionText.Trim();
                VersionsByKind[kind] = new ObservableCollection<string>(online);
                Versions.ReplaceWith(online);
                // 用户没手动改过版本号（还是旧缓存的默认最新版）时，自动改用刚拉到的官方最新版
                if (string.IsNullOrWhiteSpace(current) ||
                    string.Equals(current, previousTop, StringComparison.OrdinalIgnoreCase))
                    VersionText = online[0];
                _engine.Config.SetCachedVersions(kind, online);
                _engine.Save();
                OnPropertyChanged(nameof(VersionCacheText));
            }
        }
        EnqueueDownload();
    }

    private void EnqueueDownload()
    {
        if (Selected is null || string.IsNullOrWhiteSpace(VersionText)) return;
        var task = _engine.Downloads.Enqueue(Selected.Kind, VersionText.Trim(),
            string.IsNullOrWhiteSpace(CustomUrl) ? null : CustomUrl.Trim());
        SyncDownloads();
        ProgressMessage = $"{task.DisplayName} 已开始下载安装";
        _error("");
    }

    private void Import()
    {
        if (Selected is null) return;
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = L.T($"选择 {Selected.Name} 的安装根目录（应包含 {Path.GetFileName(Selected.Descriptor.Executable)}）"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        try
        {
            var instance = _engine.Runtimes.Import(Selected.Kind, "", dialog.SelectedPath);
            ProgressMessage = $"已导入 {instance.DisplayName}";
            _error("");
            Refresh();
        }
        catch (Exception ex)
        {
            ProgressMessage = "导入失败：" + ex.Message;
            _error(ex.Message);
        }
    }
}

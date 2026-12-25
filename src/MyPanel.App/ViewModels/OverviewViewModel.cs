using System.Collections.ObjectModel;
using System.Windows;
using MyPanel.Core.Engine;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.ViewModels;

/// <summary>「已安装的应用」里的一个分类分组：语言运行时 / 数据库 / 工具软件。</summary>
public sealed class AppGroup : ObservableObject
{
    public AppGroup(RuntimeCategory category, IEnumerable<InstalledApp> apps)
    {
        Category = category;
        Apps.ReplaceWith(apps);
    }

    public RuntimeCategory Category { get; }
    public string Name => L.T(KindText.Category(Category));
    public ObservableCollection<InstalledApp> Apps { get; } = [];
    public int Count => Apps.Count;
    public void NotifyCount() => OnPropertyChanged(nameof(Count));
}

/// <summary>
/// 总览：顶部四个统计卡片 + 下半部分按分类分组的「已安装的应用」卡片网格。
/// 服务类应用卡片额外显示运行状态与一键启停按钮；PHP 等语言运行时与桌面工具不需要常驻进程。
/// </summary>
public sealed class OverviewViewModel : ObservableObject
{
    private readonly PanelEngine _engine;
    private readonly MainViewModel _main;
    private int _totalSites;
    private int _runningSites;
    private int _runningServices;
    private int _installedRuntimes;
    private string _appsSignature = "\u0001";   // 保证首次一定重建集合

    public OverviewViewModel(PanelEngine engine, MainViewModel main)
    {
        _engine = engine;
        _main = main;
        NavigateCommand = main.NavigateCommand;
        OpenAppCommand = new RelayCommand(p =>
        {
            if (p is not InstalledApp app) return;
            var window = new Views.AppDetailWindow(engine, app.Instance, Refresh)
            {
                Owner = Application.Current.MainWindow
            };
            window.ShowDialog();
            Refresh();
        });
        ToggleAppCommand = new AsyncCommand(async p =>
        {
            if (p is not InstalledApp app || !app.IsService) return;
            var kind = InstalledApp.ServiceKindOf(app.Kind);
            if (kind is null) return;

            if (app.IsRunning) await _engine.StopServiceAsync(kind.Value);
            else await _engine.StartServiceAsync(kind.Value);

            app.ServiceState = _engine.ServiceState(kind.Value);
            Refresh();
            _main.SyncRunState();           // 页头切换按钮立刻跟着变
            await _main.RefreshAsync();
        }, ex => _main.ReportError(ex));
        Refresh();
    }

    public ObservableCollection<InstalledApp> InstalledApps { get; } = [];
    public ObservableCollection<AppGroup> AppGroups { get; } = [];
    public RelayCommand NavigateCommand { get; }
    public RelayCommand OpenAppCommand { get; }
    public AsyncCommand ToggleAppCommand { get; }

    public int TotalSites { get => _totalSites; set => Set(ref _totalSites, value); }
    public int RunningSites { get => _runningSites; set => Set(ref _runningSites, value); }
    public int RunningServices { get => _runningServices; set => Set(ref _runningServices, value); }
    public int InstalledRuntimes { get => _installedRuntimes; set => Set(ref _installedRuntimes, value); }

    public int AppsCount => InstalledApps.Count;
    public bool HasNoApps => AppsCount == 0;

    public void RefreshLanguage()
    {
        foreach (var app in InstalledApps) app.OnPropertyChanged(string.Empty);
        foreach (var group in AppGroups) group.OnPropertyChanged(string.Empty);
        Refresh();
        OnPropertyChanged(string.Empty);
    }

    public void Refresh()
    {
        var cfg = _engine.Config;
        TotalSites = cfg.Sites.Count;
        RunningSites = cfg.Sites.Count(s => _engine.SiteState(s) == RunState.Running);
        RunningServices = ServiceCatalog.All.Count(k => _engine.ServiceState(k) == RunState.Running);
        InstalledRuntimes = _engine.Runtimes.Installed.Count;

        var list = _engine.Runtimes.Installed
            .OrderBy(r => (int)RuntimeCatalog.Get(r.Kind).Category)
            .ThenBy(r => r.Kind)
            .ThenByDescending(r => r.Version, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var signature = string.Join("|", list.Select(r =>
            $"{r.Kind}:{r.Version}:{r.ExecutablePath}:{r.Imported}"));

        if (signature != _appsSignature)
        {
            _appsSignature = signature;
            var apps = list.Select(r =>
                new InstalledApp(r, _engine.Runtimes.IsPathVersion(r), ServiceStateOf(r))).ToList();
            InstalledApps.ReplaceWith(apps);
            AppGroups.ReplaceWith(apps.GroupBy(a => a.Category)
                .OrderBy(g => (int)g.Key)
                .Select(g => new AppGroup(g.Key, g)));
            foreach (var group in AppGroups) group.NotifyCount();
            OnPropertyChanged(nameof(AppsCount));
            OnPropertyChanged(nameof(HasNoApps));
        }
        else
        {
            // 每 2 秒刷新一次，集合不变时只更新状态，避免卡片闪烁 / 丢焦点
            foreach (var app in InstalledApps)
            {
                app.IsDefault = _engine.Runtimes.IsPathVersion(app.Instance);
                var state = ServiceStateOf(app.Instance);
                if (state is not null) app.ServiceState = state.Value;
            }
        }

        ApplyUpdateBadges();
    }

    /// <summary>
    /// 总览卡片上的「可更新」提示。只用上次保存的版本列表计算，不联网；
    /// 精确检查与更新都在「应用详情」里按当前这一个版本做。跨大版本不会出现在这里。
    /// </summary>
    private void ApplyUpdateBadges()
    {
        Dictionary<string, string> updates;
        try
        {
            updates = _engine.Runtimes.PlanUpdatesFromCache()
                .Where(u => u.HasUpdate)
                .ToDictionary(u => u.Key, u => u.LatestVersion!);
        }
        catch { return; }

        foreach (var app in InstalledApps)
        {
            var key = RuntimeUpdatePlanner.KeyOf(app.Kind, app.Version);
            if (updates.TryGetValue(key, out var latest))
            {
                var isTool = RuntimeCatalog.Get(app.Kind).Category == RuntimeCategory.Tool;
                app.UpdateBadge = L.T("可更新");
                app.UpdateTip = isTool
                    ? L.T($"可更新到 {latest}") + L.T("（工具软件可直接更新到官方最新版本）")
                    : L.T($"可更新到 {latest}（只做 {RuntimeVersionRules.CompatibilityLine(app.Version)} 版本线内的补丁更新，不会跨大版本）");
            }
            else
            {
                app.UpdateBadge = "";
                app.UpdateTip = "";
            }
        }
    }

    private RunState? ServiceStateOf(RuntimeInstance instance)
    {
        var kind = InstalledApp.ServiceKindOf(instance.Kind);
        return kind is null ? null : _engine.ServiceState(kind.Value);
    }
}

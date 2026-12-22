using System.Diagnostics;
using System.Text;
using System.Windows;
using MyPanel.Core.Engine;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private readonly PanelEngine _engine;
    private readonly Action<string> _error;
    private int _httpPort;
    private int _phpCgiBasePort;
    private int _sitePortBase;
    private bool _autoStartServices;
    private bool _autoSyncHosts;
    private string _updateFeedUrl;
    private int _languageIndex;

    public SettingsViewModel(PanelEngine engine, Action<string> error)
    {
        _engine = engine;
        _error = error;
        _httpPort = engine.Config.HttpPort;
        _phpCgiBasePort = engine.Config.PhpCgiBasePort;
        _sitePortBase = engine.Config.SitePortBase;
        _autoStartServices = engine.Config.AutoStartServices;
        _autoSyncHosts = engine.Config.AutoSyncHosts;
        _updateFeedUrl = engine.Config.UpdateFeedUrl;
        // 0 = 跟随系统，1 = 中文，2 = 英文
        _languageIndex = engine.Config.Language?.Trim().ToLowerInvariant() switch
        {
            "zh" or "zh-cn" or "中文" => 1,
            "en" or "en-us" or "english" or "英文" => 2,
            _ => 0
        };

        SaveCommand = new RelayCommand(Save);
        OpenDataFolderCommand = new RelayCommand(() => Open(_engine.Paths.Root));
        OpenConfigCommand = new RelayCommand(() =>
        {
            if (File.Exists(_engine.Paths.ConfigFile))
                try { Process.Start("notepad.exe", _engine.Paths.ConfigFile); } catch (Exception ex) { _error(ex.Message); }
        });
        ChangeRootCommand = new RelayCommand(ChangeRoot);
        ExportCommand = new RelayCommand(Export);
        SyncHostsCommand = new RelayCommand(() => HostsMessage = L.T(_engine.SyncHostsNow()));
        OpenHostsFolderCommand = new RelayCommand(() =>
        {
            var dir = Path.GetDirectoryName(HostsFile.HostsPath);
            if (dir is not null) Open(dir);
        });
        OpenPathCommand = new RelayCommand(p => { if (p is string path) Open(path); });
    }

    public int HttpPort { get => _httpPort; set => Set(ref _httpPort, value); }
    public int PhpCgiBasePort { get => _phpCgiBasePort; set => Set(ref _phpCgiBasePort, value); }
    public int SitePortBase { get => _sitePortBase; set => Set(ref _sitePortBase, value); }
    public bool AutoStartServices { get => _autoStartServices; set => Set(ref _autoStartServices, value); }
    public bool AutoSyncHosts { get => _autoSyncHosts; set => Set(ref _autoSyncHosts, value); }

    /// <summary>显示语言：0 跟随系统 / 1 中文 / 2 英文。选择即生效，不必等「保存设置」。</summary>
    public int LanguageIndex
    {
        get => _languageIndex;
        set
        {
            if (!Set(ref _languageIndex, value)) return;
            var mode = value switch { 1 => "zh", 2 => "en", _ => "" };
            _engine.Config.Language = mode;
            _engine.Save();
            L.Apply(mode);
            TranslationSource.Instance.Refresh();
        }
    }

    /// <summary>更新清单地址，留空则用安装目录下的 update.json 或官方默认地址。</summary>
    public string UpdateFeedUrl { get => _updateFeedUrl; set => Set(ref _updateFeedUrl, value); }

    private string _hostsMessage = L.T("尚未同步（新建站点时会自动写入，也可点「立即同步」）");

    /// <summary>最近一次手动同步 hosts 的结果。</summary>
    public string HostsMessage { get => _hostsMessage; set => Set(ref _hostsMessage, value); }

    /// <summary>语言切换后刷新 hosts 状态文案。</summary>
    public void RefreshLanguage()
    {
        var last = _engine.LastHostsMessage;
        HostsMessage = string.IsNullOrWhiteSpace(last)
            ? L.T("尚未同步（新建站点时会自动写入，也可点「立即同步」）")
            : L.T(last);
        OnPropertyChanged(string.Empty);
    }

    public string DataRoot => _engine.Paths.Root;
    public string BinDir => _engine.Paths.AppDir;
    public string RuntimeDir => _engine.Paths.RuntimesDir;
    public string WwwDir => _engine.Paths.WwwDir;
    public string DbDir => _engine.Paths.DataDir;
    public string LogsDir => _engine.Paths.LogsDir;
    public string ConfigPath => _engine.Paths.ConfigFile;
    public string OsVersion => $"Windows {Environment.OSVersion.Version}";
    public string ConfigSchema => $"panel.json · schema v{_engine.Config.SchemaVersion}";

    public RelayCommand SaveCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }
    public RelayCommand OpenConfigCommand { get; }
    public RelayCommand ChangeRootCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand SyncHostsCommand { get; }
    public RelayCommand OpenHostsFolderCommand { get; }
    public RelayCommand OpenPathCommand { get; }

    private void Save()
    {
        foreach (var port in new[] { HttpPort, PhpCgiBasePort, SitePortBase })
        {
            if (port is < 1 or > 65535)
            {
                MessageBox.Show(L.T("端口需要在 1 ~ 65535 之间。"), "MyPanel", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        var syncWasOff = !_engine.Config.AutoSyncHosts;
        _engine.Config.HttpPort = HttpPort;
        _engine.Config.Service(ServiceKind.Nginx).Port = HttpPort;
        _engine.Config.PhpCgiBasePort = PhpCgiBasePort;
        _engine.Config.SitePortBase = SitePortBase;
        _engine.Config.AutoStartServices = AutoStartServices;
        _engine.Config.AutoSyncHosts = AutoSyncHosts;
        _engine.Config.UpdateFeedUrl = UpdateFeedUrl?.Trim() ?? "";
        // 语言在 LanguageIndex 的 setter 里已即时应用并写盘，这里不再重复处理。
        // 端口基准 / 对外端口变化后，各站点的 FastCGI 端口、应用端口与独立访问端口都要重算
        _engine.NormalizePhpPorts();
        _engine.NormalizeSitePorts();
        _engine.NormalizeSiteAccessPorts();
        _engine.Save();
        _engine.RegenerateNginx(true);
        if (AutoSyncHosts && syncWasOff) HostsMessage = L.T(_engine.SyncHostsNow());
        MessageBox.Show(
            L.T("设置已保存，Nginx 配置已重建。\n端口变更后请重启对应服务。"),
            "MyPanel", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ChangeRoot()
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = L.T("选择新的数据根目录（运行时、站点、数据库数据都会迁移到这里）"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        try
        {
            PanelPaths.SetRoot(dialog.SelectedPath);
            MessageBox.Show(L.T($"数据目录已切换为：\n{dialog.SelectedPath}\n\n请重启 MyPanel 后生效（原有文件不会自动迁移）。"),
                "MyPanel", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { _error(ex.Message); }
    }

    private void Export()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = L.T("导出面板配置"),
            FileName = "mypanel-config.json",
            Filter = L.T("JSON 文件|*.json|所有文件|*.*")
        };
        if (dialog.ShowDialog() != true) return;
        try { File.WriteAllText(dialog.FileName, _engine.Store.Export(_engine.Config), Encoding.UTF8); }
        catch (Exception ex) { _error(ex.Message); }
    }

    private void Open(string path)
    {
        try { Process.Start("explorer.exe", path); }
        catch (Exception ex) { _error(ex.Message); }
    }
}

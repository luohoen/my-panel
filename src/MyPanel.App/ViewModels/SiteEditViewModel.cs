using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using MyPanel.Core.Engine;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.ViewModels;

public sealed record KindOption(SiteKind Kind, string Label);

public sealed class SiteEditViewModel : ObservableObject
{
    private readonly PanelEngine _engine;
    private readonly string _siteId;
    private SiteKind _kind;
    private string _name = "";
    private string _domains = "";
    private string _rootPath = "";
    private string _runtimeVersion = "";
    private string _entryPoint = "";
    private string _startCommand = "";
    private string _environmentText = "";
    private int _listenPort;
    private bool _autoStart;
    private bool _enabled = true;
    private bool _createSample = true;
    private string _rewritePreset = RewritePresets.DefaultKey;
    private string _rewriteRules = "";
    private string _customRewriteRules = RewritePresets.CustomTemplate;
    private string _rewriteStatus = "";

    public SiteEditViewModel(SiteDefinition site, PanelEngine engine, bool isNew)
    {
        _engine = engine;
        _siteId = site.Id;
        IsNew = isNew;
        _kind = site.Kind;
        _name = site.Name;
        _domains = site.Domains;
        _rootPath = site.RootPath;
        _runtimeVersion = site.RuntimeVersion;
        _entryPoint = site.EntryPoint;
        _startCommand = site.StartCommand;
        _environmentText = site.EnvironmentText;
        _listenPort = site.ListenPort > 0 ? site.ListenPort : engine.NextSitePort();
        _autoStart = site.AutoStart;
        _enabled = site.Enabled;
        _createSample = isNew;

        _rewritePreset = RewritePresets.Normalize(site.RewritePreset);
        _customRewriteRules = string.IsNullOrWhiteSpace(site.RewriteRules)
            ? RewritePresets.CustomTemplate
            : site.RewriteRules;
        _rewriteRules = _rewritePreset == RewritePresets.CustomKey
            ? LoadCustomRules()
            : DisplayForPreset(_rewritePreset);

        Kinds = Enum.GetValues<SiteKind>()
            .Select(k => new KindOption(k, L.T(KindText.Site(k)))).ToList();
        RebuildVersions();
        BrowseCommand = new RelayCommand(Browse);
        ResetCommand = new RelayCommand(() =>
        {
            StartCommand = Scaffold.DefaultCommand(Kind);
            EntryPoint = Scaffold.DefaultEntry(Kind);
        });
        // 自定义规则文件是用户可直接用记事本编辑的唯一真相：先把文本框内容落盘再打开，
        // 用户改完点「从文件读回」即可把修改同步回文本框，保存站点后由面板重建并 reload Nginx。
        EditRewriteCommand = new RelayCommand(() =>
        {
            try
            {
                Directory.CreateDirectory(_engine.Paths.RewriteDir);
                File.WriteAllText(RewritePath, RewriteRules ?? "", new UTF8Encoding(false));
                Process.Start("notepad.exe", RewritePath);
                RewriteStatus = L.T("已用记事本打开规则文件；改完保存后点「从文件读回」。");
            }
            catch (Exception ex) { RewriteStatus = L.T("打开记事本失败：") + L.T(ex.Message); }
        });
        ReadRewriteCommand = new RelayCommand(() =>
        {
            try
            {
                if (!File.Exists(RewritePath)) { RewriteStatus = L.T("规则文件还不存在，请先点「记事本编辑」。"); return; }
                RewriteRules = File.ReadAllText(RewritePath);
                _customRewriteRules = RewriteRules;
                RewriteStatus = L.T("已读回规则文件，保存站点后生效。");
            }
            catch (Exception ex) { RewriteStatus = L.T("读取规则文件失败：") + L.T(ex.Message); }
        });
    }

    public bool IsNew { get; }
    public IReadOnlyList<KindOption> Kinds { get; }
    public ObservableCollection<string> Versions { get; } = [];
    public RelayCommand BrowseCommand { get; }
    public RelayCommand ResetCommand { get; }
    public RelayCommand EditRewriteCommand { get; }
    public RelayCommand ReadRewriteCommand { get; }

    // ---------- Nginx 伪静态 ----------
    public IReadOnlyList<RewritePreset> RewriteOptions => RewritePresets.All;

    /// <summary>每个站点自己的规则文件，用户可以直接用记事本改。</summary>
    public string RewritePath => _engine.Paths.RewriteFile(_siteId);

    public string RewritePreset
    {
        get => _rewritePreset;
        set
        {
            var previous = _rewritePreset;
            if (!Set(ref _rewritePreset, RewritePresets.Normalize(value))) return;
            if (previous == RewritePresets.CustomKey) _customRewriteRules = RewriteRules;
            RewriteRules = _rewritePreset == RewritePresets.CustomKey
                ? LoadCustomRules()
                : DisplayForPreset(_rewritePreset);
            RewriteStatus = "";
            OnPropertyChanged(nameof(IsCustomRewrite));
            OnPropertyChanged(nameof(RewriteHint));
        }
    }

    /// <summary>自定义时可编辑；预设时作为只读预览展示将要生成的规则。</summary>
    public string RewriteRules { get => _rewriteRules; set => Set(ref _rewriteRules, value); }

    public bool IsCustomRewrite => _rewritePreset == RewritePresets.CustomKey;
    public string RewriteHint => L.T(RewritePresets.Find(_rewritePreset).Hint);
    public string RewriteStatus { get => _rewriteStatus; private set => Set(ref _rewriteStatus, value); }

    private string LoadCustomRules()
    {
        try { return File.Exists(RewritePath) ? File.ReadAllText(RewritePath) : _customRewriteRules; }
        catch { return _customRewriteRules; }
    }

    private static string DisplayForPreset(string key)
    {
        var preset = RewritePresets.Find(key);
        return string.IsNullOrWhiteSpace(preset.Rules) ? preset.Hint : preset.Rules;
    }

    public SiteKind Kind
    {
        get => _kind;
        set
        {
            if (!Set(ref _kind, value)) return;
            OnPropertyChanged(nameof(IsDynamic));
            OnPropertyChanged(nameof(IsPhp));
            OnPropertyChanged(nameof(CommandHint));
            OnPropertyChanged(nameof(DefaultRootText));
            RebuildVersions();
            if (IsNew)
            {
                StartCommand = Scaffold.DefaultCommand(value);
                EntryPoint = Scaffold.DefaultEntry(value);
            }
        }
    }

    public bool IsDynamic => Kind != SiteKind.Static;
    public bool IsPhp => Kind == SiteKind.Php;

    public string CommandHint => Kind switch
    {
        SiteKind.Python => L.T("示例：python.exe server.py，或用 {exe} {port} {root} {entry} 占位符自定义"),
        SiteKind.NodeJs => L.T("示例：{exe} \"{entry}\"，环境变量 PORT 会自动注入"),
        SiteKind.Go => L.T("示例：{exe} run .  （首次启动会编译，请稍候）"),
        SiteKind.Java => L.T("示例：{exe} \"Server.java\"（JDK 11+ 可直接运行单个 .java 文件）"),
        SiteKind.Php => L.T("PHP 站点由 php-cgi.exe FastCGI 托管，无需启动命令"),
        _ => L.T("静态站点由 Nginx 直接读取站点根目录")
    };

    public string DefaultRootText => string.IsNullOrWhiteSpace(RootPath)
        ? Scaffold.DefaultRoot(_engine.Paths, string.IsNullOrWhiteSpace(Name) ? "site" : Name)
        : RootPath;

    public string DefaultRootHint => L.T($"留空则使用：{DefaultRootText}");

    public string Name { get => _name; set { if (Set(ref _name, value)) { OnPropertyChanged(nameof(DefaultRootText)); OnPropertyChanged(nameof(DefaultRootHint)); } } }
    public string Domains { get => _domains; set => Set(ref _domains, value); }
    public string RootPath { get => _rootPath; set { if (Set(ref _rootPath, value)) { OnPropertyChanged(nameof(DefaultRootText)); OnPropertyChanged(nameof(DefaultRootHint)); } } }
    public string RuntimeVersion { get => _runtimeVersion; set => Set(ref _runtimeVersion, value); }
    public string EntryPoint { get => _entryPoint; set => Set(ref _entryPoint, value); }
    public string StartCommand { get => _startCommand; set => Set(ref _startCommand, value); }
    public string EnvironmentText { get => _environmentText; set => Set(ref _environmentText, value); }
    public int ListenPort { get => _listenPort; set => Set(ref _listenPort, value); }
    public bool AutoStart { get => _autoStart; set => Set(ref _autoStart, value); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public bool CreateSample { get => _createSample; set => Set(ref _createSample, value); }

    private void RebuildVersions()
    {
        var runtime = Kind switch
        {
            SiteKind.Php => RuntimeKind.Php,
            SiteKind.Python => RuntimeKind.Python,
            SiteKind.NodeJs => RuntimeKind.NodeJs,
            SiteKind.Go => RuntimeKind.Go,
            SiteKind.Java => RuntimeKind.Java,
            _ => (RuntimeKind?)null
        };
        Versions.Clear();
        Versions.Add(L.T("自动选择（最新已安装）"));
        if (runtime is { } r)
            foreach (var v in _engine.Runtimes.Installed.Where(x => x.Kind == r).Select(x => x.Version).Distinct())
                Versions.Add(v);
    }

    private void Browse()
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = L.T("选择站点根目录"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (!string.IsNullOrWhiteSpace(DefaultRootText) && Directory.Exists(DefaultRootText))
            dialog.SelectedPath = DefaultRootText;
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            RootPath = dialog.SelectedPath;
    }

    public SiteDefinition ToDefinition(SiteDefinition original)
    {
        original.Name = string.IsNullOrWhiteSpace(Name) ? L.T("未命名站点") : Name.Trim();
        original.Kind = Kind;
        original.Domains = string.IsNullOrWhiteSpace(Domains) ? "localhost" : Domains.Trim();
        original.RootPath = string.IsNullOrWhiteSpace(RootPath) ? DefaultRootText : RootPath.Trim();
        original.ListenPort = ListenPort;
        original.RuntimeVersion = RuntimeVersion == L.T("自动选择（最新已安装）") ? "" : RuntimeVersion;
        original.EntryPoint = EntryPoint;
        original.StartCommand = StartCommand;
        original.EnvironmentText = EnvironmentText;
        original.RewritePreset = RewritePreset;
        original.RewriteRules = IsCustomRewrite ? (RewriteRules ?? "") : "";
        original.AutoStart = AutoStart;
        original.Enabled = Enabled;
        if (IsCustomRewrite)
        {
            // 以文本框为准写盘：GenerateAll 对 custom 会保留文件内容，
            // 这样「窗口保存」和「记事本编辑」两条路径不会互相覆盖。
            try
            {
                Directory.CreateDirectory(_engine.Paths.RewriteDir);
                File.WriteAllText(_engine.Paths.RewriteFile(original.Id), original.RewriteRules,
                    new UTF8Encoding(false));
            }
            catch (Exception ex) { PanelLog.Warn($"Failed to write site rewrite rules: {L.En(ex.Message)}"); }
        }
        return original;
    }
}

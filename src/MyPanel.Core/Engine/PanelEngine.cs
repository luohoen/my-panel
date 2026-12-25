using System.Diagnostics;
using System.Text;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.Core.Engine;

/// <summary>
/// 面板总控：站点 / 服务 / 进程的编排中心。
/// UI 只与此类交互，所有子进程都通过 ManagedProcess 托管。
/// </summary>
public sealed class PanelEngine
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ManagedProcess> _processes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _ports = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RunState> _snapshot = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>每个后台服务当前实际在跑的运行时版本（切换默认版本后停服务要用对版本的 CLI）。</summary>
    private readonly Dictionary<ServiceKind, string> _serviceVersions = new();

    /// <summary>上次同步「软件内自更新」版本的时间戳（避免每 2 秒轮询都去读所有工具 exe 的版本信息）。</summary>
    private long _lastVersionSync;
    /// <summary>启动时清理一次旧版卸载遗留的控制面板条目。</summary>
    private bool _staleUninstallChecked;

    public PanelPaths Paths { get; }
    public PanelConfig Config { get; }
    public ConfigStore Store { get; }
    public RuntimeManager Runtimes { get; }
    public TunnelService Tunnel { get; }
    public DownloadCenter Downloads { get; }
    public NginxConfigWriter NginxConf { get; }
    public PhpExtensionManager PhpExtensions { get; }
    public UpdateService Updates { get; }

    public string? LastError { get; private set; }

    /// <summary>最近一次 hosts 同步结果（成功/失败提示），供 UI 展示。</summary>
    public string LastHostsMessage { get; private set; } = "";

    /// <summary>最近一次更新后的用户包同步结果（PHP 扩展 / pip / npm / Rust），供更新完成弹窗展示。</summary>
    public string LastPackageSyncMessage { get; private set; } = "";

    public event Action? Changed;

    private PanelEngine(PanelPaths paths, ConfigStore store, PanelConfig config)
    {
        Paths = paths;
        Store = store;
        Config = config;
        Runtimes = new RuntimeManager(paths, config, Save);
        Tunnel = new TunnelService(this);
        Tunnel.Changed += () => Changed?.Invoke();
        Downloads = new DownloadCenter(this, paths);
        NginxConf = new NginxConfigWriter(paths, config);
        PhpExtensions = new PhpExtensionManager(paths);
        Updates = new UpdateService(paths, () => config.UpdateFeedUrl);
    }

    public static PanelEngine Create()
    {
        var paths = PanelPaths.Discover();
        // 先接好日志，Ensure() 里的目录自愈/清理记录才能落盘
        PanelLog.Configure(paths.LogsDir);
        paths.Ensure();
        // 安装版首次运行：把旧版写在用户目录的数据搬到安装目录
        PanelPaths.MigrateLegacy(paths);
        var store = new ConfigStore(paths);
        var config = store.Load();
        var engine = new PanelEngine(paths, store, config);
        // 老版本把「随面板启动」默认设成 false，启动后只拉起勾了自启的站点（顺带一个 Nginx），
        // 而用户要的是「打开程序就等价于一键启动」。升级时只自动打开这一次，
        // 之后用户在设置里关掉也不会被翻回来。
        if (!config.AutoStartMigrated)
        {
            config.AutoStartMigrated = true;
            config.AutoStartServices = true;
            PanelLog.Info("Auto-start on panel launch enabled (can be disabled in Settings)");
            store.Save(config);
        }
        // 旧配置里所有 PHP 站点可能都挂着同一个（默认版本的）CGI 端口，
        // 启动时按各自绑定的版本重算一次，无需用户手工改 panel.json
        var migrated = engine.NormalizePhpPorts();
        migrated |= engine.NormalizeSitePorts();
        migrated |= engine.NormalizeSiteAccessPorts();
        if (migrated) store.Save(config);
        // 首次运行先落盘一份默认配置，方便用户直接查看 / 编辑 panel.json
        if (!File.Exists(paths.ConfigFile)) store.Save(config);
        Scaffold.EnsureDefaultSite(paths);
        engine.NginxConf.GenerateAll();
        // 首次运行/升级后核对一次 hosts，保证内置示例站点也能直接用域名访问
        engine.SyncHostsQuiet();
        PanelLog.Info($"MyPanel started; data folder: {paths.Root}");
        return engine;
    }

    public void Save()
    {
        Store.Save(Config);
        Changed?.Invoke();
    }

    /// <summary>隧道状态变化时通知界面（由 TunnelService 调用）。</summary>
    internal void NotifyTunnelChanged() => Changed?.Invoke();

    public void RegenerateNginx(bool reload = true)
    {
        NginxConf.GenerateAll();
        if (reload) _ = ReloadNginxAsync();
        Changed?.Invoke();
    }

    // ---------- 键与状态 ----------
    public static string SvcKey(ServiceKind kind) => "svc-" + kind.ToString().ToLowerInvariant();
    public static string SiteKey(SiteDefinition site) => "site-" + site.Id;
    public static string PhpKey(string version) => "phpcgi-" + PanelPaths.Sanitize(version);

    private ManagedProcess GetOrCreate(string key, string title)
    {
        lock (_gate)
        {
            if (!_processes.TryGetValue(key, out var p))
            {
                p = new ManagedProcess(key, title);
                p.Changed += _ => Changed?.Invoke();
                _processes[key] = p;
            }
            return p;
        }
    }

    public RunState GetState(string key)
    {
        lock (_gate) return _snapshot.TryGetValue(key, out var s) ? s : RunState.Stopped;
    }

    public RunState ServiceState(ServiceKind kind) => GetState(SvcKey(kind));

    public RunState SiteState(SiteDefinition site)
    {
        if (!site.Enabled) return RunState.Stopped;
        if (site.Kind == SiteKind.Static) return GetState(SvcKey(ServiceKind.Nginx));
        return GetState(SiteKey(site));
    }

    public string LogPath(string key)
    {
        lock (_gate)
            return _processes.TryGetValue(key, out var p) && p.LogFile.Length > 0
                ? p.LogFile
                : Paths.LogFile(key);
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (!_staleUninstallChecked)
        {
            _staleUninstallChecked = true;
            try { WindowsUninstallEntries.CleanupStaleUnder(Paths.RuntimesDir); }
            catch (Exception ex) { PanelLog.Warn($"Failed to clean stale uninstall entries: {ex.Message}"); }
        }
        // 编辑器 / Agent 工具可能在自己的软件里完成了更新：定期读取 exe 文件版本同步回面板
        if (Environment.TickCount64 - _lastVersionSync >= 10000)
        {
            _lastVersionSync = Environment.TickCount64;
            try { Runtimes.SyncInstalledVersions(); }
            catch (Exception ex) { PanelLog.Warn($"Failed to sync tool versions: {ex.Message}"); }
        }
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            foreach (var k in _snapshot.Keys) keys.Add(k);
            foreach (var k in _processes.Keys) keys.Add(k);
        }
        foreach (var s in Config.Sites) keys.Add(SiteKey(s));
        foreach (ServiceKind k in Enum.GetValues<ServiceKind>()) keys.Add(SvcKey(k));

        var probes = new List<Task<(string Key, RunState State)>>();
        foreach (var key in keys)
        {
            ManagedProcess? p;
            int port;
            lock (_gate)
            {
                _processes.TryGetValue(key, out p);
                _ports.TryGetValue(key, out port);
            }
            if (p is { State: RunState.Failed })
            {
                probes.Add(Task.FromResult((key, RunState.Failed)));
                continue;
            }
            if (p is { State: RunState.Starting }) { probes.Add(Task.FromResult((key, RunState.Starting))); continue; }
            if (p is { State: RunState.Stopping }) { probes.Add(Task.FromResult((key, RunState.Stopping))); continue; }
            if (key.StartsWith("site-", StringComparison.Ordinal))
            {
                var site = Config.Sites.FirstOrDefault(s => SiteKey(s) == key);
                if (site is null || !site.Enabled || site.Kind == SiteKind.Static)
                {
                    probes.Add(Task.FromResult((key, RunState.Stopped)));
                    continue;
                }
                if (site.Kind == SiteKind.Php)
                {
                    // 同版本站点共用一个 php-cgi：直接看托管进程状态，
                    // 不再靠端口探测（端口被别的 CGI 占用时会误判成「已启动」）
                    var cgi = GetProcess(PhpKey(EffectivePhpVersion(site)));
                    probes.Add(Task.FromResult((key,
                        cgi?.State == RunState.Starting ? RunState.Starting :
                        cgi?.State == RunState.Stopping ? RunState.Stopping :
                        cgi is { IsAlive: true } ? RunState.Running : RunState.Stopped)));
                    continue;
                }
                if (port == 0) port = site.ListenPort;
            }
            // 服务进程可能不是本面板拉起的（上次退出后 nginx 残留、用户手工启动 redis/mysql）：
            // 只要对应运行时装着且它的端口在监听，就应该显示「运行中」而不是「未启动」。
            if (port == 0 && key.StartsWith("svc-", StringComparison.Ordinal) &&
                Enum.TryParse<ServiceKind>(key[4..], true, out var svcKind))
            {
                var runtime = ServiceCatalog.RuntimeOf(svcKind);
                if (runtime is not null && Runtimes.ResolveExecutable(runtime.Value) is not null)
                    port = Config.Service(svcKind).Port;
            }
            if (p is { IsAlive: true }) { probes.Add(Task.FromResult((key, RunState.Running))); continue; }
            if (port > 0)
                probes.Add(Probe(key, port, ct));
            else
                probes.Add(Task.FromResult((key, RunState.Stopped)));
        }

        var results = await Task.WhenAll(probes).ConfigureAwait(false);
        lock (_gate)
        {
            // 端口在监听但进程不是本面板托管/不是面板运行时目录里的程序（例如系统里另装的
            // MySQL / 用户自己的 Web 服务器），不能显示成面板服务「运行中」，否则用户点停止
            // 会把别人的进程当成自己的关掉。
            Dictionary<int, PortOwner>? listeners = null;
            foreach (var (key, state) in results)
            {
                var finalState = state;
                if (state == RunState.Running && key.StartsWith("svc-", StringComparison.Ordinal) &&
                    (!_processes.TryGetValue(key, out var managed) || managed is not { IsAlive: true }) &&
                    Enum.TryParse<ServiceKind>(key[4..], true, out var svcKind))
                {
                    var port = Config.Service(svcKind).Port;
                    listeners ??= FindAllPortListeners();
                    if (listeners.TryGetValue(port, out var owner) && !IsManagedRuntimePath(owner.Path))
                        finalState = RunState.Stopped;
                }
                else if (state == RunState.Running && key.StartsWith("site-", StringComparison.Ordinal) &&
                         (!_processes.TryGetValue(key, out var siteManaged) || siteManaged is not { IsAlive: true }))
                {
                    var site = Config.Sites.FirstOrDefault(s => SiteKey(s) == key);
                    if (site is not null && site.Kind is not (SiteKind.Php or SiteKind.Static))
                    {
                        var port = _ports.TryGetValue(key, out var known) && known > 0 ? known : site.ListenPort;
                        listeners ??= FindAllPortListeners();
                        if (listeners.TryGetValue(port, out var owner) && !IsManagedRuntimePath(owner.Path))
                            finalState = RunState.Stopped;
                    }
                }
                _snapshot[key] = finalState;
            }
            // 静态站点跟随 nginx
            var nginxKey = SvcKey(ServiceKind.Nginx);
            var nginxState = _snapshot.TryGetValue(nginxKey, out var ns) ? ns : RunState.Stopped;
            foreach (var s in Config.Sites.Where(x => x.Kind == SiteKind.Static && x.Enabled))
                _snapshot[SiteKey(s)] = nginxState;
        }
        Changed?.Invoke();
    }

    private static async Task<(string, RunState)> Probe(string key, int port, CancellationToken ct) =>
        (key, await PortProbe.IsOpenAsync(port, 150, ct).ConfigureAwait(false) ? RunState.Running : RunState.Stopped);

    // ---------- 站点管理 ----------
    public int NextSitePort()
    {
        var used = Config.Sites.Select(s => s.ListenPort).ToHashSet();
        var port = Config.SitePortBase;
        while (used.Contains(port) || !PortProbe.IsFree(port)) port++;
        return port;
    }

    public static int PhpCgiPortFor(PanelConfig cfg, string version)
    {
        var hash = version.Aggregate(17, (acc, c) => unchecked(acc * 31 + c));
        return cfg.PhpCgiBasePort + Math.Abs(hash % 180);
    }

    /// <summary>
    /// 站点绑定的 PHP 版本必须精确解析到已安装的实例。以前直接调用 Resolve()，
    /// 找不到时它会自动退回「版本号最大」的默认实例，并且 StartPhpSiteAsync 还把
    /// site.RuntimeVersion 覆盖成那个默认版本——这正是「每个站点设了不同 PHP 版本，
    /// 访问时却都跑默认版本」的根因之一。这里找不到就保留原值，启动时会明确报错。
    /// </summary>
    public string EffectivePhpVersion(SiteDefinition site) => EffectiveVersion(site);

    /// <summary>站点类型 → 运行时类型；静态站点没有运行时。</summary>
    public static RuntimeKind? RuntimeKindOf(SiteDefinition site) => site.Kind switch
    {
        SiteKind.Php => RuntimeKind.Php,
        SiteKind.Python => RuntimeKind.Python,
        SiteKind.NodeJs => RuntimeKind.NodeJs,
        SiteKind.Go => RuntimeKind.Go,
        SiteKind.Java => RuntimeKind.Java,
        _ => null
    };

    /// <summary>
    /// 拿站点真正绑定的运行时版本。绑定了未安装的版本时保留原值（启动时会明确报错），
    /// 绝不悄悄换成「版本最大」的默认实例——这正是多个站点不同版本却都跑第一个版本的原因之一。
    /// 所有语言（PHP / Python / Node.js / Go / Java）走同一套规则。
    /// </summary>
    public string EffectiveVersion(SiteDefinition site)
    {
        var kind = RuntimeKindOf(site) ?? RuntimeKind.Php;
        var requested = site.RuntimeVersion?.Trim() ?? "";
        if (requested.Length == 0)
            return Runtimes.Resolve(kind)?.Version ?? "default";
        var exact = Runtimes.Installed.FirstOrDefault(r =>
            r.Kind == kind &&
            r.Version.Equals(requested, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(r.ExecutablePath));
        return exact?.Version ?? requested;
    }

    /// <summary>按站点精确解析运行时实例；未安装绑定版本时返回 null，不回退默认。</summary>
    public RuntimeInstance? ResolveSiteRuntime(SiteDefinition site)
    {
        var kind = RuntimeKindOf(site) ?? RuntimeKind.Php;
        var requested = site.RuntimeVersion?.Trim() ?? "";
        if (requested.Length == 0) return Runtimes.Resolve(kind);
        return Runtimes.Installed.FirstOrDefault(r =>
            r.Kind == kind &&
            r.Version.Equals(requested, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(r.ExecutablePath));
    }

    /// <summary>
    /// 每个非静态站点必须有自己独立的应用端口。旧配置里两个站点可能都停在 10001，
    /// 谁先启动谁占住端口，后一个的 WaitForPort 会误判成功，Nginx 也把两个站点都代理到
    /// 同一进程——看起来就是「所有站点都跑第一个站点的版本」。
    /// </summary>
    public bool NormalizeSitePorts()
    {
        var busy = new HashSet<int> { Config.HttpPort, Config.SitePortBase, Config.PhpCgiBasePort };
        foreach (var service in Config.Services) if (service.Port > 0) busy.Add(service.Port);
        foreach (var s in Config.Sites)
        {
            if (s.PhpCgiPort > 0) busy.Add(s.PhpCgiPort);
            if (s.AccessPort > 0) busy.Add(s.AccessPort);
        }

        var changed = false;
        foreach (var site in Config.Sites.Where(s => s.Kind != SiteKind.Static))
        {
            if (site.ListenPort <= 0 || busy.Contains(site.ListenPort))
            {
                var port = Config.SitePortBase + 1;
                while (busy.Contains(port) || !PortProbe.IsFree(port)) port++;
                site.ListenPort = port;
                changed = true;
                lock (_gate) _ports.Remove(SiteKey(site));
            }
            busy.Add(site.ListenPort);
        }
        if (changed) PanelLog.Info("Assigned dedicated app ports to each site to avoid sharing one process");
        return changed;
    }

    /// <summary>
    /// 多个站点共用同一个域名时，Nginx 按 server_name 只会把请求交给第一个 server
    /// （重复的 server_name 还会被忽略）。给这些站点各开一个独立访问端口，
    /// vhost 额外 listen 该端口，面板「打开」就直达对应站点，不会串到第一个站点。
    /// </summary>
    public bool NormalizeSiteAccessPorts()
    {
        // 同名站点需要独立访问端口；开启外网访问或配置了自有域名的站点同样需要，隧道才能直达对应站点
        var enabled = Config.Sites.Where(s => s.Enabled || s.TunnelEnabled || s.HasNamedConfig).ToList();
        var duplicates = enabled
            .SelectMany(s => s.DomainList.Select(d => (Site: s, Domain: d.Trim().ToLowerInvariant())))
            .GroupBy(x => x.Domain)
            .Where(g => g.Select(x => x.Site.Id).Distinct().Count() > 1)
            .SelectMany(g => g.Select(x => x.Site.Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var busy = new HashSet<int> { Config.HttpPort, Config.SitePortBase, Config.PhpCgiBasePort };
        foreach (var service in Config.Services) if (service.Port > 0) busy.Add(service.Port);
        foreach (var site in Config.Sites)
        {
            if (site.ListenPort > 0) busy.Add(site.ListenPort);
            if (site.PhpCgiPort > 0) busy.Add(site.PhpCgiPort);
        }

        var changed = false;
        var next = 0;
        var assigned = new List<string>();
        // 先回收不再需要独立端口的站点（取消外网访问且没配自有域名 / 域名不再重复）
        // 配置了自有域名（命名隧道）的站点要保留独立端口：Cloudflare 的 Service 地址写死了这个端口
        foreach (var site in Config.Sites)
        {
            var needed = enabled.Contains(site) && (duplicates.Contains(site.Id) || site.TunnelEnabled || site.HasNamedConfig);
            if (!needed && site.AccessPort != 0)
            {
                site.AccessPort = 0;
                changed = true;
            }
        }
        foreach (var site in enabled)
        {
            var needed = duplicates.Contains(site.Id) || site.TunnelEnabled || site.HasNamedConfig;
            if (!needed) continue;
            if (site.AccessPort > 0 && !busy.Contains(site.AccessPort))
            {
                busy.Add(site.AccessPort);
                assigned.Add($"{site.Name} → {site.AccessPort}");
                continue;
            }
            var port = Config.HttpPort + 20000 + (++next);
            while (busy.Contains(port) || !PortProbe.IsFree(port)) port++;
            site.AccessPort = port;
            busy.Add(port);
            changed = true;
            assigned.Add($"{site.Name} → {port}");
        }
        if (changed)
            PanelLog.Info("Assigned dedicated access ports: " + string.Join(", ", assigned));
        return changed;
    }

    /// <summary>
    /// 配置自有域名时提前给站点分配独立访问端口，界面才能把
    /// 「http://127.0.0.1:&lt;端口&gt;」作为 Cloudflare 的 Service 地址复制给用户。
    /// 端口会随站点保存（配置了自有域名的站点始终保留该端口）。
    /// </summary>
    public int EnsureTunnelAccessPort(SiteDefinition site)
    {
        if (site.AccessPort > 0) return site.AccessPort;
        var busy = new HashSet<int> { Config.HttpPort, Config.SitePortBase, Config.PhpCgiBasePort };
        foreach (var service in Config.Services) if (service.Port > 0) busy.Add(service.Port);
        foreach (var other in Config.Sites)
        {
            if (other.ListenPort > 0) busy.Add(other.ListenPort);
            if (other.PhpCgiPort > 0) busy.Add(other.PhpCgiPort);
            if (other.AccessPort > 0) busy.Add(other.AccessPort);
        }
        var port = Config.HttpPort + 20000 + 1;
        while (busy.Contains(port) || !PortProbe.IsFree(port)) port++;
        site.AccessPort = port;
        return port;
    }

    /// <summary>
    /// 每个 PHP 版本固定占用一个独立的 FastCGI 端口，站点只按版本共享 CGI 进程。
    /// 编辑站点换版本 / 改 PHP 端口基准 / 老配置升级都会重算一次，保证不同版本绝不会
    /// 落到同一个端口上（旧实现只在新建站点时算一次，之后换版本端口纹丝不动，
    /// 于是所有站点的 vhost 都 fastcgi_pass 到默认版本的那个 CGI）。
    /// </summary>
    public bool NormalizePhpPorts()
    {
        var phpSites = Config.Sites.Where(s => s.Kind == SiteKind.Php).ToList();
        if (phpSites.Count == 0) return false;

        var versions = phpSites.Select(EffectivePhpVersion)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToList();

        var busy = new HashSet<int> { Config.HttpPort, Config.SitePortBase, Config.PhpCgiBasePort };
        foreach (var service in Config.Services) if (service.Port > 0) busy.Add(service.Port);
        foreach (var site in Config.Sites)
        {
            if (site.ListenPort > 0) busy.Add(site.ListenPort);
            if (site.AccessPort > 0) busy.Add(site.AccessPort);
        }

        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var version in versions)
        {
            var port = PhpCgiPortFor(Config, version);
            while (busy.Contains(port)) port++;
            busy.Add(port);
            map[version] = port;
        }

        var changed = false;
        foreach (var site in phpSites)
        {
            var port = map[EffectivePhpVersion(site)];
            if (site.PhpCgiPort == port) continue;
            site.PhpCgiPort = port;
            changed = true;
            // 端口变了，之前按旧端口缓存的进程状态不能再用来探测这一行
            lock (_gate) _ports.Remove(SiteKey(site));
        }
        if (changed)
        {
            PanelLog.Info("Assigned dedicated FastCGI ports per PHP version: " +
                          string.Join(", ", map.Select(kv => $"{kv.Key} → {kv.Value}")));
        }
        return changed;
    }

    public void AddSite(SiteDefinition site, bool createSample = true)
    {
        site.Id = string.IsNullOrWhiteSpace(site.Id) ? Guid.NewGuid().ToString("N")[..8] : site.Id;
        if (string.IsNullOrWhiteSpace(site.RootPath))
            site.RootPath = Scaffold.DefaultRoot(Paths, site.Name);
        if (site.ListenPort <= 0) site.ListenPort = NextSitePort();
        if (site.Kind == SiteKind.Php)
        {
            var version = string.IsNullOrWhiteSpace(site.RuntimeVersion)
                ? Runtimes.Resolve(RuntimeKind.Php)?.Version ?? "default"
                : site.RuntimeVersion;
            site.RuntimeVersion = version;
            site.PhpCgiPort = PhpCgiPortFor(Config, version);  // 下面 NormalizePhpPorts 会统一去冲突
        }
        if (site.Kind != SiteKind.Static && string.IsNullOrWhiteSpace(site.EntryPoint))
            site.EntryPoint = Scaffold.DefaultEntry(site.Kind);
        if (string.IsNullOrWhiteSpace(site.StartCommand))
            site.StartCommand = Scaffold.DefaultCommand(site.Kind);

        Directory.CreateDirectory(site.RootPath);
        if (createSample) Scaffold.CreateSample(site);
        Config.Sites.Add(site);
        NormalizePhpPorts();
        NormalizeSitePorts();
        NormalizeSiteAccessPorts();
        Save();
        RegenerateNginx();
        SyncHosts();
        PanelLog.Info($"Created site: {site.Name} ({KindText.SiteEnglish(site.Kind)}) -> {site.RootPath}");
    }

    /// <summary>
    /// 编辑站点保存后调用：按当前绑定的 PHP 版本重算端口、重建并 reload vhost，
    /// 停掉不再使用的旧版本 CGI；站点原本在运行就用新版本重新拉起，用户不用手动停再启。
    /// </summary>
    public async Task UpdateSiteAsync(SiteDefinition site, string previousVersion, int previousPort,
        bool wasRunning, CancellationToken ct = default)
    {
        var version = EffectivePhpVersion(site);
        var portChanged = NormalizePhpPorts();
        // 改域名 / 改端口基准后，重算「同名站点独立访问端口」和每个站点的应用端口，
        // 保证 vhost 与站点当前绑定（版本、域名、端口）完全同步
        NormalizeSitePorts();
        NormalizeSiteAccessPorts();
        var versionChanged = site.Kind == SiteKind.Php &&
                             !previousVersion.Equals(version, StringComparison.OrdinalIgnoreCase);

        // 非 PHP 站点改端口 / 改启动命令 / 改类型 / 被禁用时，旧的站点进程还占着原端口：
        // 必须先停掉，否则新配置不生效；改成静态或禁用后也不能留下孤儿进程。
        var key = SiteKey(site);
        if (GetProcess(key) is { IsAlive: true } oldProcess)
        {
            await oldProcess.StopAsync(ct).ConfigureAwait(false);
            lock (_gate) _ports.Remove(key);
        }

        Save();
        RegenerateNginx();
        SyncHosts();

        var phpCgiNeedsCleanup = (site.Kind == SiteKind.Php && (portChanged || versionChanged)) ||
                                 (site.Kind != SiteKind.Php && !string.IsNullOrWhiteSpace(previousVersion));
        if (phpCgiNeedsCleanup)
        {
            foreach (var v in new[] { previousVersion, site.Kind == SiteKind.Php ? version : "" }
                         .Where(v => !string.IsNullOrWhiteSpace(v))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var sameVersionSites = Config.Sites.Where(s => s.Enabled && s.Kind == SiteKind.Php &&
                    EffectivePhpVersion(s).Equals(v, StringComparison.OrdinalIgnoreCase)).ToList();
                var stillUsed = sameVersionSites.Any(s => s.Id != site.Id);
                int bound;
                lock (_gate) _ports.TryGetValue(PhpKey(v), out bound);
                var expected = sameVersionSites.FirstOrDefault()?.PhpCgiPort ?? 0;
                if (stillUsed && bound == expected) continue;
                if (GetProcess(PhpKey(v)) is { } cgi)
                {
                    await cgi.StopAsync(ct).ConfigureAwait(false);
                    lock (_gate) _ports.Remove(PhpKey(v));
                }
            }
        }

        lock (_gate) _ports.Remove(key);
        // 编辑前在运行且站点仍启用：用新配置（新版本 / 新端口 / 新命令）重新拉起
        if (wasRunning && site.Enabled) await StartSiteAsync(site, ct).ConfigureAwait(false);
        else await RefreshAsync(ct).ConfigureAwait(false);
        // 外网访问的隧道指向站点独立访问端口，端口 / 类型 / 启停状态变化后要重启隧道；
        // 已删除或已禁用的站点直接断开隧道
        if (site.TunnelEnabled) await Tunnel.ReloadAsync(site, ct).ConfigureAwait(false);
        else await Tunnel.StopSiteAsync(site, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 应用更新：安装同线补丁新版后，把绑定旧版本的站点迁到新版并重启，
    /// 最后卸载删除旧版本——更新完成后同一应用只保留新版本。
    /// </summary>
    public async Task<RuntimeInstance> UpdateRuntimeReplacingOldAsync(
        RuntimeInstance current, string targetVersion,
        IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        var oldVersion = current.Version;
        // 旧版本是否为默认要在安装前判断：安装成功后默认版本会被切到新版
        var wasDefault = Runtimes.IsPathVersion(current) ||
            string.Equals(Config.ActiveVersion(current.Kind), oldVersion, StringComparison.OrdinalIgnoreCase);

        // 服务类（Nginx / Redis / MySQL / PostgreSQL / MongoDB）更新前必须先停掉旧进程：
        // 否则旧版本 exe / dll 被占用，删旧目录会失败，旧进程还会继续占着端口跑旧版。
        var serviceKind = ServiceCatalog.For(current.Kind);
        var serviceWasRunning = serviceKind is { } runningKind && ServiceState(runningKind) == RunState.Running;

        try
        {
            if (serviceWasRunning)
                await StopServiceAsync(serviceKind!.Value, ct).ConfigureAwait(false);

            // 先安装新版；失败会抛异常，此时不触碰任何站点和旧版本
            var installed = await Runtimes.UpdateAsync(current, targetVersion, progress, ct).ConfigureAwait(false);

            // 绑定旧版本的站点（所有语言）迁到新版；绑定为空、随默认的站点只需重启、不改版本号
            var explicitSites = Config.Sites.Where(s =>
                RuntimeKindOf(s) == current.Kind &&
                !string.IsNullOrWhiteSpace(s.RuntimeVersion) &&
                s.RuntimeVersion.Equals(oldVersion, StringComparison.OrdinalIgnoreCase)).ToList();
            var autoSites = wasDefault
                ? Config.Sites.Where(s => RuntimeKindOf(s) == current.Kind &&
                    string.IsNullOrWhiteSpace(s.RuntimeVersion)).ToList()
                : new List<SiteDefinition>();
            var restart = explicitSites.Concat(autoSites).Where(s => SiteState(s) == RunState.Running).ToList();

            foreach (var site in restart)
                await StopSiteAsync(site, ct).ConfigureAwait(false);

            foreach (var site in explicitSites)
                site.RuntimeVersion = installed.Version;

            NormalizePhpPorts();
            NormalizeSitePorts();
            Save();
            RegenerateNginx();
            SyncHosts();

            // 旧版本的 CGI 必须停掉，否则 Windows 下旧目录里的 exe / dll 被占用会导致删除或复制失败
            if (current.Kind == RuntimeKind.Php && GetProcess(PhpKey(oldVersion)) is { } oldCgi)
            {
                await oldCgi.StopAsync(ct).ConfigureAwait(false);
                lock (_gate) _ports.Remove(PhpKey(oldVersion));
            }

            // 用户包同步（PHP 扩展 / Python pip 包 / Node 全局 npm 包 / Rust 工具链缓存）：
            // 必须在旧进程停掉之后、新版站点启动之前完成。失败只记录警告不中断更新——
            // 站点已经迁到新版，旧版仍会按流程删除，用户可以在新版上重装；结果会显示在完成提示里。
            LastPackageSyncMessage = "";
            try
            {
                LastPackageSyncMessage = RuntimePackageMigrator.Migrate(current, installed, PhpExtensions, progress);
                if (!string.IsNullOrWhiteSpace(LastPackageSyncMessage))
                    progress?.Report(new InstallProgress { Message = LastPackageSyncMessage });
            }
            catch (Exception ex)
            {
                LastPackageSyncMessage = $"包同步失败：{ex.Message}";
                PanelLog.Warn($"{current.Kind} user package sync failed ({oldVersion} → {installed.Version}): {ex.Message}");
                progress?.Report(new InstallProgress { Message = LastPackageSyncMessage });
            }

            foreach (var site in restart)
                await StartSiteAsync(site, ct).ConfigureAwait(false);
            // 更新过程中站点停过，外网访问一并恢复
            foreach (var site in restart.Where(s => s.TunnelEnabled))
                Tunnel.ResumeInBackground(site);

            // 删除旧版本实例与目录；PATH 已由更新流程切到新版，这里只清旧目录残留。
            // 新版安装时已创建好桌面快捷方式，删旧版本时不能把快捷方式一起删掉。
            var removed = Runtimes.Remove(current, removeShortcut: false);
            if (!removed.Ok) PanelLog.Warn($"Failed to fully remove old version {oldVersion} after update: {removed.Message}");

            // 更新前在跑的服务用新版本重新启动（启动失败只记日志，不把已完成的更新当失败）
            if (serviceWasRunning)
            {
                if (!await StartServiceAsync(serviceKind!.Value, ct).ConfigureAwait(false))
                    PanelLog.Warn($"Failed to restart {current.Kind} service after update: {LastError}");
            }

            await RefreshAsync(ct).ConfigureAwait(false);
            return installed;
        }
        catch
        {
            // 安装失败或中途异常：把原先在跑的服务用旧版本重新拉起来
            if (serviceWasRunning && ServiceState(serviceKind!.Value) != RunState.Running)
            {
                try { await StartServiceAsync(serviceKind!.Value, ct).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    PanelLog.Warn($"Failed to restart {current.Kind} service after update failure: {ex.Message}");
                }
            }
            throw;
        }
    }

    /// <summary>
    /// 卸载运行时版本前的完整清理：先停掉正在使用它的站点、PHP-CGI 与后台服务，再删目录清 PATH。
    /// 直接在界面里调 Runtimes.Remove 会因为 exe / dll 被运行中的进程占用，导致目录只删掉一半
    /// 或者删不干净；这里统一先停进程，删除后若还有剩余版本，再把服务与「自动选择版本」的站点拉起来。
    /// </summary>
    public async Task<UninstallResult> RemoveRuntimeAsync(RuntimeInstance instance, CancellationToken ct = default)
    {
        var kind = instance.Kind;
        var version = instance.Version;
        // 卸载 Cloudflare Tunnel 客户端前先断开全部外网隧道，否则 exe 被占用删不掉
        if (kind == RuntimeKind.Cloudflared)
            await Tunnel.StopAllAsync(ct).ConfigureAwait(false);
        var serviceKind = ServiceCatalog.For(kind);
        var serviceWasRunning = false;
        if (serviceKind is { } sk && ServiceState(sk) != RunState.Stopped &&
            Runtimes.Resolve(kind) is { } activeForService && SameRuntime(activeForService, instance))
        {
            serviceWasRunning = true;
        }

        // 绑定到该版本（或自动选择且当前默认就是该版本）的站点
        var affectedSites = Config.Sites
            .Where(s => s.Kind != SiteKind.Static)
            .Where(s => ResolveSiteRuntime(s) is { } rt && SameRuntime(rt, instance))
            .ToList();
        var runningSites = new List<SiteDefinition>();
        foreach (var site in affectedSites)
        {
            if (SiteState(site) == RunState.Running) runningSites.Add(site);
            await StopSiteAsync(site, ct).ConfigureAwait(false);
        }

        if (serviceWasRunning)
            await StopServiceAsync(serviceKind!.Value, ct).ConfigureAwait(false);

        if (kind == RuntimeKind.Php && GetProcess(PhpKey(version)) is { } cgi)
        {
            await cgi.StopAsync(ct).ConfigureAwait(false);
            lock (_gate) _ports.Remove(PhpKey(version));
        }

        var result = Runtimes.Remove(instance);

        // 删除默认 PHP 版本后，自动选择版本的 PHP 站点会改用剩余版本，需要重算 FastCGI 端口与 vhost
        var changed = NormalizePhpPorts();
        changed |= NormalizeSitePorts();
        changed |= NormalizeSiteAccessPorts();
        if (changed) { Save(); RegenerateNginx(); }

        if (serviceWasRunning && serviceKind is { } restartKind &&
            Runtimes.Resolve(kind)?.ExecutablePath is { } remainingExe && File.Exists(remainingExe))
        {
            if (!await StartServiceAsync(restartKind, ct).ConfigureAwait(false))
                PanelLog.Warn($"Failed to restart {kind} service after removing {version}: {LastError}");
        }

        foreach (var site in runningSites)
        {
            // 显式绑定被删版本的站点无法自动恢复；自动选择版本的站点改用剩余版本重新拉起
            if (ResolveSiteRuntime(site) is null) continue;
            await StartSiteAsync(site, ct).ConfigureAwait(false);
        }
        await RefreshAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>同步等待版卸载（供同步命令 / 命令行代理调用）。</summary>
    public UninstallResult RemoveRuntime(RuntimeInstance instance) =>
        RemoveRuntimeAsync(instance).GetAwaiter().GetResult();

    private static bool SameRuntime(RuntimeInstance a, RuntimeInstance b) =>
        a.Kind == b.Kind &&
        (ReferenceEquals(a, b) ||
         (string.Equals(a.Version, b.Version, StringComparison.OrdinalIgnoreCase) &&
          string.Equals(a.ExecutablePath, b.ExecutablePath, StringComparison.OrdinalIgnoreCase)));

    public async Task DeleteSiteAsync(SiteDefinition site)
    {
        await StopSiteAsync(site).ConfigureAwait(false);
        await Tunnel.RemoveSiteAsync(site).ConfigureAwait(false);
        Config.Sites.Remove(site);
        NormalizePhpPorts();
        NormalizeSitePorts();
        NormalizeSiteAccessPorts();
        Save();
        RegenerateNginx();
        SyncHosts();
        PanelLog.Info($"Deleted site: {site.Name} (files kept at {site.RootPath})");
    }

    /// <summary>把所有站点的域名同步到 hosts（受「自动写入 hosts」开关控制）。</summary>
    public void SyncHosts()
    {
        if (!Config.AutoSyncHosts)
        {
            LastHostsMessage = "已关闭自动写入 hosts";
            return;
        }
        SyncHostsNow();
    }

    /// <summary>启动时静默核对 hosts：只在不提权的前提下补齐，缺权限时仅记录提示。</summary>
    public void SyncHostsQuiet()
    {
        if (!Config.AutoSyncHosts) return;
        var domains = Config.Sites.Where(s => s.Enabled).SelectMany(s => s.DomainList).ToList();
        if (domains.Count == 0) return;
        var result = HostsFile.Sync(domains, allowPrompt: false);
        LastHostsMessage = result.Message;
        if (result.Changed) PanelLog.Info("Hosts updated");
        else if (!result.Ok) PanelLog.Warn("Hosts sync failed: " + L.En(result.Message));
    }

    /// <summary>立即同步 hosts，返回可直接展示给用户的说明。</summary>
    public string SyncHostsNow()
    {
        var domains = Config.Sites.Where(s => s.Enabled).SelectMany(s => s.DomainList).ToList();
        var result = HostsFile.Sync(domains);
        LastHostsMessage = result.Message;
        if (!result.Ok) PanelLog.Warn("Hosts sync failed: " + L.En(result.Message));
        else PanelLog.Info("Hosts already up to date");
        Changed?.Invoke();
        return result.Message;
    }

    /// <summary>列表里显示的浏览器访问端口：域名重复的站点走自己的独立端口。</summary>
    public int PreviewPort(SiteDefinition site) => site.AccessPort > 0 ? site.AccessPort : Config.HttpPort;

    public string PreviewUrl(SiteDefinition site) => site.AccessPort > 0
        ? $"http://127.0.0.1:{site.AccessPort}/"
        : $"http://{site.PrimaryDomain}:{Config.HttpPort}/";

    public async Task<bool> StartSiteAsync(SiteDefinition site, CancellationToken ct = default)
    {
        if (site.Kind == SiteKind.Static)
        {
            return await StartServiceAsync(ServiceKind.Nginx, ct).ConfigureAwait(false);
        }

        if (site.Kind == SiteKind.Php)
            return await StartPhpSiteAsync(site, ct).ConfigureAwait(false);

        var runtimeKind = RuntimeKindOf(site) ?? RuntimeKind.Php;
        // 精确匹配站点绑定的版本：Resolve(kind, version) 找不到时会退回「版本号最大」的
        // 默认实例，多个站点选不同版本就会全跑默认版本。这里一律不回退。
        var instance = ResolveSiteRuntime(site);
        if (instance is null)
        {
            var requested = site.RuntimeVersion?.Trim() ?? "";
            return Error(requested.Length == 0
                ? $"未安装 {KindText.Runtime(runtimeKind)}，请先到「运行环境」安装或导入。"
                : $"站点绑定的 {KindText.Runtime(runtimeKind)} {requested} 未安装或已被移除；"
                  + "请到「运行环境」安装该版本，或在站点设置里换一个版本。");
        }

        var template = string.IsNullOrWhiteSpace(site.StartCommand)
            ? Scaffold.DefaultCommand(site.Kind)
            : site.StartCommand;
        var expanded = CommandLine.Expand(template, instance.ExecutablePath, site.ListenPort,
            site.RootPath, site.EntryPoint);
        var (exe, args) = CommandLine.Split(expanded);

        var env = site.ParseEnvironment();
        env["PORT"] = site.ListenPort.ToString();
        env["MYPANEL_SITE"] = site.Name;
        env["MYPANEL_ROOT"] = site.RootPath;
        // 把站点绑定版本的目录放到 PATH 最前面：站点进程里再调用 node / python / java / go
        // 等命令时也走绑定的版本，而不是系统 PATH 里的默认版本（多版本并存时不会串版本）。
        var root = RuntimeManager.RootOf(instance);
        var runtimeDirs = new List<string>();
        var exeDir = Path.GetDirectoryName(instance.ExecutablePath);
        if (!string.IsNullOrWhiteSpace(exeDir)) runtimeDirs.Add(exeDir);
        var bin = Path.Combine(root, "bin");
        if (Directory.Exists(bin) && !runtimeDirs.Any(d => UserEnvironmentPath.SameEntry(d, bin)))
            runtimeDirs.Add(bin);
        if (instance.Kind == RuntimeKind.Python)
        {
            var scripts = Path.Combine(root, "Scripts");
            if (Directory.Exists(scripts)) runtimeDirs.Add(scripts);
        }
        if (runtimeDirs.Count > 0)
            env["PATH"] = string.Join(Path.PathSeparator, runtimeDirs) + Path.PathSeparator +
                           (Environment.GetEnvironmentVariable("PATH") ?? "");
        if (instance.Kind == RuntimeKind.Java) env["JAVA_HOME"] = root;

        var key = SiteKey(site);
        var proc = GetOrCreate(key, $"Site {site.Name}");
        if (!proc.IsAlive && site.ListenPort > 0 &&
            await PortProbe.IsOpenAsync(site.ListenPort, 150, ct).ConfigureAwait(false))
        {
            // 端口已被占用：如果是上次面板会话残留的自家运行时进程（面板强退 / 超时没带走），
            // 结束它后重新启动；否则明确报端口冲突，不能误报启动成功。
            var owner = FindPortListener(site.ListenPort);
            if (owner is { } stale && IsManagedRuntimePath(stale.Path))
            {
                PanelLog.Warn($"Found stale site process (PID {stale.Pid}) on port {site.ListenPort}; terminating it");
                try
                {
                    using var staleProc = Process.GetProcessById(stale.Pid);
                    staleProc.Kill(entireProcessTree: true);
                    staleProc.WaitForExit(3000);
                }
                catch (Exception ex) { PanelLog.Warn($"Error terminating stale site process: {ex.Message}"); }
                for (var i = 0; i < 20 && !PortProbe.IsFree(site.ListenPort); i++)
                    await Task.Delay(150, ct).ConfigureAwait(false);
            }
            if (!PortProbe.IsFree(site.ListenPort))
                return Error($"站点端口 {site.ListenPort} 已被 {owner?.Name ?? "其它程序"} 占用；" +
                             "请在站点设置里换一个端口，或关闭占用该端口的程序后重试。");
        }
        lock (_gate) _ports[key] = site.ListenPort;
        var ok = await proc.StartAsync(new LaunchOptions
        {
            Key = key,
            Title = $"Site {site.Name}",
            Executable = exe,
            Arguments = args,
            WorkingDirectory = site.RootPath,
            LogFile = Paths.LogFile(key),
            Environment = env,
            WaitForPort = site.ListenPort,
            WaitTimeoutMs = 90000
        }, ct).ConfigureAwait(false);
        if (ok) LastError = null;
        await RefreshAsync(ct).ConfigureAwait(false);
        return ok;
    }

    public async Task StopSiteAsync(SiteDefinition site, CancellationToken ct = default)
    {
        // 外网访问随站点停止一起断开（开关保留，下次启动站点会自动恢复）
        await Tunnel.StopSiteAsync(site, ct).ConfigureAwait(false);
        if (site.Kind == SiteKind.Static) return;
        var key = SiteKey(site);
        if (GetProcess(key) is { } p)
        {
            await p.StopAsync(ct).ConfigureAwait(false);
        }
        else if (site.Kind != SiteKind.Php && site.ListenPort > 0 &&
                 await PortProbe.IsOpenAsync(site.ListenPort, 120, ct).ConfigureAwait(false))
        {
            // 上次面板会话残留的站点进程（不在当前托管表里）：只结束面板运行时目录里的进程，
            // 端口若是其它程序占用则不动它。
            var owner = FindPortListener(site.ListenPort);
            if (owner is { } stale && IsManagedRuntimePath(stale.Path))
            {
                try
                {
                    using var staleProc = Process.GetProcessById(stale.Pid);
                    staleProc.Kill(entireProcessTree: true);
                    staleProc.WaitForExit(3000);
                }
                catch (Exception ex) { PanelLog.Warn($"Error terminating stale site process: {ex.Message}"); }
            }
        }
        lock (_gate) _ports.Remove(key);
        if (site.Kind == SiteKind.Php)
        {
            // 按「版本」而不是按端口判断共享：不同版本各占一个 CGI 端口，
            // 同版本多个站点才共用一个 php-cgi 进程
            var version = EffectivePhpVersion(site);
            var stillUsed = Config.Sites.Any(s => s.Enabled && s.Kind == SiteKind.Php &&
                                                  s.Id != site.Id &&
                                                  EffectivePhpVersion(s).Equals(version, StringComparison.OrdinalIgnoreCase) &&
                                                  GetState(SiteKey(s)) == RunState.Running);
            if (!stillUsed && GetProcess(PhpKey(version)) is { } cgi)
            {
                await cgi.StopAsync(ct).ConfigureAwait(false);
                lock (_gate) _ports.Remove(PhpKey(version));
            }
        }
        await RefreshAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> StartPhpSiteAsync(SiteDefinition site, CancellationToken ct)
    {
        var requested = site.RuntimeVersion?.Trim() ?? "";
        // 精确匹配站点绑定的版本：绝不能让没装上的版本悄悄退回默认 PHP
        var instance = requested.Length == 0
            ? Runtimes.Resolve(RuntimeKind.Php)
            : Runtimes.Installed.FirstOrDefault(r => r.Kind == RuntimeKind.Php &&
                File.Exists(r.ExecutablePath) &&
                r.Version.Equals(requested, StringComparison.OrdinalIgnoreCase));
        if (instance is null)
            return Error(requested.Length == 0
                ? "未安装 PHP，请先到「运行环境」安装或导入。"
                : $"站点绑定的 PHP {requested} 未安装或已被移除；请到「运行环境」安装该版本，或在站点设置里换一个版本。");

        var version = instance.Version;
        var needSave = false;
        if (requested.Length == 0) { site.RuntimeVersion = version; needSave = true; }
        // 无论配置来自旧版本、编辑换版本还是改过端口基准，都先确保站点端口属于它自己的版本
        if (NormalizePhpPorts()) needSave = true;
        if (needSave) { Save(); RegenerateNginx(); }

        var phpRoot = RuntimeManager.RootOf(instance);
        Scaffold.EnsurePhpIni(phpRoot);

        var cgiKey = PhpKey(version);
        var cgi = GetOrCreate(cgiKey, $"PHP-CGI {version}");
        int bound;
        lock (_gate) _ports.TryGetValue(cgiKey, out bound);
        if (cgi.IsAlive && bound != site.PhpCgiPort)
        {
            // 配置迁移后旧 CGI 还绑在旧端口，重启才会监听新端口
            PanelLog.Info($"PHP-CGI {version} port changed {bound} → {site.PhpCgiPort}; restarting process");
            await cgi.StopAsync(ct).ConfigureAwait(false);
            lock (_gate) _ports.Remove(cgiKey);
        }
        if (!cgi.IsAlive && !PortProbe.IsFree(site.PhpCgiPort))
        {
            // 面板更新 / 强退后 php-cgi 子进程可能没被带走，端口一直被它占着，
            // 用户每次启动站点都会看到「端口被占用」。占用者就是 php-cgi 时
            // 自动结束残留进程再继续，只有真正的第三方程序才提示手动处理。
            if (await ClearStaleCgiAsync(site.PhpCgiPort, ct).ConfigureAwait(false))
                PanelLog.Info($"Stale php-cgi on PHP FastCGI port {site.PhpCgiPort} terminated; continuing start");
            if (!PortProbe.IsFree(site.PhpCgiPort))
                return Error($"PHP FastCGI 端口 {site.PhpCgiPort} 被其它程序占用，" +
                             "请在「设置」里换一个 PHP 端口基准或关闭占用该端口的程序后重试。");
        }

        if (!cgi.IsAlive)
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PHP_FCGI_MAX_REQUESTS"] = "0",
                // 不设置时 php-cgi 只有 1 个工作线程，并发请求会排队 → 网站时不时超时；
                // 给每个版本 8 个常驻 worker，慢请求不再阻塞后续请求
                ["PHP_FCGI_CHILDREN"] = "8",
                ["PHPRC"] = phpRoot,
                ["PATH"] = phpRoot + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "")
            };
            var ok = await cgi.StartAsync(new LaunchOptions
            {
                Key = cgiKey,
                Title = $"PHP-CGI {version}",
                Executable = instance.ExecutablePath,
                Arguments = $"-b 127.0.0.1:{site.PhpCgiPort} -c \"{Path.Combine(phpRoot, "php.ini")}\"",
                WorkingDirectory = phpRoot,
                LogFile = Paths.LogFile(cgiKey),
                Environment = env,
                WaitForPort = site.PhpCgiPort,
                WaitTimeoutMs = 15000
            }, ct).ConfigureAwait(false);
            if (!ok) return false;
        }
        lock (_gate)
        {
            _ports[cgiKey] = site.PhpCgiPort;
            _ports[SiteKey(site)] = site.PhpCgiPort;
        }
        var nginxOk = await StartServiceAsync(ServiceKind.Nginx, ct).ConfigureAwait(false);
        await RefreshAsync(ct).ConfigureAwait(false);
        return nginxOk;
    }

    private ManagedProcess? GetProcess(string key)
    {
        lock (_gate) return _processes.TryGetValue(key, out var p) ? p : null;
    }

    /// <summary>监听某个端口的进程信息；Path 可能因权限不足为 null。</summary>
    private readonly record struct PortOwner(int Pid, string Name, string? Path);

    /// <summary>用一次 netstat 找出所有正在监听的本机端口及其进程。</summary>
    private static Dictionary<int, PortOwner> FindAllPortListeners()
    {
        var result = new Dictionary<int, PortOwner>();
        var output = Fs.RunAndCapture("netstat", "-ano -p tcp", 5000);
        foreach (var line in output.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // TCP    127.0.0.1:9321    0.0.0.0:0    LISTENING    1234
            if (parts.Length < 5 ||
                !parts[0].Equals("TCP", StringComparison.OrdinalIgnoreCase) ||
                !parts[3].Equals("LISTENING", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(parts[4], out var pid)) continue;
            var local = parts[1];
            var colon = local.LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(local[(colon + 1)..], out var port)) continue;
            if (result.ContainsKey(port)) continue;
            var name = "";
            string? path = null;
            try
            {
                using var proc = Process.GetProcessById(pid);
                name = proc.ProcessName;
                try { path = proc.MainModule?.FileName; } catch { /* 权限不足拿不到路径 */ }
            }
            catch { /* 进程刚退出等情况，继续扫下一行 */ }
            result[port] = new PortOwner(pid, name, path);
        }
        return result;
    }

    private static PortOwner? FindPortListener(int port) =>
        FindAllPortListeners().TryGetValue(port, out var owner) ? owner : null;

    /// <summary>监听进程的可执行文件属于哪个已登记实例（用来判断它实际在跑哪个版本）。</summary>
    private string? RuntimeVersionOfPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            foreach (var r in Runtimes.Installed.ToList())
            {
                if (string.IsNullOrWhiteSpace(r.ExecutablePath)) continue;
                var root = Path.GetFullPath(RuntimeManager.RootOf(r))
                    .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return r.Version;
            }
        }
        catch { /* 路径异常按未知版本处理 */ }
        return null;
    }

    /// <summary>
    /// 该路径是否属于面板管理的运行时（面板 runtime 目录下，或已登记实例的可执行文件目录下）。
    /// 用于区分「上次会话残留的自家进程」与「系统里另装的同名服务 / 第三方程序」。
    /// </summary>
    private bool IsManagedRuntimePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path);
            var runtimesRoot = Path.GetFullPath(Paths.RuntimesDir)
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.StartsWith(runtimesRoot, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var r in Runtimes.Installed.ToList())
            {
                if (string.IsNullOrWhiteSpace(r.ExecutablePath)) continue;
                var dir = Path.GetDirectoryName(Path.GetFullPath(r.ExecutablePath));
                if (string.IsNullOrWhiteSpace(dir)) continue;
                var prefix = dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch { /* 路径异常按外部进程处理 */ }
        return false;
    }

    /// <summary>
    /// 端口被占时，若占用者是上次面板会话残留的 php-cgi，结束它并等待端口释放。
    /// 只对 php-cgi 生效，第三方程序占用时返回 false，让调用方走原有报错提示。
    /// </summary>
    private static async Task<bool> ClearStaleCgiAsync(int port, CancellationToken ct)
    {
        if (FindPortListener(port) is not { } found ||
            !found.Name.Equals("php-cgi", StringComparison.OrdinalIgnoreCase))
            return false;
        PanelLog.Warn($"Found stale php-cgi process (PID {found.Pid}) on port {port}; terminating it");
        try
        {
            using var p = Process.GetProcessById(found.Pid);
            p.Kill(entireProcessTree: true);
            p.WaitForExit(3000);
        }
        catch (Exception ex) { PanelLog.Warn($"Error terminating stale php-cgi: {ex.Message}"); }
        for (var i = 0; i < 20; i++)
        {
            if (PortProbe.IsFree(port)) return true;
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
        return false;
    }

    // ---------- 服务管理 ----------
    public async Task<bool> StartServiceAsync(ServiceKind kind, CancellationToken ct = default)
    {
        var def = Config.Service(kind);
        var key = SvcKey(kind);
        // 端口已被占用时先确认占用者是不是面板自己的运行时进程：
        // 是（上次会话残留）就复用；不是（系统另装的同名服务 / 其它程序）就明确报端口冲突，
        // 绝不让新进程绑定失败后还误报启动成功，更不能把别人的进程当成自己的去停掉。
        if (def.Port > 0 && GetProcess(key) is not { IsAlive: true } &&
            await PortProbe.IsOpenAsync(def.Port, 150, ct).ConfigureAwait(false))
        {
            var owner = FindPortListener(def.Port);
            if (owner is { } own && IsManagedRuntimePath(own.Path))
            {
                PanelLog.Info($"{KindText.Service(kind)} is already running on port {def.Port} (PID {own.Pid}); reusing it");
                lock (_gate)
                {
                    _ports[key] = def.Port;
                    var rk = ServiceCatalog.RuntimeOf(kind);
                    var runningVersion = RuntimeVersionOfPath(own.Path) ??
                                         (rk is { } runningKind ? Runtimes.Resolve(runningKind)?.Version : null);
                    if (!string.IsNullOrWhiteSpace(runningVersion)) _serviceVersions[kind] = runningVersion;
                }
                LastError = null;
                await RefreshAsync(ct).ConfigureAwait(false);
                return true;
            }
            var who = owner is { } foreign
                ? $"{foreign.Name}（PID {foreign.Pid}）"
                : "其它程序";
            return Error($"{KindText.Service(kind)} 的端口 {def.Port} 已被 {who} 占用；" +
                         "请在「设置」里修改该服务端口，或关闭占用该端口的程序后重试。");
        }
        lock (_gate) _ports[key] = def.Port;
        bool ok = kind switch
        {
            ServiceKind.Nginx => await StartNginxAsync(def, key, ct).ConfigureAwait(false),
            ServiceKind.Redis => await StartRedisAsync(def, key, ct).ConfigureAwait(false),
            ServiceKind.MySql => await StartMySqlAsync(def, key, ct).ConfigureAwait(false),
            ServiceKind.MariaDB => await StartMariaDbAsync(def, key, ct).ConfigureAwait(false),
            ServiceKind.PostgreSql => await StartPostgreSqlAsync(def, key, ct).ConfigureAwait(false),
            ServiceKind.MongoDB => await StartMongoDBAsync(def, key, ct).ConfigureAwait(false),
            ServiceKind.SqlServer => await StartSqlServerAsync(def, key, ct).ConfigureAwait(false),
            ServiceKind.Oracle => await StartOracleAsync(def, key, ct).ConfigureAwait(false),
            _ => Error("未知服务类型")
        };
        if (ok)
        {
            LastError = null;
            var runtimeKind = ServiceCatalog.RuntimeOf(kind);
            if (runtimeKind is { } rk && Runtimes.Resolve(rk) is { } inst)
                lock (_gate) _serviceVersions[kind] = inst.Version;
        }
        await RefreshAsync(ct).ConfigureAwait(false);
        return ok;
    }

    /// <summary>当前服务实际在跑的版本（没有记录时退回默认版本），保证停服务用的 CLI 与进程版本一致。</summary>
    private RuntimeInstance? ResolveServiceRuntime(ServiceKind kind)
    {
        var runtimeKind = ServiceCatalog.RuntimeOf(kind);
        if (runtimeKind is null) return null;
        string? version;
        lock (_gate) _serviceVersions.TryGetValue(kind, out version);
        if (!string.IsNullOrWhiteSpace(version) && Runtimes.Resolve(runtimeKind.Value, version) is { } tracked)
            return tracked;
        return Runtimes.Resolve(runtimeKind.Value);
    }

    private async Task<bool> StartNginxAsync(ServiceDefinition def, string key, CancellationToken ct)
    {
        var exe = Runtimes.ResolveExecutable(RuntimeKind.Nginx);
        if (exe is null) return Error("未安装 Nginx，请先到「运行环境」安装 Nginx。");
        NginxConf.GenerateAll();
        var proc = GetOrCreate(key, "Nginx");
        if (proc.IsAlive || await PortProbe.IsOpenAsync(def.Port, 150, ct).ConfigureAwait(false))
        {
            PanelLog.Info("Nginx is already running");
            return true;
        }
        var ok = await proc.StartAsync(new LaunchOptions
        {
            Key = key,
            Title = "Nginx",
            Executable = exe,
            Arguments = $"-p \"{Paths.NginxDir}\" -c \"{Paths.NginxMainConf}\"",
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Paths.NginxDir,
            LogFile = Paths.LogFile(key),
            WaitForPort = def.Port,
            WaitTimeoutMs = 15000,
            Detached = true
        }, ct).ConfigureAwait(false);
        return ok;
    }

    private async Task<bool> StartRedisAsync(ServiceDefinition def, string key, CancellationToken ct)
    {
        var exe = Runtimes.ResolveExecutable(RuntimeKind.Redis);
        if (exe is null) return Error("未安装 Redis，请先到「运行环境」安装 Redis。");
        var dir = Paths.ServiceDataDir(ServiceKind.Redis);
        Directory.CreateDirectory(dir);
        var conf = Path.Combine(dir, "redis.conf");
        var text = new StringBuilder()
            .AppendLine($"bind {def.BindAddress}")
            .AppendLine($"port {def.Port}")
            .AppendLine("protected-mode yes")
            .AppendLine($"dir \"{PanelPaths.N(dir)}\"")
            .AppendLine($"logfile \"{PanelPaths.N(Paths.LogFile(key))}\"")
            .AppendLine("appendonly yes")
            .AppendLine("appendfilename \"appendonly.aof\"")
            .AppendLine("save 900 1").AppendLine("save 300 10").AppendLine("save 60 10000")
            .AppendLine("maxmemory-policy noeviction");
        if (!string.IsNullOrWhiteSpace(def.Password)) text.AppendLine($"requirepass {def.Password}");
        if (!string.IsNullOrWhiteSpace(def.ExtraArguments)) text.AppendLine(def.ExtraArguments);
        File.WriteAllText(conf, text.ToString(), new UTF8Encoding(false));

        var proc = GetOrCreate(key, "Redis");
        return await proc.StartAsync(new LaunchOptions
        {
            Key = key, Title = "Redis", Executable = exe,
            Arguments = $"\"{conf}\"", WorkingDirectory = dir,
            LogFile = Paths.LogFile(key), WaitForPort = def.Port, WaitTimeoutMs = 15000
        }, ct).ConfigureAwait(false);
    }

    private async Task<bool> StartMySqlAsync(ServiceDefinition def, string key, CancellationToken ct)
    {
        var instance = Runtimes.Resolve(RuntimeKind.MySql);
        if (instance is null) return Error("未安装 MySQL，请先到「运行环境」安装 MySQL。");
        var root = RuntimeManager.RootOf(instance);
        var dir = Paths.ServiceDataDir(ServiceKind.MySql);
        var data = Path.Combine(dir, "data");
        Directory.CreateDirectory(data);
        var myIni = Path.Combine(dir, "my.ini");
        // 每次启动都以特权执行一遍幂等授权 SQL，修掉 --initialize-insecure 只建 'root'@'localhost'
        // 导致的 1130（Host '127.0.0.1' is not allowed to connect）。
        var bootstrap = Path.Combine(dir, "bootstrap.sql");
        WriteMySqlBootstrap(bootstrap, def);
        var ini = $"""
[mysqld]
basedir={PanelPaths.N(root)}
datadir={PanelPaths.N(data)}
port={def.Port}
bind-address={def.BindAddress}
init-file="{PanelPaths.N(bootstrap)}"
character-set-server=utf8mb4
default-storage-engine=INNODB
max_connections=200
skip-name-resolve
log-error="{PanelPaths.N(Paths.LogFile(key))}"
[client]
port={def.Port}
default-character-set=utf8mb4
[mysql]
default-character-set=utf8mb4
""";
        File.WriteAllText(myIni, ini, new UTF8Encoding(false));

        if (!File.Exists(Path.Combine(data, "ibdata1")) && !Directory.Exists(Path.Combine(data, "mysql")))
        {
            PanelLog.Info("First MySQL start: initializing data folder (may take 1 minute)…");
            var (okInit, output) = await RunOneShotAsync(instance.ExecutablePath,
                $"--initialize-insecure --basedir=\"{root}\" --datadir=\"{data}\" --console",
                root, Paths.LogFile(key + "-init"), 180000, ct).ConfigureAwait(false);
            PanelLog.AppendProcessLog(Paths.LogFile(key + "-init"), output);
            if (!okInit) return Error($"MySQL 初始化失败，详见日志 {Paths.LogFile(key + "-init")}");
            PanelLog.Info("MySQL data folder initialized; accounts and passwords will sync on start");
        }

        var proc = GetOrCreate(key, "MySQL");
        return await proc.StartAsync(new LaunchOptions
        {
            Key = key, Title = "MySQL", Executable = instance.ExecutablePath,
            Arguments = $"--defaults-file=\"{myIni}\" --console",
            WorkingDirectory = root, LogFile = Paths.LogFile(key),
            WaitForPort = def.Port, WaitTimeoutMs = 90000
        }, ct).ConfigureAwait(false);
    }

    private async Task<bool> StartMariaDbAsync(ServiceDefinition def, string key, CancellationToken ct)
    {
        var instance = Runtimes.Resolve(RuntimeKind.MariaDB);
        if (instance is null) return Error("未安装 MariaDB，请先到「运行环境」安装 MariaDB。");
        var root = RuntimeManager.RootOf(instance);
        var binDir = Path.GetDirectoryName(instance.ExecutablePath) ?? Path.Combine(root, "bin");
        var dir = Paths.ServiceDataDir(ServiceKind.MariaDB);
        var data = Path.Combine(dir, "data");
        Directory.CreateDirectory(data);
        var myIni = Path.Combine(dir, "my.ini");
        var bootstrap = Path.Combine(dir, "bootstrap.sql");
        WriteMySqlBootstrap(bootstrap, def);

        var serverExe = File.Exists(instance.ExecutablePath)
            ? instance.ExecutablePath
            : FindInDir(binDir, "mariadbd.exe", "mysqld.exe");
        if (serverExe is null) return Error("MariaDB 目录中未找到 mariadbd.exe / mysqld.exe");

        if (!File.Exists(Path.Combine(data, "ibdata1")) && !Directory.Exists(Path.Combine(data, "mysql")))
        {
            var installDb = FindInDir(binDir, "mariadb-install-db.exe", "mysql_install_db.exe");
            if (installDb is null) return Error("MariaDB 目录中未找到 mariadb-install-db.exe");
            PanelLog.Info("First MariaDB start: initializing data folder (may take a minute)…");
            var (okInit, output) = await RunOneShotAsync(installDb,
                $"--datadir=\"{data}\" --port={def.Port}",
                binDir, Paths.LogFile(key + "-init"), 180000, ct).ConfigureAwait(false);
            PanelLog.AppendProcessLog(Paths.LogFile(key + "-init"), output);
            if (!okInit) return Error($"MariaDB 初始化失败，详见日志 {Paths.LogFile(key + "-init")}");
            PanelLog.Info("MariaDB data folder initialized; accounts and passwords will sync on start");
        }

        var ini = $"""
[mysqld]
basedir={PanelPaths.N(root)}
datadir={PanelPaths.N(data)}
port={def.Port}
bind-address={def.BindAddress}
init-file="{PanelPaths.N(bootstrap)}"
character-set-server=utf8mb4
default-storage-engine=INNODB
max_connections=200
skip-name-resolve
log-error="{PanelPaths.N(Paths.LogFile(key))}"
[client]
port={def.Port}
default-character-set=utf8mb4
[mariadb]
default-character-set=utf8mb4
""";
        File.WriteAllText(myIni, ini, new UTF8Encoding(false));

        var proc = GetOrCreate(key, "MariaDB");
        return await proc.StartAsync(new LaunchOptions
        {
            Key = key, Title = "MariaDB", Executable = serverExe,
            Arguments = $"--defaults-file=\"{myIni}\" --console",
            WorkingDirectory = root, LogFile = Paths.LogFile(key),
            WaitForPort = def.Port, WaitTimeoutMs = 90000
        }, ct).ConfigureAwait(false);
    }

    private static string? FindInDir(string dir, params string[] names)
    {
        foreach (var name in names)
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>
    /// 生成 mysqld 的 init-file 引导 SQL。
    ///
    /// 背景：--initialize-insecure 只会创建 'root'@'localhost'，而 my.ini 为了不依赖 DNS 反解
    /// 开了 skip-name-resolve。客户端用 127.0.0.1 / 局域网 IP 走 TCP 连接时，host 匹配不到
    /// 'localhost' 账号，于是报 ERROR 1130 "Host '127.0.0.1' is not allowed to connect"，
    /// 连 -h localhost 也一样（Windows 客户端默认仍走 TCP）。
    ///
    /// init-file 里的语句在 mysqld 启动时以特权执行、不需要任何已有账号鉴权，所以即便是
    /// 「一个能连的账号都没有」的旧数据目录，重启一次服务也能修好。语句全部幂等，
    /// 并把面板里填的用户名 / 密码同步成真正生效的凭据（面板配置即数据库凭据）。
    /// </summary>
    private static void WriteMySqlBootstrap(string file, ServiceDefinition def)
    {
        var user = string.IsNullOrWhiteSpace(def.UserName) ? "root" : def.UserName.Trim();
        var password = def.Password ?? "";
        static string Esc(string s) => s.Replace("\\", "\\\\").Replace("'", "''");
        var u = Esc(user);
        var p = Esc(password);
        var sql = new StringBuilder();
        foreach (var host in new[] { "localhost", "127.0.0.1", "::1", "%" })
        {
            sql.AppendLine($"CREATE USER IF NOT EXISTS '{u}'@'{host}' IDENTIFIED BY '{p}';");
            sql.AppendLine($"ALTER USER '{u}'@'{host}' IDENTIFIED BY '{p}';");
            sql.AppendLine($"GRANT ALL PRIVILEGES ON *.* TO '{u}'@'{host}' WITH GRANT OPTION;");
        }
        sql.AppendLine("FLUSH PRIVILEGES;");
        // init-file 里反斜杠会被当转义符，路径已统一成正斜杠；文件本身用 UTF-8 无 BOM
        File.WriteAllText(file, sql.ToString(), new UTF8Encoding(false));
    }

    private async Task<bool> StartPostgreSqlAsync(ServiceDefinition def, string key, CancellationToken ct)
    {
        var instance = Runtimes.Resolve(RuntimeKind.PostgreSql);
        if (instance is null) return Error("未安装 PostgreSQL，请先到「运行环境」安装 PostgreSQL。");
        var root = RuntimeManager.RootOf(instance);
        var data = Path.Combine(Paths.ServiceDataDir(ServiceKind.PostgreSql), "pgdata");
        Directory.CreateDirectory(data);
        var pgCtl = instance.ExecutablePath;
        var initDb = RuntimeManager.FindSibling(instance, "initdb.exe");
        if (!File.Exists(Path.Combine(data, "PG_VERSION")))
        {
            if (initDb is null) return Error("PostgreSQL 目录中未找到 initdb.exe");
            PanelLog.Info("First PostgreSQL start: running initdb (do not run as administrator)…");
            var (okInit, output) = await RunOneShotAsync(initDb,
                $"-D \"{data}\" -U postgres -A trust -E UTF8", root,
                Paths.LogFile(key + "-init"), 180000, ct).ConfigureAwait(false);
            PanelLog.AppendProcessLog(Paths.LogFile(key + "-init"), output);
            if (!okInit) return Error($"initdb 失败（若以管理员身份运行会失败），详见 {Paths.LogFile(key + "-init")}");
        }

        // 启动前先放开回环 trust，启动后通过 psql 同步面板配置的账号密码，
        // 再把 pg_hba.conf 收紧为 scram-sha-256 并重载，保证面板里的账号密码真正生效。
        var user = string.IsNullOrWhiteSpace(def.UserName) ? "postgres" : def.UserName.Trim();
        var password = def.Password ?? "";
        var hba = Path.Combine(data, "pg_hba.conf");
        File.WriteAllText(hba, "local all all trust\r\n" +
                               "host all all 127.0.0.1/32 trust\r\n" +
                               "host all all ::1/128 trust\r\n", new UTF8Encoding(false));

        var proc = GetOrCreate(key, "PostgreSQL");
        var started = await proc.StartAsync(new LaunchOptions
        {
            Key = key, Title = "PostgreSQL", Executable = pgCtl,
            Arguments = $"-D \"{data}\" -l \"{Paths.LogFile(key)}\" -o \"-p {def.Port} -h {def.BindAddress}\" -w start",
            WorkingDirectory = Path.GetDirectoryName(pgCtl) ?? root,
            LogFile = Paths.LogFile(key), WaitForPort = def.Port, WaitTimeoutMs = 60000,
            Detached = true
        }, ct).ConfigureAwait(false);
        if (!started) return false;

        var psql = RuntimeManager.FindSibling(instance, "psql.exe");
        if (psql is null)
        {
            PanelLog.Warn("PostgreSQL psql.exe not found; skip account sync");
            return true;
        }
        var usePassword = password.Length > 0;
        if (usePassword || !user.Equals("postgres", StringComparison.OrdinalIgnoreCase))
        {
            var sqlFile = Path.Combine(data, "mypanel-account.sql");
            var ident = user.Replace("\"", "\"\"");
            var literal = user.Replace("'", "''");
            var pwdLiteral = password.Replace("'", "''");
            // 没填密码时保持免密（trust）登录，只补建自定义角色，不清空 postgres 的已有密码
            var sql = usePassword
                ? $"""
DO $$
BEGIN
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '{literal}') THEN
    CREATE ROLE "{ident}" LOGIN SUPERUSER PASSWORD '{pwdLiteral}';
  ELSE
    ALTER ROLE "{ident}" WITH LOGIN SUPERUSER PASSWORD '{pwdLiteral}';
  END IF;
END
$$;
ALTER ROLE postgres WITH LOGIN SUPERUSER PASSWORD '{pwdLiteral}';
"""
                : $"""
DO $$
BEGIN
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '{literal}') THEN
    CREATE ROLE "{ident}" LOGIN SUPERUSER;
  ELSE
    ALTER ROLE "{ident}" WITH LOGIN SUPERUSER;
  END IF;
END
$$;
""";
            File.WriteAllText(sqlFile, sql, new UTF8Encoding(false));
            var (okSync, syncOut) = await RunOneShotAsync(psql,
                $"-h 127.0.0.1 -p {def.Port} -U postgres -d postgres -v ON_ERROR_STOP=1 -f \"{sqlFile}\"",
                root, Paths.LogFile(key + "-sync"), 30000, ct).ConfigureAwait(false);
            PanelLog.AppendProcessLog(Paths.LogFile(key + "-sync"), syncOut);
            if (!okSync)
            {
                await proc.StopAsync(ct).ConfigureAwait(false);
                return Error($"PostgreSQL 账号同步失败：{syncOut.Trim()}");
            }
        }
        var lanBind = !string.Equals(def.BindAddress, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(def.BindAddress, "localhost", StringComparison.OrdinalIgnoreCase);
        if (!usePassword)
        {
            // 面板里没填密码：回到免密 trust，避免刚 initdb 完就收紧成 scram 导致谁都连不上
            var trust = new StringBuilder();
            trust.AppendLine("local all all trust");
            trust.AppendLine("host all all 127.0.0.1/32 trust");
            trust.AppendLine("host all all ::1/128 trust");
            if (lanBind) trust.AppendLine("host all all 0.0.0.0/0 trust");
            File.WriteAllText(hba, trust.ToString(), new UTF8Encoding(false));
            Fs.RunAndCapture(pgCtl, $"-D \"{data}\" reload", 10000);
            return true;
        }
        var scram = new StringBuilder();
        scram.AppendLine("local all all scram-sha-256");
        scram.AppendLine("host all all 127.0.0.1/32 scram-sha-256");
        scram.AppendLine("host all all ::1/128 scram-sha-256");
        if (lanBind) scram.AppendLine("host all all 0.0.0.0/0 scram-sha-256");
        File.WriteAllText(hba, scram.ToString(), new UTF8Encoding(false));
        Fs.RunAndCapture(pgCtl, $"-D \"{data}\" reload", 10000);

        // 用面板配置的账号密码做一次真实登录校验，确认密码认证已经生效
        {
            var uri = $"postgresql://{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(password)}@127.0.0.1:{def.Port}/postgres";
            var (okLogin, loginOut) = await RunOneShotAsync(psql,
                $"-w -d \"{uri}\" -tAc \"SELECT 1\"",
                root, Paths.LogFile(key + "-auth"), 15000, ct).ConfigureAwait(false);
            if (!okLogin)
            {
                PanelLog.Warn($"PostgreSQL password check failed: {loginOut.Trim()}");
                return Error("PostgreSQL 已启动，但用面板配置的账号密码登录失败，请检查用户名与密码。");
            }
        }
        return true;
    }

    private async Task<bool> StartMongoDBAsync(ServiceDefinition def, string key, CancellationToken ct)
    {
        var instance = Runtimes.Resolve(RuntimeKind.MongoDB);
        if (instance is null) return Error("未安装 MongoDB，请先到「运行环境」安装 MongoDB。");
        var data = Path.Combine(Paths.ServiceDataDir(ServiceKind.MongoDB), "db");
        Directory.CreateDirectory(data);
        var mongod = instance.ExecutablePath;
        var user = string.IsNullOrWhiteSpace(def.UserName) ? "admin" : def.UserName.Trim();
        var password = def.Password ?? "";
        var useAuth = password.Length > 0;

        if (useAuth)
        {
            // MongoDB 没有随包提供 shell，这里先在回环地址上以无认证方式启动一次，
            // 用内置的极简线协议客户端创建 / 更新管理员账号，再以 --auth 正式启动。
            var syncKey = key + "-sync";
            var syncProc = GetOrCreate(syncKey, "MongoDB account sync");
            var syncStarted = await syncProc.StartAsync(new LaunchOptions
            {
                Key = syncKey, Title = "MongoDB sync", Executable = mongod,
                Arguments = $"--dbpath \"{data}\" --bind_ip 127.0.0.1 --port {def.Port} --logpath \"{Paths.LogFile(syncKey)}\" --logappend",
                WorkingDirectory = Path.GetDirectoryName(mongod) ?? Paths.Root,
                LogFile = Paths.LogFile(syncKey), WaitForPort = def.Port, WaitTimeoutMs = 60000,
                Detached = true
            }, ct).ConfigureAwait(false);
            if (!syncStarted)
            {
                if (PortProbe.IsOpenAsync(def.Port, 200, ct).GetAwaiter().GetResult())
                    return Error("MongoDB 端口被占用，无法同步账号密码");
                return false;
            }
            bool okSync;
            string syncError;
            try
            {
                (okSync, syncError) = await MongoCredentials.UpsertAdminAsync(def.Port, user, password, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                await syncProc.StopAsync(CancellationToken.None).ConfigureAwait(false);
                lock (_gate) _processes.Remove(syncKey);
            }
            if (!okSync)
                return Error($"MongoDB 账号同步失败：{syncError}");
        }

        var args = $"--dbpath \"{data}\" --bind_ip {def.BindAddress} --port {def.Port} --logpath \"{Paths.LogFile(key)}\" --logappend"
                   + (useAuth ? " --auth" : "");
        var proc = GetOrCreate(key, "MongoDB");
        return await proc.StartAsync(new LaunchOptions
        {
            Key = key, Title = "MongoDB", Executable = mongod,
            Arguments = args,
            WorkingDirectory = Path.GetDirectoryName(mongod) ?? Paths.Root,
            LogFile = Paths.LogFile(key), WaitForPort = def.Port, WaitTimeoutMs = 60000,
            Detached = true
        }, ct).ConfigureAwait(false);
    }

    private static string SqlServerInstanceName(string version) => RuntimeManager.SqlServerInstanceName(version);

    private async Task<bool> StartSqlServerAsync(ServiceDefinition def, string key, CancellationToken ct)
    {
        var instance = Runtimes.Resolve(RuntimeKind.SqlServer);
        if (instance is null) return Error("未安装 SQL Server，请先到「运行环境」安装 SQL Server。");
        var instanceName = SqlServerInstanceName(instance.Version);
        // 端口固定写注册表 + 启动服务合并到同一次提权里，避免连续弹两次 UAC。
        // 默认 1433 也显式固定，避免命名实例走动态端口。
        var regSet = "";
        try
        {
            var query = Fs.RunAndCapture("reg.exe",
                $"query \"HKLM\\SOFTWARE\\Microsoft\\Microsoft SQL Server\\Instance Names\\SQL\" /v {instanceName}", 5000);
            var id = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (!string.IsNullOrWhiteSpace(id) && !id.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) &&
                !id.StartsWith("End", StringComparison.OrdinalIgnoreCase) &&
                id.Trim().StartsWith("MSSQL", StringComparison.OrdinalIgnoreCase))
            {
                var keyPath = $"HKLM\\SOFTWARE\\Microsoft\\Microsoft SQL Server\\{id.Trim()}\\MSSQLServer\\SuperSocketNetLib\\Tcp\\IPAll";
                regSet = $"reg add \"{keyPath}\" /v TcpPort /t REG_SZ /d {def.Port} /f && " +
                         $"reg add \"{keyPath}\" /v TcpDynamicPorts /t REG_SZ /d \"\" /f && ";
            }
        }
        catch (Exception ex) { PanelLog.Warn("Failed to configure SQL Server port: " + ex.Message); }

        var (ok, _, output) = await ElevatedRunner.RunAsync($"{regSet}net start \"MSSQL${instanceName}\"", "", 120000, ct)
            .ConfigureAwait(false);
        if (!ok && !await WaitForPortAsync(def.Port, 15000, ct).ConfigureAwait(false))
            return Error($"SQL Server 启动失败：{output.Trim()}");

        await SyncSqlServerLoginAsync(def, instance, key, ct).ConfigureAwait(false);
        return true;
    }

    private async Task SyncSqlServerLoginAsync(ServiceDefinition def, RuntimeInstance instance, string key, CancellationToken ct)
    {
        try
        {
            // sqlcmd 随安装介质放到 Shared / Client SDK 等子目录里，必须递归查找；
            // 找不到时再兜底扫系统 Program Files 下的 SQL Server 目录。
            var sqlcmd = FindInDir(Path.Combine(Paths.RuntimesDir, "sqlserver", instance.Version), "sqlcmd.exe")
                         ?? FindInDir(Path.Combine(RuntimeManager.RootOf(instance), "Tools"), "sqlcmd.exe")
                         ?? Fs.FindExecutable(RuntimeManager.RootOf(instance), "sqlcmd.exe")
                         ?? Fs.FindExecutable(Path.Combine(
                             Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                             "Microsoft SQL Server"), "sqlcmd.exe");
            if (sqlcmd is null)
            {
                PanelLog.Warn("sqlcmd not found; SQL Server login sync skipped");
                return;
            }
            var user = string.IsNullOrWhiteSpace(def.UserName) ? "sa" : def.UserName.Trim();
            var password = def.Password ?? "";
            if (password.Length == 0) return;
            var u = user.Replace("]", "]]");
            var p = password.Replace("'", "''");
            var literal = user.Replace("'", "''");
            var sql = $"IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'{literal}') " +
                      $"CREATE LOGIN [{u}] WITH PASSWORD = N'{p}', CHECK_POLICY = OFF; " +
                      $"ELSE ALTER LOGIN [{u}] WITH PASSWORD = N'{p}', CHECK_POLICY = OFF; " +
                      $"IF IS_SRVROLEMEMBER('sysadmin', N'{literal}') = 0 ALTER SERVER ROLE sysadmin ADD MEMBER [{u}];";
            var (ok, output) = await RunOneShotAsync(sqlcmd,
                $"-S 127.0.0.1,{def.Port} -E -C -b -Q \"{sql}\"",
                RuntimeManager.RootOf(instance), Paths.LogFile(key + "-sync"), 30000, ct).ConfigureAwait(false);
            if (!ok) PanelLog.Warn($"SQL Server login sync failed: {output.Trim()}");
        }
        catch (Exception ex) { PanelLog.Warn("SQL Server login sync error: " + ex.Message); }
    }

    private async Task<bool> StartOracleAsync(ServiceDefinition def, string key, CancellationToken ct)
    {
        var instance = Runtimes.Resolve(RuntimeKind.Oracle);
        if (instance is null) return Error("未安装 Oracle，请先到「运行环境」安装 Oracle。");
        var (ok, _, output) = await ElevatedRunner.RunAsync("net start OracleServiceFREE", "", 180000, ct)
            .ConfigureAwait(false);
        if (!ok && !await WaitForPortAsync(def.Port, 15000, ct).ConfigureAwait(false))
            return Error($"Oracle 启动失败：{output.Trim()}");
        await SyncOraclePasswordAsync(def, instance, key, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 尽力同步 Oracle 的 SYSTEM / SYS 密码：用 sqlplus 本机 OS 认证（/ as sysdba）执行 ALTER USER。
    /// 当前用户不在 ORA_DBA 组或 Oracle 未启用 OS 认证时登录会失败，只记警告，不阻断服务启动。
    /// </summary>
    private async Task SyncOraclePasswordAsync(ServiceDefinition def, RuntimeInstance instance, string key, CancellationToken ct)
    {
        try
        {
            var sqlplus = instance.ExecutablePath;
            if (!File.Exists(sqlplus)) return;
            var password = def.Password ?? "";
            if (password.Length == 0) return;
            var pwd = password.Replace("\"", "\"\"");
            var sqlFile = Path.Combine(Paths.ServiceDataDir(ServiceKind.Oracle), "mypanel-account.sql");
            Directory.CreateDirectory(Path.GetDirectoryName(sqlFile)!);
            File.WriteAllText(sqlFile,
                $"ALTER USER SYSTEM IDENTIFIED BY \"{pwd}\";\nALTER USER SYS IDENTIFIED BY \"{pwd}\";\nEXIT;\n",
                new UTF8Encoding(false));
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ORACLE_SID"] = "FREE"
            };
            // 走提权执行器容易被 UAC 反复打断；先直接以当前用户尝试，更符合本地开发场景。
            var (ok, output) = await RunOneShotAsync(sqlplus,
                $"-S / as sysdba @\"{sqlFile}\"", RuntimeManager.RootOf(instance), Paths.LogFile(key + "-sync"),
                30000, ct, env).ConfigureAwait(false);
            if (!ok) PanelLog.Warn($"Oracle password sync skipped: {output.Trim()}");
        }
        catch (Exception ex) { PanelLog.Warn("Oracle password sync error: " + ex.Message); }
    }

    private static async Task<bool> WaitForPortAsync(int port, int timeoutMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (await PortProbe.IsOpenAsync(port, 200, ct).ConfigureAwait(false)) return true;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        return false;
    }

    public async Task StopServiceAsync(ServiceKind kind, CancellationToken ct = default)
    {
        var def = Config.Service(kind);
        var key = SvcKey(kind);
        var proc = GetProcess(key);
        var owner = def.Port > 0 ? FindPortListener(def.Port) : null;
        var ownedByUs = proc is { IsAlive: true } ||
                        (owner is { } current && IsManagedRuntimePath(current.Path));
        if (def.Port > 0 && owner is { } foreign && !ownedByUs)
        {
            // 端口被系统里另装的同名服务或其它程序占着：绝不能拿面板的 CLI 去 shutdown 别人的进程
            PanelLog.Warn($"Skip stopping {kind}: port {def.Port} is held by external process {foreign.Name} (PID {foreign.Pid})");
            await RefreshAsync(ct).ConfigureAwait(false);
            return;
        }

        // 优先使用各服务自带的优雅停止方式（用实际在跑的那个版本）
        if (owner is { } runningOwner && RuntimeVersionOfPath(runningOwner.Path) is { } runningVersion)
            lock (_gate) _serviceVersions[kind] = runningVersion;
        try
        {
            switch (kind)
            {
                case ServiceKind.Nginx:
                {
                    var exe = ResolveServiceRuntime(ServiceKind.Nginx)?.ExecutablePath;
                    if (exe is not null)
                        Fs.RunAndCapture(exe, $"-p \"{Paths.NginxDir}\" -c \"{Paths.NginxMainConf}\" -s quit", 6000);
                    break;
                }
                case ServiceKind.Redis:
                {
                    var instance = ResolveServiceRuntime(ServiceKind.Redis);
                    var cli = instance is null ? null : RuntimeManager.FindSibling(instance, "redis-cli.exe");
                    if (cli is not null)
                    {
                        var auth = string.IsNullOrEmpty(def.Password) ? "" : $"-a {def.Password} ";
                        Fs.RunAndCapture(cli, $"{auth}-h 127.0.0.1 -p {def.Port} shutdown nosave", 5000);
                    }
                    break;
                }
                case ServiceKind.MySql:
                {
                    var instance = ResolveServiceRuntime(ServiceKind.MySql);
                    var admin = instance is null ? null : RuntimeManager.FindSibling(instance, "mysqladmin.exe");
                    if (admin is not null)
                    {
                        var pass = string.IsNullOrEmpty(def.Password) ? "" : $"-p{def.Password} ";
                        Fs.RunAndCapture(admin, $"-h 127.0.0.1 -P {def.Port} -u {def.UserName} {pass}shutdown", 8000);
                    }
                    break;
                }
                case ServiceKind.MariaDB:
                {
                    var instance = ResolveServiceRuntime(ServiceKind.MariaDB);
                    var admin = instance is null ? null : FindInDir(
                        Path.GetDirectoryName(instance.ExecutablePath) ?? "",
                        "mariadb-admin.exe", "mysqladmin.exe");
                    if (admin is not null)
                    {
                        var pass = string.IsNullOrEmpty(def.Password) ? "" : $"-p{def.Password} ";
                        var user = string.IsNullOrEmpty(def.UserName) ? "root" : def.UserName;
                        Fs.RunAndCapture(admin, $"-h 127.0.0.1 -P {def.Port} -u {user} {pass}shutdown", 8000);
                    }
                    break;
                }
                case ServiceKind.PostgreSql:
                {
                    var instance = ResolveServiceRuntime(ServiceKind.PostgreSql);
                    if (instance is not null)
                    {
                        var data = Path.Combine(Paths.ServiceDataDir(ServiceKind.PostgreSql), "pgdata");
                        Fs.RunAndCapture(instance.ExecutablePath, $"-D \"{data}\" -m fast -w stop", 15000);
                    }
                    break;
                }
                case ServiceKind.MongoDB:
                {
                    var instance = ResolveServiceRuntime(ServiceKind.MongoDB);
                    if (instance is not null)
                    {
                        var data = Path.Combine(Paths.ServiceDataDir(ServiceKind.MongoDB), "db");
                        Fs.RunAndCapture(instance.ExecutablePath, $"--dbpath \"{data}\" --shutdown", 20000);
                    }
                    break;
                }
                case ServiceKind.SqlServer:
                {
                    var version = ResolveServiceRuntime(ServiceKind.SqlServer)?.Version ?? "2025";
                    await ElevatedRunner.RunAsync($"net stop \"MSSQL${SqlServerInstanceName(version)}\"", "", 120000, ct)
                        .ConfigureAwait(false);
                    break;
                }
                case ServiceKind.Oracle:
                {
                    await ElevatedRunner.RunAsync("net stop OracleServiceFREE", "", 120000, ct).ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (Exception ex) { PanelLog.Warn($"Failed to gracefully stop {kind}: {ex.Message}"); }

        if (proc is not null) await proc.StopAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            _ports.Remove(key);
            _serviceVersions.Remove(kind);
        }
        await RefreshAsync(ct).ConfigureAwait(false);
        PanelLog.Info($"Stopped service {KindText.Service(kind)}");
    }

    public async Task<bool> ReloadNginxAsync()
    {
        try
        {
            var exe = ResolveServiceRuntime(ServiceKind.Nginx)?.ExecutablePath;
            if (exe is null) return false;
            var port = Config.HttpPort;
            if (!await PortProbe.IsOpenAsync(port, 200).ConfigureAwait(false)) return false;
            var output = Fs.RunAndCapture(exe, $"-p \"{Paths.NginxDir}\" -c \"{Paths.NginxMainConf}\" -s reload", 6000);
            PanelLog.Info("Nginx config reloaded " + (string.IsNullOrWhiteSpace(output) ? "" : output));
            return true;
        }
        catch (Exception ex) { PanelLog.Warn("Nginx reload failed: " + ex.Message); return false; }
    }

    // ---------- 批量 ----------
    /// <summary>
    /// 一键启动：所有「已安装」的后台服务（Nginx 优先）→ 所有「已启用」的站点。
    ///
    /// 服务清单由 ServiceCatalog.Installed(Config) 从实际已安装的运行时动态推导，
    /// 不看 Config.AutoStartServices（那个开关只管「随面板启动」），也不遍历 Config.Services
    /// 这份静态清单。所以用户以后新装 Redis / MySQL / PostgreSQL 或任意新登记的服务，
    /// 一键启动都会自动带上，不用再改这里。单个服务失败只记下来，不影响其余服务与站点。
    /// </summary>
    public async Task StartAllAsync(CancellationToken ct = default)
    {
        LastError = null;
        var services = ServiceCatalog.Installed(Config);
        var sites = Config.Sites.Where(s => s.Enabled).ToList();
        PanelLog.Info($"Start all: {services.Count} installed service(s) → {sites.Count} enabled site(s)");

        var failures = new List<string>();
        foreach (var kind in services.OrderBy(k => k == ServiceKind.Nginx ? 0 : 1).ThenBy(k => (int)k))
        {
            ct.ThrowIfCancellationRequested();
            var runtime = ServiceCatalog.RuntimeOf(kind);
            if (runtime is null || Runtimes.ResolveExecutable(runtime.Value) is null) continue;
            PanelLog.Info($"Start all: service {KindText.Service(kind)}");
            var ok = await StartServiceAsync(kind, ct).ConfigureAwait(false);
            // StartServiceAsync 成功时会清空 LastError，所以错误要在每次调用后立刻取
            if (!ok && !string.IsNullOrWhiteSpace(LastError))
                failures.Add($"{KindText.Service(kind)}：{LastError}");
        }

        foreach (var site in sites)
        {
            ct.ThrowIfCancellationRequested();
            PanelLog.Info($"Start all: site {site.Name}");
            await StartSiteAsync(site, ct).ConfigureAwait(false);
        }
        // 开启外网访问的站点在站点启动后恢复隧道（后台进行，不阻塞一键启动）
        foreach (var site in sites.Where(s => s.TunnelEnabled))
            Tunnel.ResumeInBackground(site);
        await RefreshAsync(ct).ConfigureAwait(false);
        if (failures.Count > 0)
            Error("部分服务启动失败：" + string.Join("；", failures.Distinct()));
    }

    /// <summary>
    /// 启动面板默认等价于「一键启动」：全部已安装服务（动态发现）+ 全部已启用站点，
    /// 不再只拉起勾了自启的站点顺带一个 Nginx。用户在设置里关掉开关后，
    /// 才退回「只启动勾了随面板启动的站点」的旧行为。
    /// </summary>
    public async Task AutoStartAsync(CancellationToken ct = default)
    {
        if (Config.AutoStartServices)
        {
            PanelLog.Info("Panel startup: running Start all (all services + all enabled sites)");
            await StartAllAsync(ct).ConfigureAwait(false);
            return;
        }

        var sites = Config.Sites.Where(s => s.Enabled && s.AutoStart).ToList();
        if (sites.Count == 0) return;
        PanelLog.Info($"Starting with panel: {sites.Count} site(s)");
        await StartServiceAsync(ServiceKind.Nginx, ct).ConfigureAwait(false);
        foreach (var site in sites)
        {
            ct.ThrowIfCancellationRequested();
            await StartSiteAsync(site, ct).ConfigureAwait(false);
            if (site.TunnelEnabled) Tunnel.ResumeInBackground(site);
        }
        await RefreshAsync(ct).ConfigureAwait(false);
    }

    public async Task StopAllAsync(CancellationToken ct = default)
    {
        // 先断开全部外网隧道，再停站点与服务
        await Tunnel.StopAllAsync(ct).ConfigureAwait(false);
        foreach (var site in Config.Sites.Where(s => s.Kind != SiteKind.Static).ToList())
            await StopSiteAsync(site, ct).ConfigureAwait(false);
        foreach (ServiceKind k in Enum.GetValues<ServiceKind>())
            if (GetState(SvcKey(k)) != RunState.Stopped)
                await StopServiceAsync(k, ct).ConfigureAwait(false);
        List<ManagedProcess> all;
        lock (_gate)
        {
            all = _processes.Values.ToList();
            _ports.Clear();
            _serviceVersions.Clear();
        }
        foreach (var p in all) await p.StopAsync(ct).ConfigureAwait(false);
        await RefreshAsync(ct).ConfigureAwait(false);
    }

    private bool Error(string message)
    {
        LastError = message;
        PanelLog.Error(message);
        Changed?.Invoke();
        return false;
    }

    private static async Task<(bool Ok, string Output)> RunOneShotAsync(
        string exe, string args, string workDir, string logFile, int timeoutMs, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null)
    {
        if (!File.Exists(exe)) return (false, $"Executable not found: {exe}");
        Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (env is not null)
            foreach (var (k, v) in env) psi.Environment[k] = v;
        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start process");
            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            var errTask = p.StandardError.ReadToEndAsync(ct);
            var wait = p.WaitForExitAsync(ct);
            var done = await Task.WhenAny(wait, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
            if (done != wait)
            {
                try { p.Kill(true); } catch { }
                return (false, "Initialization timed out");
            }
            var output = await outTask.ConfigureAwait(false) + await errTask.ConfigureAwait(false);
            PanelLog.AppendProcessLog(logFile, output);
            return (p.ExitCode == 0, output);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}

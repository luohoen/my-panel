using System.Text.Json.Serialization;

namespace MyPanel.Core.Models;

/// <summary>站点类型。</summary>
public enum SiteKind
{
    Static,
    Php,
    Python,
    NodeJs,
    Go,
    Java
}

    /// <summary>面板内置的基础服务。</summary>
public enum ServiceKind
{
    Nginx,
    Redis,
    MySql,
    MariaDB,
    PostgreSql,
    MongoDB,
    SqlServer,
    Oracle
}

/// <summary>可托管的运行时/中间件类型。</summary>
public enum RuntimeKind
{
    Php,
    Python,
    NodeJs,
    Go,
    Java,
    Nginx,
    Redis,
    MySql,
    PostgreSql,

    /// <summary>DBX 多数据库管理客户端（桌面工具，装完直接可用）。</summary>
    Dbx,

    /// <summary>Rust 官方独立工具链（rustc + cargo）。</summary>
    Rust,

    /// <summary>Visual Studio Code 便携版。</summary>
    VsCode,

    /// <summary>Composer（PHP 包管理器，依赖已安装的 PHP）。</summary>
    Composer,

    /// <summary>Apache Maven（Java 包管理器，依赖已安装的 JDK）。</summary>
    Maven,

    /// <summary>Git for Windows 便携版（MinGit zip，解压即用）。</summary>
    Git,

    /// <summary>Apache HTTP Server（Windows 免安装 zip）。</summary>
    Apache,

    /// <summary>Caddy Web Server（官方 windows_amd64 zip）。</summary>
    Caddy,

    /// <summary>Apache Tomcat（Windows x64 免安装 zip）。</summary>
    Tomcat,

    /// <summary>.NET SDK（官方 win-x64 zip，含 dotnet 命令行）。</summary>
    DotNet,

    /// <summary>Ruby（RubyInstaller 官方 7z 便携包）。</summary>
    Ruby,

    /// <summary>MongoDB Community Server（官方 Windows x64 免安装 zip）。</summary>
    MongoDB,

    /// <summary>MariaDB Community Server（官方 Windows x64 免安装 zip）。</summary>
    MariaDB,

    /// <summary>Microsoft SQL Server Express（官方安装器）。</summary>
    SqlServer,

    /// <summary>Oracle AI Database Free（官方 Windows x64 安装包）。</summary>
    Oracle,

    /// <summary>Cloudflare Tunnel 官方客户端（内网穿透，一键把本地站点发布到公网）。</summary>
    Cloudflared,

    /// <summary>Gradle（Java 构建工具，依赖已安装的 JDK）。</summary>
    Gradle,

    /// <summary>OpenIDEA（AI 代码编辑器，Windows 便携版）。</summary>
    OpenIdea,

    /// <summary>OpenCode 桌面端（AI 编程 Agent）。</summary>
    OpenCode,

    /// <summary>WorkBuddy 桌面端（AI Agent 工具）。</summary>
    WorkBuddy,

    /// <summary>TRAE IDE（AI 编程编辑器）。</summary>
    Trae,

    /// <summary>Qoder IDE（AI 编程编辑器）。</summary>
    Qoder,

    /// <summary>ZCode（AI 编程编辑器）。</summary>
    Zcode,

    /// <summary>MiniMax Code（AI Agent 工具）。</summary>
    MiniMaxCode,

    /// <summary>Claude Code（Anthropic 官方命令行 Agent）。</summary>
    ClaudeCode,

    /// <summary>Codex（OpenAI 官方命令行 Agent）。</summary>
    Codex,

    /// <summary>Cursor（AI 代码编辑器）。</summary>
    Cursor
}

/// <summary>工具软件页的分组。</summary>
public enum ToolGroup
{
    /// <summary>基础工具：Git / Cloudflare Tunnel / DBX。</summary>
    Basic,

    /// <summary>包管理器：Composer / Maven / Gradle。</summary>
    PackageManager,

    /// <summary>编辑器：VS Code / OpenIDEA。</summary>
    Editor,

    /// <summary>Agent 工具：OpenCode / WorkBuddy / TRAE / Qoder / ZCode / MiniMax Code / Claude Code / Codex / Cursor。</summary>
    Agent
}

/// <summary>运行环境页的分组（枚举顺序决定页面分组顺序：语言运行时 → Web 服务器 → 数据库）。</summary>
public enum RuntimeCategory
{
    Language,

    /// <summary>Web 服务器：Nginx / Apache / Caddy / Tomcat。</summary>
    WebServer,

    Database,

    /// <summary>工具软件（已独立到「工具软件」页，不再出现在运行环境页）。</summary>
    Tool
}

public enum RunState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Failed
}

public static class KindText
{
    public static string Site(SiteKind kind) => kind switch
    {
        SiteKind.Static => "纯静态",
        SiteKind.Php => "PHP",
        SiteKind.Python => "Python",
        SiteKind.NodeJs => "Node.js",
        SiteKind.Go => "Go",
        SiteKind.Java => "Java",
        _ => kind.ToString()
    };

    /// <summary>日志用英文站点类型名（日志固定英文，不随界面语言变化）。</summary>
    public static string SiteEnglish(SiteKind kind) => kind switch
    {
        SiteKind.Static => "Static",
        _ => Site(kind)
    };

    public static string Service(ServiceKind kind) => kind switch
    {
        ServiceKind.Nginx => "Nginx",
        ServiceKind.Redis => "Redis",
        ServiceKind.MySql => "MySQL",
        ServiceKind.MariaDB => "MariaDB",
        ServiceKind.PostgreSql => "PostgreSQL",
        ServiceKind.MongoDB => "MongoDB",
        ServiceKind.SqlServer => "SQL Server",
        ServiceKind.Oracle => "Oracle",
        _ => kind.ToString()
    };

    public static string Runtime(RuntimeKind kind) => kind switch
    {
        RuntimeKind.Php => "PHP",
        RuntimeKind.Python => "Python",
        RuntimeKind.NodeJs => "Node.js",
        RuntimeKind.Go => "Go",
        RuntimeKind.Java => "Java / JDK",
        RuntimeKind.Nginx => "Nginx",
        RuntimeKind.Redis => "Redis",
        RuntimeKind.MySql => "MySQL",
        RuntimeKind.PostgreSql => "PostgreSQL",
        RuntimeKind.Dbx => "DBX",
        RuntimeKind.Rust => "Rust",
        RuntimeKind.VsCode => "VS Code",
        RuntimeKind.Composer => "Composer",
        RuntimeKind.Maven => "Maven",
        RuntimeKind.Git => "Git",
        RuntimeKind.Apache => "Apache",
        RuntimeKind.Caddy => "Caddy",
        RuntimeKind.Tomcat => "Tomcat",
        RuntimeKind.DotNet => ".NET",
        RuntimeKind.Ruby => "Ruby",
        RuntimeKind.MongoDB => "MongoDB",
        RuntimeKind.MariaDB => "MariaDB",
        RuntimeKind.SqlServer => "SQL Server",
        RuntimeKind.Oracle => "Oracle",
        RuntimeKind.Cloudflared => "Cloudflare Tunnel",
        RuntimeKind.Gradle => "Gradle",
        RuntimeKind.OpenIdea => "OpenIDEA",
        RuntimeKind.OpenCode => "OpenCode",
        RuntimeKind.WorkBuddy => "WorkBuddy",
        RuntimeKind.Trae => "TRAE",
        RuntimeKind.Qoder => "Qoder",
        RuntimeKind.Zcode => "ZCode",
        RuntimeKind.MiniMaxCode => "MiniMax Code",
        RuntimeKind.ClaudeCode => "Claude Code",
        RuntimeKind.Codex => "Codex",
        RuntimeKind.Cursor => "Cursor",
        _ => kind.ToString()
    };

    public static string Category(RuntimeCategory category) => category switch
    {
        RuntimeCategory.Language => "语言运行时",
        RuntimeCategory.Database => "数据库",
        RuntimeCategory.WebServer => "Web 服务器",
        RuntimeCategory.Tool => "工具软件",
        _ => category.ToString()
    };

    public static string ToolGroupName(ToolGroup group) => group switch
    {
        ToolGroup.Basic => "基础工具",
        ToolGroup.PackageManager => "包管理器",
        ToolGroup.Editor => "编辑器",
        ToolGroup.Agent => "Agent 工具",
        _ => group.ToString()
    };

    public static string State(RunState state) => state switch
    {
        RunState.Stopped => "已停止",
        RunState.Starting => "启动中",
        RunState.Running => "运行中",
        RunState.Stopping => "停止中",
        RunState.Failed => "异常",
        _ => state.ToString()
    };

    public static SiteKind SiteFromString(string? value) =>
        Enum.TryParse<SiteKind>(value, true, out var v) ? v : SiteKind.Static;
}

public sealed class SiteDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "新站点";
    public SiteKind Kind { get; set; } = SiteKind.Static;
    public string RootPath { get; set; } = "";
    public string Domains { get; set; } = "localhost";
    public int ListenPort { get; set; }

    /// <summary>PHP 站点使用的 FastCGI 端口；由面板按版本自动分配。</summary>
    public int PhpCgiPort { get; set; }

    /// <summary>
    /// 域名与其它站点重复时的独立访问端口（0 = 用统一入口）。
    /// Nginx 对重复 server_name 只认第一个 server，多个站点同名会全部落到第一个站点上，
    /// 所以给这些站点各开一个专属端口，面板「打开」按钮走专属端口直达对应站点。
    /// </summary>
    public int AccessPort { get; set; }

    /// <summary>绑定的运行时版本（PHP / Python / Node.js / Go / Java）。</summary>
    public string RuntimeVersion { get; set; } = "";

    /// <summary>入口文件，如 app.js、server.py、app.jar、main:app。</summary>
    public string EntryPoint { get; set; } = "";

    /// <summary>自定义启动命令，支持 {exe} {port} {root} {entry} 占位符；留空则使用内置模板。</summary>
    public string StartCommand { get; set; } = "";

    /// <summary>额外环境变量，KEY=VALUE，每行一条。</summary>
    public string EnvironmentText { get; set; } = "";

    /// <summary>Nginx 伪静态预设编号（见 RewritePresets）；default = 按站点类型使用内置默认规则。</summary>
    public string RewritePreset { get; set; } = "default";

    /// <summary>自定义伪静态规则（location / 级别的 nginx 指令，仅 custom 预设生效）。</summary>
    public string RewriteRules { get; set; } = "";

    public bool AutoStart { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 是否开启外网访问（Cloudflare Tunnel）。
    /// 开启后站点会分配独立访问端口，站点启动时自动拉起隧道，停止时一并停止。
    /// 默认使用快速隧道（地址重启后会变化）；配置了自有域名后走命名隧道（地址固定）。
    /// </summary>
    public bool TunnelEnabled { get; set; }

    /// <summary>外网访问通道："quick"（默认，临时地址）或 "named"（自有域名 / 命名隧道）。</summary>
    public string TunnelMode { get; set; } = "";

    /// <summary>命名隧道的公网域名，如 demo.example.com（仅在 TunnelMode = named 时使用）。</summary>
    public string TunnelHostname { get; set; } = "";

    /// <summary>命名隧道引用的凭据 Id（对应 PanelConfig.TunnelCredentials）。</summary>
    public string TunnelCredentialId { get; set; } = "";

    /// <summary>是否已配置并选用自有域名（命名隧道）。</summary>
    [JsonIgnore]
    public bool UsesNamedTunnel =>
        string.Equals(TunnelMode, "named", StringComparison.OrdinalIgnoreCase) &&
        HasNamedConfig;

    /// <summary>是否保存过自有域名配置（不区分当前是否选用）。</summary>
    [JsonIgnore]
    public bool HasNamedConfig =>
        !string.IsNullOrEmpty(TunnelHostname) && !string.IsNullOrEmpty(TunnelCredentialId);

    public bool CreatedSample { get; set; }

    [JsonIgnore]
    public string PrimaryDomain =>
        (Domains ?? "localhost").Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "localhost";

    [JsonIgnore]
    public IEnumerable<string> DomainList =>
        (Domains ?? "localhost").Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries);

    public Dictionary<string, string> ParseEnvironment()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (EnvironmentText ?? "").Split('\n', '\r'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var idx = line.IndexOf('=');
            if (idx <= 0) continue;
            result[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }
        return result;
    }
}

public sealed class ServiceDefinition
{
    public ServiceKind Kind { get; set; }
    public int Port { get; set; }
    public string BindAddress { get; set; } = "127.0.0.1";
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public bool AutoStart { get; set; }
    public string ExtraArguments { get; set; } = "";

    public static ServiceDefinition CreateDefault(ServiceKind kind) => kind switch
    {
        ServiceKind.Nginx => new ServiceDefinition { Kind = kind, Port = 80 },
        ServiceKind.Redis => new ServiceDefinition { Kind = kind, Port = 6379, UserName = "default" },
        ServiceKind.MySql => new ServiceDefinition { Kind = kind, Port = 3306, UserName = "root" },
        ServiceKind.MariaDB => new ServiceDefinition { Kind = kind, Port = 3307, UserName = "root" },
        ServiceKind.PostgreSql => new ServiceDefinition { Kind = kind, Port = 5432, UserName = "postgres" },
        ServiceKind.MongoDB => new ServiceDefinition { Kind = kind, Port = 27017, UserName = "admin" },
        ServiceKind.SqlServer => new ServiceDefinition { Kind = kind, Port = 1433, UserName = "sa" },
        ServiceKind.Oracle => new ServiceDefinition { Kind = kind, Port = 1521, UserName = "system" },
        _ => new ServiceDefinition { Kind = kind }
    };
}

public sealed class RuntimeInstance
{
    public RuntimeKind Kind { get; set; }
    public string Version { get; set; } = "";
    public string InstallPath { get; set; } = "";
    public string ExecutablePath { get; set; } = "";

    /// <summary>true = 用户从本机已有目录导入，卸载时不会删除目录。</summary>
    public bool Imported { get; set; }
    /// <summary>安装器写入 Windows「卸载或更改程序」的注册表键，卸载时精准清理。</summary>
    public List<string> UninstallKeys { get; set; } = [];
    public DateTime InstalledAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public string DisplayName => $"{KindText.Runtime(Kind)} {Version}";
}

/// <summary>
/// Cloudflare 命名隧道凭据（Token）。Token 是敏感信息，落盘前用 Windows DPAPI 加密，
/// 只在启动 cloudflared 时解密并通过环境变量传入，不写日志、不进命令行。
/// </summary>
public sealed class TunnelCredential
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Cloudflare 隧道";

    /// <summary>DPAPI（当前用户）加密后的 Tunnel Token（Base64）。</summary>
    public string TokenEnc { get; set; } = "";

    /// <summary>从 Token 解出的账号 Tag（用于打开 Cloudflare 控制台深链）。</summary>
    public string AccountTag { get; set; } = "";

    /// <summary>从 Token 解出的隧道 Id。</summary>
    public string TunnelId { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

/// <summary>某个运行时的在线版本列表缓存，随 panel.json 一起持久化，重启后不必重新联网获取。</summary>
public sealed class VersionCacheEntry
{
    public DateTime FetchedAt { get; set; }
    public List<string> Versions { get; set; } = [];
}

public sealed class PanelConfig
{
    public int SchemaVersion { get; set; } = 1;

    /// <summary>自定义数据根目录；为空则使用 %LOCALAPPDATA%\MyPanel。</summary>
    public string DataRoot { get; set; } = "";

    /// <summary>Nginx 对外 HTTP 端口（标准 HTTP 端口 80）。</summary>
    public int HttpPort { get; set; } = 80;

    public int PhpCgiBasePort { get; set; } = 9100;
    public int SitePortBase { get; set; } = 10000;
    /// <summary>启动面板时自动执行「一键启动」（全部已安装服务 + 全部已启用站点）。默认开启。</summary>
    public bool AutoStartServices { get; set; } = true;
    /// <summary>升级迁移标记：老配置里 AutoStartServices 默认是 false，升级时只自动打开一次，
    /// 之后用户在设置里关掉就不会再被翻回来。</summary>
    public bool AutoStartMigrated { get; set; }

    /// <summary>新建/编辑站点时自动把域名写入 hosts（会请求一次管理员授权）。</summary>
    public bool AutoSyncHosts { get; set; } = true;

    /// <summary>更新清单地址；留空则用安装目录下的 update.json，再没有就用官方默认地址。</summary>
    public string UpdateFeedUrl { get; set; } = "";

    /// <summary>界面语言：空 = 跟随系统（中文系统用中文，其余英文）；"zh" / "en" 为手动指定。</summary>
    public string Language { get; set; } = "";

    public List<SiteDefinition> Sites { get; set; } = [];
    public List<ServiceDefinition> Services { get; set; } = [];
    public List<RuntimeInstance> Runtimes { get; set; } = [];

    /// <summary>全机保存的 Cloudflare 命名隧道凭据；多个站点可复用同一个隧道。</summary>
    public List<TunnelCredential> TunnelCredentials { get; set; } = [];

    /// <summary>每种运行时的默认版本（为空时使用最新已安装版本）。</summary>
    public Dictionary<string, string> ActiveVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>每种运行时写进用户 PATH 与系统 PATH 的版本（每种最多一个，即默认版本）。</summary>
    public Dictionary<string, string> PathVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>在线版本列表缓存：key = RuntimeKind.ToString()。</summary>
    public Dictionary<string, VersionCacheEntry> OnlineVersions { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public void EnsureDefaults()
    {
        Sites ??= [];
        Runtimes ??= [];
        Services ??= [];
        TunnelCredentials ??= [];
        ActiveVersions ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        PathVersions ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        OnlineVersions ??= new Dictionary<string, VersionCacheEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in ServiceCatalog.All)
        {
            if (Services.All(s => s.Kind != kind))
                Services.Add(ServiceDefinition.CreateDefault(kind));
        }
        // 旧配置里数据库服务的用户名可能为空（早期只有部分服务带默认账号）；
        // 按类型补上默认用户名，应用详情的账号密码配置才能正常显示。
        foreach (var service in Services)
        {
            if (string.IsNullOrWhiteSpace(service.UserName))
                service.UserName = ServiceDefinition.CreateDefault(service.Kind).UserName ?? "";
        }
        // Nginx 端口始终与面板对外端口一致
        if (Services.FirstOrDefault(s => s.Kind == ServiceKind.Nginx) is { } nginx)
            nginx.Port = HttpPort;
    }

    /// <summary>
    /// 取服务配置；旧 panel.json 里没有的类型（例如以后新加的服务）按需补一份默认定义，
    /// 不让 First() 抛异常把整个启动流程打断。
    /// </summary>
    public ServiceDefinition Service(ServiceKind kind)
    {
        var def = Services.FirstOrDefault(s => s.Kind == kind);
        if (def is not null) return def;
        def = ServiceDefinition.CreateDefault(kind);
        Services.Add(def);
        if (kind == ServiceKind.Nginx) def.Port = HttpPort;
        return def;
    }

    public string? ActiveVersion(RuntimeKind kind) =>
        ActiveVersions.TryGetValue(kind.ToString(), out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    public void SetActiveVersion(RuntimeKind kind, string version) =>
        ActiveVersions[kind.ToString()] = version;

    public void ClearActiveVersion(RuntimeKind kind) => ActiveVersions.Remove(kind.ToString());

    /// <summary>当前写进 PATH 的版本；没写过返回 null。</summary>
    public string? PathVersion(RuntimeKind kind) =>
        PathVersions.TryGetValue(kind.ToString(), out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    public void SetPathVersion(RuntimeKind kind, string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) PathVersions.Remove(kind.ToString());
        else PathVersions[kind.ToString()] = version;
    }

    /// <summary>上次获取的在线版本列表；没有缓存返回 null。</summary>
    public IReadOnlyList<string>? CachedVersions(RuntimeKind kind) =>
        OnlineVersions.TryGetValue(kind.ToString(), out var entry) && entry?.Versions is { Count: > 0 } versions
            ? versions
            : null;

    public DateTime? CachedVersionsAt(RuntimeKind kind) =>
        OnlineVersions.TryGetValue(kind.ToString(), out var entry) && entry?.Versions is { Count: > 0 }
            ? entry.FetchedAt
            : null;

    public void SetCachedVersions(RuntimeKind kind, IEnumerable<string> versions) =>
        OnlineVersions[kind.ToString()] = new VersionCacheEntry
        {
            FetchedAt = DateTime.Now,
            Versions = versions.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().ToList()
        };
}

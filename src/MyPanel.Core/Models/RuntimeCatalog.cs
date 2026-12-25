using System.Globalization;
using System.Net.Http;
using MyPanel.Core.Engine;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyPanel.Core.Models;

public enum ArchiveKind { Zip, TarGz, Exe, Phar, SevenZip }

public sealed class RuntimeDescriptor
{
    public RuntimeKind Kind { get; set; }
    public RuntimeCategory Category { get; set; } = RuntimeCategory.Language;
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string DefaultVersion { get; set; } = "";
    public string UrlTemplate { get; set; } = "";
    public string Executable { get; set; } = "";
    public string VersionArguments { get; set; } = "--version";
    public string Homepage { get; set; } = "";
    public string Note { get; set; } = "";
    public string[] ProbeDirectories { get; set; } = [];
    public string[] FallbackVersions { get; set; } = [];

    /// <summary>版本通道说明，例如「仅 LTS」「仅稳定版」。</summary>
    public string VersionChannel { get; set; } = "仅稳定版";

    /// <summary>桌面 GUI 程序（工具类）：安装后可直接启动，版本探测不能靠执行 exe。</summary>
    public bool DesktopApp { get; set; }

    /// <summary>工具软件页的子分组（基础工具 / 包管理器 / 编辑器 / Agent 工具）。</summary>
    public ToolGroup ToolGroup { get; set; } = ToolGroup.Basic;

    /// <summary>安装后自动在桌面创建快捷方式，卸载时一并删除（编辑器与 Agent 工具）。</summary>
    public bool CreateDesktopShortcut { get; set; }

    /// <summary>下载物是官方安装器 exe（而不是免安装单文件），安装时静默/交互运行后再定位安装目录。</summary>
    public bool InstallerExe { get; set; }

    /// <summary>
    /// 该运行时可作为「后台服务」被面板托管时填对应的 ServiceKind；语言运行时与桌面工具留空。
    /// 这是服务类型的唯一登记入口，一键启动 / 总览卡片 / 应用详情都从 ServiceCatalog 读取它，
    /// 以后新增服务不需要再到各处补 switch case。
    /// </summary>
    public ServiceKind? Service { get; set; }

    /// <summary>桌面工具的私有数据目录名（相对 数据根/tools），启动时通过环境变量传入。</summary>
    public string ToolDataFolder { get; set; } = "";

    /// <summary>把面板数据目录告诉该工具的环境变量名。</summary>
    public string ToolDataEnv { get; set; } = "";
}

/// <summary>解析后的实际下载信息。</summary>
public sealed record DownloadSource(string Url, string FileName, ArchiveKind Archive, string? Sha256);

public static partial class RuntimeCatalog
{
    private static readonly Lazy<Dictionary<RuntimeKind, RuntimeDescriptor>> Descriptors = new(Build);

    public static RuntimeDescriptor Get(RuntimeKind kind) => Descriptors.Value[kind];

    public static IEnumerable<RuntimeDescriptor> All => Descriptors.Value.Values;

    public static IEnumerable<RuntimeDescriptor> ByCategory(RuntimeCategory category) =>
        Descriptors.Value.Values.Where(d => d.Category == category);

    private static Dictionary<RuntimeKind, RuntimeDescriptor> Build()
    {
        var list = new RuntimeDescriptor[]
        {
            new()
            {
                Kind = RuntimeKind.Php, Category = RuntimeCategory.Language, Name = "PHP", Description = "PHP 8.x，Nginx FastCGI 模式",
                DefaultVersion = "8.5.12-1", VersionChannel = "仅稳定版", UrlTemplate = "",
                Executable = "php-cgi.exe", VersionArguments = "-v",
                Homepage = "https://windows.php.net/download/",
                Note = "版本列表来自 PHP 官方 releases.json，自动选择 NTS x64 构建。"
                       + "安装后自动生成 php.ini 并启用 curl / openssl / mbstring / zip 等常用扩展，命令行 php 与 Composer 装好即可直接用。",
                ProbeDirectories = [@"C:\php", @"C:\Program Files\php"],
                FallbackVersions = ["8.5.12-1", "8.4.27-1", "8.3.36-1", "8.2.35-1"]
            },
            new()
            {
                Kind = RuntimeKind.Python, Category = RuntimeCategory.Language, Name = "Python", Description = "官方完整版（含 pip、venv 与完整标准库）",
                DefaultVersion = "3.15.3", VersionChannel = "仅稳定版",
                // 官方 NuGet 包（Python Software Foundation 发布）：完整标准库 + pip + ensurepip + venv，
                // 解压即用、无需联网引导 pip；embedable 包缺少 pip / venv / ensurepip，不适合做开发环境。
                UrlTemplate = "https://api.nuget.org/v3-flatcontainer/python/{version}/python.{version}.nupkg",
                Executable = "python.exe", VersionArguments = "--version",
                Homepage = "https://www.python.org/downloads/windows/",
                Note = "使用官方 NuGet 包，含完整标准库、pip 与 venv，解压即用、无需联网引导；"
                       + "PATH 指向版本目录与 Scripts，新开命令行窗口即可直接用 python / pip，python -m venv 也能离线创建虚拟环境。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\Python", @"C:\Python312", @"C:\Python311"],
                FallbackVersions = ["3.15.3", "3.14.11", "3.13.17", "3.12.10", "3.11.9", "3.10.11"]
            },
            new()
            {
                Kind = RuntimeKind.NodeJs, Category = RuntimeCategory.Language, Name = "Node.js", Description = "官方 Windows x64 zip（含 npm）",
                DefaultVersion = "26.13.0", VersionChannel = "仅 LTS",
                UrlTemplate = "https://nodejs.org/dist/v{version}/node-v{version}-win-x64.zip",
                Executable = "node.exe", VersionArguments = "--version",
                Homepage = "https://nodejs.org/dist/index.json",
                Note = "版本列表实时读取 nodejs.org/dist/index.json。",
                ProbeDirectories = [@"C:\Program Files\nodejs", @"%APPDATA%\nvm", @"%LOCALAPPDATA%\nvs"],
                FallbackVersions = ["26.13.0", "24.22.2"]
            },
            new()
            {
                Kind = RuntimeKind.Go, Category = RuntimeCategory.Language, Name = "Go", Description = "官方 windows-amd64 zip",
                DefaultVersion = "1.27.3", VersionChannel = "仅稳定版",
                UrlTemplate = "https://go.dev/dl/go{version}.windows-amd64.zip",
                Executable = @"bin\go.exe", VersionArguments = "version",
                Homepage = "https://go.dev/dl/",
                Note = "版本列表实时读取 go.dev/dl/?mode=json；装好即可直接 go build / go run / go test，"
                       + "GOOS / GOARCH 与 GOPATH 保持官方默认，go install 装好的工具目录也会写进 PATH。",
                ProbeDirectories = [@"C:\Program Files\Go", @"C:\Go", @"%USERPROFILE%\sdk"],
                FallbackVersions = ["1.27.3", "1.26.10"]
            },
            new()
            {
                Kind = RuntimeKind.Java, Category = RuntimeCategory.Language, Name = "Java / JDK", Description = "Eclipse Temurin JDK（Adoptium 官方 API）",
                DefaultVersion = "21", VersionChannel = "仅 LTS",
                UrlTemplate = "https://api.adoptium.net/v3/binary/latest/{version}/ga/windows/x64/jdk/hotspot/normal/eclipse",
                Executable = @"bin\java.exe", VersionArguments = "-version",
                Homepage = "https://adoptium.net/",
                Note = "此处版本号填写 JDK 主版本号，如 8 / 11 / 17 / 21 / 25。",
                ProbeDirectories = [@"C:\Program Files\Java", @"C:\Program Files\Eclipse Adoptium", @"%LOCALAPPDATA%\Programs\Eclipse Adoptium"],
                FallbackVersions = ["25", "21", "17", "11", "8"]
            },
            new()
            {
                Kind = RuntimeKind.Nginx, Category = RuntimeCategory.WebServer, Service = ServiceKind.Nginx,
                Name = "Nginx", Description = "官方 Windows 稳定版 zip",
                DefaultVersion = "1.30.6", VersionChannel = "仅稳定版（偶数分支）",
                UrlTemplate = "https://nginx.org/download/nginx-{version}.zip",
                Executable = "nginx.exe", VersionArguments = "-v",
                Homepage = "https://nginx.org/en/download.html",
                ProbeDirectories = [@"C:\nginx", @"C:\Program Files\nginx"],
                FallbackVersions = ["1.30.6", "1.28.3", "1.26.3"]
            },
            new()
            {
                Kind = RuntimeKind.Redis, Category = RuntimeCategory.Database, Service = ServiceKind.Redis,
                Name = "Redis", Description = "Redis for Windows (tporadowski 移植版)",
                DefaultVersion = "5.0.14.1", VersionChannel = "仅稳定版",
                UrlTemplate = "https://github.com/tporadowski/redis/releases/download/v{version}/Redis-x64-{version}.zip",
                Executable = "redis-server.exe", VersionArguments = "--version",
                Homepage = "https://github.com/tporadowski/redis",
                Note = "官方 Redis 不提供 Windows 原生构建；如需 Redis 7/8 可导入 redis-windows 发行包。",
                ProbeDirectories = [@"C:\Program Files\Redis", @"C:\Redis"],
                FallbackVersions = ["5.0.14.1", "5.0.14"]
            },
            new()
            {
                Kind = RuntimeKind.MySql, Category = RuntimeCategory.Database, Service = ServiceKind.MySql,
                Name = "MySQL", Description = "官方 Windows x64 免安装 zip",
                DefaultVersion = "8.4.13", VersionChannel = "仅 LTS",
                UrlTemplate = "https://cdn.mysql.com/Downloads/MySQL-{branch}/mysql-{version}-winx64.zip",
                Executable = @"bin\mysqld.exe", VersionArguments = "--version",
                Homepage = "https://dev.mysql.com/downloads/mysql/",
                Note = "首次启动自动初始化数据目录；面板里填的用户名 / 密码即为数据库账号，启动时自动同步并放开 127.0.0.1 连接。",
                ProbeDirectories = [@"C:\Program Files\MySQL", @"C:\mysql"],
                FallbackVersions = ["8.4.13", "8.0.46"]
            },
            new()
            {
                Kind = RuntimeKind.PostgreSql, Category = RuntimeCategory.Database, Service = ServiceKind.PostgreSql,
                Name = "PostgreSQL", Description = "EnterpriseDB 官方 binaries zip",
                DefaultVersion = "18.6", VersionChannel = "仅受支持稳定版",
                UrlTemplate = "https://get.enterprisedb.com/postgresql/postgresql-{version}-1-windows-x64-binaries.zip",
                Executable = @"bin\pg_ctl.exe", VersionArguments = "--version",
                Homepage = "https://www.postgresql.org/download/windows/",
                Note = "initdb / pg_ctl 不允许以管理员身份运行，请用普通用户启动本程序。",
                ProbeDirectories = [@"C:\Program Files\PostgreSQL", @"C:\pgsql"],
                FallbackVersions = ["18.6", "17.11", "16.15", "15.19", "14.24"]
            },
            new()
            {
                Kind = RuntimeKind.MongoDB, Category = RuntimeCategory.Database, Service = ServiceKind.MongoDB,
                Name = "MongoDB", Description = "MongoDB Community Server（官方 Windows x64 免安装 zip）",
                DefaultVersion = "9.0.8", VersionChannel = "仅稳定版（官方版本索引）",
                UrlTemplate = "https://fastdl.mongodb.org/windows/mongodb-windows-x86_64-{version}.zip",
                Executable = @"bin\mongod.exe", VersionArguments = "--version",
                Homepage = "https://www.mongodb.com/try/download/community",
                Note = "官方 zip 解压即用；首次启动自动建数据目录并初始化，面板托管启动/停止。"
                       + "不需要单独安装 MongoDB Shell，装好即可用 mongod。",
                ProbeDirectories = [@"C:\Program Files\MongoDB", @"C:\mongodb"],
                FallbackVersions = ["9.0.9", "8.3.18", "8.0.40", "7.0.50"]
            },
            new()
            {
                Kind = RuntimeKind.MariaDB, Category = RuntimeCategory.Database, Service = ServiceKind.MariaDB,
                Name = "MariaDB", Description = "MariaDB Community Server（官方 Windows x64 免安装 zip）",
                DefaultVersion = "11.8.10", VersionChannel = "仅稳定版 / LTS",
                UrlTemplate = "https://archive.mariadb.org/mariadb-{version}/winx64-packages/mariadb-{version}-winx64.zip",
                Executable = @"bin\mariadbd.exe", VersionArguments = "--version",
                Homepage = "https://mariadb.org/download/",
                Note = "官方 zip 解压即用；首次启动自动初始化数据目录，并同步面板里填写的用户名 / 密码；"
                       + "默认端口 3307 避免与 MySQL 冲突，可在服务配置里修改。",
                ProbeDirectories = [@"C:\Program Files\MariaDB 11.8", @"C:\Program Files\MariaDB 11.4", @"C:\mariadb"],
                FallbackVersions = ["11.8.10", "11.4.5", "10.11.10"]
            },
            new()
            {
                Kind = RuntimeKind.SqlServer, Category = RuntimeCategory.Database, Service = ServiceKind.SqlServer,
                Name = "SQL Server", Description = "Microsoft SQL Server Express（官方安装器，需管理员权限）",
                DefaultVersion = "2025", VersionChannel = "仅正式版",
                UrlTemplate = "https://download.microsoft.com/download/ffd82b4c-9955-47c0-8efe-6290f7795cf6/SQL2025-SSEI-Expr.exe",
                Executable = "sqlservr.exe", VersionArguments = "-v",
                Homepage = "https://www.microsoft.com/sql-server/sql-server-downloads",
                Note = "使用 Microsoft 官方 Express 安装器静默安装到单独实例，安装时会请求管理员权限；"
                       + "面板服务配置里的用户名 / 密码在安装和启动时写入（sa 密码），默认端口 1433。"
                       + "SQL Server 以 Windows 服务运行，启停同样需要确认一次管理员权限。",
                ProbeDirectories = [],
                FallbackVersions = ["2025"]
            },
            new()
            {
                Kind = RuntimeKind.Oracle, Category = RuntimeCategory.Database, Service = ServiceKind.Oracle,
                Name = "Oracle", Description = "Oracle AI Database Free（官方 Windows x64 安装包，需管理员权限）",
                DefaultVersion = "23.26.0", VersionChannel = "仅稳定版",
                UrlTemplate = "https://download.oracle.com/otn-pub/otn_software/db-free/oracle-ai-database-free-26ai-23.26.0.windows.x64.zip",
                Executable = @"bin\sqlplus.exe", VersionArguments = "-V",
                Homepage = "https://www.oracle.com/database/free/",
                Note = "使用 Oracle 官方安装包静默安装到面板数据卷，安装时会请求管理员权限；"
                       + "面板服务配置里的用户名 / 密码写入 SYSTEM / SYS 账号，默认端口 1521。"
                       + "Oracle 以 Windows 服务运行，启停同样需要确认一次管理员权限。",
                ProbeDirectories = [],
                FallbackVersions = ["23.26.0"]
            },
            new()
            {
                Kind = RuntimeKind.Dbx, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Basic,
                Name = "DBX 数据库管理器", Description = "轻量级多数据库客户端，可直连本面板的 MySQL / PostgreSQL / Redis",
                DefaultVersion = "0.6.65", VersionChannel = "仅正式版",
                UrlTemplate = "https://github.com/t8y2/dbx/releases/download/{tag}/DBX_{version}_x64-portable.zip",
                Executable = "DBX.exe", VersionArguments = "",
                Homepage = "https://github.com/t8y2/dbx",
                Note = "便携版解压即用，数据目录放在面板数据卷内；支持 MySQL / PostgreSQL / Redis / SQLite 等 100+ 数据源。"
                       + "首次启动需要系统已安装 Microsoft Edge WebView2 运行时（Windows 11 与新版 Windows 10 自带）。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\DBX", @"C:\Program Files\DBX"],
                FallbackVersions = ["0.6.65"],
                DesktopApp = true,
                ToolDataFolder = "dbx",
                ToolDataEnv = "DBX_DATA_DIR"
            },
            new()
            {
                Kind = RuntimeKind.Rust, Category = RuntimeCategory.Language,
                Name = "Rust", Description = "官方 rustup 工具链（rustc + cargo + clippy + rustfmt）",
                DefaultVersion = "1.99.1", VersionChannel = "仅稳定版",
                UrlTemplate = "https://static.rust-lang.org/rustup/dist/x86_64-pc-windows-msvc/rustup-init.exe",
                Executable = "rustc.exe", VersionArguments = "--version",
                Homepage = "https://www.rust-lang.org/tools/install",
                Note = "官方不再提供单个 zip 包，面板改用 rustup 静默安装指定版本，"
                       + "并把 RUSTUP_HOME / CARGO_HOME 指向该版本的面板目录，多版本互不干扰；"
                       + "同时装上 clippy / rustfmt，装好即可直接 cargo build / cargo run / cargo test；"
                       + "检测到 Visual Studio C++ 工具集时使用 MSVC 目标，否则自动改用自带链接器的 GNU 目标，没装 VS 也能编译；"
                       + "PATH 指向工具链真实的 bin 目录，rustc / cargo 都能直接使用，卸载时整个目录一起删除。",
                ProbeDirectories = [@"%USERPROFILE%\.cargo\bin", @"C:\Program Files\Rust", @"C:\Rust"],
                FallbackVersions = ["1.99.1", "1.98.1", "1.97.1", "1.96.1"]
            },
            new()
            {
                Kind = RuntimeKind.VsCode, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Editor,
                Name = "Visual Studio Code",
                Description = "官方 Windows x64 便携版，解压即用；站点列表可一键用 VS Code 打开项目目录",
                DefaultVersion = "1.145.1", VersionChannel = "仅稳定版",
                UrlTemplate = "https://update.code.visualstudio.com/{version}/win32-x64-archive/stable",
                Executable = "Code.exe", VersionArguments = "",
                Homepage = "https://code.visualstudio.com/",
                Note = "便携版在安装目录内建立 data 文件夹保存设置与插件；检测到 VS Code 后，"
                       + "网站列表的每一行会出现「VS Code」按钮，直接打开该站点的项目目录。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\Microsoft VS Code",
                                    @"C:\Program Files\Microsoft VS Code",
                                    @"C:\Program Files (x86)\Microsoft VS Code"],
                FallbackVersions = ["1.145.1", "1.144.1", "1.143.1", "1.142.0"],
                DesktopApp = true,
                CreateDesktopShortcut = true,
                // VS Code 便携模式靠安装目录里的 data 文件夹，不走环境变量
                ToolDataFolder = "vscode", ToolDataEnv = ""
            },
            new()
            {
                Kind = RuntimeKind.Composer, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.PackageManager,
                Name = "Composer", Description = "PHP 包管理器（官方 phar，自动接入面板已安装的 PHP）",
                DefaultVersion = "2.11.2", VersionChannel = "仅稳定版",
                UrlTemplate = "https://getcomposer.org/download/{version}/composer.phar",
                Executable = "composer.bat", VersionArguments = "--version",
                Homepage = "https://getcomposer.org/",
                Note = "安装前面板必须已装 PHP；安装后自动生成 composer.bat 调用当前默认 PHP。"
                       + "新开命令行窗口即可直接使用 composer 命令，不用手动设置；"
                       + "composer global require 装的工具目录也会写进 PATH。",
                ProbeDirectories = [@"%APPDATA%\Composer", @"C:\ProgramData\ComposerSetup\bin"],
                FallbackVersions = ["2.11.2", "2.10.1", "2.9.3"]
            },
            new()
            {
                Kind = RuntimeKind.Maven, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.PackageManager,
                Name = "Maven", Description = "Apache Maven（Java 依赖管理与构建工具）",
                DefaultVersion = "3.10.1", VersionChannel = "仅稳定版",
                UrlTemplate = "https://archive.apache.org/dist/maven/maven-{major}/{version}/binaries/apache-maven-{version}-bin.zip",
                Executable = @"bin\mvn.cmd", VersionArguments = "-version",
                Homepage = "https://maven.apache.org/",
                Note = "安装前面板必须已装 Java JDK；安装后自动把 JAVA_HOME 指向面板当前默认 JDK。"
                       + "新开命令行窗口即可直接使用 mvn 命令，不用手动设置。",
                ProbeDirectories = [@"C:\Program Files\Apache\maven", @"C:\maven"],
                FallbackVersions = ["3.10.1", "3.9.16", "3.9.11"]
            },
            new()
            {
                Kind = RuntimeKind.Git, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Basic,
                Name = "Git", Description = "Git for Windows 便携版（官方 MinGit，解压即用）",
                DefaultVersion = "2.56.1", VersionChannel = "仅稳定版",
                UrlTemplate = "",   // 版本对应的 release tag 带 .windows.N 后缀，由 GitHub API 动态解析
                Executable = @"cmd\git.exe", VersionArguments = "--version",
                Homepage = "https://git-scm.com/download/win",
                Note = "使用 Git for Windows 官方 MinGit 64 位便携版，解压即用；"
                       + "安装后新开命令行窗口即可直接使用 git 命令，不写注册表、不改系统设置。",
                ProbeDirectories = [@"C:\Program Files\Git", @"%LOCALAPPDATA%\Programs\Git"],
                FallbackVersions = ["2.56.1", "2.55.0", "2.54.0"]
            },
            new()
            {
                Kind = RuntimeKind.Apache, Category = RuntimeCategory.WebServer,
                Name = "Apache", Description = "Apache HTTP Server（Apache Lounge 官方 Windows 构建）",
                DefaultVersion = "2.4.71", VersionChannel = "仅稳定版",
                UrlTemplate = "",   // 文件名带构建日期与 VS 版本，从 Apache Lounge 下载页动态解析
                Executable = @"bin\httpd.exe", VersionArguments = "-v",
                Homepage = "https://www.apachelounge.com/download/",
                Note = "官方 Apache 不提供 Windows 二进制，采用 Apache Lounge 的 VS18 构建；"
                       + "文件名带构建日期，面板自动从官方下载页匹配对应版本；"
                       + "解压后修改 conf/httpd.conf 的 ServerRoot 为自己即可用，面板不自动托管为服务。",
                ProbeDirectories = [@"C:\Apache24", @"C:\Program Files\Apache24"],
                FallbackVersions = ["2.4.71", "2.4.70", "2.4.69"]
            },
            new()
            {
                Kind = RuntimeKind.Caddy, Category = RuntimeCategory.WebServer,
                Name = "Caddy", Description = "Caddy Web Server（官方 windows_amd64 zip）",
                DefaultVersion = "2.11.9", VersionChannel = "仅稳定版",
                UrlTemplate = "",   // 版本 tag 与资产名由 GitHub API 动态解析
                Executable = "caddy.exe", VersionArguments = "version",
                Homepage = "https://caddyserver.com/download",
                Note = "官方 zip 解压即用，单个 caddy.exe 内含全部功能，不写注册表；"
                       + "命令行可直接用 caddy run / caddy file-server 等。",
                ProbeDirectories = [@"C:\Program Files\Caddy", @"C:\caddy"],
                FallbackVersions = ["2.11.9", "2.10.2", "2.9.2"]
            },
            new()
            {
                Kind = RuntimeKind.Tomcat, Category = RuntimeCategory.WebServer,
                Name = "Tomcat", Description = "Apache Tomcat（官方 Windows x64 免安装 zip）",
                DefaultVersion = "9.0.112", VersionChannel = "仅稳定版",
                UrlTemplate = "https://archive.apache.org/dist/tomcat/tomcat-{major}/v{version}/bin/apache-tomcat-{version}-windows-x64.zip",
                Executable = @"bin\catalina.bat", VersionArguments = "version",
                Homepage = "https://tomcat.apache.org/download-90.cgi",
                Note = "官方 Windows x64 压缩包，解压即用；需要 Java JDK，建议先在语言里安装 Java。"
                       + "启动时设置 CATALINA_HOME 为版本目录，用 bin\\startup.bat 运行。",
                ProbeDirectories = [@"C:\Program Files\Apache Software Foundation", @"C:\tomcat"],
                FallbackVersions = ["9.0.112", "9.0.111", "9.0.110"]
            },
            new()
            {
                Kind = RuntimeKind.DotNet, Category = RuntimeCategory.Language,
                Name = ".NET", Description = ".NET SDK（官方 win-x64 zip，含 dotnet 命令行）",
                DefaultVersion = "10.0.100", VersionChannel = "仅稳定版 SDK",
                UrlTemplate = "https://builds.dotnet.microsoft.com/dotnet/Sdk/{version}/dotnet-sdk-{version}-win-x64.zip",
                Executable = "dotnet.exe", VersionArguments = "--version",
                Homepage = "https://dotnet.microsoft.com/download",
                Note = "官方 SDK 免安装 zip，解压即用、多版本共存；PATH 指向版本目录，"
                       + "新开命令行窗口即可直接用 dotnet 命令；"
                       + "内置控制台 / ASP.NET Core / Windows 桌面运行时与引用包，web、控制台、WinForms / WPF 项目都能直接 dotnet build / run；"
                       + "dotnet tool install -g 装好的工具目录也会写进 PATH。",
                ProbeDirectories = [@"C:\Program Files\dotnet", @"%LOCALAPPDATA%\Programs\dotnet"],
                FallbackVersions = ["10.0.100", "9.0.305", "8.0.415"]
            },
            new()
            {
                Kind = RuntimeKind.Ruby, Category = RuntimeCategory.Language,
                Name = "Ruby", Description = "Ruby（RubyInstaller 官方 x64 便携包）",
                DefaultVersion = "4.0.10", VersionChannel = "仅稳定版",
                UrlTemplate = "",   // tag 带 RubyInstaller- 前缀，资产名由 GitHub API 解析
                Executable = @"bin\ruby.exe", VersionArguments = "--version",
                Homepage = "https://rubyinstaller.org/downloads/",
                Note = "采用 RubyInstaller 官方 x64 7z 便携包（无需安装器、不写注册表），"
                       + "用系统自带 bsdtar 解压；PATH 指向版本目录，新开命令行窗口即可用 ruby / gem / bundle；"
                       + "纯 Ruby 与纯 gem 可以直接运行，包含 C 扩展的 gem 需要另装 MSYS2 开发工具包（在命令行运行 ridk install 按提示安装）。",
                ProbeDirectories = [@"C:\Ruby40-x64", @"C:\Ruby33-x64", @"%LOCALAPPDATA%\Programs\Ruby"],
                FallbackVersions = ["4.0.10", "3.4.5", "3.3.8"]
            },
            new()
            {
                Kind = RuntimeKind.Cloudflared, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Basic,
                Name = "Cloudflare Tunnel", Description = "内网穿透官方客户端，一键把本地站点发布到公网 HTTPS",
                DefaultVersion = "2026.12.2", VersionChannel = "仅稳定版",
                UrlTemplate = "https://github.com/cloudflare/cloudflared/releases/download/{version}/cloudflared-windows-amd64.exe",
                Executable = "cloudflared.exe", VersionArguments = "--version",
                Homepage = "https://developers.cloudflare.com/cloudflare-one/connections/connect-networks/",
                Note = "Cloudflare Tunnel 官方单文件客户端，免安装、不需要账号和域名；在网站列表点「外网」即可开启，"
                       + "自动生成临时 HTTPS 公网地址（重启后地址会变化）；首次开启时自动下载。",
                ProbeDirectories = [],
                FallbackVersions = ["2026.12.2", "2026.12.1", "2026.11.1"]
            },
            new()
            {
                Kind = RuntimeKind.Gradle, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.PackageManager,
                Name = "Gradle", Description = "Gradle 构建工具（官方二进制 zip，依赖已安装的 Java JDK）",
                DefaultVersion = "9.9.4", VersionChannel = "仅稳定版",
                UrlTemplate = "https://services.gradle.org/distributions/gradle-{version}-bin.zip",
                Executable = @"bin\gradle.bat", VersionArguments = "--version",
                Homepage = "https://gradle.org/releases/",
                Note = "安装前面板必须已装 Java JDK；安装后自动把 JAVA_HOME 指向面板当前默认 JDK。"
                       + "新开命令行窗口即可直接使用 gradle 命令；版本列表实时读取 Gradle 官方版本索引，自动过滤快照与里程碑版本。",
                ProbeDirectories = [@"C:\Gradle", @"%USERPROFILE%\.gradle"],
                FallbackVersions = ["9.9.4", "9.9.3", "8.14.9"]
            },
            new()
            {
                Kind = RuntimeKind.OpenIdea, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Editor,
                Name = "OpenIDEA", Description = "AI 代码编辑器（官方 Windows x64 便携版，解压即用）",
                DefaultVersion = "0.1.63", VersionChannel = "仅稳定版",
                UrlTemplate = "", Executable = "openidea.exe", VersionArguments = "",
                Homepage = "https://openidea.sh/",
                Note = "官方 Windows x64 便携版解压即用，数据目录保存在面板数据卷内；"
                       + "安装后自动创建桌面快捷方式，卸载时一并删除快捷方式。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\OpenIDEA"],
                FallbackVersions = ["0.1.63"],
                DesktopApp = true, CreateDesktopShortcut = true,
                ToolDataFolder = "openidea", ToolDataEnv = ""
            },
            new()
            {
                Kind = RuntimeKind.OpenCode, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Agent,
                Name = "OpenCode", Description = "AI 编程 Agent 桌面端（官方 Windows x64 便携版）",
                DefaultVersion = "2.6.7", VersionChannel = "仅稳定版",
                UrlTemplate = "", Executable = "opencode-desktop.exe", VersionArguments = "",
                Homepage = "https://opencode.ai/",
                Note = "官方桌面端便携包解压即用，内含 opencode-desktop 与 opencode-cli；"
                       + "安装后自动创建桌面快捷方式，卸载时一并删除快捷方式。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\OpenCode"],
                FallbackVersions = ["2.6.7"],
                DesktopApp = true, CreateDesktopShortcut = true,
                ToolDataFolder = "opencode", ToolDataEnv = ""
            },
            new()
            {
                Kind = RuntimeKind.WorkBuddy, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Agent,
                Name = "WorkBuddy", Description = "AI Agent 桌面工具（官方 Windows 安装包）",
                DefaultVersion = "5.13.2.46730741", VersionChannel = "仅稳定版",
                UrlTemplate = "", Executable = "WorkBuddy.exe", VersionArguments = "",
                Homepage = "https://www.workbuddy.cn/",
                Note = "使用官方 Windows 安装包安装；安装后自动创建桌面快捷方式，卸载时一并删除快捷方式；"
                       + "在软件内更新后，本面板会自动识别并同步显示新版本。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\WorkBuddy", @"%LOCALAPPDATA%\WorkBuddy"],
                FallbackVersions = ["5.13.2.46730741"],
                DesktopApp = true, CreateDesktopShortcut = true, InstallerExe = true,
                ToolDataFolder = "workbuddy", ToolDataEnv = ""
            },
            new()
            {
                Kind = RuntimeKind.Trae, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Agent,
                Name = "TRAE", Description = "AI 编程 IDE（官方 Windows x64 安装包）",
                DefaultVersion = "3.4.44", VersionChannel = "仅稳定版",
                UrlTemplate = "", Executable = "TRAE CN.exe", VersionArguments = "",
                Homepage = "https://www.trae.cn/",
                Note = "使用 TRAE 官方国内版安装包安装；安装后自动创建桌面快捷方式，卸载时一并删除快捷方式；"
                       + "在软件内更新后，本面板会自动识别并同步显示新版本。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\Trae CN", @"%LOCALAPPDATA%\Programs\TRAE CN",
                                    @"%LOCALAPPDATA%\Programs\Trae", @"%LOCALAPPDATA%\Programs\TRAE"],
                FallbackVersions = ["3.4.44"],
                DesktopApp = true, CreateDesktopShortcut = true, InstallerExe = true,
                ToolDataFolder = "trae", ToolDataEnv = ""
            },
            new()
            {
                Kind = RuntimeKind.Qoder, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Agent,
                Name = "Qoder", Description = "AI 编程 IDE（官方 Windows x64 安装包）",
                DefaultVersion = "0.6.12", VersionChannel = "仅稳定版",
                UrlTemplate = "", Executable = "Qoder.exe", VersionArguments = "",
                Homepage = "https://qoder.com/",
                Note = "使用 Qoder 官方安装包安装；安装后自动创建桌面快捷方式，卸载时一并删除快捷方式；"
                       + "在软件内更新后，本面板会自动识别并同步显示新版本。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\Qoder", @"%LOCALAPPDATA%\Programs\Qoder IDE"],
                FallbackVersions = ["0.6.12"],
                DesktopApp = true, CreateDesktopShortcut = true, InstallerExe = true,
                ToolDataFolder = "qoder", ToolDataEnv = ""
            },
            new()
            {
                Kind = RuntimeKind.Zcode, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Agent,
                Name = "ZCode", Description = "AI 编程编辑器（官方 Windows x64 安装包）",
                DefaultVersion = "4.2.1", VersionChannel = "仅稳定版",
                UrlTemplate = "", Executable = "ZCode.exe", VersionArguments = "",
                Homepage = "https://zcode.z.ai/",
                Note = "使用 ZCode 官方安装包安装；安装后自动创建桌面快捷方式，卸载时一并删除快捷方式；"
                       + "在软件内更新后，本面板会自动识别并同步显示新版本。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\ZCode", @"%LOCALAPPDATA%\Programs\Zcode"],
                FallbackVersions = ["4.2.1"],
                DesktopApp = true, CreateDesktopShortcut = true, InstallerExe = true,
                ToolDataFolder = "zcode", ToolDataEnv = ""
            },
            new()
            {
                Kind = RuntimeKind.MiniMaxCode, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Agent,
                Name = "MiniMax Code", Description = "AI Agent 工具（官方 Windows x64 安装包）",
                DefaultVersion = "3.1.29", VersionChannel = "仅稳定版",
                UrlTemplate = "", Executable = "MiniMax Code.exe", VersionArguments = "",
                Homepage = "https://code.minimax.cn/",
                Note = "使用 MiniMax Code 官方安装包安装；安装后自动创建桌面快捷方式，卸载时一并删除快捷方式；"
                       + "在软件内更新后，本面板会自动识别并同步显示新版本。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\MiniMax Code", @"%LOCALAPPDATA%\Programs\MiniMaxCode"],
                FallbackVersions = ["3.1.29"],
                DesktopApp = true, CreateDesktopShortcut = true, InstallerExe = true,
                ToolDataFolder = "minimaxcode", ToolDataEnv = ""
            },
            new()
            {
                Kind = RuntimeKind.ClaudeCode, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Agent,
                Name = "Claude Code", Description = "Anthropic 官方命令行 AI 编程 Agent（Windows x64 原生包）",
                DefaultVersion = "2.1.358", VersionChannel = "仅稳定版",
                UrlTemplate = "https://github.com/anthropics/claude-code/releases/download/v{version}/claude-win32-x64.zip",
                Executable = "claude.exe", VersionArguments = "--version",
                Homepage = "https://claude.com/product/claude-code",
                Note = "官方 Windows x64 原生压缩包解压即用；安装后自动写进 PATH，新开命令行窗口即可使用 claude 命令；"
                       + "同时创建桌面快捷方式，卸载时一并删除快捷方式。",
                ProbeDirectories = [@"%USERPROFILE%\.local\bin", @"%LOCALAPPDATA%\Programs\Claude Code"],
                FallbackVersions = ["2.1.358"],
                CreateDesktopShortcut = true
            },
            new()
            {
                Kind = RuntimeKind.Codex, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Agent,
                Name = "Codex", Description = "OpenAI 官方命令行 AI 编程 Agent（Windows x64 单文件）",
                DefaultVersion = "0.180.0", VersionChannel = "仅稳定版",
                UrlTemplate = "", Executable = "codex.exe", VersionArguments = "--version",
                Homepage = "https://github.com/openai/codex",
                Note = "官方 Windows x64 单文件 exe，免安装；安装后自动写进 PATH，新开命令行窗口即可使用 codex 命令；"
                       + "同时创建桌面快捷方式，卸载时一并删除快捷方式。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\Codex", @"%USERPROFILE%\.codex\bin"],
                FallbackVersions = ["0.180.0"],
                CreateDesktopShortcut = true
            },
            new()
            {
                Kind = RuntimeKind.Cursor, Category = RuntimeCategory.Tool, ToolGroup = ToolGroup.Agent,
                Name = "Cursor", Description = "AI 代码编辑器（官方 Windows x64 安装包）",
                DefaultVersion = "3.36.4", VersionChannel = "仅稳定版",
                UrlTemplate = "", Executable = "Cursor.exe", VersionArguments = "",
                Homepage = "https://cursor.com/",
                Note = "使用 Cursor 官方安装包安装；安装后自动创建桌面快捷方式，卸载时一并删除快捷方式；"
                       + "在软件内更新后，本面板会自动识别并同步显示新版本。",
                ProbeDirectories = [@"%LOCALAPPDATA%\Programs\cursor", @"%LOCALAPPDATA%\Programs\Cursor"],
                FallbackVersions = ["3.36.4"],
                DesktopApp = true, CreateDesktopShortcut = true, InstallerExe = true,
                ToolDataFolder = "cursor", ToolDataEnv = ""
            }
        };
        return list.ToDictionary(x => x.Kind);
    }

    /// <summary>按官方索引或模板解析真实下载地址。</summary>
    public static async Task<DownloadSource> ResolveAsync(
        RuntimeKind kind, string version, string? customUrl, CancellationToken ct = default)
    {
        var d = Get(kind);
        if (!string.IsNullOrWhiteSpace(customUrl))
            return GuessArchive(customUrl, d);

        if (kind == RuntimeKind.Php)
        {
            var found = await FindPhpAsync(version, ct).ConfigureAwait(false);
            if (found is not null) return found;
        }

        if (kind == RuntimeKind.Dbx)
        {
            var found = await FindDbxAsync(version, ct).ConfigureAwait(false);
            if (found is not null) return found;
        }

        // Git 的 release tag 带 .windows.N 后缀（v2.56.1.windows.1），资产名却不带，
        // 必须查 GitHub API 才能拿到对应版本的 MinGit zip 真实地址
        if (kind == RuntimeKind.Git)
        {
            var found = await FindGitAsync(version, ct).ConfigureAwait(false);
            if (found is not null) return found;
        }

        // Apache Lounge 的 zip 文件名带构建日期与 VS 版本，从官方下载页按版本号匹配
        if (kind == RuntimeKind.Apache)
        {
            var found = await FindApacheAsync(version, ct).ConfigureAwait(false);
            if (found is not null) return found;
        }

        // Caddy 的资产名带 windows_amd64 平台后缀，查 GitHub API 精确取 zip
        if (kind == RuntimeKind.Caddy)
        {
            var found = await FindCaddyAsync(version, ct).ConfigureAwait(false);
            if (found is not null) return found;
        }

        // RubyInstaller 的 tag 带 RubyInstaller- 前缀、资产是 7z 便携包，同样查 API
        if (kind == RuntimeKind.Ruby)
        {
            var found = await FindRubyAsync(version, ct).ConfigureAwait(false);
            if (found is not null) return found;
        }

        // Rust 官方不再提供单个 zip 包：用 rustup-init 静默安装指定版本到面板目录
        if (kind == RuntimeKind.Rust)
        {
            return new DownloadSource(
                "https://static.rust-lang.org/rustup/dist/x86_64-pc-windows-msvc/rustup-init.exe",
                $"rustup-init-{version.TrimStart('v', 'V')}.exe", ArchiveKind.Exe, null);
        }

        // VS Code 的下载地址以 stable 结尾、没有文件名，这里显式给出带版本的缓存文件名，
        // 否则所有版本都会共用 stable.zip 并互相覆盖
        if (kind == RuntimeKind.VsCode)
        {
            var v = version.TrimStart('v', 'V');
            return new DownloadSource(
                d.UrlTemplate.Replace("{version}", v, StringComparison.Ordinal),
                $"VSCode-{v}-win32-x64.zip", ArchiveKind.Zip, null);
        }

        // Cloudflare Tunnel 是单个免安装 exe，按版本直接取官方资产地址
        if (kind == RuntimeKind.Cloudflared)
        {
            var v = version.TrimStart('v', 'V');
            return new DownloadSource(
                $"https://github.com/cloudflare/cloudflared/releases/download/{v}/cloudflared-windows-amd64.exe",
                $"cloudflared-{v}-windows-amd64.exe", ArchiveKind.Exe, null);
        }

        // OpenIDEA：GitHub Release 的 Windows x64 便携包
        if (kind == RuntimeKind.OpenIdea)
            return await FindOpenIdeaAsync(version, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"无法解析 {d.Name} {version} 的官方下载地址，请检查网络后重试");

        // OpenCode：官方桌面端更新接口给出便携 zip 与 SHA256
        if (kind == RuntimeKind.OpenCode)
            return await FindOpenCodeAsync(version, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"无法解析 {d.Name} {version} 的官方下载地址，请检查网络后重试");

        // WorkBuddy：官方更新接口给出安装包地址与 SHA256
        if (kind == RuntimeKind.WorkBuddy)
            return await FindWorkBuddyAsync(version, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"无法解析 {d.Name} {version} 的官方下载地址，请检查网络后重试");

        // TRAE：官方版本接口给出 Windows x64 安装包地址
        if (kind == RuntimeKind.Trae)
            return await FindTraeAsync(version, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"无法解析 {d.Name} {version} 的官方下载地址，请检查网络后重试");

        // Qoder：官方固定 latest 安装包地址（版本号只用于展示与更新记录）
        if (kind == RuntimeKind.Qoder)
        {
            var v = version.TrimStart('v', 'V');
            return new DownloadSource(
                "https://download.qoder.com/release/latest/QoderIDEUserSetup-x64.exe",
                $"QoderIDEUserSetup-x64-{v}.exe", ArchiveKind.Exe, null);
        }

        // ZCode：官方文档安装页给出 CDN 直链
        if (kind == RuntimeKind.Zcode)
            return await FindZCodeAsync(version, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"无法解析 {d.Name} {version} 的官方下载地址，请检查网络后重试");

        // MiniMax Code：官网页面给出 CDN 直链
        if (kind == RuntimeKind.MiniMaxCode)
            return await FindMiniMaxCodeAsync(version, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"无法解析 {d.Name} {version} 的官方下载地址，请检查网络后重试");

        // Codex：GitHub Release tag 带 rust-v 前缀，资产是 Windows x64 单文件 exe
        if (kind == RuntimeKind.Codex)
        {
            var v = version.TrimStart('v', 'V');
            return new DownloadSource(
                $"https://github.com/openai/codex/releases/download/rust-v{v}/codex-x86_64-pc-windows-msvc.exe",
                $"codex-{v}-x86_64-pc-windows-msvc.exe", ArchiveKind.Exe, null);
        }

        // Cursor：官方下载接口给出带 commit 的安装包地址与版本
        if (kind == RuntimeKind.Cursor)
            return await FindCursorAsync(version, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"无法解析 {d.Name} {version} 的官方下载地址，请检查网络后重试");

        var url = d.UrlTemplate
            .Replace("{tag}", "v" + version.TrimStart('v', 'V'), StringComparison.Ordinal)
            .Replace("{version}", version.TrimStart('v', 'V'), StringComparison.Ordinal)
            .Replace("{branch}", BranchOf(version), StringComparison.Ordinal)
            .Replace("{major}", MajorOf(version), StringComparison.Ordinal);
        return GuessArchive(url, d);
    }

    private static string BranchOf(string version)
    {
        var parts = version.Split('.');
        return parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : "8.0";
    }

    /// <summary>大版本号：Maven / Tomcat 的官方归档目录按大版本分（maven-3 / maven-4、tomcat-9 / tomcat-10 / tomcat-11）。</summary>
    private static string MajorOf(string version)
    {
        var parts = version.TrimStart('v', 'V').Split('.');
        return parts.Length > 0 ? parts[0] : "";
    }

    private static DownloadSource GuessArchive(string url, RuntimeDescriptor d)
    {
        var clean = url.Split('?')[0];
        var name = clean.Split('/').LastOrDefault() ?? "package.zip";
        if (name.Contains('%')) name = Uri.UnescapeDataString(name);
        if (string.IsNullOrWhiteSpace(Path.GetExtension(name))) name += ".zip";
        var archive = name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                      name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
            ? ArchiveKind.TarGz
            : name.EndsWith(".phar", StringComparison.OrdinalIgnoreCase) ? ArchiveKind.Phar
            : name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ? ArchiveKind.SevenZip
            : name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? ArchiveKind.Exe : ArchiveKind.Zip;
        return new DownloadSource(url, name, archive, null);
    }

    private static async Task<DownloadSource?> FindPhpAsync(string version, CancellationToken ct)
    {
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(12);
            var json = await http.GetStringAsync("https://windows.php.net/downloads/releases/releases.json", ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            foreach (var branch in doc.RootElement.EnumerateObject())
            {
                if (branch.Value.ValueKind != JsonValueKind.Object) continue;
                if (!branch.Value.TryGetProperty("version", out var ver)) continue;
                var branchVersion = ver.GetString() ?? "";
                // releases.json 的版本号不带构建后缀，而内置列表可能写成 8.5.12-1；
                // 用版本比较判定相等，避免精确字符串比较失败后解析不到下载地址。
                if (RuntimeVersionRules.Compare(branchVersion, version) != 0) continue;

                JsonElement? chosen = null;
                foreach (var preferred in new[] { "nts-vs17-x64", "nts-vs16-x64", "nts-vc15-x64" })
                {
                    if (branch.Value.TryGetProperty(preferred, out var p)) { chosen = p; break; }
                }
                if (chosen is null)
                {
                    foreach (var p in branch.Value.EnumerateObject())
                        if (p.Name.StartsWith("nts-", StringComparison.Ordinal) && p.Name.Contains("x64"))
                        { chosen = p.Value; break; }
                }
                if (chosen is null || !chosen.Value.TryGetProperty("zip", out var zip)) continue;
                var path = zip.GetProperty("path").GetString() ?? "";
                var sha = zip.TryGetProperty("sha256", out var s) ? s.GetString() : null;
                var url = "https://windows.php.net/downloads/releases/" + path;
                return new DownloadSource(url, Path.GetFileName(path), ArchiveKind.Zip, sha);
            }
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to fetch PHP version index; using static URLs: {ex.Message}");
        }
        return null;
    }

    /// <summary>DBX 直接从 GitHub Release 资产列表里取 x64 便携包，避免资产命名随版本变化。</summary>
    private static async Task<DownloadSource?> FindDbxAsync(string version, CancellationToken ct)
    {
        var tag = version.TrimStart('v', 'V');
        foreach (var candidate in new[] { "v" + tag, tag })
        {
            try
            {
                using var http = CreateClient();
                http.Timeout = TimeSpan.FromSeconds(15);
                using var response = await http.GetAsync(
                    $"https://api.github.com/repos/t8y2/dbx/releases/tags/{candidate}", ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;
                var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("assets", out var assets)) continue;
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    if (!name.EndsWith("x64-portable.zip", StringComparison.OrdinalIgnoreCase)) continue;
                    var url = asset.GetProperty("browser_download_url").GetString() ?? "";
                    if (url.Length == 0) continue;
                    return new DownloadSource(url, name, ArchiveKind.Zip, null);
                }
            }
            catch (Exception ex)
            {
                Infrastructure.PanelLog.Warn($"Failed to query DBX {candidate} assets: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>Composer 稳定版：GitHub releases 的 tag 就是版本号。</summary>
    private static async Task<List<string>> FetchComposerStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://api.github.com/repos/composer/composer/releases?per_page=20", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var versions = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var v = (item.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V');
            if (System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+\.\d+(\.\d+)?$")) versions.Add(v);
        }
        return LatestPerMinor(versions, 4);
    }

    /// <summary>Maven 稳定版：Apache 归档按大版本分目录（maven-3 / maven-4 …），全部遍历。</summary>
    private static async Task<List<string>> FetchMavenStableAsync(HttpClient http, CancellationToken ct)
    {
        var index = await http.GetStringAsync("https://archive.apache.org/dist/maven/", ct).ConfigureAwait(false);
        var majors = Regex.Matches(index, @"href=""maven-(\d+)/""")
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .Where(m => m >= 3)
            .Distinct()
            .OrderByDescending(m => m)
            .ToList();
        var versions = new List<string>();
        foreach (var major in majors)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var html = await http.GetStringAsync(
                    $"https://archive.apache.org/dist/maven/maven-{major}/", ct).ConfigureAwait(false);
                versions.AddRange(Regex.Matches(html, @"href=""(\d+\.\d+\.\d+)/""")
                    .Select(m => m.Groups[1].Value));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Infrastructure.PanelLog.Warn($"Failed to list Maven {major} versions: {ex.Message}");
            }
        }
        return LatestPerMinor(versions, 6);
    }

    /// <summary>Git for Windows 稳定版：tag 形如 v2.56.1.windows.1，只取前面的语义版本。</summary>
    private static async Task<List<string>> FetchGitStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://api.github.com/repos/git-for-windows/git/releases?per_page=20", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var versions = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var tag = item.GetProperty("tag_name").GetString() ?? "";
            var m = System.Text.RegularExpressions.Regex.Match(tag, @"^v?(\d+\.\d+\.\d+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success) versions.Add(m.Groups[1].Value);
        }
        return LatestPerMinor(versions.Distinct(StringComparer.OrdinalIgnoreCase), 4);
    }

    /// <summary>Apache：从 Apache Lounge 下载页解析 Win64 zip 的版本号。</summary>
    private static async Task<List<string>> FetchApacheStableAsync(HttpClient http, CancellationToken ct)
    {
        var html = await http.GetStringAsync("https://www.apachelounge.com/download/", ct).ConfigureAwait(false);
        var versions = System.Text.RegularExpressions.Regex.Matches(html,
            @"httpd-(\d+\.\d+\.\d+)-\d+-Win64-VS\d+\.zip",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value).ToList();
        return LatestPerMinor(versions, 4);
    }

    /// <summary>Caddy：GitHub releases 的 tag 就是版本号。</summary>
    private static async Task<List<string>> FetchCaddyStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://api.github.com/repos/caddyserver/caddy/releases?per_page=20", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var versions = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var v = (item.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V');
            if (System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+\.\d+\.\d+$")) versions.Add(v);
        }
        return LatestPerMinor(versions, 4);
    }

    /// <summary>Tomcat：Apache 归档按大版本分目录（tomcat-9 / tomcat-10 / tomcat-11 …），全部遍历。</summary>
    private static async Task<List<string>> FetchTomcatStableAsync(HttpClient http, CancellationToken ct)
    {
        var index = await http.GetStringAsync("https://archive.apache.org/dist/tomcat/", ct).ConfigureAwait(false);
        var majors = Regex.Matches(index, @"href=""tomcat-(\d+)/""")
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .Where(m => m >= 9)
            .Distinct()
            .OrderByDescending(m => m)
            .ToList();
        var versions = new List<string>();
        foreach (var major in majors)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var html = await http.GetStringAsync(
                    $"https://archive.apache.org/dist/tomcat/tomcat-{major}/", ct).ConfigureAwait(false);
                versions.AddRange(Regex.Matches(html, @"href=""v(\d+\.\d+\.\d+)/""")
                    .Select(m => m.Groups[1].Value));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Infrastructure.PanelLog.Warn($"Failed to list Tomcat {major} versions: {ex.Message}");
            }
        }
        return LatestPerMinor(versions, 6);
    }

    /// <summary>.NET：官方 releases-index.json，只取受支持通道的最新 SDK。</summary>
    private static async Task<List<string>> FetchDotNetStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var versions = new List<string>();
        foreach (var item in doc.RootElement.GetProperty("releases-index").EnumerateArray())
        {
            if (item.TryGetProperty("release-status", out var status) &&
                status.GetString() is { } s && s.Contains("preview", StringComparison.OrdinalIgnoreCase)) continue;
            if (!item.TryGetProperty("latest-sdk", out var sdk)) continue;
            var v = sdk.GetString() ?? "";
            if (System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+\.\d+\.\d+$")) versions.Add(v);
        }
        return LatestPerMinor(versions, 4);
    }

    /// <summary>
    /// MongoDB：官方 downloads.mongodb.org/current.json 是轻量版本索引（几百 KB），
    /// 列出各受支持版本线的当前补丁与 Windows x64 下载地址。在线读取后新补丁 / 新大版本
    /// 发布即可自动发现，不再靠写死的静态列表；只保留有 Windows x64 社区版（base）zip 的版本。
    /// </summary>
    private static async Task<List<string>> FetchMongoDBStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync("https://downloads.mongodb.org/current.json", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var candidates = new List<string>();
        foreach (var item in doc.RootElement.GetProperty("versions").EnumerateArray())
        {
            var v = item.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "";
            if (v.Length == 0 || !IsStable(v)) continue;
            if (item.TryGetProperty("production_release", out var prod) &&
                prod.ValueKind == JsonValueKind.False) continue;
            var hasWindowsBase = item.TryGetProperty("downloads", out var downloads) &&
                downloads.EnumerateArray().Any(dl =>
                    (dl.TryGetProperty("target", out var target) ? target.GetString() : null) == "windows" &&
                    (dl.TryGetProperty("arch", out var arch) ? arch.GetString() : null) == "x86_64" &&
                    (dl.TryGetProperty("edition", out var edition) ? edition.GetString() : null) == "base" &&
                    dl.TryGetProperty("archive", out var archive) &&
                    archive.TryGetProperty("url", out var url) &&
                    !string.IsNullOrWhiteSpace(url.GetString()));
            if (!hasWindowsBase) continue;
            candidates.Add(v);
        }
        return LatestPerMinor(candidates, 8);
    }

    /// <summary>Ruby：RubyInstaller GitHub releases 的 tag 带 RubyInstaller- 前缀。</summary>
    private static async Task<List<string>> FetchRubyStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://api.github.com/repos/oneclick/rubyinstaller2/releases?per_page=20", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var versions = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var tag = item.GetProperty("tag_name").GetString() ?? "";
            var m = System.Text.RegularExpressions.Regex.Match(tag, @"^RubyInstaller-(\d+\.\d+\.\d+)");
            if (m.Success) versions.Add(m.Groups[1].Value);
        }
        return LatestPerMinor(versions.Distinct(StringComparer.OrdinalIgnoreCase), 4);
    }

    /// <summary>定位某个 Git 版本对应的 MinGit 64 位便携包，tag 后缀由 API 决定。</summary>
    private static async Task<DownloadSource?> FindGitAsync(string version, CancellationToken ct)
    {
        var v = version.TrimStart('v', 'V');
        var asset = $"MinGit-{v}-64-bit.zip";
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(15);
            var json = await http.GetStringAsync(
                "https://api.github.com/repos/git-for-windows/git/releases?per_page=20", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            foreach (var release in doc.RootElement.EnumerateArray())
            {
                var tag = release.GetProperty("tag_name").GetString() ?? "";
                if (!tag.StartsWith("v" + v + ".windows.", StringComparison.OrdinalIgnoreCase) &&
                    !tag.Equals("v" + v, StringComparison.OrdinalIgnoreCase)) continue;
                if (!release.TryGetProperty("assets", out var assets)) continue;
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.GetProperty("name").GetString() ?? "";
                    if (!name.Equals(asset, StringComparison.OrdinalIgnoreCase)) continue;
                    var url = a.GetProperty("browser_download_url").GetString() ?? "";
                    if (url.Length > 0) return new DownloadSource(url, name, ArchiveKind.Zip, null);
                }
            }
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to query Git {v} assets: {ex.Message}");
        }
        // API 查询失败时按常见 tag 兜底（绝大多数 release 的 windows 后缀是 .1）
        return new DownloadSource(
            $"https://github.com/git-for-windows/git/releases/download/v{v}.windows.1/{asset}",
            asset, ArchiveKind.Zip, null);
    }

    /// <summary>Apache Lounge：文件名带构建日期（httpd-2.4.71-261112-Win64-VS18.zip），从下载页匹配。</summary>
    private static async Task<DownloadSource?> FindApacheAsync(string version, CancellationToken ct)
    {
        var v = version.TrimStart('v', 'V');
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(15);
            var html = await http.GetStringAsync("https://www.apachelounge.com/download/", ct).ConfigureAwait(false);
            // 只取 Win64 的 zip，排除源码签名与模块；同一版本可能有多次更新，取最新的第一个
            var match = System.Text.RegularExpressions.Regex.Match(html,
                $@"href=""(/download/VS\d+/binaries/httpd-{System.Text.RegularExpressions.Regex.Escape(v)}-\d+-Win64-VS\d+\.zip)""",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var path = match.Groups[1].Value;
                return new DownloadSource("https://www.apachelounge.com" + path,
                    Path.GetFileName(path), ArchiveKind.Zip, null);
            }
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to parse Apache {v} download page: {ex.Message}");
        }
        return null;
    }

    /// <summary>Caddy：release tag 就是 v{version}，资产名带 windows_amd64 后缀。</summary>
    private static async Task<DownloadSource?> FindCaddyAsync(string version, CancellationToken ct)
    {
        var v = version.TrimStart('v', 'V');
        var asset = $"caddy_{v}_windows_amd64.zip";
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(15);
            var json = await http.GetStringAsync(
                $"https://api.github.com/repos/caddyserver/caddy/releases/tags/v{v}", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("assets", out var assets))
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.GetProperty("name").GetString() ?? "";
                    if (!name.Equals(asset, StringComparison.OrdinalIgnoreCase)) continue;
                    var url = a.GetProperty("browser_download_url").GetString() ?? "";
                    if (url.Length > 0) return new DownloadSource(url, name, ArchiveKind.Zip, null);
                }
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to query Caddy {v} assets: {ex.Message}");
        }
        return new DownloadSource(
            $"https://github.com/caddyserver/caddy/releases/download/v{v}/{asset}",
            asset, ArchiveKind.Zip, null);
    }

    /// <summary>RubyInstaller：tag 形如 RubyInstaller-4.0.10-1，资产是 x64 7z 便携包。</summary>
    private static async Task<DownloadSource?> FindRubyAsync(string version, CancellationToken ct)
    {
        var v = version.TrimStart('v', 'V');
        // 资产名带修订号：rubyinstaller-4.0.10-1-x64.7z（tag 是 RubyInstaller-4.0.10-1），
        // 修订号不固定，必须用正则匹配实际名字，不能拼死版本号。
        var assetPattern = new System.Text.RegularExpressions.Regex(
            $@"^rubyinstaller-{System.Text.RegularExpressions.Regex.Escape(v)}(-\d+)?-x64\.7z$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        string? fallbackTag = null;
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(15);
            var json = await http.GetStringAsync(
                "https://api.github.com/repos/oneclick/rubyinstaller2/releases?per_page=20", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            foreach (var release in doc.RootElement.EnumerateArray())
            {
                var tag = release.GetProperty("tag_name").GetString() ?? "";
                if (!tag.Equals("RubyInstaller-" + v, StringComparison.OrdinalIgnoreCase) &&
                    !tag.StartsWith("RubyInstaller-" + v + "-", StringComparison.OrdinalIgnoreCase)) continue;
                fallbackTag ??= tag;
                if (!release.TryGetProperty("assets", out var assets)) continue;
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.GetProperty("name").GetString() ?? "";
                    if (!assetPattern.IsMatch(name)) continue;
                    var url = a.GetProperty("browser_download_url").GetString() ?? "";
                    if (url.Length > 0) return new DownloadSource(url, name, ArchiveKind.SevenZip, null);
                }
            }
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to query Ruby {v} assets: {ex.Message}");
        }
        // 兜底：多数版本修订号是 -1
        fallbackTag ??= "RubyInstaller-" + v + "-1";
        var fallbackName = $"rubyinstaller-{v}-1-x64.7z";
        return new DownloadSource(
            $"https://github.com/oneclick/rubyinstaller2/releases/download/{fallbackTag}/{fallbackName}",
            fallbackName, ArchiveKind.SevenZip, null);
    }

    /// <summary>Gradle：官方 versions/all 索引，过滤快照 / 夜间 / 里程碑版本，只留正式版。</summary>
    private static async Task<List<string>> FetchGradleStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync("https://services.gradle.org/versions/all", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var candidates = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("snapshot", out var snap) && snap.GetBoolean()) continue;
            if (item.TryGetProperty("nightly", out var nightly) && nightly.GetBoolean()) continue;
            if (item.TryGetProperty("broken", out var broken) && broken.GetBoolean()) continue;
            var v = item.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "";
            if (!Regex.IsMatch(v, @"^\d+\.\d+(\.\d+)?$")) continue;
            candidates.Add(v);
        }
        return LatestPerMinor(candidates, 6);
    }

    /// <summary>OpenIDEA：GitHub releases 正式版（tag 形如 v0.1.63，跳过 nightly 预发布）。</summary>
    private static async Task<List<string>> FetchOpenIdeaStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://api.github.com/repos/l0ng-ai/openidea/releases?per_page=20", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var versions = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            if (item.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var v = (item.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V');
            if (Regex.IsMatch(v, @"^\d+\.\d+\.\d+$")) versions.Add(v);
        }
        return LatestPerMinor(versions, 6);
    }

    private static async Task<DownloadSource?> FindOpenIdeaAsync(string version, CancellationToken ct)
    {
        var v = version.TrimStart('v', 'V');
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(15);
            var json = await http.GetStringAsync(
                $"https://api.github.com/repos/l0ng-ai/openidea/releases/tags/v{v}", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("assets", out var assets))
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    if (!name.EndsWith("_windows_x64_portable.zip", StringComparison.OrdinalIgnoreCase)) continue;
                    var url = asset.GetProperty("browser_download_url").GetString() ?? "";
                    if (url.Length > 0) return new DownloadSource(url, name, ArchiveKind.Zip, null);
                }
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to query OpenIDEA {v} assets: {ex.Message}");
        }
        var fallback = $"OpenIDEA_{v}_windows_x64_portable.zip";
        return new DownloadSource(
            $"https://github.com/l0ng-ai/openidea/releases/download/v{v}/{fallback}",
            fallback, ArchiveKind.Zip, null);
    }

    /// <summary>OpenCode：官方桌面端更新接口，只返回当前最新版。</summary>
    private static async Task<List<string>> FetchOpenCodeStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://opencode.ai/update/api/latest/desktop/opencode", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var v = (doc.RootElement.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "")
            .TrimStart('v', 'V');
        return Regex.IsMatch(v, @"^\d+\.\d+\.\d+$") ? [v] : [];
    }

    private static async Task<DownloadSource?> FindOpenCodeAsync(string version, CancellationToken ct)
    {
        var v = version.TrimStart('v', 'V');
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(20);
            var json = await http.GetStringAsync(
                "https://opencode.ai/update/api/latest/desktop/opencode", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var latest = doc.RootElement.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "";
            if (!latest.Equals(v, StringComparison.OrdinalIgnoreCase)) return null;
            if (!doc.RootElement.TryGetProperty("metadata", out var meta) ||
                !meta.TryGetProperty("targets", out var targets) ||
                !targets.TryGetProperty("windows-x64", out var target) ||
                !target.TryGetProperty("url", out var urlEl)) return null;
            var url = urlEl.GetString() ?? "";
            if (url.Length == 0) return null;
            var sha = target.TryGetProperty("sha256", out var s) ? s.GetString() : null;
            return new DownloadSource(url, $"opencode-desktop-{v}-win-x64.zip", ArchiveKind.Zip, sha);
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to query OpenCode {v}: {ex.Message}");
            return null;
        }
    }

    /// <summary>WorkBuddy：官方更新接口返回版本、安装包地址与 SHA256。</summary>
    private static async Task<List<string>> FetchWorkBuddyStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://www.workbuddy.cn/v2/update?platform=workbuddy-win32-x64-user", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var v = (doc.RootElement.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "").Trim();
        return Regex.IsMatch(v, @"^\d+(\.\d+){1,3}$") ? [v] : [];
    }

    private static async Task<DownloadSource?> FindWorkBuddyAsync(string version, CancellationToken ct)
    {
        var v = version.TrimStart('v', 'V');
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(20);
            var json = await http.GetStringAsync(
                "https://www.workbuddy.cn/v2/update?platform=workbuddy-win32-x64-user", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var latest = doc.RootElement.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "";
            if (!latest.Trim().Equals(v, StringComparison.OrdinalIgnoreCase)) return null;
            var url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
            if (url.Length == 0) return null;
            var sha = doc.RootElement.TryGetProperty("sha256hash", out var s) ? s.GetString() : null;
            return new DownloadSource(url, $"WorkBuddy-{v}-win32-x64-user.exe", ArchiveKind.Exe, sha);
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to query WorkBuddy {v}: {ex.Message}");
            return null;
        }
    }

    /// <summary>TRAE：官方版本接口给出各平台安装包地址。</summary>
    private static async Task<List<string>> FetchTraeStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://api.trae.cn/icube/api/v1/native/version/trae/cn/latest", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var versions = new List<string>();
        if (doc.RootElement.TryGetProperty("data", out var data) &&
            data.TryGetProperty("manifest", out var manifest) &&
            manifest.TryGetProperty("win32", out var win) &&
            win.TryGetProperty("versions", out var list))
            foreach (var item in list.EnumerateArray())
            {
                if (item.TryGetProperty("arch", out var arch) && (arch.GetString() ?? "") != "x64") continue;
                var v = item.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "";
                if (Regex.IsMatch(v, @"^\d+\.\d+\.\d+$")) versions.Add(v);
            }
        return versions.Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, VersionDescending).Take(6).ToList();
    }

    private static async Task<DownloadSource?> FindTraeAsync(string version, CancellationToken ct)
    {
        var v = version.TrimStart('v', 'V');
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(20);
            var json = await http.GetStringAsync(
                "https://api.trae.cn/icube/api/v1/native/version/trae/cn/latest", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) &&
                data.TryGetProperty("manifest", out var manifest) &&
                manifest.TryGetProperty("win32", out var win) &&
                win.TryGetProperty("versions", out var list))
                foreach (var item in list.EnumerateArray())
                {
                    if (item.TryGetProperty("arch", out var arch) && (arch.GetString() ?? "") != "x64") continue;
                    var itemVersion = item.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "";
                    if (!itemVersion.Equals(v, StringComparison.OrdinalIgnoreCase)) continue;
                    var url = item.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                    if (url.Length == 0) continue;
                    return new DownloadSource(url, $"TRAE_CN-Setup-x64-{v}.exe", ArchiveKind.Exe, null);
                }
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to query TRAE {v}: {ex.Message}");
        }
        return null;
    }

    /// <summary>Qoder：从官方更新日志读取版本号，安装包使用官方 latest 固定地址（只提供最新版）。</summary>
    private static async Task<List<string>> FetchQoderStableAsync(HttpClient http, CancellationToken ct)
    {
        var html = await http.GetStringAsync("https://qoder.com/changelog", ct).ConfigureAwait(false);
        // 下载地址固定为 latest 安装包，只返回最新版本，避免旧版本号配到最新安装包造成版本记录错乱
        return Regex.Matches(html, @"Qoder\s+(\d+\.\d+\.\d+)")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, VersionDescending)
            .Take(1)
            .ToList();
    }

    /// <summary>ZCode：从官方安装文档页解析 Windows x64 安装包版本与 CDN 直链。</summary>
    private static async Task<List<string>> FetchZCodeStableAsync(HttpClient http, CancellationToken ct)
    {
        var html = await http.GetStringAsync("https://zcode.z.ai/cn/docs/install", ct).ConfigureAwait(false);
        var versions = Regex.Matches(html,
                @"cdn-zcode\.z\.ai/zcode/electron/releases/(\d+\.\d+\.\d+)/windows-x64/ZCode-[^""'\s<>]+\.exe")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, VersionDescending)
            .Take(6)
            .ToList();
        return versions;
    }

    private static async Task<DownloadSource?> FindZCodeAsync(string version, CancellationToken ct)
    {
        var v = version.TrimStart('v', 'V');
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(15);
            var html = await http.GetStringAsync("https://zcode.z.ai/cn/docs/install", ct).ConfigureAwait(false);
            var match = Regex.Match(html,
                $@"(https://cdn-zcode\.z\.ai/zcode/electron/releases/{Regex.Escape(v)}/windows-x64/ZCode-[^""'\s<>]+\.exe)");
            if (match.Success)
                return new DownloadSource(match.Groups[1].Value, $"ZCode-{v}-win-x64.exe", ArchiveKind.Exe, null);
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to parse ZCode {v} download page: {ex.Message}");
        }
        return new DownloadSource(
            $"https://cdn-zcode.z.ai/zcode/electron/releases/{v}/windows-x64/ZCode-{v}-win-x64.exe",
            $"ZCode-{v}-win-x64.exe", ArchiveKind.Exe, null);
    }

    /// <summary>MiniMax Code：从官网页面解析 Windows x64 安装包版本与 CDN 直链。</summary>
    private static async Task<List<string>> FetchMiniMaxCodeStableAsync(HttpClient http, CancellationToken ct)
    {
        var html = await http.GetStringAsync("https://code.minimax.cn/about", ct).ConfigureAwait(false);
        var versions = Regex.Matches(html,
                @"MiniMax(?:%20|\s)Code(?:%20|\s)Setup(?:%20|\s)(\d+\.\d+\.\d+)-x64\.exe")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, VersionDescending)
            .Take(6)
            .ToList();
        return versions;
    }

    private static async Task<DownloadSource?> FindMiniMaxCodeAsync(string version, CancellationToken ct)
    {
        var v = version.TrimStart('v', 'V');
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(15);
            var html = await http.GetStringAsync("https://code.minimax.cn/about", ct).ConfigureAwait(false);
            var match = Regex.Match(html,
                $@"(https://filecdn\.minimax\.chat/[^""'\s<>]*MiniMax(?:%20|\s)Code(?:%20|\s)Setup(?:%20|\s){Regex.Escape(v)}-x64\.exe)");
            if (match.Success)
                return new DownloadSource(match.Groups[1].Value,
                    $"MiniMaxCode-Setup-{v}-x64.exe", ArchiveKind.Exe, null);
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to parse MiniMax Code {v} download page: {ex.Message}");
        }
        return new DownloadSource(
            $"https://filecdn.minimax.chat/public/minimax-agent-prod/release/MiniMax%20Code%20Setup%20{v}-x64.exe",
            $"MiniMaxCode-Setup-{v}-x64.exe", ArchiveKind.Exe, null);
    }

    /// <summary>Claude Code：GitHub releases 正式版（tag 形如 v2.1.358）。</summary>
    private static async Task<List<string>> FetchClaudeCodeStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://api.github.com/repos/anthropics/claude-code/releases?per_page=20", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var versions = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            if (item.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var v = (item.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V');
            if (Regex.IsMatch(v, @"^\d+\.\d+\.\d+$")) versions.Add(v);
        }
        return versions.Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, VersionDescending).Take(8).ToList();
    }

    /// <summary>Codex：GitHub releases/latest 是正式版（tag 形如 rust-v0.180.0）。</summary>
    private static async Task<List<string>> FetchCodexStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://api.github.com/repos/openai/codex/releases/latest", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        // tag 形如 rust-v0.180.0：先剥掉 rust- 前缀，再剥掉 v，否则会留下前导 v 导致匹配失败
        var m = Regex.Match(tag, @"^(?:rust-)?v?(\d+\.\d+\.\d+)$", RegexOptions.IgnoreCase);
        return m.Success ? [m.Groups[1].Value] : [];
    }

    /// <summary>Cursor：官方下载接口返回稳定版版本号与带 commit 的安装包地址。</summary>
    private static async Task<List<string>> FetchCursorStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://cursor.com/api/download?platform=win32-x64-user&releaseTrack=stable", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var v = (doc.RootElement.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "")
            .TrimStart('v', 'V');
        return Regex.IsMatch(v, @"^\d+\.\d+\.\d+$") ? [v] : [];
    }

    private static async Task<DownloadSource?> FindCursorAsync(string version, CancellationToken ct)
    {
        var v = version.TrimStart('v', 'V');
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(20);
            var json = await http.GetStringAsync(
                "https://cursor.com/api/download?platform=win32-x64-user&releaseTrack=stable", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var latest = doc.RootElement.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "";
            if (!latest.Trim().Equals(v, StringComparison.OrdinalIgnoreCase)) return null;
            var url = doc.RootElement.TryGetProperty("downloadUrl", out var u) ? u.GetString() ?? "" : "";
            if (url.Length == 0) return null;
            return new DownloadSource(url, $"Cursor-{v}-UserSetup-x64.exe", ArchiveKind.Exe, null);
        }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to query Cursor {v}: {ex.Message}");
            return null;
        }
    }

    internal static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        })
        { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MyPanel/1.0 (+https://github.com/)");
        return client;
    }

    /// <summary>
    /// 从各官方索引读取可安装版本，只保留 LTS / 稳定版：
    /// Node 只取 LTS 线、Java 只取 LTS、MySQL 只取 LTS、Nginx 只取偶数稳定分支，
    /// 其余语言剔除 alpha / beta / RC / dev 等预发布版本。
    /// </summary>
    public static async Task<IReadOnlyList<string>> FetchVersionsAsync(RuntimeKind kind, CancellationToken ct = default)
    {
        var online = await TryFetchVersionsAsync(kind, ct).ConfigureAwait(false);
        if (online is { Count: > 0 }) return online;
        var d = Get(kind);
        return d.FallbackVersions.Length > 0 ? d.FallbackVersions : [d.DefaultVersion];
    }

    /// <summary>
    /// 只从官方索引在线获取版本列表；网络 / 解析失败返回 null（不回退内置列表）。
    /// 更新检查与「获取最新版本」用它区分「真的拿到了在线列表」和「只是内置兜底」，
    /// 避免把过时的内置备用列表当成在线结果写进缓存。
    /// </summary>
    public static async Task<IReadOnlyList<string>?> TryFetchVersionsAsync(RuntimeKind kind, CancellationToken ct = default)
    {
        var d = Get(kind);
        try
        {
            using var http = CreateClient();
            http.Timeout = TimeSpan.FromSeconds(18);
            var list = kind switch
            {
                RuntimeKind.NodeJs => await FetchNodeLtsAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Go => await FetchGoStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Php => await FetchPhpStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Python => await FetchPythonStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Nginx => await FetchNginxStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Java => await FetchJavaLtsAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Redis => await FetchRedisStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.MySql => await FetchMySqlLtsAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.PostgreSql => await FetchPostgresStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Dbx => await FetchDbxStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Rust => await FetchRustStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.VsCode => await FetchVsCodeStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Composer => await FetchComposerStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Maven => await FetchMavenStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Git => await FetchGitStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Apache => await FetchApacheStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Caddy => await FetchCaddyStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Tomcat => await FetchTomcatStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.DotNet => await FetchDotNetStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Ruby => await FetchRubyStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.MongoDB => await FetchMongoDBStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.MariaDB => await FetchMariaDbStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.SqlServer => await FetchSqlServerStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Oracle => await FetchOracleStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Cloudflared => await FetchCloudflaredStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Gradle => await FetchGradleStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.OpenIdea => await FetchOpenIdeaStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.OpenCode => await FetchOpenCodeStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.WorkBuddy => await FetchWorkBuddyStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Trae => await FetchTraeStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Qoder => await FetchQoderStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Zcode => await FetchZCodeStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.MiniMaxCode => await FetchMiniMaxCodeStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.ClaudeCode => await FetchClaudeCodeStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Codex => await FetchCodexStableAsync(http, ct).ConfigureAwait(false),
                RuntimeKind.Cursor => await FetchCursorStableAsync(http, ct).ConfigureAwait(false),
                _ => []
            };
            return list.Count > 0 ? list : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Infrastructure.PanelLog.Warn($"Failed to fetch online version list for {d.Name}: {ex.Message}");
            return null;
        }
    }

    private static bool IsStable(string version) => !PrereleaseRegex().IsMatch(version);

    /// <summary>
    /// 版本从新到旧排序。统一走 RuntimeVersionRules.Compare（按段补 0 比较），
    /// 不能用「把数字拼成一个整数」的旧做法：5.0.14 与 4.0.14.2 这种位数不同会排反。
    /// </summary>
    private static readonly IComparer<string> VersionDescending =
        Comparer<string>.Create(static (a, b) => RuntimeVersionRules.Compare(b, a));

    /// <summary>同一 minor 只保留最新补丁，版本从新到旧。</summary>
    private static List<string> LatestPerMinor(IEnumerable<string> versions, int take)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = versions
            .Where(v => !string.IsNullOrWhiteSpace(v) && IsStable(v))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, VersionDescending)
            .ThenByDescending(v => v, StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var v in ordered)
        {
            var parts = v.TrimStart('v', 'V').Split('.', '-');
            var minor = parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : v;
            if (!seen.Add(minor)) continue;
            result.Add(v);
            if (result.Count >= take) break;
        }
        return result;
    }

    /// <summary>Node 的 minor 每次发版都会递增，因此按主版本去重。</summary>
    private static List<string> LatestPerMajor(IEnumerable<string> versions, int take)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = versions
            .Where(v => !string.IsNullOrWhiteSpace(v) && IsStable(v))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, VersionDescending);
        var result = new List<string>();
        foreach (var v in ordered)
        {
            var major = v.TrimStart('v', 'V').Split('.')[0];
            if (!seen.Add(major)) continue;
            result.Add(v);
            if (result.Count >= take) break;
        }
        return result;
    }

    private static async Task<List<string>> FetchNodeLtsAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync("https://nodejs.org/dist/index.json", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var candidates = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            // index.json 中 lts 为代号字符串才是 LTS；false 表示 Current（奇数实验线）
            if (!item.TryGetProperty("lts", out var lts) || lts.ValueKind != JsonValueKind.String) continue;
            var v = (item.GetProperty("version").GetString() ?? "").TrimStart('v');
            if (v.Length == 0 || v.Contains('-')) continue;
            if (!item.TryGetProperty("files", out var files)) continue;
            if (!files.EnumerateArray().Any(f => f.GetString() == "win-x64-zip")) continue;
            candidates.Add(v);
        }
        return LatestPerMajor(candidates, 8);
    }

    private static async Task<List<string>> FetchGoStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync("https://go.dev/dl/?mode=json", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var candidates = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("stable", out var st) || !st.GetBoolean()) continue;
            var v = item.GetProperty("version").GetString() ?? "";
            if (!v.StartsWith("go", StringComparison.Ordinal) || !IsStable(v)) continue;
            var need = v + ".windows-amd64.zip";
            if (!item.GetProperty("files").EnumerateArray()
                    .Any(f => f.GetProperty("filename").GetString() == need)) continue;
            candidates.Add(v[2..]);
        }
        return LatestPerMinor(candidates, 6);
    }

    private static async Task<List<string>> FetchPhpStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync("https://windows.php.net/downloads/releases/releases.json", ct)
            .ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var candidates = new List<string>();
        foreach (var branch in doc.RootElement.EnumerateObject())
        {
            if (branch.Value.ValueKind != JsonValueKind.Object) continue;
            if (!branch.Value.TryGetProperty("version", out var ver)) continue;
            var v = ver.GetString() ?? "";
            if (!IsStable(v)) continue;
            var parts = v.Split('.', '-');
            if (parts.Length < 2 || !int.TryParse(parts[0], out var major) ||
                !int.TryParse(parts[1], out var minor)) continue;
            // 只排除过时的 8.0 / 8.1 与更老的 7.x：未来 PHP 9.0 / 10.x 这类新大版本要能自动纳入，
            // 不能写死 8.x，否则官方发了大版本面板永远看不到。
            if (major < 8 || (major == 8 && minor < 2)) continue;
            // 必须真有 Windows x64 NTS 构建
            if (!branch.Value.EnumerateObject().Any(p =>
                    p.Name.StartsWith("nts-", StringComparison.Ordinal) && p.Name.Contains("x64"))) continue;
            candidates.Add(v);
        }
        return LatestPerMinor(candidates, 8);
    }

    /// <summary>
    /// Python 用官方 NuGet 包（Python Software Foundation 发布）：含完整标准库、pip、ensurepip 与 venv，
    /// 解压即用、离线可创建虚拟环境。nuget.org 的版本索引本身只列出已发布的包，
    /// 过滤掉带 -b / -rc 等预发布后缀的版本即可，不会再出现「目录存在但包不存在」的 404。
    /// </summary>
    private static async Task<List<string>> FetchPythonStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://api.nuget.org/v3-flatcontainer/python/index.json", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var candidates = doc.RootElement.GetProperty("versions").EnumerateArray()
            .Select(x => x.GetString() ?? "")
            .Where(v => System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+\.\d+\.\d+$"))
            .Where(v => int.TryParse(v.Split('.')[0], out var major) && major >= 3)
            .ToList();
        return LatestPerMinor(candidates, 6);
    }

    private static async Task<List<string>> FetchNginxStableAsync(HttpClient http, CancellationToken ct)
    {
        var html = await http.GetStringAsync("https://nginx.org/en/download.html", ct).ConfigureAwait(false);
        var candidates = NginxVersionRegex().Matches(html)
            .Select(m => m.Groups[1].Value)
            .Where(v =>
            {
                var parts = v.Split('.');
                // nginx 约定：偶数次版本号为稳定分支，奇数为 mainline
                return parts.Length >= 3 && int.TryParse(parts[1], out var minor) && minor % 2 == 0;
            })
            .ToList();
        return LatestPerMinor(candidates, 6);
    }

    private static async Task<List<string>> FetchJavaLtsAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync("https://api.adoptium.net/v3/info/available_releases", ct)
            .ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        JsonElement lts;
        if (!doc.RootElement.TryGetProperty("available_lts_releases", out lts) &&
            !doc.RootElement.TryGetProperty("available_lts", out lts))
            return [];
        return lts.EnumerateArray()
            .Select(x => x.GetInt32().ToString(CultureInfo.InvariantCulture))
            .Distinct()
            .OrderByDescending(x => int.Parse(x, CultureInfo.InvariantCulture))
            .Take(6)
            .ToList();
    }

    private static async Task<List<string>> FetchRedisStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync("https://api.github.com/repos/tporadowski/redis/releases", ct)
            .ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var candidates = new List<string>();
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            if (release.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var tag = (release.GetProperty("tag_name").GetString() ?? "").TrimStart('v');
            if (tag.Length == 0 || !IsStable(tag)) continue;
            candidates.Add(tag);
        }
        return candidates.Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, VersionDescending)
            .Take(5)
            .ToList();
    }

    private static async Task<List<string>> FetchMySqlLtsAsync(HttpClient http, CancellationToken ct)
    {
        var html = await http.GetStringAsync("https://dev.mysql.com/downloads/mysql/", ct).ConfigureAwait(false);
        // 页面把稳定版标注为「8.4.13 LTS」，Innovation 版本不会带 LTS
        var text = Regex.Replace(html, "<[^>]+>", " ");
        var candidates = MySqlLtsRegex().Matches(text)
            .Select(m => m.Groups[1].Value)
            .ToList();
        return candidates.Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, VersionDescending)
            .Take(5)
            .ToList();
    }

    private static async Task<List<string>> FetchPostgresStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync("https://www.postgresql.org/versions.json", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var candidates = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("supported", out var sup) || !sup.GetBoolean()) continue;
            var major = item.GetProperty("major").GetString() ?? "";
            var minor = item.GetProperty("latestMinor").GetString() ?? "";
            if (major.Length == 0 || minor.Length == 0) continue;
            candidates.Add($"{major}.{minor}");
        }
        return candidates.OrderBy(v => v, VersionDescending).Take(6).ToList();
    }

    /// <summary>
    /// MariaDB：官方 REST API 列出各版本线的最新补丁，只保留 Stable / LTS 版本线，
    /// 按 minor 去重后从新到旧返回。
    /// </summary>
    private static async Task<List<string>> FetchMariaDbStableAsync(HttpClient http, CancellationToken ct)
    {
        var index = await http.GetStringAsync("https://downloads.mariadb.org/rest-api/mariadb/", ct)
            .ConfigureAwait(false);
        using var doc = JsonDocument.Parse(index);
        var majors = new List<string>();
        foreach (var item in doc.RootElement.GetProperty("major_releases").EnumerateArray())
        {
            var id = item.TryGetProperty("release_id", out var rid) ? rid.GetString() ?? "" : "";
            var status = item.TryGetProperty("release_status", out var st) ? st.GetString() ?? "" : "";
            if (!Regex.IsMatch(id, @"^\d+\.\d+$")) continue;
            if (!status.Equals("Stable", StringComparison.OrdinalIgnoreCase)) continue;
            majors.Add(id);
        }
        var candidates = new List<string>();
        foreach (var major in majors.OrderByDescending(m => m, VersionDescending).Take(4))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var json = await http.GetStringAsync(
                    $"https://downloads.mariadb.org/rest-api/mariadb/{major}/", ct).ConfigureAwait(false);
                using var releaseDoc = JsonDocument.Parse(json);
                if (!releaseDoc.RootElement.TryGetProperty("releases", out var releases)) continue;
                foreach (var release in releases.EnumerateObject())
                    if (Regex.IsMatch(release.Name, @"^\d+\.\d+\.\d+$"))
                        candidates.Add(release.Name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Infrastructure.PanelLog.Warn($"Failed to list MariaDB {major} releases: {ex.Message}");
            }
        }
        return LatestPerMinor(candidates, 6);
    }

    /// <summary>SQL Server：从 Microsoft 官方下载页解析当前 Express 大版本，解析失败退回已知版本。</summary>
    private static async Task<List<string>> FetchSqlServerStableAsync(HttpClient http, CancellationToken ct)
    {
        var html = await http.GetStringAsync("https://www.microsoft.com/en-us/sql-server/sql-server-downloads", ct)
            .ConfigureAwait(false);
        var years = Regex.Matches(html, @"SQL(20\d\d)-SSEI-Expr")
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .OrderByDescending(v => v, StringComparer.Ordinal)
            .Take(3)
            .ToList();
        if (years.Count == 0) years.Add("2025");
        return years;
    }

    /// <summary>Oracle：Oracle AI Database Free 目前仅一个 Windows 安装介质版本。</summary>
    private static Task<List<string>> FetchOracleStableAsync(HttpClient http, CancellationToken ct) =>
        Task.FromResult(new List<string> { "23.26.0" });

    /// <summary>Cloudflare Tunnel：GitHub releases 的 tag 即日历版本号（2026.12.2），只取带 Windows amd64 exe 的正式版。</summary>
    private static async Task<List<string>> FetchCloudflaredStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://api.github.com/repos/cloudflare/cloudflared/releases?per_page=30", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var versions = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            if (item.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var v = (item.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V');
            if (!Regex.IsMatch(v, @"^\d+\.\d+\.\d+$")) continue;
            if (item.TryGetProperty("assets", out var assets) &&
                !assets.EnumerateArray().Any(a =>
                    (a.GetProperty("name").GetString() ?? "")
                    .Equals("cloudflared-windows-amd64.exe", StringComparison.OrdinalIgnoreCase))) continue;
            versions.Add(v);
        }
        return LatestPerMinor(versions, 6);
    }

    private static async Task<List<string>> FetchDbxStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync("https://api.github.com/repos/t8y2/dbx/releases", ct)
            .ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var result = new List<string>();
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            if (release.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var tag = (release.GetProperty("tag_name").GetString() ?? "").TrimStart('v');
            if (tag.Length == 0 || !IsStable(tag)) continue;
            var hasPortable = release.TryGetProperty("assets", out var assets) &&
                              assets.EnumerateArray().Any(a =>
                                  (a.GetProperty("name").GetString() ?? "")
                                  .EndsWith("x64-portable.zip", StringComparison.OrdinalIgnoreCase));
            if (!hasPortable) continue;
            result.Add(tag);
            if (result.Count >= 8) break;
        }
        return result;
    }

    /// <summary>Rust 正式版 tag（rust-lang/rust releases），只要 x.y.z 形式的稳定版。</summary>
    private static async Task<List<string>> FetchRustStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://api.github.com/repos/rust-lang/rust/releases?per_page=20", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var result = new List<string>();
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            if (release.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var tag = (release.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V');
            if (!Regex.IsMatch(tag, @"^\d+\.\d+\.\d+$")) continue;
            result.Add(tag);
        }
        return result.Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, VersionDescending).Take(8).ToList();
    }

    /// <summary>VS Code 官方稳定版列表（新 → 旧）。</summary>
    private static async Task<List<string>> FetchVsCodeStableAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(
            "https://update.code.visualstudio.com/api/releases/stable", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var result = new List<string>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var v = item.GetString() ?? "";
            if (!Regex.IsMatch(v, @"^\d+\.\d+\.\d+$")) continue;
            result.Add(v);
            if (result.Count >= 12) break;
        }
        return result;
    }

    [GeneratedRegex(@"nginx-(\d+\.\d+\.\d+)\.zip", RegexOptions.IgnoreCase)]
    private static partial Regex NginxVersionRegex();

    [GeneratedRegex(@"(?i)(alpha|beta|rc\d*|dev|snapshot|preview|nightly)")]
    private static partial Regex PrereleaseRegex();

    [GeneratedRegex(@"(\d+\.\d+\.\d+)\s+LTS")]
    private static partial Regex MySqlLtsRegex();
}

/// <summary>
/// 「后台服务」类型的单一登记源。
///
/// 以前「哪些运行时能当服务启动」散落在 PanelEngine.RuntimeOf、AppDetailViewModel.ServiceKindOf、
/// Config.Services 默认清单等多个 switch 里，每加一种服务都要到处补 case，漏一处就会出现
/// 「装好了但一键启动不拉它」「卡片没有启停按钮」这类问题（1.6.5 的 Redis / MySQL 就是这么漏的）。
///
/// 现在只在 RuntimeCatalog 的 RuntimeDescriptor.Service 上声明一次。以后要新增一种后台服务，
/// 只需三步，其余全部自动认得它：
///   1) 在 ServiceKind / RuntimeKind 各加一个枚举值；
///   2) 对应 RuntimeDescriptor 上写 Service = ServiceKind.Xxx；
///   3) ServiceDefinition.CreateDefault 补默认端口、PanelEngine.StartServiceAsync 补启动分支。
/// 一键启动 / 一键停止、随面板启动、总览卡片状态与启停、应用详情、配置补齐都从这里取类型。
/// </summary>
public static class ServiceCatalog
{
    private static readonly Lazy<Dictionary<ServiceKind, RuntimeKind>> ByService = new(() =>
        RuntimeCatalog.All.Where(d => d.Service is not null)
            .GroupBy(d => d.Service!.Value)
            .ToDictionary(g => g.Key, g => g.First().Kind));

    private static readonly Lazy<Dictionary<RuntimeKind, ServiceKind>> ByRuntime = new(() =>
        RuntimeCatalog.All.Where(d => d.Service is not null)
            .GroupBy(d => d.Kind)
            .ToDictionary(g => g.Key, g => g.First().Service!.Value));

    private static readonly Lazy<IReadOnlyList<ServiceKind>> AllCache = new(() =>
        ByService.Value.Keys.OrderBy(k => (int)k).ToList());

    /// <summary>所有登记过的服务类型。</summary>
    public static IReadOnlyList<ServiceKind> All => AllCache.Value;

    /// <summary>运行时 → 服务类型；语言运行时 / 桌面工具返回 null。</summary>
    public static ServiceKind? For(RuntimeKind kind) =>
        ByRuntime.Value.TryGetValue(kind, out var s) ? s : null;

    /// <summary>服务类型 → 运行时；未登记返回 null（不再默认猜成 PostgreSQL）。</summary>
    public static RuntimeKind? RuntimeOf(ServiceKind kind) =>
        ByService.Value.TryGetValue(kind, out var r) ? r : null;

    /// <summary>
    /// 从「实际已安装的运行时」推导当前可启动的服务列表。
    /// 不读 Config.Services 静态清单，也不看 AutoStart 开关：以后新装任何版本、任何新服务种类，
    /// 只要在 catalog 里登记过，就会被一键启动自动带上。
    /// </summary>
    public static IReadOnlyList<ServiceKind> Installed(PanelConfig config) =>
        config.Runtimes
            .Select(r => For(r.Kind))
            .Where(s => s is not null)
            .Select(s => s!.Value)
            .Distinct()
            .OrderBy(k => (int)k)
            .ToList();

    /// <summary>自检：枚举里新增了值、却忘了在 RuntimeCatalog 登记的服务类型。</summary>
    public static IReadOnlyList<ServiceKind> Unregistered() =>
        Enum.GetValues<ServiceKind>().Except(ByService.Value.Keys).ToList();
}

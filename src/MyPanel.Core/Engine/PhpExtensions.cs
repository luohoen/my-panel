using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.Core.Engine;

/// <summary>一个 PHP 扩展的目录项 + 当前安装/启用状态。</summary>
public sealed class PhpExtension
{
    public string Name { get; init; } = "";
    public string Dll { get; init; } = "";
    public string Title { get; init; } = "";

    /// <summary>中文说明，展示在扩展列表里。</summary>
    public string Description { get; init; } = "";

    /// <summary>true = 用 zend_extension 加载（opcache / xdebug）。</summary>
    public bool Zend { get; init; }

    /// <summary>true = PHP 官方压缩包自带，不需要下载。</summary>
    public bool Bundled { get; init; }

    /// <summary>PECL 包名（redis / xdebug …），为空表示需要到官方 PHP 发行包里补齐 dll。</summary>
    public string? Pecl { get; init; }

    /// <summary>ext 目录中是否已有该 dll，或该扩展已静态编译进 php.exe（无需 dll）。</summary>
    public bool Installed { get; set; }

    /// <summary>php.ini 中是否已启用；静态编译的内置扩展恒为 true。</summary>
    public bool Enabled { get; set; }

    /// <summary>true = 静态编译进 PHP 内核，没有独立 dll，也不需要写 extension= 行。</summary>
    public bool BuiltIn { get; set; }

    public string SourceText => BuiltIn ? "静态编译 · 免安装" :
        Bundled ? "官方发行包" : Pecl is null ? "需手动放置" : "PECL 在线安装";

    /// <summary>目录项是公共模板，扫描时复制一份，避免不同 PHP 版本互相覆盖状态。</summary>
    public PhpExtension Clone() => new()
    {
        Name = Name, Dll = Dll, Title = Title, Description = Description,
        Zend = Zend, Bundled = Bundled, Pecl = Pecl,
        Installed = Installed, Enabled = Enabled, BuiltIn = BuiltIn
    };
}

/// <summary>php.ini 的扩展区块读写（只维护 MyPanel 自己写入的那一段）。</summary>
public static class PhpIni
{
    public const string Begin = "; ==== MyPanel extensions: begin (auto-managed, do not edit) ====";
    public const string End = "; ==== MyPanel extensions: end ====";

    // 注意结尾的 \r? ：Windows 换行是 \r\n，$ 只匹配 \n 之前的位置，不处理 \r 会匹配不到
    private static readonly Regex ExtensionLine = new(
        "^[ \t]*(zend_)?extension[ \t]*=[ \t]*\"?([^\"\r\n;]+)\"?[ \t]*\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string PathFor(string phpRoot) => Path.Combine(phpRoot, "php.ini");

    /// <summary>没有 php.ini 时用官方 php.ini-production 生成本地配置。</summary>
    public static void Ensure(string phpRoot)
    {
        var ini = PathFor(phpRoot);
        if (File.Exists(ini)) return;
        var production = Path.Combine(phpRoot, "php.ini-production");
        var text = File.Exists(production) ? File.ReadAllText(production, Encoding.UTF8) : "";
        if (text.Length == 0) text = "[PHP]\n";
        text = text.Replace("; extension_dir = \"ext\"", "extension_dir = \"ext\"")
            .Replace(";extension_dir = \"ext\"", "extension_dir = \"ext\"")
            .Replace("memory_limit = 128M", "memory_limit = 256M")
            .Replace(";cgi.fix_pathinfo=1", "cgi.fix_pathinfo=1")
            .Replace("post_max_size = 8M", "post_max_size = 64M")
            .Replace("upload_max_filesize = 2M", "upload_max_filesize = 64M");
        if (!text.Contains("date.timezone", StringComparison.OrdinalIgnoreCase))
            text += Environment.NewLine + "date.timezone = Asia/Shanghai" + Environment.NewLine;
        if (!text.Contains("extension_dir", StringComparison.Ordinal))
            text += Environment.NewLine + "extension_dir = \"ext\"" + Environment.NewLine;
        File.WriteAllText(ini, text, new UTF8Encoding(false));
    }

    /// <summary>读取已启用的 dll 名单（整份 php.ini，不限于 MyPanel 区块）。</summary>
    public static HashSet<string> EnabledDlls(string phpRoot)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ini = PathFor(phpRoot);
        if (!File.Exists(ini)) return set;
        foreach (Match m in ExtensionLine.Matches(File.ReadAllText(ini, Encoding.UTF8)))
            set.Add(Normalize(m.Groups[2].Value));
        return set;
    }

    /// <summary>用给定清单重写 MyPanel 扩展区块，已有的同名启用行会被注释掉避免重复加载。</summary>
    public static void WriteEnabled(string phpRoot, IEnumerable<(string Dll, bool Zend)> items)
    {
        var ini = PathFor(phpRoot);
        var lines = new List<(string Dll, bool Zend)>();
        foreach (var item in items)
        {
            var dll = Normalize(item.Dll);
            if (dll.Length == 0) continue;
            if (lines.Any(x => string.Equals(Normalize(x.Dll), dll, StringComparison.OrdinalIgnoreCase))) continue;
            lines.Add((dll, item.Zend));
        }

        var text = File.Exists(ini) ? File.ReadAllText(ini, Encoding.UTF8) : "";
        text = StripBlock(text);

        if (lines.Count > 0)
        {
            var wanted = lines.Select(x => Normalize(x.Dll)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // 避免与区块外的启用行重复（PHP 会报 already loaded）
            text = ExtensionLine.Replace(text, m =>
                wanted.Contains(Normalize(m.Groups[2].Value))
                    ? "; " + m.Value.TrimStart() + "  ; disabled by MyPanel"
                    : m.Value);

            var block = new StringBuilder();
            block.AppendLine(Begin);
            foreach (var (dll, zend) in lines)
                block.AppendLine((zend ? "zend_extension=" : "extension=") + dll);
            block.AppendLine(End);
            text = text.TrimEnd() + Environment.NewLine + block;
        }
        File.WriteAllText(ini, text, new UTF8Encoding(false));
    }

    private static string StripBlock(string text)
    {
        var start = text.IndexOf(Begin, StringComparison.Ordinal);
        if (start < 0) return text;
        var end = text.IndexOf(End, start, StringComparison.Ordinal);
        if (end < 0) return text[..start];
        end += End.Length;
        while (end < text.Length && (text[end] == '\r' || text[end] == '\n')) end++;
        return text[..start] + text[end..];
    }

    private static string Normalize(string value)
    {
        var v = value.Trim().Trim('"').Replace('/', '\\');
        var slash = v.LastIndexOf('\\');
        if (slash >= 0) v = v[(slash + 1)..];
        if (v.Length == 0) return "";
        return v.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? v : v + ".dll";
    }
}

/// <summary>PHP 扩展的扫描、启用与 PECL 在线安装。</summary>
public sealed partial class PhpExtensionManager
{
    private readonly PanelPaths _paths;

    public PhpExtensionManager(PanelPaths paths) => _paths = paths;

    /// <summary>常用扩展清单（官方内置 + 常用 PECL）。</summary>
    public static IReadOnlyList<PhpExtension> Catalog { get; } = new List<PhpExtension>
    {
        New("curl", "cURL", "HTTP 客户端，几乎所有 Composer 包都会用到", bundled: true),
        New("openssl", "OpenSSL", "HTTPS、加密与签名支持", bundled: true),
        New("mbstring", "Multibyte String", "多字节字符（中文）处理，框架基本必备", bundled: true),
        New("mysqli", "MySQLi", "MySQL 原生驱动，配合 phpMyAdmin 等使用", bundled: true),
        New("pdo_mysql", "PDO MySQL", "PDO 方式连接 MySQL", bundled: true),
        New("pdo_sqlite", "PDO SQLite", "PDO 方式连接 SQLite", bundled: true),
        New("sqlite3", "SQLite3", "SQLite 原生驱动", bundled: true),
        New("pdo_pgsql", "PDO PostgreSQL", "PDO 方式连接 PostgreSQL", bundled: true),
        New("pgsql", "PostgreSQL", "PostgreSQL 原生驱动", bundled: true),
        New("gd", "GD 图像库", "生成缩略图、验证码、水印", bundled: true),
        New("exif", "EXIF", "读取图片 EXIF 信息", bundled: true),
        New("fileinfo", "Fileinfo", "识别上传文件的真实类型", bundled: true),
        New("intl", "Intl", "国际化：时区、排序、NumberFormatter", bundled: true),
        New("zip", "Zip", "压缩包读写，Composer 解包依赖它", bundled: true),
        New("sodium", "Sodium", "现代加密库（libsodium）", bundled: true),
        New("opcache", "OPcache", "字节码缓存，生产环境强烈建议开启", bundled: true, zend: true),
        New("sockets", "Sockets", "底层 Socket 通信", bundled: true),
        New("bcmath", "BCMath", "任意精度数学运算", bundled: true),
        New("calendar", "Calendar", "日历格式转换", bundled: true),
        New("ftp", "FTP", "FTP 客户端", bundled: true),
        New("gettext", "Gettext", "多语言翻译", bundled: true),
        New("shmop", "Shmop", "共享内存操作", bundled: true),
        New("soap", "SOAP", "SOAP 客户端/服务端", bundled: true),
        New("tidy", "Tidy", "HTML 清理与修复", bundled: true),
        New("xsl", "XSL", "XSLT 转换", bundled: true),
        New("bz2", "BZip2", "bzip2 压缩", bundled: true),
        New("gmp", "GMP", "大整数运算", bundled: true),
        New("ldap", "LDAP", "LDAP 目录服务", bundled: true),
        New("imap", "IMAP", "收取邮件（PHP 8.4 起官方包不再提供）", bundled: true),
        New("redis", "Redis", "连接 Redis 服务，缓存/队列常用", pecl: "redis"),
        New("xdebug", "Xdebug", "断点调试与性能分析，配合 VS Code 使用", pecl: "xdebug", zend: true),
        New("imagick", "ImageMagick", "更强的图像处理（需自行安装 ImageMagick 运行时）", pecl: "imagick"),
        New("memcached", "Memcached", "Memcached 客户端（需要 libmemcached）", pecl: "memcached"),
        New("yaml", "YAML", "解析 YAML 配置", pecl: "yaml"),
        New("mongodb", "MongoDB", "MongoDB 驱动", pecl: "mongodb"),
        New("igbinary", "Igbinary", "更省空间的序列化（redis 推荐）", pecl: "igbinary"),
        New("msgpack", "MessagePack", "MessagePack 序列化", pecl: "msgpack"),
        New("swoole", "Swoole", "协程与常驻内存框架", pecl: "swoole"),
    };

    private static PhpExtension New(string name, string title, string description, bool bundled = false,
        string? pecl = null, bool zend = false) => new()
    {
        Name = name,
        Dll = $"php_{name}.dll",
        Title = title,
        Description = description,
        Bundled = bundled,
        Pecl = pecl,
        Zend = zend
    };

    public static string RootOf(RuntimeInstance php) => RuntimeManager.RootOf(php);

    public static string ExtDirOf(RuntimeInstance php) => Path.Combine(RootOf(php), "ext");

    // php -n -m 的结果按 exe + 修改时间缓存：切换 PHP 版本时不会重复启动进程
    private static readonly ConcurrentDictionary<string, HashSet<string>> BuiltInCache =
        new(StringComparer.OrdinalIgnoreCase);

    // PHP 内核模块名与扩展目录项名不一致的少数几个
    private static readonly Dictionary<string, string> BuiltInAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["opcache"] = "Zend OPcache"
    };

    /// <summary>
    /// 用 php -n -m 读出「不依赖 php.ini、静态编译进内核」的模块。
    /// 这些扩展本来就没有 php_xxx.dll（例如 8.5 的 bcmath / calendar / OPcache），
    /// 只按 dll 是否存在判断会把它们误报成"未安装"，而且还没法安装。
    /// </summary>
    private static HashSet<string> BuiltInModules(RuntimeInstance php)
    {
        var root = RootOf(php);
        var exe = Path.Combine(root, "php.exe");
        if (!File.Exists(exe)) exe = Path.Combine(root, "php-cgi.exe");
        if (!File.Exists(exe) && !string.IsNullOrWhiteSpace(php.ExecutablePath) && File.Exists(php.ExecutablePath))
            exe = php.ExecutablePath;
        if (!File.Exists(exe)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var key = exe + "|" + File.GetLastWriteTimeUtc(exe).Ticks;
        return BuiltInCache.GetOrAdd(key, _ =>
        {
            var modules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var output = Fs.RunAndCapture(exe, "-n -m", 8000);
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.Trim().TrimEnd('\r');
                if (line.Length == 0 || line[0] == '[') continue;
                if (line.StartsWith("PHP ", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Warning:", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Failed", StringComparison.OrdinalIgnoreCase)) continue;
                modules.Add(line);
            }
            return modules;
        });
    }

    /// <summary>扫描某个 PHP 版本：哪些扩展已安装、哪些已在 php.ini 中启用。</summary>
    public IReadOnlyList<PhpExtension> Scan(RuntimeInstance php)
    {
        var root = RootOf(php);
        PhpIni.Ensure(root);
        var extDir = ExtDirOf(php);
        var enabled = PhpIni.EnabledDlls(root);
        var builtIn = BuiltInModules(php);
        var list = new List<PhpExtension>();
        foreach (var template in Catalog)
        {
            var item = template.Clone();
            var alias = BuiltInAliases.TryGetValue(item.Name, out var a) ? a : item.Name;
            item.BuiltIn = builtIn.Contains(item.Name) || builtIn.Contains(alias);
            var dllExists = File.Exists(Path.Combine(extDir, item.Dll));
            item.Installed = dllExists || item.BuiltIn;
            item.Enabled = item.BuiltIn || enabled.Contains(item.Dll);
            list.Add(item);
        }
        return list;
    }

    /// <summary>把勾选结果写回 php.ini（静态编译的内置扩展不写 extension= 行）。</summary>
    public void Save(RuntimeInstance php, IEnumerable<PhpExtension> extensions)
    {
        var root = RootOf(php);
        PhpIni.Ensure(root);
        var wanted = extensions.Where(e => e.Enabled && e.Installed && !e.BuiltIn).ToList();
        PhpIni.WriteEnabled(root, wanted.Select(e => (e.Dll, e.Zend)));
        PanelLog.Info($"PHP {php.Version} extension config updated: {string.Join(", ", wanted.Select(e => e.Name))}");
    }

    /// <summary>
    /// PHP 同线更新后把旧版本已装/已启用的扩展同步到新版：
    /// 旧 ext 目录里新版缺失的 dll 复制过去，旧 php.ini 启用的扩展写进新版托管区块。
    /// 只做本地文件复制、不联网；兼容线限定在主.次版本内，dll 二进制兼容。
    /// </summary>
    public string MigrateTo(RuntimeInstance oldPhp, RuntimeInstance newPhp)
    {
        var oldRoot = RootOf(oldPhp);
        var newRoot = RootOf(newPhp);
        var oldExt = ExtDirOf(oldPhp);
        var newExt = ExtDirOf(newPhp);
        var copied = new List<string>();

        if (Directory.Exists(oldExt))
        {
            Directory.CreateDirectory(newExt);
            foreach (var file in Directory.EnumerateFiles(oldExt, "*.dll"))
            {
                var name = Path.GetFileName(file);
                var target = Path.Combine(newExt, name);
                // 新版发行包自带的同名 dll 优先，避免用旧版文件覆盖新版官方构建
                if (File.Exists(target)) continue;
                File.Copy(file, target, overwrite: false);
                copied.Add(name);
            }
        }

        // EnabledDlls 读整份 php.ini（含用户手写行），不只是 MyPanel 托管区块
        var enabled = PhpIni.EnabledDlls(oldRoot);
        var usable = new List<(string Dll, bool Zend)>();
        var skipped = new List<string>();
        foreach (var dll in enabled)
        {
            if (!File.Exists(Path.Combine(newExt, dll)))
            {
                skipped.Add(dll);
                continue;
            }
            var zend = Catalog.FirstOrDefault(e => e.Dll.Equals(dll, StringComparison.OrdinalIgnoreCase))?.Zend
                       ?? (dll.Contains("xdebug", StringComparison.OrdinalIgnoreCase) ||
                           dll.Contains("opcache", StringComparison.OrdinalIgnoreCase));
            usable.Add((dll, zend));
        }
        // 旧版没有 php.ini 或没启用任何扩展时，不要动新版默认配置
        if (enabled.Count > 0)
        {
            PhpIni.Ensure(newRoot);
            PhpIni.WriteEnabled(newRoot, usable);
        }

        var summary = enabled.Count == 0
            ? "旧版本没有启用的扩展"
            : $"已同步 {usable.Count} 个启用的扩展" +
              (copied.Count > 0 ? $"（复制 {copied.Count} 个 dll）" : "");
        if (skipped.Count > 0)
            summary += $"；新版不含 {skipped.Count} 个旧扩展（{string.Join("、", skipped)}）";
        var logSummary = enabled.Count == 0
            ? "no enabled extensions in old version"
            : $"{usable.Count} enabled extension(s) synced" + (copied.Count > 0 ? $" ({copied.Count} dll copied)" : "");
        if (skipped.Count > 0) logSummary += $"; {skipped.Count} old extension(s) not in new version";
        PanelLog.Info($"PHP {oldPhp.Version} → {newPhp.Version} extension sync: {logSummary}");
        return summary;
    }

    /// <summary>
    /// 统一安装入口：PECL 扩展走 PECL 仓库；官方内置扩展从 PHP 官方发行包补齐 dll；
    /// 已静态编译进内核的扩展直接跳过。整个过程上报字节级进度，供 UI 显示下载动画。
    /// </summary>
    public Task<PhpExtension> InstallAsync(RuntimeInstance php, PhpExtension extension,
        IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        if (extension.BuiltIn)
        {
            Report(progress, $"{extension.Title} 已编译进 PHP 内核，无需安装", 100);
            return Task.FromResult(extension);
        }
        return extension.Pecl is not null
            ? InstallFromPeclAsync(php, extension, progress, ct)
            : InstallFromOfficialZipAsync(php, extension, progress, ct);
    }

    private static void Report(IProgress<InstallProgress>? progress, string message, double percent = -1) =>
        progress?.Report(new InstallProgress { Message = message, Percent = percent });

    private static readonly IProgress<InstallProgress> NoopProgress = new SilentProgress();

    private sealed class SilentProgress : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value) { }
    }

    /// <summary>统一下载：复用运行时的断点续传 + 重试 + 百分比/速度上报。</summary>
    private static Task DownloadAsync(string url, string file, IProgress<InstallProgress>? progress,
        CancellationToken ct) => RuntimeManager.DownloadFileAsync(url, file, progress ?? NoopProgress, ct);

    /// <summary>从 windows.php.net 的 PECL 仓库下载并解压扩展 dll。</summary>
    public async Task<PhpExtension> InstallFromPeclAsync(RuntimeInstance php, PhpExtension extension,
        IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(extension.Pecl))
            throw new InvalidOperationException($"{extension.Title} 不支持 PECL 在线安装。");

        var phpVersion = NormalizePhpVersion(php.Version);            // 8.5
        var tag = phpVersion.Replace(".", "");                        // 85
        var baseUri = $"https://windows.php.net/downloads/pecl/releases/{extension.Pecl}/";
        Report(progress, $"查询 {extension.Title} 的版本列表…");

        using var http = RuntimeCatalog.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(30);
        var index = await http.GetStringAsync(baseUri, ct).ConfigureAwait(false);
        var versions = VersionLink().Matches(index)
            .Select(m => m.Groups[1].Value)
            .Where(v => Version.TryParse(v, out _))   // 跳过 5.3.7RC1 / beta 之类
            .Distinct()
            .OrderByDescending(v => ParseVersion(v))
            .ToList();
        if (versions.Count == 0) throw new InvalidOperationException($"无法读取 {extension.Pecl} 的版本列表");

        string? downloadUrl = null;
        string? matched = null;
        foreach (var version in versions.Take(6))
        {
            ct.ThrowIfCancellationRequested();
            Report(progress, $"检查 {extension.Pecl} {version} 是否支持 PHP {phpVersion}…");
            string listing;
            try { listing = await http.GetStringAsync(baseUri + version + "/", ct).ConfigureAwait(false); }
            catch (HttpRequestException) { continue; }

            var candidates = ZipLink().Matches(listing).Select(m => m.Groups[1].Value)
                .Where(n => n.StartsWith($"php_{extension.Pecl}-", StringComparison.OrdinalIgnoreCase))
                .Where(n => n.Contains($"-{phpVersion}-nts-", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(n => n.Contains("-vs17-", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (candidates.Count == 0) continue;
            downloadUrl = baseUri + version + "/" + Uri.EscapeDataString(candidates[0]);
            matched = version;
            break;
        }

        if (downloadUrl is null)
            throw new InvalidOperationException(L.T(
                "PECL 上没有适配 PHP {0} 的 {1} 构建（需要 NTS x64）。\n可以改用 PHP 8.4 / 8.3，或到 https://windows.php.net/downloads/pecl/releases/ 手动下载 dll 放进 ext 目录。",
                phpVersion, extension.Title));

        Directory.CreateDirectory(_paths.ExtensionsDir);
        var zip = Path.Combine(_paths.ExtensionsDir, $"{extension.Pecl}-{matched}-php{tag}.zip");
        Report(progress, $"下载 {extension.Title} {matched}…", 2);
        await DownloadAsync(downloadUrl, zip, progress, ct).ConfigureAwait(false);

        Report(progress, "解压到 PHP 的 ext 目录…", 94);
        var extDir = ExtDirOf(php);
        Directory.CreateDirectory(extDir);
        using (var archive = ZipFile.OpenRead(zip))
        {
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                if (!entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                entry.ExtractToFile(Path.Combine(extDir, entry.Name), overwrite: true);
            }
        }
        try { File.Delete(zip); } catch { }

        var installed = FinishInstall(php, extension, progress);
        PanelLog.Info($"Installing PHP extension: {php.Version} / {extension.Name} <- {downloadUrl}");
        return installed;
    }

    /// <summary>
    /// 官方内置扩展但本机 ext 目录缺 dll 时，从 PHP 官方发行包里把对应 dll 补齐。
    /// 优先复用面板之前下载的 PHP 安装包缓存（离线也能用），否则在线下载。
    /// </summary>
    private async Task<PhpExtension> InstallFromOfficialZipAsync(RuntimeInstance php, PhpExtension extension,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        Report(progress, $"查找 PHP {php.Version} 官方发行包…");
        var (url, cached) = await ResolveOfficialZipAsync(php.Version, ct).ConfigureAwait(false);
        Directory.CreateDirectory(_paths.DownloadsDir);
        var zip = cached ?? Path.Combine(_paths.DownloadsDir,
            PanelPaths.Sanitize("php-official-" + Path.GetFileName(new Uri(url!).AbsolutePath)));

        if (cached is null)
        {
            Report(progress, $"下载 PHP {php.Version} 官方发行包…", 2);
            await DownloadAsync(url!, zip, progress, ct).ConfigureAwait(false);
        }

        Report(progress, $"从发行包提取 {extension.Dll}…", 94);
        var extDir = ExtDirOf(php);
        Directory.CreateDirectory(extDir);
        using (var archive = ZipFile.OpenRead(zip))
        {
            var entry = archive.Entries.FirstOrDefault(e =>
                e.FullName.Replace('\\', '/').EndsWith("ext/" + extension.Dll,
                    StringComparison.OrdinalIgnoreCase));
            if (entry is null)
                throw new InvalidOperationException(L.T(
                    "PHP {0} 官方发行包里没有 {1}。\n该扩展可能已静态编译进内核，或从这个 PHP 版本起被官方移除（例如 PHP 8.4 起不再提供 imap）。\n这种情况无法在线安装，可点「打开 ext 目录」手动放入匹配版本的 dll。",
                    php.Version, extension.Dll));
            entry.ExtractToFile(Path.Combine(extDir, extension.Dll), overwrite: true);
        }
        // 官方发行包缓存保留下来，方便后续继续补其它扩展
        var installed = FinishInstall(php, extension, progress);
        PanelLog.Info($"Adding PHP extension from official release: {php.Version} / {extension.Name}");
        return installed;
    }

    /// <summary>校验 dll 落地并把扩展追加进 php.ini（保留用户自己写的其它启用行）。</summary>
    private static PhpExtension FinishInstall(RuntimeInstance php, PhpExtension extension,
        IProgress<InstallProgress>? progress)
    {
        extension.Installed = File.Exists(Path.Combine(ExtDirOf(php), extension.Dll));
        if (!extension.Installed)
            throw new InvalidOperationException($"没有找到 {extension.Dll}，可能该扩展需要单独构建。");

        var root = RootOf(php);
        PhpIni.Ensure(root);
        var enabledNow = PhpIni.EnabledDlls(root);
        var items = enabledNow.Select(dll => (Dll: dll,
                Zend: Catalog.FirstOrDefault(e => e.Dll.Equals(dll, StringComparison.OrdinalIgnoreCase))?.Zend ?? false))
            .ToList();
        if (!items.Any(x => x.Dll.Equals(extension.Dll, StringComparison.OrdinalIgnoreCase)))
            items.Add((extension.Dll, extension.Zend));
        PhpIni.WriteEnabled(root, items);
        extension.Enabled = true;
        Report(progress, $"{extension.Title} 安装完成，已写入 php.ini", 100);
        return extension;
    }

    private const string ReleasesJson = "https://windows.php.net/downloads/releases/releases.json";
    private const string ReleasesRoot = "https://windows.php.net/downloads/releases/";
    private const string ArchivesRoot = ReleasesRoot + "archives/";

    /// <summary>定位当前 PHP 版本的官方 NTS x64 发行包：本地缓存 → releases.json → archives 目录。</summary>
    private async Task<(string? Url, string? Cached)> ResolveOfficialZipAsync(string version, CancellationToken ct)
    {
        var clean = version.Split('-')[0];            // 8.5.12-1 → 8.5.12
        var minor = NormalizePhpVersion(clean);       // 8.5

        var cached = FindCachedPhpZip(version, clean);
        if (cached is not null) return (null, cached);

        try
        {
            using var http = RuntimeCatalog.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(20);
            var json = await http.GetStringAsync(ReleasesJson, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var candidates = new List<(string Version, string Path)>();
            foreach (var branch in doc.RootElement.EnumerateObject())
            {
                if (branch.Value.ValueKind != JsonValueKind.Object) continue;
                if (!branch.Value.TryGetProperty("version", out var ver)) continue;
                var v = ver.GetString() ?? "";
                if (!v.Equals(minor, StringComparison.Ordinal) &&
                    !v.StartsWith(minor + ".", StringComparison.Ordinal)) continue;
                var path = FindNtsX64(branch.Value);
                if (path is not null) candidates.Add((v, path));
            }
            var chosen = candidates
                .OrderByDescending(c => c.Version.Equals(clean, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(c => ParseVersion(c.Version))
                .FirstOrDefault();
            if (chosen.Path is not null) return (ReleasesRoot + chosen.Path, null);

            // 老版本在 archives 目录里
            var archives = await http.GetStringAsync(ArchivesRoot, ct).ConfigureAwait(false);
            var names = ArchiveZipLink().Matches(archives).Select(m => m.Groups[1].Value)
                .Where(n => n.Contains(clean, StringComparison.OrdinalIgnoreCase) ||
                            n.Contains(minor + ".", StringComparison.Ordinal))
                .ToList();
            if (names.Count > 0)
                return (ArchivesRoot + Uri.EscapeDataString(names[^1]), null);
        }
        catch (Exception ex)
        {
            PanelLog.Warn($"Failed to query official release for PHP {version}: {ex.Message}");
        }

        throw new InvalidOperationException(L.T(
            "找不到 PHP {0} 的官方 NTS x64 发行包，无法补齐 {1} 系列的内置扩展。\n可以先在「运行环境」里重新安装该 PHP 版本，面板会缓存官方压缩包；或点「打开 ext 目录」手动放入匹配版本的 dll。",
            version, minor));
    }

    private static string? FindNtsX64(JsonElement branch)
    {
        JsonElement? chosen = null;
        foreach (var key in new[] { "nts-vs17-x64", "nts-vs16-x64", "nts-vc15-x64" })
            if (branch.TryGetProperty(key, out var p)) { chosen = p; break; }
        if (chosen is null)
        {
            foreach (var p in branch.EnumerateObject())
                if (p.Name.StartsWith("nts-", StringComparison.Ordinal) && p.Name.Contains("x64"))
                { chosen = p.Value; break; }
        }
        if (chosen is null || !chosen.Value.TryGetProperty("zip", out var zip)) return null;
        return zip.TryGetProperty("path", out var path) ? path.GetString() : null;
    }

    private string? FindCachedPhpZip(string version, string clean)
    {
        try
        {
            if (!Directory.Exists(_paths.DownloadsDir)) return null;
            return Directory.EnumerateFiles(_paths.DownloadsDir, "*.zip")
                .Where(f => Path.GetFileName(f).Contains("php-", StringComparison.OrdinalIgnoreCase))
                .Where(f => f.Contains(version, StringComparison.OrdinalIgnoreCase) ||
                            f.Contains(clean, StringComparison.OrdinalIgnoreCase))
                .Where(f => f.Contains("nts", StringComparison.OrdinalIgnoreCase))
                .Where(f => new FileInfo(f).Length > 1_000_000)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>把 8.4.13 / 8.4.13-1 统一成 8.4。</summary>
    private static string NormalizePhpVersion(string version)
    {
        var match = VersionNumber().Match(version);
        if (!match.Success) return version;
        var parts = match.Value.Split('.');
        return parts.Length >= 2 ? parts[0] + "." + parts[1] : match.Value;
    }

    private static Version ParseVersion(string value) =>
        Version.TryParse(Regex.Replace(value, "[^0-9.]", ""), out var v) ? v : new Version(0, 0);

    [GeneratedRegex("href=\"(\\d+\\.\\d+[^\"/]*)/\"")]
    private static partial Regex VersionLink();

    [GeneratedRegex("href=\"(php_[^\"]+\\.zip)\"")]
    private static partial Regex ZipLink();

    [GeneratedRegex("href=\"(php-[^\"/]*-nts-Win32-vs\\d+-x64\\.zip)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ArchiveZipLink();

    [GeneratedRegex(@"\d+(?:\.\d+){1,3}")]
    private static partial Regex VersionNumber();
}

/// <summary>
/// 应用同线更新后，把旧版本目录里的用户包同步到新版：
/// Python 的 pip 包与 Scripts、Node.js 的全局 npm 包与 CLI 启动脚本、Rust 的 rustup/cargo 缓存；
/// PHP 走 PhpExtensionManager（dll + php.ini 启用项）。
/// 只复制新版缺失的文件，新版自带的官方文件优先，不联网、不改环境变量。
/// </summary>
public static class RuntimePackageMigrator
{
    /// <summary>返回可直接展示的同步摘要；该语言无需同步时返回空串。</summary>
    public static string Migrate(RuntimeInstance oldInstance, RuntimeInstance newInstance,
        PhpExtensionManager phpExtensions, IProgress<InstallProgress>? progress = null)
    {
        var kind = newInstance.Kind;
        if (kind == RuntimeKind.Php)
            return phpExtensions.MigrateTo(oldInstance, newInstance);

        var oldRoot = RuntimeManager.RootOf(oldInstance);
        var newRoot = RuntimeManager.RootOf(newInstance);
        var counter = new Counter();
        var dirs = kind switch
        {
            // embeddable Python 的 pip 包装在 Lib\site-packages，console 脚本在 Scripts
            RuntimeKind.Python => new[] { @"Lib\site-packages", "Scripts" },
            // npm 默认把全局包装在 node 安装目录的 node_modules
            RuntimeKind.NodeJs => new[] { "node_modules" },
            // rustup-init 把 RUSTUP_HOME / CARGO_HOME 都指在当前版本目录里
            RuntimeKind.Rust => new[] { "rustup", "cargo" },
            // VS Code 便携版把设置与插件放在安装目录的 data 里，更新到新版要一起带过去
            RuntimeKind.VsCode => new[] { "data" },
            _ => []
        };
        if (dirs.Length == 0) return "";

        foreach (var dir in dirs)
        {
            var source = Path.Combine(oldRoot, dir);
            if (!Directory.Exists(source)) continue;
            MergeCopy(source, Path.Combine(newRoot, dir), counter, progress);
        }
        // npm 装在全局目录后会在 node 根目录生成 .cmd/.ps1 启动脚本，新版自带的不覆盖
        if (kind == RuntimeKind.NodeJs)
        {
            foreach (var pattern in new[] { "*.cmd", "*.ps1", "*.sh" })
                foreach (var file in Directory.EnumerateFiles(oldRoot, pattern))
                {
                    var target = Path.Combine(newRoot, Path.GetFileName(file));
                    if (File.Exists(target)) continue;
                    File.Copy(file, target, overwrite: false);
                    counter.Count++;
                }
        }

        var summary = counter.Count == 0
            ? "旧版本没有需要同步的包"
            : $"已同步 {counter.Count} 个包文件";
        PanelLog.Info($"{kind} {oldInstance.Version} → {newInstance.Version} package sync: {counter.Count} file(s)");
        return summary;
    }

    private sealed class Counter
    {
        public int Count;
    }

    /// <summary>递归合并目录：目标已存在的同名文件保留新版，避免覆盖官方构建。</summary>
    private static void MergeCopy(string sourceDir, string targetDir, Counter counter,
        IProgress<InstallProgress>? progress)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var target = Path.Combine(targetDir, Path.GetFileName(file));
            if (File.Exists(target)) continue;
            File.Copy(file, target, overwrite: false);
            counter.Count++;
            if (counter.Count % 50 == 0)
                progress?.Report(new InstallProgress
                {
                    Message = $"正在同步已安装的包（{counter.Count} 个文件）…"
                });
        }
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
            MergeCopy(Path.Combine(sourceDir, Path.GetFileName(sub)),
                Path.Combine(targetDir, Path.GetFileName(sub)), counter, progress);
    }
}

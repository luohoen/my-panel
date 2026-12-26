using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.Core.Infrastructure;

/// <summary>
/// 统一的目录布局（安装根目录下按用途分目录）。
/// <code>
/// D:\Program Files\MyPanel\
///   bin\          程序本体（exe / dll / 卸载程序）——由安装程序写入
///   runtime\      下载的软件：runtime\php\8.4.13、runtime\nginx\1.30.6 …
///   www\          网站根目录：每个站点一个子目录
///   data\         数据库与服务的持久化数据（MySQL/PostgreSQL/Redis）
///   extensions\   PHP 扩展下载缓存
///   downloads\    安装包下载缓存
///   logs\         面板与进程日志
///   temp\         解压临时目录
///   nginx\        Nginx 主配置与虚拟主机
/// </code>
/// </summary>
public sealed class PanelPaths
{
    private PanelPaths(string root)
    {
        Root = root;
        AppDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>数据根目录：安装版等于安装目录，绿色版等于用户数据目录。</summary>
    public string Root { get; }

    /// <summary>程序文件目录（安装版为 &lt;安装目录&gt;\bin）。</summary>
    public string AppDir { get; }

    public string ConfigFile => Path.Combine(Root, "panel.json");
    public string CatalogFile => Path.Combine(Root, "runtime-sources.json");
    public string RuntimesDir => Path.Combine(Root, "runtime");
    public string DownloadsDir => Path.Combine(Root, "downloads");
    public string WwwDir => Path.Combine(Root, "www");
    public string ExtensionsDir => Path.Combine(Root, "extensions");
    public string NginxDir => Path.Combine(Root, "nginx");
    public string NginxConfDir => Path.Combine(NginxDir, "conf");
    public string VhostDir => Path.Combine(NginxConfDir, "vhosts");

    /// <summary>每个站点独立的 Nginx 伪静态规则文件目录。</summary>
    public string RewriteDir => Path.Combine(NginxConfDir, "rewrites");
    public string NginxTempDir => Path.Combine(NginxDir, "temp");
    public string LogsDir => Path.Combine(Root, "logs");
    public string DataDir => Path.Combine(Root, "data");
    public string TempDir => Path.Combine(Root, "temp");
    public string WwwSampleDir => Path.Combine(WwwDir, "_default");

    /// <summary>运行环境的根目录（某个类型下所有版本）。</summary>
    public string RuntimeKindDir(RuntimeKind kind) => Path.Combine(RuntimesDir, RuntimeNames.Folder(kind));

    public string NginxMainConf => Path.Combine(NginxConfDir, "nginx.conf");
    public string NginxMimeTypes => Path.Combine(NginxConfDir, "mime.types");
    public string NginxFastCgiParams => Path.Combine(NginxConfDir, "fastcgi_params");
    public string NginxAccessLog => Path.Combine(LogsDir, "nginx-access.log");
    public string NginxErrorLog => Path.Combine(LogsDir, "nginx-error.log");

    public string RuntimeDir(RuntimeKind kind, string version) =>
        Path.Combine(RuntimesDir, RuntimeNames.Folder(kind), Sanitize(version));

    public string ServiceDataDir(ServiceKind kind) =>
        Path.Combine(DataDir, kind.ToString().ToLowerInvariant());

    public string LogFile(string key) => Path.Combine(LogsDir, Sanitize(key) + ".log");

    /// <summary>某个站点的伪静态规则文件（用户可直接用记事本编辑）。</summary>
    public string RewriteFile(string siteId) => Path.Combine(RewriteDir, Sanitize(siteId) + ".conf");

    public static string Sanitize(string value)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_');
        return value.Replace(' ', '_');
    }

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyPanel");

    public static string RootMarkerFile =>
        Path.Combine(AppContext.BaseDirectory, "panel-root.txt");

    /// <summary>安装到 Program Files 时程序目录不可写，标记文件退回用户目录。</summary>
    public static string FallbackRootMarkerFile =>
        Path.Combine(DefaultRoot, "panel-root.txt");

    /// <summary>
    /// 安装版检测：程序位于 &lt;安装目录&gt;\bin 下，且上一级具备 www / runtime / data 等数据目录，
    /// 此时数据根就是安装目录，而不是用户 AppData。
    /// </summary>
    public static string? InstalledRoot()
    {
        try
        {
            var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(Path.GetFileName(appDir), "bin", StringComparison.OrdinalIgnoreCase)) return null;
            var parent = Path.GetDirectoryName(appDir);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return null;
            foreach (var marker in new[] { "runtime", "www", "data" })
                if (Directory.Exists(Path.Combine(parent, marker))) return parent;
            return null;
        }
        catch { return null; }
    }

    public static PanelPaths Discover()
    {
        string root;
        try
        {
            foreach (var markerFile in new[] { RootMarkerFile, FallbackRootMarkerFile })
            {
                if (!File.Exists(markerFile)) continue;
                var value = File.ReadAllText(markerFile).Trim();
                if (value.Length > 0) { root = value; return Complete(root); }
            }
            root = InstalledRoot() ?? DefaultRoot;
        }
        catch { root = DefaultRoot; }
        return Complete(root);

        static PanelPaths Complete(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) value = DefaultRoot;
            return new PanelPaths(Path.GetFullPath(value));
        }
    }

    public static void SetRoot(string root)
    {
        var full = Path.GetFullPath(root);
        var target = TryWriteMarker(RootMarkerFile, full) ? RootMarkerFile : FallbackRootMarkerFile;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, full, Encoding.UTF8);
    }

    private static bool TryWriteMarker(string markerFile, string content)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(markerFile)!);
            var probe = markerFile + ".tmp";
            File.WriteAllText(probe, content, Encoding.UTF8);
            File.Move(probe, markerFile, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            PanelLog.Warn($"Program folder not writable; data-folder marker stored in user profile instead: {ex.Message}");
            return false;
        }
    }

    public void Ensure()
    {
        CleanupStrayCultureDirs();
        foreach (var dir in new[]
                 {
                     Root, AppDir, RuntimesDir, DownloadsDir, WwwDir, ExtensionsDir, NginxDir, NginxConfDir,
                     VhostDir, RewriteDir, NginxTempDir, LogsDir, DataDir, TempDir
                 })
            Directory.CreateDirectory(dir);
        foreach (var sub in new[] { "client_body", "proxy", "fastcgi", "uwsgi", "scgi" })
            Directory.CreateDirectory(Path.Combine(NginxTempDir, sub));
    }

    /// <summary>当前是否运行在「安装目录 = 数据目录」的安装版布局下。</summary>
    public bool IsInstalledLayout
    {
        get
        {
            var installed = InstalledRoot();
            return installed is not null &&
                   string.Equals(Path.GetFullPath(installed), Path.GetFullPath(Root), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 早期版本把 .NET 本地化资源目录（de / fr / zh-Hans …）平铺在安装根目录，新版已收进 bin。
    /// 这里顺手清掉遗留目录，让根目录保持干净整洁的布局。判定很严格：
    /// 目录名形如语言代码，且里面只有 *.resources.dll、没有子目录和别的文件。
    /// </summary>
    public void CleanupStrayCultureDirs()
    {
        if (!IsInstalledLayout) return;
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(Root))
            {
                var name = Path.GetFileName(sub);
                if (LayoutFolders.Contains(name)) continue;  // bin / www / data / temp / logs … 一律不碰
                if (!LooksLikeCultureName(name)) continue;
                try
                {
                    if (Directory.EnumerateDirectories(sub).Any()) continue;
                    var files = Directory.EnumerateFiles(sub).ToList();
                    if (files.Count == 0) continue;  // 空目录可能是用户自己建的，保守起见保留
                    // 只有「全是 *.resources.dll」的目录才认定为旧版本地化残留
                    if (!files.All(f => f.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))) continue;
                    Directory.Delete(sub, recursive: true);
                    PanelLog.Info($"Removed legacy resource folder: {name}");
                }
                catch { /* 占用中则忽略，下次启动再试 */ }
            }
        }
        catch (Exception ex) { PanelLog.Warn("Failed to clean legacy resource folders: " + ex.Message); }
    }

    /// <summary>安装目录下由面板管理的固定目录名，清理逻辑永不触碰。</summary>
    public static readonly HashSet<string> LayoutFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "runtime", "www", "data", "logs", "temp", "downloads", "extensions", "nginx", "tools"
    };

    /// <summary>目录名是否形如语言/区域代码：de、fr、zh-Hans、pt-BR、sr-Latn-RS 等。</summary>
    private static bool LooksLikeCultureName(string name)
    {
        if (name.Length is < 2 or > 12) return false;
        var parts = name.Split('-');
        if (parts.Length is < 1 or > 3) return false;
        foreach (var part in parts)
        {
            if (part.Length is < 2 or > 4) return false;
            foreach (var c in part)
                if (!char.IsAsciiLetter(c)) return false;
        }
        return true;
    }

    /// <summary>
    /// 安装版首次启动：把旧版本写在 %LOCALAPPDATA%\MyPanel 的数据搬到安装目录，
    /// 让「安装目录 = 数据目录」的布局对老用户也无缝。超过 2 GB 时只迁配置，避免卡启动。
    /// </summary>
    public static void MigrateLegacy(PanelPaths paths)
    {
        try
        {
            var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyPanel");
            if (string.Equals(Path.GetFullPath(legacy), paths.Root, StringComparison.OrdinalIgnoreCase)) return;
            var legacyConfig = Path.Combine(legacy, "panel.json");
            if (!File.Exists(legacyConfig) || File.Exists(paths.ConfigFile)) return;

            var big = DirectorySize(legacy, 2L * 1024 * 1024 * 1024) > 2L * 1024 * 1024 * 1024;
            var text = File.ReadAllText(legacyConfig, Encoding.UTF8)
                .Replace(Escape(legacy), Escape(paths.Root), StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(paths.ConfigFile, text, new UTF8Encoding(false));

            if (big)
            {
                PanelLog.Warn("Legacy data folder exceeded 2 GB; only panel.json was migrated. Reinstall or import runtimes in Runtimes.");
                return;
            }
            foreach (var (name, target) in new[]
                     {
                         ("www", paths.WwwDir), ("data", paths.DataDir), ("nginx", paths.NginxDir),
                         ("logs", paths.LogsDir), ("runtimes", paths.RuntimesDir)
                     })
            {
                var source = Path.Combine(legacy, name);
                if (!Directory.Exists(source)) continue;
                try { Fs.CopyDirectory(source, target); }
                catch (Exception ex) { PanelLog.Warn($"Failed to migrate legacy folder {name}: {ex.Message}"); }
            }
            PanelLog.Info($"Migrated legacy data folder {legacy} to {paths.Root}");
        }
        catch (Exception ex) { PanelLog.Warn("Failed to migrate legacy data folder: " + ex.Message); }

        static string Escape(string path) => path.Replace("\\", "\\\\");
    }

    private static long DirectorySize(string dir, long limit)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
                if (total > limit) return total;
            }
        }
        catch { }
        return total;
    }

    /// <summary>把 Windows 路径转成 nginx 配置可识别的形式（正斜杠）。</summary>
    public static string N(string path) => path.Replace('\\', '/');
}

/// <summary>运行环境在 runtime\ 下的目录名。</summary>
public static class RuntimeNames
{
    public static string Folder(RuntimeKind kind) => kind switch
    {
        RuntimeKind.Php => "php",
        RuntimeKind.Python => "python",
        RuntimeKind.NodeJs => "node",
        RuntimeKind.Go => "go",
        RuntimeKind.Java => "java",
        RuntimeKind.Nginx => "nginx",
        RuntimeKind.Redis => "redis",
        RuntimeKind.MySql => "mysql",
        RuntimeKind.PostgreSql => "postgresql",
        RuntimeKind.Dbx => "dbx",
        RuntimeKind.Rust => "rust",
        RuntimeKind.VsCode => "vscode",
        RuntimeKind.Composer => "composer",
        RuntimeKind.Maven => "maven",
        RuntimeKind.Git => "git",
        RuntimeKind.Apache => "apache",
        RuntimeKind.Caddy => "caddy",
        RuntimeKind.Tomcat => "tomcat",
        RuntimeKind.DotNet => "dotnet",
        RuntimeKind.Ruby => "ruby",
        RuntimeKind.MongoDB => "mongodb",
        RuntimeKind.MariaDB => "mariadb",
        RuntimeKind.SqlServer => "sqlserver",
        RuntimeKind.Oracle => "oracle",
        RuntimeKind.Cloudflared => "cloudflared",
        RuntimeKind.Gradle => "gradle",
        RuntimeKind.OpenIdea => "openidea",
        RuntimeKind.OpenCode => "opencode",
        RuntimeKind.WorkBuddy => "workbuddy",
        RuntimeKind.Trae => "trae",
        RuntimeKind.Qoder => "qoder",
        RuntimeKind.Zcode => "zcode",
        RuntimeKind.MiniMaxCode => "minimaxcode",
        RuntimeKind.ClaudeCode => "claudecode",
        RuntimeKind.Codex => "codex",
        RuntimeKind.Cursor => "cursor",
        _ => kind.ToString().ToLowerInvariant()
    };
}

/// <summary>轻量日志：文件 + 内存环形缓冲，供 UI 实时查看。</summary>
public sealed class PanelLog
{
    private static readonly object Gate = new();
    private static readonly LinkedList<string> Buffer = new();
    private const int Capacity = 600;
    private static string? _logDir;
    // 文件被占用无法截断时记录清空时的长度，读取时跳过此前的内容
    private static readonly Dictionary<string, long> ClearedOffsets = new(StringComparer.OrdinalIgnoreCase);

    public static event Action<string>? LineAdded;

    public static void Configure(string logDir)
    {
        _logDir = logDir;
        Directory.CreateDirectory(logDir);
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);
    public static void Error(string message, Exception ex) => Write("ERROR", message + " | " + ex);

    public static void Write(string level, string message)
    {
        // 日志统一写英文：即使调用方传入含中文的动态文本（异常消息等），也先查词典转成英文。
        message = L.En(message);
        var line = $"{DateTime.Now:HH:mm:ss} [{level,-5}] {message}";
        lock (Gate)
        {
            Buffer.AddLast(line);
            while (Buffer.Count > Capacity) Buffer.RemoveFirst();
            try
            {
                if (_logDir is not null)
                    File.AppendAllText(Path.Combine(_logDir, $"panel-{DateTime.Now:yyyyMMdd}.log"),
                        line + Environment.NewLine, Encoding.UTF8);
            }
            catch { /* 日志失败不影响主流程 */ }
        }
        LineAdded?.Invoke(line);
    }

    public static string[] Snapshot()
    {
        lock (Gate) return Buffer.ToArray();
    }

    /// <summary>清空面板内存日志缓冲与当天日志文件。</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Buffer.Clear();
            if (_logDir is null) return;
            var file = Path.Combine(_logDir, $"panel-{DateTime.Now:yyyyMMdd}.log");
            if (!File.Exists(file)) return;
            if (TryTruncate(file)) ClearedOffsets.Remove(file);
            else
            {
                try
                {
                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    ClearedOffsets[file] = fs.Length;
                }
                catch { }
            }
        }
    }

    /// <summary>清空某个日志文件；文件被进程占用时记录偏移量，读取时只显示之后的新内容。</summary>
    public static bool ClearFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                lock (Gate) ClearedOffsets.Remove(filePath);
                return true;
            }
            if (TryTruncate(filePath))
            {
                lock (Gate) ClearedOffsets.Remove(filePath);
                return true;
            }
            long length;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                length = fs.Length;
            lock (Gate) ClearedOffsets[filePath] = length;
            return true;
        }
        catch { return false; }
    }

    private static bool TryTruncate(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.SetLength(0);
            return true;
        }
        catch { return false; }
    }

    /// <summary>子进程 stdout/stderr 输出：写入独立文件并转发一行摘要到面板日志。</summary>
    public static void AppendProcessLog(string filePath, string line)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(filePath, line + Environment.NewLine, Encoding.UTF8);
        }
        catch { /* ignore */ }
    }

    /// <summary>
    /// 读取日志文件末尾的若干行。只从文件尾部按块回读，不再把整个文件读进内存：
    /// nginx 访问日志这类文件可能有几十 MB，日志页每 2 秒刷新一次，整读会明显卡顿。
    /// </summary>
    public static string Tail(string filePath, int maxLines = 300)
    {
        try
        {
            if (!File.Exists(filePath)) return "";
            long skip;
            lock (Gate) ClearedOffsets.TryGetValue(filePath, out skip);
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = fs.Length;
            if (skip < 0 || skip > length) skip = 0;   // 文件被替换或截短过，清除标记失效
            if (skip >= length) return "";             // 清空后还没有新内容

            var want = Math.Max(1, maxLines);
            var available = length - skip;
            long window = Math.Min(available, 64 * 1024);
            byte[] buffer;
            long windowStart;
            int read, newlines;
            while (true)
            {
                // 从 64 KB 起步向文件头部扩大窗口，凑够 maxLines 行（再多一行用于定位整行起点）就停
                windowStart = length - window;
                buffer = new byte[window];
                fs.Seek(windowStart, SeekOrigin.Begin);
                read = 0;
                while (read < buffer.Length)
                {
                    var n = fs.Read(buffer, read, buffer.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                newlines = 0;
                for (var i = 0; i < read; i++) if (buffer[i] == (byte)'\n') newlines++;
                if (newlines > want || windowStart <= skip || window >= available) break;
                window = Math.Min(available, window * 4);
            }

            var start = 0;
            if (windowStart > skip)
            {
                // 窗口不是从可见起点开始：第一条多半是半行，从下一个换行之后算起
                var firstLf = Array.IndexOf(buffer, (byte)'\n', 0, read);
                start = firstLf < 0 ? read : firstLf + 1;
            }
            // 清除偏移落在行中间时，从下一整行开始显示（与旧版行为一致）
            var visible = (int)Math.Clamp(skip - windowStart, 0, read);
            if (visible > 0 && visible < read && buffer[visible - 1] != (byte)'\n' && buffer[visible - 1] != (byte)'\r')
            {
                var next = Array.IndexOf(buffer, (byte)'\n', visible, read - visible);
                visible = next < 0 ? read : next + 1;
            }
            if (visible > start) start = visible;

            var all = Encoding.UTF8.GetString(buffer, start, read - start)
                .TrimStart('\uFEFF').Replace("\r\n", "\n").TrimEnd('\n');
            if (all.Length == 0) return "";
            var lines = all.Split('\n');
            return string.Join(Environment.NewLine, lines.Skip(Math.Max(0, lines.Length - want)));
        }
        catch (Exception ex) { return $"Failed to read log: {ex.Message}"; }
    }
}

/// <summary>panel.json 的原子读写。</summary>
public sealed class ConfigStore
{
    private readonly object _gate = new();
    private readonly string _file;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public ConfigStore(PanelPaths paths) => _file = paths.ConfigFile;

    public PanelConfig Load()
    {
        lock (_gate)
        {
            PanelConfig? cfg = null;
            try
            {
                if (File.Exists(_file))
                    cfg = JsonSerializer.Deserialize<PanelConfig>(File.ReadAllText(_file, Encoding.UTF8), Options);
            }
            catch (Exception ex)
            {
                PanelLog.Error("Failed to parse config file; loaded defaults", ex);
                try { File.Copy(_file, _file + ".bad." + DateTime.Now.Ticks, true); } catch { }
            }
            cfg ??= new PanelConfig();
            cfg.EnsureDefaults();
            return cfg;
        }
    }

    public void Save(PanelConfig cfg)
    {
        lock (_gate)
        {
            var dir = Path.GetDirectoryName(_file)!;
            Directory.CreateDirectory(dir);
            var tmp = _file + ".tmp";
            // 不带 BOM：panel.json 是给用户直接编辑/外部工具读取的，BOM 会让不少 JSON 解析器报错
            File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, Options), new UTF8Encoding(false));
            File.Move(tmp, _file, true);
        }
    }

    public string Export(PanelConfig cfg) => JsonSerializer.Serialize(cfg, Options);
}

public static class CommandLine
{
    /// <summary>按 Windows 规则拆分命令行，返回第一个元素作为可执行文件，其余为参数。</summary>
    public static (string Exe, string Args) Split(string command)
    {
        var parts = Tokenize(command);
        if (parts.Count == 0) return ("", "");
        var exe = parts[0];
        var args = string.Join(" ", parts.Skip(1).Select(QuoteIfNeeded));
        return (exe, args);
    }

    public static List<string> Tokenize(string command)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;
        foreach (var c in command.Trim())
        {
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (sb.Length > 0) { result.Add(sb.ToString()); sb.Clear(); }
            }
            else sb.Append(c);
        }
        if (sb.Length > 0) result.Add(sb.ToString());
        return result;
    }

    private static string QuoteIfNeeded(string s) =>
        s.Contains(' ') && !s.StartsWith('"') ? "\"" + s + "\"" : s;

    public static string Expand(string template, string exe, int port, string root, string entry) =>
        template.Replace("{exe}", "\"" + exe + "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("{port}", port.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{root}", "\"" + root + "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("{entry}", entry, StringComparison.OrdinalIgnoreCase);
}

public static class Fs
{
    public static async Task<string> Sha256Async(string file, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(file);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static void ExtractZip(string archive, string destination)
    {
        Directory.CreateDirectory(destination);
        ZipFile.ExtractToDirectory(archive, destination, overwriteFiles: true);
    }

    /// <summary>
    /// rustup-init 按 exe 文件名决定行为：只有叫 rustup-init.exe 才进入安装流程，
    /// 带版本号的名字（rustup-init-1.100.1.exe）会被当成 rustc 等 proxy 而报
    /// "unknown proxy name"。把缓存文件复制成标准名字放到临时目录再用。
    /// </summary>
    public static string EnsureRustupInitName(string cached, string tempDir)
    {
        const string standard = "rustup-init.exe";
        if (string.Equals(Path.GetFileName(cached), standard, StringComparison.OrdinalIgnoreCase))
            return cached;
        var dir = Path.Combine(tempDir, "rustup-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, standard);
        File.Copy(cached, target, overwrite: true);
        return target;
    }

    /// <summary>
    /// 解压 7z：Windows 10/11 自带 bsdtar（libarchive，支持 7z），无需第三方库。
    /// RubyInstaller 的便携包就是 7z，直接解压即可用，不用跑安装器、不写注册表。
    /// </summary>
    public static async Task Extract7zAsync(string archive, string destination, CancellationToken ct = default)
    {
        Directory.CreateDirectory(destination);
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "tar.exe")
        };
        var tar = candidates.FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("找不到系统自带的 tar.exe，无法解压 7z（需要 Windows 10 及以上）。");
        var psi = new ProcessStartInfo(tar)
        {
            ArgumentList = { "-xf", archive, "-C", destination },
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("启动系统 tar.exe 失败。");
        var error = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"解压 7z 失败：{error.Trim()}");
    }

    public static async Task ExtractTarGzAsync(string archive, string destination, CancellationToken ct = default)
    {
        Directory.CreateDirectory(destination);
        var tar = archive + ".tar";
        await using (var input = File.OpenRead(archive))
        await using (var gzip = new GZipStream(input, CompressionMode.Decompress))
        await using (var output = File.Create(tar))
            await gzip.CopyToAsync(output, ct).ConfigureAwait(false);
        await TarFile.ExtractToDirectoryAsync(tar, destination, overwriteFiles: true, ct).ConfigureAwait(false);
        try { File.Delete(tar); } catch { }
    }

    /// <summary>
    /// 把解压结果摊平到目标目录：压缩包如果带一层根目录就去掉它，如果本身就是扁平的（如 PHP 的
    /// php-8.x-nts-Win32-*.zip、Python 的 embed 包）则直接整体搬过去。两种情况都必须真正复制，
    /// 不能像早期实现那样「原样返回解压目录」，否则目标目录是空的，安装会报「压缩包中未找到 xxx.exe」。
    /// </summary>
    public static string Flatten(string extractDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        if (string.Equals(Path.GetFullPath(extractDir), Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase))
            return targetDir;

        var entries = Directory.GetFileSystemEntries(extractDir);
        var source = entries.Length == 1 && Directory.Exists(entries[0]) ? entries[0] : extractDir;
        foreach (var item in Directory.GetFileSystemEntries(source))
        {
            var dest = Path.Combine(targetDir, Path.GetFileName(item));
            if (Directory.Exists(item)) CopyDirectory(item, dest);
            else File.Copy(item, dest, true);
        }
        return targetDir;
    }

    public static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(dest, Path.GetFileName(dir)));
    }

    /// <summary>在目录内按文件名查找可执行文件，最多向下 3 层。</summary>
    public static string? FindExecutable(string root, string fileName)
    {
        var direct = Path.Combine(root, fileName);
        if (File.Exists(direct)) return direct;
        try
        {
            return Directory.EnumerateFiles(root, fileName, SearchOption.AllDirectories)
                .FirstOrDefault(f => f.Count(c => c == Path.DirectorySeparatorChar) -
                                     root.Count(c => c == Path.DirectorySeparatorChar) <= 4);
        }
        catch { return null; }
    }

    public static string RunAndCapture(string exe, string args, int timeoutMs = 5000)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return "";
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            return p.WaitForExit(timeoutMs) ? output.Trim() : output.Trim();
        }
        catch (Exception ex) { return ex.Message; }
    }
}

public static class PortProbe
{
    public static async Task<bool> IsOpenAsync(int port, int timeoutMs = 180, CancellationToken ct = default)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await client.ConnectAsync("127.0.0.1", port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch { return false; }
    }

    public static bool IsFree(int port) => !IsOpenAsync(port, 120).GetAwaiter().GetResult();
}

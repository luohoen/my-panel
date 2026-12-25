using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.Core.Engine;

/// <summary>卸载结果：目录删除是否成功、给界面看的提示文案。</summary>
public readonly record struct UninstallResult(bool Ok, string Message);

public sealed class InstallProgress
{
    public string Message { get; init; } = "";
    public double Percent { get; init; }

    /// <summary>已下载字节数（仅下载阶段有值）。</summary>
    public long Received { get; init; }

    /// <summary>总字节数，-1 表示服务器没给。</summary>
    public long Total { get; init; } = -1;

    /// <summary>瞬时速度（字节/秒），0 表示未知。</summary>
    public double BytesPerSecond { get; init; }
}

public sealed partial class RuntimeManager
{
    private readonly PanelPaths _paths;
    private readonly PanelConfig _cfg;
    private readonly Action _save;

    // 下载中心会并发安装多个版本，PanelConfig.Runtimes 是普通 List<T>，登记必须串行化，
    // 否则两个线程同时 Add / RemoveAll 会丢实例（表现为「第二个版本装完却没登记」）
    private readonly object _instanceGate = new();

    /// <summary>按数字段比较版本，不能按字符串排序（否则 3.9 会排在 3.15 前面、8 会排在 21 前面）。</summary>
    private static readonly IComparer<string> VersionComparer =
        Comparer<string>.Create(static (a, b) => RuntimeVersionRules.Compare(a, b));

    public event Action? Changed;

    public RuntimeManager(PanelPaths paths, PanelConfig cfg, Action save)
    {
        _paths = paths;
        _cfg = cfg;
        _save = save;
    }

    public IReadOnlyList<RuntimeInstance> Installed => _cfg.Runtimes;

    public RuntimeInstance? Resolve(RuntimeKind kind, string? version = null)
    {
        version ??= _cfg.ActiveVersion(kind);
        var candidates = _cfg.Runtimes.Where(r => r.Kind == kind && File.Exists(r.ExecutablePath)).ToList();
        if (!string.IsNullOrWhiteSpace(version))
        {
            var exact = candidates.FirstOrDefault(r => r.Version.Equals(version, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
        }
        return candidates.OrderByDescending(r => r.Version, VersionComparer).FirstOrDefault();
    }

    public string? ResolveExecutable(RuntimeKind kind, string? version = null) => Resolve(kind, version)?.ExecutablePath;

    /// <summary>运行时安装根目录（把 .../bin 回退一层）。</summary>
    public static string RootOf(RuntimeInstance instance)
    {
        var dir = instance.InstallPath;
        if (string.Equals(Path.GetFileName(dir), "bin", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent)) return parent;
        }
        return dir;
    }

    public static string? FindSibling(RuntimeInstance instance, string fileName)
    {
        var root = RootOf(instance);
        var direct = Path.Combine(root, fileName);
        if (File.Exists(direct)) return direct;
        return Fs.FindExecutable(root, fileName);
    }

    /// <summary>设为默认版本：找到对应实例后统一走 PATH 切换流程。</summary>
    public PathUpdateResult SetActive(RuntimeKind kind, string version)
    {
        var instance = _cfg.Runtimes.FirstOrDefault(r =>
            r.Kind == kind && r.Version.Equals(version, StringComparison.OrdinalIgnoreCase));
        if (instance is null)
        {
            lock (_instanceGate)
            {
                _cfg.SetActiveVersion(kind, version);
                _save();
            }
            Changed?.Invoke();
            return new PathUpdateResult(true, true, null);
        }
        return SetDefaultVersion(instance);
    }

    /// <summary>该版本是否是当前默认版本（也就是写进用户 / 系统 PATH 的版本）。</summary>
    public bool IsPathVersion(RuntimeInstance instance) =>
        string.Equals(_cfg.PathVersion(instance.Kind), instance.Version, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 设为默认版本：把同一应用其它版本的目录从用户 PATH 与系统 PATH 中一次性清掉，
    /// 再把本版本目录写进去；所有语言运行时（以及数据库 / 中间件）走同一套逻辑。
    /// </summary>
    public PathUpdateResult SetDefaultVersion(RuntimeInstance instance, IReadOnlyList<string>? extraRemoves = null)
    {
        var newDir = Path.GetDirectoryName(instance.ExecutablePath);
        if (string.IsNullOrWhiteSpace(newDir))
            return new PathUpdateResult(false, false, "可执行文件目录无效");

        // 注册表写入（可能等管理员授权）放在配置锁外，避免阻塞其它并发安装
        var result = ApplyPathFor(instance, newDir, extraRemoves);
        lock (_instanceGate)
        {
            _cfg.SetActiveVersion(instance.Kind, instance.Version);
            _cfg.SetPathVersion(instance.Kind, instance.Version);
            _save();
        }
        // JAVA_HOME / CATALINA_HOME 是全局单值：默认版本切换时同步指向新目录，
        // Maven / Tomcat 等依赖它的工具命令行始终可用；不再要求必须先装过 Maven 才写。
        if (instance.Kind == RuntimeKind.Java) SyncJavaHome(instance);
        if (instance.Kind == RuntimeKind.Tomcat) SyncTomcatHome(instance);
        // PHP 默认版本没有 php.ini 时补一份并启用常用扩展：官方 zip 不带 php.ini，
        // 不补的话命令行 php 没有任何扩展，Composer / 连数据库都会失败。导入的本机目录不动。
        if (instance.Kind == RuntimeKind.Php && !instance.Imported)
        {
            try { Scaffold.EnsurePhpIni(RootOf(instance)); }
            catch (Exception ex) { PanelLog.Warn($"Failed to prepare php.ini: {ex.Message}"); }
        }
        Changed?.Invoke();
        PanelLog.Info($"Default version: {instance.DisplayName} -> {newDir} ({PathResultEn(result)})");
        return result;
    }

    /// <summary>把 JAVA_HOME 指向该 JDK 根目录（同时更新注册表与当前进程环境）。</summary>
    private static void SyncJavaHome(RuntimeInstance instance)
    {
        if (instance.Kind != RuntimeKind.Java) return;
        var javaHome = RootOf(instance);
        if (UserEnvironmentPath.SetVariable("JAVA_HOME", javaHome))
            PanelLog.Info($"Set JAVA_HOME = {javaHome}");
        else
            PanelLog.Warn($"Failed to write JAVA_HOME; Maven / Tomcat may need manual setup. JDK folder: {javaHome}");
    }

    /// <summary>
    /// Tomcat 的 startup.bat / catalina.bat 在任意目录下运行时都依赖 CATALINA_HOME，
    /// 不设置的话新开的终端里直接敲 startup.bat 会报「CATALINA_HOME is not defined correctly」。
    /// </summary>
    private static void SyncTomcatHome(RuntimeInstance instance)
    {
        if (instance.Kind != RuntimeKind.Tomcat) return;
        var home = RootOf(instance);
        if (UserEnvironmentPath.SetVariable("CATALINA_HOME", home))
            PanelLog.Info($"Set CATALINA_HOME = {home}");
        else
            PanelLog.Warn($"Failed to write CATALINA_HOME; Tomcat startup.bat may need manual setup. Folder: {home}");
    }

    /// <summary>
    /// 单个实例需要写进 PATH 的附加目录（除可执行文件所在目录外）：
    /// Python 的 pip / 控制台脚本装在 Scripts 目录；Go 的 go install 产物在 %USERPROFILE%\go\bin；
    /// .NET 的 dotnet tool install -g 产物在 %USERPROFILE%\.dotnet\tools；
    /// Composer 的 composer global require 产物在 %APPDATA%\Composer\vendor\bin。
    /// 不写进 PATH 的话，新终端里找不到这些命令。
    /// </summary>
    public static IReadOnlyList<string> ExtraPathDirsOf(RuntimeInstance instance, string runtimeDir)
    {
        var dirs = new List<string>();
        switch (instance.Kind)
        {
            case RuntimeKind.Python:
                dirs.Add(Path.Combine(runtimeDir, "Scripts"));
                break;
            case RuntimeKind.Go:
                dirs.Add(Path.Combine(UserProfileDir(), "go", "bin"));
                break;
            case RuntimeKind.DotNet:
                dirs.Add(Path.Combine(UserProfileDir(), ".dotnet", "tools"));
                break;
            case RuntimeKind.Composer:
                dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Composer", "vendor", "bin"));
                break;
            case RuntimeKind.Rust:
                // 直接运行工具链里的 cargo（不设 CARGO_HOME）时，cargo install 的产物在用户目录 .cargo\bin
                dirs.Add(Path.Combine(UserProfileDir(), ".cargo", "bin"));
                break;
        }
        return dirs;
    }

    private static string UserProfileDir()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(profile)
            ? Environment.GetEnvironmentVariable("USERPROFILE") ?? ""
            : profile;
    }

    /// <summary>只做 PATH 替换，不改配置：供并发安装时先登记、锁外再写注册表。</summary>
    private PathUpdateResult ApplyPathFor(RuntimeInstance instance, string newDir,
        IReadOnlyList<string>? extraRemoves = null)
    {
        var adds = new List<string> { newDir };
        adds.AddRange(ExtraPathDirsOf(instance, RootOf(instance)));
        var removes = PathDirsOf(instance.Kind)
            .Concat(extraRemoves ?? Array.Empty<string>())
            .Where(d => !string.IsNullOrWhiteSpace(d) &&
                        !adds.Any(a => UserEnvironmentPath.SameEntry(d, a)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return UserEnvironmentPath.ReplaceManyDirs(removes, adds);
    }

    /// <summary>
    /// 把该应用所有版本的目录从用户与系统 PATH 中移除，并清除默认版本记录。
    /// 只清 PATH 记录，不改 ActiveVersions：站点/服务仍应继续使用原来的默认版本，
    /// 不能因为「移出环境变量」就悄悄换成另一个版本。
    /// </summary>
    public PathUpdateResult ClearPathVersion(RuntimeKind kind, IReadOnlyList<string>? extraRemoves = null)
    {
        var dirs = PathDirsOf(kind)
            .Concat(extraRemoves ?? Array.Empty<string>())
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var result = UserEnvironmentPath.ReplaceMany(dirs, null);
        lock (_instanceGate)
        {
            _cfg.SetPathVersion(kind, null);
            _save();
        }
        if (kind is RuntimeKind.Java or RuntimeKind.Tomcat)
        {
            // 只清面板自己写进去的 JAVA_HOME / CATALINA_HOME；用户原本指向别处的值不要误删
            var name = kind == RuntimeKind.Java ? "JAVA_HOME" : "CATALINA_HOME";
            var current = UserEnvironmentPath.GetVariable(name);
            if (!string.IsNullOrWhiteSpace(current) &&
                current.Trim().Trim('"').StartsWith(_paths.RuntimesDir, StringComparison.OrdinalIgnoreCase))
                UserEnvironmentPath.RemoveVariable(name);
        }
        Changed?.Invoke();
        return result;
    }

    /// <summary>
    /// 收集该应用可能写进 PATH 的所有目录：每个已安装版本的 exe 目录与安装根目录，
    /// 加上面板运行时目录下该类型的所有版本目录及其常见 bin 子目录。
    /// 切换默认版本时一次性全部移除，保证 PATH 里始终只留默认版本。
    /// </summary>
    private IReadOnlyList<string> PathDirsOf(RuntimeKind kind)
    {
        lock (_instanceGate)
        {
            var dirs = new List<string>();
            foreach (var r in _cfg.Runtimes.Where(r => r.Kind == kind))
            {
                var exeDir = Path.GetDirectoryName(r.ExecutablePath);
                if (!string.IsNullOrWhiteSpace(exeDir)) dirs.Add(exeDir);
                if (!string.IsNullOrWhiteSpace(r.InstallPath)) dirs.Add(r.InstallPath);
                dirs.AddRange(ExtraPathDirsOf(r, RootOf(r)));
            }
            try
            {
                var kindDir = _paths.RuntimeKindDir(kind);
                if (Directory.Exists(kindDir))
                    foreach (var versionDir in Directory.EnumerateDirectories(kindDir))
                    {
                        dirs.Add(versionDir);
                        foreach (var sub in new[] { "bin", "Scripts", Path.Combine("cargo", "bin") })
                        {
                            var candidate = Path.Combine(versionDir, sub);
                            if (Directory.Exists(candidate)) dirs.Add(candidate);
                        }
                        // rustup 布局：rustup\toolchains\<版本>\bin
                        var toolchains = Path.Combine(versionDir, "rustup", "toolchains");
                        if (Directory.Exists(toolchains))
                            foreach (var chain in Directory.EnumerateDirectories(toolchains))
                            {
                                var chainBin = Path.Combine(chain, "bin");
                                if (Directory.Exists(chainBin)) dirs.Add(chainBin);
                            }
                    }
            }
            catch (Exception ex) { PanelLog.Warn($"Failed to scan {kind} runtime folder: {ex.Message}"); }

            return dirs.Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    /// <summary>
    /// 单个实例可能写进 PATH 的目录。必须在从配置和磁盘删除它「之前」收集：
    /// 删完再靠 PathDirsOf 扫描配置和目录就已经找不到它，PATH 会留下指向已删除目录的死链。
    /// </summary>
    public static IReadOnlyList<string> OwnedPathDirsOf(RuntimeInstance instance, string runtimeDir)
    {
        var dirs = new List<string>();
        var exeDir = Path.GetDirectoryName(instance.ExecutablePath);
        if (!string.IsNullOrWhiteSpace(exeDir)) dirs.Add(exeDir);
        if (!string.IsNullOrWhiteSpace(instance.InstallPath)) dirs.Add(instance.InstallPath);

        var root = runtimeDir;
        dirs.Add(root);
        dirs.AddRange(ExtraPathDirsOf(instance, root));
        foreach (var sub in new[] { "bin", Path.Combine("cargo", "bin") })
            dirs.Add(Path.Combine(root, sub));
        var toolchains = Path.Combine(root, "rustup", "toolchains");
        if (Directory.Exists(toolchains))
        {
            try
            {
                foreach (var chain in Directory.EnumerateDirectories(toolchains))
                    dirs.Add(Path.Combine(chain, "bin"));
            }
            catch { /* 目录扫描失败不影响已收集到的路径 */ }
        }
        return dirs.Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// 卸载删除：从配置移除、删除面板安装的运行时目录、清理用户与系统 PATH；
    /// 如果删的是默认版本，自动把剩余的最新版本设为默认并同步更新系统环境变量。
    /// </summary>
    public UninstallResult Remove(RuntimeInstance instance, bool removeShortcut = true)
    {
        var kind = instance.Kind;
        // 编辑器 / Agent 工具卸载时连同桌面快捷方式一起删除（含安装器自己创建的）；
        // 更新时新版已接管快捷方式，删旧版本要跳过这一步，否则会把指向同一 exe 的快捷方式删掉。
        if (removeShortcut && RuntimeCatalog.Get(kind).CreateDesktopShortcut)
        {
            try { DesktopShortcuts.Remove(instance); }
            catch (Exception ex) { PanelLog.Warn($"Failed to remove desktop shortcut for {instance.DisplayName}: {ex.Message}"); }
        }
        // 同步清理 Windows「卸载或更改程序」里的条目；更新删旧版本时 removeShortcut=false，
        // 不清理注册表（新旧版本共用同一个卸载条目）。
        var cleanedUninstallEntries = 0;
        if (removeShortcut && !instance.Imported)
        {
            try
            {
                var entries = WindowsUninstallEntries.ByIds(instance.UninstallKeys)
                    .Concat(WindowsUninstallEntries.FindMatching(instance.InstallPath, instance.ExecutablePath));
                cleanedUninstallEntries = WindowsUninstallEntries.Cleanup(entries);
            }
            catch (Exception ex)
            {
                PanelLog.Warn($"Failed to clean Windows uninstall entry for {instance.DisplayName}: {ex.Message}");
            }
        }
        // 关键：先记下这个版本写进过 PATH 的所有目录，再做删除
        var installInPanel = instance.InstallPath.StartsWith(
            _paths.RuntimesDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        // 软件内自更新后版本号会变、目录名还是旧的安装目录，删除必须以真实 InstallPath 为准
        var panelDir = installInPanel ? instance.InstallPath : _paths.RuntimeDir(kind, instance.Version);
        var ownedDirs = OwnedPathDirsOf(instance, panelDir);
        bool wasDefault;
        lock (_instanceGate)
        {
            wasDefault = IsPathVersion(instance) ||
                string.Equals(_cfg.ActiveVersion(kind), instance.Version, StringComparison.OrdinalIgnoreCase);
            if (!_cfg.Runtimes.Remove(instance))
                return new UninstallResult(false, "该版本已不在已安装列表中");
        }

        string? deleteError = null;
        if (!instance.Imported && installInPanel)
        {
            // 安全约束：只允许删除面板数据目录内的运行时
            if (panelDir.StartsWith(_paths.RuntimesDir, StringComparison.OrdinalIgnoreCase) && Directory.Exists(panelDir))
            {
                // 刚停掉的进程 / 杀毒扫描可能短暂占用文件，重试几次再判定失败
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        Directory.Delete(panelDir, recursive: true);
                        deleteError = null;
                        break;
                    }
                    catch (Exception ex)
                    {
                        deleteError = ex.Message;
                        PanelLog.Warn($"Failed to delete runtime folder (attempt {attempt}/3): {ex.Message}");
                        if (attempt < 3) Thread.Sleep(300);
                    }
                }
            }
        }

        if (wasDefault)
        {
            var next = _cfg.Runtimes.Where(r => r.Kind == kind)
                .OrderByDescending(r => r.Version, VersionComparer).FirstOrDefault();
            if (next is not null) SetDefaultVersion(next, ownedDirs);
            else
            {
                ClearPathVersion(kind, ownedDirs);
                lock (_instanceGate)
                {
                    _cfg.ClearActiveVersion(kind);
                    _save();
                }
            }
        }
        else
        {
            // 非默认版本也可能被手工写进过 PATH，一并清掉它自己的目录
            UserEnvironmentPath.ReplaceMany(ownedDirs, null);
        }

        _save();
        Changed?.Invoke();
        var externalKept = !installInPanel && Directory.Exists(instance.InstallPath);
        var message = instance.Imported
            ? $"已从面板移除 {instance.DisplayName}（本机目录保留）"
            : deleteError is not null
                ? $"已卸载 {instance.DisplayName}，但目录删除失败（可能被进程占用）：{deleteError}"
                : externalKept
                    ? $"已卸载 {instance.DisplayName}（程序目录保留在 {instance.InstallPath}）"
                    : $"已卸载并删除 {instance.DisplayName} 的程序目录";
        if (cleanedUninstallEntries > 0) message += "，并已清理系统卸载列表";
        return new UninstallResult(deleteError is null, message);
    }

    /// <summary>导入本机已有的安装目录。</summary>
    public RuntimeInstance Import(RuntimeKind kind, string version, string folder)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
        var descriptor = RuntimeCatalog.Get(kind);
        var exeName = Path.GetFileName(descriptor.Executable.Replace('/', '\\'));
        var exe = Path.Combine(folder, descriptor.Executable.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(exe))
            exe = Fs.FindExecutable(folder, exeName)
                  ?? FindDesktopExecutable([folder], descriptor, exeName)
                  ?? throw new FileNotFoundException($"目录中未找到 {exeName}", folder);

        var root = RootPathFor(folder, exe);
        var instance = new RuntimeInstance
        {
            Kind = kind,
            Version = string.IsNullOrWhiteSpace(version) ? DetectVersion(exe, descriptor) : version,
            InstallPath = root,
            ExecutablePath = exe,
            Imported = true
        };
        lock (_instanceGate)
        {
            _cfg.Runtimes.RemoveAll(r => r.Kind == kind && r.InstallPath.Equals(root, StringComparison.OrdinalIgnoreCase));
            _cfg.Runtimes.Add(instance);
            _save();
        }
        // 导入的版本默认就是「当前要用的版本」：同步写进 PATH 并更新 JAVA_HOME，
        // 否则站点/服务用的是它，命令行却仍然找不到。
        SetDefaultVersion(instance);
        Changed?.Invoke();
        if (descriptor.CreateDesktopShortcut)
        {
            try { DesktopShortcuts.Create(instance); }
            catch (Exception ex) { PanelLog.Warn($"Failed to create desktop shortcut for {instance.DisplayName}: {ex.Message}"); }
        }
        PanelLog.Info($"Imported runtime: {instance.DisplayName} <- {exe}");
        return instance;
    }

    private static string RootPathFor(string folder, string exe)
    {
        var dir = Path.GetDirectoryName(exe) ?? folder;
        if (string.Equals(Path.GetFileName(dir), "bin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(dir), "cmd", StringComparison.OrdinalIgnoreCase)) // MinGit 的 git.exe 在 cmd 下
            return Path.GetDirectoryName(dir) ?? dir;
        return folder;
    }

    public async Task<RuntimeInstance> InstallAsync(
        RuntimeKind kind,
        string version,
        string? customUrl,
        IProgress<InstallProgress> progress,
        CancellationToken ct = default)
    {
        var descriptor = RuntimeCatalog.Get(kind);
        _paths.Ensure();
        version = version.Trim();
        if (version.Length == 0) throw new ArgumentException("版本号不能为空", nameof(version));

        // Composer / Maven / Gradle / Tomcat 只是包管理器或容器，必须先有 PHP / Java 才能运行。
        // 提前拦住，避免装完发现命令行用不了还要用户自己去配。
        if (kind is RuntimeKind.Composer or RuntimeKind.Maven or RuntimeKind.Tomcat or RuntimeKind.Gradle)
        {
            var required = kind == RuntimeKind.Composer ? RuntimeKind.Php : RuntimeKind.Java;
            if (Resolve(required)?.ExecutablePath is not { } requiredExe || !File.Exists(requiredExe))
                throw new InvalidOperationException(
                    $"安装 {descriptor.Name} 前需要先在面板安装 {KindText.Runtime(required)}。" +
                    "装好后回来安装即可，命令行会自动接好，不用手动设置环境变量。");
        }

        var source = await RuntimeCatalog.ResolveAsync(kind, version, customUrl, ct).ConfigureAwait(false);
        progress.Report(new InstallProgress { Message = $"解析下载地址：{source.Url}", Percent = 0 });

        var archivePath = Path.Combine(_paths.DownloadsDir, PanelPaths.Sanitize(source.FileName));
        await DownloadFileAsync(source.Url, archivePath, progress, ct).ConfigureAwait(false);
        return await InstallFromArchiveAsync(kind, version, archivePath, source.Archive, source.Sha256, progress, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 受控更新：只允许在同一条兼容线（主.次版本）内升到更高的补丁版本。
    /// 安装新版本后，如果旧版本是默认版本，会把新版本接替为默认并同步 PATH。
    /// 注意：站点迁移与旧版本删除由 PanelEngine.UpdateRuntimeReplacingOldAsync 统一编排，
    /// 本方法只负责「安装新版 + 切默认」，不要单独从 UI 调用，否则旧版本会残留。
    /// </summary>
    public async Task<RuntimeInstance> UpdateAsync(
        RuntimeInstance current,
        string targetVersion,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (current is null) throw new ArgumentNullException(nameof(current));
        if (string.IsNullOrWhiteSpace(targetVersion))
            throw new ArgumentException("目标版本不能为空", nameof(targetVersion));

        var descriptor = RuntimeCatalog.Get(current.Kind);
        targetVersion = targetVersion.Trim();

        // 兼容性是硬约束：运行时跨大版本一律拒绝，由界面引导用户手动安装新版本；
        // 工具软件（编辑器 / Agent 工具）不绑定站点兼容性，允许在本程序内直接升到更新的版本。
        var isTool = descriptor.Category == RuntimeCategory.Tool;
        if (!isTool && !RuntimeVersionRules.IsCompatible(current.Version, targetVersion))
            throw new InvalidOperationException(
                $"{descriptor.Name} 只能在 {RuntimeVersionRules.CompatibilityLine(current.Version)} 版本线内更新，"
                + $"不能从 {current.Version} 跨到 {targetVersion}；如需更换大版本，请手动安装新版本。");
        if (RuntimeVersionRules.Compare(targetVersion, current.Version) <= 0)
            throw new InvalidOperationException(L.T("{0} 不比当前版本 {1} 新，无需更新。", targetVersion, current.Version));

        var wasDefault = IsPathVersion(current) ||
                         string.Equals(_cfg.ActiveVersion(current.Kind), current.Version,
                             StringComparison.OrdinalIgnoreCase);

        progress?.Report(new InstallProgress
        {
            Message = $"正在更新 {descriptor.Name} {current.Version} → {targetVersion}…",
            Percent = 0
        });

        var installed = await InstallAsync(current.Kind, targetVersion, null,
            progress ?? new Progress<InstallProgress>(), ct).ConfigureAwait(false);

        if (wasDefault && !descriptor.DesktopApp)
        {
            // 把 PATH 里的旧版本目录替换成新版本，新开的终端立即生效
            var result = SetDefaultVersion(installed);
            progress?.Report(new InstallProgress
            {
                Message = $"已将默认版本切换为 {targetVersion} · {result.Summary}",
                Percent = 100
            });
        }
        else
        {
            progress?.Report(new InstallProgress
            {
                Message = $"{descriptor.Name} {targetVersion} 已安装",
                Percent = 100
            });
        }

        PanelLog.Info($"Updating runtime: {descriptor.Name} {current.Version} -> {targetVersion}");
        return installed;
    }

    /// <summary>
    /// 检查已安装运行时的可用更新：按应用类型拉取官方版本列表，失败时退回上次缓存。
    /// 只返回同兼容线内更高的补丁版本，跨大版本不会出现在结果里。
    /// 本机导入的版本不参与：面板不接管它的安装目录，更新语义不明确。
    /// </summary>
    public async Task<IReadOnlyList<RuntimeUpdateInfo>> CheckUpdatesAsync(
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var instances = Installed.Where(r => !r.Imported).ToList();
        var versions = new Dictionary<RuntimeKind, IReadOnlyList<string>>();

        foreach (var kind in instances.Select(r => r.Kind).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var descriptor = RuntimeCatalog.Get(kind);
            progress?.Report($"正在检查 {descriptor.Name} 的版本线（{descriptor.VersionChannel}）…");

            // 只把真正从官方索引拿到的列表写进缓存；在线获取失败时沿用上次缓存，
            // 不能把过时的内置备用列表当成在线结果覆盖缓存（否则会把「可更新」冲掉）。
            var online = await RuntimeCatalog.TryFetchVersionsAsync(kind, ct).ConfigureAwait(false);
            IReadOnlyList<string> list;
            if (online is { Count: > 0 })
            {
                list = online;
                lock (_instanceGate)
                {
                    _cfg.SetCachedVersions(kind, list);
                    _save();
                }
            }
            else
            {
                list = _cfg.CachedVersions(kind) ?? [];
                PanelLog.Warn($"{descriptor.Name} update check failed; using local cache");
            }
            versions[kind] = list;
        }

        return RuntimeUpdatePlanner.Plan(instances,
            kind => versions.TryGetValue(kind, out var list) ? list : []);
    }

    /// <summary>
    /// 只检查某一个已安装版本的更新（「总览 → 应用详情」用）：只拉取该应用的官方版本列表，
    /// 失败时退回上次缓存，返回同一兼容线内的最高补丁版本。点哪个应用的详情就只更新哪个，
    /// 不会牵连其它已安装版本；本机导入的版本不参与面板更新。
    /// </summary>
    public async Task<RuntimeUpdateInfo> CheckUpdateAsync(
        RuntimeInstance instance,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (instance is null) throw new ArgumentNullException(nameof(instance));

        var descriptor = RuntimeCatalog.Get(instance.Kind);
        var line = RuntimeVersionRules.CompatibilityLine(instance.Version);
        if (instance.Imported)
            return new RuntimeUpdateInfo(instance.Kind, instance.Version, null, line);

        progress?.Report($"正在检查 {descriptor.Name} 的官方版本列表…");
        // 只缓存真正从官方索引拿到的列表；在线失败就沿用上次缓存，绝不拿内置备用列表覆盖。
        var online = await RuntimeCatalog.TryFetchVersionsAsync(instance.Kind, ct).ConfigureAwait(false);
        IReadOnlyList<string> list;
        if (online is { Count: > 0 })
        {
            list = online;
            lock (_instanceGate)
            {
                _cfg.SetCachedVersions(instance.Kind, list);
                _save();
            }
        }
        else
        {
            list = _cfg.CachedVersions(instance.Kind) ?? [];
            PanelLog.Warn($"{descriptor.Name} update check failed; using local cache");
        }
        var latest = descriptor.Category == RuntimeCategory.Tool
            ? RuntimeVersionRules.LatestNewer(instance.Version, list)
            : RuntimeVersionRules.LatestCompatible(instance.Version, list);
        return new RuntimeUpdateInfo(instance.Kind, instance.Version, latest, line);
    }

    /// <summary>
    /// 不联网，直接用上次保存的版本列表算出「哪些版本有更新」。
    /// 总览页与应用详情刚打开时用它，避免每次打开都请求官方站点。
    /// </summary>
    public IReadOnlyList<RuntimeUpdateInfo> PlanUpdatesFromCache() =>
        RuntimeUpdatePlanner.Plan(Installed.Where(r => !r.Imported),
            kind => _cfg.CachedVersions(kind) ?? []);

    /// <summary>
    /// 用已经下好的压缩包完成校验、解压与登记。下载中心（并发 / 断点续传）与
    /// <see cref="InstallAsync"/> 共用这一段，避免两套安装逻辑走偏。
    /// </summary>
    public async Task<RuntimeInstance> InstallFromArchiveAsync(
        RuntimeKind kind,
        string version,
        string archivePath,
        ArchiveKind archive,
        string? sha256,
        IProgress<InstallProgress> progress,
        CancellationToken ct = default)
    {
        var descriptor = RuntimeCatalog.Get(kind);
        _paths.Ensure();
        version = version.Trim();
        if (version.Length == 0) throw new ArgumentException("版本号不能为空", nameof(version));

        if (!string.IsNullOrWhiteSpace(sha256))
        {
            progress.Report(new InstallProgress { Message = "校验 SHA256…", Percent = 92 });
            var actual = await Fs.Sha256Async(archivePath, ct).ConfigureAwait(false);
            if (!actual.Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA256 校验失败：期望 {sha256}，实际 {actual}");
        }

        // rustup-init 靠 exe 文件名判断自己的角色：必须叫 rustup-init.exe 才是安装器，
        // 带版本后缀（rustup-init-1.100.1.exe）会被当成 rustc 之类的 proxy 而报
        // 「unknown proxy name」。安装前复制成标准名字再执行。
        if (kind == RuntimeKind.Rust && archive == ArchiveKind.Exe)
            archivePath = Fs.EnsureRustupInitName(archivePath, _paths.TempDir);

        var viaRustup = kind == RuntimeKind.Rust && archive == ArchiveKind.Exe;
        var viaSqlServer = kind == RuntimeKind.SqlServer && archive == ArchiveKind.Exe;
        var viaOracle = kind == RuntimeKind.Oracle;
        var viaInstaller = descriptor.InstallerExe && archive == ArchiveKind.Exe;
        // 官方只发单个免安装 exe 的工具（Cloudflare Tunnel / Codex）：直接复制进版本目录
        var viaSingleExe = archive == ArchiveKind.Exe && !descriptor.InstallerExe &&
                           !viaRustup && !viaSqlServer && !viaOracle;
        progress.Report(new InstallProgress
        {
            Message = viaRustup ? $"准备安装 Rust {version} 工具链…"
                : viaSqlServer ? "正在准备 SQL Server 安装介质…"
                : viaOracle ? "正在解压 Oracle 安装包…"
                : viaInstaller ? $"正在启动 {descriptor.Name} 安装程序…"
                : viaSingleExe ? $"正在准备 {descriptor.Name} 客户端…"
                : "解压中…",
            Percent = viaRustup || viaSqlServer || viaOracle || viaInstaller ? -1 : 94
        });
        var tempExtract = Path.Combine(_paths.TempDir, $"{kind}-{PanelPaths.Sanitize(version)}-{Guid.NewGuid():N}");
        // 先完整解压到临时暂存目录、校验可执行文件存在，再整体替换目标目录：
        // 覆盖安装同一版本时，即使旧版本目录里有正在运行的进程，也不会把原目录改到一半。
        var staging = Path.Combine(_paths.TempDir, $"{kind}-{PanelPaths.Sanitize(version)}-stage-{Guid.NewGuid():N}");
        var targetDir = _paths.RuntimeDir(kind, version);
        // 安装前采集控制面板卸载列表，安装后差分即可精准知道本次写入了哪些 Uninstall 键
        var uninstallBefore = WindowsUninstallEntries.Snapshot();
        string? externalRoot = null;
        try
        {
            string exe;
            if (viaRustup)
            {
                progress.Report(new InstallProgress
                    { Message = $"正在安装 Rust {version} 工具链（首次可能需要几分钟）…", Percent = -1 });
                exe = await InstallRustToolchainAsync(archivePath, version, targetDir, ct)
                    .ConfigureAwait(false);
            }
            else if (viaSqlServer)
            {
                exe = await InstallSqlServerAsync(version, archivePath, targetDir, tempExtract, progress, ct)
                    .ConfigureAwait(false);
            }
            else if (viaOracle)
            {
                exe = await InstallOracleAsync(version, archivePath, targetDir, tempExtract, progress, ct)
                    .ConfigureAwait(false);
            }
            else if (viaInstaller)
            {
                exe = await InstallDesktopInstallerAsync(descriptor, archivePath, targetDir, progress, ct)
                    .ConfigureAwait(false);
                // 安装器尊重 /DIR 时装进面板目录；否则装到安装器默认目录（如 %LOCALAPPDATA%\Programs）。
                // 无论落在哪里都是面板下载并安装的，仍由面板接管更新，因此 Imported 保持 false。
                if (!exe.StartsWith(targetDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    externalRoot = RootPathFor(Path.GetDirectoryName(exe) ?? targetDir, exe);
            }
            else if (viaSingleExe)
            {
                // 官方只发单个免安装 exe，直接放进版本目录即可
                Directory.CreateDirectory(targetDir);
                var exeName = Path.GetFileName(descriptor.Executable.Replace('/', '\\'));
                var dest = Path.Combine(targetDir, exeName);
                if (File.Exists(archivePath)) File.Copy(archivePath, dest, overwrite: true);
                if (!File.Exists(dest)) throw new FileNotFoundException($"{exeName} 未下载成功", dest);
                exe = dest;
            }
            else if (archive == ArchiveKind.Phar)
            {
                // Composer 官方只发 phar：落盘后生成一个调用面板默认 PHP 的 bat，
                // PATH 指向本目录，命令行里 composer 直接可用
                Directory.CreateDirectory(targetDir);
                File.Copy(archivePath, Path.Combine(targetDir, "composer.phar"), overwrite: true);
                File.WriteAllText(Path.Combine(targetDir, "composer.bat"),
                    "@echo off\r\nphp \"%~dp0composer.phar\" %*\r\n", new UTF8Encoding(false));
                exe = Path.Combine(targetDir, "composer.bat");
            }
            else
            {
                switch (archive)
                {
                    case ArchiveKind.Zip:
                        Fs.ExtractZip(archivePath, tempExtract);
                        break;
                    case ArchiveKind.TarGz:
                        await Fs.ExtractTarGzAsync(archivePath, tempExtract, ct).ConfigureAwait(false);
                        break;
                    case ArchiveKind.SevenZip:
                        await Fs.Extract7zAsync(archivePath, tempExtract, ct).ConfigureAwait(false);
                        break;
                    default:
                        throw new NotSupportedException("暂不支持 .exe 安装包，请使用「导入本地目录」安装已解压的版本。");
                }

                // Python 的官方 NuGet 包（.nupkg 本质是 zip）把全部文件放在 tools 子目录下，
                // 其它压缩包则可能带一层根目录或本身就是扁平的，统一交给 Flatten 摊平到安装根目录
                var extractSource = tempExtract;
                if (kind == RuntimeKind.Python)
                {
                    var tools = Path.Combine(tempExtract, "tools");
                    if (Directory.Exists(tools) && File.Exists(Path.Combine(tools, "python.exe")))
                        extractSource = tools;
                }
                Fs.Flatten(extractSource, staging);
                var exeName = Path.GetFileName(descriptor.Executable.Replace('/', '\\'));
                var stagedExe = Path.Combine(staging, descriptor.Executable.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(stagedExe) && kind == RuntimeKind.MariaDB)
                {
                    foreach (var alt in new[] { @"bin\mariadbd.exe", @"bin\mysqld.exe" })
                    {
                        var candidate = Path.Combine(staging, alt.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(candidate)) { stagedExe = candidate; break; }
                    }
                }
                if (!File.Exists(stagedExe))
                    stagedExe = Fs.FindExecutable(staging, exeName)
                                ?? throw new FileNotFoundException($"压缩包中未找到 {exeName}", targetDir);
                SwapInstallDirectory(staging, targetDir);
                exe = Path.Combine(targetDir, Path.GetRelativePath(staging, stagedExe));
            }

            if (kind == RuntimeKind.Python)
            {
                progress.Report(new InstallProgress { Message = "配置 pip 与虚拟环境…", Percent = 96 });
                await PreparePythonAsync(targetDir, exe, progress, ct).ConfigureAwait(false);
            }
            if (kind == RuntimeKind.Php)
            {
                // 官方 PHP zip 只有 php.ini-production / php.ini-development，没有 php.ini：
                // 不生成一份并启用常用扩展的话，命令行 php 什么扩展都没有，Composer 和连数据库都会失败
                try
                {
                    Scaffold.EnsurePhpIni(targetDir);
                    PanelLog.Info($"Prepared php.ini with default extensions: {targetDir}");
                }
                catch (Exception ex) { PanelLog.Warn($"Failed to prepare php.ini: {ex.Message}"); }
            }
            if ((kind == RuntimeKind.Maven || kind == RuntimeKind.Gradle) && Resolve(RuntimeKind.Java) is { } javaInstance)
            {
                // mvn.cmd / gradle.bat 需要 JAVA_HOME；装 Maven / Gradle 时自动指向面板当前默认 JDK
                var javaHome = RootOf(javaInstance);
                if (UserEnvironmentPath.SetVariable("JAVA_HOME", javaHome))
                    PanelLog.Info($"Set JAVA_HOME = {javaHome}");
                else
                    PanelLog.Warn($"Failed to write JAVA_HOME; mvn may need manual setup. JDK folder: {javaHome}");
            }
            if (kind == RuntimeKind.Nginx) EnsureNginxRuntimeFiles(targetDir);
            if (kind == RuntimeKind.Apache) EnsureApacheRuntimeFiles(targetDir);
            if (descriptor.DesktopApp)
            {
                var dataDir = ToolLauncher.DataDir(_paths, kind);
                Directory.CreateDirectory(dataDir);
                // VS Code 便携模式只认安装目录内的 data 文件夹（不走环境变量）
                if (externalRoot is null && string.IsNullOrWhiteSpace(descriptor.ToolDataEnv))
                    Directory.CreateDirectory(Path.Combine(targetDir, "data"));
                progress.Report(new InstallProgress
                    { Message = $"已准备数据目录：{dataDir}", Percent = 98 });
            }

            var uninstallKeys = WindowsUninstallEntries
                .Diff(uninstallBefore, WindowsUninstallEntries.Snapshot())
                .Select(x => x.Id).ToList();
            if (uninstallKeys.Count > 0)
                PanelLog.Info($"Recorded {uninstallKeys.Count} Windows uninstall key(s) for {descriptor.Name} {version}");
            var instance = new RuntimeInstance
            {
                Kind = kind,
                Version = version,
                InstallPath = externalRoot ?? targetDir,
                ExecutablePath = exe,
                UninstallKeys = uninstallKeys,
                Imported = false
            };

            // 登记串行化：并发装多个版本时，两个线程同时改 List<T> 会互相覆盖
            bool needPathWrite;
            lock (_instanceGate)
            {
                var hadOtherVersions = _cfg.Runtimes.Any(r => r.Kind == kind &&
                    !r.Version.Equals(version, StringComparison.OrdinalIgnoreCase));
                _cfg.Runtimes.RemoveAll(r => r.Kind == kind &&
                    r.Version.Equals(version, StringComparison.OrdinalIgnoreCase));
                _cfg.Runtimes.Add(instance);
                needPathWrite = false;

                if (descriptor.DesktopApp)
                {
                    // 桌面工具不写 PATH，只记录默认版本方便「打开」按钮定位
                    _cfg.SetActiveVersion(kind, version);
                }
                else if (!hadOtherVersions || _cfg.PathVersion(kind) is null ||
                         !_cfg.Runtimes.Any(r => r.Kind == kind &&
                             r.Version.Equals(_cfg.PathVersion(kind), StringComparison.OrdinalIgnoreCase)))
                {
                    // 第一个装好的版本（或原默认版本已被卸载）自动成为默认版本
                    _cfg.SetActiveVersion(kind, version);
                    _cfg.SetPathVersion(kind, version);
                    needPathWrite = true;
                }
                // 已有默认版本时，ActiveVersions / PathVersions 保持不变
                _save();
            }
            Changed?.Invoke();

            // 注册表写入放到锁外（可能等待管理员授权），避免卡住其它并发安装
            if (needPathWrite)
            {
                var newDir = Path.GetDirectoryName(instance.ExecutablePath);
                if (!string.IsNullOrWhiteSpace(newDir))
                {
                    try
                    {
                        var result = ApplyPathFor(instance, newDir);
                        PanelLog.Info($"First install: wrote PATH automatically for {instance.DisplayName} ({PathResultEn(result)})");
                    }
                    catch (Exception ex) { PanelLog.Warn($"Failed to write environment variables automatically: {ex.Message}"); }
                }
                if (instance.Kind == RuntimeKind.Java) SyncJavaHome(instance);
                if (instance.Kind == RuntimeKind.Tomcat) SyncTomcatHome(instance);
            }

            // 编辑器 / Agent 工具安装完成后创建桌面快捷方式；失败只记警告，不影响安装结果
            if (descriptor.CreateDesktopShortcut)
            {
                try { DesktopShortcuts.Create(instance); }
                catch (Exception ex) { PanelLog.Warn($"Failed to create desktop shortcut for {instance.DisplayName}: {ex.Message}"); }
            }

            progress.Report(new InstallProgress { Message = $"{descriptor.Name} {version} 安装完成", Percent = 100 });
            PanelLog.Info($"Installed runtime: {instance.DisplayName} -> {exe}");
            return instance;
        }
        finally
        {
            try { if (Directory.Exists(tempExtract)) Directory.Delete(tempExtract, true); } catch { }
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        }
    }

    /// <summary>
    /// 用已经完整解压好的暂存目录替换正式安装目录。
    /// 旧目录存在时先改名备份再换入新目录，换入失败会把备份改回来；
    /// 旧目录里有正在运行的进程导致无法改名时直接报错，绝不半覆盖破坏原安装。
    /// </summary>
    private void SwapInstallDirectory(string staging, string targetDir)
    {
        if (!Directory.Exists(targetDir))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetDir)!);
            Directory.Move(staging, targetDir);
            return;
        }
        var backup = Path.Combine(_paths.TempDir,
            "old-" + Path.GetFileName(targetDir) + "-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.Move(targetDir, backup);
        }
        catch (Exception ex)
        {
            throw new IOException(
                $"版本目录正在被使用，无法覆盖安装：{targetDir}。请先停止正在使用该版本的服务 / 站点后重试。", ex);
        }
        try
        {
            Directory.Move(staging, targetDir);
        }
        catch
        {
            try { if (!Directory.Exists(targetDir)) Directory.Move(backup, targetDir); } catch { }
            throw;
        }
        try { Directory.Delete(backup, true); }
        catch (Exception ex) { PanelLog.Warn($"Failed to remove old runtime backup {backup}: {ex.Message}"); }
    }

    /// <summary>
    /// 下载到 <paramref name="file"/>，支持断点续传：数据先写进 <c>.part</c>，
    /// 暂停 / 断流后下次从已有长度继续（服务器返回 206 时）。取消时由调用方清理 .part。
    /// </summary>
    public static async Task DownloadFileAsync(string url, string file, IProgress<InstallProgress> progress,
        CancellationToken ct)
    {
        const int attempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await DownloadOnceAsync(url, file, progress, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < attempts && !ct.IsCancellationRequested &&
                                       ex is HttpRequestException or IOException or TaskCanceledException)
            {
                progress.Report(new InstallProgress
                {
                    Message = $"下载中断（{ex.Message}），{attempt * 2} 秒后继续…",
                    Percent = 3
                });
                PanelLog.Warn($"Download retry {attempt}/{attempts}: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct).ConfigureAwait(false);
            }
        }
    }

    private static string Mb(long bytes) => $"{bytes / 1048576.0:F1} MB";

    private static async Task DownloadOnceAsync(string url, string file, IProgress<InstallProgress> progress,
        CancellationToken ct)
    {
        var part = file + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var existing = File.Exists(part) ? new FileInfo(part).Length : 0;

        using var http = RuntimeCatalog.CreateClient();
        // 不用总的超时（大文件/慢网会被误杀），改由「连接/空闲」超时判断断流
        http.Timeout = Timeout.InfiniteTimeSpan;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);

        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(TimeSpan.FromSeconds(60));
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("连接超时（60 秒未收到响应）");
        }

        using (response)
        {
            var resumed = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
            if (!resumed) existing = 0;
            response.EnsureSuccessStatusCode();

            var remaining = response.Content.Headers.ContentLength ?? -1;
            var total = remaining >= 0 ? remaining + existing : -1;

            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var output = new FileStream(part, resumed ? FileMode.Append : FileMode.Create,
                FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            long readTotal = 0;
            var lastReport = DateTime.UtcNow;
            var speedWatch = System.Diagnostics.Stopwatch.StartNew();
            long speedBytes = 0;
            var speed = 0d;

            while (true)
            {
                int read;
                using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    idleCts.CancelAfter(TimeSpan.FromSeconds(90));
                    try
                    {
                        read = await input.ReadAsync(buffer, idleCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new IOException($"下载中断（90 秒无数据，已收到 {Mb(readTotal)}）");
                    }
                }
                if (read == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                readTotal += read;
                speedBytes += read;

                var now = DateTime.UtcNow;
                if (now - lastReport < TimeSpan.FromMilliseconds(180)) continue;
                lastReport = now;
                if (speedWatch.Elapsed.TotalSeconds >= 0.6)
                {
                    speed = speedBytes / speedWatch.Elapsed.TotalSeconds;
                    speedWatch.Restart();
                    speedBytes = 0;
                }

                var done = existing + readTotal;
                progress.Report(new InstallProgress
                {
                    Message = total > 0 ? $"下载中 {Mb(done)} / {Mb(total)}" : $"下载中 {Mb(done)}",
                    Percent = total > 0 ? 2 + done * 88.0 / total : -1,
                    Received = done,
                    Total = total,
                    BytesPerSecond = speed
                });
            }

            // 连接被中转代理提前截断时会得到不完整的文件，这里按 Content-Length 兜底校验
            if (remaining > 0 && readTotal != remaining)
                throw new IOException($"下载不完整：{readTotal}/{remaining} 字节");
        }

        File.Move(part, file, overwrite: true);
    }

    /// <summary>
    /// 安装后的 Python 工具链准备：让 pip、pip 命令与 venv 立即可用。
    /// 官方 NuGet 包自带完整标准库 + pip 模块 + ensurepip 内置 wheel（含 venv），全程离线：
    /// 用内置 wheel 生成 Scripts\pip.exe 即可，不再依赖联网下载 get-pip.py（国内网络经常超时）。
    /// 自定义 zip 若是官方 embeddable 包（没有 ensurepip），再退回下载 get-pip.py 引导。
    /// </summary>
    private static async Task PreparePythonAsync(string dir, string pythonExe,
        IProgress<InstallProgress> progress, CancellationToken ct)
    {
        try
        {
            EnsurePthImportsSite(dir);
            var scripts = Path.Combine(dir, "Scripts");
            Directory.CreateDirectory(scripts);
            var bundled = FindBundledPipWheel(dir);
            if (bundled is not null)
            {
                // 官方完整版：pip 模块已经就位，只差命令行入口；离线重装内置 wheel 生成 pip.exe
                if (!File.Exists(Path.Combine(scripts, "pip.exe")))
                {
                    var result = Fs.RunAndCapture(pythonExe,
                        $"-m pip install --no-index --no-deps --force-reinstall --no-warn-script-location \"{bundled}\"",
                        120000);
                    PanelLog.Info("pip launcher result: " + (result.Length > 300 ? result[..300] : result));
                }
            }
            else
            {
                // 兜底：官方 embeddable 包不含 pip，联网下载 get-pip.py 引导（超时放宽并重试）
                await BootstrapEmbeddablePipAsync(dir, pythonExe, progress, ct).ConfigureAwait(false);
            }

            var check = Fs.RunAndCapture(pythonExe, "-m pip --version", 20000);
            var pipOk = check.Contains("pip ", StringComparison.OrdinalIgnoreCase) &&
                        !check.Contains("No module named", StringComparison.OrdinalIgnoreCase);
            progress.Report(new InstallProgress
            {
                Message = pipOk ? "pip 与 venv 已就绪" : "pip 未能就绪（python 本体仍可使用）",
                Percent = 98
            });
            PanelLog.Info(pipOk
                ? $"Python toolchain ready: {check.Split('\n')[0].Trim()}"
                : "Python pip not ready after install; python itself still works");
        }
        catch (Exception ex) { PanelLog.Warn($"Python toolchain setup failed (Python still works): {ex.Message}"); }
    }

    /// <summary>官方 NuGet 包把 pip 的 wheel 放在 Lib\ensurepip\_bundled，离线生成 pip.exe 用。</summary>
    private static string? FindBundledPipWheel(string dir)
    {
        try
        {
            var bundled = Path.Combine(dir, "Lib", "ensurepip", "_bundled");
            if (!Directory.Exists(bundled)) return null;
            return Directory.EnumerateFiles(bundled, "pip-*.whl").OrderByDescending(f => f).FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>
    /// embeddable 包的 python*._pth 默认把 import site 注释掉（<c>#import site</c>），
    /// Python 因此找不到 Lib\site-packages。早期用 Contains("import site") 判断会把注释行
    /// 当成已启用而漏掉，这里按整行匹配：已注释就取消注释，完全没有就追加。
    /// </summary>
    private static void EnsurePthImportsSite(string dir)
    {
        foreach (var pth in Directory.EnumerateFiles(dir, "python*._pth"))
        {
            var text = File.ReadAllText(pth, Encoding.UTF8);
            if (Regex.IsMatch(text, @"(?im)^\s*import\s+site\s*$")) continue;
            var uncommented = Regex.Replace(text, @"(?mi)^\s*#\s*import\s+site\s*$", "import site");
            if (string.Equals(uncommented, text, StringComparison.Ordinal))
                File.WriteAllText(pth, text.TrimEnd() + Environment.NewLine + "import site" + Environment.NewLine,
                    new UTF8Encoding(false));
            else
                File.WriteAllText(pth, uncommented, new UTF8Encoding(false));
        }
    }

    private static async Task BootstrapEmbeddablePipAsync(string dir, string pythonExe,
        IProgress<InstallProgress> progress, CancellationToken ct)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                using var http = RuntimeCatalog.CreateClient();
                http.Timeout = TimeSpan.FromMinutes(8);
                var getPip = Path.Combine(dir, "get-pip.py");
                var script = await http.GetStringAsync("https://bootstrap.pypa.io/get-pip.py", ct).ConfigureAwait(false);
                await File.WriteAllTextAsync(getPip, script, Encoding.UTF8, ct).ConfigureAwait(false);
                var result = Fs.RunAndCapture(pythonExe, $"\"{getPip}\" --no-warn-script-location", 180000);
                PanelLog.Info("pip bootstrap result: " + (result.Length > 300 ? result[..300] : result));
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                last = ex;
                PanelLog.Warn($"pip bootstrap attempt {attempt}/2 failed: {ex.Message}");
                if (attempt < 2) await Task.Delay(2000, ct).ConfigureAwait(false);
            }
        }
        PanelLog.Warn($"pip bootstrap failed (Python still works): {last?.Message}");
        progress.Report(new InstallProgress { Message = "pip 未能就绪（python 本体仍可使用）", Percent = 98 });
    }

    /// <summary>
    /// 本机有没有可用的 MSVC 链接器（Visual Studio C++ 工具集 + Windows SDK 导入库）。
    /// Rust 的 MSVC 目标必须靠 link.exe 才能产出 exe；没有的话安装时改用自带链接器的 GNU 目标。
    /// </summary>
    private static bool HasMsvcLinker()
    {
        try
        {
            var kits = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Windows Kits", "10", "Lib");
            var hasSdkLibs = Directory.Exists(kits) && Directory.EnumerateDirectories(kits)
                .Any(d => File.Exists(Path.Combine(d, "um", "x64", "kernel32.lib")));
            if (!hasSdkLibs) return false;

            var vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft Visual Studio", "Installer", "vswhere.exe");
            if (!File.Exists(vswhere)) return false;
            var output = Fs.RunAndCapture(vswhere,
                "-latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath",
                8000);
            foreach (var raw in output.Split('\n'))
            {
                var root = raw.Trim();
                if (root.Length == 0 || !Directory.Exists(root)) continue;
                var msvc = Path.Combine(root, "VC", "Tools", "MSVC");
                if (Directory.Exists(msvc) && Directory.EnumerateDirectories(msvc)
                        .Any(v => File.Exists(Path.Combine(v, "bin", "Hostx64", "x64", "link.exe"))))
                    return true;
            }
        }
        catch { /* 探测失败按没有处理，改用自带链接器的 GNU 目标 */ }
        return false;
    }

    /// <summary>
    /// SQL Server：官方只提供 Windows 安装器（SSEI 引导器 / setup.exe），没有便携 zip。
    /// 这里把 Express 安装介质下载并解包，按面板目录生成 ConfigurationFile.ini，静默安装成独立命名实例，
    /// 安装与启停会请求一次管理员权限；账号密码写入 sa 登录。
    /// </summary>
    private async Task<string> InstallSqlServerAsync(string version, string bootstrapper, string targetDir,
        string tempExtract, IProgress<InstallProgress> progress, CancellationToken ct)
    {
        var def = _cfg.Service(ServiceKind.SqlServer);
        if (string.IsNullOrWhiteSpace(def.UserName)) def.UserName = "sa";
        if (string.IsNullOrWhiteSpace(def.Password))
        {
            def.Password = "MyPanel@123456";
            _save();
        }
        var instanceName = SqlServerInstanceName(version);
        var mediaDir = Path.Combine(tempExtract, "media");
        var extractDir = Path.Combine(tempExtract, "setup");
        Directory.CreateDirectory(mediaDir);
        Directory.CreateDirectory(extractDir);

        progress.Report(new InstallProgress
            { Message = "正在下载 SQL Server Express 安装介质（首次可能需要几分钟）…", Percent = -1 });
        var (okDownload, downloadOut) = await RunInstallProcessAsync(bootstrapper,
            $"/Action=Download /MediaPath=\"{mediaDir}\" /MediaType=Core /Quiet /Language=en-US",
            tempExtract, _paths.LogFile("sqlserver-install-download"), 900000, ct).ConfigureAwait(false);
        if (!okDownload)
            throw new InvalidOperationException("SQL Server 安装介质下载失败：" + Trim(downloadOut));

        var coreExe = Fs.FindExecutable(mediaDir, "SQLEXPR_x64_ENU.exe");
        if (coreExe is null)
            throw new FileNotFoundException("SQL Server 安装介质中未找到 SQLEXPR_x64_ENU.exe");
        var (okExtract, extractOut) = await RunInstallProcessAsync(coreExe, $"/Q /X:{extractDir}",
            Path.GetDirectoryName(coreExe) ?? tempExtract, _paths.LogFile("sqlserver-install-extract"), 900000, ct)
            .ConfigureAwait(false);
        if (!okExtract)
            throw new InvalidOperationException("SQL Server 安装介质解包失败：" + Trim(extractOut));
        var setupExe = Fs.FindExecutable(extractDir, "setup.exe")
                       ?? throw new FileNotFoundException("SQL Server 安装介质中未找到 setup.exe");

        var dataDir = _paths.ServiceDataDir(ServiceKind.SqlServer);
        Directory.CreateDirectory(dataDir);
        var iniPath = Path.Combine(tempExtract, "mypanel-sqlserver.ini");
        var password = def.Password.Replace("\"", "\"\"");
        var ini = $"""
[OPTIONS]
ACTION="Install"
ENU="True"
QUIET="True"
QUIETSIMPLE="False"
IACCEPTSQLSERVERLICENSETERMS="True"
UpdateEnabled="False"
USEMICROSOFTUPDATE="False"
SUPPRESSPRIVACYSTATEMENTNOTICE="True"
SUPPRESSPAIDEDITIONNOTICE="True"
FEATURES="SQLENGINE"
INSTANCENAME="{instanceName}"
INSTANCEID="{instanceName}"
INSTALLSHAREDDIR="{PanelPaths.N(Path.Combine(targetDir, "Shared"))}"
INSTALLSHAREDWOWDIR="{PanelPaths.N(Path.Combine(targetDir, "SharedWow"))}"
INSTANCEDIR="{PanelPaths.N(Path.Combine(targetDir, "Instance"))}"
SQLUSERDBDIR="{PanelPaths.N(Path.Combine(dataDir, "Data"))}"
SQLUSERDBLOGDIR="{PanelPaths.N(Path.Combine(dataDir, "Log"))}"
SQLTEMPDBDIR="{PanelPaths.N(Path.Combine(dataDir, "TempDB"))}"
SQLSVCACCOUNT="NT Service\MSSQL${instanceName}"
SQLSVCSTARTUPTYPE="Manual"
SQLSYSADMINACCOUNTS="BUILTIN\Administrators"
ADDCURRENTUSERASSQLADMIN="True"
SECURITYMODE="SQL"
SAPWD="{password}"
TCPENABLED="1"
NPENABLED="0"
BROWSERSVCSTARTUPTYPE="Disabled"
SQLCOLLATION="SQL_Latin1_General_CP1_CI_AS"
""";
        await File.WriteAllTextAsync(iniPath, ini, new UTF8Encoding(false), ct).ConfigureAwait(false);

        progress.Report(new InstallProgress
            { Message = $"正在安装 SQL Server {version}（会请求管理员权限）…", Percent = -1 });
        var cmd = $"\"{setupExe}\" /ConfigurationFile=\"{iniPath}\" /Q";
        var (okSetup, _, setupOut) = await ElevatedRunner.RunAsync(cmd, Path.GetDirectoryName(setupExe) ?? tempExtract,
            1800000, ct).ConfigureAwait(false);
        if (!okSetup)
            throw new InvalidOperationException("SQL Server 安装失败：" + Trim(setupOut) +
                "（若在权限提示里点了取消，请重新安装并允许管理员权限）");

        var exe = Fs.FindExecutable(targetDir, "sqlservr.exe")
                  ?? Fs.FindExecutable(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                      "Microsoft SQL Server"), "sqlservr.exe");
        if (exe is null || !File.Exists(exe))
            throw new FileNotFoundException("SQL Server 安装完成但未找到 sqlservr.exe");
        progress.Report(new InstallProgress { Message = $"SQL Server {version} 安装完成", Percent = 98 });
        return exe;
    }

    /// <summary>SQL Server 命名实例名：固定前缀 MYPANEL + 版本里的字母数字（如 2025 → MYPANEL2025）。</summary>
    public static string SqlServerInstanceName(string version) =>
        "MYPANEL" + new string(version.Where(char.IsLetterOrDigit).ToArray());

    /// <summary>
    /// Oracle：官方介质是约 1.3 GB 的安装包 zip，解压后 setup.exe 支持响应文件静默安装。
    /// 把 INSTALLDIR 指到面板数据卷，密码与监听端口取自服务配置，安装过程需要管理员权限。
    /// </summary>
    private async Task<string> InstallOracleAsync(string version, string archive, string targetDir,
        string tempExtract, IProgress<InstallProgress> progress, CancellationToken ct)
    {
        var def = _cfg.Service(ServiceKind.Oracle);
        if (string.IsNullOrWhiteSpace(def.UserName)) def.UserName = "system";
        if (string.IsNullOrWhiteSpace(def.Password))
        {
            def.Password = "MyPanel@123456";
            _save();
        }
        progress.Report(new InstallProgress
            { Message = "正在解压 Oracle 安装包（约 1.3 GB，需要几分钟）…", Percent = -1 });
        Fs.ExtractZip(archive, tempExtract);
        var setupExe = Fs.FindExecutable(tempExtract, "setup.exe")
                       ?? throw new FileNotFoundException("Oracle 安装包中未找到 setup.exe");
        var setupDir = Path.GetDirectoryName(setupExe) ?? tempExtract;
        var rspName = "mypanel-oracle.rsp";
        var rsp = new StringBuilder()
            .AppendLine($"INSTALLDIR={targetDir}")
            .AppendLine($"PASSWORD={def.Password}")
            .AppendLine($"LISTENER_PORT={def.Port}")
            .AppendLine("CHAR_SET=AL32UTF8")
            .AppendLine("DB_DOMAIN=")
            .AppendLine("SOFTWARE_ONLY=FALSE")
            .AppendLine("MODIFY_DIRECTORY_PERMISSIONS=TRUE")
            .ToString();
        await File.WriteAllTextAsync(Path.Combine(setupDir, rspName), rsp, new UTF8Encoding(false), ct)
            .ConfigureAwait(false);

        progress.Report(new InstallProgress
            { Message = $"正在安装 Oracle {version}（会请求管理员权限，耗时较长）…", Percent = -1 });
        var cmd = $"\"{setupExe}\" /s /v\"RSP_FILE={rspName}\" /v\"/L*v mypanel-oracle.log\" /v\"/qn\"";
        var (ok, _, output) = await ElevatedRunner.RunAsync(cmd, setupDir, 1800000, ct).ConfigureAwait(false);
        // Oracle 的静默安装可能先返回再在后台继续，这里轮询等 sqlplus.exe 就绪；
        // 安装器已经明确失败时只再确认一次，不空等 30 分钟。
        var deadline = Environment.TickCount64 + 1800000;
        string? exe = Fs.FindExecutable(targetDir, "sqlplus.exe");
        while ((exe is null || !File.Exists(exe)) && ok && Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(5000, ct).ConfigureAwait(false);
            exe = Fs.FindExecutable(targetDir, "sqlplus.exe");
        }
        if (exe is null || !File.Exists(exe))
            throw new InvalidOperationException("Oracle 安装失败：" + Trim(output) +
                "（若在权限提示里点了取消，请重新安装并允许管理员权限）");
        progress.Report(new InstallProgress { Message = $"Oracle {version} 安装完成", Percent = 98 });
        return exe;
    }

    private static string Trim(string text) => text.Length > 800 ? text[..800] : text;

    private static async Task<(bool Ok, string Output)> RunInstallProcessAsync(
        string exe, string args, string workDir, string logFile, int timeoutMs, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动进程");
            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            var errTask = p.StandardError.ReadToEndAsync(ct);
            var wait = p.WaitForExitAsync(ct);
            var done = await Task.WhenAny(wait, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
            if (done != wait)
            {
                try { p.Kill(true); } catch { }
                return (false, "安装步骤超时");
            }
            var output = (await outTask.ConfigureAwait(false) + "\n" + await errTask.ConfigureAwait(false)).Trim();
            PanelLog.AppendProcessLog(logFile, output);
            return (p.ExitCode == 0, output);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>
    /// Rust 官方现在只提供 rustup 与按日期分发的组件包，没有单个 zip。
    /// 这里把 RUSTUP_HOME / CARGO_HOME 指到该版本的面板目录，静默安装指定工具链，
    /// 再定位到工具链里真实的 rustc.exe（不依赖 rustup 代理，PATH 指向它所在 bin 即可）。
    /// 多版本各自独立目录，卸载时整棵删除。
    /// 以前固定装 minimal + MSVC：没有 VS 的机器 cargo build 找不到 link.exe，也没有 clippy / rustfmt。
    /// 现在按机器条件选目标：有 MSVC 工具集用 MSVC，否则用自带链接器的 GNU 目标；并补装 clippy / rustfmt。
    /// </summary>
    private static async Task<string> InstallRustToolchainAsync(string installer, string version,
        string targetDir, CancellationToken ct)
    {
        if (!File.Exists(installer)) throw new FileNotFoundException("未找到 rustup-init.exe", installer);
        var rustupHome = Path.Combine(targetDir, "rustup");
        var cargoHome = Path.Combine(targetDir, "cargo");
        Directory.CreateDirectory(rustupHome);
        Directory.CreateDirectory(cargoHome);
        // 重装/更新时 cargo\bin 可能残留上次的 rustup 硬链接，rustup 再建同名链接会报
        // os error 183（文件已存在）。安装前清掉这些链接，让 rustup 重建。
        CleanRustupBinLinks(cargoHome);

        var host = HasMsvcLinker() ? "x86_64-pc-windows-msvc" : "x86_64-pc-windows-gnu";
        PanelLog.Info($"Rust {version}: using host {host}");

        var psi = new ProcessStartInfo(installer)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = targetDir
        };
        foreach (var arg in new[] { "-y", "--no-modify-path", "--profile", "minimal",
                                    "--default-host", host,
                                    "--default-toolchain", version.TrimStart('v', 'V'),
                                    "--component", "rustfmt,clippy" })
            psi.ArgumentList.Add(arg);
        psi.Environment["RUSTUP_HOME"] = rustupHome;
        psi.Environment["CARGO_HOME"] = cargoHome;
        psi.Environment["RUSTUP_INIT_SKIP_PATH_CHECK"] = "yes";

        using var process = Process.Start(psi)
                            ?? throw new InvalidOperationException("无法启动 rustup-init.exe");
        // 异步抽干两个管道，避免 rustup 输出较多时把子进程卡住
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var output = ((await stdout.ConfigureAwait(false)) + "\n" +
                      (await stderr.ConfigureAwait(false))).Trim();
        PanelLog.Info($"rustup {version}: {(output.Length > 600 ? output[..600] : output)}");
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"rustup 安装失败（退出码 {process.ExitCode}）：{output}");

        var toolchains = Path.Combine(rustupHome, "toolchains");
        var rustc = Fs.FindExecutable(toolchains, "rustc.exe") ?? Fs.FindExecutable(cargoHome, "rustc.exe");
        if (rustc is null || !File.Exists(rustc))
            throw new FileNotFoundException("rustup 安装完成但未找到 rustc.exe", toolchains);
        return rustc;
    }

    /// <summary>清理 cargo\bin 里上次安装残留的 rustup 代理硬链接，避免重建时报「文件已存在」。</summary>
    private static void CleanRustupBinLinks(string cargoHome)
    {
        try
        {
            var bin = Path.Combine(cargoHome, "bin");
            if (!Directory.Exists(bin)) return;
            foreach (var file in Directory.EnumerateFiles(bin))
            {
                var name = Path.GetFileName(file);
                // rustup 会把 rustup.exe 硬链接成这些代理名；只删它们，保留 rustup.exe 本体与用户装的工具
                if (name is "rustc.exe" or "rustdoc.exe" or "cargo.exe" or "rustfmt.exe" or
                    "cargo-fmt.exe" or "clippy-driver.exe" or "cargo-clippy.exe" or
                    "rust-analyzer.exe" or "cargo-miri.exe" or "rls.exe")
                {
                    try { File.Delete(file); } catch { /* 占用中的留给 rustup 处理 */ }
                }
            }
        }
        catch (Exception ex) { PanelLog.Warn($"Failed to clean rustup proxy links: {ex.Message}"); }
    }

    private static void EnsureNginxRuntimeFiles(string dir)
    {
        // 官方 zip 已含 conf/mime.types；缺少时补一个最小版本
        var mime = Path.Combine(dir, "conf", "mime.types");
        if (!File.Exists(mime))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(mime)!);
            File.WriteAllText(mime, "types { text/html html htm; text/css css; text/plain txt; application/javascript js; application/json json; image/png png; image/jpeg jpg; image/svg+xml svg; application/octet-stream bin; }\n");
        }
    }

    /// <summary>
    /// Apache Lounge 的 httpd.conf 默认把 ServerRoot 写死成 c:/Apache24、监听 80 端口：
    /// 解压到面板目录后不改的话 httpd 根本起不来，而且 80 会和面板托管的 Nginx 冲突。
    /// 安装时把 SRVROOT 指向真实目录，并换成一个不与面板任何端口冲突的监听端口。
    /// </summary>
    private void EnsureApacheRuntimeFiles(string dir)
    {
        var conf = Path.Combine(dir, "conf", "httpd.conf");
        if (!File.Exists(conf)) return;
        try
        {
            var text = File.ReadAllText(conf, Encoding.UTF8);
            var original = text;
            var root = dir.Replace('\\', '/');
            text = Regex.Replace(text,
                @"(?im)^(\s*Define\s+SRVROOT\s+)""[^""]*""",
                m => m.Groups[1].Value + "\"" + root + "\"");
            var port = PickAuxiliaryPort(8088);
            // 只改第一条有效 Listen（默认只有 Listen 80；注释掉的 #Listen 443 不匹配）
            text = new Regex(@"(?im)^(\s*Listen\s+)\d+(\s*)$").Replace(text,
                m => m.Groups[1].Value + port + m.Groups[2].Value, 1);
            text = Regex.Replace(text,
                @"(?im)^\s*#?\s*ServerName\s+[^\r\n]*",
                "ServerName localhost:" + port);
            if (!string.Equals(text, original, StringComparison.Ordinal))
            {
                File.WriteAllText(conf, text, new UTF8Encoding(false));
                PanelLog.Info($"Apache httpd.conf adjusted: SRVROOT={root}, Listen={port}");
            }
        }
        catch (Exception ex) { PanelLog.Warn($"Failed to adjust Apache httpd.conf: {ex.Message}"); }
    }

    /// <summary>给不由面板托管、但会自己监听端口的工具（如 Apache）挑一个空闲且不与面板冲突的端口。</summary>
    private int PickAuxiliaryPort(int start)
    {
        var busy = new HashSet<int> { _cfg.HttpPort, _cfg.PhpCgiBasePort, _cfg.SitePortBase };
        foreach (var service in _cfg.Services) if (service.Port > 0) busy.Add(service.Port);
        foreach (var site in _cfg.Sites)
        {
            if (site.ListenPort > 0) busy.Add(site.ListenPort);
            if (site.AccessPort > 0) busy.Add(site.AccessPort);
            if (site.PhpCgiPort > 0) busy.Add(site.PhpCgiPort);
        }
        var port = start;
        while (busy.Contains(port) || !PortProbe.IsFree(port)) port++;
        return port;
    }

    internal enum InstallerKind { Unknown, Inno, Nsis }

    /// <summary>
    /// 编辑器 / Agent 工具的官方安装包（NSIS / Inno Setup）：
    /// 尽量按静默参数安装到面板版本目录；识别不出类型就启动交互安装程序等用户完成。
    /// 安装完成后在面板目录与常见安装目录里定位真实 exe，返回其路径。
    /// </summary>
    private async Task<string> InstallDesktopInstallerAsync(RuntimeDescriptor descriptor, string installerPath,
        string targetDir, IProgress<InstallProgress> progress, CancellationToken ct)
    {
        if (!File.Exists(installerPath)) throw new FileNotFoundException("安装程序未下载成功", installerPath);
        var exeName = Path.GetFileName(descriptor.Executable.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(targetDir)!);
        var kind = DetectInstallerKind(installerPath);
        progress.Report(new InstallProgress
        {
            Message = kind == InstallerKind.Unknown
                ? $"正在启动 {descriptor.Name} 安装程序，请按提示完成安装…"
                : $"正在静默安装 {descriptor.Name}…",
            Percent = -1
        });

        var psi = new ProcessStartInfo(installerPath)
        {
            UseShellExecute = kind == InstallerKind.Unknown,
            WorkingDirectory = Path.GetDirectoryName(installerPath) ?? targetDir,
            CreateNoWindow = kind != InstallerKind.Unknown
        };
        if (kind == InstallerKind.Inno)
        {
            foreach (var arg in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-",
                                        "/MERGETASKS=!runcode", $"/DIR={targetDir}" })
                psi.ArgumentList.Add(arg);
        }
        else if (kind == InstallerKind.Nsis)
        {
            // NSIS 要求 /D= 必须是最后一个参数且不能加引号，不能用 ArgumentList（路径含空格会被加引号）
            psi.Arguments = "/S /D=" + targetDir;
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动安装程序");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(20));
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{descriptor.Name} 安装程序超时未结束，请重试");
        }

        var roots = new List<string> { targetDir };
        roots.AddRange(descriptor.ProbeDirectories);
        var localPrograms = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        if (!string.IsNullOrWhiteSpace(localPrograms)) roots.Add(localPrograms);

        // 安装器可能还有子进程在收尾，最多等 60 秒让 exe 落盘
        var deadline = Environment.TickCount64 + 60000;
        string? exe = null;
        while (exe is null && Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            exe = FindDesktopExecutable(roots, descriptor, exeName);
            if (exe is not null) break;
            await Task.Delay(1500, ct).ConfigureAwait(false);
        }
        if (exe is null)
            throw new InvalidOperationException(
                $"{descriptor.Name} 安装未完成或未找到 {exeName}，请重试并在安装窗口完成安装");
        PanelLog.Info($"{descriptor.Name} installer finished: {exe}");
        return exe;
    }

    /// <summary>通过安装包内嵌的特征字符串判断安装器类型（Inno Setup / NSIS）。</summary>
    internal static InstallerKind DetectInstallerKind(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var length = (int)Math.Min(2 * 1024 * 1024, stream.Length);
            var buffer = new byte[length];
            var read = stream.Read(buffer, 0, length);
            var text = Encoding.ASCII.GetString(buffer, 0, read);
            if (text.Contains("Inno Setup", StringComparison.OrdinalIgnoreCase)) return InstallerKind.Inno;
            if (text.Contains("Nullsoft", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("NSIS", StringComparison.Ordinal)) return InstallerKind.Nsis;
        }
        catch (Exception ex)
        {
            PanelLog.Warn($"Failed to detect installer type: {ex.Message}");
        }
        return InstallerKind.Unknown;
    }

    /// <summary>
    /// 在若干候选目录里定位桌面工具的真实 exe：先精确匹配可执行文件名，
    /// 再按工具显示名匹配（安装器可能把 exe 命名为带空格的产品名）。
    /// </summary>
    private static string? FindDesktopExecutable(IEnumerable<string> roots, RuntimeDescriptor descriptor, string exeName)
    {
        var dirs = roots
            .Select(Environment.ExpandEnvironmentVariables)
            .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var dir in dirs)
            foreach (var candidate in EnumerateExeFiles(dir, 2))
                if (string.Equals(Path.GetFileName(candidate), exeName, StringComparison.OrdinalIgnoreCase))
                    return Path.GetFullPath(candidate);

        var token = NormalizeToken(descriptor.Name);
        if (token.Length == 0) return null;
        foreach (var dir in dirs)
            foreach (var candidate in EnumerateExeFiles(dir, 2))
            {
                var name = NormalizeToken(Path.GetFileNameWithoutExtension(candidate));
                if (name.Length == 0) continue;
                if (name.Contains("unins") || name.Contains("update") || name.Contains("setup") ||
                    name.Contains("crash") || name.Contains("helper") || name.Contains("elevate") ||
                    name.Contains("installer")) continue;
                if (name == token || name.Contains(token) || token.Contains(name))
                    return Path.GetFullPath(candidate);
            }
        return null;
    }

    private static IEnumerable<string> EnumerateExeFiles(string root, int depth)
    {
        var result = new List<string>();
        void Walk(string dir, int remaining)
        {
            try
            {
                result.AddRange(Directory.EnumerateFiles(dir, "*.exe"));
                if (remaining <= 1) return;
                foreach (var sub in Directory.EnumerateDirectories(dir))
                    Walk(sub, remaining - 1);
            }
            catch { /* 权限不足或目录被占用时跳过 */ }
        }
        Walk(root, depth);
        return result;
    }

    private static string NormalizeToken(string? text) =>
        new string((text ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    /// <summary>
    /// 同步「软件内自更新」后的真实版本：读取已安装可执行文件的文件版本，
    /// 比面板记录更新时，同步更新版本号、默认版本与 PATH 记录，界面与更新检查立刻反映新版本。
    /// 只处理编辑器 / Agent 工具，读取失败不影响其它逻辑。
    /// </summary>
    public int SyncInstalledVersions()
    {
        var updated = 0;
        List<RuntimeInstance> snapshot;
        lock (_instanceGate) snapshot = _cfg.Runtimes.ToList();
        foreach (var instance in snapshot)
        {
            var descriptor = RuntimeCatalog.Get(instance.Kind);
            if (!descriptor.CreateDesktopShortcut) continue;
            if (string.IsNullOrWhiteSpace(instance.ExecutablePath) || !File.Exists(instance.ExecutablePath)) continue;
            string? actual;
            try
            {
                var info = FileVersionInfo.GetVersionInfo(instance.ExecutablePath);
                actual = ExtractVersion(info.ProductVersion) ?? ExtractVersion(info.FileVersion);
            }
            catch (Exception ex)
            {
                PanelLog.Warn($"Failed to read version info for {instance.DisplayName}: {ex.Message}");
                continue;
            }
            if (string.IsNullOrWhiteSpace(actual)) continue;
            if (RuntimeVersionRules.Compare(actual, instance.Version) <= 0) continue;

            var old = instance.Version;
            lock (_instanceGate)
            {
                instance.Version = actual;
                if (string.Equals(_cfg.ActiveVersion(instance.Kind), old, StringComparison.OrdinalIgnoreCase))
                    _cfg.SetActiveVersion(instance.Kind, actual);
                if (string.Equals(_cfg.PathVersion(instance.Kind), old, StringComparison.OrdinalIgnoreCase))
                    _cfg.SetPathVersion(instance.Kind, actual);
                _save();
            }
            updated++;
            PanelLog.Info($"Detected in-app update: {descriptor.Name} {old} -> {actual}");
        }
        if (updated > 0) Changed?.Invoke();
        return updated;
    }

    private static string? ExtractVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = VersionNumberRegex().Match(text);
        return match.Success ? match.Value : null;
    }

    /// <summary>扫描 PATH 和常见安装目录，导入本机已有的运行时。</summary>
    public int DetectInstalled()
    {
        var added = 0;
        foreach (var descriptor in RuntimeCatalog.All)
        {
            if (descriptor.DesktopApp) continue; // 桌面工具不去执行 exe 探测版本
            var exeName = Path.GetFileName(descriptor.Executable.Replace('/', '\\'));
            var candidates = new List<string>();
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try { candidates.Add(Path.Combine(dir.Trim().Trim('"'), exeName)); } catch { }
            }
            foreach (var raw in descriptor.ProbeDirectories)
            {
                var dir = Environment.ExpandEnvironmentVariables(raw);
                if (!Directory.Exists(dir)) continue;
                try
                {
                    candidates.Add(Path.Combine(dir, descriptor.Executable.Replace('/', Path.DirectorySeparatorChar)));
                    foreach (var sub in Directory.EnumerateDirectories(dir).Take(12))
                        candidates.Add(Path.Combine(sub, "bin", exeName));
                    candidates.Add(Path.Combine(dir, "bin", exeName));
                }
                catch { }
            }

            foreach (var exe in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(exe)) continue;
                var real = Path.GetFullPath(exe);
                if (_cfg.Runtimes.Any(r => r.ExecutablePath.Equals(real, StringComparison.OrdinalIgnoreCase))) continue;
                try
                {
                    var version = DetectVersion(real, descriptor);
                    if (string.IsNullOrWhiteSpace(version)) continue;
                    lock (_instanceGate)
                    {
                        // 同类型同版本已经在面板里登记过就不再重复导入，避免列表出现同名版本
                        if (_cfg.Runtimes.Any(r => r.Kind == descriptor.Kind &&
                            r.Version.Equals(version, StringComparison.OrdinalIgnoreCase))) continue;
                        _cfg.Runtimes.Add(new RuntimeInstance
                        {
                            Kind = descriptor.Kind,
                            Version = version,
                            InstallPath = RootPathFor(Path.GetDirectoryName(real)!, real),
                            ExecutablePath = real,
                            Imported = true
                        });
                    }
                    added++;
                }
                catch (Exception ex) { PanelLog.Warn($"Failed to detect {descriptor.Name}: {ex.Message}"); }
            }
        }
        if (added > 0) { _save(); Changed?.Invoke(); PanelLog.Info($"Auto-detected {added} local runtime(s)"); }
        return added;
    }

    private static string PathResultEn(PathUpdateResult result) =>
        result.AllOk
            ? "user + system PATH updated"
            : result.UserOk
                ? "user PATH updated; system PATH not updated"
                : "PATH update failed";

    private static string DetectVersion(string exe, RuntimeDescriptor descriptor)
    {
        // 桌面 GUI 程序没有 --version，执行它等于弹出窗口，改为按目录名推断
        if (descriptor.DesktopApp || string.IsNullOrWhiteSpace(descriptor.VersionArguments))
            return PortableVersionOf(Path.GetDirectoryName(exe)) ?? "portable";

        var output = Fs.RunAndCapture(exe, descriptor.VersionArguments, 6000);
        var match = VersionNumberRegex().Match(output);
        return match.Success ? match.Value : "detected";
    }

    private static string? PortableVersionOf(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        var name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
        var match = VersionNumberRegex().Match(name);
        return match.Success ? match.Value : null;
    }

    [GeneratedRegex(@"\d+(?:\.\d+){1,3}")]
    private static partial Regex VersionNumberRegex();
}

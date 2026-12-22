using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;
using MyPanel.Core.Engine;
using MyPanel.Localization;

namespace MyPanel.Setup;

public static class SetupEngine
{
    public const string Product = "MyPanel";

    /// <summary>
    /// 安装后展示给用户的产品名：桌面 / 开始菜单快捷方式文件名、快捷方式描述、
    /// 「应用和功能」里的 DisplayName 全部用它，只叫 MyPanel，不附加说明性后缀。
    /// 改名字只改 Product 一处，避免注册表里再冒出另一个名字。
    /// </summary>
    public const string DisplayName = Product;

    /// <summary>1.6.7 及更早版本用过的长名字，覆盖安装时把遗留快捷方式清掉。</summary>
    private const string LegacyDisplayName = "MyPanel 本地开发环境面板";

    /// <summary>版本号直接取程序集版本（Directory.Build.props 的 Version），避免写死后与主程序对不上。</summary>
    public static string Version { get; } =
        typeof(SetupEngine).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    public const string AppExe = "MyPanel.exe";
    public const string SetupExe = "MyPanelSetup.exe";

    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MyPanel";
    private const string PayloadResource = "payload.zip";

    /// <summary>程序文件放在 bin\ 下，安装目录根只保留各类数据目录。</summary>
    public static string AppDirOf(string installDir) => Path.Combine(installDir, "bin");

    /// <summary>安装时创建的数据目录：下载的软件、网站、数据库等都在这里。</summary>
    public static readonly string[] DataFolders =
        ["runtime", "www", "data", "logs", "temp", "downloads", "extensions"];

    /// <summary>默认安装目录：优先 D 盘，没有 D 盘则回落到系统盘 Program Files。</summary>
    public static string DefaultInstallDir
    {
        get
        {
            try
            {
                var d = DriveInfo.GetDrives().FirstOrDefault(x =>
                    x.Name.StartsWith("D:", StringComparison.OrdinalIgnoreCase) &&
                    x.DriveType == DriveType.Fixed && x.IsReady);
                if (d is not null) return Path.Combine(d.Name, "Program Files", Product);
            }
            catch { /* 忽略磁盘查询异常 */ }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Product);
        }
    }

    /// <summary>注册表里记录的已安装目录（先机器级再用户级）；未安装返回 null。</summary>
    public static string? InstalledDir
    {
        get
        {
            foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                try
                {
                    using var key = root.OpenSubKey(UninstallKey);
                    if (key?.GetValue("InstallLocation") is string dir && !string.IsNullOrWhiteSpace(dir))
                        return dir;
                }
                catch { /* 读不到就继续找下一处 */ }
            }
            return null;
        }
    }

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// 安装器界面语言：优先沿用已安装面板 panel.json 里用户手动选过的 Language，
    /// 没有配置或值为空时返回 null，由 L.Apply 按系统 UI 语言决定。
    /// </summary>
    public static string? ConfiguredLanguage()
    {
        var candidates = new List<string?>
        {
            InstalledDir,
            DefaultInstallDir,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Product)
        };
        foreach (var dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var file = Path.Combine(dir!, "panel.json");
            if (!File.Exists(file)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!prop.Name.Equals("Language", StringComparison.OrdinalIgnoreCase) ||
                        prop.Value.ValueKind != JsonValueKind.String) continue;
                    var value = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) return value;
                }
            }
            catch { /* 配置损坏时继续按系统语言 */ }
        }
        return null;
    }

    /// <summary>目标目录是否可写（不存在则尝试创建）。</summary>
    public static bool CanWriteDirectory(string dir, out string reason)
    {
        reason = "";
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    /// <summary>以管理员身份重新启动本程序（保持相同的命令行参数）。</summary>
    public static bool RelaunchElevated(string arguments)
    {
        try
        {
            var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, SetupExe);
            var psi = new ProcessStartInfo(exe, arguments) { UseShellExecute = true, Verb = "runas" };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            LogToFile("Elevation failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>安装进度回调：百分比 + 一句人话阶段说明（界面只显示这两项，不显示解压日志）。</summary>
    public delegate void ProgressHandler(int percent, string phase);

    public static void Install(string dir, bool desktopShortcut, bool startMenuShortcut,
        Action<string> log, ProgressHandler? progress = null)
    {
        dir = Path.GetFullPath(dir);
        var appDir = AppDirOf(dir);
        log($"Install folder: {dir}");
        log($"Program folder: {appDir}");

        // 应用是框架依赖发布：先确保系统有 .NET 10 桌面运行时。缺了就自动下载并静默安装，
        // 用户不需要自己去找下载地址。旧版自包含安装升级上来的机器也要走这一步。
        progress?.Invoke(1, L.T("正在检查运行环境…"));
        EnsureDesktopRuntime(log, progress);

        var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResource)
                      ?? throw new InvalidOperationException(L.T("安装包不完整：内置载荷缺失，请用 installer.cmd 重新构建安装程序"));

        progress?.Invoke(10, L.T("正在准备安装目录…"));
        // 升级安装：先停掉正在运行的旧版本
        StopRunningApp(dir);
        // 旧版是自包含发布，bin 下会有一整套 .NET 运行时文件；升级后要清掉，
        // 否则框架依赖版本会白占一百多 MB。
        var legacySelfContained = File.Exists(Path.Combine(appDir, "coreclr.dll"));

        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(appDir);
        foreach (var sub in DataFolders) Directory.CreateDirectory(Path.Combine(dir, sub));

        progress?.Invoke(12, L.T("正在解压应用文件…"));
        log("Extracting application files…");
        long total = 0;
        int count = 0;
        var newFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var archive = new ZipArchive(payload, ZipArchiveMode.Read))
        {
            var entries = archive.Entries;
            var fileCount = Math.Max(1, entries.Count(e => !string.IsNullOrEmpty(e.Name)));
            foreach (var entry in entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue; // 目录项
                newFiles.Add(Path.GetFileName(entry.FullName));
                var target = Path.Combine(appDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                // 内容没变的文件直接跳过：升级时 WPF 的卫星资源 DLL 仍被正在退出的旧进程占用，
                // 无条件覆盖会抛 IOException 让整次静默更新悄悄失败。
                if (!SameContent(entry, target)) ExtractWithRetry(entry, target, log);
                total += entry.Length;
                count++;
                if (count % 12 == 0)
                {
                    var pct = 12 + (int)(74.0 * count / fileCount);
                    progress?.Invoke(Math.Min(86, pct), L.T("正在解压应用文件…"));
                    log($"Extracted {count}/{fileCount} files");
                }
            }
        }
        if (legacySelfContained) RemoveStaleRuntime(appDir, newFiles, log);
        progress?.Invoke(88, L.T("正在收尾…"));
        log($"Application files extracted: {count} files, {total / 1048576.0:F1} MB");

        // 把安装程序自己放一份到 bin\，供「应用和功能」卸载使用
        var self = Environment.ProcessPath;
        var setupCopy = Path.Combine(appDir, SetupExe);
        try
        {
            if (self is not null && !self.Equals(setupCopy, StringComparison.OrdinalIgnoreCase))
                File.Copy(self, setupCopy, overwrite: true);
        }
        catch (Exception ex) { log("Failed to copy uninstaller (non-fatal): " + ex.Message); }

        CleanupLegacyLayout(dir, appDir, log);
        GrantModify(dir, log);

        progress?.Invoke(91, L.T("正在创建快捷方式…"));
        RemoveLegacyShortcuts(log);
        var iconPath = EnsureShortcutIcon(appDir, log);

        if (startMenuShortcut)
        {
            TryCreateShortcut(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", $"{Product}.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", $"{Product}.lnk"),
                Path.Combine(appDir, AppExe), appDir, iconPath, log);
        }
        if (desktopShortcut)
        {
            TryCreateShortcut(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), $"{Product}.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{Product}.lnk"),
                Path.Combine(appDir, AppExe), appDir, iconPath, log);
        }

        progress?.Invoke(95, L.T("正在登记安装信息…"));
        WriteUninstallEntry(dir, appDir, total, log);

        // 注册为所有 agent 可自动发现的执行服务（MCP + AGENTS.md + mypanel 命令）
        RegisterAgentAnchors(appDir, log);

        RefreshShellIcons(log);
        log("Note: runtime / www / data folders inside the install folder must be writable by the current user; permissions were granted automatically.");
        log("Installation complete");
        LogToFile($"Installation complete -> {dir}");
        progress?.Invoke(100, L.T("安装完成"));
    }

    /// <summary>.NET 10 桌面运行时的官方下载入口（aka.ms 会自动跳到当前最新补丁）。</summary>
    private const string DotNetRuntimeUrl = "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe";
    private const string DotNetRuntimeMajor = "10.";

    /// <summary>
    /// 应用是框架依赖发布，运行必须有 .NET 10 桌面运行时。缺失时自动下载官方安装器并静默安装，
    /// 用户不需要自己找下载地址；安装失败时把官方链接写进异常，界面直接展示。
    /// </summary>
    private static void EnsureDesktopRuntime(Action<string> log, ProgressHandler? progress)
    {
        if (HasDesktopRuntime())
        {
            log(".NET 10 Desktop Runtime is installed");
            return;
        }

        log(".NET 10 Desktop Runtime missing; starting automatic installation");
        var installer = Path.Combine(Path.GetTempPath(), $"MyPanel-dotnet-{Guid.NewGuid():N}.exe");
        try
        {
            progress?.Invoke(2, L.T("正在下载 .NET 运行环境…"));
            DownloadFile(DotNetRuntimeUrl, installer,
                pct => progress?.Invoke(2 + pct * 5 / 100, L.T($"正在下载 .NET 运行环境… {pct}%")), log);

            progress?.Invoke(7, L.T("正在安装 .NET 运行环境…"));
            log("Running .NET runtime installer silently…");
            var psi = new ProcessStartInfo(installer, "/install /quiet /norestart")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException(L.T("无法启动 .NET 运行时安装程序"));
            process.WaitForExit();
            log($".NET runtime installer exit code: {process.ExitCode}");

            // 3010 = 成功但需要重启；.NET 运行时安装一般不需要重启，这里也接受。
            if (process.ExitCode is not (0 or 3010) || !HasDesktopRuntime())
                throw new InvalidOperationException(
                    L.T("自动安装 .NET 运行环境失败。可以手动下载安装后重新运行本安装程序：\n" + DotNetRuntimeUrl));
        }
        finally
        {
            try { if (File.Exists(installer)) File.Delete(installer); }
            catch { /* 临时文件删不掉不影响安装结果 */ }
        }
    }

    /// <summary>检查 x64 的 .NET 10 桌面运行时：先看 Program Files 目录，再查注册表兜底。</summary>
    private static bool HasDesktopRuntime()
    {
        try
        {
            var shared = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "dotnet", "shared", "Microsoft.WindowsDesktop.App");
            if (Directory.Exists(shared))
            {
                foreach (var dir in Directory.EnumerateDirectories(shared))
                {
                    if (Path.GetFileName(dir).StartsWith(DotNetRuntimeMajor, StringComparison.Ordinal))
                        return true;
                }
            }
        }
        catch { /* 目录读不到时退回注册表 */ }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App");
            if (key is not null)
            {
                foreach (var name in key.GetValueNames())
                {
                    if (name.StartsWith(DotNetRuntimeMajor, StringComparison.Ordinal)) return true;
                }
            }
        }
        catch { /* 没权限就按未安装处理 */ }

        return false;
    }

    /// <summary>带进度回调的下载；aka.ms 的 301 跳转由 HttpClient 自动跟随。</summary>
    private static void DownloadFile(string url, string target, Action<int> progress, Action<string> log)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MyPanel-Setup/" + Version);
        using var response = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
            .GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();

        var length = response.Content.Headers.ContentLength ?? -1;
        using var input = response.Content.ReadAsStream();
        using var output = File.Create(target);
        var buffer = new byte[81920];
        long read = 0;
        var lastPercent = -1;
        int n;
        while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            output.Write(buffer, 0, n);
            read += n;
            if (length <= 0) continue;
            var percent = (int)Math.Min(100, read * 100 / length);
            if (percent == lastPercent) continue;
            lastPercent = percent;
            progress(percent);
        }
        log($"Download complete: {read / 1048576.0:F1} MB");
    }

    /// <summary>
    /// 从旧的自包含版本升级上来时，bin 下残留的是整套 .NET 运行时（100+ MB）。
    /// 按运行时文件名特征清理，只删新载荷里没有的文件，不碰 MyPanel 自己的程序集。
    /// </summary>
    private static void RemoveStaleRuntime(string appDir, HashSet<string> newFiles, Action<string> log)
    {
        var prefixes = new[] { "System.", "Microsoft.", "api-ms-win-", "mscordac", "mscordbi" };
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "coreclr.dll", "clrjit.dll", "hostfxr.dll", "hostpolicy.dll", "createdump.exe",
            "ucrtbase.dll", "D3DCompiler_47_cor3.dll", "wpfgfx_cor3.dll", "PenImc_cor3.dll",
            "PresentationNative_cor3.dll", "vcruntime140_cor3.dll", "msquic.dll",
            "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll",
            "msvcp140_2.dll", "msvcp140_atomic_wait.dll", "msvcp140_codecvt_ids.dll"
        };

        var removed = 0;
        long freed = 0;
        foreach (var file in Directory.EnumerateFiles(appDir))
        {
            var name = Path.GetFileName(file);
            if (newFiles.Contains(name)) continue;
            var isRuntime = names.Contains(name)
                || prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            if (!isRuntime) continue;
            try
            {
                var size = new FileInfo(file).Length;
                File.Delete(file);
                removed++;
                freed += size;
            }
            catch (Exception ex) { log($"Failed to remove legacy runtime file (non-fatal): {name} {ex.Message}"); }
        }

        // 自包含版本还带了 13 套多语言资源目录，框架依赖版本不需要。
        foreach (var culture in new[]
                 { "cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant" })
        {
            var dir = Path.Combine(appDir, culture);
            if (!Directory.Exists(dir)) continue;
            try { Directory.Delete(dir, recursive: true); removed++; }
            catch (Exception ex) { log($"Failed to remove legacy resources folder (non-fatal): {culture} {ex.Message}"); }
        }

        if (removed > 0) log($"Removed {removed} legacy runtime item(s), freed {freed / 1048576.0:F1} MB");
    }

    /// <summary>
    /// 注册 agent 接入锚点：MCP 全局配置、AGENTS.md 指令文件、mypanel 命令。
    /// 让 WorkBuddy / Cursor / Copilot / opencode / Codex / Claude Code 等
    /// 支持 MCP 或 AGENTS.md 的 agent 自动发现并把 MyPanel 当执行服务用。
    /// </summary>
    private static void RegisterAgentAnchors(string appDir, Action<string> log)
    {
        // 可执行叫 panelagent.exe（避免与 MyPanel.exe 在大小写不敏感的 Windows 上撞名），
        // 但对 agent 暴露的命令名仍是 mypanel（通过 PATH 里的 mypanel.cmd 包装）
        var agentExe = Path.Combine(appDir, "panelagent.exe");
        if (!File.Exists(agentExe))
        {
            log("panelagent.exe not found; skipping agent integration registration");
            return;
        }
        log("Registering agent integration (MCP / AGENTS.md / CLI)…");
        AgentAnchors.InstallMcpConfig(agentExe, log);
        AgentAnchors.InstallAgentsDoc("mypanel", log);
        AgentAnchors.InstallCommand(agentExe, log);
    }

    /// <summary>判断磁盘上的文件是否与载荷内容一致；一致就不覆盖，避免碰到被占用的 DLL。</summary>
    private static bool SameContent(ZipArchiveEntry entry, string target)
    {
        if (!File.Exists(target)) return false;
        try
        {
            if (new FileInfo(target).Length != entry.Length) return false;
            using var packed = entry.Open();
            var packedHash = SHA256.HashData(packed);
            using var disk = File.OpenRead(target);
            var diskHash = SHA256.HashData(disk);
            return packedHash.AsSpan().SequenceEqual(diskHash);
        }
        catch { return false; }
    }

    /// <summary>
    /// 覆盖安装时文件可能被旧进程 / 杀毒软件短暂占用。先重试几次，
    /// 仍失败就把旧文件改名（Windows 允许重命名已加载的 DLL）再写新文件，
    /// 保证一次更新不会因为某个非关键 DLL 就整体回滚、且用户看不到任何提示。
    /// </summary>
    private static void ExtractWithRetry(ZipArchiveEntry entry, string target, Action<string> log)
    {
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            try { entry.ExtractToFile(target, overwrite: true); return; }
            catch (IOException) when (attempt < 6) { Thread.Sleep(250); }
            catch (UnauthorizedAccessException) when (attempt < 6) { Thread.Sleep(250); }
        }

        var backup = target + ".old-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            if (File.Exists(target)) File.Move(target, backup, overwrite: true);
            entry.ExtractToFile(target, overwrite: true);
            log($"File was locked; moved it aside and wrote the new copy: {Path.GetFileName(target)}");
            try { File.Delete(backup); } catch { /* 仍被占用就留给下次清理 */ }
        }
        catch (Exception ex)
        {
            throw new IOException(
                L.T($"无法更新 {target}（文件可能正被其它程序占用）：{ex.Message}。" +
                    "请关闭占用安装目录的程序后重新运行安装程序。"), ex);
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    /// <summary>
    /// 通知资源管理器重建图标缓存。程序文件被覆盖后，桌面 / 开始菜单快捷方式
    /// 常常还显示上一版图标，必须显式刷新一次（SHChangeNotify + ie4uinit -show）。
    /// </summary>
    private static void RefreshShellIcons(Action<string> log)
    {
        try
        {
            SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0x0000 /* SHCNF_IDLIST */, IntPtr.Zero, IntPtr.Zero);
            // 产品名改了以后，逐个通知资源管理器重读快捷方式，桌面标签不会停在旧的应用名上；
            // 「固定到任务栏」的快捷方式不在标准目录里，也要单独通知，否则升级后图标一直是空白
            foreach (var lnk in AllShortcutPaths(Product).Concat(PinnedShortcutPaths()))
            {
                if (!File.Exists(lnk)) continue;
                var ptr = Marshal.StringToHGlobalUni(lnk);
                try { SHChangeNotify(0x00002000 /* SHCNE_UPDATEITEM */, 0x0005 /* SHCNF_PATHW */, ptr, IntPtr.Zero); }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            var ie4uinit = Path.Combine(Environment.SystemDirectory, "ie4uinit.exe");
            if (File.Exists(ie4uinit))
            {
                using var p = Process.Start(new ProcessStartInfo(ie4uinit, "-show")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                p?.WaitForExit(3000);
            }
            log("Refreshed system icon cache");
        }
        catch (Exception ex)
        {
            log("Failed to refresh icon cache (non-fatal): " + ex.Message);
        }
    }

    /// <summary>桌面 / 开始菜单快捷方式的全部候选位置（机器级 + 当前用户级）。</summary>
    private static string[] AllShortcutPaths(string name) =>
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", $"{name}.lnk"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", $"{name}.lnk"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), $"{name}.lnk"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{name}.lnk")
    ];

    /// <summary>任务栏固定项目录（Win10/11 位置不同，两个都通知一次即可）。</summary>
    private static IEnumerable<string> PinnedShortcutPaths()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var dir in new[]
                 {
                     Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"),
                     Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "ImplicitAppShortcuts")
                 })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var lnk in Directory.EnumerateFiles(dir, "*MyPanel*.lnk"))
                yield return lnk;
        }
    }

    /// <summary>覆盖安装 / 卸载时清掉旧长名字的快捷方式，桌面不会残留另一个 MyPanel。</summary>
    private static void RemoveLegacyShortcuts(Action<string> log)
    {
        foreach (var lnk in AllShortcutPaths(LegacyDisplayName))
            if (File.Exists(lnk)) TryDelete(lnk, log);
    }

    /// <summary>旧版本把 exe/dll 平铺在安装根目录，升级时清掉这些残留文件，避免误启动旧程序。</summary>
    private static void CleanupLegacyLayout(string dir, string appDir, Action<string> log)
    {
        if (!File.Exists(Path.Combine(appDir, AppExe))) return;
        var protectedDirs = DataFolders.Append("bin").Append("nginx").Append("tools")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var extensions = new[] { ".exe", ".dll", ".pdb", ".json", ".xml", ".cfg" };
        // panel.json 是面板配置（站点、运行时、设置），位于数据根目录，绝不能当残留删掉
        var protectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "panel.json" };
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            try
            {
                if (!extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
                if (protectedFiles.Contains(Path.GetFileName(file))) continue;
                File.Delete(file);
                removed++;
            }
            catch { /* 占用中的文件忽略 */ }
        }

        // 旧版把 .NET 的本地化资源目录（de/ fr/ zh-Hans/ …）也平铺在根目录。
        // 识别方式：目录名是语言/区域代码，且目录里只有 *.resources.dll（或干脆是空的）
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var name = Path.GetFileName(sub);
            if (protectedDirs.Contains(name)) continue;
            if (!LooksLikeCultureName(name)) continue;
            try
            {
                if (Directory.EnumerateDirectories(sub).Any()) continue;
                var files = Directory.EnumerateFiles(sub).ToList();
                if (!files.All(f => f.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))) continue;
                Directory.Delete(sub, recursive: true);
                removed++;
            }
            catch { /* 忽略 */ }
        }

        if (removed > 0) log($"Removed {removed} legacy leftover file(s)/folder(s)");
    }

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

    /// <summary>授予 Users 组对安装目录的修改权限，保证免管理员即可下载运行时、建网站。</summary>
    private static void GrantModify(string dir, Action<string> log)
    {
        try
        {
            // S-1-5-32-545 = Users，用 SID 避免中文/英文系统名称差异
            var psi = new ProcessStartInfo("icacls.exe",
                $"\"{dir}\" /grant *S-1-5-32-545:(OI)(CI)M /T /C /Q")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p is null) return;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(120000);
            log(p.ExitCode == 0 ? "Granted current user write access to the install folder" : "Failed to set folder permissions (you can run as administrator manually): " + output.Trim());
        }
        catch (Exception ex) { log("Failed to set folder permissions: " + ex.Message); }
    }

    public static void Uninstall(string dir, bool removeData, Action<string> log, ProgressHandler? progress = null)
    {
        dir = Path.GetFullPath(dir);
        var appDir = AppDirOf(dir);
        progress?.Invoke(5, L.T("正在停止 MyPanel…"));
        log("Stopping running MyPanel…");
        StopRunningApp(dir);

        // 必须在删除 runtime 目录和 panel.json 之前清理：装过的运行时会同时写进用户与系统 PATH，
        // 只删目录不清 PATH 会留下一堆指向已删除目录的死链。默认卸载保留 runtime，
        // 所以这时只清理安装目录内除 runtime 以外的条目（bin 里的 mypanel 命令等）。
        progress?.Invoke(12, L.T("正在清理环境变量…"));
        try { EnvironmentPathCleanup.Cleanup(dir, log, keepRuntime: !removeData); }
        catch (Exception ex) { log("Failed to clean environment variables (you can remove MyPanel entries from PATH manually later): " + ex.Message); }

        progress?.Invoke(14, L.T("正在清理 agent 接入配置…"));
        try { AgentAnchors.UninstallAll(log); }
        catch (Exception ex) { log("Failed to clean agent integration config: " + ex.Message); }

        progress?.Invoke(15, L.T("正在删除快捷方式…"));
        log("Removing shortcuts…");
        foreach (var lnk in AllShortcutPaths(Product))
            TryDelete(lnk, log);
        RemoveLegacyShortcuts(log);

        progress?.Invoke(35, L.T("正在更新「应用和功能」…"));
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                root.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
                log("Removed Apps & Features entry");
            }
            catch (Exception ex) { log("Failed to remove registry entry (admin rights may be required): " + ex.Message); }
        }

        progress?.Invoke(55, L.T("正在清理程序文件…"));
        if (removeData)
        {
            // 老版本的数据目录在用户目录，一并清掉
            var legacyData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Product);
            if (Directory.Exists(legacyData))
            {
                try { Directory.Delete(legacyData, recursive: true); log("Deleted legacy data folder: " + legacyData); }
                catch (Exception ex) { log("Failed to delete legacy data folder: " + ex.Message); }
            }

            log("Deleting install folder (including sites, runtimes and database data)…");
            foreach (var sub in DataFolders.Append("bin").ToList())
                TryDeleteDir(Path.Combine(dir, sub), log);
            foreach (var file in Directory.EnumerateFiles(dir)) TryDelete(file, log);
            ScheduleSelfCleanup(dir);
            log("Uninstall complete");
            LogToFile($"Uninstall complete -> {dir}");
            progress?.Invoke(100, L.T("卸载完成"));
            return;
        }

        // 默认卸载只删程序本体和可再生的缓存：运行时（runtime）、网站（www）、数据库数据（data）、
        // Nginx 站点配置（nginx）和 PHP 扩展（extensions）一律保留，与卸载确认框的文案一致。
        // 要连这些一起删，必须显式勾选「同时删除数据」或加 /removedata。
        log("Deleting program files…");
        TryDeleteDir(appDir, log);
        foreach (var sub in new[] { "logs", "temp", "downloads" })
            TryDeleteDir(Path.Combine(dir, sub), log);

        // 自身可能就在 bin\ 里，交给系统在进程退出后清理
        ScheduleSelfCleanup(appDir);
        log(@"Kept runtime\, www\, data\ and nginx\ folders.");
        log(@"To delete these data too, run the uninstaller with /removedata or delete the install folder manually: " + dir);
        log("Uninstall complete");
        LogToFile($"Uninstall complete (data kept) -> {dir}");
        progress?.Invoke(100, L.T("卸载完成"));
    }

    private const string ShowWindowEvent = @"Local\MyPanel.ShowWindow";

    /// <summary>
    /// 安装完成后启动面板。旧实现只是 Process.Start 一下就返回：子进程随安装向导退出被连带结束，
    /// 提权安装时还会把面板拉成管理员权限，界面里看起来就是「点了没反应」。
    /// 现在先定位 exe、把已有实例唤到前台，再借 Explorer 以普通权限启动并脱离向导进程树，
    /// 轮询确认进程稳定存活；实在起不来时抛错让界面提示，而不是默默关掉窗口。
    /// </summary>
    public static void LaunchInstalled(string dir)
    {
        var exe = ResolveAppExecutable(dir)
                  ?? throw new FileNotFoundException(L.T("未找到 MyPanel.exe，请检查安装目录：" + dir));
        var appDir = Path.GetDirectoryName(exe)!;
        LogToFile($"Launching panel: {exe}");

        // 面板已经在跑时，直接发「显示窗口」信号；后面照常再拉一次，
        // 由面板自己的单实例逻辑决定是复用还是新起，两种情况用户都能看到窗口。
        try
        {
            if (EventWaitHandle.TryOpenExisting(ShowWindowEvent, out var show))
            {
                using (show) show.Set();
            }
        }
        catch (Exception ex) { LogToFile("Failed to activate existing instance (non-fatal): " + ex.Message); }

        if (IsAppRunning(exe))
        {
            LogToFile("An instance from the same folder is running; sent show-window signal");
            return;
        }

        // 借 Explorer 启动有两个好处：提权安装时面板仍是普通权限（与桌面快捷方式一致），
        // 并且面板挂在 Explorer 进程树下，安装向导关闭时不会被连带结束。
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{exe}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch (Exception ex) { LogToFile("Launch through Explorer failed; trying direct start: " + ex.Message); }

        if (WaitForApp(exe, 6000)) { LogToFile("Panel process started"); return; }

        // 另一个目录的实例占着单实例锁时，新进程会立刻退出；此时上面已经把那个窗口唤到前台
        if (AnyAppRunning()) { LogToFile("Another instance is running; brought its window to front"); return; }

        // 安装程序本身已是管理员，这里绝不能直接 CreateProcess 拉起面板：
        // 子进程会继承管理员令牌，而 PostgreSQL 等组件不允许以管理员身份初始化。
        // 兜底仍借 Shell（Explorer）启动，保持与桌面快捷方式一致的普通权限。
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{exe}\"")
            {
                UseShellExecute = true,
                CreateNoWindow = true,
                WorkingDirectory = appDir
            });
        }
        catch (Exception ex) { LogToFile("Launch through Shell failed: " + ex.Message); }
        if (WaitForApp(exe, 6000)) { LogToFile("Panel process started (fallback method)"); return; }
        if (AnyAppRunning()) { LogToFile("Another instance is running; brought its window to front"); return; }

        throw new InvalidOperationException(
            L.T("MyPanel 进程启动后又退出了。请直接双击桌面快捷方式，或到 " + appDir + " 手动运行 MyPanel.exe。"));
    }

    /// <summary>兼容 exe 平铺在根目录的旧安装布局，并允许从注册表里记录的路径回查。</summary>
    private static string? ResolveAppExecutable(string dir)
    {
        var candidates = new List<string>();
        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            candidates.Add(Path.Combine(value, "bin", AppExe));
            candidates.Add(Path.Combine(value, AppExe));
        }
        Add(dir);
        Add(InstalledDir);
        foreach (var path in candidates)
            if (File.Exists(path)) return Path.GetFullPath(path);
        return null;
    }

    private static bool IsAppRunning(string exe)
    {
        foreach (var process in Process.GetProcessesByName("MyPanel"))
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (path is not null && path.Equals(exe, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { /* 权限不足或已退出 */ }
        }
        return false;
    }

    private static bool AnyAppRunning() => Process.GetProcessesByName("MyPanel").Length > 0;

    private static bool WaitForApp(string exe, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var proc = FindAppProcess(exe);
            if (proc is not null)
            {
                // 单实例被占用时新进程会在几百毫秒内自行退出，必须等它稳定下来再算成功
                Thread.Sleep(900);
                try
                {
                    if (!proc.HasExited && proc.MainWindowHandle != IntPtr.Zero) return true;
                }
                catch { /* 进程刚退出 */ }
            }
            Thread.Sleep(200);
        }
        return false;
    }

    private static Process? FindAppProcess(string exe)
    {
        foreach (var process in Process.GetProcessesByName("MyPanel"))
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (path is not null && path.Equals(exe, StringComparison.OrdinalIgnoreCase)) return process;
            }
            catch { /* 权限不足或已退出 */ }
        }
        return null;
    }

    /// <summary>
    /// 覆盖安装前结束旧面板并等它真正退出。客户端「检查更新」是在启动安装程序之后
    /// 才退出自己的进程，安装程序如果不等待就开始解压，新旧进程会同时占用 bin 下的 DLL，
    /// 静默安装会抛 IOException 直接失败（用户只看到「装完没变化」）。
    /// 这里轮询最多 15 秒：每次把安装目录下的 MyPanel 进程结束掉，直到一个不剩。
    /// </summary>
    private static void StopRunningApp(string dir)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var killed = false;
        while (DateTime.UtcNow < deadline)
        {
            var alive = new List<Process>();
            foreach (var process in Process.GetProcessesByName("MyPanel"))
            {
                try
                {
                    var path = process.MainModule?.FileName;
                    if (path is not null && path.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                        alive.Add(process);
                }
                catch { /* 权限不足或进程已退出 */ }
            }
            if (alive.Count == 0)
            {
                if (killed) LogToFile("All old panel processes exited; starting overwrite install");
                return;
            }
            foreach (var process in alive)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                    killed = true;
                }
                catch { /* 权限不足或已退出，下一轮再确认 */ }
            }
            Thread.Sleep(300);
        }
        LogToFile("Warning: old panel processes still running after 15s; continuing overwrite install anyway");
    }

    /// <summary>
    /// 写一份稳定路径的快捷方式图标。以前用带版本号的文件名并在升级时删掉旧文件，
    /// 结果「固定到任务栏」的快捷方式仍指向被删掉的 MyPanel-1.8.x.ico，任务栏就变成了
    /// 通用空白文档图标。现在改成固定 MyPanel.ico：每次覆盖内容、配合图标缓存刷新，
    /// 桌面 / 开始菜单 / 任务栏固定项都不会因为升级而失效。历史版本图标文件也一并保留，
    /// 让旧版创建的快捷方式始终能找到图标。
    /// </summary>
    private static string EnsureShortcutIcon(string appDir, Action<string> log)
    {
        try
        {
            var src = Path.Combine(appDir, "Assets", "app.ico");
            if (!File.Exists(src)) return Path.Combine(appDir, AppExe);

            var stable = Path.Combine(appDir, "MyPanel.ico");
            File.Copy(src, stable, overwrite: true);
            // 兼容早期版本写出的 MyPanel-<版本>.ico 快捷方式：补回并保留，不再删除
            var versioned = Path.Combine(appDir, $"MyPanel-{Version}.ico");
            if (!versioned.Equals(stable, StringComparison.OrdinalIgnoreCase))
                File.Copy(src, versioned, overwrite: true);
            return stable;
        }
        catch (Exception ex)
        {
            log("Failed to write shortcut icon (falling back to exe icon): " + ex.Message);
            return Path.Combine(appDir, AppExe);
        }
    }

    private static void TryCreateShortcut(string primaryLnk, string fallbackLnk, string target, string workDir,
        string iconPath, Action<string> log)
    {
        foreach (var lnk in new[] { primaryLnk, fallbackLnk })
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(lnk)!);
                var shellType = Type.GetTypeFromProgID("WScript.Shell")
                                ?? throw new InvalidOperationException(L.T("系统缺少 WScript.Shell"));
                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic shortcut = shell.CreateShortcut(lnk);
                shortcut.TargetPath = target;
                shortcut.WorkingDirectory = workDir;
                shortcut.Description = DisplayName;
                shortcut.IconLocation = iconPath + ",0";
                shortcut.Save();
                Marshal.FinalReleaseComObject(shortcut);
                Marshal.FinalReleaseComObject(shell);
                log("Created shortcut: " + lnk);
                return;
            }
            catch (Exception ex)
            {
                log($"Failed to create shortcut {lnk}: {ex.Message}");
            }
        }
    }

    /// <summary>写入「应用和功能」条目：优先机器级，权限不足时退到当前用户级。</summary>
    private static void WriteUninstallEntry(string dir, string appDir, long sizeBytes, Action<string> log)
    {
        foreach (var (root, scope) in new[] { (Registry.LocalMachine, "All users"), (Registry.CurrentUser, "Current user") })
        {
            try
            {
                using var key = root.CreateSubKey(UninstallKey);
                if (key is null) continue;
                key.SetValue("DisplayName", DisplayName);
                key.SetValue("DisplayVersion", Version);
                key.SetValue("Publisher", "MyPanel");
                key.SetValue("InstallLocation", dir);
                key.SetValue("DisplayIcon", Path.Combine(appDir, AppExe));
                key.SetValue("UninstallString", $"\"{Path.Combine(appDir, SetupExe)}\" /uninstall");
                key.SetValue("QuietUninstallString", $"\"{Path.Combine(appDir, SetupExe)}\" /uninstall /silent");
                key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                key.SetValue("EstimatedSize", (int)Math.Max(1, sizeBytes / 1024), RegistryValueKind.DWord);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                log($"Registered in Apps & Features ({scope})");
                // 老版本（1.7.1 及以前）把卸载项写在 HKCU，后来改成 HKLM。
                // 升级安装只写 HKLM 会留下旧项，「应用和功能」里就出现两个 MyPanel。
                // 哪一级写成功，就把另一级的历史条目删掉，保证任何时刻只有一处登记。
                var stale = ReferenceEquals(root, Registry.LocalMachine) ? Registry.CurrentUser : Registry.LocalMachine;
                try
                {
                    stale.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
                    log("Removed stale duplicate uninstall entry");
                }
                catch (Exception ex) { log($"Failed to remove stale uninstall entry (non-fatal): {ex.Message}"); }
                return;
            }
            catch (Exception ex)
            {
                log($"Failed to register in Apps & Features ({scope}): {ex.Message}");
            }
        }
    }

    private static void TryDelete(string path, Action<string> log)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { log($"Failed to delete {Path.GetFileName(path)}: {ex.Message}"); }
    }

    private static void TryDeleteDir(string path, Action<string> log)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) { log($"Failed to delete folder {Path.GetFileName(path)}: {ex.Message}"); }
    }

    private static void ScheduleSelfCleanup(string dir)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe",
                $"/c ping -n 3 127.0.0.1 > nul & rd /s /q \"{dir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
        }
        catch { /* 清理失败不影响卸载结果 */ }
    }

    public static void LogToFile(string message)
    {
        try
        {
            message = L.En(message);
            var file = Path.Combine(Path.GetTempPath(), "MyPanelSetup.log");
            File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { /* 忽略 */ }
    }
}

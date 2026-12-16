using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using MyPanel.Core.Engine;
using MyPanel.Localization;

namespace MyPanel.Setup;

/// <summary>
/// 卸载 MyPanel 时清理用户级（HKCU\Environment）与系统级（HKLM\...\Environment）PATH。
/// 面板安装语言运行时会同时写这两个作用域，卸载若只删目录不删 PATH，就会留下一堆指向已删除
/// 目录的死链。这里只移除安装目录内（以及 panel.json 里登记过）的条目，用户原有路径一律不动，
/// 并保留 PATH 原本的 REG_SZ / REG_EXPAND_SZ 类型。系统级写入需要管理员权限，
/// 未提权时启动一个提权子进程完成。
/// </summary>
public static class EnvironmentPathCleanup
{
    /// <summary>提权子进程参数（必须在创建窗口、判断单实例之前处理）。</summary>
    public const string CleanArgument = "--clean-machine-path";

    private const string UserSubKey = "Environment";
    private const string MachineSubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    private enum ScopeResult { Unchanged, Done, Failed }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, int msg, IntPtr wParam, string lParam,
        int flags, int timeout, out IntPtr result);

    private static string SubKeyOf(RegistryHive hive) =>
        hive == RegistryHive.LocalMachine ? MachineSubKey : UserSubKey;

    private sealed record CleanupPlan(
        IReadOnlyList<string> UnderRoots, IReadOnlyList<string> ExactDirs, IReadOnlyList<string> PreserveRoots);

    /// <summary>
    /// 卸载主流程入口：清理两个作用域的 PATH，失败原因写进卸载日志。
    /// <paramref name="keepRuntime"/> 为真时（默认卸载），安装目录下的 runtime 会被保留，
    /// 写进 PATH 的运行时目录必须一起留下，否则用户装好的 PHP / Node 等还能用文件却不在 PATH 里。
    /// </summary>
    public static void Cleanup(string installDir, Action<string> log, bool keepRuntime = false)
    {
        var plan = BuildPlan(installDir, keepRuntime);
        var user = CleanScope(RegistryHive.CurrentUser, plan);

        // 先判断系统 PATH 里是否真的有需要删的条目，避免每次卸载都白弹一次 UAC
        var machineCurrent = ReadPath(RegistryHive.LocalMachine) ?? "";
        var machineNeeded = PathEntries.Clean(machineCurrent, plan.UnderRoots, plan.ExactDirs,
            plan.PreserveRoots) != machineCurrent;
        var machine = machineNeeded
            ? CleanScope(RegistryHive.LocalMachine, plan)
            : ScopeResult.Unchanged;
        if (machine == ScopeResult.Failed)
            machine = CleanMachineElevated(plan, log) ? ScopeResult.Done : ScopeResult.Failed;

        Broadcast();
        if (machine == ScopeResult.Failed)
            log("User PATH cleaned; system PATH not cleaned (admin rights required). Re-run the uninstaller as administrator or remove the remaining entries manually.");
        else if (user == ScopeResult.Done || machine == ScopeResult.Done)
            log("Removed MyPanel runtime entries from user and system PATH.");
        else
            log("No MyPanel entries found in PATH.");
    }

    /// <summary>提权子进程入口：只处理系统级 PATH，返回进程退出码。</summary>
    public static int ApplyMachineFromFile(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var plan = PlanFromJson(doc.RootElement);
            var result = CleanScope(RegistryHive.LocalMachine, plan);
            Broadcast();
            return result == ScopeResult.Failed ? 2 : 0;
        }
        catch { return 2; }
    }

    private static CleanupPlan BuildPlan(string installDir, bool keepRuntime)
    {
        var under = new List<string> { Path.GetFullPath(installDir) };

        // 1.6.x 之前的数据目录在用户 AppData，老版本可能往 PATH 里写过那里的运行时
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyPanel");
        if (!string.IsNullOrWhiteSpace(legacy)) under.Add(Path.GetFullPath(legacy));

        // 默认卸载保留 runtime 目录：目录没删，写进 PATH 的运行时条目也要留着
        var preserve = new List<string>();
        if (keepRuntime) preserve.Add(Path.Combine(Path.GetFullPath(installDir), "runtime"));

        // 导入的本机运行时不在安装目录下，只按「完全相等」移除，不牵连同目录的其它条目
        var exact = RegisteredDirs(Path.Combine(installDir, "panel.json"));
        return new CleanupPlan(under, exact, preserve);
    }

    /// <summary>读取 panel.json 里登记过的运行时目录；文件不存在或格式异常时静默跳过。</summary>
    private static List<string> RegisteredDirs(string configFile)
    {
        var dirs = new List<string>();
        if (!File.Exists(configFile)) return dirs;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configFile));
            if (!TryProperty(doc.RootElement, "Runtimes", out var runtimes) ||
                runtimes.ValueKind != JsonValueKind.Array) return dirs;

            foreach (var item in runtimes.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (TryProperty(item, "InstallPath", out var install) &&
                    install.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(install.GetString()))
                    dirs.Add(install.GetString()!);
                if (TryProperty(item, "ExecutablePath", out var exe) &&
                    exe.ValueKind == JsonValueKind.String)
                {
                    var dir = Path.GetDirectoryName(exe.GetString() ?? "");
                    if (!string.IsNullOrWhiteSpace(dir)) dirs.Add(dir!);
                }
            }
        }
        catch { /* 配置损坏不影响按安装目录清理 */ }
        return dirs;
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ReadPath(RegistryHive hive)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.OpenSubKey(SubKeyOf(hive), writable: false);
            // 必须读原始值：GetValue 默认展开 %SystemRoot% 之类变量，写回会把用户 PATH 固化
            return key?.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        }
        catch { return null; }
    }

    private static ScopeResult CleanScope(RegistryHive hive, CleanupPlan plan)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.OpenSubKey(SubKeyOf(hive), writable: true);
            if (key is null) return ScopeResult.Failed;

            var current = key.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
            var cleaned = PathEntries.Clean(current, plan.UnderRoots, plan.ExactDirs, plan.PreserveRoots);
            if (string.Equals(cleaned, current, StringComparison.Ordinal)) return ScopeResult.Unchanged;

            // 原来是 REG_EXPAND_SZ 就继续用 REG_EXPAND_SZ，别把 %SystemRoot% 之类固化掉
            var kind = RegistryValueKind.ExpandString;
            try { kind = key.GetValueKind("Path"); } catch { }
            if (kind != RegistryValueKind.String && kind != RegistryValueKind.ExpandString)
                kind = RegistryValueKind.ExpandString;
            key.SetValue("Path", cleaned, kind);
            return ScopeResult.Done;
        }
        catch { return ScopeResult.Failed; }
    }

    private static bool CleanMachineElevated(CleanupPlan plan, Action<string> log)
    {
        if (Environment.GetEnvironmentVariable("MYPANEL_NO_ELEVATE") is { Length: > 0 })
            return false;

        var temp = Path.Combine(Path.GetTempPath(), $"mypanel-clean-path-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new
            {
                under = plan.UnderRoots.ToArray(),
                exact = plan.ExactDirs.ToArray(),
                preserve = plan.PreserveRoots.ToArray()
            }));
            var exe = Environment.ProcessPath;
            if (exe is null || Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                var local = Path.Combine(AppContext.BaseDirectory, SetupEngine.SetupExe);
                if (File.Exists(local)) exe = local;
            }
            if (exe is null) return false;

            var psi = new ProcessStartInfo(exe, $"{CleanArgument} \"{temp}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var process = Process.Start(psi);
            if (process is null) return false;
            if (!process.WaitForExit(120000))
            {
                try { process.Kill(true); } catch { }
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            log("Elevation cancelled (user environment variables were still cleaned).");
            return false;
        }
        catch (Exception ex)
        {
            log("Failed to clean system environment variables: " + ex.Message);
            return false;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static CleanupPlan PlanFromJson(JsonElement root)
    {
        var under = new List<string>();
        var exact = new List<string>();
        var preserve = new List<string>();
        if (TryProperty(root, "under", out var underNode) && underNode.ValueKind == JsonValueKind.Array)
            foreach (var item in underNode.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    under.Add(item.GetString()!);
        if (TryProperty(root, "exact", out var exactNode) && exactNode.ValueKind == JsonValueKind.Array)
            foreach (var item in exactNode.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    exact.Add(item.GetString()!);
        if (TryProperty(root, "preserve", out var keepNode) && keepNode.ValueKind == JsonValueKind.Array)
            foreach (var item in keepNode.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    preserve.Add(item.GetString()!);
        return new CleanupPlan(under, exact, preserve);
    }

    /// <summary>通知系统环境变量已变化，新开的终端才会拿到新的 PATH。</summary>
    public static void Broadcast()
    {
        try
        {
            SendMessageTimeoutW(new IntPtr(0xFFFF), 0x001A /* WM_SETTINGCHANGE */, IntPtr.Zero, "Environment",
                0x0002 /* SMTO_ABORTIFHUNG */, 1500, out _);
        }
        catch { /* 通知失败不影响写入本身 */ }
    }
}

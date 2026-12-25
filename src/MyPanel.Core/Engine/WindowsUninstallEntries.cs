using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;

namespace MyPanel.Core.Engine;

/// <summary>Windows「卸载或更改程序」列表中的一项。</summary>
public sealed record WindowsUninstallEntry(
    string Hive,
    string View,
    string SubKey,
    string DisplayName = "",
    string? UninstallString = null,
    string? QuietUninstallString = null,
    string? DisplayIcon = null,
    string? InstallLocation = null)
{
    public string Id => $"{Hive}:{View}:{SubKey}";
}

/// <summary>
/// 卸载面板安装的应用时，同步清理 Windows「卸载或更改程序」里的注册表项：
/// 优先调用官方卸载程序静默卸载，再兜底删除残留的 Uninstall 键。
/// 只处理与本次卸载实例路径精确匹配的条目，不碰用户本机独立安装的软件。
/// </summary>
public static class WindowsUninstallEntries
{
    private static readonly (RegistryHive Hive, RegistryView View, string Root)[] Roots =
    [
        (RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.LocalMachine, RegistryView.Registry32, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
    ];

    private static readonly Regex ExePathPattern = new(
        @"""([^""]+\.exe)""|([A-Za-z]:\\[^""\r\n]*?\.exe)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] ToolNames = RuntimeCatalog.All
        .Where(d => d.Category == RuntimeCategory.Tool)
        .Select(d => d.Name)
        .ToArray();

    /// <summary>采集当前控制面板卸载列表快照。</summary>
    public static List<WindowsUninstallEntry> Snapshot()
    {
        var result = new List<WindowsUninstallEntry>();
        foreach (var (hive, view, root) in Roots)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var parent = baseKey.OpenSubKey(root);
                if (parent is null) continue;
                foreach (var name in parent.GetSubKeyNames())
                {
                    try
                    {
                        using var key = parent.OpenSubKey(name);
                        if (key is null) continue;
                        result.Add(new WindowsUninstallEntry(
                            hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM",
                            view == RegistryView.Registry64 ? "64" : "32",
                            root + "\\" + name,
                            Str(key, "DisplayName") ?? "",
                            Str(key, "UninstallString"),
                            Str(key, "QuietUninstallString"),
                            Str(key, "DisplayIcon"),
                            Str(key, "InstallLocation")));
                    }
                    catch (Exception ex)
                    {
                        PanelLog.Warn($"Failed to read uninstall key {root}\\{name}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                PanelLog.Warn($"Failed to enumerate uninstall root {hive}\\{view}: {ex.Message}");
            }
        }
        return result;
    }

    /// <summary>两次快照之间新增的卸载列表项（即本次安装写入的条目）。</summary>
    public static List<WindowsUninstallEntry> Diff(
        IEnumerable<WindowsUninstallEntry> before,
        IEnumerable<WindowsUninstallEntry> after)
    {
        var known = new HashSet<string>(before.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
        return after.Where(x => !known.Contains(x.Id)).ToList();
    }

    /// <summary>按 Id 找回已记录的卸载列表项。</summary>
    public static List<WindowsUninstallEntry> ByIds(IEnumerable<string> ids)
    {
        var wanted = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        return wanted.Count == 0 ? [] : Snapshot().Where(x => wanted.Contains(x.Id)).ToList();
    }

    /// <summary>按安装目录 / 可执行文件精准匹配卸载列表项。</summary>
    public static List<WindowsUninstallEntry> FindMatching(string installPath, string? executablePath = null)
    {
        if (string.IsNullOrWhiteSpace(installPath)) return [];
        string installFull;
        try { installFull = Path.GetFullPath(installPath).TrimEnd('\\'); }
        catch { return []; }
        var exeFull = SafeFullPath(executablePath);

        var matched = new List<WindowsUninstallEntry>();
        foreach (var entry in Snapshot())
        {
            foreach (var path in ExtractPaths(entry))
            {
                if (IsSameOrUnder(path, installFull) ||
                    (exeFull is not null && string.Equals(path, exeFull, StringComparison.OrdinalIgnoreCase)))
                {
                    matched.Add(entry);
                    break;
                }
            }
        }
        return matched;
    }

    /// <summary>清理指向面板运行时目录但目录已不存在的历史残留条目（不运行卸载程序）。</summary>
    public static int CleanupStaleUnder(string runtimesRoot)
    {
        if (string.IsNullOrWhiteSpace(runtimesRoot)) return 0;
        var root = Path.GetFullPath(runtimesRoot).TrimEnd('\\');
        var removed = 0;
        foreach (var entry in Snapshot())
        {
            try
            {
                var paths = ExtractPaths(entry).ToList();
                if (paths.Count == 0) continue;
                // 路径指向面板运行时目录，或显示名属于面板管理的工具软件
                var underPanel = paths.Any(p => IsSameOrUnder(p, root));
                var knownTool = ToolNames.Any(n =>
                    entry.DisplayName.Contains(n, StringComparison.OrdinalIgnoreCase));
                if (!underPanel && !knownTool) continue;
                // 目录/文件仍在，或官方卸载器还在：不认为是残留，避免误删用户本机安装的软件
                if (paths.Any(p => Directory.Exists(p) || File.Exists(p))) continue;
                if (UninstallerPath(entry) is { } uninstaller && File.Exists(uninstaller)) continue;
                if (DeleteEntry(entry)) removed++;
            }
            catch (Exception ex)
            {
                PanelLog.Warn($"Failed to clean stale uninstall entry {entry.Id}: {ex.Message}");
            }
        }
        return removed;
    }

    /// <summary>清理匹配到的条目：先调用官方静默卸载器，再删除仍残留的注册表键。</summary>
    public static int Cleanup(IEnumerable<WindowsUninstallEntry> entries)
    {
        var cleaned = 0;
        foreach (var entry in entries.DistinctBy(x => x.Id, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                TryRunQuietUninstaller(entry);
                if (EntryExists(entry) && DeleteEntry(entry)) cleaned++;
                else if (!EntryExists(entry)) cleaned++;
            }
            catch (Exception ex)
            {
                PanelLog.Warn($"Failed to clean uninstall entry {entry.Id}: {ex.Message}");
            }
        }
        return cleaned;
    }

    private static string? Str(RegistryKey key, string name) =>
        key.GetValue(name) is string s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string? SafeFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path).TrimEnd('\\'); }
        catch { return null; }
    }

    /// <summary>从卸载注册表项里提取所有可判定的安装路径。</summary>
    public static IEnumerable<string> ExtractPaths(WindowsUninstallEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.DisplayIcon))
        {
            var icon = entry.DisplayIcon;
            var comma = icon.LastIndexOf(',');
            if (comma > 0 && int.TryParse(icon[(comma + 1)..].Trim(), out _))
                icon = icon[..comma];
            if (SafeFullPath(icon.Trim()) is { } p) yield return p;
        }
        if (!string.IsNullOrWhiteSpace(entry.InstallLocation) &&
            SafeFullPath(entry.InstallLocation.Trim()) is { } loc)
            yield return loc;
        foreach (var cmd in new[] { entry.QuietUninstallString, entry.UninstallString })
        {
            if (string.IsNullOrWhiteSpace(cmd)) continue;
            foreach (Match m in ExePathPattern.Matches(cmd))
            {
                var exe = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                if (SafeFullPath(exe) is { } p) yield return p;
            }
        }
    }

    private static bool IsSameOrUnder(string path, string root) =>
        string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

    private static string? UninstallerPath(WindowsUninstallEntry entry)
    {
        foreach (var cmd in new[] { entry.QuietUninstallString, entry.UninstallString })
        {
            if (string.IsNullOrWhiteSpace(cmd)) continue;
            var m = ExePathPattern.Match(cmd);
            if (!m.Success) continue;
            var exe = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            return SafeFullPath(exe);
        }
        return null;
    }

    private static void TryRunQuietUninstaller(WindowsUninstallEntry entry)
    {
        var exe = UninstallerPath(entry);
        if (exe is null || !File.Exists(exe)) return;
        var name = Path.GetFileName(exe);
        // 只调用 Inno Setup / NSIS 的官方卸载器（unins000.exe / Uninstall.exe），
        // MsiExec 等系统级命令不在此执行，只清理对应的注册表项。
        if (!name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) &&
            !name.StartsWith("uninstall", StringComparison.OrdinalIgnoreCase))
            return;
        var kind = RuntimeManager.DetectInstallerKind(exe);
        if (kind == RuntimeManager.InstallerKind.Unknown) return;

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Path.GetTempPath(),
            CreateNoWindow = true,
            UseShellExecute = false
        };
        if (kind == RuntimeManager.InstallerKind.Inno)
        {
            foreach (var arg in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART" })
                psi.ArgumentList.Add(arg);
        }
        else if (kind == RuntimeManager.InstallerKind.Nsis)
        {
            psi.ArgumentList.Add("/S");
        }
        using var proc = Process.Start(psi);
        if (proc is null) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { proc.WaitForExitAsync(cts.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static bool EntryExists(WindowsUninstallEntry entry)
    {
        try
        {
            var (hive, view) = ParseHiveView(entry);
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(entry.SubKey);
            return key is not null;
        }
        catch { return false; }
    }

    private static bool DeleteEntry(WindowsUninstallEntry entry)
    {
        try
        {
            var (hive, view) = ParseHiveView(entry);
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            baseKey.DeleteSubKeyTree(entry.SubKey, throwOnMissingSubKey: false);
            PanelLog.Info($"Removed Windows uninstall entry: {entry.Id} ({entry.DisplayName})");
            return true;
        }
        catch (Exception ex)
        {
            PanelLog.Warn($"Failed to delete uninstall key {entry.Id}: {ex.Message}");
            return false;
        }
    }

    private static (RegistryHive Hive, RegistryView View) ParseHiveView(WindowsUninstallEntry entry) =>
        (entry.Hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase)
            ? RegistryHive.CurrentUser : RegistryHive.LocalMachine,
         entry.View == "32" ? RegistryView.Registry32 : RegistryView.Registry64);
}

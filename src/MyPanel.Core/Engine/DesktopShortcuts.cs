using System.Reflection;
using System.Runtime.InteropServices;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;

namespace MyPanel.Core.Engine;

/// <summary>
/// 桌面快捷方式管理：编辑器与 Agent 工具安装后自动在桌面创建快捷方式，
/// 卸载删除时连同安装器自己创建的桌面快捷方式一起清理。
/// 使用系统自带的 WScript.Shell（零第三方依赖），创建失败只记日志，不阻断安装。
/// </summary>
public static class DesktopShortcuts
{
    /// <summary>桌面快捷方式文件名：用工具显示名，如「Cursor.lnk」。</summary>
    public static string ShortcutFileName(RuntimeDescriptor descriptor)
    {
        var name = string.IsNullOrWhiteSpace(descriptor.Name) ? descriptor.Kind.ToString() : descriptor.Name;
        foreach (var ch in Path.GetInvalidFileNameChars())
            name = name.Replace(ch, '_');
        return name.Trim() + ".lnk";
    }

    /// <summary>快捷方式候选路径：优先当前用户桌面，其次公共桌面。</summary>
    public static IReadOnlyList<string> ShortcutPaths(RuntimeDescriptor descriptor)
    {
        var file = ShortcutFileName(descriptor);
        var dirs = new List<string>();
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(desktop)) dirs.Add(desktop);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        if (!string.IsNullOrWhiteSpace(common) && !dirs.Contains(common, StringComparer.OrdinalIgnoreCase))
            dirs.Add(common);
        return dirs.Select(d => Path.Combine(d, file)).ToList();
    }

    /// <summary>为已安装的编辑器 / Agent 工具创建桌面快捷方式；未标记的工具直接跳过。</summary>
    public static string? Create(RuntimeInstance instance)
    {
        var descriptor = RuntimeCatalog.Get(instance.Kind);
        if (!descriptor.CreateDesktopShortcut) return null;
        var target = instance.ExecutablePath;
        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
        {
            PanelLog.Warn($"Skip desktop shortcut: executable not found for {descriptor.Name}");
            return null;
        }

        var workDir = Path.GetDirectoryName(target) ?? instance.InstallPath;
        var icon = target;
        foreach (var lnk in ShortcutPaths(descriptor))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(lnk)!);
                WriteShortcut(lnk, target, workDir, descriptor.Name, icon);
                PanelLog.Info($"Created desktop shortcut: {lnk} -> {target}");
                return lnk;
            }
            catch (Exception ex)
            {
                PanelLog.Warn($"Failed to create desktop shortcut {lnk}: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>
    /// 删除该工具在桌面上的快捷方式：既删面板自己创建的同名快捷方式，
    /// 也扫描桌面上所有指向该工具可执行文件 / 安装目录的快捷方式（安装器自动创建的那种）。
    /// </summary>
    public static int Remove(RuntimeInstance instance)
    {
        var descriptor = RuntimeCatalog.Get(instance.Kind);
        if (!descriptor.CreateDesktopShortcut) return 0;

        var removed = 0;
        var desktopDirs = new List<string>();
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop)) desktopDirs.Add(desktop);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        if (!string.IsNullOrWhiteSpace(common) && Directory.Exists(common) &&
            !desktopDirs.Contains(common, StringComparer.OrdinalIgnoreCase))
            desktopDirs.Add(common);

        // 1) 面板自己创建的同名快捷方式
        foreach (var lnk in ShortcutPaths(descriptor))
        {
            if (TryDelete(lnk)) removed++;
        }

        // 2) 安装器创建的快捷方式：按目标 exe / 安装目录匹配
        var exe = instance.ExecutablePath;
        var root = instance.InstallPath;
        foreach (var dir in desktopDirs)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.lnk"); }
            catch (Exception ex)
            {
                PanelLog.Warn($"Failed to scan desktop shortcuts in {dir}: {ex.Message}");
                continue;
            }
            foreach (var lnk in files)
            {
                var target = ReadTarget(lnk);
                if (string.IsNullOrWhiteSpace(target)) continue;
                var matchExe = !string.IsNullOrWhiteSpace(exe) &&
                               target.Equals(exe, StringComparison.OrdinalIgnoreCase);
                var matchRoot = !string.IsNullOrWhiteSpace(root) &&
                                target.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
                if (!matchExe && !matchRoot) continue;
                if (TryDelete(lnk)) removed++;
            }
        }
        if (removed > 0) PanelLog.Info($"Removed {removed} desktop shortcut(s) for {instance.DisplayName}");
        return removed;
    }

    private static bool TryDelete(string lnk)
    {
        try
        {
            if (!File.Exists(lnk)) return false;
            File.Delete(lnk);
            return true;
        }
        catch (Exception ex)
        {
            PanelLog.Warn($"Failed to delete desktop shortcut {lnk}: {ex.Message}");
            return false;
        }
    }

    private static object CreateShell() =>
        Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")
                                  ?? throw new InvalidOperationException("WScript.Shell is unavailable"))
        ?? throw new InvalidOperationException("Failed to create WScript.Shell");

    private static void WriteShortcut(string lnk, string target, string workDir, string description, string icon)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = CreateShell();
            var shellType = shell.GetType();
            shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                new object[] { lnk }) ?? throw new InvalidOperationException("CreateShortcut returned null");
            var scType = shortcut.GetType();
            scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { target });
            scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut,
                new object[] { workDir });
            scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
            scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut,
                new object[] { icon + ",0" });
            scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        finally
        {
            Release(shortcut);
            Release(shell);
        }
    }

    private static string? ReadTarget(string lnk)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = CreateShell();
            shortcut = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                new object[] { lnk });
            if (shortcut is null) return null;
            return shortcut.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null)
                as string;
        }
        catch
        {
            return null;
        }
        finally
        {
            Release(shortcut);
            Release(shell);
        }
    }

    private static void Release(object? com)
    {
        if (com is null) return;
        try
        {
            if (Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com);
        }
        catch { /* 释放失败不影响结果 */ }
    }
}

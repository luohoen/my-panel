using System.Diagnostics;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;

namespace MyPanel.Core.Engine;

/// <summary>桌面类工具（如 DBX）的启动与依赖检查。</summary>
public static class ToolLauncher
{
    /// <summary>工具的数据目录：&lt;数据根&gt;\tools\&lt;folder&gt;。</summary>
    public static string DataDir(PanelPaths paths, RuntimeKind kind)
    {
        var d = RuntimeCatalog.Get(kind);
        var folder = string.IsNullOrWhiteSpace(d.ToolDataFolder)
            ? kind.ToString().ToLowerInvariant()
            : d.ToolDataFolder;
        return Path.Combine(paths.Root, "tools", folder);
    }

    /// <summary>启动桌面工具，并把面板数据目录通过约定的环境变量传给工具。</summary>
    public static (bool Ok, string Message) Launch(RuntimeInstance instance, PanelPaths paths)
    {
        var d = RuntimeCatalog.Get(instance.Kind);
        if (!d.DesktopApp)
            return (false, $"{d.Name} 不是桌面工具");
        if (!File.Exists(instance.ExecutablePath))
            return (false, $"未找到 {Path.GetFileName(instance.ExecutablePath)}，请重新安装 {d.Name}");

        var psi = new ProcessStartInfo(instance.ExecutablePath)
        {
            WorkingDirectory = Path.GetDirectoryName(instance.ExecutablePath) ?? paths.Root,
            UseShellExecute = false
        };
        if (!string.IsNullOrWhiteSpace(d.ToolDataEnv) && !string.IsNullOrWhiteSpace(d.ToolDataFolder))
        {
            var dataDir = DataDir(paths, instance.Kind);
            Directory.CreateDirectory(dataDir);
            psi.Environment[d.ToolDataEnv] = dataDir;
        }

        try
        {
            var process = Process.Start(psi);
            if (process is null) return (false, $"{d.Name} 启动失败");
            PanelLog.Info($"Launched tool {instance.DisplayName} (PID {process.Id})");
            var hint = IsWebView2Installed()
                ? ""
                : "；未检测到 WebView2 运行时，若窗口打不开请先安装 https://go.microsoft.com/fwlink/p/?LinkId=2124703";
            return (true, $"{d.Name} 已启动，PID {process.Id}{hint}");
        }
        catch (Exception ex)
        {
            PanelLog.Error($"Failed to start {d.Name}", ex);
            return (false, $"{d.Name} 启动失败：{ex.Message}");
        }
    }

    /// <summary>检测 Microsoft Edge WebView2 运行时（Tauri / Electron 类工具依赖）。</summary>
    public static bool IsWebView2Installed()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft", "EdgeWebView", "Application"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Microsoft", "EdgeWebView", "Application"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "EdgeWebView", "Application")
        };
        foreach (var root in roots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                if (Directory.EnumerateDirectories(root).Any(x =>
                        File.Exists(Path.Combine(x, "msedgewebview2.exe"))))
                    return true;
            }
            catch { /* 权限不足时忽略 */ }
        }
        return false;
    }
}

/// <summary>
/// VS Code 定位：优先用面板安装的便携版，其次找系统已安装的版本（含 code.cmd）。
/// 网站列表只有在检测到 VS Code 时才显示「VS Code」按钮。
/// </summary>
public static class VsCodeLocator
{
    private static readonly string[] CommonDirectories =
    [
        @"%LOCALAPPDATA%\Programs\Microsoft VS Code",
        @"%ProgramFiles%\Microsoft VS Code",
        @"%ProgramFiles(x86)%\Microsoft VS Code",
        @"%LOCALAPPDATA%\Programs\Microsoft VS Code Insiders",
        @"%USERPROFILE%\.vscode"
    ];

    public static string? Resolve(PanelEngine engine)
    {
        // 面板安装 / 导入的 VS Code：优先当前默认版本，没有再退回任意可用版本
        var instance = engine.Runtimes.Resolve(RuntimeKind.VsCode);
        if (instance is not null && File.Exists(instance.ExecutablePath)) return instance.ExecutablePath;
        instance = engine.Runtimes.Installed
            .FirstOrDefault(r => r.Kind == RuntimeKind.VsCode && File.Exists(r.ExecutablePath));
        if (instance is not null) return instance.ExecutablePath;

        foreach (var raw in CommonDirectories)
        {
            var dir = Environment.ExpandEnvironmentVariables(raw);
            var exe = Path.Combine(dir, "Code.exe");
            if (File.Exists(exe)) return exe;
        }

        // 系统安装版会把 bin\code.cmd 加进 PATH
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string dir;
            try { dir = entry.Trim().Trim('"'); } catch { continue; }
            if (dir.Length == 0) continue;
            var exe = Path.Combine(dir, "Code.exe");
            if (File.Exists(exe)) return exe;
            var cmd = Path.Combine(dir, "code.cmd");
            if (File.Exists(cmd)) return cmd;
            var code = Path.Combine(dir, "code");
            if (File.Exists(code)) return code;
        }
        return null;
    }

    /// <summary>用找到的 VS Code 打开某个站点目录。</summary>
    public static (bool Ok, string Message) OpenFolder(string? vsCodeExe, string folder)
    {
        if (string.IsNullOrWhiteSpace(vsCodeExe) || !File.Exists(vsCodeExe))
            return (false, "未检测到 VS Code，可先在「运行环境 → 工具软件」安装，或安装系统版 VS Code");
        if (!Directory.Exists(folder))
            return (false, $"站点目录不存在：{folder}");

        try
        {
            var psi = new ProcessStartInfo(vsCodeExe)
            {
                Arguments = "\"" + folder + "\"",
                WorkingDirectory = Path.GetDirectoryName(vsCodeExe) ?? folder,
                UseShellExecute = true
            };
            var process = Process.Start(psi);
            if (process is null) return (false, "VS Code 启动失败");
            PanelLog.Info($"Opened site folder with VS Code: {folder}");
            return (true, $"已用 VS Code 打开 {folder}");
        }
        catch (Exception ex)
        {
            return (false, $"VS Code 启动失败：{ex.Message}");
        }
    }
}

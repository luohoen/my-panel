using System.Windows;
using MyPanel.Localization;

namespace MyPanel.Setup;

public partial class App : Application
{
    private void Application_Startup(object sender, StartupEventArgs e)
    {
        // 安装器语言：已安装面板里用户手动选过语言就沿用，否则按系统 UI 语言（中文系统中文，其余英文）。
        L.Apply(SetupEngine.ConfiguredLanguage());
        var args = e.Args;

        // 提权辅助进程：只清理系统级 PATH，处理完立刻退出，不显示任何窗口
        if (args.Length >= 2 && args[0].Equals(EnvironmentPathCleanup.CleanArgument,
                StringComparison.OrdinalIgnoreCase))
        {
            Shutdown(EnvironmentPathCleanup.ApplyMachineFromFile(args[1]));
            return;
        }

        var silent = HasFlag(args, "/silent", "/s", "-s", "--silent");
        var uninstall = HasFlag(args, "/uninstall", "--uninstall");
        var removeData = HasFlag(args, "/removedata");
        var dir = GetOption(args, "/dir=");
        var desktop = !HasFlag(args, "/nodesktop");
        var startMenu = !HasFlag(args, "/nostartmenu");

        if (!silent)
        {
            var window = new SetupWindow(uninstall, removeData,
                string.IsNullOrWhiteSpace(dir) ? SetupEngine.InstalledDir ?? SetupEngine.DefaultInstallDir : dir!,
                desktop, startMenu);
            window.Closed += (_, _) => Shutdown();
            MainWindow = window;
            window.Show();
            return;
        }

        // 静默模式（供脚本 / 自动化调用）：不开窗口，返回码 0 = 成功
        var target = string.IsNullOrWhiteSpace(dir)
            ? SetupEngine.InstalledDir ?? SetupEngine.DefaultInstallDir
            : dir!;
        SetupEngine.LogToFile((uninstall ? "Silent uninstall: " : "Silent install: ") + target);

        if (!SetupEngine.CanWriteDirectory(target, out var reason))
        {
            if (!SetupEngine.IsElevated)
            {
                SetupEngine.LogToFile("Target folder not writable; trying elevation: " + reason);
                var relaunched = SetupEngine.RelaunchElevated(string.Join(' ', args));
                Shutdown(relaunched ? 3 : 1);
                return;
            }
            SetupEngine.LogToFile("Target folder not writable: " + reason);
            Shutdown(1);
            return;
        }

        try
        {
            if (uninstall) SetupEngine.Uninstall(target, removeData, m => SetupEngine.LogToFile("  " + m));
            else SetupEngine.Install(target, desktop, startMenu, m => SetupEngine.LogToFile("  " + m));
            // 客户端「检查更新」会带 /restart 调用：装完直接把面板重新拉起来
            if (!uninstall && HasFlag(args, "/restart", "--restart"))
            {
                try { SetupEngine.LaunchInstalled(target); }
                catch (Exception ex) { SetupEngine.LogToFile("Auto-restart failed: " + ex.Message); }
            }
            Shutdown(0);
        }
        catch (Exception ex)
        {
            SetupEngine.LogToFile("Failed: " + ex);
            // 客户端「检查更新」走的是 /silent /restart：以前失败只写临时日志、不弹任何窗口，
            // 面板已经退出、新版本又没装上，用户只能看到「更新装完没效果」。
            // 现在失败时把面板拉回来并给出可操作的中文提示；脚本调用的纯静默安装不弹窗。
            if (silent && !uninstall && HasFlag(args, "/restart", "--restart"))
                ReportUpdateFailure(ex);
            Shutdown(1);
        }
    }

    private static void ReportUpdateFailure(Exception ex)
    {
        var setup = Environment.ProcessPath;
        var ask = MessageBox.Show(
            L.T("更新安装失败，程序文件可能正被占用，当前版本没有被改动。\n\n")
            + L.T(ex.Message) + "\n\n"
            + L.T("建议：关闭其它占用安装目录的程序，然后重新运行安装程序。\n")
            + L.T("现在直接打开安装向导手动安装吗？"),
            L.T("MyPanel 更新"), MessageBoxButton.YesNo, MessageBoxImage.Error);
        if (ask == MessageBoxResult.Yes && !string.IsNullOrWhiteSpace(setup))
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(setup) { UseShellExecute = true }); }
            catch (Exception startEx) { SetupEngine.LogToFile("Failed to open setup wizard: " + startEx.Message); }
            return;
        }
        try { SetupEngine.LaunchInstalled(SetupEngine.InstalledDir ?? SetupEngine.DefaultInstallDir); }
        catch (Exception launchEx) { SetupEngine.LogToFile("Failed to relaunch panel after failure: " + launchEx.Message); }
    }

    private static bool HasFlag(string[] args, params string[] names) =>
        args.Any(a => names.Any(n => a.Equals(n, StringComparison.OrdinalIgnoreCase)));

    private static string? GetOption(string[] args, string prefix) =>
        args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..];
}

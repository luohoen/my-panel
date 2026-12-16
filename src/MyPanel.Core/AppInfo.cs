using System.Reflection;

namespace MyPanel.Core;

/// <summary>
/// 全局版本信息。版本号统一由 Directory.Build.props 的 &lt;Version&gt; 决定，
/// 界面里只允许从这里取，避免各处写死后对不上。
/// </summary>
public static class AppInfo
{
    /// <summary>当前进程的入口程序集版本（取不到时回退到 MyPanel.Core 的版本）。</summary>
    public static Version Version { get; } =
        Assembly.GetEntryAssembly()?.GetName().Version
        ?? typeof(AppInfo).Assembly.GetName().Version
        ?? new Version(1, 0, 0);

    /// <summary>三段式版本号，如 1.4.0。</summary>
    public static string VersionText => Version.ToString(3);

    /// <summary>带 v 前缀的展示文本，如 v1.4.0。</summary>
    public static string Display => "v" + VersionText;
}

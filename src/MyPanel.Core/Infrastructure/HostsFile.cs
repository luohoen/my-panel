using System.Diagnostics;
using System.Net;
using System.Text;

namespace MyPanel.Core.Infrastructure;

public readonly record struct HostsResult(bool Ok, bool Changed, string Message);

/// <summary>
/// hosts 文件维护：只在自定义标记块内增删 127.0.0.1 域名，绝不改动用户其它内容。
/// 非管理员时通过自身 exe 以 runas 方式写入（会弹一次 UAC）。
/// </summary>
public static class HostsFile
{
    public const string Begin = "# ==== MyPanel: 以下域名由面板自动维护，删除站点时会同步移除 ====";
    public const string End = "# ==== MyPanel: end ====";

    /// <summary>用于提权写入的命令行参数。</summary>
    public const string ApplyArgument = "--apply-hosts";

    public static string HostsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                return new System.Security.Principal.WindowsPrincipal(identity)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    /// <summary>去重 + 过滤：忽略 localhost、IP 与端口。</summary>
    public static IReadOnlyList<string> NormalizeDomains(IEnumerable<string> raw)
    {
        var result = new List<string>();
        foreach (var item in raw)
        {
            var domain = (item ?? "").Trim().ToLowerInvariant();
            if (domain.Length == 0) continue;
            var colon = domain.IndexOf(':');
            if (colon > 0) domain = domain[..colon];
            if (domain is "localhost" or "*" or "127.0.0.1" or "::1") continue;
            if (IPAddress.TryParse(domain, out _)) continue;
            if (!result.Contains(domain)) result.Add(domain);
        }
        return result;
    }

    /// <summary>hosts 中当前由面板维护的域名。</summary>
    public static IReadOnlyList<string> ManagedDomains()
    {
        try
        {
            var text = File.ReadAllText(HostsPath);
            var block = ExtractBlock(text);
            return block.Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .Select(l => l.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "")
                .Where(l => l.Length > 0)
                .ToList();
        }
        catch { return []; }
    }

    /// <summary>把域名清单同步进 hosts（先移除旧块再写入新块）。</summary>
    public static HostsResult Sync(IEnumerable<string> domains, bool allowPrompt = true)
    {
        var wanted = NormalizeDomains(domains);
        try
        {
            var path = HostsPath;
            var original = File.Exists(path) ? File.ReadAllText(path) : "";
            var newText = Merge(original, wanted);

            if (string.Equals(ExtractBlock(original).TrimEnd(), ExtractBlock(newText).TrimEnd(), StringComparison.Ordinal))
                return new HostsResult(true, false, "hosts 已是最新");

            if (IsElevated)
            {
                File.WriteAllText(path, newText, new UTF8Encoding(false));
                PanelLog.Info($"Hosts updated: {string.Join(", ", wanted)}");
                return new HostsResult(true, true, wanted.Count == 0 ? "已从 hosts 移除面板域名" : $"已写入 hosts：{string.Join(", ", wanted)}");
            }

            // 启动时的静默同步不弹 UAC：只提示，等用户点「立即同步」或新建站点时再提权
            if (!allowPrompt)
                return new HostsResult(false, false, "hosts 待写入（需要管理员权限，可在「设置」点「立即同步」）");

            return ApplyElevated(newText, wanted);
        }
        catch (Exception ex)
        {
            PanelLog.Warn("Failed to sync hosts: " + ex.Message);
            return new HostsResult(false, false, "同步 hosts 失败：" + ex.Message);
        }
    }

    private static HostsResult ApplyElevated(string newText, IReadOnlyList<string> wanted)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"mypanel-hosts-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(temp, newText, new UTF8Encoding(false));
            var exe = Environment.ProcessPath;
            if (exe is null || Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                var local = Path.Combine(AppContext.BaseDirectory, "MyPanel.exe");
                if (File.Exists(local)) exe = local;
            }
            if (exe is null) return new HostsResult(false, false, "找不到可执行文件，无法写入 hosts");

            var psi = new ProcessStartInfo(exe, $"{ApplyArgument} \"{temp}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var process = Process.Start(psi);
            if (process is null) return new HostsResult(false, false, "无法启动提权进程");
            if (!process.WaitForExit(120000))
            {
                try { process.Kill(true); } catch { }
                return new HostsResult(false, false, "等待管理员授权超时，hosts 未更新");
            }
            if (process.ExitCode == 0)
            {
                PanelLog.Info($"Hosts updated (elevated): {string.Join(", ", wanted)}");
                return new HostsResult(true, true, wanted.Count == 0
                    ? "已从 hosts 移除面板域名"
                    : $"已写入 hosts：{string.Join(", ", wanted)}");
            }
            return new HostsResult(false, false, "写入 hosts 失败，请手动以管理员身份编辑 hosts 文件");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new HostsResult(false, false, "已取消管理员授权，hosts 未更新（域名仍可通过 localhost 访问）");
        }
        catch (Exception ex)
        {
            PanelLog.Warn("Failed to write hosts with elevation: " + ex.Message);
            return new HostsResult(false, false, "写入 hosts 失败：" + ex.Message);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    /// <summary>把托管块合并进给定的 hosts 文本（纯函数，不改真实文件，便于预览与测试）。</summary>
    public static string Merge(string original, IEnumerable<string> domains)
    {
        var wanted = NormalizeDomains(domains);
        var body = StripBlock(original).TrimEnd();
        return wanted.Count == 0
            ? body + Environment.NewLine
            : body + Environment.NewLine + Environment.NewLine + BuildBlock(wanted) + Environment.NewLine;
    }

    /// <summary>hosts 中会写入的托管块内容。</summary>
    public static string ManagedBlock(IEnumerable<string> domains) => BuildBlock(NormalizeDomains(domains));

    /// <summary>提权子进程入口：把准备好的内容覆盖到 hosts。</summary>
    public static int ApplyFromFile(string file)
    {
        try
        {
            var text = File.ReadAllText(file, Encoding.UTF8);
            File.WriteAllText(HostsPath, text, new UTF8Encoding(false));
            return 0;
        }
        catch
        {
            return 2;
        }
    }

    private static string BuildBlock(IReadOnlyList<string> domains)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Begin);
        foreach (var domain in domains) sb.AppendLine($"127.0.0.1\t{domain}");
        sb.AppendLine(End);
        return sb.ToString().TrimEnd();
    }

    private static string ExtractBlock(string text)
    {
        var start = text.IndexOf(Begin, StringComparison.Ordinal);
        if (start < 0) return "";
        var end = text.IndexOf(End, start, StringComparison.Ordinal);
        return end < 0 ? text[start..] : text[start..(end + End.Length)];
    }

    private static string StripBlock(string text)
    {
        var start = text.IndexOf(Begin, StringComparison.Ordinal);
        if (start < 0) return text;
        var end = text.IndexOf(End, start, StringComparison.Ordinal);
        if (end < 0) return text[..start];
        end += End.Length;
        while (end < text.Length && (text[end] == '\r' || text[end] == '\n')) end++;
        return text.Remove(start, end - start);
    }
}

using MyPanel.Core.Models;

namespace MyPanel.Core.Engine;

/// <summary>
/// 运行时版本比较与「兼容线」规则。
///
/// 兼容线取版本号的前两段（主版本.次版本），例如 PHP 8.4.27 的兼容线是 8.4，
/// 只允许升级到 8.4.x 内更高的补丁版本；8.4 → 8.5、Python 3.13 → 3.14 这类
/// 跨次版本/大版本的升级一律不提供，避免站点与扩展出现兼容问题。
/// 只有一段的版本（如 JDK 21）整段就是兼容线；0.x 的软件（如 DBX 0.6.65）
/// 兼容线是 0.6，符合 0.x 阶段 minor 之间互不兼容的惯例。
/// </summary>
public static class RuntimeVersionRules
{
    /// <summary>把 "v8.5.12-1" / "1.2.3-rc1" 解析成 [8,5,12]，遇到预发布后缀就停止。</summary>
    public static IReadOnlyList<int> Parse(string? version)
    {
        var numbers = new List<int>();
        if (string.IsNullOrWhiteSpace(version)) return numbers;

        var text = version.Trim().TrimStart('v', 'V');
        var current = 0;
        var hasDigit = false;
        foreach (var ch in text)
        {
            if (char.IsDigit(ch))
            {
                // 防止异常长的数字把 int 撑爆：保留前 9 位足够比较
                if (current < 100_000_000) current = current * 10 + (ch - '0');
                hasDigit = true;
            }
            else if (ch == '.')
            {
                if (!hasDigit) break;
                numbers.Add(current);
                current = 0;
                hasDigit = false;
            }
            else
            {
                break;   // -beta / -rc / -1 之类的后缀不参与比较
            }
        }
        if (hasDigit) numbers.Add(current);
        return numbers;
    }

    /// <summary>版本号比较：a &gt; b 返回正数，相等返回 0，a &lt; b 返回负数。</summary>
    public static int Compare(string? a, string? b)
    {
        var left = Parse(a);
        var right = Parse(b);
        var length = Math.Max(left.Count, right.Count);
        for (var i = 0; i < length; i++)
        {
            var x = i < left.Count ? left[i] : 0;
            var y = i < right.Count ? right[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    /// <summary>兼容线：主.次版本；只有一段时用整段。</summary>
    public static string CompatibilityLine(string? version)
    {
        var numbers = Parse(version);
        return numbers.Count switch
        {
            0 => "",
            1 => numbers[0].ToString(),
            _ => $"{numbers[0]}.{numbers[1]}"
        };
    }

    /// <summary>两个版本是否在同一条兼容线上（允许升级的前提）。</summary>
    public static bool IsCompatible(string? installed, string? candidate)
    {
        var line = CompatibilityLine(installed);
        return line.Length > 0 && line == CompatibilityLine(candidate);
    }

    /// <summary>在候选列表里找同一兼容线内、严格高于当前版本的最高版本；没有则返回 null。</summary>
    public static string? LatestCompatible(string? installed, IEnumerable<string>? candidates)
    {
        if (candidates is null) return null;
        string? best = null;
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (!IsCompatible(installed, candidate)) continue;
            if (Compare(candidate, installed) <= 0) continue;
            if (best is null || Compare(candidate, best) > 0) best = candidate.Trim();
        }
        return best;
    }

    /// <summary>
    /// 不限制兼容线，直接找严格高于当前版本的最高版本。
    /// 用于工具软件（编辑器 / Agent 工具）：它们不参与站点运行时兼容，可以在面板内直接升级到最新版。
    /// </summary>
    public static string? LatestNewer(string? installed, IEnumerable<string>? candidates)
    {
        if (candidates is null) return null;
        string? best = null;
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (Compare(candidate, installed) <= 0) continue;
            if (best is null || Compare(candidate, best) > 0) best = candidate.Trim();
        }
        return best;
    }
}

/// <summary>某个已安装版本的更新检查结果。</summary>
public sealed record RuntimeUpdateInfo(
    RuntimeKind Kind,
    string InstalledVersion,
    string? LatestVersion,
    string CompatibilityLine)
{
    public bool HasUpdate => !string.IsNullOrWhiteSpace(LatestVersion);

    public string Key => RuntimeUpdatePlanner.KeyOf(Kind, InstalledVersion);

    /// <summary>例如「8.4 线内可升级到 8.4.28」；工具软件不限制版本线。</summary>
    public string Summary
    {
        get
        {
            var isTool = RuntimeCatalog.Get(Kind).Category == RuntimeCategory.Tool;
            if (HasUpdate)
                return isTool ? $"可更新到 {LatestVersion}" : $"{CompatibilityLine} 线内可升级到 {LatestVersion}";
            return isTool ? "已是最新版本" : $"{CompatibilityLine} 线内已是最新";
        }
    }
}

/// <summary>
/// 根据「已安装版本 + 可用版本列表」生成更新计划。
/// 版本列表由调用方提供（在线列表或本地缓存），这里只做纯计算，便于离线测试。
/// </summary>
public static class RuntimeUpdatePlanner
{
    public static string KeyOf(RuntimeKind kind, string version) =>
        $"{kind}|{version}".ToLowerInvariant();

    public static IReadOnlyList<RuntimeUpdateInfo> Plan(
        IEnumerable<RuntimeInstance> installed,
        Func<RuntimeKind, IReadOnlyList<string>> versionsOf)
    {
        var result = new List<RuntimeUpdateInfo>();
        foreach (var instance in installed)
        {
            IReadOnlyList<string> candidates;
            try { candidates = versionsOf(instance.Kind) ?? []; }
            catch { candidates = []; }

            var isTool = RuntimeCatalog.Get(instance.Kind).Category == RuntimeCategory.Tool;
            result.Add(new RuntimeUpdateInfo(
                instance.Kind,
                instance.Version,
                isTool
                    ? RuntimeVersionRules.LatestNewer(instance.Version, candidates)
                    : RuntimeVersionRules.LatestCompatible(instance.Version, candidates),
                RuntimeVersionRules.CompatibilityLine(instance.Version)));
        }
        return result;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MyPanel.Core.Engine;

/// <summary>
/// PATH 字符串的纯计算工具：不碰注册表，供面板与安装/卸载程序共用，也方便离线测试。
/// 只移除面板自己写进去的条目，用户原有的其它路径、顺序、引号与 %VAR% 全部保留。
/// </summary>
public static class PathEntries
{
    /// <summary>去掉首尾空白、包裹的引号与尾部斜杠，便于比较。</summary>
    public static string Normalize(string path) =>
        path.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static bool SameEntry(string a, string b) =>
        Normalize(a).Equals(Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>条目是否等于 root，或位于 root 的子目录下（比较时区分目录边界）。</summary>
    public static bool IsUnder(string entry, string root)
    {
        var e = Normalize(entry);
        var r = Normalize(root);
        if (r.Length == 0) return false;
        if (!e.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return false;
        return e.Length == r.Length ||
               e[r.Length] == Path.DirectorySeparatorChar ||
               e[r.Length] == Path.AltDirectorySeparatorChar;
    }

    /// <summary>把 PATH 按分号拆成条目（保留原始写法，不做展开）。</summary>
    public static List<string> Split(string current) => current
        .Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(e => e.Trim())
        .Where(e => e.Length > 0)
        .ToList();

    /// <summary>
    /// 清理 PATH：<paramref name="underRoots"/> 用于会被整体删除的目录（连同子目录一起移除）；
    /// <paramref name="exactDirs"/> 用于本机导入的目录（只移除完全相等的条目，不牵连同级目录）；
    /// <paramref name="preserveRoots"/> 用于「目录还在、条目要留」的例外（默认卸载保留的 runtime 目录）：
    /// 命中这些根目录的条目一律跳过，不会被 underRoots 连带删掉。
    /// </summary>
    public static string Clean(string current, IEnumerable<string>? underRoots = null,
        IEnumerable<string>? exactDirs = null, IEnumerable<string>? preserveRoots = null)
    {
        var roots = (underRoots ?? Array.Empty<string>())
            .Where(r => !string.IsNullOrWhiteSpace(r)).Select(Normalize).ToList();
        var exact = (exactDirs ?? Array.Empty<string>())
            .Where(d => !string.IsNullOrWhiteSpace(d)).Select(Normalize).ToList();
        var keep = (preserveRoots ?? Array.Empty<string>())
            .Where(r => !string.IsNullOrWhiteSpace(r)).Select(Normalize).ToList();
        if (roots.Count == 0 && exact.Count == 0) return current;

        var entries = Split(current);
        entries.RemoveAll(e => !keep.Any(k => IsUnder(e, k)) &&
                               (roots.Any(r => IsUnder(e, r)) || exact.Any(d => SameEntry(e, d))));
        return string.Join(';', entries);
    }
}

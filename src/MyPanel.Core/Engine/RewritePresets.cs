using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.Core.Engine;

/// <summary>一个 Nginx 伪静态预设；Rules 是写进 location / 的指令片段。</summary>
public sealed record RewritePreset(string Key, string Label, string Hint, string Rules)
{
    /// <summary>按当前界面语言显示的名称 / 说明。</summary>
    public string LocalizedLabel => L.T(Label);
    public string LocalizedHint => L.T(Hint);

    /// <summary>
    /// 只有「具体预设」和「自定义」才需要生成规则文件并 include；
    /// default 走各站点类型的内置写法，none 表示完全不启用伪静态。
    /// </summary>
    public bool NeedsInclude => Key is not (RewritePresets.DefaultKey or RewritePresets.NoneKey);

    // 自定义 ComboBox 模板不一定应用 DisplayMemberPath，选中项会退回 ToString()；
    // 重写后无论走哪条路径都只显示本地化名称，不会把整条记录的属性串铺到下拉框里。
    public override string ToString() => L.T(Label);
}

/// <summary>
/// 站点级 Nginx 伪静态规则库。规则以站点为单位生成到 conf/rewrites/&lt;站点ID&gt;.conf，
/// 由 vhost 的 location / include 引入；新增站点类型、新增预设都不需要改 vhost 生成逻辑。
/// </summary>
public static class RewritePresets
{
    public const string DefaultKey = "default";
    public const string NoneKey = "none";
    public const string CustomKey = "custom";

    /// <summary>自定义规则的初始模板（全部是注释，include 后不会影响默认行为）。</summary>
    public const string CustomTemplate = """
# 在这里写 Nginx 伪静态规则（location / 级别的指令）。
# 示例：rewrite ^/old/(.*)$ /new/$1 permanent;
# 示例：if (!-e $request_filename) { rewrite ^(.*)$ /index.php$1 last; }
# 用「记事本编辑」改完这个文件后，点「从文件读回」再保存站点即可生效。
""";

    private const string WordPress = """
if (-f $request_filename/index.html) { rewrite (.*) $1/index.html break; }
if (-f $request_filename/index.php)  { rewrite (.*) $1/index.php; }
if (!-f $request_filename)          { rewrite (.*) /index.php; }
""";

    private const string ThinkPhp = """
if (!-e $request_filename) { rewrite ^(.*)$ /index.php?s=/$1 last; }
""";

    private const string Laravel = """
if (!-e $request_filename) { rewrite ^/(.*)$ /index.php?$query_string last; }
""";

    private const string Typecho = """
if (!-e $request_filename) { rewrite ^(.*)$ /index.php$1 last; }
""";

    private const string Discuz = """
rewrite ^([^\.]*)/topic-(.+)\.html$ $1/portal.php?mod=topic&topic=$2 last;
rewrite ^([^\.]*)/article-([0-9]+)-([0-9]+)\.html$ $1/portal.php?mod=view&aid=$2&page=$3 last;
rewrite ^([^\.]*)/forum-(\w+)-([0-9]+)\.html$ $1/forum.php?mod=forumdisplay&fid=$2&page=$3 last;
rewrite ^([^\.]*)/thread-([0-9]+)-([0-9]+)-([0-9]+)\.html$ $1/forum.php?mod=viewthread&tid=$2&extra=page%3D$4&page=$3 last;
""";

    public static IReadOnlyList<RewritePreset> All { get; } =
    [
        new(DefaultKey, "默认（按站点类型）", "静态站点直接读文件，PHP 站点把不存在的路径交给 index.php，动态站点走反向代理。", ""),
        new(NoneKey, "不使用伪静态", "只保留内置的最简 location / 写法，不引入任何额外规则。", ""),
        new("wordpress", "WordPress", "固定链接、文章与页面重写。", WordPress),
        new("thinkphp", "ThinkPHP", "PATHINFO / 兼容模式入口重写。", ThinkPhp),
        new("laravel", "Laravel", "所有未命中的请求交给 public/index.php。", Laravel),
        new("typecho", "Typecho", "博客文章、归档与后台路径重写。", Typecho),
        new("discuz", "Discuz! X", "门户、论坛、帖子的伪静态路径。", Discuz),
        new(CustomKey, "自定义规则", "自己写 location / 级别的 nginx 指令，可用记事本编辑规则文件。", CustomTemplate)
    ];

    public static RewritePreset Find(string? key) =>
        All.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    /// <summary>未知 / 旧配置里的值一律回落到默认，避免生成 include 到不存在的文件。</summary>
    public static string Normalize(string? key) => Find(key).Key;

    public static bool NeedsInclude(string? key) => Find(key).NeedsInclude;

    /// <summary>
    /// 文件里是否还是面板生成的内置预设 / 模板（用户尚未用记事本改过）。
    /// 用于「预设 → 自定义」切换时判断该以站点配置为准重建，还是采纳用户的外部修改。
    /// </summary>
    public static bool IsBuiltinRules(string? text)
    {
        var normalized = (text ?? "").Replace("\r\n", "\n").Trim();
        if (normalized.Length == 0) return true;
        if (string.Equals(CustomTemplate.Replace("\r\n", "\n").Trim(), normalized, StringComparison.Ordinal))
            return true;
        return All.Any(p => p.Key != CustomKey && p.NeedsInclude &&
            string.Equals(p.Rules.Replace("\r\n", "\n").Trim(), normalized, StringComparison.Ordinal));
    }

    /// <summary>生成给站点用的规则文本；custom 为空时给出可直接编辑的注释模板。</summary>
    public static string RulesFor(SiteDefinition site)
    {
        var key = Normalize(site.RewritePreset);
        if (key == CustomKey)
            return string.IsNullOrWhiteSpace(site.RewriteRules) ? CustomTemplate : site.RewriteRules;
        return Find(key).Rules;
    }
}

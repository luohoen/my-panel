using System.Globalization;

namespace MyPanel.Localization;

/// <summary>面板界面语言。</summary>
public enum PanelLanguage
{
    Chinese,
    English
}

/// <summary>
/// 极简本地化入口：以中文原文作 key，英文模式查 <see cref="Strings.English"/> 得到译文，
/// 没翻译的条目原样返回中文，保证任何遗漏都不会让界面变成空白。
/// 零第三方依赖，主程序与安装器通过源码链接共用这一份。
/// </summary>
public static class L
{
    private static PanelLanguage _current = DetectSystem();

    public static PanelLanguage Current => _current;
    public static bool IsEnglish => _current == PanelLanguage.English;

    /// <summary>语言变化通知：XAML 绑定据此即时刷新文案。</summary>
    public static event Action? Changed;

    /// <summary>按系统 UI 语言判断：中文（zh）系统用中文，其余一律英文。离线可用。</summary>
    public static PanelLanguage DetectSystem()
    {
        // 运维 / 自动化可用 MYPANEL_LANG 强制语言（zh / en），未设置才按系统判断。
        var forced = Environment.GetEnvironmentVariable("MYPANEL_LANG")?.Trim().ToLowerInvariant();
        if (forced is "zh" or "zh-cn" or "中文") return PanelLanguage.Chinese;
        if (forced is "en" or "en-us" or "english" or "英文") return PanelLanguage.English;
        try
        {
            var two = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return string.Equals(two, "zh", StringComparison.OrdinalIgnoreCase)
                ? PanelLanguage.Chinese
                : PanelLanguage.English;
        }
        catch
        {
            return PanelLanguage.English;
        }
    }

    /// <summary>应用配置里的语言：空/未知值回退到系统语言。</summary>
    public static void Apply(string? configured)
    {
        var lang = configured?.Trim().ToLowerInvariant() switch
        {
            "zh" or "zh-cn" or "chinese" or "中文" => PanelLanguage.Chinese,
            "en" or "en-us" or "english" or "英文" => PanelLanguage.English,
            _ => DetectSystem()
        };
        if (lang == _current) return;
        _current = lang;
        Changed?.Invoke();
    }

    /// <summary>
    /// 取当前语言的文案。先整句精确匹配；整句没收录时按字典做中文短语子串替换，
    /// 这样带变量的状态文本（如「正在安装 PHP 8.4…」）也能翻成英文。
    /// 只替换字典里存在的中文片段，未收录的中文原样保留，绝不产生空白。
    /// </summary>
    public static string T(string zh) => _current == PanelLanguage.Chinese ? zh : En(zh);

    /// <summary>带占位符的文案：先翻译模板再格式化，避免中文片段与参数混在一起。</summary>
    public static string T(string format, params object?[] args) =>
        string.Format(CultureInfo.InvariantCulture, T(format), args);

    /// <summary>
    /// 始终返回英文译文（与当前界面语言无关）。日志固定写英文时使用；
    /// 未收录的中文原样返回，不会产生空白。
    /// </summary>
    public static string En(string zh)
    {
        if (string.IsNullOrEmpty(zh)) return zh;
        if (Strings.English.TryGetValue(zh, out var exact)) return exact;

        var result = zh;
        foreach (var pair in Strings.Phrases)
        {
            if (result.Contains(pair.Key))
                result = result.Replace(pair.Key, pair.Value);
        }
        return result;
    }

    /// <summary>把语言写成配置值（空 = 跟随系统）。</summary>
    public static string ToConfig(PanelLanguage language, bool followSystem) =>
        followSystem ? "" : language == PanelLanguage.Chinese ? "zh" : "en";
}

using System.Globalization;
using System.Windows;

namespace HomePodCast.App.Localization;

/// <summary>
/// 字符串集中处（ui-spec 第 8 节）。中文是默认，英文是回退语言。
///
/// 实现方式：两本 ResourceDictionary（Strings.zh-CN.xaml / Strings.en-US.xaml），
/// 换语言 = 换 MergedDictionaries 的第 <see cref="App.LocaleSlot"/> 槽。
/// XAML 里一律用 <c>{DynamicResource S.Xxx}</c>；用 StaticResource 的话切语言时
/// **不报错、界面也不变**，又是一处静默失效。
///
/// 代码里取字符串走 <see cref="T"/>：找不到键时返回键名本身而不是抛异常 ——
/// 少一条翻译不该让应用崩掉，但键名会直接出现在界面上，测试时一眼看得见。
/// </summary>
public static class Loc
{
    public const string ChineseUri = "Localization/Strings.zh-CN.xaml";
    public const string EnglishUri = "Localization/Strings.en-US.xaml";

    private static ResourceDictionary? _current;

    /// <summary>当前语言标签（<c>zh-CN</c> / <c>en-US</c>）。</summary>
    public static string CurrentCulture { get; private set; } = "zh-CN";

    /// <summary>语言切换后触发，视图模型据此重算自己缓存的字符串。</summary>
    public static event EventHandler? LanguageChanged;

    /// <summary>启动时调一次。null = 跟随系统区域：中文区域走中文，其余走英文。</summary>
    public static void Initialize(string? explicitCulture)
        => Apply(explicitCulture ?? (IsChineseSystem() ? "zh-CN" : "en-US"), initial: true);

    /// <summary>
    /// 运行中切语言。null 表示回到「跟随系统」。
    /// **不要**用 <see cref="Initialize"/> 来切 —— 它按「首次」处理，不触发
    /// <see cref="LanguageChanged"/>，界面上那些在代码里算好的字符串（分段控件的选项文本等）
    /// 就会停在旧语言上，而且不报任何错。
    /// </summary>
    public static void SetCulture(string? culture)
        => Apply(culture ?? (IsChineseSystem() ? "zh-CN" : "en-US"), initial: false);

    private static bool IsChineseSystem()
    {
        try
        {
            return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
                .Equals("zh", StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }
    }

    private static void Apply(string culture, bool initial)
    {
        var app = Application.Current;
        if (app is null) return;

        bool zh = culture.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        CurrentCulture = zh ? "zh-CN" : "en-US";
        Msg.English = !zh;      // 代码里拼的句子（报错、事件、诊断报告）跟着走

        var dict = new ResourceDictionary { Source = new Uri(zh ? ChineseUri : EnglishUri, UriKind.Relative) };
        _current = dict;

        var merged = app.Resources.MergedDictionaries;
        if (merged.Count <= App.LocaleSlot) merged.Add(dict);
        else merged[App.LocaleSlot] = dict;

        if (!initial) LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>取一条字符串。缺翻译时返回键名（界面上会直接看见 <c>S.Xxx</c>）。</summary>
    public static string T(string key)
    {
        if (_current?[key] is string s) return s;
        if (Application.Current?.TryFindResource(key) is string s2) return s2;
        return key;
    }

    /// <summary>取一条带占位符的字符串并格式化。</summary>
    public static string F(string key, params object?[] args)
    {
        string fmt = T(key);
        try { return string.Format(CultureInfo.CurrentCulture, fmt, args); }
        catch (FormatException) { return fmt; }
    }
}

using System.Windows;
using HomePodCast.App.Contracts;
using HomePodCast.App.Interop;

namespace HomePodCast.App.Services;

/// <summary>
/// 主题：跟随系统 / 强制浅 / 强制深（ui-spec 第 1 节、第 3 节）。
///
/// 系统主题变化的通知走 **WM_SETTINGCHANGE + lParam == "ImmersiveColorSet"**，
/// 挂在托盘宿主窗口上（它是顶层窗口，主窗口可能正被隐藏在托盘里收不到消息）。
/// 没用 <c>SystemEvents.UserPreferenceChanged</c> 是因为它在一个自己的线程上回调，
/// 每次都得 marshal，而且那个线程在应用退出时容易留下悬挂订阅。
///
/// 主题切换的做法是替换 Application.Resources.MergedDictionaries 里的第 0 本字典。
/// 所有 XAML 都必须用 <c>DynamicResource</c> 引用颜色 token —— 用 StaticResource
/// 的话切主题时**不会报错，只是颜色不变**，是典型的静默失效。
/// </summary>
public sealed class ThemeService
{
    private const string DarkUri = "Themes/Tokens.Dark.xaml";
    private const string LightUri = "Themes/Tokens.Light.xaml";

    private AppTheme _mode = AppTheme.System;
    private bool _effectiveDark;

    /// <summary>有效主题（把 System 解析成具体明暗之后）发生变化。在 UI 线程触发。</summary>
    public event EventHandler? EffectiveThemeChanged;

    public AppTheme Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            _mode = value;
            Apply();
        }
    }

    public bool IsDark => _effectiveDark;

    /// <summary>任务栏底色是否浅色。托盘图标选 light/dark 那套看的是**这个**，不是 <see cref="IsDark"/>。</summary>
    public bool IsTaskbarLight => WindowEffects.IsTaskbarLight();

    /// <summary>
    /// 应用启动时调一次，把 token 字典挂到 MergedDictionaries 的**第 0 槽**。
    /// 槽位是约定死的（见 <see cref="App"/> 的 ResourceSlots），换主题就是换这一槽。
    /// </summary>
    public void Initialize(AppTheme mode)
    {
        _mode = mode;
        _effectiveDark = !Resolve(mode);
        SwapDictionary();
    }

    /// <summary>系统主题可能变了（收到 WM_SETTINGCHANGE / ImmersiveColorSet 时调）。</summary>
    public void OnSystemThemeMaybeChanged()
    {
        if (_mode == AppTheme.System) Apply();
        // 即使强制了明暗，任务栏底色也可能单独变了 —— 让托盘去重挑图标。
        EffectiveThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Apply()
    {
        bool dark = !Resolve(_mode);
        if (dark == _effectiveDark) { EffectiveThemeChanged?.Invoke(this, EventArgs.Empty); return; }
        _effectiveDark = dark;
        SwapDictionary();
        EffectiveThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>返回「是不是浅色」。</summary>
    private static bool Resolve(AppTheme mode) => mode switch
    {
        AppTheme.Light => true,
        AppTheme.Dark => false,
        _ => !WindowEffects.IsSystemDark(),
    };

    private void SwapDictionary()
    {
        var app = Application.Current;
        if (app is null) return;

        var dict = new ResourceDictionary
        {
            Source = new Uri(_effectiveDark ? DarkUri : LightUri, UriKind.Relative),
        };

        var merged = app.Resources.MergedDictionaries;
        if (merged.Count == 0) merged.Add(dict);
        else merged[App.ThemeSlot] = dict;
    }
}

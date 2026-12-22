using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Interop;

/// <summary>系统背景材质。数值即 DWM_SYSTEMBACKDROP_TYPE。</summary>
public enum Backdrop
{
    None = DWMSBT_NONE,
    Mica = DWMSBT_MAINWINDOW,
    Acrylic = DWMSBT_TRANSIENTWINDOW,
    MicaAlt = DWMSBT_TABBEDWINDOW,
}

/// <summary>
/// 手工给窗口套 Win11 的暗色标题栏 / 圆角 / Mica。
///
/// 本工程不用 <c>Application.ThemeMode</c>（它带 <c>[Experimental("WPF0001")]</c>，
/// 要在 csproj 里 NoWarn，而 csproj 由集成方统一维护），主题字典自己管，
/// 非客户区效果就落到这里手工设。
/// </summary>
public static class WindowEffects
{
    private static readonly Version Os = Environment.OSVersion.Version;

    // .NET Core 的 Environment.OSVersion 走 RtlGetVersion，返回**真实** build，
    // 不受 app.manifest 里 <supportedOS> 影响（本机实测 26200，而 manifest 只声明到 Win10 GUID）。
    // 所以这几个闸门不需要 manifest 配合。
    public static bool IsWin10 => Os.Build >= 10240;
    /// <summary>圆角、暗色标题栏的门槛。</summary>
    public static bool IsWin11 => Os.Build >= 22000;
    /// <summary>系统 backdrop（Mica）的门槛。注意和上面那条**不是同一个数**。</summary>
    public static bool IsWin11_22H2 => Os.Build >= 22621;

    /// <summary>Mica 在这台机器上是否真的可用。false 时调用方必须自己刷不透明底色。</summary>
    public static bool CanUseBackdrop => IsWin11_22H2 && !SystemParameters.HighContrast;

    /// <summary>
    /// 22000 ≤ build &lt; 22621 是个空洞：圆角/暗色能用，Mica 不能用。
    /// 若窗口把自己涂成透明等 Mica 透出来，在这个区间会得到**全透明的客户区**。
    /// </summary>
    public static bool IsBackdropHole => IsWin11 && !IsWin11_22H2;

    public static void Apply(Window w, Backdrop backdrop = Backdrop.Mica, bool? dark = null, int corner = DWMWCP_DEFAULT)
    {
        IntPtr h = new WindowInteropHelper(w).EnsureHandle();
        ApplyCore(h, w, backdrop, dark ?? IsSystemDark(), corner);
    }

    /// <summary>
    /// 已经有 HWND 时（Window.SourceInitialized 里）直接调这个。
    /// 返回 true 表示 backdrop 真的设上了。
    ///
    /// **调用顺序是有意的，别重排**：
    /// 1) 暗色第一 —— 它会重绘非客户区，放到 backdrop 之后会闪一帧浅色标题栏；
    /// 2) 圆角（Win11 以下静默忽略）；
    /// 3) backdrop 最后 —— 它只有在窗口重定向表面透明时才可见，
    ///    所以要先把 CompositionTarget 涂透明并把玻璃框扩到整个客户区。
    ///
    /// 另注：WindowChrome 通过 GlassFrameThickness 也在调 DwmExtendFrameIntoClientArea，
    /// 谁后调谁赢。本方法在 SourceInitialized 里跑（晚于 WPF 套 chrome），所以我们赢。
    /// </summary>
    public static bool ApplyCore(IntPtr hwnd, Window? w, Backdrop backdrop, bool dark, int corner)
    {
        if (hwnd == IntPtr.Zero) return false;

        SetDarkMode(hwnd, dark);
        SetCorner(hwnd, corner);

        // AllowsTransparency=true 的窗口 DWM 根本不给 backdrop，别白费力气。
        if (backdrop != Backdrop.None && CanUseBackdrop && w?.AllowsTransparency != true)
        {
            var src = HwndSource.FromHwnd(hwnd);
            if (src?.CompositionTarget is { } ct) ct.BackgroundColor = Colors.Transparent;

            var m = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref m);

            int v = (int)backdrop;
            return DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref v, sizeof(int)) == 0;
        }

        // 降级：把重定向表面涂回不透明，否则 Win10 / 21H2 / 高对比度下窗口会是一片透明。
        {
            var src = HwndSource.FromHwnd(hwnd);
            if (src?.CompositionTarget is { } ct) ct.BackgroundColor = SystemColors.WindowColor;

            var m = new MARGINS();
            DwmExtendFrameIntoClientArea(hwnd, ref m);

            int v = DWMSBT_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref v, sizeof(int));
            return false;
        }
    }

    public static void SetDarkMode(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero) return;
        int v = dark ? 1 : 0;
        // id 20 在 Win11 22000+ 文档化；Win10 20H1..22H2（19041..19045）同 id 可用但无文档；
        // 只有 18985..19040 用的是 19。先试 20，失败再退 19。
        if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref v, sizeof(int)) != 0)
        {
            v = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_PRE20H1, ref v, sizeof(int));
        }
    }

    public static void SetCorner(IntPtr hwnd, int pref)
    {
        if (hwnd == IntPtr.Zero || !IsWin11) return;
        int v = pref;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref v, sizeof(int));
    }

    /// <summary>COLORREF 是 0x00BBGGRR。按 ARGB 塞进去不会报错，只会得到一个诡异颜色的边框。</summary>
    public static void SetBorderColor(IntPtr hwnd, Color c)
    {
        if (hwnd == IntPtr.Zero || !IsWin11) return;
        int colorref = c.R | (c.G << 8) | (c.B << 16);
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorref, sizeof(int));
    }

    /// <summary>
    /// 读 HKCU 的 AppsUseLightTheme（0 = 暗色）。很便宜，但仍建议缓存，
    /// 在 WM_SETTINGCHANGE("ImmersiveColorSet") 时刷新。
    /// </summary>
    public static bool IsSystemDark()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int i && i == 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// 任务栏底色是否是浅色（决定托盘图标该用哪一套）。
    /// 注意这**不是** AppsUseLightTheme —— Windows 允许「应用浅色 + 任务栏深色」，
    /// 用错这个值托盘图标会和底色撞成一团黑或一团白。
    /// </summary>
    public static bool IsTaskbarLight()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // SystemUsesLightTheme 缺失时（老版本 Win10）退回 AppsUseLightTheme。
            if (k?.GetValue("SystemUsesLightTheme") is int sys) return sys != 0;
            if (k?.GetValue("AppsUseLightTheme") is int app) return app != 0;
        }
        catch { /* 注册表读不到就按深色任务栏处理，Win11 默认值 */ }
        return false;
    }
}

using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Interop;

public enum Backdrop { None = DWMSBT_NONE, Mica = DWMSBT_MAINWINDOW, Acrylic = DWMSBT_TRANSIENTWINDOW, MicaAlt = DWMSBT_TABBEDWINDOW }

/// <summary>
/// Manual Win11 chrome for windows WPF's Fluent theme does not cover
/// (secondary windows, popup shells) or when you want Acrylic instead of Mica.
/// Every gate here mirrors what PresentationFramework does internally.
/// </summary>
public static class WindowEffects
{
    private static readonly Version Os = Environment.OSVersion.Version;

    // Environment.OSVersion on .NET Core reports the REAL build (it goes through
    // RtlGetVersion), so no <supportedOS> manifest shim is required for these checks.
    public static bool IsWin10 => Os.Build >= 10240;
    public static bool IsWin11 => Os.Build >= 22000;      // rounded corners, dark caption
    public static bool IsWin11_22H2 => Os.Build >= 22621; // system backdrops

    public static void Apply(Window w, Backdrop backdrop = Backdrop.Mica, bool? dark = null, int corner = DWMWCP_DEFAULT)
    {
        IntPtr h = new WindowInteropHelper(w).EnsureHandle();
        ApplyCore(h, w, backdrop, dark ?? IsSystemDark(), corner);
    }

    /// <summary>Call from Window.SourceInitialized when you already have the handle.</summary>
    public static void ApplyCore(IntPtr hwnd, Window? w, Backdrop backdrop, bool dark, int corner)
    {
        if (hwnd == IntPtr.Zero) return;

        // ORDER MATTERS.
        // 1. Dark mode first: it repaints the non-client frame, and doing it after
        //    the backdrop causes a visible one-frame flash of the light caption.
        SetDarkMode(hwnd, dark);

        // 2. Corner preference (Win11 only, silently ignored elsewhere).
        SetCorner(hwnd, corner);

        // 3. Backdrop last. It only becomes visible if the window's redirection
        //    surface is transparent, so blank the composition target and extend
        //    the glass frame over the whole client area first.
        if (backdrop != Backdrop.None && IsWin11_22H2 && !SystemParameters.HighContrast && w?.AllowsTransparency != true)
        {
            var src = HwndSource.FromHwnd(hwnd);
            if (src?.CompositionTarget is { } ct) ct.BackgroundColor = Colors.Transparent;

            var m = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref m);

            int v = (int)backdrop;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref v, sizeof(int));
        }
        else
        {
            var src = HwndSource.FromHwnd(hwnd);
            if (src?.CompositionTarget is { } ct) ct.BackgroundColor = SystemColors.WindowColor;

            var m = new MARGINS();
            DwmExtendFrameIntoClientArea(hwnd, ref m);

            int v = DWMSBT_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref v, sizeof(int));
        }
    }

    public static void SetDarkMode(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero) return;
        int v = dark ? 1 : 0;
        // Attribute 20 is the documented id on Win11 22000+. On Win10 20H1..21H2
        // (19041..19045) the same id works but is undocumented. On the short-lived
        // 18985..19040 range the id was 19. Try 20, fall back to 19.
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

    /// <summary>0xAABBGGRR is wrong; COLORREF is 0x00BBGGRR.</summary>
    public static void SetBorderColor(IntPtr hwnd, Color c)
    {
        if (hwnd == IntPtr.Zero || !IsWin11) return;
        int colorref = c.R | (c.G << 8) | (c.B << 16);
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorref, sizeof(int));
    }

    /// <summary>Reads HKCU AppsUseLightTheme. Cheap; cache it and refresh on WM_SETTINGCHANGE("ImmersiveColorSet").</summary>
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
}

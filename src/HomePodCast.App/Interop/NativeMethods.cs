using System.Runtime.InteropServices;

namespace HomePodCast.App.Interop;

/// <summary>
/// 外壳层用到的全部 Win32 常量与 P/Invoke。
///
/// 常量值全部对着 dwmapi.h / shellapi.h / winuser.h 与官方文档核对过；
/// 抄错这里的数字**不会编译报错也不会抛异常**，只会静默地什么都不发生
/// （DwmSetWindowAttribute 对不认识的 attribute 返回 HRESULT 错误码而我们不看它），
/// 所以每个值旁边都写了出处与生效的最低 build。
/// </summary>
internal static class Win32
{
    // ---- 窗口消息 ----
    public const int WM_DESTROY = 0x0002;
    public const int WM_CLOSE = 0x0010;
    public const int WM_NULL = 0x0000;
    public const int WM_DPICHANGED = 0x02E0;
    public const int WM_SETTINGCHANGE = 0x001A;
    public const int WM_THEMECHANGED = 0x031A;
    public const int WM_MOUSEMOVE = 0x0200;
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_LBUTTONUP = 0x0202;
    public const int WM_LBUTTONDBLCLK = 0x0203;
    public const int WM_RBUTTONUP = 0x0205;
    public const int WM_CONTEXTMENU = 0x007B;
    public const int WM_HOTKEY = 0x0312;
    public const int WM_SYSCOMMAND = 0x0112;
    public const int SC_MINIMIZE = 0xF020;
    public const int SC_RESTORE = 0xF120;

    // Shell_NotifyIcon v4 的通知码（shellapi.h：NIN_* = WM_USER + n）
    public const int WM_USER = 0x0400;
    public const int NIN_SELECT = WM_USER + 0;           // 0x0400
    public const int NIN_KEYSELECT = WM_USER + 1;        // 0x0401
    public const int NIN_BALLOONSHOW = WM_USER + 2;      // 0x0402
    public const int NIN_BALLOONHIDE = WM_USER + 3;      // 0x0403
    public const int NIN_BALLOONTIMEOUT = WM_USER + 4;   // 0x0404
    public const int NIN_BALLOONUSERCLICK = WM_USER + 5; // 0x0405
    public const int NIN_POPUPOPEN = WM_USER + 6;        // 0x0406
    public const int NIN_POPUPCLOSE = WM_USER + 7;       // 0x0407

    // ---- Shell_NotifyIcon ----
    public const int NIM_ADD = 0x00;
    public const int NIM_MODIFY = 0x01;
    public const int NIM_DELETE = 0x02;
    public const int NIM_SETFOCUS = 0x03;
    public const int NIM_SETVERSION = 0x04;

    public const uint NIF_MESSAGE = 0x01;
    public const uint NIF_ICON = 0x02;
    public const uint NIF_TIP = 0x04;
    public const uint NIF_STATE = 0x08;
    public const uint NIF_INFO = 0x10;
    public const uint NIF_GUID = 0x20;
    public const uint NIF_REALTIME = 0x40;
    public const uint NIF_SHOWTIP = 0x80;

    public const uint NIS_HIDDEN = 0x01;
    public const uint NIS_SHAREDICON = 0x02;

    public const uint NIIF_NONE = 0x00;
    public const uint NIIF_INFO = 0x01;
    public const uint NIIF_WARNING = 0x02;
    public const uint NIIF_ERROR = 0x03;
    public const uint NIIF_USER = 0x04;
    public const uint NIIF_NOSOUND = 0x10;
    public const uint NIIF_LARGE_ICON = 0x20;
    public const uint NIIF_RESPECT_QUIET_TIME = 0x80;

    public const uint NOTIFYICON_VERSION = 3;
    public const uint NOTIFYICON_VERSION_4 = 4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        /// <summary>shellapi.h 里是 union { UINT uTimeout; UINT uVersion; }，同一个偏移两种含义。</summary>
        public uint uVersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Shell_NotifyIconW(int dwMessage, ref NOTIFYICONDATAW lpData);

    [StructLayout(LayoutKind.Sequential)]
    public struct NOTIFYICONIDENTIFIER
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [DllImport("shell32.dll")]
    public static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT iconLocation);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int x, y; }

    // ---- 图标 ----
    public const int LIM_SMALL = 0;
    public const int LIM_LARGE = 1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr LoadImageW(IntPtr hinst, string lpszName, uint uType, int cx, int cy, uint fuLoad);

    public const uint IMAGE_ICON = 1;
    public const uint LR_LOADFROMFILE = 0x0010;
    public const uint LR_DEFAULTSIZE = 0x0040;
    public const uint LR_SHARED = 0x8000;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);
    public const int SM_CXSMICON = 49;
    public const int SM_CYSMICON = 50;

    // ---- 消息 / 窗口 ----
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AllowSetForegroundWindow(uint dwProcessId);

    /// <summary>winuser.h: #define ASFW_ANY ((DWORD)-1)</summary>
    public const uint ASFW_ANY = 0xFFFFFFFF;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    public const int SW_HIDE = 0;
    public const int SW_SHOW = 5;
    public const int SW_RESTORE = 9;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    public const int SW_MINIMIZE = 6;

    /// <summary>给本进程一个明确的任务栏身份。必须在创建任何窗口之前调用。</summary>
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    /// <summary>系统的双击间隔（毫秒，默认 500）。</summary>
    [DllImport("user32.dll")]
    public static extern uint GetDoubleClickTime();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr pChangeFilterStruct);
    public const uint MSGFLT_ALLOW = 1;

    // ---- 全局热键 ----
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    /// <summary>没有这个标志的话，按住不放会连续触发。</summary>
    public const uint MOD_NOREPEAT = 0x4000;

    // ---- 多显示器 / DPI ----
    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags);
    public const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    /// <summary>MDT_EFFECTIVE_DPI = 0，即含用户缩放的有效 DPI。</summary>
    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    public const int MDT_EFFECTIVE_DPI = 0;

    // ---- DWM ----
    // DWMWINDOWATTRIBUTE（dwmapi.h），逐条对过 learn.microsoft.com。
    /// <summary>Win11 22000+ 文档化；Win10 19041..19045 同 id 可用但无文档。</summary>
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    /// <summary>只在昙花一现的 build 18985..19040 上是这个 id。</summary>
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE_PRE20H1 = 19;
    /// <summary>Win11 22000+。</summary>
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    /// <summary>Win11 22000+。收 COLORREF（0x00BBGGRR），不是 ARGB。</summary>
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWA_CAPTION_COLOR = 35;
    public const int DWMWA_TEXT_COLOR = 36;
    public const int DWMWA_VISIBLE_FRAME_BORDER_THICKNESS = 37;
    /// <summary>Win11 22621+（22H2）才有；21H2 上设了没反应。</summary>
    public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    public const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;
    public const uint DWMWA_COLOR_DEFAULT = 0xFFFFFFFF;

    // DWM_SYSTEMBACKDROP_TYPE
    public const int DWMSBT_AUTO = 0;
    public const int DWMSBT_NONE = 1;
    /// <summary>Mica。ui-spec 第 1 节要的就是这个。</summary>
    public const int DWMSBT_MAINWINDOW = 2;
    /// <summary>Acrylic。</summary>
    public const int DWMSBT_TRANSIENTWINDOW = 3;
    /// <summary>Mica Alt。</summary>
    public const int DWMSBT_TABBEDWINDOW = 4;

    // DWM_WINDOW_CORNER_PREFERENCE
    public const int DWMWCP_DEFAULT = 0;
    public const int DWMWCP_DONOTROUND = 1;
    /// <summary>大圆角。ui-spec 第 1 节要的就是这个。</summary>
    public const int DWMWCP_ROUND = 2;
    public const int DWMWCP_ROUNDSMALL = 3;

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [StructLayout(LayoutKind.Sequential)]
    public struct MARGINS { public int cxLeftWidth, cxRightWidth, cyTopHeight, cyBottomHeight; }

    [DllImport("dwmapi.dll")]
    public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);
}

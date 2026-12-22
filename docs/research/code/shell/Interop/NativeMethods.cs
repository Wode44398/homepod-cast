using System.Runtime.InteropServices;

namespace HomePodCast.App.Interop;

internal static class Win32
{
    // ---- window messages ----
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
    public const int WM_SYSCOMMAND = 0x0112;
    public const int SC_MINIMIZE = 0xF020;
    public const int SC_RESTORE = 0xF120;

    // Shell_NotifyIcon v4 notification codes (shellapi.h: NIN_* = WM_USER + n)
    public const int WM_USER = 0x0400;
    public const int NIN_SELECT = WM_USER + 0;          // 0x0400
    public const int NIN_KEYSELECT = WM_USER + 1;       // 0x0401
    public const int NIN_BALLOONSHOW = WM_USER + 2;     // 0x0402
    public const int NIN_BALLOONHIDE = WM_USER + 3;     // 0x0403
    public const int NIN_BALLOONTIMEOUT = WM_USER + 4;  // 0x0404
    public const int NIN_BALLOONUSERCLICK = WM_USER + 5;// 0x0405
    public const int NIN_POPUPOPEN = WM_USER + 6;       // 0x0406
    public const int NIN_POPUPCLOSE = WM_USER + 7;      // 0x0407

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
        public uint uVersionOrTimeout;   // union { UINT uTimeout; UINT uVersion; }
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

    // ---- icons ----
    public const int LIM_SMALL = 0;
    public const int LIM_LARGE = 1;

    [DllImport("comctl32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int LoadIconMetric(IntPtr hinst, IntPtr pszName, int lims, out IntPtr phico);

    [DllImport("comctl32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int LoadIconWithScaleDown(IntPtr hinst, IntPtr pszName, int cx, int cy, out IntPtr phico);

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

    // ---- messages / windows ----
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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr pChangeFilterStruct);
    public const uint MSGFLT_ALLOW = 1;

    // ---- DWM ----
    // DWMWINDOWATTRIBUTE (dwmapi.h) - values verified against learn.microsoft.com
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;      // Win10 20H1(19041)+ undocumented, Win11 22000+ documented
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE_PRE20H1 = 19; // builds 18985..19040 only
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;     // Win11 22000+
    public const int DWMWA_BORDER_COLOR = 34;                 // Win11 22000+
    public const int DWMWA_CAPTION_COLOR = 35;                // Win11 22000+
    public const int DWMWA_TEXT_COLOR = 36;                   // Win11 22000+
    public const int DWMWA_VISIBLE_FRAME_BORDER_THICKNESS = 37;
    public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;          // Win11 22621+

    public const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;
    public const uint DWMWA_COLOR_DEFAULT = 0xFFFFFFFF;

    // DWM_SYSTEMBACKDROP_TYPE
    public const int DWMSBT_AUTO = 0;
    public const int DWMSBT_NONE = 1;
    public const int DWMSBT_MAINWINDOW = 2;       // Mica
    public const int DWMSBT_TRANSIENTWINDOW = 3;  // Acrylic
    public const int DWMSBT_TABBEDWINDOW = 4;     // Mica Alt

    // DWM_WINDOW_CORNER_PREFERENCE
    public const int DWMWCP_DEFAULT = 0;
    public const int DWMWCP_DONOTROUND = 1;
    public const int DWMWCP_ROUND = 2;
    public const int DWMWCP_ROUNDSMALL = 3;

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [StructLayout(LayoutKind.Sequential)]
    public struct MARGINS { public int cxLeftWidth, cxRightWidth, cyTopHeight, cyBottomHeight; }

    [DllImport("dwmapi.dll")]
    public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);
}

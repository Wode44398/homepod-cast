using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Interop;

/// <summary>
/// Notification-area icon with no WinForms dependency.
///
/// Design notes (each one is load-bearing):
///  * The host HWND is a NORMAL top-level window that is simply never shown.
///    It must NOT be a message-only window (HWND_MESSAGE): per Win32 docs a
///    message-only window "does not receive broadcast messages", and
///    "TaskbarCreated" is broadcast to top-level windows only.
///  * uVersion = NOTIFYICON_VERSION_4 => wParam carries the anchor point in
///    SCREEN PIXELS, lParam's LOWORD carries the notification code and HIWORD
///    the icon id.
///  * NIF_SHOWTIP must be set together with version 4, otherwise the standard
///    tooltip is suppressed.
///  * Icon is identified by hWnd+uID (not guidItem): a GUID binds the icon to
///    the binary path, and a single-file exe that the user moves would silently
///    stop showing its icon.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int TrayCallbackMessage = WM_USER + 0x40; // 0x0440, app-private
    private const uint IconId = 1;

    private readonly HwndSource _host;
    private readonly uint _wmTaskbarCreated;
    private IntPtr _hIcon;
    private bool _added;
    private bool _disposed;
    private string _tooltip = string.Empty;

    /// <summary>Left click or keyboard Enter/Space on the icon.</summary>
    public event EventHandler? Activated;
    /// <summary>Right click or keyboard context-menu key. Argument is the screen anchor in PIXELS.</summary>
    public event EventHandler<Point>? ContextMenuRequested;
    /// <summary>The user clicked a balloon notification.</summary>
    public event EventHandler? BalloonClicked;

    public TrayIcon()
    {
        var p = new HwndSourceParameters("HomePodCast.TrayHost")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            // WS_OVERLAPPED, *not* WS_VISIBLE, *not* WS_CHILD; parent stays IntPtr.Zero
            // so the window is top-level and therefore receives broadcast messages.
            WindowStyle = 0,
            ExtendedWindowStyle = 0x00000080, // WS_EX_TOOLWINDOW: keep it out of Alt+Tab
            ParentWindow = IntPtr.Zero,
            UsesPerPixelOpacity = false,
        };
        _host = new HwndSource(p);
        _host.AddHook(WndProc);

        _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");

        // If the app is ever run elevated while Explorer is not, UIPI would drop
        // the broadcast. Cheap insurance, harmless when not elevated.
        ChangeWindowMessageFilterEx(_host.Handle, _wmTaskbarCreated, MSGFLT_ALLOW, IntPtr.Zero);
    }

    public IntPtr Handle => _host.Handle;

    public string Tooltip
    {
        get => _tooltip;
        set
        {
            _tooltip = value ?? string.Empty;
            if (_added) Modify(NIF_TIP);
        }
    }

    /// <summary>Load a .ico from disk at the current small-icon metric (DPI aware).</summary>
    public void SetIconFromFile(string path)
    {
        int cx = GetSystemMetrics(SM_CXSMICON);
        int cy = GetSystemMetrics(SM_CYSMICON);
        IntPtr h = LoadImageW(IntPtr.Zero, path, IMAGE_ICON, cx, cy, LR_LOADFROMFILE);
        if (h == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        SwapIcon(h);
    }

    /// <summary>
    /// Preferred: a .ico shipped as a managed EmbeddedResource. Works identically in
    /// framework-dependent, self-contained and single-file builds. Call again from
    /// WM_DPICHANGED so the frame matches the new SM_CXSMICON.
    /// </summary>
    public void SetIconFromEmbedded(string resourceName)
        => SwapIcon(IconLoader.TrayIconFromIcoBytes(IconLoader.LoadEmbedded(resourceName)));

    public void SetIconFromIcoBytes(ReadOnlySpan<byte> ico)
        => SwapIcon(IconLoader.TrayIconFromIcoBytes(ico));

    private void SwapIcon(IntPtr h)
    {
        IntPtr old = _hIcon;
        _hIcon = h;
        if (_added) Modify(NIF_ICON);
        if (old != IntPtr.Zero) DestroyIcon(old);
    }

    public void Show()
    {
        if (_added) return;
        var data = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        if (!Shell_NotifyIconW(NIM_ADD, ref data))
        {
            // Explorer may not be up yet; the TaskbarCreated broadcast will retry.
            return;
        }
        // Must be a *separate* call after NIM_ADD.
        var ver = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _host.Handle,
            uID = IconId,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
            uVersionOrTimeout = NOTIFYICON_VERSION_4,
        };
        Shell_NotifyIconW(NIM_SETVERSION, ref ver);
        _added = true;
    }

    public void Hide()
    {
        if (!_added) return;
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _host.Handle,
            uID = IconId,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
        Shell_NotifyIconW(NIM_DELETE, ref data);
        _added = false;
    }

    /// <summary>Balloon / toast-style notification from the tray icon.</summary>
    public void ShowBalloon(string title, string text, uint infoFlags = NIIF_INFO, bool realtime = false)
    {
        if (!_added) return;
        var data = NewData(NIF_INFO | (realtime ? NIF_REALTIME : 0));
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(text, 255);
        data.dwInfoFlags = infoFlags | NIIF_RESPECT_QUIET_TIME;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private void Modify(uint flags)
    {
        var data = NewData(flags);
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private NOTIFYICONDATAW NewData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _host.Handle,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = TrayCallbackMessage,
        hIcon = _hIcon,
        szTip = Truncate(_tooltip, 127),
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
        uVersionOrTimeout = NOTIFYICON_VERSION_4,
    };

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == _wmTaskbarCreated)
        {
            // Explorer restarted (or, on Win10+, the primary display DPI changed):
            // every icon we added is gone. Re-add from scratch.
            _added = false;
            Show();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg != TrayCallbackMessage) return IntPtr.Zero;

        // NOTIFYICON_VERSION_4 packing
        int notification = LoWord(lParam);
        // int iconId    = HiWord(lParam);   // == IconId, we only have one
        int x = LoWordSigned(wParam);
        int y = HiWordSigned(wParam);

        switch (notification)
        {
            case NIN_SELECT:
            case NIN_KEYSELECT:
            case WM_LBUTTONUP:
                Activated?.Invoke(this, EventArgs.Empty);
                handled = true;
                break;

            case WM_CONTEXTMENU:
            case WM_RBUTTONUP:
                ContextMenuRequested?.Invoke(this, new Point(x, y));
                handled = true;
                break;

            case NIN_BALLOONUSERCLICK:
                BalloonClicked?.Invoke(this, EventArgs.Empty);
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    private static int LoWord(IntPtr v) => (int)((long)v & 0xFFFF);
    private static int LoWordSigned(IntPtr v) => unchecked((short)((long)v & 0xFFFF));
    private static int HiWordSigned(IntPtr v) => unchecked((short)(((long)v >> 16) & 0xFFFF));

    /// <summary>Screen rect of the icon in pixels; fails (returns false) when the icon is in the overflow flyout.</summary>
    public bool TryGetIconRect(out Rect rectPixels)
    {
        var id = new NOTIFYICONIDENTIFIER
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = _host.Handle,
            uID = IconId,
        };
        if (Shell_NotifyIconGetRect(ref id, out RECT r) == 0)
        {
            rectPixels = new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top);
            return true;
        }
        rectPixels = default;
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hide();
        if (_hIcon != IntPtr.Zero) { DestroyIcon(_hIcon); _hIcon = IntPtr.Zero; }
        _host.RemoveHook(WndProc);
        _host.Dispose();
    }
}

/// <summary>
/// Shows a WPF ContextMenu at a screen-pixel anchor coming from the tray.
/// Two things are easy to get wrong and are handled here:
///  1. The menu must be able to take focus so it dismisses when the user clicks
///     away -> SetForegroundWindow on the tray host before opening, PostMessage
///     WM_NULL after (the classic Q135788 workaround).
///  2. Popup.HorizontalOffset / VerticalOffset with PlacementMode.AbsolutePoint
///     are DEVICE-INDEPENDENT units, while the tray gives us PIXELS.
/// </summary>
public static class TrayContextMenu
{
    public static void ShowAt(ContextMenu menu, IntPtr trayHostHwnd, Point anchorPixels)
    {
        var src = HwndSource.FromHwnd(trayHostHwnd);
        Point dip = anchorPixels;
        if (src?.CompositionTarget is { } ct)
        {
            Matrix m = ct.TransformFromDevice;
            dip = m.Transform(anchorPixels);
        }

        SetForegroundWindow(trayHostHwnd);

        menu.Placement = PlacementMode.AbsolutePoint;
        menu.HorizontalOffset = dip.X;
        menu.VerticalOffset = dip.Y;
        menu.StaysOpen = false;
        menu.IsOpen = true;

        // Let the menu message loop settle so the first Escape/outside click closes it.
        PostMessageW(trayHostHwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
    }
}

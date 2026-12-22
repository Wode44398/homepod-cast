using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Interop;

/// <summary>
/// 通知区域图标，零 WinForms 依赖。
///
/// 下面每一条都是**抄错了不报错、只是静默失效**的地方（出处
/// docs/research/desktop-shell-wpf.md §2.2 与坑清单 1–6）：
/// <list type="bullet">
/// <item>宿主 HWND 必须是「普通顶层窗口，只是永远不 Show」。**不能**用
///   message-only（HWND_MESSAGE）：官方文档明写 message-only 窗口
///   "does not receive broadcast messages"，而 "TaskbarCreated" 和单实例唤起
///   都是广播 —— 用了它资源管理器重启后图标就再也回不来。</item>
/// <item>uVersion = NOTIFYICON_VERSION_4 时，**wParam 里是屏幕像素坐标，
///   lParam 的低字是通知码、高字是图标 id** —— 和 v3 正好相反。</item>
/// <item>v4 下不带 NIF_SHOWTIP 就没有标准 tooltip。</item>
/// <item>NIM_SETVERSION 必须是 NIM_ADD 之后**另一次独立调用**。</item>
/// <item>不要用 guidItem 标识图标：GUID 会把图标绑到 exe 路径上，
///   用户一挪动单文件 exe 图标就永远不显示了。用 hWnd+uID。</item>
/// </list>
/// </summary>
public sealed class TrayIcon : IDisposable
{
    /// <summary>应用私有的回调消息号，WM_USER 之上随便挑一个。</summary>
    private const int TrayCallbackMessage = WM_USER + 0x40; // 0x0440
    private const uint IconId = 1;

    private readonly HwndSource _host;
    private readonly uint _wmTaskbarCreated;
    private IntPtr _hIcon;
    private bool _added;
    private bool _disposed;
    private string _tooltip = string.Empty;
    private byte[]? _lastIcoBytes;
    private readonly ClickCoalescer _clicks = ClickCoalescer.ForSystemDoubleClick();

    /// <summary>左键单击，或键盘上对图标按 Enter/空格。</summary>
    public event EventHandler? Activated;
    /// <summary>右键或上下文菜单键。参数是**屏幕像素**锚点。</summary>
    public event EventHandler<Point>? ContextMenuRequested;
    /// <summary>用户点了气泡通知。</summary>
    public event EventHandler? BalloonClicked;

    public TrayIcon()
    {
        var p = new HwndSourceParameters("HomePodCast.TrayHost")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            // WS_OVERLAPPED，不带 WS_VISIBLE、不带 WS_CHILD；ParentWindow 留 Zero，
            // 这样它是顶层窗口，才能收到广播消息。
            WindowStyle = 0,
            ExtendedWindowStyle = 0x00000080, // WS_EX_TOOLWINDOW：不出现在 Alt+Tab
            ParentWindow = IntPtr.Zero,
            UsesPerPixelOpacity = false,
        };
        _host = new HwndSource(p);
        _host.AddHook(WndProc);

        _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");

        // 万一本进程被提权而 Explorer 没有，UIPI 会丢掉这条广播。便宜的保险，不提权时无副作用。
        ChangeWindowMessageFilterEx(_host.Handle, _wmTaskbarCreated, MSGFLT_ALLOW, IntPtr.Zero);
    }

    /// <summary>宿主窗口句柄。单实例唤起消息也挂在它上面（顶层窗口才收得到广播）。</summary>
    public IntPtr Handle => _host.Handle;

    public string Tooltip
    {
        get => _tooltip;
        set
        {
            string v = value ?? string.Empty;
            if (v == _tooltip) return;
            _tooltip = v;
            if (_added) Modify(NIF_TIP);
        }
    }

    /// <summary>把外部的钩子挂到托盘宿主窗口上（单实例唤起、系统主题变更都走这里）。</summary>
    public void AddHook(HwndSourceHook hook) => _host.AddHook(hook);

    /// <summary>从磁盘 .ico 按当前小图标度量加载。</summary>
    public void SetIconFromFile(string path)
    {
        int cx = GetSystemMetrics(SM_CXSMICON);
        int cy = GetSystemMetrics(SM_CYSMICON);
        IntPtr h = LoadImageW(IntPtr.Zero, path, IMAGE_ICON, cx, cy, LR_LOADFROMFILE);
        if (h == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        _lastIcoBytes = null;
        SwapIcon(h);
    }

    /// <summary>托管 EmbeddedResource 里的 .ico。</summary>
    public void SetIconFromEmbedded(string resourceName)
        => SetIconFromIcoBytes(IconLoader.LoadEmbedded(resourceName));

    /// <summary>直接给 .ico 字节。字节被记住，DPI 变化时可以用 <see cref="ReloadIconForDpi"/> 重挑一帧。</summary>
    public void SetIconFromIcoBytes(byte[] ico)
    {
        _lastIcoBytes = ico;
        SwapIcon(IconLoader.TrayIconFromIcoBytes(ico));
    }

    /// <summary>
    /// WM_DPICHANGED 之后调一次：SM_CXSMICON 变了，要按新尺寸重新挑帧，
    /// 否则图标会被 shell 拉伸成糊的。
    /// </summary>
    public void ReloadIconForDpi()
    {
        if (_lastIcoBytes is { } b) SwapIcon(IconLoader.TrayIconFromIcoBytes(b));
    }

    private void SwapIcon(IntPtr h)
    {
        IntPtr old = _hIcon;
        _hIcon = h;
        if (_added) Modify(NIF_ICON);
        // 先换上再销毁旧的：反过来会有一瞬间 shell 拿着已销毁的 HICON。
        if (old != IntPtr.Zero) DestroyIcon(old);
    }

    public void Show()
    {
        if (_added) return;
        var data = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        if (!Shell_NotifyIconW(NIM_ADD, ref data))
        {
            // Explorer 可能还没起来；TaskbarCreated 广播到时会自动重试。
            return;
        }
        // 必须是 NIM_ADD 之后的**独立**调用，塞进上面那次是无效的。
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

    /// <summary>气泡通知。szInfoTitle/szInfo 是定长缓冲，超长必须自己截，否则 marshal 直接抛。</summary>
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
            // 资源管理器重启（或主显示器 DPI 变化）后，我们加过的图标全没了，从头再加一次。
            _added = false;
            Show();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg != TrayCallbackMessage) return IntPtr.Zero;

        // NOTIFYICON_VERSION_4 的打包方式：坐标在 wParam，通知码在 lParam 低字。
        int notification = LoWord(lParam);
        int x = LoWordSigned(wParam);
        int y = HiWordSigned(wParam);

        switch (notification)
        {
            case NIN_SELECT:
            case NIN_KEYSELECT:
            case WM_LBUTTONUP:
                // 一次左键单击会先后送来 WM_LBUTTONUP 和 NIN_SELECT：只认第一条（见 ClickCoalescer）
                if (_clicks.Accept()) Activated?.Invoke(this, EventArgs.Empty);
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

    /// <summary>图标的屏幕矩形（像素）。图标被折进溢出面板时返回 false。</summary>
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
        // 不 Dispose 会在托盘留一个「幽灵图标」，要用户鼠标划过才消失。
        Hide();
        if (_hIcon != IntPtr.Zero) { DestroyIcon(_hIcon); _hIcon = IntPtr.Zero; }
        _host.RemoveHook(WndProc);
        _host.Dispose();
    }
}

/// <summary>
/// 在托盘给的屏幕锚点上弹 WPF 的 ContextMenu。两个容易写错的点都在这里处理了：
/// <list type="number">
/// <item>菜单必须能拿到焦点，否则点别处不会消失 —— 打开前对托盘宿主窗口
///   SetForegroundWindow，打开后补一条 WM_NULL（经典的 Q135788 变通）。</item>
/// <item>托盘给的是**像素**，而 Popup 的 HorizontalOffset/VerticalOffset 是 **DIP**。
///   不换算的话高 DPI 下菜单会飞到屏幕外。</item>
/// </list>
/// </summary>
public static class TrayContextMenu
{
    public static void ShowAt(ContextMenu menu, IntPtr trayHostHwnd, Point anchorPixels)
    {
        var src = HwndSource.FromHwnd(trayHostHwnd);
        Point dip = anchorPixels;
        if (src?.CompositionTarget is { } ct)
        {
            // 注意：这个换算用的是**宿主窗口所在屏幕**的 DPI。多屏不同 DPI 且托盘在另一块屏上时会偏，
            // 稳妥做法是 TryGetIconRect + MonitorFromRect + GetDpiForMonitor。
            // 本机是单 DPI，按调研文档的说法这条路径未经验证，先用简单版。
            Matrix m = ct.TransformFromDevice;
            dip = m.Transform(anchorPixels);
        }

        SetForegroundWindow(trayHostHwnd);

        menu.Placement = PlacementMode.AbsolutePoint;
        menu.HorizontalOffset = dip.X;
        menu.VerticalOffset = dip.Y;
        menu.StaysOpen = false;
        menu.IsOpen = true;

        PostMessageW(trayHostHwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
    }
}

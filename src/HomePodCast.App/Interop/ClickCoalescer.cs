namespace HomePodCast.App.Interop;

/// <summary>
/// 把「同一次点击」送来的几条通知并成一次。
///
/// 托盘图标（NOTIFYICON_VERSION_4）被左键点一下，资源管理器会先后送来 WM_LBUTTONUP 和 NIN_SELECT 两条；
/// 键盘上按 Enter 时 NIN_KEYSELECT 也会来两条；双击则是两轮。每一条都当成一次「开 / 关主窗口」的话，
/// 一次点击就成了「显示再隐藏」。更糟的是这些通知是资源管理器**发送**过来的（不是投递进队列），
/// 第二条会在第一条处理到一半、窗口调用等别的进程回话时当场插进来，把 Show() 打断在半路。
///
/// 所以：收下一条之后，在系统的双击间隔之内再来的都不算数。
/// </summary>
public sealed class ClickCoalescer
{
    private long _last = long.MinValue / 2;

    public ClickCoalescer(long windowMs) => WindowMs = windowMs;

    /// <summary>窗口取系统的双击间隔（默认 500 ms），夹在 200–900 ms 之间。</summary>
    public static ClickCoalescer ForSystemDoubleClick()
        => new(Math.Clamp((long)Win32.GetDoubleClickTime(), 200, 900));

    public long WindowMs { get; }

    /// <summary>这一条算不算一次新的点击。只有算数的那条才会重新开始计时，被丢掉的不会把窗口往后拖。</summary>
    public bool Accept(long nowMs)
    {
        if (nowMs - _last < WindowMs) return false;
        _last = nowMs;
        return true;
    }

    public bool Accept() => Accept(Environment.TickCount64);
}

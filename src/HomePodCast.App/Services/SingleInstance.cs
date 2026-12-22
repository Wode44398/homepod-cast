using System.Threading;
using System.Windows.Interop;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Services;

/// <summary>
/// 单实例：Mutex 闸门 + RegisterWindowMessage 广播唤起。
///
/// 为什么用广播而不是命名管道：我们不需要传任何负载（只想说「把你自己显示出来」），
/// 二十来行就够，而且在第一实例还没造出主窗口时也能用。两个代价都在下面处理了：
/// <list type="bullet">
/// <item>HWND_BROADCAST 只到达**顶层**窗口 —— 所以接收方（托盘宿主窗口）不能是 message-only。</item>
/// <item>接收方进程自己是调不动 SetForegroundWindow 的 —— 所以由**新实例**（它此刻是前台进程，
///   用户刚双击了它）在广播**之前**调 AllowSetForegroundWindow(ASFW_ANY)。
///   顺序反了第一实例就只会闪任务栏。</item>
/// </list>
/// 哪天需要把 argv 传给已有实例，把广播换成 NamedPipeServerStream，
/// 但 AllowSetForegroundWindow 那句要留着。
/// </summary>
public sealed class SingleInstance : IDisposable
{
    // Local\ 把 mutex 限定在当前登录会话 —— 同一台机器上两个用户各跑一份，这对按用户运行的应用是对的。
    private const string MutexName = @"Local\HomePodCast.SingleInstance.{6E5A2F41-9C2B-4E64-9A6E-7C2E1B4A55D1}";
    private const string WakeMessageName = "HomePodCast.WakeUp.{6E5A2F41-9C2B-4E64-9A6E-7C2E1B4A55D1}";

    private readonly Mutex _mutex;
    private bool _owned;

    /// <summary>RegisterWindowMessage 对同名字符串在全系统返回同一个消息号，跨进程通信靠它。</summary>
    public static uint WakeMessage { get; } = RegisterWindowMessageW(WakeMessageName);

    private SingleInstance(Mutex m, bool owned) { _mutex = m; _owned = owned; }

    public bool IsFirstInstance => _owned;

    /// <summary>调用方**必须**把返回值存进字段：Mutex 被 GC 回收单实例就失效了。</summary>
    public static SingleInstance Acquire()
    {
        var m = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // 上一个实例被强杀时 mutex 处于 abandoned 状态，此时我们才是真正的第一实例。
            try
            {
                if (m.WaitOne(TimeSpan.Zero)) createdNew = true;
            }
            catch (AbandonedMutexException) { createdNew = true; }
        }
        return new SingleInstance(m, createdNew);
    }

    /// <summary>由**第二实例**在退出前调用。</summary>
    public static void SignalExistingInstance()
    {
        // 顺序关键：先放行前台权，再广播。
        AllowSetForegroundWindow(ASFW_ANY);
        PostMessageW(HWND_BROADCAST, WakeMessage, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>挂进托盘宿主窗口的 WndProc 里判一下。</summary>
    public static bool IsWakeMessage(int msg) => (uint)msg == WakeMessage;

    public void Dispose()
    {
        if (_owned) { try { _mutex.ReleaseMutex(); } catch { /* 已经释放过就算了 */ } _owned = false; }
        _mutex.Dispose();
    }
}

/// <summary>把隐藏/最小化的窗口拉回前台。</summary>
public static class WindowActivation
{
    /// <summary>
    /// SetForegroundWindow 只在系统允许时才成功（官方文档列了一串条件）。对我们来说：
    /// 托盘点击恢复时「调用进程收到了最后一次输入事件」成立，能成；
    /// 第二实例唤起时靠新实例的 AllowSetForegroundWindow 成立。
    ///
    /// 失败时系统会闪任务栏按钮，这是设计如此。
    /// **不要**去抄 AttachThreadInput + SetForegroundWindow 那套偷焦点的 hack。
    ///
    /// <paramref name="activate"/> 为 false 时只显示、不抢前台（离屏核对用）。
    ///
    /// 这里**不能**无条件 ShowWindow(SW_RESTORE)：它会把一扇 WPF 认为「已隐藏」的窗口直接亮出来，
    /// 而 WPF 不知情 —— 窗口里的子窗口（新界面的网页）仍按「隐藏」处理，用户看到的就是一扇空的黑窗口。
    /// 显示一律走 WPF 的 Show()；只有真的处在最小化时才 SW_RESTORE。
    /// </summary>
    public static void ForceShow(System.Windows.Window w, bool activate = true)
    {
        IntPtr h = new WindowInteropHelper(w).Handle;
        // 自愈：WPF 的记账和真窗口对不上（显示 / 隐藏曾被半路打断）时，先按 WPF 的规矩归到「隐藏」，再正常显示。
        if (h != IntPtr.Zero && w.IsVisible != IsWindowVisible(h)) Hide(w);

        if (!w.IsVisible) w.Show();
        if (w.WindowState == System.Windows.WindowState.Minimized)
            w.WindowState = System.Windows.WindowState.Normal;

        h = new WindowInteropHelper(w).Handle;
        if (h != IntPtr.Zero)
        {
            if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
            if (activate) SetForegroundWindow(h);
        }
        if (activate)
        {
            w.Activate();
            w.Focus();
        }
    }

    /// <summary>隐藏，并确认真窗口确实藏起来了（WPF 若以为「本来就藏着」会什么都不做）。</summary>
    public static void Hide(System.Windows.Window w)
    {
        w.Hide();
        IntPtr h = new WindowInteropHelper(w).Handle;
        if (h != IntPtr.Zero && IsWindowVisible(h)) ShowWindow(h, SW_HIDE);
    }

    /// <summary>用户此刻看不看得见这扇窗：WPF 认为显示着、真窗口也显示着、且没有最小化。</summary>
    public static bool IsShown(System.Windows.Window w)
    {
        if (!w.IsVisible || w.WindowState == System.Windows.WindowState.Minimized) return false;
        IntPtr h = new WindowInteropHelper(w).Handle;
        return h != IntPtr.Zero && IsWindowVisible(h) && !IsIconic(h);
    }

    /// <summary>最小化，并确认真的最小化了（WPF 只在它认为窗口显示着时才去做）。</summary>
    public static void Minimize(System.Windows.Window w)
    {
        w.WindowState = System.Windows.WindowState.Minimized;
        IntPtr h = new WindowInteropHelper(w).Handle;
        if (h != IntPtr.Zero && IsWindowVisible(h) && !IsIconic(h)) ShowWindow(h, SW_MINIMIZE);
    }
}

using System.Threading;
using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>
/// 只给端点 loopback 用的静音保活渲染流。
///
/// 【为什么需要】WASAPI 只在端点上**有活跃渲染流**时才往下推数据。系统完全没声音时，
/// 端点 loopback 一个包都不发（实测：4 秒 0 包、事件 20 次超时），不是"发带 SILENT 标记的空包"。
/// 在同一个端点上开一个共享模式渲染流、持续推静音，引擎就转起来了 ——
/// 实测立刻变成每 10 ms 一包，且 devicePosition 与交付帧数严格一致。
///
/// 【别和另一个老技巧搞混】"额外开一个事件驱动渲染流来驱动 loopback 的事件"那一套是
/// Win10 1703 之前的 workaround，现在不需要了（事件驱动 loopback 官方已支持）。
/// 这里保活的目的是让**引擎根本上跑起来**，不是为了拿事件。
///
/// 【代价】音频设备会一直保持唤醒（HDMI/省电休眠被抑制），并且我们的进程会出现在音量合成器里。
/// 走进程 loopback 就完全不需要这个类。
/// </summary>
internal sealed class SilentRenderKeepAlive : IDisposable
{
    /// <summary>推 100 ms 的缓冲，20 ms 补一次 —— 余量 5 倍，线程被抢一两次也不会见底。</summary>
    private const long BufferDuration100ns = 100 * 10_000L;
    private const int TopUpIntervalMs = 20;

    private readonly IAudioClient _client;
    private readonly IAudioRenderClient _render;
    private readonly uint _bufferFrames;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly Thread _thread;
    private int _disposed;

    private SilentRenderKeepAlive(IAudioClient client, IAudioRenderClient render, uint bufferFrames)
    {
        _client = client;
        _render = render;
        _bufferFrames = bufferFrames;
        _thread = new Thread(Pump) { IsBackground = true, Name = "SilentRenderKeepAlive" };
        _thread.Start();
    }

    /// <summary>
    /// 在指定端点上起一条静音渲染流。失败返回 null（保活是尽力而为：起不来只是退回到
    /// 补零路径，比抛异常把整条采集干掉强）。
    /// </summary>
    public static SilentRenderKeepAlive? TryStart(IMMDevice device)
    {
        IAudioClient? client = null;
        IAudioRenderClient? render = null;
        IntPtr pMix = IntPtr.Zero;
        try
        {
            Guid iid = Native.IID_IAudioClient;
            if (device.Activate(ref iid, Native.CLSCTX_ALL, IntPtr.Zero, out object? o) < 0 || o is null)
                return null;
            client = (IAudioClient)o;

            // 保活流用设备自己的 mix format —— 不要 AUTOCONVERTPCM，没必要让引擎为一串零做重采样。
            if (client.GetMixFormat(out pMix) < 0 || pMix == IntPtr.Zero) return null;

            // push 模式，不要事件：我们只是定期把缓冲填满，不需要被叫醒。
            // 注意这里 hnsBufferDuration 可以非 0，因为没带 EVENTCALLBACK。
            if (client.Initialize(AudClnt.SHAREMODE_SHARED, 0, BufferDuration100ns, 0, pMix, IntPtr.Zero) < 0)
                return null;
            if (client.GetBufferSize(out uint total) < 0 || total == 0) return null;

            Guid iidRender = Native.IID_IAudioRenderClient;
            if (client.GetService(ref iidRender, out object? ro) < 0 || ro is null) return null;
            render = (IAudioRenderClient)ro;

            // 先把整个缓冲预填成静音再 Start，否则一启动就欠载（glitch）。
            // ReleaseBuffer 带 SILENT 标记 = 不用真往里写零，引擎自己当零处理。
            if (render.GetBuffer(total, out _) == 0)
                render.ReleaseBuffer(total, AudClnt.BUFFERFLAGS_SILENT);

            if (client.Start() < 0) return null;

            var keepAlive = new SilentRenderKeepAlive(client, render, total);
            client = null;    // 所有权已转移，别在 finally 里放掉
            render = null;
            return keepAlive;
        }
        catch (InvalidCastException)
        {
            return null;
        }
        finally
        {
            if (pMix != IntPtr.Zero) Native.CoTaskMemFree(pMix);
            // 任何一步失败都会走到这里：把已经拿到的 COM 对象放掉。
            // 少放一个的后果是端点被我们赖着不放，用户在音量合成器里看到一个幽灵条目。
            ComUtil.Release(ref render);
            ComUtil.Release(ref client);
        }
    }

    private void Pump()
    {
        while (!_stop.IsSet)
        {
            // GetCurrentPadding = 引擎还没播的帧数；剩下的空间全部填静音。
            if (_client.GetCurrentPadding(out uint padding) == 0 && padding < _bufferFrames)
            {
                uint avail = _bufferFrames - padding;
                if (_render.GetBuffer(avail, out _) == 0)
                    _render.ReleaseBuffer(avail, AudClnt.BUFFERFLAGS_SILENT);
            }
            if (_stop.Wait(TopUpIntervalMs)) return;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Set();
        _thread.Join(500);
        try { _client.Stop(); } catch { /* 设备可能已经没了 */ }
        IAudioRenderClient? r = _render;
        IAudioClient? c = _client;
        ComUtil.Release(ref r);
        ComUtil.Release(ref c);
        _stop.Dispose();
    }
}

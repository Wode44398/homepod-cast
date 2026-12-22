using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>采集参数。采样格式固定 float32 交错，只让调用方选采样率和声道数。</summary>
public sealed class AudioCaptureOptions
{
    /// <summary>
    /// 目标采样率。WASAPI 带 AUTOCONVERTPCM 会替我们重采样，所以这里直接填 AirPlay 要的 44100
    /// 也行；想让下游 DSP 自己做高质量重采样，就填设备的混音率（见
    /// <see cref="AudioEndpointList.GetDefaultRenderMixFormat"/>）。
    /// </summary>
    public int SampleRate { get; init; } = 44100;

    /// <summary>目标声道数。&gt;2 声道的下混也由 WASAPI 做（实测 5.1 → 2ch 直接 S_OK）。</summary>
    public int Channels { get; init; } = 2;

    /// <summary>采集线程挂 MMCSS "Pro Audio"。失败不影响功能，只是抖动变大。</summary>
    public bool UseMmcss { get; init; } = true;

    /// <summary>
    /// 墙钟补零。关掉的话系统静音时时间轴会出洞，AirPlay 接收端会判死连接 ——
    /// 除非你确定走的是进程 loopback（它自带时钟，从不断供），否则别关。
    /// </summary>
    public bool ZeroFillOnStall { get; init; } = true;

    /// <summary>
    /// 请求的采集缓冲时长（毫秒）。0 = 让引擎自己定（端点 loopback 约 22 ms，进程 loopback 只有一个
    /// 引擎周期 10 ms）。缓冲只决定"我们晚来多久还不丢数据"，不增加延迟 —— 事件照样每个周期来一次。
    /// 进程 loopback 必须给：只有 10 ms 的话，采集线程被 GC 或调度耽搁一次就是一次丢帧。
    /// 引擎不接受这个值时自动退回 0。
    /// </summary>
    public int BufferDurationMs { get; init; }

    internal AudioCaptureFormat ToFormat() => AudioCaptureFormat.Float32(SampleRate, Channels);

    internal void Validate()
    {
        if (SampleRate is < 8000 or > 384000)
            throw new ArgumentOutOfRangeException(nameof(SampleRate), SampleRate, Msg.T("采样率超出合理范围", "Sample rate out of range"));
        if (Channels is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(Channels), Channels, Msg.T("声道数超出合理范围", "Channel count out of range"));
    }
}

/// <summary>
/// 两条 loopback 后端共用的采集泵：事件驱动循环、MMCSS、墙钟补零、断流重建、COM 释放。
/// 子类只负责"怎么拿到一个还没 Initialize 的 <c>IAudioClient</c>"。
///
/// 线程模型：一条专属 MTA 线程跑整个循环，<see cref="DataAvailable"/> 在这条线程上同步触发。
/// 回调里做重活会直接顶穿引擎周期 —— 环形缓冲交给别的线程，这条铁律没有例外。
///
/// 抽象成员 <c>CreateClient</c> 是 <c>private protected</c>，所以本类**只能在本程序集内派生** ——
/// 派生要用到 <c>IAudioClient</c> 等 internal 的 COM 接口，把它们公开出去只会让调用方
/// 直接碰到裸 vtable。外部要新后端就在这里加一个子类。
/// </summary>
public abstract class WasapiCaptureBase : IDisposable
{
    // ---- 下面每个常数都对应研究报告里的一条实测 ----

    /// <summary>等事件的超时。&gt; 2 个引擎周期（本机 10 ms），所以一次超时就意味着流真的停了。</summary>
    private const int EventWaitMs = 100;

    /// <summary>
    /// 判定"流停了"的门槛：25 ms 没有任何包。设备时钟与 QPC 之间那点 ppm 差异永远够不到这个值，
    /// 所以正常播放时一帧静音都不会插进去 —— 插进去就是可闻的咔哒声。
    /// </summary>
    private const long StallThreshold100ns = 25 * 10_000;

    /// <summary>单块补零的上限帧数。太大给下游造成突刺，太小回调次数暴涨。</summary>
    private const int MaxSilenceChunkFrames = 4096;

    /// <summary>
    /// 一次最多补这么长的零（毫秒）。空洞比它还长（电脑睡了一觉、采集线程卡死过）就不再硬补 ——
    /// 把时间轴原点往后挪，只补这一小段。下游（AirPlay 层）看得到自己的时间轴落后了多少，
    /// 该补静音还是重建会话由它决定；这里若照补，睡 8 小时醒来就是一口气吐 8 小时的零。
    /// </summary>
    private const int MaxFillMs = 500;

    /// <summary>
    /// 补零目标故意落后墙钟的量（10 ms = 一个引擎周期）。给"正在路上的那个包"留位置，
    /// 免得补完零它才到、把时间轴顶过头。
    /// </summary>
    private const int ZeroFillLagMs = 10;

    /// <summary>会话活过这么久就认为链路是好的，退避计数清零。</summary>
    private static readonly TimeSpan HealthySessionTime = TimeSpan.FromSeconds(5);

    private readonly AudioCaptureOptions _opt;
    private readonly object _gate = new();
    private readonly float[] _silence;

    private Thread? _thread;
    private ManualResetEventSlim _stop = new(false);
    private volatile bool _running;
    private volatile bool _rebuildRequested;
    private long _framesEmitted;
    /// <summary>补零时间轴的原点（QPC 100 ns）。Start 时取一次，跨会话重建也不重锚。</summary>
    private long _epoch100ns;

    protected WasapiCaptureBase(AudioCaptureOptions? options = null)
    {
        _opt = options ?? new AudioCaptureOptions();
        _opt.Validate();
        Format = _opt.ToFormat();
        _silence = new float[MaxSilenceChunkFrames * Format.Channels];
    }

    /// <summary>每块数据一次。**在采集线程上同步触发，不许阻塞。**</summary>
    public event CapturedAudioHandler? DataAvailable;

    /// <summary>一次会话失败了（正在退避重建）。不代表采集已经停止。</summary>
    public event Action<Exception>? Faulted;

    /// <summary>整条链重建完成（设备切换 / 被抢独占后恢复）。</summary>
    public event Action? StreamRestarted;

    /// <summary>交付给下游的格式。整个生命周期不变。</summary>
    public AudioCaptureFormat Format { get; }

    public CaptureStatistics Statistics { get; } = new();

    public bool IsRunning => _running;

    /// <summary>引擎实际给的采集缓冲（帧，按 <see cref="Format"/> 的采样率）。会话建好之前是 0。</summary>
    public int BufferFrames { get; private set; }

    /// <summary>自 Start 起交付的帧数（含补零）。等于下一块的 <c>StreamFrameOffset</c>。</summary>
    public long TotalFrames => Interlocked.Read(ref _framesEmitted);

    /// <summary>供日志/UI 显示的后端名。</summary>
    public abstract string BackendName { get; }

    /// <summary>
    /// 这条采集路径比端点 loopback 晚多少毫秒才把声音交到手里。端到端延迟的估计要把它加上。
    /// </summary>
    public virtual int ExtraCaptureLatencyMs => 0;

    /// <summary>本后端的 <c>pu64DevicePosition</c> 是否可用于漂移拟合。</summary>
    protected abstract bool DevicePositionUsable { get; }

    /// <summary>
    /// <c>DevicePosition</c> 的计数速率（= 端点混音采样率，帧/秒）。由子类在
    /// <see cref="CreateClient"/> 里填；0 = 不可用。见
    /// <see cref="CapturedAudioInfo.DevicePositionRate"/> 上的单位陷阱说明。
    /// </summary>
    private protected int DeviceClockRate { get; set; }

    /// <summary>
    /// 造一个还没 Initialize 的 <c>IAudioClient</c>。所有需要在会话结束时释放的东西
    /// （IMMDevice、保活流……）push 进 <paramref name="cleanup"/>，基类保证按**逆序**执行。
    /// 在采集线程（MTA）上调用。
    /// </summary>
    /// <summary>
    /// Initialize 时要不要带 <c>AUDCLNT_STREAMFLAGS_LOOPBACK</c>。
    ///
    /// 两条 loopback 后端都要（它们打开的是**渲染**端点，靠这个标志才能反过来读）。
    /// 真正的采集端点（麦克风、线路输入）**不能**带：那是采集端点本来就有的方向，
    /// 带上会 <c>AUDCLNT_E_WRONG_ENDPOINT_TYPE</c>。
    /// </summary>
    private protected virtual bool UseLoopbackFlag => true;

    private protected abstract IAudioClient CreateClient(IMMDeviceEnumerator enumerator, List<Action> cleanup);

    // =====================================================================

    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;
            ObjectDisposedException.ThrowIf(_disposed, this);
            _running = true;
            Interlocked.Exchange(ref _framesEmitted, 0);
            _epoch100ns = ComUtil.Qpc100ns();
            Statistics.Reset();
            // 换一个新的停止信号，而不是复用/Dispose 旧的：上一轮的采集线程如果卡在某个 COM
            // 调用里没能在 Join 超时内退出，它手上握的是**自己那一个**（已经 Set 过的）事件，
            // 一解开阻塞就会立刻退出；共用一个字段的话它会读到刚 Reset 的新事件而永远不退。
            // 旧的不 Dispose 是故意的 —— 那个线程可能还在用它，交给终结器处理。
            _stop = new ManualResetEventSlim(false);
            ManualResetEventSlim stopSignal = _stop;
            _thread = new Thread(() => ThreadMain(stopSignal))
            {
                IsBackground = true,
                Name = $"WasapiCapture({BackendName})",
                // MMCSS 才是真正起作用的那一手，这里只是兜底：MMCSS 挂不上时至少还高一档。
                Priority = ThreadPriority.Highest
            };
            // ActivateAudioInterfaceAsync 的完成回调是在 MTA 线程上来的；
            // 采集线程本身也必须 MTA，否则 COM 会给我们套一层跨单元代理，每次 GetBuffer 都要跨线程。
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    public void Stop()
    {
        Thread? t;
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            _stop.Set();
            t = _thread;
            _thread = null;
        }
        // 2 秒足够跑完一次 teardown；超时说明卡在某个 COM 调用里，硬等下去只会挂死 UI。
        t?.Join(2000);
    }

    private bool _disposed;

    public void Dispose()
    {
        Stop();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Dispose();
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>让采集线程在下一次唤醒时丢掉当前会话、重建整条链。可从任意线程调用。</summary>
    public void RequestRebuild() => _rebuildRequested = true;

    // =====================================================================

    private void ThreadMain(ManualResetEventSlim stop)
    {
        IntPtr mmcss = IntPtr.Zero;
        if (_opt.UseMmcss)
        {
            uint taskIndex = 0;                       // 首次必须传 0
            mmcss = Native.AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);
            // 失败返回 0（不是 INVALID_HANDLE_VALUE）。不抛 —— 降级跑起来比不跑好。
            if (mmcss != IntPtr.Zero) Native.AvSetMmThreadPriority(mmcss, Native.AVRT_PRIORITY_CRITICAL);
        }
        try
        {
            int backoffMs = 0;
            bool first = true;
            while (_running)
            {
                if (!first)
                {
                    Statistics.NoteRebuild();
                    try { StreamRestarted?.Invoke(); } catch { /* 订阅方的问题不能拖垮采集 */ }
                }
                first = false;

                long t0 = Stopwatch.GetTimestamp();
                bool faulted = false;
                try
                {
                    RunSession(stop);
                }
                catch (Exception ex)
                {
                    faulted = true;
                    try { Faulted?.Invoke(ex); } catch { /* 同上 */ }
                }

                if (!_running) break;

                // 干净退出（RequestRebuild / 默认设备切换）**不是失败**，立刻重建，一点都不等。
                // 这里如果也走退避，用户切一次设备就要静音 100 ms、切五次就是 1.6 s ——
                // [实测：--rebuild 700 跑 8 秒，退避吃掉 1.5 s 的时间轴]。
                if (!faulted) { backoffMs = 0; continue; }

                // 只有真出错才退避。活过 5 秒就当这条链是好的：偶发一次抖动不该把退避推到 2 秒。
                if (Stopwatch.GetElapsedTime(t0) >= HealthySessionTime) backoffMs = 0;
                backoffMs = backoffMs == 0 ? 100 : Math.Min(backoffMs * 2, 2000);
                if (stop.Wait(backoffMs)) break;
            }
        }
        catch (Exception ex)
        {
            // 兜底：.NET Core 下后台线程逃逸出去的异常会**直接杀掉整个进程**。
            // 正常路径都在内层 try 里接住了，这里防的是退避/信号那几行的意外
            // （例如 Dispose 抢在 Join 超时后把停止信号放掉了）。
            try { Faulted?.Invoke(ex); } catch { }
        }
        finally
        {
            if (mmcss != IntPtr.Zero) Native.AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    /// <summary>建链 → 泵到停止或致命 HRESULT → 严格逆序拆链。</summary>
    private void RunSession(ManualResetEventSlim stop)
    {
        var cleanup = new List<Action>(4);
        IMMDeviceEnumerator? enumerator = null;
        RebuildSignal? signal = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        AutoResetEvent? evt = null;
        IntPtr pFormat = IntPtr.Zero;
        bool started = false;

        try
        {
            enumerator = ComUtil.CreateDeviceEnumerator();

            // 设备变化只置一个 volatile 标志。官方文档三条铁律：回调里不能阻塞、
            // 不能调 Register/Unregister、不能释放 MMDevice 的最后一个引用。
            _rebuildRequested = false;
            signal = new RebuildSignal(() => _rebuildRequested = true);
            enumerator.RegisterEndpointNotificationCallback(signal);

            client = CreateClient(enumerator, cleanup);

            pFormat = AudioCaptureFormat.ToUnmanagedWaveFormat(Format);

            // AUTOCONVERTPCM 让引擎替我们重采样 + 下混 + 位深转换（这边一行 DSP 都不用写）；
            // SRC_DEFAULT_QUALITY 打开更好的重采样器，不带的话用低质量档。
            // 共享 + EVENTCALLBACK 时 hnsBufferDuration 和 hnsPeriodicity **都必须是 0**，
            // 否则 AUDCLNT_E_BUFDURATION_PERIOD_NOT_EQUAL；缓冲大小由引擎决定。
            uint flags = (UseLoopbackFlag ? AudClnt.STREAMFLAGS_LOOPBACK : 0u)
                       | AudClnt.STREAMFLAGS_EVENTCALLBACK
                       | AudClnt.STREAMFLAGS_AUTOCONVERTPCM
                       | AudClnt.STREAMFLAGS_SRC_DEFAULT_QUALITY;
            // 更正上面那句"都必须是 0"：那条限制（BUFDURATION_PERIOD_NOT_EQUAL）说的是**独占**模式。
            // 共享模式下 hnsPeriodicity 必须是 0，hnsBufferDuration 可以给 —— 微软自己的
            // ApplicationLoopback 示例就给了 20 ms。引擎不认时退回 0 再来一次。
            long bufferHns = _opt.BufferDurationMs * 10_000L;
            int hrInit = client.Initialize(AudClnt.SHAREMODE_SHARED, flags, bufferHns, 0, pFormat, IntPtr.Zero);
            if (hrInit < 0 && bufferHns != 0)
            {
                // Initialize 失败过的 client 不能再 Initialize（文档明说要换一个新的）。
                ComUtil.Release(ref client);
                client = CreateClient(enumerator, cleanup);
                hrInit = client.Initialize(AudClnt.SHAREMODE_SHARED, flags, 0, 0, pFormat, IntPtr.Zero);
            }
            ComUtil.ThrowIfFailed(hrInit, $"IAudioClient::Initialize({BackendName})");
            BufferFrames = client.GetBufferSize(out uint bufferFrames) >= 0 ? (int)bufferFrames : 0;

            evt = new AutoResetEvent(false);
            // SetEventHandle 必须在 Start 之前，否则 Start 返回 AUDCLNT_E_EVENTHANDLE_NOT_SET。
            ComUtil.ThrowIfFailed(client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle()),
                                  "IAudioClient::SetEventHandle");
            capture = ComUtil.GetService<IAudioCaptureClient>(client, Native.IID_IAudioCaptureClient,
                                                              "GetService(IAudioCaptureClient)");
            ComUtil.ThrowIfFailed(client.Start(), "IAudioClient::Start");
            started = true;

            Pump(capture, evt, stop);
        }
        finally
        {
            // 顺序有讲究：先 Stop（否则引擎还在往一个即将失效的缓冲里写），
            // 再放 COM 对象，最后才 Dispose 事件句柄 —— 反过来就是 use-after-free。
            if (started && client is not null)
            {
                try { client.Stop(); } catch { /* 设备已经没了，Stop 失败无所谓 */ }
            }
            ComUtil.Release(ref capture);
            ComUtil.Release(ref client);

            for (int i = cleanup.Count - 1; i >= 0; i--)
            {
                try { cleanup[i](); } catch { /* 拆链失败不能盖掉真正的异常 */ }
            }

            evt?.Dispose();
            if (pFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(pFormat);

            if (enumerator is not null)
            {
                if (signal is not null)
                {
                    try { enumerator.UnregisterEndpointNotificationCallback(signal); } catch { }
                }
                ComUtil.Release(ref enumerator);
            }
        }
    }

    private unsafe void Pump(IAudioCaptureClient capture, AutoResetEvent evt, ManualResetEventSlim stop)
    {
        int channels = Format.Channels;
        // 不知道计数速率就等于不可用 —— 下游拿 DevicePositionRate 当分母，
        // 给它一个 0 只会换来一次除零或一个无穷大的 ε。
        int devClockRate = DeviceClockRate;
        bool devPosUsable = DevicePositionUsable && devClockRate > 0;

        long lastPacket = ComUtil.Qpc100ns();

        // 重建（设备切换 / 被抢独占）会留下几十到几百 ms 的空洞。这里开场先把它补上，
        // 否则时间轴会**永久性地**短这一段：新会话一上来就有包，stall 判据永远不触发，
        // 那个洞就再也补不回来了，AirPlay 那头的音画同步会一直差着这个量。
        FillToWallClock(lastPacket, channels);

        var handles = new WaitHandle[] { evt, stop.WaitHandle };

        while (_running && !_rebuildRequested)
        {
            int w = WaitHandle.WaitAny(handles, EventWaitMs);
            if (w == 1) return;                       // Stop()
            if (w == WaitHandle.WaitTimeout) Statistics.NoteEventTimeout();

            long now = ComUtil.Qpc100ns();
            bool gotAny = false;

            // 一次唤醒可能积了多个包，全排空为止。GetBuffer / ReleaseBuffer 必须严格交替。
            while (true)
            {
                int hr = capture.GetBuffer(out IntPtr pData, out uint frames, out uint bflags,
                                           out ulong devPos, out ulong qpc);
                // AUDCLNT_S_BUFFER_EMPTY 是**成功码**，此时不能调 ReleaseBuffer。
                if (hr == AudClnt.S_BUFFER_EMPTY) break;
                if (hr < 0)
                {
                    // 这几类是"设备/资源没了"，抛出去让外层退避重建。
                    if (HrText.IsRecoverable(hr))
                        throw new WasapiException("IAudioCaptureClient::GetBuffer", hr);
                    // AUDCLNT_E_BUFFER_ERROR 是瞬时的（拿不到时间戳），等下一轮即可。
                    if (hr == AudClnt.E_BUFFER_ERROR) break;
                    throw new WasapiException("IAudioCaptureClient::GetBuffer", hr);
                }
                if (frames == 0)
                {
                    capture.ReleaseBuffer(0);
                    break;
                }

                gotAny = true;
                Statistics.NoteFlags(bflags);

                var info = new CapturedAudioInfo
                {
                    FrameCount = (int)frames,
                    Format = Format,
                    StreamFrameOffset = Interlocked.Read(ref _framesEmitted),
                    // TIMESTAMP_ERROR 时这个值是垃圾，置 0 让下游知道该丢弃这个点对。
                    Qpc100ns = (bflags & AudClnt.BUFFERFLAGS_TIMESTAMP_ERROR) != 0 ? 0 : (long)qpc,
                    DevicePosition = devPos,
                    DevicePositionRate = devClockRate,
                    IsDevicePositionUsable = devPosUsable,
                    Flags = bflags,
                    IsInjectedSilence = false
                };

                // 零拷贝：Span 直接盖在 WASAPI 的共享缓冲上。回调返回后这块内存立刻被 ReleaseBuffer
                // 交还引擎，所以订阅方要留数据必须自己拷走 —— 这一点写在 CapturedAudioHandler 的注释里。
                //
                // 【SILENT flag 不能当静音判据】实测 loopback 上它从不置位，即使交付的全是 0.0f。
                // 这里也就不做 Array.Clear —— 真置位时引擎给的缓冲本来就是零。
                var span = Transform(new ReadOnlySpan<float>((void*)pData, (int)frames * channels), channels);
                Emit(span, in info);
                Statistics.AddCaptured((int)frames);

                capture.ReleaseBuffer(frames);
            }

            if (gotAny) { lastPacket = now; continue; }

            // ---- 墙钟补零 ----
            // 端点 loopback 在系统没声音时**一个包都不发**（实测 4 秒 0 包、事件 20 次超时），
            // 而 AirPlay 流一断供接收端就判死，所以必须自己把时间轴填满。
            // 只在真的停流（> 2 个引擎周期没包）时补：设备时钟和 QPC 之间那点 ppm 差异永远
            // 够不到这个门槛，所以正常播放时一帧静音都不会插进去（插进去就是咔哒声）。
            if (now - lastPacket > StallThreshold100ns) FillToWallClock(now, channels);
        }
    }

    /// <summary>
    /// 把时间轴补齐到墙钟。返回补进去的帧数。
    ///
    /// 不漂的原因：<c>_epoch100ns</c> 在 Start 时取一次、整个生命周期不变，
    /// <c>_framesEmitted</c> 单调累加（真实帧 + 补零帧），所以每次都是对着**同一个原点**算差额，
    /// 不存在"每次补零把上一次的残余误差归零"那种累积。
    /// 设备时钟比 QPC 快时差额为负，直接什么都不做 —— **只补不丢**，一个真实帧都不扔。
    /// 真正的 ppm 级时钟纪律交给 AirPlay 层（它有 RTP 时间戳和接收端同步），
    /// 采集层只负责"真实帧一个不丢，墙钟空洞用零填上"。
    /// </summary>
    private int FillToWallClock(long now, int channels)
    {
        if (!_opt.ZeroFillOnStall) return 0;

        int sampleRate = Format.SampleRate;
        // 故意落后墙钟 10 ms（一个引擎周期），给"正在路上的那个包"留位置。
        long target = (now - _epoch100ns) * sampleRate / 10_000_000L
                    - (long)sampleRate * ZeroFillLagMs / 1000;
        long shortfall = target - Interlocked.Read(ref _framesEmitted);
        if (shortfall <= 0) return 0;

        long maxFill = (long)sampleRate * MaxFillMs / 1000;
        if (shortfall > maxFill)
        {
            // 空洞太长：把原点往后挪掉多出来的部分，只补 maxFill（理由见 MaxFillMs）。
            _epoch100ns += (shortfall - maxFill) * 10_000_000L / sampleRate;
            Statistics.NoteSkippedGap(shortfall - maxFill);
            shortfall = maxFill;
        }

        int filled = 0;
        while (shortfall > 0 && _running && !_rebuildRequested)
        {
            int n = (int)Math.Min(shortfall, MaxSilenceChunkFrames);
            var info = new CapturedAudioInfo
            {
                FrameCount = n,
                Format = Format,
                StreamFrameOffset = Interlocked.Read(ref _framesEmitted),
                Qpc100ns = 0,
                DevicePosition = 0,
                DevicePositionRate = 0,
                IsDevicePositionUsable = false,
                Flags = 0,
                IsInjectedSilence = true
            };
            // _silence 是预分配的、永远保持全零的缓冲 —— 补零路径同样零分配。
            Emit(_silence.AsSpan(0, n * channels), in info);
            Statistics.AddInjected(n);
            shortfall -= n;
            filled += n;
        }
        return filled;
    }

    /// <summary>
    /// 真实包交给订阅方之前的最后一道加工（补零包不经过这里）。默认原样放行（零拷贝）。
    /// 派生类要改样本就拷到自己的缓冲里再返回 —— 入参盖在 WASAPI 的共享缓冲上，不能原地写。
    /// 在采集线程上调用，不许分配、不许阻塞。
    /// </summary>
    private protected virtual ReadOnlySpan<float> Transform(ReadOnlySpan<float> samples, int channels) => samples;

    private void Emit(ReadOnlySpan<float> samples, in CapturedAudioInfo info)
    {
        var handler = DataAvailable;
        if (handler is not null) handler(samples, in info);
        Interlocked.Add(ref _framesEmitted, info.FrameCount);
    }

    /// <summary>
    /// IMMNotificationClient 的最小实现：**只置一个标志**。
    /// 官方文档三条铁律（回调不能阻塞 / 不能在回调里 Register-Unregister / 不能在回调里释放
    /// MMDevice 的最后一个引用）决定了这里除了置位什么都不能干；重活由采集线程下一次唤醒时做。
    /// </summary>
    private sealed class RebuildSignal : IMMNotificationClient
    {
        private readonly Action _onChange;
        public RebuildSignal(Action onChange) => _onChange = onChange;

        public int OnDeviceStateChanged(string id, uint state) { _onChange(); return 0; }
        public int OnDeviceAdded(string id) => 0;
        public int OnDeviceRemoved(string id) { _onChange(); return 0; }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? id)
        {
            // 只关心"默认播放设备"。eCommunications 是通话设备，跟着它切会在接电话时莫名其妙断流。
            if (flow == EDataFlow.eRender && role is ERole.eConsole or ERole.eMultimedia) _onChange();
            return 0;
        }

        public int OnPropertyValueChanged(string id, PROPERTYKEY key) => 0;
    }
}

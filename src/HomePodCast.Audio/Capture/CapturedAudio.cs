using System.Threading;
using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>
/// 一块采集数据的元信息。数据本身走 <c>ReadOnlySpan&lt;float&gt;</c> 单独传，
/// 不放进这个结构里 —— 放进来就得有个 byte[]/Memory，那就必须每包分配一次，
/// 而这条回调路径是在 MMCSS 实时线程上跑的，一次 GC 就是一次可闻的抖动。
/// </summary>
public readonly struct CapturedAudioInfo
{
    /// <summary>本块的帧数（每帧 <see cref="AudioCaptureFormat.Channels"/> 个 float）。</summary>
    public int FrameCount { get; init; }

    /// <summary>采样率 / 声道数。采集期间不变；变了会先触发一次重建。</summary>
    public AudioCaptureFormat Format { get; init; }

    /// <summary>
    /// 本块第一帧在整条流里的序号（自 Start 起算，**含补进去的静音**）。
    /// 单调递增，是上层做时间轴对齐的唯一可信凭据。
    /// </summary>
    public long StreamFrameOffset { get; init; }

    /// <summary>
    /// WASAPI 给的包时间戳，100 ns 单位，与 <c>ComUtil.Qpc100ns()</c> 同一口径可直接相减。
    /// 0 = 不可用（TIMESTAMP_ERROR 或补零块）。
    ///
    /// 【相位坑】这个值**不是"现在"**：实测端点 loopback 的 now−qpc ≈ −10.9 ms（时间戳在未来，
    /// 因为 loopback 抽头在 DAC 之前），进程 loopback ≈ +10.2 ms（在过去）。
    /// 两个偏移都是常数，当单调锚点没问题，当墙钟用就错了。
    /// </summary>
    public long Qpc100ns { get; init; }

    /// <summary>
    /// <c>GetBuffer</c> 的 pu64DevicePosition。DSP 层用 (Qpc100ns, DevicePosition) 点对做最小二乘
    /// 拟合来估设备真实采样率（60 s 窗能到 &lt;1 ppm）。
    ///
    /// 【只有端点 loopback 能用】实测进程 loopback 上它**每包重置**（1500 包里 1499 次不连续），
    /// 所以要先看 <see cref="IsDevicePositionUsable"/>，别无脑拟合。
    ///
    /// 【单位陷阱，会静默毁掉漂移估计】它数的是**设备时钟的帧**，不是我们交付的帧。
    /// AUTOCONVERTPCM 在做 48k→44.1k 时，一个包交付 441 帧，DevicePosition 却前进 480。
    /// [本机实测 2026-09-06：497 个包，devPos 跨度 / QPC 跨度 = 47999.7 Hz，
    ///  而交付帧率是 44100 Hz]。拿 44100 当分母算 ε 会得到 +8.8%，重采样 trim 直接跑飞。
    /// 分母必须用 <see cref="DevicePositionRate"/>。
    /// （调研报告 §2.5 说的"devPos span == framesEmitted 严格一致"，是在**请求格式 = 混音格式**
    ///  即不发生重采样的前提下测的，别当成通用结论。）
    /// </summary>
    public ulong DevicePosition { get; init; }

    /// <summary>
    /// <see cref="DevicePosition"/> 的计数速率（帧/秒）= 端点的混音采样率。0 = 不可用。
    /// 漂移用它做分母：<c>ε = slope(devPos, qpcSeconds) / DevicePositionRate − 1</c>。
    /// ε 是无量纲的，所以除对了分母之后可以直接用到交付流上。
    /// </summary>
    public int DevicePositionRate { get; init; }

    /// <summary>本后端的 DevicePosition 是否可信。进程 loopback 恒为 false。</summary>
    public bool IsDevicePositionUsable { get; init; }

    /// <summary>原始 AUDCLNT_BUFFERFLAGS_*；补零块恒为 0。</summary>
    public uint Flags { get; init; }

    /// <summary>
    /// 上一包和这一包之间设备丢过数据。DSP 的漂移回归窗口必须在这里清空重来
    /// （DevicePosition 会跳），而且这次跳变不能算进队列误差。
    /// </summary>
    public bool IsDiscontinuity => (Flags & AudClnt.BUFFERFLAGS_DATA_DISCONTINUITY) != 0;

    /// <summary>
    /// 设备置了 AUDCLNT_BUFFERFLAGS_SILENT，数据要当零看。
    /// 【别拿它当静音检测】实测 loopback 上这个 flag **从不置位**，即便交付的全是 0.0f。
    /// NAudio 那种 <c>if (flags &amp; SILENT) 补零</c> 的写法在我们的场景里是死代码。
    /// </summary>
    public bool IsSilentFlagged => (Flags & AudClnt.BUFFERFLAGS_SILENT) != 0;

    /// <summary>时间戳不可信（此时 <see cref="Qpc100ns"/> 已被置 0）。漂移拟合要丢弃这个点对。</summary>
    public bool IsTimestampError => (Flags & AudClnt.BUFFERFLAGS_TIMESTAMP_ERROR) != 0;

    /// <summary>
    /// 这块是墙钟补出来的静音，不是设备采到的。
    /// AirPlay 流一旦断供就会被接收端判死，所以宁可补零也不能让时间轴出洞。
    /// </summary>
    public bool IsInjectedSilence { get; init; }
}

/// <summary>
/// 采集回调。<paramref name="interleaved"/> 是交错 float32，长度 =
/// <c>info.FrameCount * info.Format.Channels</c>，**只在回调期间有效**
/// （它直接指向 WASAPI 的共享缓冲，回调一返回就 ReleaseBuffer 了）。
/// 要留着用必须自己拷走。回调里不许阻塞、不许做 ALAC 编码或网络发送。
/// </summary>
public delegate void CapturedAudioHandler(ReadOnlySpan<float> interleaved, in CapturedAudioInfo info);

/// <summary>
/// 采集统计。全部用 <see cref="Interlocked"/> 更新，可以在任意线程读快照。
/// 这些数字是判断"采集这层有没有问题"的唯一手段，UI/日志务必暴露出来。
/// </summary>
public sealed class CaptureStatistics
{
    private long _totalFrames;
    private long _capturedFrames;
    private long _injectedSilenceFrames;
    private long _packets;
    private long _silenceBlocks;
    private long _discontinuities;
    private long _timestampErrors;
    private long _eventTimeouts;
    private long _rebuilds;

    /// <summary>交付给下游的总帧数（真实帧 + 补零帧）。这是时间轴长度。</summary>
    public long TotalFrames => Interlocked.Read(ref _totalFrames);
    /// <summary>设备真正采到的帧数。</summary>
    public long CapturedFrames => Interlocked.Read(ref _capturedFrames);
    /// <summary>墙钟补出来的静音帧数。端点 loopback 在系统没声音时全靠它。</summary>
    public long InjectedSilenceFrames => Interlocked.Read(ref _injectedSilenceFrames);
    /// <summary>WASAPI 交付的包数。</summary>
    public long Packets => Interlocked.Read(ref _packets);
    /// <summary>补零块数（一块可能有多帧）。</summary>
    public long SilenceBlocks => Interlocked.Read(ref _silenceBlocks);
    /// <summary>AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY 次数 —— **丢帧告警就看这个**。</summary>
    public long Discontinuities => Interlocked.Read(ref _discontinuities);
    /// <summary>AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR 次数。</summary>
    public long TimestampErrors => Interlocked.Read(ref _timestampErrors);
    /// <summary>等事件超时次数。正常流上应该恒为 0；非 0 说明引擎停了或线程被饿死。</summary>
    public long EventTimeouts => Interlocked.Read(ref _eventTimeouts);
    /// <summary>整条链重建次数（设备切换 / 被抢独占 / 服务重启）。</summary>
    public long Rebuilds => Interlocked.Read(ref _rebuilds);

    internal void AddCaptured(int frames)
    {
        Interlocked.Add(ref _capturedFrames, frames);
        Interlocked.Add(ref _totalFrames, frames);
        Interlocked.Increment(ref _packets);
    }

    internal void AddInjected(int frames)
    {
        Interlocked.Add(ref _injectedSilenceFrames, frames);
        Interlocked.Add(ref _totalFrames, frames);
        Interlocked.Increment(ref _silenceBlocks);
    }

    internal void NoteFlags(uint flags)
    {
        if ((flags & AudClnt.BUFFERFLAGS_DATA_DISCONTINUITY) != 0) Interlocked.Increment(ref _discontinuities);
        if ((flags & AudClnt.BUFFERFLAGS_TIMESTAMP_ERROR) != 0) Interlocked.Increment(ref _timestampErrors);
    }

    internal void NoteEventTimeout() => Interlocked.Increment(ref _eventTimeouts);
    internal void NoteRebuild() => Interlocked.Increment(ref _rebuilds);

    private long _skippedGapFrames;

    /// <summary>因为空洞太长而没有补零、直接跳过的帧数（睡眠唤醒、采集线程长时间卡住）。</summary>
    public long SkippedGapFrames => Interlocked.Read(ref _skippedGapFrames);

    internal void NoteSkippedGap(long frames) => Interlocked.Add(ref _skippedGapFrames, frames);

    internal void Reset()
    {
        Interlocked.Exchange(ref _totalFrames, 0);
        Interlocked.Exchange(ref _capturedFrames, 0);
        Interlocked.Exchange(ref _injectedSilenceFrames, 0);
        Interlocked.Exchange(ref _packets, 0);
        Interlocked.Exchange(ref _silenceBlocks, 0);
        Interlocked.Exchange(ref _discontinuities, 0);
        Interlocked.Exchange(ref _timestampErrors, 0);
        Interlocked.Exchange(ref _eventTimeouts, 0);
        Interlocked.Exchange(ref _rebuilds, 0);
    }

    public override string ToString() =>
        Msg.T($"总帧 {TotalFrames}（真实 {CapturedFrames} / 补零 {InjectedSilenceFrames}）", $"frames {TotalFrames} (captured {CapturedFrames} / zero-filled {InjectedSilenceFrames})") +
        Msg.T($" 包 {Packets} 补零块 {SilenceBlocks} 断流 {Discontinuities}", $" packets {Packets} silent blocks {SilenceBlocks} gaps {Discontinuities}") +
        Msg.T($" 时间戳错 {TimestampErrors} 事件超时 {EventTimeouts} 重建 {Rebuilds}", $" timestamp errors {TimestampErrors} event timeouts {EventTimeouts} rebuilds {Rebuilds}");
}

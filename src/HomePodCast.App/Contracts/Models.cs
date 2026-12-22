using System.Net;
using HomePodCast.Core.Discovery;

namespace HomePodCast.App.Contracts;

/// <summary>会话状态机。对应 ui-spec 第 5 节的那张表，UI 的状态点颜色由它决定。</summary>
public enum SessionState
{
    /// <summary>灰点：什么都没连。</summary>
    Idle,
    /// <summary>黄点：正在跑 pair-setup / pair-verify / SETUP。</summary>
    Pairing,
    /// <summary>蓝点：RTSP 会话已建立，但还没送音频。</summary>
    Connected,
    /// <summary>绿点呼吸：正在推流。</summary>
    Streaming,
    /// <summary>橙点：链路断了，正在按退避重试。</summary>
    Reconnecting,
    /// <summary>灰点：被别的设备（如 iPhone 投屏）接管了。</summary>
    Preempted,
    /// <summary>红点：重试耗尽或配对失败，等用户动作。</summary>
    Failed,
}

/// <summary>AirPlay 大版本。由 TXT 的 <c>ft</c> 位图决定，**不是**看机型串。</summary>
public enum AirPlayGeneration
{
    AirPlay1,
    AirPlay2,
}

/// <summary>音源四选一，对应 ui-spec 2.2 的分段控件。</summary>
public enum AudioSourceKind
{
    /// <summary>跟随系统默认播放设备的 loopback。</summary>
    SystemMix,
    /// <summary>指定某个渲染/采集端点。</summary>
    SpecificDevice,
    /// <summary>只抓某个进程的声音（Win11 进程 loopback）。</summary>
    SpecificProcess,
    /// <summary>本地音频文件。</summary>
    LocalFile,
}

/// <summary>主题模式。</summary>
public enum AppTheme
{
    System,
    Light,
    Dark,
}

/// <summary>关闭按钮的行为。</summary>
public enum CloseAction
{
    /// <summary>隐藏到托盘（默认）。</summary>
    HideToTray,
    /// <summary>真退出。</summary>
    Exit,
}

/// <summary>抖动（dither）策略，对应设置页「音频」一节。</summary>
public enum DitherMode
{
    /// <summary>TPDF + 噪声整形（默认）。</summary>
    TpdfNoiseShaped,
    TpdfOnly,
    Off,
}

/// <summary>重采样质量（抽头数不同）。</summary>
public enum ResampleQuality
{
    Standard,
    High,
}

/// <summary>
/// 一台被发现的 AirPlay 接收端。
///
/// 三个徽章字段的判据全部来自 mDNS TXT，出处见
/// docs/research/pyatv-authoritative-corrections.md：
/// <c>AirPlay2</c> 看 <c>ft</c> 的 bit38/48；<c>RequiresPassword</c> 看 <c>sf &amp; 0x80</c>；
/// <c>HomeMembersOnly</c> 看 <c>acl == 1</c>。
/// **不要拿机型串（am）推断能力** —— 第三方接收端会伪装成 Apple 机型。
/// </summary>
/// <param name="Id">稳定唯一键，用 mDNS 服务实例名（不是设备名，设备名用户随时会改）。</param>
/// <param name="Name">显示名，如「卧室」。</param>
/// <param name="Model">TXT 的 <c>am</c> 原文，如 <c>AudioAccessory6,1</c>。</param>
/// <param name="Address">解析出的 IPv4/IPv6 地址。</param>
/// <param name="Port">RTSP 端口（AirPlay2 一般是 7000 上的 airplay 服务或 raop 的端口）。</param>
/// <param name="Firmware">TXT 的 <c>vs</c> / <c>srcvers</c>，如 <c>AirTunes/960.13.1</c>。</param>
public sealed record DiscoveredDevice(
    string Id,
    string Name,
    string? Model,
    IPAddress Address,
    int Port,
    AirPlayGeneration Generation,
    bool RequiresPassword,
    bool HomeMembersOnly,
    string? Firmware)
{
    /// <summary>人类可读机型名，复用 Core 里的映射表。</summary>
    public string ModelText => Localization.Loc.CurrentCulture == "en-US" ? AirplayModel.EnglishName(Model) : AirplayModel.DisplayName(Model);

    /// <summary>图标类别，复用 Core 里的映射表。</summary>
    public DeviceIconKind IconKind => AirplayModel.IconKind(Model);

    /// <summary>「仅限家庭」的设备根本连不上，列表里要整行置灰不可点（ui-spec 2.1）。</summary>
    public bool IsSelectable => !HomeMembersOnly;
}

/// <summary>会话状态的一次快照。协议线程用它一次性推给 UI，避免 UI 去拉一堆彼此不一致的属性。</summary>
/// <param name="State">当前状态。</param>
/// <param name="DeviceId">当前设备的 <see cref="DiscoveredDevice.Id"/>，未连接时为 null。</param>
/// <param name="Detail">状态副标题，如「正在配对…」「重连中 (2/5)」。已本地化。</param>
/// <param name="ErrorMessage">失败话术。**必须给出下一步动作**（ui-spec 第 5 节）。</param>
/// <param name="ReconnectAttempt">当前是第几次重连，0 表示不在重连。</param>
/// <param name="ReconnectMax">重连上限。</param>
public readonly record struct SessionSnapshot(
    SessionState State,
    string? DeviceId,
    string? Detail,
    string? ErrorMessage,
    int ReconnectAttempt,
    int ReconnectMax);

/// <summary>
/// 延迟档位。
///
/// <para><b>Frames 是「缓冲提前量」，可以是负数。</b>它的含义是：我们此刻发出去的一帧，
/// 被声明成多少帧之后播放。真机（HomePod 二代）实测，端到端延迟 = 这个提前量 + 一个固定量
/// （见 <c>LatencyTuning.FixedOverheadMs</c>）：设备总是在我们声明的时刻<b>之后约 250 ms</b>
/// 才出声，而它真正需要的只是「包在出声前约 90 ms 到手」。所以提前量可以一路压到负值 ——
/// 声明的播放时刻已经过去了，设备照样按时放出来。实测提前量 −120 ms 时声音完整，
/// −170 ms 开始碎，−220 ms 以下完全无声。</para>
///
/// <para>老版本把这个数当成 SETUP 里的 latency 字段直接用，所以最低只能到 11025（250 ms），
/// 端到端 560 ms 上下。现在 latency 字段固定在验证过的 11025，往下压靠的是挪时间轴锚点
/// （<c>RaopSessionOptions.AnchorAdvanceFrames</c>）。</para>
/// </summary>
/// <param name="Key">本地化字符串键的后缀，如 <c>Balanced</c>。</param>
/// <param name="Frames">缓冲提前量（44.1 kHz 帧），可为负。</param>
/// <param name="Experimental">true 时 UI 打「实验」标：余量很小，网络一抖就断音。</param>
public sealed record LatencyPreset(string Key, int Frames, bool Experimental)
{
    /// <summary>缓冲提前量的毫秒数（可为负）。</summary>
    public int BufferMilliseconds => (int)Math.Round(Frames * 1000.0 / 44100.0);

    /// <summary>
    /// 预计的端到端延迟（毫秒）：电脑出声 → HomePod 出声。界面上显示的就是这个数，
    /// 用户拿它去播放器里填音画偏移。
    /// </summary>
    public int Milliseconds => BufferMilliseconds + LatencyPresets.FixedOverheadMs;
}

/// <summary>五个档位。数值全部来自真机实测（2026-12，HomePod 二代 / 同一局域网）。</summary>
public static class LatencyPresets
{
    /// <summary>
    /// 缓冲提前量之外的固定部分（毫秒）：设备在声明时刻之后固定再等的约 250 ms，
    /// 加上我们这边采集 + 处理的 20 ms 上下。
    ///
    /// 怎么来的：用蓝牙耳机麦克风量「参考信号起点 → 麦克风听到的起点」，六个提前量
    /// （+230 … −120 ms）下「实测 − 提前量」是 321…333 ms，均值 327。这 327 里含耳机通话麦克风
    /// 自己的传输延迟；从「声音在提前量 −120 ms 完整、−170 ms 破碎」反推设备的固定量就是
    /// AirPlay 经典的 11025 帧 = 250 ms（设备自报包到达→出声要 87 ms，250 − 87 = 163，正好落在
    /// 那两个点之间），于是麦克风自身约占 55 ms，扣掉它得到这里的 270。±30 ms 的不确定度。
    /// </summary>
    public const int FixedOverheadMs = 270;

    /// <summary>提前量 −125 ms：设备只剩约 35 ms 的余量，丢一个包靠重传刚好救得回来。</summary>
    public static readonly LatencyPreset Extreme = new("Extreme", -5513, Experimental: true);
    /// <summary>提前量 −75 ms：余量约 85 ms，有线或好 Wi-Fi 下稳。</summary>
    public static readonly LatencyPreset Low = new("Low", -3308, Experimental: false);
    /// <summary>出厂默认。提前量 0：余量约 160 ms。</summary>
    public static readonly LatencyPreset Balanced = new("Balanced", 0, Experimental: false);
    /// <summary>提前量 +250 ms：就是老版本的最低档。</summary>
    public static readonly LatencyPreset Stable = new("Stable", 11025, Experimental: false);
    /// <summary>提前量 +750 ms。</summary>
    public static readonly LatencyPreset VeryStable = new("VeryStable", 33075, Experimental: false);

    public static readonly IReadOnlyList<LatencyPreset> All =
        [Extreme, Low, Balanced, Stable, VeryStable];

    public static LatencyPreset FromFrames(int frames) =>
        All.FirstOrDefault(p => p.Frames == frames) ?? Balanced;

    /// <summary>
    /// 老版本（档位 = SETUP latency 帧数）存下来的值换成新档位：按「第几档」对应，
    /// 这样原来选最低档的人升级后还是最低档。认不出来的值给默认档。
    /// </summary>
    public static LatencyPreset FromLegacyFrames(int legacyFrames) => legacyFrames switch
    {
        11025 => Extreme,
        22050 => Low,
        44100 => Balanced,
        66150 => Stable,
        88200 => VeryStable,
        _ => Balanced,
    };
}
/// <summary>一个音频渲染/采集端点。</summary>
/// <param name="Id">MMDevice 的 endpoint id。</param>
/// <param name="Name">「扬声器 (Realtek...)」。</param>
/// <param name="IsDefault">是否是当前默认播放设备。</param>
/// <param name="IsCapture">true 表示这是采集端点（如「立体声混音」），不是渲染端点。</param>
public sealed record AudioEndpointInfo(string Id, string Name, bool IsDefault, bool IsCapture);

/// <summary>一个当前有音频会话的进程。</summary>
/// <param name="ProcessId">PID。</param>
/// <param name="ProcessName">进程名，如 <c>chrome</c>。</param>
/// <param name="WindowTitle">主窗口标题，可能为空。</param>
/// <param name="IconPngBytes">进程图标的 PNG 字节，取不到时为 null。UI 只在这里拿图标，不自己去 P/Invoke。</param>
public sealed record AudioSessionInfo(int ProcessId, string ProcessName, string? WindowTitle, byte[]? IconPngBytes);

/// <summary>当前采集到的 PCM 格式，用于 ui-spec 2.2 的副标题。</summary>
/// <param name="SampleRate">采样率。</param>
/// <param name="BitsPerSample">位深。</param>
/// <param name="IsFloat">是否浮点。</param>
/// <param name="Channels">声道数。</param>
public readonly record struct AudioFormatInfo(int SampleRate, int BitsPerSample, bool IsFloat, int Channels)
{
    /// <summary>44.1k 源不需要重采样，UI 要显示「直通，无重采样」而不是一个 1:1 的比率。</summary>
    public bool NeedsResample => SampleRate != 44100;
}

/// <summary>电平表的一次采样。是 readonly record struct，读它不产生任何堆分配（60fps 下这点很关键）。</summary>
/// <param name="LeftPeak">左声道峰值，线性 0..1+（&gt;1 表示已削波）。</param>
/// <param name="LeftRms">左声道 RMS，线性。</param>
/// <param name="RightPeak">右声道峰值。</param>
/// <param name="RightRms">右声道 RMS。</param>
public readonly record struct LevelSample(float LeftPeak, float LeftRms, float RightPeak, float RightRms)
{
    public static readonly LevelSample Silence = new(0f, 0f, 0f, 0f);
}

/// <summary>诊断面板一行行的数据（ui-spec 2.6）。1Hz 拉取即可。</summary>
public readonly record struct DiagnosticsSnapshot(
    TimeSpan Elapsed,
    long PacketsSent,
    long FramesSent,
    int RetransmitRequests,
    int RetransmitAnswered,
    int QueueTargetMs,
    int QueueActualMs,
    double ClockDriftPpm,
    double ResampleRatio,
    int RtspRoundTripMs,
    bool SessionKeyEstablished,
    string? ReceiverAgent,
    string? ReceiverModel,
    // ---- 以下是后加的，全部带默认值，老的构造点不用动 ----
    /// <summary>实测的缓冲提前量（毫秒，平滑过）：此刻发出的帧排在多久之后播。推流中才有意义。</summary>
    double BufferActualMs = 0,
    /// <summary>当前档位要求的缓冲提前量（毫秒）。</summary>
    double BufferTargetMs = 0,
    /// <summary>估计的端到端延迟（毫秒）= 实测提前量 + 固定开销。没在推流时是 0。</summary>
    int EstimatedLatencyMs = 0,
    /// <summary>为了把时间轴追回目标，累计补发的静音包数。</summary>
    long PaddedPackets = 0,
    /// <summary>为了把时间轴拉回目标，累计丢掉的包数。</summary>
    long DroppedPackets = 0,
    /// <summary>采集侧的数据不连续次数（丢过帧）。</summary>
    long CaptureDiscontinuities = 0,
    /// <summary>采集链重建次数（设备切换等）。</summary>
    long CaptureRebuilds = 0,
    /// <summary>UDP 发送失败次数。</summary>
    long SendErrors = 0,
    /// <summary>距设备上次来对表过去多久（毫秒）；−1 = 还没对过。</summary>
    long TimingAgeMs = -1,
    /// <summary>采集后端名（进程 loopback / 端点 loopback）。</summary>
    string? CaptureBackend = null,
    /// <summary>本次会话累计重连次数。</summary>
    int Reconnects = 0);

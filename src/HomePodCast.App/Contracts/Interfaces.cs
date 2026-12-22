namespace HomePodCast.App.Contracts;

/// <summary>
/// mDNS 设备发现。
///
/// 线程约定：<see cref="Changed"/> 可能在**任意线程**触发；视图模型负责 marshal 到 UI 线程。
/// 实现方不要自己去碰 Dispatcher（外壳层没保证 Application.Current 一定还在）。
/// </summary>
public interface IDeviceDiscovery
{
    /// <summary>当前已发现的设备。每次 <see cref="Changed"/> 之后重新读取，返回的列表视为不可变快照。</summary>
    IReadOnlyList<DiscoveredDevice> Devices { get; }

    /// <summary>是否正在扫描（列表顶部那个旋转指示由它驱动）。</summary>
    bool IsScanning { get; }

    /// <summary>设备列表或扫描状态发生变化。可能在任意线程触发。</summary>
    event EventHandler? Changed;

    /// <summary>开始持续发现（应用启动时调一次）。</summary>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>用户点了「重新扫描」。可以在已经 Start 的情况下重复调。</summary>
    Task RescanAsync(CancellationToken ct = default);

    /// <summary>停止发现并释放 socket。</summary>
    Task StopAsync();
}

/// <summary>
/// AirPlay 会话控制。UI 只通过它改变世界，不直接碰协议栈。
///
/// 线程约定：所有方法可从 UI 线程调用且**必须立刻返回**（内部排队），
/// 返回的 Task 完成时表示动作已生效或已失败；失败通过
/// <see cref="SnapshotChanged"/> 推 <see cref="SessionState.Failed"/> + 话术，而不是抛异常给 UI。
/// </summary>
public interface IStreamController
{
    /// <summary>最新一次状态快照。</summary>
    SessionSnapshot Snapshot { get; }

    /// <summary>当前会话的设备，未连接时 null。</summary>
    DiscoveredDevice? CurrentDevice { get; }

    /// <summary>0–100。这是 **HomePod 的音量**，不是 Windows 音量。</summary>
    int Volume { get; }

    /// <summary>是否静音。</summary>
    bool IsMuted { get; }

    /// <summary>
    /// 实际下发的 dBFS（ui-spec 2.4 右侧那行小字）。
    /// AirPlay 的音量域是 -30…0 dB，静音是 -144。映射公式由实现方负责，UI 只显示。
    /// </summary>
    double VolumeDbfs { get; }

    /// <summary>当前延迟档位的帧数。</summary>
    int LatencyFrames { get; }

    /// <summary>状态快照变化。可能在任意线程触发。</summary>
    event EventHandler<SessionSnapshot>? SnapshotChanged;

    /// <summary>音量/静音被外部改变（如托盘菜单、接收端回报）时触发。可能在任意线程触发。</summary>
    event EventHandler? VolumeChanged;

    Task ConnectAsync(DiscoveredDevice device, CancellationToken ct = default);
    Task DisconnectAsync();

    /// <summary>开始把音频送出去。要求已 <see cref="SessionState.Connected"/>。</summary>
    Task StartStreamingAsync(CancellationToken ct = default);
    Task StopStreamingAsync();

    /// <summary>拖动中节流到 100ms 一次，松手补发终值 —— 节流由视图模型做，这里每次调用都真的发。</summary>
    Task SetVolumeAsync(int volume0To100);
    Task SetMutedAsync(bool muted);

    /// <summary>
    /// 换延迟档位。**这会 TEARDOWN 并重建整个会话**（中断 1–2 秒），
    /// 因为热重置 RTP 时间轴会让 packetsSent 归零，同 key 同 nonce 是密码学灾难。
    /// UI 必须先告知用户再调。
    /// </summary>
    Task SetLatencyAsync(int frames);

    /// <summary>用户点「重新连接」。</summary>
    Task RetryAsync();
}

/// <summary>音源枚举与选择。</summary>
public interface IAudioSourceProvider
{
    AudioSourceKind Kind { get; }

    /// <summary>当前送进管线的 PCM 格式，未开始采集时为 null。</summary>
    AudioFormatInfo? CurrentFormat { get; }

    /// <summary>所有渲染端点 + 采集端点（「立体声混音」这类）。</summary>
    IReadOnlyList<AudioEndpointInfo> Endpoints { get; }

    /// <summary>当前有音频会话的进程。</summary>
    IReadOnlyList<AudioSessionInfo> Sessions { get; }

    /// <summary>
    /// 进程 loopback 是否可用（Win11 22000+ 的 ActivateAudioInterfaceAsync 才有）。
    /// false 时 UI 把「指定应用」整个选项置灰，并显示 <see cref="ProcessLoopbackUnavailableReason"/>。
    /// </summary>
    bool IsProcessLoopbackSupported { get; }

    /// <summary>不支持时给用户看的原因（已本地化）。支持时为 null。</summary>
    string? ProcessLoopbackUnavailableReason { get; }

    /// <summary>端点/会话列表或格式变化。可能在任意线程触发。</summary>
    event EventHandler? Changed;

    /// <summary>
    /// 界面上是否正开着「选应用」的列表。只有开着时实现方才需要维护 <see cref="Sessions"/>
    /// （那张表只能靠轮询，很贵）；关着时可以完全不查。
    /// </summary>
    void SetSessionWatch(bool enabled);

    Task RefreshAsync();
    Task SelectSystemMixAsync();
    Task SelectEndpointAsync(string endpointId);
    Task SelectProcessAsync(int processId);
    Task SelectFilesAsync(IReadOnlyList<string> paths);
}

/// <summary>
/// 电平表的数据源。**拉模型**：UI 每个合成帧调一次 <see cref="Read"/>。
///
/// 为什么不是推模型：44.1kHz / 512 帧 ≈ 86Hz，每个缓冲区 Dispatcher.BeginInvoke 一次会
/// 分配 DispatcherOperation + 闭包，还和输入消息抢 Normal 优先级队列 —— 结果就是拖窗口卡顿、
/// Gen0 压力大、电平表反而更新不齐。音频线程只往一个字段里写 float，UI 自己来拿。
/// </summary>
public interface ILevelSource
{
    /// <summary>读一次当前电平。**不得分配任何堆对象**，也不得阻塞。</summary>
    LevelSample Read();
}

/// <summary>诊断数据源（ui-spec 2.6）。1Hz 拉取。</summary>
public interface IDiagnosticsSource
{
    DiagnosticsSnapshot Read();

    /// <summary>最近 10 条事件日志，最新在前。</summary>
    IReadOnlyList<string> RecentEvents { get; }

    /// <summary>导出诊断 zip 到桌面，返回文件完整路径。**产物中不得含任何密钥**。</summary>
    Task<string> ExportAsync(CancellationToken ct = default);
}

/// <summary>
/// 链路质量探测：首次连接后做一次 5 秒探测，用于 ui-spec 2.5 的
/// 「你的网络很好，可以试试 500ms」提示。
/// </summary>
public interface INetworkProbe
{
    /// <summary>对指定设备做一次探测。</summary>
    Task<NetworkProbeResult> ProbeAsync(DiscoveredDevice device, CancellationToken ct = default);
}

/// <param name="P95RttMs">p95 往返时延。</param>
/// <param name="PacketLossPercent">丢包率。</param>
/// <param name="IsWired">本机出口网卡是不是有线。</param>
public readonly record struct NetworkProbeResult(double P95RttMs, double PacketLossPercent, bool IsWired)
{
    /// <summary>有线 + p95 &lt; 10ms + 零丢包时才建议降到 500ms。</summary>
    public bool RecommendsLowLatency => IsWired && P95RttMs < 10 && PacketLossPercent <= 0;
}

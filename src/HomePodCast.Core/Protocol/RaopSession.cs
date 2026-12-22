using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using HomePodCast.Core.Crypto;

namespace HomePodCast.Core.Protocol;

/// <summary>会话状态机。</summary>
public enum RaopSessionState
{
    Idle,
    Connecting,
    Pairing,
    Connected,
    Streaming,
    Reconnecting,
    Closed,
    Error,
}

public sealed class RaopStateChangedEventArgs(RaopSessionState state, string? message) : EventArgs
{
    public RaopSessionState State { get; } = state;

    /// <summary><see cref="RaopSessionState.Error"/> 时是错误描述，其余为 null。</summary>
    public string? Message { get; } = message;
}

/// <summary>
/// 会话参数。默认值全部照抄 pyatv 的 SETUP #1（修正表 §2.1），
/// 除非有真机证据，否则不要改 —— HomePod 会按这些字段判断发送端类型。
/// </summary>
public sealed record RaopSessionOptions
{
    public required string Host { get; init; }

    public int Port { get; init; } = 7000;

    /// <summary>SETUP #1 的 <c>name</c>，随意（pyatv 填 "pyatv"）。</summary>
    public string DeviceName { get; init; } = "HomePodCast";

    /// <summary><c>deviceID</c> 与 <c>macAddress</c> 用同一个值。</summary>
    public string DeviceId { get; init; } = "AA:BB:CC:DD:EE:FF";

    public string Model { get; init; } = "iPhone14,3";

    public string OsName { get; init; } = "iPhone OS";

    public string OsVersion { get; init; } = "16.5";

    public string OsBuildVersion { get; init; } = "20F66";

    public string SourceVersion { get; init; } = "690.7.1";

    /// <summary>缓冲深度，帧。默认 66150（1.5 秒），下探到 11025（250 ms）见 <see cref="AudioSender.DefaultLatency"/>。</summary>
    public long Latency { get; init; } = AudioSender.DefaultLatency;

    /// <summary>
    /// 锚定时间轴时把起点往<b>过去</b>挪这么多帧（≥0）。效果是每一帧的播放时刻都提前这么多，
    /// 等效缓冲 = <see cref="Latency"/> − 本值，可以低于 <see cref="Latency"/> 甚至为负。
    ///
    /// 为什么需要它：端到端延迟 = 等效缓冲 + 接收端自己的固定量（真机约 330 ms，
    /// 250/500/1000 ms 三档实测 582/828/1337）。<see cref="Latency"/> 这个字段本身不能随便往下探
    /// （它同时是首包 rtptime、FLUSH 的 rtptime、SETUP 里 latencyMin 要包住的值，
    /// 低于 11025 在真机上没有验证过），而"声明的播放时刻"只是一条线性映射，
    /// 挪锚点就能在不动那些字段的前提下把延迟继续往下压。
    /// 能压到多低由真机实测决定：包必须在自己的播放时刻之前留出接收端的处理时间到达。
    /// </summary>
    public long AnchorAdvanceFrames { get; init; }

    /// <summary>SETUP #2 里声明的 <c>latencyMin</c>。null = 取 11025 与 <see cref="Latency"/> 中较小的那个。</summary>
    public long? SetupLatencyMin { get; init; }

    /// <summary>SETUP #2 里声明的 <c>latencyMax</c>。null = 取 88200 与 <see cref="Latency"/> 中较大的那个。</summary>
    public long? SetupLatencyMax { get; init; }

    public int RtspTimeoutMs { get; init; } = RtspClient.DefaultTimeoutMs;

    /// <summary>TCP 建连的超时。局域网内正常是几毫秒，4 秒还连不上就是设备不在。</summary>
    public int ConnectTimeoutMs { get; init; } = 4000;

    public int FeedbackIntervalMs { get; init; } = 2000;

    /// <summary>
    /// 服务器证明（<c>M2 = H(A ‖ M1 ‖ K)</c>）校验不过时是否中止配对。
    ///
    /// 默认 <c>true</c>。pyatv 从不校验，但真机上这个校验是**过的**
    /// （<c>probe-realdevice.md</c> §10 第 4 条），而它是整条链路上**唯一**能把"密钥算错"
    /// 在配对期就暴露出来的检查点：设备对"音频能不能解密"零反馈（§5.2 —— 用错的 shk 推 50 秒，
    /// 它照样保持会话、照发 timing、照请求重传），所以放过这个检查点，症状就会推迟成
    /// "连上了但没声音"，那时已经无从判断是密钥错还是别的原因。
    ///
    /// 设成 <c>false</c> 只在一种情况下有意义：遇到某台校验不过但其实能用的第三方接收端，
    /// 现场绕过去排查。
    /// </summary>
    public bool AbortOnServerProofMismatch { get; init; } = true;

    /// <summary>
    /// 关闭会话时是否把设备音量恢复成进场时 <c>/info</c> 里读到的值。
    ///
    /// AirPlay 音量**就是设备音量**，会话结束后会留在 HomePod 上（真机已验）。
    /// 默认 <c>false</c>：不替用户改设备的持久状态。想做成"用完还原"就打开它。
    /// </summary>
    public bool RestoreVolumeOnClose { get; init; }

    public Action<string>? Log { get; init; }
}

/// <summary>
/// 把整套协议编排成一次推流会话，顺序严格按修正表 §2.4。
///
/// <code>
///  1 TCP connect &lt;ip&gt;:7000
///  2 GET /info RTSP/1.0        （**明文**，配对之前，allow_error）
///  3 POST /pair-pin-start HTTP/1.1
///  4 POST /pair-setup HTTP/1.1  M1 → M2
///  5 POST /pair-setup HTTP/1.1  M3 → M4
///  6 【此后整条 TCP 切 HAP 封帧】
///  7 起 timing UDP 服务（端口要填进 SETUP #1）
///  8 SETUP #1                   → eventPort
///  9 连事件通道（重试 5 次，间隔 1s）
/// 10 绑 data / control 两个 UDP socket
/// 11 SETUP #2                   → streams[0].dataPort / controlPort
/// 12 起 AudioSender + control 监听
/// 13 起 sync 任务（每 1.0s）
/// 14 起 feedback 任务（每 2.0s，失败忽略）
/// 15 RECORD
/// 16 FLUSH  seq=&lt;初始seq&gt; rtptime=&lt;latency&gt;
/// 17 SET_PARAMETER volume
/// </code>
///
/// 步骤 2 的位置很关键：<c>GET /info</c> 必须在配对**之前**、明文发（§D10）。
/// 安卓版把它挪到了配对之后，属于已知偏差。
/// </summary>
public sealed class RaopSession : IDisposable
{
    private readonly RaopSessionOptions _options;
    private readonly Action<string>? _log;
    private readonly Lock _stateLock = new();
    private readonly Lock _closeLock = new();

    private TcpClient? _tcp;
    private NetworkStream? _tcpStream;
    private HapSession? _controlSession;
    private RtspClient? _rtsp;
    private EventChannel? _events;
    private TimingServer? _timing;
    private UdpClient? _dataSocket;
    private UdpClient? _controlSocket;
    private AudioSender? _audio;
    private SyncSender? _sync;
    private CancellationTokenSource? _feedbackCts;
    private Thread? _feedbackThread;

    private RaopSessionState _state = RaopSessionState.Idle;
    private volatile bool _closed;

    public RaopSession(RaopSessionOptions options)
    {
        _options = options;
        _log = options.Log;
    }

    public event EventHandler<RaopStateChangedEventArgs>? StateChanged;

    public RaopSessionState State { get { lock (_stateLock) return _state; } }

    public string? LastError { get; private set; }

    /// <summary><c>GET /info</c> 里的 <c>initialVolume</c>（dBFS，不是百分比 —— §H3）。取不到就是 null。</summary>
    public double? InitialVolumeDbfs { get; private set; }

    /// <summary>SETUP #1 响应给的事件通道端口。</summary>
    public int EventPort { get; private set; }

    /// <summary>SETUP #2 响应给的音频 UDP 端口。</summary>
    public int DataPort { get; private set; }

    /// <summary>SETUP #2 响应给的同步包目的端口。</summary>
    public int ControlPort { get; private set; }

    /// <summary>
    /// SETUP #2 响应里设备自报的"包到达 → 出声"管线延迟（真机 85 ms）。
    /// 老规格没提这个字段。它是**常数**：把 <c>latencyMin</c> 从 11025 扫到 88200 一个字节都不变，
    /// 所以只能当展示用，不要拿它当可调延迟的依据。设备没给就是 null。
    /// </summary>
    public int? ArrivalToRenderLatencyMs { get; private set; }

    /// <summary>
    /// RECORD 响应里的 <c>Audio-Latency</c> 头（真机常数 2554，若单位是帧则 ≈57.9 ms）。
    /// pyatv 完全忽略它，我们读出来记日志 —— 它和 <see cref="ArrivalToRenderLatencyMs"/>
    /// 对不上，确切语义未知。
    /// </summary>
    public int? RecordAudioLatency { get; private set; }

    /// <summary>
    /// 设备从事件通道推来的状态更新（音量被别人改了、设备被别人占用……）。
    /// 这是唯一的推送通道；轮询 <c>/info</c> 是它的替代品，但慢得多。
    /// </summary>
    public event EventHandler<DeviceEventArgs>? DeviceEventReceived;

    public AudioSenderStats Stats => _audio?.Stats ?? default;

    // ================================================================== 建链

    /// <summary>同步跑完整个握手。阻塞，调用方自己找线程跑（或用 <see cref="ConnectAsync"/>）。</summary>
    public void Connect()
    {
        try
        {
            SetState(RaopSessionState.Connecting);
            RunConnect();
            SetState(RaopSessionState.Connected);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            SetState(RaopSessionState.Error, ex.Message);
            Close();
            throw;
        }
    }

    public Task ConnectAsync(CancellationToken cancellationToken = default) =>
        Task.Run(Connect, cancellationToken);

    /// <summary>
    /// 拆掉当前会话再建一次（HomePod 掉线、切网卡后用）。
    /// 状态先进 <see cref="RaopSessionState.Reconnecting"/>，成功后回到 Connected。
    ///
    /// 注意重连会重新配对、重新 SETUP，因此 seq/rtptime/ssrc 全是新的一套 ——
    /// 调用方缓存的 <see cref="Stats"/> 快照要一并丢弃。
    /// </summary>
    public void Reconnect()
    {
        SetState(RaopSessionState.Reconnecting);
        Close(); // 幂等；处于 Reconnecting 时不会把状态推成 Closed
        lock (_closeLock) _closed = false;

        try
        {
            RunConnect();
            SetState(RaopSessionState.Connected);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            SetState(RaopSessionState.Error, ex.Message);
            Close();
            throw;
        }
    }

    private void RunConnect()
    {
        // 1 —— TCP
        // 带超时的连接：设备不在线时系统默认要等 SYN 重传耗尽（Windows 上约 21 秒），
        // 这期间整个控制器的操作队列都被它堵着 —— 用户点"断开"没反应就是这么来的。
        _tcp = new TcpClient { NoDelay = true };
        using (var connectTimeout = new CancellationTokenSource(_options.ConnectTimeoutMs))
        {
            try
            {
                _tcp.ConnectAsync(_options.Host, _options.Port, connectTimeout.Token)
                    .AsTask().GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                throw new IOException(
                    Msg.T($"连接 {_options.Host}:{_options.Port} 超时（{_options.ConnectTimeoutMs} ms），设备可能不在线", $"connecting to {_options.Host}:{_options.Port} timed out ({_options.ConnectTimeoutMs} ms), the device may be offline"));
            }
        }
        _tcpStream = _tcp.GetStream();
        _tcpStream.ReadTimeout = _options.RtspTimeoutMs;
        _tcpStream.WriteTimeout = _options.RtspTimeoutMs;

        string localIp = Unmap(((IPEndPoint)_tcp.Client.LocalEndPoint!).Address).ToString();
        // 后面所有 UDP 与事件通道都用这个地址：Host 可能是主机名，也可能解析出多个 A 记录，
        // 拿已经连上的那一个才不会出现"RTSP 连 A、音频发 B"的诡异局面
        IPAddress receiver = Unmap(((IPEndPoint)_tcp.Client.RemoteEndPoint!).Address);
        var plain = new PlainTransport(_tcpStream, _tcpStream);

        // 2 —— GET /info（明文、配对之前、允许失败）
        _rtsp = new RtspClient(plain, localIp, timeoutMs: _options.RtspTimeoutMs, log: _log);
        Dictionary<string, object?> info = _rtsp.Info();
        InitialVolumeDbfs = info.GetDoubleOrNull("initialVolume");
        _log?.Invoke(Msg.T($"/info: {info.Count} 个字段，initialVolume={InitialVolumeDbfs?.ToString(CultureInfo.InvariantCulture) ?? "无"}", $"/info: {info.Count} fields, initialVolume={InitialVolumeDbfs?.ToString(CultureInfo.InvariantCulture) ?? "none"}"));

        // 3..5 —— 瞬态配对
        SetState(RaopSessionState.Pairing);
        var pairing = new TransientPairing(plain, log: _log);
        PairingResult keys = pairing.Pair();
        _log?.Invoke(Msg.T("配对完成，服务器证明校验：", "Pairing complete, server proof: ") + pairing.ServerProofVerified switch
        {
            true => Msg.T("通过", "verified"),
            false => Msg.T("不通过", "rejected"),
            null => Msg.T("M4 未带证明，跳过", "not included in M4, skipped"),
        });
        if (_options.AbortOnServerProofMismatch && pairing.ServerProofVerified == false)
            throw new PairingException(
                Msg.T("服务器证明校验不通过：双方算出的 K 不一致，继续下去只会变成\"连上了没声音\"。", "The server proof does not match: both sides derived a different K, and continuing would connect without sound. ")
                + Msg.T("若确认是我们这边的 padding 口径问题，把 AbortOnServerProofMismatch 关掉可放行", "If the cause is padding on this side, turn off AbortOnServerProofMismatch to continue anyway"));

        // 6 —— 同一条 TCP 切 HAP 封帧
        _controlSession = new HapSession(_tcpStream, _tcpStream, keys.WriteKey, keys.ReadKey);
        _rtsp.UseTransport(new HapTransport(_controlSession));

        // 7 —— timing UDP 服务
        _timing = new TimingServer(log: _log);
        _timing.Start();

        // 8 —— SETUP #1
        Dictionary<string, object?> setup1 = _rtsp.Setup(BuildSetup1Body(_timing.Port));
        EventPort = setup1.GetInt32OrDefault("eventPort", 0); // pyatv 也是 .get(..., 0) 兜底
        _log?.Invoke(Msg.T($"SETUP #1 完成，eventPort={EventPort}", $"SETUP #1 complete, eventPort={EventPort}"));
        if (EventPort <= 0)
            throw new IOException(
                Msg.T("SETUP #1 响应里没有可用的 eventPort —— 没有事件通道 HomePod 不会出声（§A3）", "The SETUP #1 response has no usable eventPort; without an event channel the HomePod stays silent (§A3)"));

        // 9 —— 事件通道。**必须有活着的读线程**：不应答的话设备 30.1 秒后连 RTSP 一起掐
        _events = new EventChannel(receiver.ToString(), EventPort, keys.HkdfIkm, log: _log);
        _events.RequestReceived += OnDeviceEvent;
        _events.Closed += OnEventChannelClosed;
        _events.Connect();

        // 10 —— data / control 两个 UDP socket，绑本机任意端口
        _dataSocket = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        _controlSocket = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        // 对端端口一时不可达（设备刚重启、端口还没开）时 ICMP 回来，不能让它把收循环打死
        UdpSocketTuning.IgnoreIcmpUnreachable(_dataSocket.Client);
        UdpSocketTuning.IgnoreIcmpUnreachable(_controlSocket.Client);
        int localControlPort = ((IPEndPoint)_controlSocket.Client.LocalEndPoint!).Port;

        // shk：Events-Salt / Events-Write-Encryption-Key，HKDF 直接要 32 字节。
        // 千万别"先要 64 再截前 32" —— 等价归等价，但一旦漏了截断就送 64 字节出去，
        // HomePod 会接受 SETUP 然后一声不吭（§E3）。
        byte[] shk = HkdfSha512.Derive(keys.HkdfIkm, HkdfSha512.EventsSalt, HkdfSha512.EventsWriteInfo);

        // 11 —— SETUP #2
        Dictionary<string, object?> setup2 = _rtsp.Setup(
            BuildSetup2Body(shk, localControlPort, _rtsp.SessionId));
        var streams = setup2.TryGetValue("streams", out object? s) ? s as List<object?> : null;
        if (streams is not { Count: > 0 } || streams[0] is not Dictionary<string, object?> stream)
            throw new IOException(Msg.T("SETUP #2 响应里没有 streams[0]", "The SETUP #2 response has no streams[0]"));
        DataPort = stream.GetInt32("dataPort");
        ControlPort = stream.GetInt32("controlPort");
        ArrivalToRenderLatencyMs = stream.TryGetValue("arrivalToRenderLatencyMs", out object? a) && a is long ms
            ? (int)ms
            : null;
        _log?.Invoke(Msg.T($"SETUP #2 完成，dataPort={DataPort} controlPort={ControlPort}", $"SETUP #2 complete, dataPort={DataPort} controlPort={ControlPort}")
                     + Msg.T($" arrivalToRenderLatencyMs={ArrivalToRenderLatencyMs?.ToString(CultureInfo.InvariantCulture) ?? "无"}", $" arrivalToRenderLatencyMs={ArrivalToRenderLatencyMs?.ToString(CultureInfo.InvariantCulture) ?? "none"}"));

        // 12 —— 音频发送器
        ushort initialSeq = RandomUInt16();
        long startTs = Timing.Ntp2Ts(Timing.NtpNow(), Timing.AudioSampleRate);
        var audio = new AudioSender(
            _dataSocket, _controlSocket, receiver, DataPort,
            shk, _rtsp.SessionId, initialSeq, startTs, _options.Latency, _log);
        _audio = audio;
        audio.StartControlListener();

        // 13 —— sync
        // 只创建、**不启动**。sync 包声明的是"rtptime 该在哪个时刻播"，而时间轴要到
        // BeginStreaming() 才锚定；在那之前发出去的每一个 sync 包都携带同一个冻结的时间戳
        // （head_ts 还没动），等于反复告诉设备一个已经过去的时刻。真机从没测过这种情形。
        //
        // 不发反而是**验过**的：probe-realdevice.md §3.9 的 A/B 显示，整整 30 秒一个 sync 都不发，
        // 设备毫无反应、会话照常存活。所以推迟到 BeginStreaming 里、锚定之后再起。
        _sync = new SyncSender(_controlSocket, receiver, ControlPort, () => audio.Position, log: _log);

        // 14 —— feedback（每 2s，失败忽略）
        StartFeedback();

        // 15/16 —— RECORD 然后 FLUSH
        HttpMessage record = _rtsp.Record();
        RecordAudioLatency =
            int.TryParse(record.Headers.Get("Audio-Latency"), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int audioLatency)
                ? audioLatency
                : null;
        _log?.Invoke(Msg.T($"RECORD 完成，Audio-Latency={RecordAudioLatency?.ToString(CultureInfo.InvariantCulture) ?? "无"}", $"RECORD complete, Audio-Latency={RecordAudioLatency?.ToString(CultureInfo.InvariantCulture) ?? "none"}"));

        _rtsp.Flush(audio.InitialSeq, audio.FirstRtptime);

        // 17 —— 初始音量：/info 给了就用它，没给就按 pyatv 的 33%
        double dbfs = InitialVolumeDbfs ?? PercentToDbfs(33);
        try { _rtsp.SetVolume(dbfs); }
        catch (Exception ex) { _log?.Invoke(Msg.T($"设初始音量失败（忽略）：{ex.Message}", $"Setting the initial volume failed (ignored): {ex.Message}")); }
    }

    /// <summary>
    /// 事件通道推来的设备状态。<c>updateInfo</c> 里的 <c>initialVolume</c> 反映的是
    /// **设备当前音量**（别人用别的 App 改了也会推过来），顺手更新一下缓存。
    /// </summary>
    private void OnDeviceEvent(object? sender, DeviceEventArgs e)
    {
        double? volume = e.UpdatedInfo?.GetDoubleOrNull("initialVolume");
        if (volume is not null)
        {
            CurrentDeviceVolumeDbfs = volume;
            _log?.Invoke(Msg.T($"设备推送：音量现在是 {volume.Value.ToString(CultureInfo.InvariantCulture)} dBFS", $"Device update: volume is now {volume.Value.ToString(CultureInfo.InvariantCulture)} dBFS"));
        }
        DeviceEventReceived?.Invoke(this, e);
    }

    /// <summary>设备最近一次自报的音量（dBFS）。会话开始时是 <see cref="InitialVolumeDbfs"/>。</summary>
    public double? CurrentDeviceVolumeDbfs { get; private set; }

    /// <summary>
    /// 设备主动关了事件通道：这个会话在它那边已经结束了。立刻报 Error 让上层重建，
    /// 不用等 feedback 连续失败（那要 6 秒，而且 RTSP 的 TCP 还活着时根本等不到）。
    /// </summary>
    private void OnEventChannelClosed(EventChannel channel, string reason)
    {
        // 正在拆或已经换了新会话（Reconnect 之后的旧通道）：与当前会话无关。
        // 故意不拿 _closeLock：Close() 持着它 Join 事件通道的读线程，而这里就跑在那条线程上。
        if (_closed || !ReferenceEquals(channel, _events)) return;

        RaopSessionState state = State;
        if (state is RaopSessionState.Error or RaopSessionState.Closed or RaopSessionState.Reconnecting) return;

        string message = Msg.T($"设备关闭了事件通道（{reason}）", $"the device closed the event channel ({reason})");
        _log?.Invoke(message);
        LastError = message;
        SetState(RaopSessionState.Error, message);
    }

    /// <summary>最近一次 feedback（RTSP 往返）花了多少毫秒。还没成功过就是 null。</summary>
    public double? LastFeedbackRttMs { get; private set; }

    /// <summary>
    /// 距离设备上一次来问时间（timing 请求）过去了多少毫秒；一次都没问过是 null。
    /// 设备只有在把我们当作时钟源时才会问，所以它是"设备还在听这个会话"最直接的旁证。
    /// </summary>
    public long? TimingRequestAgeMs
    {
        get
        {
            long last = _timing?.LastRequestTicks ?? 0;
            return last == 0 ? null : Environment.TickCount64 - last;
        }
    }

    /// <summary>设备到现在一共来问了多少次时间。</summary>
    public long TimingRequests => _timing?.RepliesSent ?? 0;

    /// <summary>本会话声明的缓冲深度（帧）。</summary>
    public long Latency => _options.Latency;

    /// <summary>
    /// <b>此刻</b>发出去的一帧，被安排在多少帧之后播放（不含接收端自己的固定开销）。
    ///
    /// = <c>Latency + (时间轴游标 − 墙钟)</c>。刚锚定时等于 <c>Latency − AnchorAdvanceFrames</c>；
    /// 采集侧少送了数据（卡顿、睡眠、设备切换）它就变小，小到接收端来不及处理就是断音；
    /// 送得比墙钟快（卡顿之后的突发）它就变大，表现为延迟悄悄变长。
    /// 上层盯着这个数做补偿，界面上的"当前延迟"也从它来。会话没建好时返回 null。
    /// </summary>
    public long? ScheduledLeadFrames
    {
        get
        {
            AudioSender? audio = _audio;
            return audio is null ? null : _options.Latency + (audio.HeadTs - Timing.NowTs());
        }
    }

    /// <summary>
    /// 连续多少次 feedback 失败就判定控制通道已死。
    ///
    /// 规格里那句"feedback 失败忽略"针对的是**单次**抖动（丢个包、设备忙一下），
    /// 不是"永远忽略"。真机实测过一个缺口：把 RTSP 的 TCP 掐掉之后推流毫无察觉地
    /// 继续跑了 32 秒 —— 音频走 UDP 不依赖那条 TCP，而 feedback 每次失败都被吞掉，
    /// 于是没有任何人发现链路已断，用户看到的是"推流中"一直亮着、其实早就没声音。
    ///
    /// 取 3 次（约 6 秒）：单次抖动不会连丢三次，6 秒也不至于让用户干等太久。
    /// </summary>
    public const int DeadLinkFeedbackFailures = 3;

    private void StartFeedback()
    {
        _feedbackCts = new CancellationTokenSource();
        CancellationToken token = _feedbackCts.Token;
        _feedbackThread = new Thread(() =>
        {
            int consecutiveFailures = 0;
            while (!token.IsCancellationRequested)
            {
                if (token.WaitHandle.WaitOne(_options.FeedbackIntervalMs)) return;
                try
                {
                    long started = System.Diagnostics.Stopwatch.GetTimestamp();
                    _rtsp?.Feedback();
                    LastFeedbackRttMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    consecutiveFailures = 0;
                }
                catch (Exception ex)
                {
                    consecutiveFailures++;
                    _log?.Invoke(Msg.T($"feedback 失败（第 {consecutiveFailures} 次连续）：{ex.Message}", $"feedback failed ({consecutiveFailures} in a row): {ex.Message}"));

                    if (consecutiveFailures < DeadLinkFeedbackFailures) continue;
                    if (token.IsCancellationRequested) return;

                    // 连续失败到阈值：控制通道确实没了。报出去让上层按退避重连。
                    // 这里只置状态、不自己 Close()——Close 会把 feedback 线程自己 join 掉。
                    string message = Msg.T($"控制通道已断开（feedback 连续失败 {consecutiveFailures} 次）", $"the control channel was lost (feedback failed {consecutiveFailures} times in a row)");
                    _log?.Invoke(message);
                    LastError = message;
                    SetState(RaopSessionState.Error, message);
                    return;
                }
            }
        })
        { IsBackground = true, Name = "raop-feedback" };
        _feedbackThread.Start();
    }

    // ================================================================== 推流

    /// <summary>切到 Streaming 状态。真正的驱动在 <see cref="SendPcm"/>，由采集侧按节奏调。</summary>
    /// <summary>
    /// 从 Connected 进入 Streaming，并<b>把 RTP 时间轴锚点重设到此刻</b>。
    ///
    /// 锚点不能停在建会话（SETUP #2）那一刻：用户点"连接"到真正开始推流之间可能隔好几秒，
    /// 那样首包 rtptime 对应的播放时刻早就过去，接收端全丢 —— 症状是"一切正常但没声音"。
    /// 见 <see cref="AudioSender.AnchorTimeBase"/>。
    ///
    /// 锚定之后立刻补发一个带首包标记的 sync 包，让接收端先拿到新时钟锚点，再收到音频 ——
    /// 这是真机验证过的顺序。
    /// </summary>
    public void BeginStreaming(long extraLeadFrames = 0)
    {
        if (State != RaopSessionState.Connected)
            throw new InvalidOperationException(Msg.T($"只能从 Connected 进入 Streaming，当前是 {State}", $"Streaming can only start from Connected; the current state is {State}"));

        AudioSender audio = _audio ?? throw new InvalidOperationException(Msg.T("会话还没建立", "The session is not established"));
        if (audio.PacketsSent == 0)
        {
            // 锚点往过去挪 AnchorAdvanceFrames：每一帧的播放时刻都提前这么多（见该选项的注释）
            audio.AnchorTimeBase(Timing.NowTs() - _options.AnchorAdvanceFrames + extraLeadFrames);
            // 锚点先到、音频后到：立刻发一个带首包标记（0x90）的 sync 包，
            // 再让 1 秒一次的循环接上。整条会话的第一个 sync 就是这一个。
            _sync?.SendImmediate(markAsFirst: true);
            _sync?.Start();
            _log?.Invoke(Msg.T("时间轴已锚定到当前时刻，首个 sync 包已发出，sync 循环启动", "Timeline anchored, first sync packet sent, sync loop started"));
        }
        else
        {
            // 已经推过包的会话不能重锚（rtptime 会倒退）。停了再推请走完整重连 ——
            // 这与"切延迟档 = TEARDOWN + 重建"是同一条规则。
            _log?.Invoke(Msg.T($"警告：已发过 {audio.PacketsSent} 包，时间轴不再重锚；", $"Warning: {audio.PacketsSent} packets already sent, the timeline is not anchored again; ")
                         + Msg.T("停止后重新推流请重建会话", "rebuild the session to stream again after stopping"));
        }

        SetState(RaopSessionState.Streaming);
    }

    /// <summary>发一包 PCM（1408 字节，s16 **大端** 交错立体声 44100 Hz）。</summary>
    public void SendPcm(ReadOnlySpan<byte> pcm) =>
        (_audio ?? throw new InvalidOperationException(Msg.T("会话还没建立", "The session is not established"))).SendPcm(pcm);

    /// <summary>采集欠载时补一包静音，保持时间轴连续。</summary>
    public void SendSilence() =>
        (_audio ?? throw new InvalidOperationException(Msg.T("会话还没建立", "The session is not established"))).SendSilence();

    /// <summary>连补若干包静音，把落后于墙钟的时间轴追回来。</summary>
    public void SendSilence(int packets) =>
        (_audio ?? throw new InvalidOperationException(Msg.T("会话还没建立", "The session is not established"))).SendSilence(packets);

    /// <summary>
    /// 流中途把「rtptime ↔ 播放时刻」整体平移 <paramref name="deltaFrames"/> 帧（正 = 往后播，延迟变大），
    /// 并立刻补发一个 sync 包让接收端拿到新映射。见 <see cref="AudioSender.ShiftTimeBase"/>。
    /// </summary>
    public void ShiftTimeBase(long deltaFrames)
    {
        (_audio ?? throw new InvalidOperationException(Msg.T("会话还没建立", "The session is not established"))).ShiftTimeBase(deltaFrames);
        _sync?.SendImmediate();
    }

    /// <summary>流结束时补零到 latency 帧，然后回到 Connected。</summary>
    public void Drain()
    {
        _audio?.Drain();
        if (State == RaopSessionState.Streaming) SetState(RaopSessionState.Connected);
    }

    /// <summary>
    /// 音量（§H1）：0% 特判 −144.0 dB（静音），1–100% 线性映射到 −30…0 dB。
    /// </summary>
    public void SetVolume(int percent)
    {
        if (percent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), percent, Msg.T("音量百分比必须在 0..100", "The volume percentage must be 0..100"));
        (_rtsp ?? throw new InvalidOperationException(Msg.T("会话还没建立", "The session is not established"))).SetVolume(PercentToDbfs(percent));
    }

    /// <summary>百分比 → dBFS。<c>dbfs = -30 + percent * 0.30</c>，0 特判为 −144.0。</summary>
    public static double PercentToDbfs(int percent) =>
        percent <= 0 ? -144.0 : -30.0 + percent * 0.30;

    /// <summary>dBFS → 百分比（显示用）。低于 −30 一律 0%。</summary>
    public static int DbfsToPercent(double dbfs) =>
        dbfs <= -30.0 ? 0 : (int)Math.Round((dbfs + 30.0) / 0.30, MidpointRounding.AwayFromZero);

    // ================================================================== 拆链

    /// <summary>
    /// 关闭：TEARDOWN + 关掉全部 socket。幂等，重复调用无副作用。
    /// 顺序照抄 pyatv 的 finally：先停 feedback、发 TEARDOWN（尽力，失败忽略），再逐个关。
    /// </summary>
    /// <summary>
    /// **诊断专用**：粗暴掐掉 RTSP 的那条 TCP，模拟网络掉线。
    ///
    /// 为什么需要它：真要验"断线自动重连"，最理想是拔网线或禁用网卡，但那两样都要管理员权限。
    /// 退而求其次的"让别的设备抢占"在真机上也不成立 —— 实测这台 HomePod **允许同一主机
    /// 的两个 RAOP 会话并存**，第二个连上时第一个毫发无损地继续推了 45 秒。
    ///
    /// 所以这里直接掐传输层：对上层来说，网络掉线看到的就是这个样子 ——
    /// 读写抛异常、feedback 失败、状态进 Error。检测与重连走的是完全相同的代码路径。
    /// 它**不能**替代的只有真实断网的时序特征（比如 TCP 重传超时那几十秒的静默）。
    /// </summary>
    public void SimulateConnectionLoss()
    {
        _log?.Invoke(Msg.T("【诊断】强制掐断 RTSP 传输，模拟网络掉线", "[Diagnostics] Cutting the RTSP transport to simulate a network loss"));
        try { _tcp?.Client?.Close(0); } catch { /* 就是要让它坏掉 */ }
        try { _tcpStream?.Close(); } catch { /* 同上 */ }
    }


    public void Close()
    {
        lock (_closeLock)
        {
            if (_closed) return;
            _closed = true;

            _feedbackCts?.Cancel();
            _feedbackThread?.Join(2000);

            // AirPlay 音量就是设备音量，会话结束后留在 HomePod 上。想"用完还原"就打开这个开关。
            if (_options.RestoreVolumeOnClose && InitialVolumeDbfs is { } original && _rtsp is not null)
            {
                try { _rtsp.SetVolume(original); }
                catch (Exception ex) { _log?.Invoke(Msg.T($"恢复设备音量失败（忽略）：{ex.Message}", $"Restoring the device volume failed (ignored): {ex.Message}")); }
            }

            try { _rtsp?.Teardown(); }
            catch (Exception ex) { _log?.Invoke(Msg.T($"TEARDOWN 失败（忽略）：{ex.Message}", $"TEARDOWN failed (ignored): {ex.Message}")); }

            SafeDispose(_sync, "sync");
            SafeDispose(_events, Msg.T("事件通道", "the event channel"));
            SafeDispose(_audio, Msg.T("音频发送器", "the audio sender"));
            SafeDispose(_timing, Msg.T("timing 服务", "the timing service"));
            SafeDispose(_controlSession, Msg.T("HAP 会话", "the HAP session"));
            SafeDispose(_tcpStream, Msg.T("RTSP 流", "the RTSP stream"));
            SafeDispose(_tcp, Msg.T("RTSP 连接", "the RTSP connection"));
            SafeDispose(_dataSocket, "data socket");
            SafeDispose(_controlSocket, "control socket");
            _feedbackCts?.Dispose();

            _sync = null;
            _events = null;
            _audio = null;
            _timing = null;
            _controlSession = null;
            _tcpStream = null;
            _tcp = null;
            _dataSocket = null;
            _controlSocket = null;
            _rtsp = null;
            _feedbackCts = null;
            _feedbackThread = null;

            // Error 保留错误现场；Reconnecting 是 Reconnect() 的中间态，不能被推成 Closed
            if (State is not RaopSessionState.Error and not RaopSessionState.Reconnecting)
                SetState(RaopSessionState.Closed);
        }
    }

    public Task CloseAsync() => Task.Run(Close);

    public void Dispose() => Close();

    private void SafeDispose(IDisposable? disposable, string what)
    {
        try { disposable?.Dispose(); }
        catch (Exception ex) { _log?.Invoke(Msg.T($"关闭{what}时出错（忽略）：{ex.Message}", $"Closing {what} failed (ignored): {ex.Message}")); }
    }

    private void SetState(RaopSessionState state, string? message = null)
    {
        lock (_stateLock) _state = state;
        StateChanged?.Invoke(this, new RaopStateChangedEventArgs(state, message));
    }

    // ================================================================== SETUP body

    /// <summary>
    /// SETUP #1 的 body（修正表 §2.1，逐键照抄 pyatv <c>airplayv2.py:56-74</c>）。
    ///
    /// <b>类型必须对</b>：<c>timingPort</c> 是整数，四个 bool 是真 bool。
    /// 把 bool 写成 0/1 或把端口写成字符串，HomePod 直接拒绝，且不会告诉你为什么。
    /// </summary>
    internal Dictionary<string, object?> BuildSetup1Body(int timingPort) => new()
    {
        ["deviceID"] = _options.DeviceId,
        ["sessionUUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
        ["timingPort"] = (long)timingPort,
        ["timingProtocol"] = "NTP",
        ["isMultiSelectAirPlay"] = true,
        ["groupContainsGroupLeader"] = false,
        ["macAddress"] = _options.DeviceId,
        ["model"] = _options.Model,
        ["name"] = _options.DeviceName,
        ["osBuildVersion"] = _options.OsBuildVersion,
        ["osName"] = _options.OsName,
        ["osVersion"] = _options.OsVersion,
        ["senderSupportsRelay"] = false,
        ["sourceVersion"] = _options.SourceVersion,
        ["statsCollectionEnabled"] = false,
    };

    /// <summary>
    /// SETUP #2 的 body（§2.2）。
    ///
    /// <c>audioFormat = 0x800</c> + <c>ct = 1</c> 表示裸 PCM 44100/16/2 —— 走这条就不用实现 ALAC。
    /// <c>streamConnectionID</c> = RTSP session_id，和音频包的 ssrc 是同一个数。
    /// <c>shk</c> 必须**恰好 32 字节**，且与实际加密音频用的是同一串。
    /// </summary>
    internal Dictionary<string, object?> BuildSetup2Body(byte[] shk, int localControlPort, uint streamConnectionId)
    {
        if (shk.Length != HapCrypto.KeySize)
            throw new ArgumentException(Msg.T($"shk 必须 {HapCrypto.KeySize} 字节，收到 {shk.Length}", $"shk must be {HapCrypto.KeySize} bytes, got {shk.Length}"), nameof(shk));

        var stream = new Dictionary<string, object?>
        {
            ["audioFormat"] = 0x800L,
            ["audioMode"] = "default",
            ["controlPort"] = (long)localControlPort,
            ["ct"] = 1L,
            ["isMedia"] = true,
            // 规则：latencyMin ≤ 实际 latency ≤ latencyMax（latency-budget.md §2）。
            // 真机上这两个值不影响设备自报的任何延迟数字（probe-realdevice §4.5），但别让区间把实际值排除在外。
            ["latencyMax"] = _options.SetupLatencyMax ?? Math.Max(88200L, _options.Latency),
            ["latencyMin"] = _options.SetupLatencyMin ?? Math.Min(11025L, _options.Latency),
            ["shk"] = shk,
            ["spf"] = (long)Packets.FramesPerPacket,
            ["sr"] = Timing.AudioSampleRate,
            ["supportsDynamicStreamID"] = false,
            ["streamConnectionID"] = (long)streamConnectionId,
            ["type"] = 0x60L,
        };

        return new Dictionary<string, object?> { ["streams"] = new List<object?> { stream } };
    }

    /// <summary>
    /// IPv4 映射的 IPv6 地址（<c>::ffff:192.168.1.120</c>）还原成纯 IPv4。
    ///
    /// 双栈 Windows 上 <see cref="System.Net.Sockets.TcpClient"/> 连一个 IPv4 字面量时，
    /// 底层开的是 **IPv6 双模 socket**，于是 <c>RemoteEndPoint.Address</c> 拿到的是映射形式、
    /// <c>AddressFamily</c> 是 InterNetworkV6。把它直接喂给 IPv4 的 UDP socket
    /// （data/control/timing 全是 <c>IPAddress.Any</c> = IPv4）就会在**第一次发包时**抛
    /// <c>WSAEAFNOSUPPORT</c>（10047，"使用了与请求的协议不兼容的地址"）。
    ///
    /// 症状很有迷惑性：配对、SETUP、RECORD 这些走 TCP 的全部正常，只有 UDP 一发就炸，
    /// 看起来像协议实现有问题，其实只是地址族没归一。
    /// Python 探针踩不到 —— 它连 IPv4 字面量拿到的本来就是纯 IPv4 socket。
    ///
    /// 本机地址也要一起还原：它会写进 RTSP 请求行的 <c>rtsp://&lt;本机IP&gt;/&lt;sid&gt;</c>。
    /// </summary>
    private static IPAddress Unmap(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;


    private static ushort RandomUInt16()
    {
        Span<byte> buffer = stackalloc byte[2];
        RandomNumberGenerator.Fill(buffer);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buffer);
    }
}

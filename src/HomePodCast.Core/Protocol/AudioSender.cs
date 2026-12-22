using System.Net;
using System.Net.Sockets;
using HomePodCast.Core.Crypto;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Protocol;

/// <summary>推流位置快照。sync 包三个字段全从这里推，防止取错时间基准（§G7）。</summary>
public readonly record struct StreamPosition(long HeadTs, long StartTs, long Latency)
{
    /// <summary>
    /// 音频包与 sync 包用的 rtptime = <c>head_ts − (start_ts − latency)</c>。
    /// start_ts 在这里被完全抵消，所以第 k 个包恒为 <c>latency + 352·k</c>，
    /// 首包就是 latency 本身（默认 66150）。
    /// </summary>
    public long Rtptime => HeadTs - (StartTs - Latency);
}

/// <summary>发送侧统计，UI 的诊断面板直接显示。</summary>
public readonly record struct AudioSenderStats(
    long PacketsSent,
    long FramesSent,
    long SilencePacketsSent,
    long RetransmitRequests,
    long RetransmitPacketsSent,
    int CurrentSeq,
    long CurrentRtptime,
    long SendErrors = 0);

/// <summary>
/// 音频包的封装、加密、发送与重传（修正表 §F）。
///
/// <b>本项目是实时推流（源是系统声音），不是文件播放</b>，所以这里**不做墙钟 pacing**：
/// 发多快由调用方按采集节奏驱动（<see cref="SendPcm"/>），欠载时调用方补
/// <see cref="SendSilence()"/>。pyatv 那套 "落后就补发最多 3 包" 的定速逻辑是给
/// 文件播放用的，硬搬进来只会和 WASAPI 的时钟打架。
///
/// 重传：最近 <see cref="RingSize"/>=1000 个**加密后的完整线上包**留在环里，
/// HomePod 从 control 端口来要，我们原样重放（nonce/tag 天然对得上）。
/// 真机上重传请求在丢包后 10–12 ms 就到，比 shairport-sync 的 100 ms 快一个数量级 ——
/// 就算把 latency 压到 250 ms，重传窗口依然够用。
///
/// <b>发送热路径零分配</b>：环里每一格是一块只分配一次的 1444 字节缓冲，包直接加密进去、
/// 直接从那里发出去。老写法每包新建两个数组，而环要把它们留 8 秒，这些数组全都活过 Gen0；
/// 低延迟档下一次几毫秒的 GC 停顿就够听见。
///
/// <b>一条必须记住的负面结论</b>（probe-realdevice §5.2，真机 A/B）：
/// <b>HomePod 对"音频能不能解密"零反馈</b>。用错的 shk 推 50 秒，设备照样保持会话、
/// 照样发 timing 请求、<c>/info</c> 与 <c>statusFlags</c> 一字不差、丢包照样请求重传
/// （把 <c>start_ts</c> 拨早 10 秒让首包出生即过期，重传行为也完全一样）。
/// 换句话说 <b>协议侧没有任何"有没有声音"的自检手段</b> ——
/// 这里的统计数字只能证明"我们发出去了"，验收必须靠耳朵。
/// </summary>
public sealed class AudioSender : IDisposable
{
    public const int FramesPerPacket = Packets.FramesPerPacket;
    public const int PcmBytes = Packets.AudioPayloadBytes;
    public const int PacketBytes = Packets.AudioPacketBytes;

    /// <summary>保留最近多少个已发包供重传（pyatv <c>PACKET_BACKLOG_SIZE = 1000</c>）。</summary>
    public const int RingSize = 1000;

    /// <summary>
    /// 默认延迟 66150 帧 = 1.5 秒（pyatv 的 <c>22050 + sample_rate</c>）。
    ///
    /// 这**不是协议要求**，是发送端自己挑的保守值（修正表 §3）。它同时驱动三处：
    /// ① 首包 rtptime（= latency）；② sync 包 offset-4 与 offset-16 的差值；
    /// ③ 流尾补零的总帧数。
    /// </summary>
    public const long DefaultLatency = 66150;

    private readonly UdpClient _dataSocket;
    private readonly UdpClient _controlSocket;
    private readonly IPEndPoint _dataEndPoint;
    private readonly SocketAddress _dataAddress;
    private readonly HapCrypto _crypto;
    private readonly Action<string>? _log;

    /// <summary>重传环。每格一块 1444 字节缓冲，第一次用到时分配，之后循环复用。</summary>
    private readonly byte[]?[] _backlog = new byte[]?[RingSize];

    /// <summary>每格里现在躺的是哪个 seq；−1 = 空，或正在被改写。</summary>
    private readonly int[] _backlogSeq = new int[RingSize];

    private readonly byte[] _silence = new byte[PcmBytes];
    private readonly Lock _sendLock = new();

    private ulong _counter;
    private int _seq;
    private long _headTs;
    private long _packetsSent;
    private long _silencePacketsSent;
    private long _paddingFramesSent;
    private long _retransmitRequests;
    private long _retransmitPacketsSent;
    private long _sendErrors;
    private long _lastSendErrorLogTicks;

    private Thread? _controlThread;
    private volatile bool _running;
    private bool _disposed;

    /// <param name="shk">SETUP #2 里声明的那 32 字节 —— 必须和这里用的是同一串（§E3）。</param>
    /// <param name="ssrc">= RTSP session_id。</param>
    /// <param name="initialSeq">随机 u16 起始序号。</param>
    /// <param name="startTs">= <c>ntp2ts(ntp_now(), 44100)</c>；在 rtptime 里会被抵消掉。</param>
    /// <param name="latency">见 <see cref="DefaultLatency"/>，UI 的延迟档位改的就是它。</param>
    public AudioSender(
        UdpClient dataSocket, UdpClient controlSocket,
        IPAddress receiverAddress, int dataPort,
        byte[] shk, uint ssrc, ushort initialSeq, long startTs,
        long latency = DefaultLatency, Action<string>? log = null)
    {
        if (shk.Length != HapCrypto.KeySize)
            throw new ArgumentException(
                Msg.T($"shk 必须恰好 {HapCrypto.KeySize} 字节 —— 送 64 字节会让 HomePod 接受 SETUP 但解不开音频", $"shk must be exactly {HapCrypto.KeySize} bytes; with 64 bytes the HomePod accepts SETUP but cannot decrypt the audio")
                + Msg.T($"（经典的\"连上了没声音\"，§E3）。收到 {shk.Length}", $" (connected but silent, §E3). Got {shk.Length}"), nameof(shk));

        _dataSocket = dataSocket;
        _controlSocket = controlSocket;
        _dataEndPoint = new IPEndPoint(receiverAddress, dataPort);
        _dataAddress = _dataEndPoint.Serialize();
        _crypto = new HapCrypto(shk);
        _log = log;
        Array.Fill(_backlogSeq, -1);

        Ssrc = ssrc;
        InitialSeq = initialSeq;
        StartTs = startTs;
        Latency = latency;
        _seq = initialSeq;
        _headTs = startTs;
    }

    public uint Ssrc { get; }

    public ushort InitialSeq { get; }

    public long StartTs { get; private set; }

    /// <summary>已发出的音频包数（含静音包，不含重传补发）。</summary>
    public long PacketsSent { get { lock (_sendLock) return _packetsSent; } }

    /// <summary>
    /// 把 RTP 时间轴的锚点重置到<b>此刻</b>。只能在发第一个音频包之前调用。
    ///
    /// 为什么必须有这个方法：会话建立（SETUP #2）与真正开始推流之间可能隔好几秒 ——
    /// 用户点了"连接"，过一会儿才点"开始"，或者等着采集设备就绪。若锚点停在建会话那一刻，
    /// 首包 rtptime 对应的播放时刻 <c>startTs + latency</c> 早就过去了，接收端会把它当过期
    /// 数据全丢 —— 表现为"一切正常但没声音"。
    ///
    /// 只动时间轴，<b>不碰</b> <c>_counter</c> 与 <c>_seq</c> —— 那两个归零就是
    /// ChaCha20 的 nonce 复用，同 key 同 nonce 是密码学灾难。
    /// </summary>
    public void AnchorTimeBase(long startTs)
    {
        lock (_sendLock)
        {
            if (_packetsSent != 0)
                throw new InvalidOperationException(
                    Msg.T($"时间轴锚点只能在发第一个音频包之前重设，现在已经发了 {_packetsSent} 包", $"The timeline anchor can only be reset before the first audio packet; {_packetsSent} packets have been sent"));
            StartTs = startTs;
            _headTs = startTs;
        }
    }

    /// <summary>
    /// 把「rtptime ↔ 播放时刻」的映射整体平移 <paramref name="deltaFrames"/> 帧（正 = 往后播）。
    /// <b>rtptime 本身保持连续</b>（<c>StartTs</c> 与游标一起挪，差值不变），变的只是 sync 包里
    /// 携带的 NTP 时刻 —— 这正是 RAOP 发送端暂停后续播的标准做法。
    ///
    /// 可以在流中途调用。调完应当立刻补发一个 sync 包，让接收端尽快拿到新映射。
    /// 不碰 seq 与 nonce 计数器。
    /// </summary>
    public void ShiftTimeBase(long deltaFrames)
    {
        lock (_sendLock)
        {
            StartTs += deltaFrames;
            _headTs += deltaFrames;
        }
    }

    public long Latency { get; }

    /// <summary>FLUSH 头里的 <c>rtptime=</c> 用这个值，等于 latency 本身。</summary>
    public long FirstRtptime => Latency;

    public int CurrentSeq { get { lock (_sendLock) return _seq; } }

    public long CurrentRtptime { get { lock (_sendLock) return Position.Rtptime; } }

    /// <summary>时间轴游标：下一个要发的包的第一帧在 NTP 帧计数里的位置。</summary>
    public long HeadTs { get { lock (_sendLock) return _headTs; } }

    /// <summary>给 <see cref="SyncSender"/> 用的位置快照。</summary>
    public StreamPosition Position
    {
        get { lock (_sendLock) return new StreamPosition(_headTs, StartTs, Latency); }
    }

    public AudioSenderStats Stats
    {
        get
        {
            lock (_sendLock)
            {
                return new AudioSenderStats(
                    _packetsSent, _packetsSent * FramesPerPacket, _silencePacketsSent,
                    _retransmitRequests, _retransmitPacketsSent,
                    _seq, new StreamPosition(_headTs, StartTs, Latency).Rtptime,
                    _sendErrors);
            }
        }
    }

    /// <summary>发一包音频。<paramref name="pcm"/> 必须恰好 1408 字节的 **s16 大端** 交错立体声。</summary>
    public void SendPcm(ReadOnlySpan<byte> pcm)
    {
        byte[] packet;
        lock (_sendLock)
        {
            packet = NextPacket(pcm);
        }

        // 发送失败不能抛出去：调用方是采集线程，异常一路冒上去会被当成"采集出错"，
        // 整条采集链跟着重建。UDP 发不出去（网卡掉了、路由没了）是链路问题，
        // 交给 feedback 的断线检测去判，这里只记数。
        try
        {
            _dataSocket.Client.SendTo(packet, SocketFlags.None, _dataAddress);
        }
        catch (SocketException ex)
        {
            NoteSendError(ex.Message);
        }
        catch (ObjectDisposedException)
        {
            // 会话正在拆，最后这一包发不发都无所谓
        }
    }

    private void NoteSendError(string message)
    {
        long count = Interlocked.Increment(ref _sendErrors);
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastSendErrorLogTicks);
        // 一秒 125 包，全打日志会把事件环刷爆；5 秒记一条
        if (now - last < 5000) return;
        Interlocked.Exchange(ref _lastSendErrorLogTicks, now);
        _log?.Invoke(Msg.T($"音频包发送失败（累计 {count} 次）：{message}", $"Sending an audio packet failed ({count} in total): {message}"));
    }

    /// <summary>欠载时补一包静音，保持时间轴连续（不补的话接收端会当成断流）。</summary>
    public void SendSilence()
    {
        SendPcm(_silence);
        lock (_sendLock) _silencePacketsSent++;
    }

    /// <summary>连补 <paramref name="packets"/> 包静音，用来把落后的时间轴追回墙钟。</summary>
    public void SendSilence(int packets)
    {
        for (int i = 0; i < packets; i++) SendSilence();
    }

    /// <summary>
    /// 拼下一个包并推进所有计数器。调用方须持 <see cref="_sendLock"/>。
    /// 单测直接调这个，不碰 socket。
    ///
    /// 返回的数组就是重传环里的那一格，<b>过 <see cref="RingSize"/> 个包之后会被复写</b>，
    /// 要长期留着请自己拷走。
    /// </summary>
    internal byte[] NextPacket(ReadOnlySpan<byte> pcm)
    {
        // 整条流只有第一个包用 0xE0；重传补发的包一律传 false（原样重放，不重拼）
        bool first = _packetsSent == 0;
        long rtptime = new StreamPosition(_headTs, StartTs, Latency).Rtptime;

        int slot = _seq % RingSize;
        byte[] packet = _backlog[slot] ??= new byte[PacketBytes];
        _backlogSeq[slot] = -1;

        // rtptime 截成 u32 是**对的**：RTP 时间戳本来就按 2^32 回绕，
        // 连播约 27 小时（2^32 / 44100 秒）后自然从头开始。
        Packets.WriteAudioPacket(packet, first, (ushort)_seq, (uint)rtptime, Ssrc, pcm, _crypto, _counter);

        _backlogSeq[slot] = _seq;
        _seq = (_seq + 1) & 0xFFFF; // u16 回绕
        _counter++;
        _headTs += FramesPerPacket;
        _packetsSent++;
        return packet;
    }

    /// <summary>
    /// 起 control 端口的监听线程，处理重传请求。
    /// 注意 control socket 同时被 <see cref="SyncSender"/> 用来发 sync 包，所以这里只收不关。
    /// </summary>
    public void StartControlListener()
    {
        if (_running) return;
        _running = true;
        UdpSocketTuning.IgnoreIcmpUnreachable(_controlSocket.Client);
        _controlThread = new Thread(ControlLoop) { IsBackground = true, Name = "raop-control" };
        _controlThread.Start();
    }

    private void ControlLoop()
    {
        IPEndPoint source = new(IPAddress.Any, 0);
        while (_running)
        {
            try
            {
                // 先 Poll 再 Receive：Receive 会一直堵到有包来，而 control socket 是会话的、
                // 要等我们 Dispose 完才关 —— 于是 Dispose 里的 Join 每次都白等满 2 秒。
                // 每次断开、切延迟档、停了再开、断线恢复都要拆一次会话，那就是每次都多出 2 秒没声音。
                if (!_controlSocket.Client.Poll(100_000, SelectMode.SelectRead)) continue;
                byte[] datagram = _controlSocket.Receive(ref source);
                foreach (byte[] reply in HandleRetransmitRequest(datagram))
                {
                    // ★ 回给**请求的来源地址**，不是 SETUP 给的 controlPort（§F9）
                    _controlSocket.Send(reply, reply.Length, source);
                    lock (_sendLock) _retransmitPacketsSent++;
                }
            }
            catch (SocketException ex) when (_running && UdpSocketTuning.IsTransient(ex))
            {
                // Windows 的 UDP socket 有个坑：上一次 sendto 的目的端口不可达时，ICMP 回来会让
                // **下一次 recvfrom** 抛 WSAECONNRESET。那不是这条 socket 坏了 ——
                // 以前这里一律 return，结果是整个会话余下的时间都不再应答重传，
                // 之后每丢一个包就是一次可闻的断音，而日志上只有一行"监听结束"。
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (_running) _log?.Invoke(Msg.T($"control 监听结束：{ex.Message}", $"Control listener ended: {ex.Message}"));
                return;
            }
        }
    }

    /// <summary>
    /// 解析一条重传请求并拼出应答（每个丢包一条 1448 字节）。
    ///
    /// <b>lost_seq 在偏移 4，不是偏移 2</b>（§F8）—— 老规格与安卓版都读错了位置，
    /// 结果把"请求方自己的 seqno"当成了丢失序号，补发全是错包，弱网下永久卡顿。
    ///
    /// 从环里取出后还要**再核对槽里那个包的 seq 确实等于 lost**：包早被新包挤掉时
    /// 槽里躺的是 1000 个包之后的另一个包，直接发出去等于制造噪音。
    /// </summary>
    public IReadOnlyList<byte[]> HandleRetransmitRequest(ReadOnlySpan<byte> request)
    {
        if (!Packets.TryParseRetransmitRequest(request, out ushort lostSeq, out ushort lostCount))
            return [];

        lock (_sendLock) _retransmitRequests++;

        var replies = new List<byte[]>(Math.Min((int)lostCount, 64));
        for (int i = 0; i < lostCount; i++)
        {
            int seq = (lostSeq + i) & 0xFFFF;
            int slot = seq % RingSize;

            // 环里的缓冲是循环复用的，拷贝必须在锁里做 —— 否则可能拷到一半被发送线程改写
            lock (_sendLock)
            {
                byte[]? original = _backlog[slot];
                if (original is null || _backlogSeq[slot] != seq) continue; // 没有，或已被挤掉
                replies.Add(Packets.BuildRetransmitReply(original));
            }
        }

        return replies;
    }

    /// <summary>
    /// 流结束时补零，直到累计补足 <see cref="Latency"/> 帧（§F6）。
    /// 不补的话 HomePod 缓冲区里最后那段音频播不出来。
    /// </summary>
    public void Drain()
    {
        while (true)
        {
            lock (_sendLock)
            {
                if (_paddingFramesSent >= Latency) return;
                _paddingFramesSent += FramesPerPacket;
            }
            SendSilence();
        }
    }

    /// <summary>已补的静音帧数（<see cref="Drain"/> 的进度）。</summary>
    public long PaddingFramesSent { get { lock (_sendLock) return _paddingFramesSent; } }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;
        _controlThread?.Join(2000);
        _crypto.Dispose();
    }
}

/// <summary>UDP socket 在 Windows 上的两个必须处理的坑，三条 UDP 通道（音频 / control / timing）共用。</summary>
public static class UdpSocketTuning
{
    /// <summary>
    /// 关掉 Windows 的「ICMP 端口不可达 → 下一次 recvfrom 抛 WSAECONNRESET」行为
    /// （<c>SIO_UDP_CONNRESET</c>）。非 Windows 或设置失败都无所谓，调用点还有一层按错误码的兜底。
    /// </summary>
    public static void IgnoreIcmpUnreachable(Socket socket)
    {
        if (!OperatingSystem.IsWindows()) return;
        const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);
        try { socket.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or PlatformNotSupportedException) { }
    }

    /// <summary>这类错误说的是"对端那一刻不可达"，socket 本身还好着，收循环应当继续。</summary>
    public static bool IsTransient(SocketException ex) => ex.SocketErrorCode is
        SocketError.ConnectionReset or SocketError.MessageSize or
        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkReset;
}

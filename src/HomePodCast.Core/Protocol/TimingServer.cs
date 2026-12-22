using System.Net;
using System.Net.Sockets;

namespace HomePodCast.Core.Protocol;

/// <summary>
/// 本机 NTP timing 应答器（修正表 §G6）。端口在 SETUP #1 的 <c>timingPort</c> 里告诉 HomePod。
///
/// **只应答，从不主动发**。设备靠这个持续拟合我们的时钟 —— 我们是时间主。
///
/// 真机节奏（probe-realdevice §3.8）：SETUP #1 响应后约 40 ms **连发 3 个**（间隔 &lt;10 ms），
/// 之后稳定在约每 2.57 秒一个，整个会话不停。所以
/// <b>本服务必须在发 SETUP #1 之前就已经在收包</b>，否则头三个请求全丢。
/// </summary>
public sealed class TimingServer : IDisposable
{
    private readonly UdpClient _socket;
    private readonly Func<ulong> _now;
    private readonly Action<string>? _log;
    private readonly bool _ownsSocket;

    private Thread? _thread;
    private volatile bool _running;
    private bool _disposed;

    /// <param name="socket">留空则绑到本机任意空闲端口。</param>
    /// <param name="now">时钟注入点，单测里给固定值。</param>
    public TimingServer(UdpClient? socket = null, Func<ulong>? now = null, Action<string>? log = null)
    {
        _ownsSocket = socket is null;
        _socket = socket ?? new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        _now = now ?? Timing.NtpNow;
        _log = log;
    }

    /// <summary>实际绑定的 UDP 端口，要填进 SETUP #1 的 <c>timingPort</c>。</summary>
    public int Port => ((IPEndPoint)_socket.Client.LocalEndPoint!).Port;

    /// <summary>已应答的请求数（诊断用）。</summary>
    public long RepliesSent { get; private set; }

    /// <summary>
    /// 最近一次收到 timing 请求的时刻（<see cref="Environment.TickCount64"/>）；0 = 还没收到过。
    /// 真机稳态是每 2.57 秒一个，整个会话不停 —— 所以它是"设备还在跟我们对表"的心跳，
    /// 比 RTSP 的 feedback 更贴近音频本身。
    /// </summary>
    public long LastRequestTicks { get; private set; }

    public void Start()
    {
        if (_running) return;
        _running = true;
        UdpSocketTuning.IgnoreIcmpUnreachable(_socket.Client);
        _thread = new Thread(Loop) { IsBackground = true, Name = "raop-timing" };
        _thread.Start();
    }

    private void Loop()
    {
        IPEndPoint source = new(IPAddress.Any, 0);
        while (_running)
        {
            try
            {
                byte[] request = _socket.Receive(ref source);
                // 长度不够、或不是 timing 请求（判定按低 7 位 —— 真机发 0xD2 不是 0x52）就丢掉
                if (!Packets.IsTimingRequest(request)) continue;

                byte[] reply = Packets.BuildTimingReply(request, _now());
                _socket.Send(reply, reply.Length, source);
                RepliesSent++;
                LastRequestTicks = Environment.TickCount64;
            }
            catch (SocketException ex) when (_running && UdpSocketTuning.IsTransient(ex))
            {
                // 上一个应答的目的端口不可达时，ICMP 回来会让**下一次 Receive** 抛 WSAECONNRESET。
                // 这条 socket 并没有坏。以前这里直接 return —— timing 服务从此不再应答，
                // HomePod 拟合不了我们的时钟，过一阵就不出声了，而会话、统计、界面全都还是"推流中"。
                continue;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Dispose() 关 socket 会让阻塞中的 Receive 抛出来，这是正常停止路径
                if (_running) _log?.Invoke(Msg.T($"timing 服务出错：{ex.Message}", $"Timing service error: {ex.Message}"));
                return;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;
        // 线程阻塞在 Receive 上，只有关掉 socket 才能解开；socket 是外面传进来的就交给外面关，
        // 那种情况下本线程会在对方关闭时自然退出。
        if (_ownsSocket)
        {
            try { _socket.Dispose(); }
            catch (Exception ex) { _log?.Invoke(Msg.T($"关 timing socket：{ex.Message}", $"Closing the timing socket: {ex.Message}")); }
        }
        _thread?.Join(2000);
    }
}

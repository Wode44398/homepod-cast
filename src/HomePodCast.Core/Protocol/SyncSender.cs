using System.Net;
using System.Net.Sockets;

namespace HomePodCast.Core.Protocol;

/// <summary>
/// 每 1.0 秒往 HomePod 的 controlPort 发一个 20 字节时钟同步包（修正表 §G7）。
///
/// <b>NTP 字段不是 <c>ntp_now()</c>，而是 <c>ts2ntp(head_ts, 44100)</c></b> ——
/// 即"当前已推到的音频位置"对应的时刻，而不是墙钟。老规格漏了这条，
/// 安卓版写成了墙钟：短时间听不出差别，但接收端的时钟拟合会缓慢跑偏，
/// 放几分钟后开始断续，而且日志上一切正常。
///
/// 为了让这个不变量没法写错，这里只接受一个 <see cref="StreamPosition"/> 提供者，
/// 内部自己算 rtptime 和 NTP，不给调用方传"任意时间"的机会。
/// </summary>
public sealed class SyncSender : IDisposable
{
    public const int DefaultIntervalMs = 1000;

    private readonly UdpClient _socket;
    private readonly IPEndPoint _destination;
    private readonly Func<StreamPosition> _position;
    private readonly int _intervalMs;
    private readonly long _sampleRate;
    private readonly Action<string>? _log;

    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _sendLock = new();
    private Thread? _thread;
    private bool _disposed;

    /// <summary>下一个包是否打"首包"标记（0x90）。<see cref="SendImmediate"/> 会把它置回 true。</summary>
    private bool _first = true;

    /// <param name="socket">与 <see cref="AudioSender"/> 共用的 control UDP socket；本类**不负责关它**。</param>
    public SyncSender(
        UdpClient socket, IPAddress receiverAddress, int receiverControlPort,
        Func<StreamPosition> position, int intervalMs = DefaultIntervalMs,
        long sampleRate = Timing.AudioSampleRate, Action<string>? log = null)
    {
        _socket = socket;
        _destination = new IPEndPoint(receiverAddress, receiverControlPort);
        _position = position;
        _intervalMs = intervalMs;
        _sampleRate = sampleRate;
        _log = log;
    }

    public long PacketsSent { get; private set; }

    public void Start()
    {
        if (_thread is not null) return;
        _thread = new Thread(Loop) { IsBackground = true, Name = "raop-sync" };
        _thread.Start();
    }

    /// <summary>按当前位置拼一个 sync 包（单测直接调这个）。</summary>
    public byte[] BuildPacket(bool first, StreamPosition position) =>
        Packets.BuildSyncPacket(first, position.Rtptime, Timing.Ts2Ntp(position.HeadTs, _sampleRate), position.Latency);

    /// <summary>
    /// 立刻发一个 sync 包，可选地重新打上"首包"标记（0x90）。
    ///
    /// 用在时间轴重新锚定的那一刻（<see cref="AudioSender.AnchorTimeBase"/> 之后、
    /// 第一个音频包之前）：先让接收端拿到新的时钟锚点，音频包才有正确的参照。
    /// 真机验证过的顺序就是「锚点先到、音频后到」。
    /// </summary>
    public void SendImmediate(bool markAsFirst = false)
    {
        lock (_sendLock)
        {
            if (markAsFirst) _first = true;
            SendOne();
        }
    }

    private void Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            lock (_sendLock)
            {
                if (!SendOne()) return;
            }

            if (_cts.Token.WaitHandle.WaitOne(_intervalMs)) return;
        }
    }

    /// <summary>调用方须持 <see cref="_sendLock"/>（socket 与 <see cref="AudioSender"/> 共用，不能并发写）。</summary>
    private bool SendOne()
    {
        try
        {
            byte[] packet = BuildPacket(_first, _position());
            _socket.Send(packet, packet.Length, _destination);
            PacketsSent++;
            _first = false;
            return true;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            if (!_cts.IsCancellationRequested) _log?.Invoke(Msg.T($"sync 发送失败：{ex.Message}", $"Sending sync failed: {ex.Message}"));
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _thread?.Join(2000);
        _cts.Dispose();
    }
}

using System.Net;
using System.Net.Sockets;
using HomePodCast.Core.Crypto;
using HomePodCast.Core.Protocol;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Tests.Protocol;

public class AudioSenderTests : IDisposable
{
    private readonly UdpClient _data = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly UdpClient _control = new(new IPEndPoint(IPAddress.Loopback, 0));

    private static byte[] Shk() => [.. Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 1))];

    private static byte[] Pcm() => [.. Enumerable.Range(0, 1408).Select(i => (byte)(i % 251))];

    private AudioSender Make(ushort initialSeq = 0x1234, long latency = AudioSender.DefaultLatency) =>
        new(_data, _control, IPAddress.Loopback, 12345,
            Shk(), ssrc: 0x01020304, initialSeq: initialSeq, startTs: 0, latency: latency);

    public void Dispose()
    {
        _data.Dispose();
        _control.Dispose();
    }

    [Fact]
    public void 首包与第二包_序号时间戳计数器都递进()
    {
        using AudioSender sender = Make();

        byte[] first = sender.NextPacket(Pcm());
        byte[] second = sender.NextPacket(Pcm());

        Assert.Equal(0xE0, first[1]);
        Assert.Equal(0x60, second[1]);
        Assert.Equal<byte>([0x12, 0x34], first[2..4]);
        Assert.Equal<byte>([0x12, 0x35], second[2..4]);
        Assert.Equal(66150u, ByteOps.ReadUInt32BE(first.AsSpan(4)));
        Assert.Equal(66502u, ByteOps.ReadUInt32BE(second.AsSpan(4)));
        Assert.Equal<byte>([0, 0, 0, 0, 0, 0, 0, 0], first[1436..]);
        Assert.Equal<byte>([1, 0, 0, 0, 0, 0, 0, 0], second[1436..]);
    }

    [Fact]
    public void 首包rtptime等于latency_改latency会同步跟着变()
    {
        using AudioSender a = Make(latency: AudioSender.DefaultLatency);
        using AudioSender b = Make(latency: 11025);

        Assert.Equal(66150u, ByteOps.ReadUInt32BE(a.NextPacket(Pcm()).AsSpan(4)));
        Assert.Equal(11025u, ByteOps.ReadUInt32BE(b.NextPacket(Pcm()).AsSpan(4)));
        Assert.Equal(11025L, b.FirstRtptime);
    }

    [Fact]
    public void 序号在65535之后回绕到零()
    {
        using AudioSender sender = Make(initialSeq: 0xFFFF);

        Assert.Equal<byte>([0xFF, 0xFF], sender.NextPacket(Pcm())[2..4]);
        Assert.Equal<byte>([0x00, 0x00], sender.NextPacket(Pcm())[2..4]);
    }

    [Fact]
    public void 重传应答按偏移四解析并原样重放()
    {
        using AudioSender sender = Make();
        byte[] p1 = sender.NextPacket(Pcm());
        byte[] p2 = sender.NextPacket(Pcm());

        // [2..3] 是请求方自己的 seqno（这里故意填个显眼的值），[4..5] 才是丢失序号
        byte[] request = [0x80, 0xD5, 0xAB, 0xCD, 0x12, 0x34, 0x00, 0x02];
        IReadOnlyList<byte[]> replies = sender.HandleRetransmitRequest(request);

        Assert.Equal(2, replies.Count);
        Assert.All(replies, r => Assert.Equal(1448, r.Length));
        Assert.Equal<byte>([0x80, 0xD6, 0x12, 0x34], replies[0][0..4]);
        Assert.Equal<byte>([0x80, 0xD6, 0x12, 0x35], replies[1][0..4]);
        Assert.Equal<byte>(p1, replies[0][4..]);
        Assert.Equal<byte>(p2, replies[1][4..]);
    }

    [Fact]
    public void 未知序号的重传请求返回空()
    {
        using AudioSender sender = Make();
        sender.NextPacket(Pcm());

        Assert.Empty(sender.HandleRetransmitRequest([0x80, 0xD5, 0, 1, 0x55, 0x55, 0x00, 0x01]));
    }

    [Fact]
    public void 被挤出环的包不会误发成别的包()
    {
        using AudioSender sender = Make(initialSeq: 0);
        for (int i = 0; i < AudioSender.RingSize + 1; i++) sender.NextPacket(Pcm());

        // seq 0 已被 seq 1000 挤掉：槽里躺的是另一个包，必须识别出来并跳过
        Assert.Empty(sender.HandleRetransmitRequest([0x80, 0xD5, 0, 1, 0x00, 0x00, 0x00, 0x01]));
        // seq 1 还在
        Assert.Single(sender.HandleRetransmitRequest([0x80, 0xD5, 0, 1, 0x00, 0x01, 0x00, 0x01]));
    }

    [Fact]
    public void 统计能反映已发包数与重传次数()
    {
        using AudioSender sender = Make();
        sender.NextPacket(Pcm());
        sender.NextPacket(Pcm());
        sender.HandleRetransmitRequest([0x80, 0xD5, 0, 1, 0x12, 0x34, 0x00, 0x01]);

        AudioSenderStats stats = sender.Stats;
        Assert.Equal(2L, stats.PacketsSent);
        Assert.Equal(704L, stats.FramesSent);
        Assert.Equal(1L, stats.RetransmitRequests);
        Assert.Equal(0x1236, stats.CurrentSeq);
        Assert.Equal(66150L + 704L, stats.CurrentRtptime);
    }

    [Fact]
    public void 位置快照的rtptime与start_ts无关()
    {
        using var withOffset = new AudioSender(
            _data, _control, IPAddress.Loopback, 1, Shk(), 1, 0, startTs: 987_654_321);

        Assert.Equal(66150L, withOffset.Position.Rtptime);
        withOffset.NextPacket(Pcm());
        Assert.Equal(66150L + 352L, withOffset.Position.Rtptime);
    }

    [Fact]
    public void drain补零到latency帧()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        receiver.Client.ReceiveTimeout = 3000;
        int port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

        using var sender = new AudioSender(
            _data, _control, IPAddress.Loopback, port, Shk(), 1, 0, 0, latency: 704);

        sender.Drain();

        // 704 / 352 = 2 包
        Assert.Equal(704L, sender.PaddingFramesSent);
        Assert.Equal(2L, sender.Stats.PacketsSent);
        Assert.Equal(2L, sender.Stats.SilencePacketsSent);

        IPEndPoint source = new(IPAddress.Any, 0);
        byte[] got = receiver.Receive(ref source);
        Assert.Equal(1444, got.Length);
    }

    [Fact]
    public void 真的能把包发到loopback上()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        receiver.Client.ReceiveTimeout = 3000;
        int port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

        using var sender = new AudioSender(
            _data, _control, IPAddress.Loopback, port, Shk(), 0x01020304, 0x1234, 0);
        sender.SendPcm(Pcm());

        IPEndPoint source = new(IPAddress.Any, 0);
        byte[] got = receiver.Receive(ref source);

        Assert.Equal(1444, got.Length);
        Assert.Equal(0xE0, got[1]);
        using var crypto = new HapCrypto(Shk());
        Assert.Equal<byte>(Pcm(), crypto.Decrypt(got.AsSpan(12, 1424), 0, got.AsSpan(4, 8)));
    }

    [Fact]
    public void 挪时间基准时锚点和包头一起动_rtptime不变()
    {
        using var sender = new AudioSender(
            _data, _control, IPAddress.Loopback, 1, Shk(), 1, 0, startTs: 1000, latency: 11025);
        sender.NextPacket(Pcm());
        long head = sender.HeadTs;
        long rtp = sender.Position.Rtptime;

        sender.ShiftTimeBase(-500);

        Assert.Equal(500L, sender.StartTs);
        Assert.Equal(head - 500, sender.HeadTs);
        Assert.Equal(rtp, sender.Position.Rtptime);
    }

    [Fact]
    public void 连补静音包_包数和时间轴都往前走()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        using var sender = new AudioSender(_data, _control, IPAddress.Loopback, port, Shk(), 1, 0, 0);
        long head = sender.HeadTs;

        sender.SendSilence(3);

        Assert.Equal(3L, sender.Stats.PacketsSent);
        Assert.Equal(3L, sender.Stats.SilencePacketsSent);
        Assert.Equal(head + 3 * 352, sender.HeadTs);
    }

    [Fact]
    public void 关闭不会被重传监听线程拖住()
    {
        // 监听线程以前堵在 Receive 上，而 control socket 要等会话拆完才关，
        // Dispose 里的 Join 每次都白等满 2 秒 —— 断开、切延迟档、断线恢复都因此多出 2 秒没声音。
        AudioSender sender = Make();
        sender.StartControlListener();
        Thread.Sleep(50);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        sender.Dispose();

        Assert.True(sw.ElapsedMilliseconds < 1000, $"Dispose 花了 {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void shk长度不对直接拒绝构造()
    {
        // 64 字节的 shk 是"连上了没声音"的经典成因，必须在构造时就挡下来
        var ex = Assert.Throws<ArgumentException>(() =>
            new AudioSender(_data, _control, IPAddress.Loopback, 1, new byte[64], 1, 0, 0));
        Assert.Contains("32", ex.Message, StringComparison.Ordinal);
    }
}

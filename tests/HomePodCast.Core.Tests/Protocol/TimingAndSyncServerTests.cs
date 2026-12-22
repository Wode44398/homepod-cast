using System.Net;
using System.Net.Sockets;
using HomePodCast.Core.Protocol;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Tests.Protocol;

public class TimingServerTests
{
    [Fact]
    public void loopback上收到请求会回三十二字节应答()
    {
        using var server = new TimingServer(now: () => 0x0102030405060708UL);
        server.Start();

        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        client.Client.ReceiveTimeout = 3000;

        byte[] request = new byte[32];
        request[0] = 0x80;
        request[1] = 0x52;
        request.AsSpan(24, 8).Fill(0x55); // sendtime
        client.Send(request, request.Length, new IPEndPoint(IPAddress.Loopback, server.Port));

        IPEndPoint source = new(IPAddress.Any, 0);
        byte[] reply = client.Receive(ref source);

        Assert.Equal(32, reply.Length);
        Assert.Equal(0x80, reply[0]);
        Assert.Equal(0xD3, reply[1]);
        Assert.Equal<byte>([0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55], reply[8..16]);
        Assert.Equal(0x0102030405060708UL, ByteOps.ReadUInt64BE(reply.AsSpan(16)));
        Assert.Equal(0x0102030405060708UL, ByteOps.ReadUInt64BE(reply.AsSpan(24)));
    }

    [Fact]
    public void 真机口径的0xD2请求也会被应答()
    {
        using var server = new TimingServer(now: () => 0x1122334455667788UL);
        server.Start();

        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        client.Client.ReceiveTimeout = 3000;

        // probe-realdevice §3.8 的真实抓包，[1] = 0xD2
        byte[] request = ByteOps.FromHex(
            "80d2000700000000" + "0000000000000000" + "0000000000000000" + "83aa7e80ff7cbbef");
        client.Send(request, request.Length, new IPEndPoint(IPAddress.Loopback, server.Port));

        IPEndPoint source = new(IPAddress.Any, 0);
        byte[] reply = client.Receive(ref source);

        Assert.Equal(0xD3, reply[1]);
        Assert.Equal<byte>(ByteOps.FromHex("83aa7e80ff7cbbef"), reply[8..16]);
    }

    [Theory]
    [InlineData(new byte[] { 0x80, 0xD2 })]  // 太短
    [InlineData(new byte[] { 0x80, 0xD4, 0, 7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                             0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 })] // sync 包，不是 timing
    public void 不是timing请求的一律丢掉不回(byte[] datagram)
    {
        using var server = new TimingServer(now: () => 0);
        server.Start();

        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        client.Client.ReceiveTimeout = 300;
        client.Send(datagram, datagram.Length, new IPEndPoint(IPAddress.Loopback, server.Port));

        IPEndPoint source = new(IPAddress.Any, 0);
        Assert.Throws<SocketException>(() => client.Receive(ref source));
        Assert.Equal(0L, server.RepliesSent);
    }

    [Fact]
    public void 端口是真的绑上了的()
    {
        using var server = new TimingServer();
        Assert.InRange(server.Port, 1, 65535);
    }
}

public class SyncSenderTests
{
    [Fact]
    public void 按位置快照拼包_NTP来自ts2ntp而不是墙钟()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var sender = new SyncSender(socket, IPAddress.Loopback, 1, () => default);

        var position = new StreamPosition(HeadTs: 44100, StartTs: 0, Latency: 66150);
        byte[] packet = sender.BuildPacket(first: true, position);

        Assert.Equal(20, packet.Length);
        Assert.Equal(0x90, packet[0]);
        // head_ts = 44100 ⇒ ts2ntp(44100, 44100) = 1 << 32 ⇒ 秒 = 1，小数 = 0
        Assert.Equal(1u, ByteOps.ReadUInt32BE(packet.AsSpan(8)));
        Assert.Equal(0u, ByteOps.ReadUInt32BE(packet.AsSpan(12)));
        // 若错用墙钟，这里会是 2026 年的 NTP 秒（约 0x8C…），绝不会是 1
        Assert.NotEqual(Timing.NtpSeconds(Timing.NtpNow()), ByteOps.ReadUInt32BE(packet.AsSpan(8)));

        Assert.Equal(44100u, ByteOps.ReadUInt32BE(packet.AsSpan(4)));           // head_ts - start_ts
        Assert.Equal(44100u + 66150u, ByteOps.ReadUInt32BE(packet.AsSpan(16))); // rtptime
        sender.Dispose();
    }

    [Fact]
    public void 真实量级的head_ts不会溢出()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var sender = new SyncSender(socket, IPAddress.Loopback, 1, () => default);

        // 真机上 start_ts ≈ ntp2ts(now) ≈ 1.75e14，(head_ts << 16) 会逼近 ulong 上限
        long startTs = Timing.Ntp2Ts(Timing.NtpNow(), Timing.AudioSampleRate);
        var position = new StreamPosition(startTs + 352, startTs, 66150);
        byte[] packet = sender.BuildPacket(false, position);

        ulong ntp = ((ulong)ByteOps.ReadUInt32BE(packet.AsSpan(8)) << 32)
                    | ByteOps.ReadUInt32BE(packet.AsSpan(12));
        // 应当回到"现在"附近（差一个 352 帧 ≈ 8 ms），而不是 0 或某个荒谬的数
        Assert.InRange(Timing.NtpSeconds(ntp),
            Timing.NtpSeconds(Timing.NtpNow()) - 2, Timing.NtpSeconds(Timing.NtpNow()) + 2);

        Assert.Equal(352u, ByteOps.ReadUInt32BE(packet.AsSpan(4)));
        sender.Dispose();
    }

    [Fact]
    public void 周期发送_第一个包0x90之后0x80()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        receiver.Client.ReceiveTimeout = 3000;
        int port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new SyncSender(
            socket, IPAddress.Loopback, port,
            () => new StreamPosition(70000 - 66150, 0, 66150), intervalMs: 30);
        sender.Start();

        IPEndPoint source = new(IPAddress.Any, 0);
        byte[] first = receiver.Receive(ref source);
        byte[] second = receiver.Receive(ref source);

        Assert.Equal(20, first.Length);
        Assert.Equal(20, second.Length);
        Assert.Equal(0x90, first[0]);
        Assert.Equal(0x80, second[0]);
        Assert.Equal(70000u, ByteOps.ReadUInt32BE(first.AsSpan(16)));
    }
}

using System.Net;
using System.Net.Sockets;
using HomePodCast.Core.Protocol;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Tests.Protocol;

/// <summary>
/// RTP 时间轴锚点。
///
/// 这组测试守的是一个「日志上完全正常、就是没声音」的坑：会话建立（SETUP #2）与真正开始
/// 推流之间可能隔好几秒（用户点了连接、过一会儿才点开始，或等采集设备就绪）。若锚点停在
/// 建会话那一刻，首包 rtptime 对应的播放时刻 <c>startTs + latency</c> 早已过去，
/// 接收端会把它当过期数据全部丢弃。latency 越低越致命 —— 250 ms 档下光 RECORD + FLUSH
/// 两个加密往返就够把余量吃光。
/// </summary>
public class TimeBaseAnchorTests : IDisposable
{
    private readonly UdpClient _data = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly UdpClient _control = new(new IPEndPoint(IPAddress.Loopback, 0));

    private static byte[] Shk() => [.. Enumerable.Range(0, 32).Select(i => (byte)(i * 3 + 5))];
    private static byte[] Pcm() => new byte[1408];

    private AudioSender Make(long startTs) =>
        new(_data, _control, IPAddress.Loopback, 12345,
            Shk(), ssrc: 0xAABBCCDD, initialSeq: 1000, startTs: startTs);

    public void Dispose()
    {
        _data.Dispose();
        _control.Dispose();
    }

    [Fact]
    public void 重锚后_起点与游标都落到新时刻()
    {
        using AudioSender sender = Make(startTs: 1_000_000);
        Assert.Equal(1_000_000, sender.StartTs);
        Assert.Equal(1_000_000, sender.Position.HeadTs);

        sender.AnchorTimeBase(9_999_999);

        Assert.Equal(9_999_999, sender.StartTs);
        Assert.Equal(9_999_999, sender.Position.HeadTs);
    }

    /// <summary>
    /// 首包的 rtptime 恒等于 latency（startTs 在公式里被抵消），重锚不改变它 ——
    /// 重锚改变的是 sync 包告诉接收端"这个 rtptime 该在什么时刻播"。
    /// </summary>
    [Fact]
    public void 重锚不改变首包的rtptime()
    {
        using AudioSender a = Make(startTs: 1_000_000);
        using AudioSender b = Make(startTs: 1_000_000);
        b.AnchorTimeBase(500_000_000);

        Assert.Equal(
            ByteOps.ReadUInt32BE(a.NextPacket(Pcm()).AsSpan(4)),
            ByteOps.ReadUInt32BE(b.NextPacket(Pcm()).AsSpan(4)));
        Assert.Equal(AudioSender.DefaultLatency, (long)ByteOps.ReadUInt32BE(a.NextPacket(Pcm()).AsSpan(4)) - 352);
    }

    /// <summary>
    /// 重锚会让 sync 包携带的 NTP 时刻跟着变 —— 这正是重锚的意义所在：
    /// 告诉接收端"首包应当在此刻之后 latency 帧处播放"。
    /// </summary>
    [Fact]
    public void 重锚改变sync包携带的NTP时刻()
    {
        using AudioSender sender = Make(startTs: 1_000_000);
        using var sync = new SyncSender(
            _control, IPAddress.Loopback, 6002, () => sender.Position);

        byte[] before = sync.BuildPacket(first: true, sender.Position);
        sender.AnchorTimeBase(500_000_000);
        byte[] after = sync.BuildPacket(first: true, sender.Position);

        // [4..7] 是 rtptime−latency（两边都是 0，因为还没发包）
        Assert.Equal(before.AsSpan(4, 4).ToArray(), after.AsSpan(4, 4).ToArray());
        // [8..15] 是 ntp = ts2ntp(head_ts)，必须跟着锚点变
        Assert.NotEqual(before.AsSpan(8, 8).ToArray(), after.AsSpan(8, 8).ToArray());
        Assert.Equal(
            Timing.Ts2Ntp(500_000_000, Timing.AudioSampleRate),
            ((ulong)ByteOps.ReadUInt32BE(after.AsSpan(8)) << 32) | ByteOps.ReadUInt32BE(after.AsSpan(12)));
    }

    /// <summary>
    /// 发过包以后不许重锚 —— rtptime 会倒退，接收端必乱。
    /// 停了要重推请走完整重连，这与"切延迟档 = TEARDOWN + 重建会话"是同一条规则。
    /// </summary>
    [Fact]
    public void 发过包之后重锚会抛()
    {
        using AudioSender sender = Make(startTs: 1_000_000);
        sender.NextPacket(Pcm());

        InvalidOperationException ex =
            Assert.Throws<InvalidOperationException>(() => sender.AnchorTimeBase(2_000_000));
        Assert.Contains("第一个音频包之前", ex.Message);
    }

    /// <summary>重锚不许碰 nonce 计数器与序号 —— 归零就是同 key 同 nonce 复用。</summary>
    [Fact]
    public void 重锚不影响序号与nonce计数器()
    {
        using AudioSender sender = Make(startTs: 1_000_000);
        sender.AnchorTimeBase(7_000_000);

        byte[] packet = sender.NextPacket(Pcm());

        Assert.Equal<byte>([0x03, 0xE8], packet[2..4]);      // seq 仍是构造时给的 1000
        Assert.Equal(new byte[8], packet[1436..1444]);        // 计数器仍从 0 起
    }

    [Fact]
    public void 未发包时_PacketsSent为零()
    {
        using AudioSender sender = Make(startTs: 0);
        Assert.Equal(0, sender.PacketsSent);
        sender.NextPacket(Pcm());
        Assert.Equal(1, sender.PacketsSent);
    }
}

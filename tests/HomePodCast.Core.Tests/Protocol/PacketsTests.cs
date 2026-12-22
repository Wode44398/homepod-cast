using HomePodCast.Core.Crypto;
using HomePodCast.Core.Protocol;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Tests.Protocol;

/// <summary>
/// 包布局的逐字节断言。这些是全项目最不容出错的部分：抄错了不会报错，
/// 只会表现为"连上了没声音"或"弱网下永久卡顿"。
/// 固定输入取自 kotlin-to-csharp-port-spec §3.13 的那组，并按修正表改正。
/// </summary>
public class PacketsTests
{
    private static byte[] Shk() => [.. Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 1))];

    private static byte[] Pcm() => [.. Enumerable.Range(0, 1408).Select(i => (byte)(i % 251))];

    // ---------------------------------------------------------------- 音频包

    [Fact]
    public void 音频首包_逐字节布局()
    {
        using var crypto = new HapCrypto(Shk());
        byte[] pcm = Pcm();

        byte[] packet = Packets.BuildAudioPacket(
            first: true, seq: 0x1234, rtptime: 66150, ssrc: 0x01020304, pcm, crypto, counter: 0);

        Assert.Equal(1444, packet.Length);
        Assert.Equal(0x80, packet[0]);
        Assert.Equal(0xE0, packet[1]);                              // 整条流的第一个包
        Assert.Equal<byte>([0x12, 0x34], packet[2..4]);             // seq 大端
        Assert.Equal<byte>([0x00, 0x01, 0x02, 0x66], packet[4..8]); // rtptime = 66150
        Assert.Equal<byte>([0x01, 0x02, 0x03, 0x04], packet[8..12]);// ssrc
        // 包尾 8 字节 = nonce 后 8 字节 = 计数器 u64 **小端**
        Assert.Equal<byte>([0, 0, 0, 0, 0, 0, 0, 0], packet[1436..1444]);

        // 密文可用 shk + counter=0 + AAD=[4..12] 解回原 PCM
        byte[] roundTrip = crypto.Decrypt(packet.AsSpan(12, 1424), 0, packet.AsSpan(4, 8));
        Assert.Equal<byte>(pcm, roundTrip);
    }

    [Fact]
    public void 音频第二包_类型变_0x60_序号与时间戳递进_计数器加一()
    {
        using var crypto = new HapCrypto(Shk());
        byte[] pcm = Pcm();

        Packets.BuildAudioPacket(true, 0x1234, 66150, 0x01020304, pcm, crypto, 0);
        byte[] second = Packets.BuildAudioPacket(
            first: false, seq: 0x1235, rtptime: 66150 + 352, ssrc: 0x01020304, pcm, crypto, counter: 1);

        Assert.Equal(0x60, second[1]);
        Assert.Equal<byte>([0x12, 0x35], second[2..4]);
        Assert.Equal<byte>([0x00, 0x01, 0x03, 0xC6], second[4..8]); // 66502
        Assert.Equal<byte>([0x01, 0, 0, 0, 0, 0, 0, 0], second[1436..1444]);

        Assert.Equal<byte>(pcm, crypto.Decrypt(second.AsSpan(12, 1424), 1, second.AsSpan(4, 8)));
    }

    [Fact]
    public void 音频包_AAD_必须是四到十一字节_取十二字节会解不开()
    {
        using var crypto = new HapCrypto(Shk());
        byte[] packet = Packets.BuildAudioPacket(true, 1, 66150, 0xAABBCCDD, Pcm(), crypto, 0);

        // 正确的 AAD：[4..11]
        crypto.Decrypt(Packets.AudioCiphertext(packet), 0, Packets.AudioAad(packet));

        // 用整个 12 字节 RTP 头当 AAD —— 这是老规格容易犯的错，必须解不开
        Assert.ThrowsAny<Exception>(() =>
            crypto.Decrypt(packet.AsSpan(12, 1424), 0, packet.AsSpan(0, 12)));
    }

    [Fact]
    public void 音频包_负载长度不对直接拒绝()
    {
        using var crypto = new HapCrypto(Shk());
        Assert.Throws<ArgumentException>(() =>
            Packets.BuildAudioPacket(true, 0, 0, 0, new byte[1407], crypto, 0));
    }

    // ---------------------------------------------------------------- sync 包

    [Fact]
    public void sync包_二十字节逐字节布局()
    {
        byte[] packet = Packets.BuildSyncPacket(
            first: true, rtptime: 70000, ntp: 0x1111111122222222UL, latency: 66150);

        Assert.Equal(20, packet.Length);
        Assert.Equal(0x90, packet[0]);                                  // 第一个 sync 包
        Assert.Equal(0xD4, packet[1]);
        Assert.Equal<byte>([0x00, 0x07], packet[2..4]);                  // seqno 死值 7
        Assert.Equal<byte>([0x00, 0x00, 0x0F, 0x0A], packet[4..8]);      // 70000-66150 = 3850
        Assert.Equal<byte>([0x11, 0x11, 0x11, 0x11], packet[8..12]);     // ntp 秒
        Assert.Equal<byte>([0x22, 0x22, 0x22, 0x22], packet[12..16]);    // ntp 小数
        Assert.Equal<byte>([0x00, 0x01, 0x11, 0x70], packet[16..20]);    // rtptime = 70000

        byte[] later = Packets.BuildSyncPacket(false, 70000, 0x1111111122222222UL, 66150);
        Assert.Equal(0x80, later[0]);
    }

    [Fact]
    public void sync包_偏移四等于head_ts减start_ts()
    {
        // rtptime - latency 恒等于 head_ts - start_ts（从 0 开始递增），与 latency 取值无关
        var position = new StreamPosition(HeadTs: 1_000_352, StartTs: 1_000_000, Latency: 11025);
        byte[] packet = Packets.BuildSyncPacket(false, position.Rtptime, 0, position.Latency);

        Assert.Equal(352u, ByteOps.ReadUInt32BE(packet.AsSpan(4)));
        Assert.Equal(11025u + 352u, ByteOps.ReadUInt32BE(packet.AsSpan(16)));
    }

    // ---------------------------------------------------------------- timing 应答

    [Fact]
    public void timing应答_三十二字节_回显proto与sendtime()
    {
        byte[] request = new byte[32];
        request[0] = 0x80;
        request[1] = 0x52;
        request.AsSpan(8, 8).Fill(0x11);   // reftime
        request.AsSpan(16, 8).Fill(0x22);  // recvtime
        request.AsSpan(24, 8).Fill(0x33);  // sendtime

        byte[] reply = Packets.BuildTimingReply(request, 0x0102030405060708UL);

        Assert.Equal(32, reply.Length);
        Assert.Equal(0x80, reply[0]);                                   // 回显请求的 proto
        Assert.Equal(0xD3, reply[1]);
        Assert.Equal<byte>([0x00, 0x07], reply[2..4]);
        Assert.Equal<byte>([0, 0, 0, 0], reply[4..8]);                  // padding 全 0
        Assert.Equal<byte>([0x33, 0x33, 0x33, 0x33, 0x33, 0x33, 0x33, 0x33], reply[8..16]);
        // recvtime 与 sendtime 必须是**同一次** ntp_now 的值
        Assert.Equal<byte>([1, 2, 3, 4, 5, 6, 7, 8], reply[16..24]);
        Assert.Equal<byte>([1, 2, 3, 4, 5, 6, 7, 8], reply[24..32]);
        Assert.Equal<byte>(reply[16..24], reply[24..32]);
    }

    [Fact]
    public void timing请求判定用低七位_真机发的是0xD2不是0x52()
    {
        // 真机抓包（probe-realdevice §3.8）：80 d2 0007 00000000 …，marker bit 是置位的。
        // 死等 0x52 会把设备发来的每一条都丢掉。
        byte[] real = ByteOps.FromHex(
            "80d2000700000000" + "0000000000000000" + "0000000000000000" + "83aa7e80ff7cbbef");
        Assert.Equal(32, real.Length);
        Assert.True(Packets.IsTimingRequest(real));
        // 老规格写的 0x52 也照收
        byte[] lowBitOnly = (byte[])real.Clone();
        lowBitOnly[1] = 0x52;
        Assert.True(Packets.IsTimingRequest(lowBitOnly));

        // 别的类型不收
        byte[] notTiming = (byte[])real.Clone();
        notTiming[1] = 0xD4;
        Assert.False(Packets.IsTimingRequest(notTiming));
        Assert.False(Packets.IsTimingRequest(real.AsSpan(0, 31)));

        // 真机那条请求的 sendtime 会被原样回显到 reftime
        byte[] reply = Packets.BuildTimingReply(real, 0);
        Assert.Equal<byte>(ByteOps.FromHex("83aa7e80ff7cbbef"), reply[8..16]);
    }

    [Fact]
    public void timing应答_proto是回显不是硬编码()
    {
        byte[] request = new byte[32];
        request[0] = 0x91; // 假设对端换了个 proto
        request[1] = 0x52;

        byte[] reply = Packets.BuildTimingReply(request, 0);
        Assert.Equal(0x91, reply[0]);
    }

    // ---------------------------------------------------------------- 重传

    [Fact]
    public void 重传请求_lost_seq在偏移四_不是偏移二()
    {
        // shairport-sync rtp.c:1191-1206 作为发送方就是这么填的：
        // [2..3] 自己的 seqno（恒 1），[4..5] 丢失序号，[6..7] 数量
        byte[] request = [0x80, 0xD5, 0x00, 0x01, 0x12, 0x34, 0x00, 0x02];

        Assert.True(Packets.TryParseRetransmitRequest(request, out ushort lostSeq, out ushort lostCount));
        Assert.Equal(0x1234, lostSeq);   // ← 偏移 4；读成偏移 2 会得到 1
        Assert.Equal(2, lostCount);
    }

    [Fact]
    public void 重传请求_判定用低七位_0x55与0xD5都收()
    {
        byte[] withHighBit = [0x80, 0xD5, 0, 1, 0x00, 0x05, 0x00, 0x01];
        byte[] withoutHighBit = [0x80, 0x55, 0, 1, 0x00, 0x05, 0x00, 0x01];

        Assert.True(Packets.TryParseRetransmitRequest(withHighBit, out ushort a, out _));
        Assert.True(Packets.TryParseRetransmitRequest(withoutHighBit, out ushort b, out _));
        Assert.Equal(5, a);
        Assert.Equal(5, b);
    }

    [Theory]
    [InlineData(new byte[] { 0x80, 0xD5, 0, 1, 0, 5, 0 })]            // 只有 7 字节
    [InlineData(new byte[] { 0x00, 0xD5, 0, 1, 0, 5, 0, 1 })]         // [0] 不是 0x80
    [InlineData(new byte[] { 0x80, 0xD6, 0, 1, 0, 5, 0, 1 })]         // 类型不是重传请求
    public void 重传请求_不合法的一律拒绝(byte[] request)
    {
        Assert.False(Packets.TryParseRetransmitRequest(request, out _, out _));
    }

    [Fact]
    public void 重传应答_一千四百四十八字节_原包原样内嵌()
    {
        using var crypto = new HapCrypto(Shk());
        byte[] original = Packets.BuildAudioPacket(false, 0x1234, 66150, 1, Pcm(), crypto, 7);

        byte[] reply = Packets.BuildRetransmitReply(original);

        Assert.Equal(1448, reply.Length);
        Assert.Equal(0x80, reply[0]);
        Assert.Equal(0xD6, reply[1]);
        Assert.Equal<byte>([0x12, 0x34], reply[2..4]); // 直接切自原包的 [2..3]
        Assert.Equal<byte>(original, reply[4..]);
    }
}

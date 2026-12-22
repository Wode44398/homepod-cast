using HomePodCast.Core.Crypto;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Protocol;

/// <summary>
/// RTP / RTCP 包的拼装与解析（修正表 §2.3 的偏移表，逐字节照抄）。
///
/// **除音频包尾那 8 字节计数器是小端外，本文件所有多字节整数都是大端。**
/// pyatv 的 <c>support/packet.py</c> 用 <c>struct</c> 格式串 <c>"&gt;"</c> 打头，
/// 即全大端且无对齐填充；这里手写偏移，每个字段都在注释里标了偏移和端序。
/// </summary>
public static class Packets
{
    // ---------------------------------------------------------------- 音频包

    /// <summary>音频包总长：12 头 + 1408 密文 + 16 tag + 8 计数器。</summary>
    public const int AudioPacketBytes = 1444;

    /// <summary>每包 352 帧 × 2 声道 × 2 字节。</summary>
    public const int AudioPayloadBytes = 1408;

    public const int FramesPerPacket = 352;

    /// <summary>整条流的**第一个**包用 0xE0，其余（含重传补发）一律 0x60。</summary>
    public const byte AudioTypeFirst = 0xE0;

    public const byte AudioTypeSubsequent = 0x60;

    private const byte RtpVersionMarker = 0x80;

    /// <summary>
    /// 拼一个 1444 字节的音频包。
    ///
    /// <code>
    /// 偏移        长度   内容                                   端序
    ///    0          1   0x80
    ///    1          1   0xE0（整条流第一个）/ 0x60
    ///    2 ..    3    2   seq                                    大端
    ///    4 ..    7    4   rtptime                                大端
    ///    8 ..   11    4   ssrc（= RTSP session_id）              大端
    ///   12 .. 1419 1408   ChaCha20-Poly1305 密文
    /// 1420 .. 1435   16   Poly1305 tag
    /// 1436 .. 1443    8   包计数器 u64                           【小端】
    /// </code>
    ///
    /// key = shk（恰好 32 字节）；nonce = <c>00 00 00 00 ‖ counter u64 LE</c>；
    /// <b>AAD = 本包的 [4..11]</b>（rtptime‖ssrc 那 8 个字节），不是整个 12 字节头 ——
    /// 取成 12 字节 HomePod 收得下但解不开，表现为"连上了没声音"（修正表 §F4）。
    /// </summary>
    public static byte[] BuildAudioPacket(
        bool first, ushort seq, uint rtptime, uint ssrc,
        ReadOnlySpan<byte> pcm, HapCrypto crypto, ulong counter)
    {
        if (pcm.Length != AudioPayloadBytes)
            throw new ArgumentException(
                Msg.T($"音频负载必须是 {AudioPayloadBytes} 字节（352 帧 s16 立体声），收到 {pcm.Length}", $"The audio payload must be {AudioPayloadBytes} bytes (352 frames, s16 stereo), got {pcm.Length}"), nameof(pcm));

        byte[] packet = new byte[AudioPacketBytes];
        WriteAudioPacket(packet, first, seq, rtptime, ssrc, pcm, crypto, counter);
        return packet;
    }

    /// <summary>
    /// 与 <see cref="BuildAudioPacket"/> 同一个包，但写进调用方给的 1444 字节缓冲 ——
    /// 发送热路径用它，每包零分配（重传环里的缓冲循环复用）。
    /// </summary>
    public static void WriteAudioPacket(
        Span<byte> packet, bool first, ushort seq, uint rtptime, uint ssrc,
        ReadOnlySpan<byte> pcm, HapCrypto crypto, ulong counter)
    {
        if (pcm.Length != AudioPayloadBytes)
            throw new ArgumentException(
                Msg.T($"音频负载必须是 {AudioPayloadBytes} 字节（352 帧 s16 立体声），收到 {pcm.Length}", $"The audio payload must be {AudioPayloadBytes} bytes (352 frames, s16 stereo), got {pcm.Length}"), nameof(pcm));
        if (packet.Length != AudioPacketBytes)
            throw new ArgumentException(
                Msg.T($"包缓冲必须是 {AudioPacketBytes} 字节，收到 {packet.Length}", $"The packet buffer must be {AudioPacketBytes} bytes, got {packet.Length}"), nameof(packet));

        packet[0] = RtpVersionMarker;
        packet[1] = first ? AudioTypeFirst : AudioTypeSubsequent;
        ByteOps.WriteUInt16BE(packet[2..], seq);
        ByteOps.WriteUInt32BE(packet[4..], rtptime);
        ByteOps.WriteUInt32BE(packet[8..], ssrc);

        // 密文与 tag 是一次 AEAD 调用的输出，紧挨着落在偏移 12；AAD 是本包的 [4..11]
        crypto.Encrypt(pcm, counter, packet.Slice(4, 8), packet.Slice(12, AudioPayloadBytes + HapCrypto.TagSize));

        // 包尾重复一遍 nonce 的后 8 字节 —— 接收端靠它还原 nonce，所以必须是同一个 counter
        ByteOps.WriteUInt64LE(packet[1436..], counter);
    }

    /// <summary>取出音频包里的密文+tag（1424 字节），单测解密用。</summary>
    public static ReadOnlySpan<byte> AudioCiphertext(ReadOnlySpan<byte> packet) => packet.Slice(12, 1408 + 16);

    /// <summary>取出音频包的 AAD（[4..11]）。</summary>
    public static ReadOnlySpan<byte> AudioAad(ReadOnlySpan<byte> packet) => packet.Slice(4, 8);

    // ---------------------------------------------------------------- sync 包

    public const int SyncPacketBytes = 20;

    /// <summary>整条流的第一个 sync 包用 0x90，之后 0x80。</summary>
    public const byte SyncTypeFirst = 0x90;

    private const byte SyncPayloadType = 0xD4;

    /// <summary>sync/timing 包的 seqno 字段是死值 7（pyatv 传的就是 <c>0x0007</c>）。</summary>
    public const ushort ControlSeqNo = 7;

    /// <summary>
    /// 拼一个 20 字节 sync 包（全大端）。
    ///
    /// <code>
    /// 偏移        内容
    ///    0        0x90（第一个）/ 0x80
    ///    1        0xD4
    ///    2 ..  3  0x0007
    ///    4 ..  7  rtptime − latency  u32   （= head_ts − start_ts，从 0 起递增）
    ///    8 .. 11  ntp 秒                    u32
    ///   12 .. 15  ntp 小数                  u32
    ///   16 .. 19  rtptime                  u32
    /// </code>
    ///
    /// <paramref name="ntp"/> **必须是 <c>Ts2Ntp(head_ts, 44100)</c>，不是 <c>NtpNow()</c>**
    /// （修正表 §G7 / 必改清单第 5 条）：它表示"已推到的音频位置对应的时刻"。
    /// 写成墙钟会让接收端的时钟拟合逐渐跑偏，症状是播放几分钟后开始断续。
    /// 老规格漏了这一条，安卓版就是错的。
    /// </summary>
    public static byte[] BuildSyncPacket(bool first, long rtptime, ulong ntp, long latency)
    {
        byte[] packet = new byte[SyncPacketBytes];
        packet[0] = first ? SyncTypeFirst : RtpVersionMarker;
        packet[1] = SyncPayloadType;
        ByteOps.WriteUInt16BE(packet.AsSpan(2), ControlSeqNo);
        ByteOps.WriteUInt32BE(packet.AsSpan(4), (uint)(rtptime - latency));
        ByteOps.WriteUInt32BE(packet.AsSpan(8), Timing.NtpSeconds(ntp));
        ByteOps.WriteUInt32BE(packet.AsSpan(12), Timing.NtpFraction(ntp));
        ByteOps.WriteUInt32BE(packet.AsSpan(16), (uint)rtptime);
        return packet;
    }

    // ---------------------------------------------------------------- timing 应答

    public const int TimingPacketBytes = 32;

    private const byte TimingReplyType = 0xD3; // 0x53 | 0x80

    /// <summary>timing 请求类型的低 7 位。判定一律按低 7 位，见 <see cref="IsTimingRequest"/>。</summary>
    private const byte TimingRequestTypeLow7 = 0x52;

    /// <summary>
    /// 是不是一条 timing 请求。
    ///
    /// <b>真机发的 <c>[1]</c> 是 <c>0xD2</c>，不是老规格写的 <c>0x52</c></b>
    /// （probe-realdevice §3.8 的抓包：<c>80 d2 0007 …</c>，marker bit 是置位的）。
    /// 所以判定必须用低 7 位 —— 死等 0x52 会把设备发来的每一条请求都丢掉，
    /// 表现为"设备一直重发 timing 请求、会话莫名其妙不稳"。
    /// </summary>
    public static bool IsTimingRequest(ReadOnlySpan<byte> data) =>
        data.Length >= TimingPacketBytes && (data[1] & 0x7F) == TimingRequestTypeLow7;

    /// <summary>
    /// 按收到的 timing 请求拼 32 字节应答（全大端）。
    ///
    /// <code>
    /// 请求（HomePod → 本机 timingPort）
    ///   [0]=0x80 [1]=0x52 [2..3]=seq [4..7]=0
    ///   [8..15]=reftime  [16..23]=recvtime  [24..31]=sendtime
    /// 应答（本机 → 请求来源）
    ///   [0]=回显请求的 proto   [1]=0xD3   [2..3]=0x0007   [4..7]=0
    ///   [8..15]  = 请求的 sendtime（原样回显）
    ///   [16..23] = ntp_now()
    ///   [24..31] = 与上面**同一个** ntp_now()
    /// </code>
    ///
    /// 两处易错（修正表 §G6）：<br/>
    /// ① <c>[0]</c> 是**回显**请求的 proto，不是硬编码 0x80（实测 HomePod 发 0x80，
    ///    硬编码也能过，但回显更保险）；<br/>
    /// ② recvtime 与 sendtime 用**同一次** <c>ntp_now()</c> 的取值 —— pyatv 只取一次，
    ///    分两次取会让 HomePod 算出一个虚假的"本机处理耗时"。
    /// </summary>
    public static byte[] BuildTimingReply(ReadOnlySpan<byte> request, ulong ntpNow)
    {
        if (request.Length < TimingPacketBytes)
            throw new ArgumentException(
                Msg.T($"timing 请求必须至少 {TimingPacketBytes} 字节，收到 {request.Length}", $"A timing request must be at least {TimingPacketBytes} bytes, got {request.Length}"), nameof(request));

        byte[] reply = new byte[TimingPacketBytes];
        reply[0] = request[0];
        reply[1] = TimingReplyType;
        ByteOps.WriteUInt16BE(reply.AsSpan(2), ControlSeqNo);
        // [4..7] padding 保持全 0
        request.Slice(24, 8).CopyTo(reply.AsSpan(8));   // reftime = 请求的 sendtime
        ByteOps.WriteUInt64BE(reply.AsSpan(16), ntpNow); // recvtime
        ByteOps.WriteUInt64BE(reply.AsSpan(24), ntpNow); // sendtime，同一个取值
        return reply;
    }

    // ---------------------------------------------------------------- 重传

    /// <summary>重传请求 8 字节。老规格写成 6 字节、lost_seq 在偏移 2 —— 是错的。</summary>
    public const int RetransmitRequestBytes = 8;

    /// <summary>重传应答 = 4 字节头 + 原包 1444 字节。</summary>
    public const int RetransmitReplyBytes = 4 + AudioPacketBytes;

    private const byte RetransmitReplyType = 0xD6;

    /// <summary>判定用低 7 位：0xD5 与 0x55 都算重传请求（pyatv <c>data[1] &amp; 0x7F == 0x55</c>）。</summary>
    private const byte RetransmitRequestTypeLow7 = 0x55;

    /// <summary>
    /// 解析重传请求（HomePod → 本机 control 端口），8 字节全大端：
    ///
    /// <code>
    /// [0]     0x80
    /// [1]     0xD5（判定用 data[1] &amp; 0x7F == 0x55）
    /// [2..3]  请求方自己的 seqno —— 忽略（shairport-sync 恒发 1）
    /// [4..5]  第一个丢失的 seq        ★ 偏移 4，不是 2
    /// [6..7]  丢失包数量              ★ 偏移 6
    /// </code>
    ///
    /// <b>老规格（以及安卓版）把 lost_seq 读在偏移 2</b>，于是把"请求方 seqno"当成了丢失序号，
    /// 补发的包全是错的 —— 弱网下表现为永久卡顿/爆音，而且日志上看一切正常。
    /// 依据：pyatv <c>raop/packets.py:33-35</c>（<c>RtpHeader</c> 已含 seqno 再 extend 两个 H），
    /// 独立验证：shairport-sync <c>rtp.c:1191-1206</c> 作为**发送方**就是这么填的。
    /// </summary>
    public static bool TryParseRetransmitRequest(
        ReadOnlySpan<byte> data, out ushort lostSeq, out ushort lostCount)
    {
        lostSeq = 0;
        lostCount = 0;
        if (data.Length < RetransmitRequestBytes) return false;
        if (data[0] != RtpVersionMarker) return false;
        if ((data[1] & 0x7F) != RetransmitRequestTypeLow7) return false;

        lostSeq = ByteOps.ReadUInt16BE(data[4..]);
        lostCount = ByteOps.ReadUInt16BE(data[6..]);
        return true;
    }

    /// <summary>
    /// 拼重传应答（1448 字节）：<c>0x80, 0xD6, 原包 seq u16 ‖ 原包完整 1444 字节</c>。
    /// 原包是**加密后的线上字节**，原样重放，nonce/tag 天然对得上。
    /// 发给**请求的来源地址**，不是 SETUP 给的 controlPort（修正表 §F9）。
    /// </summary>
    public static byte[] BuildRetransmitReply(ReadOnlySpan<byte> originalPacket)
    {
        if (originalPacket.Length != AudioPacketBytes)
            throw new ArgumentException(
                Msg.T($"重传的原包必须是 {AudioPacketBytes} 字节，收到 {originalPacket.Length}", $"The original packet to retransmit must be {AudioPacketBytes} bytes, got {originalPacket.Length}"), nameof(originalPacket));

        byte[] reply = new byte[RetransmitReplyBytes];
        reply[0] = RtpVersionMarker;
        reply[1] = RetransmitReplyType;
        originalPacket.Slice(2, 2).CopyTo(reply.AsSpan(2)); // 直接切原包的 seq
        originalPacket.CopyTo(reply.AsSpan(4));
        return reply;
    }
}

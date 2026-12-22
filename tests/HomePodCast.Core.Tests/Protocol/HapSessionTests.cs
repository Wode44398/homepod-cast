using System.Text;
using HomePodCast.Core.Crypto;
using HomePodCast.Core.Protocol;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Tests.Protocol;

public class HapSessionTests
{
    private static byte[] KeyAtoB() => [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

    private static byte[] KeyBtoA() => [.. Enumerable.Range(0x20, 32).Select(i => (byte)i)];

    /// <summary>做一对背靠背的会话：A 的写就是 B 的读。</summary>
    private static (HapSession A, MemoryStream AtoB, HapSession B, MemoryStream BtoA) Pair()
    {
        var atob = new MemoryStream();
        var btoa = new MemoryStream();
        var a = new HapSession(btoa, atob, KeyAtoB(), KeyBtoA());
        var b = new HapSession(atob, btoa, KeyBtoA(), KeyAtoB());
        return (a, atob, b, btoa);
    }

    [Fact]
    public void 大消息分帧_线上字节数精确()
    {
        var (a, atob, b, _) = Pair();
        byte[] message = new byte[2500];
        Random.Shared.NextBytes(message);

        a.Write(message);

        // (2+1024+16)*2 + (2+452+16) = 2554
        Assert.Equal(2554, atob.Length);
        Assert.Equal(3UL, a.WriteCounter);

        atob.Position = 0;
        Assert.Equal<byte>(message, b.ReadExactly(2500));
        Assert.Equal(3UL, b.ReadCounter);
    }

    [Fact]
    public void 长度前缀是小端_AAD就是那两个字节()
    {
        var (a, atob, _, _) = Pair();
        a.Write("ping"u8);

        byte[] wire = atob.ToArray();
        Assert.Equal(2 + 4 + 16, wire.Length);
        // 4 → 04 00（小端）。写成大端就是 00 04，HomePod 会等一个永远不来的 1024 字节帧
        Assert.Equal<byte>([0x04, 0x00], wire[0..2]);

        // 用长度前缀当 AAD 才解得开
        using var crypto = new HapCrypto(KeyAtoB());
        Assert.Equal<byte>("ping"u8.ToArray(), crypto.Decrypt(wire.AsSpan(2), 0, wire.AsSpan(0, 2)));
        // AAD 用别的（比如空）必然失败
        Assert.ThrowsAny<Exception>(() => crypto.Decrypt(wire.AsSpan(2), 0, []));
    }

    [Fact]
    public void 计数器跨帧连续_不按消息重置()
    {
        var (a, atob, b, _) = Pair();

        a.Write(new byte[1500]);   // 2 帧
        a.Write("x"u8);            // 第 3 帧
        Assert.Equal(3UL, a.WriteCounter);

        atob.Position = 0;
        Assert.Equal(1500, b.ReadExactly(1500).Length);
        Assert.Equal<byte>("x"u8.ToArray(), b.ReadExactly(1));

        // 第 3 帧必须用计数器 2 才解得开 —— 若按消息重置，这里会是计数器 0
        atob.Position = 0;
        byte[] wire = atob.ToArray();
        int thirdFrameOffset = (2 + 1024 + 16) + (2 + 476 + 16);
        using var crypto = new HapCrypto(KeyAtoB());
        Assert.Equal<byte>("x"u8.ToArray(),
            crypto.Decrypt(wire.AsSpan(thirdFrameOffset + 2, 1 + 16), 2, wire.AsSpan(thirdFrameOffset, 2)));
    }

    [Fact]
    public void 任意分块读回原文()
    {
        var (a, atob, b, _) = Pair();
        byte[] message = new byte[3000];
        for (int i = 0; i < message.Length; i++) message[i] = (byte)(i % 253);
        a.Write(message);

        atob.Position = 0;
        var assembled = new List<byte>();
        bool big = true;
        while (assembled.Count < 3000)
        {
            int want = Math.Min(big ? 777 : 13, 3000 - assembled.Count);
            assembled.AddRange(b.ReadExactly(want));
            big = !big;
        }

        Assert.Equal<byte>(message, assembled.ToArray());
    }

    [Fact]
    public void 空消息也写出一个零长度帧()
    {
        var (a, atob, _, _) = Pair();
        a.Write([]);

        Assert.Equal(2 + 16, atob.Length);
        Assert.Equal<byte>([0x00, 0x00], atob.ToArray()[0..2]);
    }

    [Fact]
    public void 篡改任意一字节都会被tag挡下并包成IOException()
    {
        var (a, atob, b, _) = Pair();
        a.Write("hello world"u8);

        byte[] wire = atob.ToArray();
        wire[^1] ^= 0xFF;

        var tampered = new MemoryStream(wire);
        var reader = new HapSession(tampered, new MemoryStream(), KeyBtoA(), KeyAtoB());
        Assert.Throws<IOException>(() => reader.ReadExactly(11));
        _ = b;
    }

    [Fact]
    public void 收发两个方向的计数器互相独立()
    {
        var (a, atob, b, btoa) = Pair();

        a.Write("one"u8);
        a.Write("two"u8);
        b.Write("reply"u8);

        atob.Position = 0;
        btoa.Position = 0;

        Assert.Equal<byte>("one"u8.ToArray(), b.ReadExactly(3));
        Assert.Equal<byte>("two"u8.ToArray(), b.ReadExactly(3));
        Assert.Equal<byte>("reply"u8.ToArray(), a.ReadExactly(5));

        Assert.Equal(2UL, a.WriteCounter);
        Assert.Equal(1UL, a.ReadCounter);
        Assert.Equal(1UL, b.WriteCounter);
        Assert.Equal(2UL, b.ReadCounter);
    }

    [Fact]
    public void 缓冲区只有一个字节时必须等而不是猜长度()
    {
        // 这是修正表 §C5 点名的坑：pyatv 在只剩 1 字节时会算出错误的长度。
        var (a, atob, _, _) = Pair();
        a.Write("ping"u8);
        byte[] wire = atob.ToArray();

        var receiver = new HapSession(new MemoryStream(), new MemoryStream(), KeyBtoA(), KeyAtoB());
        receiver.Feed(wire.AsSpan(0, 1)); // 只喂 1 字节，不能崩也不能乱解
        receiver.Feed(wire.AsSpan(1));    // 补齐后才解得出
        // 这里用 Feed 直接喂完整帧，ReadExactly 不会再去读底层空流
        Assert.Equal<byte>("ping"u8.ToArray(), receiver.ReadExactly(4));
    }

    [Fact]
    public void 单帧明文超过1024直接拒绝()
    {
        var (a, _, _, _) = Pair();
        Assert.Throws<ArgumentException>(() => a.EncryptFrame(new byte[1025]));
    }

    [Fact]
    public void 一帧里塞多条消息的碎片也能正确重组()
    {
        // HAP 作用在整条字节流上：一次 Write 的内容可能横跨若干 RTSP 消息
        var (a, atob, b, _) = Pair();
        byte[] combined = Encoding.ASCII.GetBytes(
            "RTSP/1.0 200 OK\r\nCSeq: 0\r\n\r\nRTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n");
        a.Write(combined);

        atob.Position = 0;
        HttpMessage first = HttpSerializer.Read(b.ReadExactly);
        HttpMessage second = HttpSerializer.Read(b.ReadExactly);

        Assert.Equal("0", first.Headers.Get("CSeq"));
        Assert.Equal("1", second.Headers.Get("CSeq"));
    }

    [Fact]
    public void 底层流断开时抛EndOfStream()
    {
        var (_, atob, b, _) = Pair();
        atob.Position = 0;
        Assert.Throws<EndOfStreamException>(() => b.ReadExactly(1));
        _ = ByteOps.ToHex([]);
    }
}

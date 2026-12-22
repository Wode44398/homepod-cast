using System.Numerics;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Tests.Util;

public class ByteOpsTests
{
    /// <summary>
    /// SRP 里 A/B/S 必须按模数 N 的长度（3072 位 = 384 字节）左补零。
    /// 少补一个字节，H(A‖B) 就完全不同，证明对不上，配对静默失败。
    /// </summary>
    [Fact]
    public void ToFixedBigEndian_PadsOnTheLeft()
    {
        Assert.Equal(new byte[] { 0x00, 0x00, 0x01, 0x02 },
            new BigInteger(0x0102).ToFixedBigEndian(4));

        byte[] padded = BigInteger.One.ToFixedBigEndian(384);
        Assert.Equal(384, padded.Length);
        Assert.Equal(1, padded[383]);
        Assert.All(padded[..383], b => Assert.Equal(0, b));
    }

    [Fact]
    public void ToFixedBigEndian_ExactFit()
    {
        byte[] value = Enumerable.Range(1, 384).Select(i => (byte)i).ToArray();
        BigInteger n = value.ToUnsignedBigInteger();
        Assert.Equal(value, n.ToFixedBigEndian(384));
    }

    [Fact]
    public void ToFixedBigEndian_TooLong_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new BigInteger(0x010203).ToFixedBigEndian(2));

    [Fact]
    public void ToFixedBigEndian_Negative_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new BigInteger(-1).ToFixedBigEndian(4));

    /// <summary>
    /// .NET 的 BigInteger 是有符号小端，最高位为 1 的字节串直接解析会变成负数 ——
    /// 必须走 isUnsigned/isBigEndian 这条路。
    /// </summary>
    [Fact]
    public void ToUnsignedBigInteger_HighBitSet_StaysPositive()
    {
        BigInteger n = new byte[] { 0xFF, 0xFF }.ToUnsignedBigInteger();
        Assert.Equal(new BigInteger(65535), n);
        Assert.Equal(1, n.Sign);
    }

    [Fact]
    public void BigEndianRoundTrip()
    {
        Span<byte> buf = stackalloc byte[8];
        ByteOps.WriteUInt32BE(buf, 0xDEADBEEF);
        Assert.Equal(0xDEADBEEF, ByteOps.ReadUInt32BE(buf));
        Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, buf[..4].ToArray());

        ByteOps.WriteUInt64BE(buf, 0x0102030405060708UL);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, buf.ToArray());
    }

    [Fact]
    public void LittleEndianWrite()
    {
        Span<byte> buf = stackalloc byte[8];
        ByteOps.WriteUInt64LE(buf, 0x0102030405060708UL);
        Assert.Equal(new byte[] { 8, 7, 6, 5, 4, 3, 2, 1 }, buf.ToArray());
    }

    [Fact]
    public void Xor_RequiresEqualLength()
    {
        Assert.Equal(new byte[] { 0x0F, 0xF0 }, ByteOps.Xor([0xFF, 0x0F], [0xF0, 0xFF]));
        Assert.Throws<ArgumentException>(() => ByteOps.Xor([0x01], [0x01, 0x02]));
    }

    /// <summary>AirPlay 的 PCM 是大端 s16，Windows 采集出来是小端，必须逐样本翻转。</summary>
    [Fact]
    public void SwapInt16Endianness()
    {
        byte[] pcm = [0x34, 0x12, 0xCD, 0xAB];
        ByteOps.SwapInt16Endianness(pcm);
        Assert.Equal([0x12, 0x34, 0xAB, 0xCD], pcm);

        Assert.Throws<ArgumentException>(() => ByteOps.SwapInt16Endianness(new byte[3]));
    }

    [Fact]
    public void SwapInt16Endianness_IsItsOwnInverse()
    {
        var rng = new Random(42);
        byte[] original = new byte[1408];
        rng.NextBytes(original);

        byte[] swapped = (byte[])original.Clone();
        ByteOps.SwapInt16Endianness(swapped);
        ByteOps.SwapInt16Endianness(swapped);
        Assert.Equal(original, swapped);
    }

    [Fact]
    public void HexRoundTrip()
    {
        byte[] bytes = [0x00, 0x0f, 0xff, 0xa5];
        Assert.Equal("000fffa5", bytes.ToHex());
        Assert.Equal(bytes, ByteOps.FromHex("000FFFA5"));
        Assert.Equal(bytes, ByteOps.FromHex("00 0f ff a5"));
    }

    [Fact]
    public void Concat()
    {
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, ByteOps.Concat([1, 2], [], [3, 4, 5]));
        Assert.Empty(ByteOps.Concat());
    }

    [Fact]
    public void ModPowPositive_NormalizesNegativeBase()
    {
        BigInteger n = 3072;
        BigInteger result = ByteOps.ModPowPositive(-5, 3, n);
        Assert.True(result.Sign >= 0);
        Assert.Equal(BigInteger.ModPow(-5, 3, n) + n, result);
    }
}

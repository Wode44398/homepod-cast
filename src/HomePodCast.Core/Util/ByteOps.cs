using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace HomePodCast.Core.Util;

/// <summary>
/// 字节/大数工具。AirPlay 协议里除 HAP 帧长前缀和所有 nonce 计数器是小端外，
/// 其余多字节整数一律大端 —— 这里两种都提供，调用点必须明确写出端序。
/// </summary>
public static class ByteOps
{
    // ---------------------------------------------------------------- 大端

    public static void WriteUInt16BE(Span<byte> dst, ushort value) =>
        BinaryPrimitives.WriteUInt16BigEndian(dst, value);

    public static void WriteUInt32BE(Span<byte> dst, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(dst, value);

    public static void WriteUInt64BE(Span<byte> dst, ulong value) =>
        BinaryPrimitives.WriteUInt64BigEndian(dst, value);

    public static ushort ReadUInt16BE(ReadOnlySpan<byte> src) =>
        BinaryPrimitives.ReadUInt16BigEndian(src);

    public static uint ReadUInt32BE(ReadOnlySpan<byte> src) =>
        BinaryPrimitives.ReadUInt32BigEndian(src);

    public static ulong ReadUInt64BE(ReadOnlySpan<byte> src) =>
        BinaryPrimitives.ReadUInt64BigEndian(src);

    // ---------------------------------------------------------------- 小端

    public static void WriteUInt16LE(Span<byte> dst, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(dst, value);

    public static void WriteUInt64LE(Span<byte> dst, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(dst, value);

    public static ushort ReadUInt16LE(ReadOnlySpan<byte> src) =>
        BinaryPrimitives.ReadUInt16LittleEndian(src);

    // ---------------------------------------------------------------- 大数

    /// <summary>
    /// 无符号大数 → 定长大端字节。SRP 里 A/B/S 必须按模数 N 的长度左补零
    /// （RFC 2945 的 PAD 约定），少一个字节整个证明就对不上。
    /// </summary>
    public static byte[] ToFixedBigEndian(this BigInteger value, int length)
    {
        if (value.Sign < 0)
            throw new ArgumentOutOfRangeException(nameof(value), Msg.T("负数不能编码为无符号定长字节", "A negative number cannot be encoded as unsigned fixed-length bytes"));

        byte[] raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (raw.Length == length) return raw;
        if (raw.Length > length)
            throw new ArgumentOutOfRangeException(nameof(length),
                Msg.T($"大数需要 {raw.Length} 字节，装不进 {length} 字节", $"The number needs {raw.Length} bytes and does not fit in {length}"));

        byte[] padded = new byte[length];
        raw.CopyTo(padded, length - raw.Length);
        return padded;
    }

    /// <summary>大端无符号字节 → 大数。</summary>
    public static BigInteger ToUnsignedBigInteger(this ReadOnlySpan<byte> bytes) =>
        new(bytes, isUnsigned: true, isBigEndian: true);

    /// <summary>大端无符号字节 → 大数。</summary>
    public static BigInteger ToUnsignedBigInteger(this byte[] bytes) =>
        new(bytes, isUnsigned: true, isBigEndian: true);

    /// <summary>非负模幂。BigInteger.ModPow 对负底数会返回负值，这里归一化。</summary>
    public static BigInteger ModPowPositive(BigInteger value, BigInteger exponent, BigInteger modulus)
    {
        BigInteger r = BigInteger.ModPow(value, exponent, modulus);
        return r.Sign < 0 ? r + modulus : r;
    }

    // ---------------------------------------------------------------- 杂项

    /// <summary>逐字节异或，两边必须等长（SRP 的 H(N) XOR H(g)）。</summary>
    public static byte[] Xor(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length)
            throw new ArgumentException(Msg.T($"异或两边长度不同：{a.Length} vs {b.Length}", $"XOR operands differ in length: {a.Length} vs {b.Length}"));
        byte[] result = new byte[a.Length];
        for (int i = 0; i < a.Length; i++) result[i] = (byte)(a[i] ^ b[i]);
        return result;
    }

    public static byte[] Concat(params byte[][] parts)
    {
        int total = 0;
        foreach (byte[] p in parts) total += p.Length;
        byte[] result = new byte[total];
        int offset = 0;
        foreach (byte[] p in parts)
        {
            p.CopyTo(result, offset);
            offset += p.Length;
        }
        return result;
    }

    /// <summary>小写 hex。注意 pyatv 在某处把 SRP 的 K 再 hex 成 ASCII 当 HKDF 的 IKM。</summary>
    public static string ToHex(this ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(bytes);

    public static string ToHex(this byte[] bytes) => Convert.ToHexStringLower(bytes);

    public static byte[] FromHex(string hex) =>
        Convert.FromHexString(hex.Replace(" ", "").Replace("\n", "").Replace("\r", ""));

    /// <summary>定时安全比较，用于证明/标签校验。</summary>
    public static bool FixedTimeEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        CryptographicOperations.FixedTimeEquals(a, b);

    /// <summary>s16 主机序（小端）→ 大端，原地。AirPlay 的 PCM 是大端。</summary>
    public static void SwapInt16Endianness(Span<byte> pcm)
    {
        if ((pcm.Length & 1) != 0)
            throw new ArgumentException(Msg.T("s16 缓冲区长度必须是偶数", "An s16 buffer must have an even length"), nameof(pcm));
        for (int i = 0; i + 1 < pcm.Length; i += 2)
            (pcm[i], pcm[i + 1]) = (pcm[i + 1], pcm[i]);
    }
}

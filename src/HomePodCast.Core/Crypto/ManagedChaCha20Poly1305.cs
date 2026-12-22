using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace HomePodCast.Core.Crypto;

/// <summary>
/// 纯托管的 ChaCha20-Poly1305（RFC 8439）。
///
/// 只在 <see cref="System.Security.Cryptography.ChaCha20Poly1305"/>.IsSupported 为 false 时兜底
/// —— 系统实现要 Windows 10 build 20142+ 的 BCrypt 支持，老系统上没有。
/// Poly1305 这里用 <see cref="BigInteger"/> 做 2^130−5 上的模运算：比 26-bit limb 慢一个量级，
/// 但**显然正确**，而这条路本来就是极少走的兜底路径。热路径（音频包）在现代系统上走的是原生实现。
/// 正确性由 RFC 8439 §2.8.2 官方向量守着。
/// </summary>
internal static class ManagedChaCha20Poly1305
{
    private const int BlockSize = 64;
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;

    /// <summary>2^130 − 5</summary>
    private static readonly BigInteger P =
        (BigInteger.One << 130) - 5;

    /// <summary>加密并把 16 字节 tag 写进 <paramref name="tag"/>。</summary>
    public static void Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
                               ReadOnlySpan<byte> plaintext, Span<byte> ciphertext,
                               Span<byte> tag, ReadOnlySpan<byte> aad)
    {
        Validate(key, nonce, tag);
        if (ciphertext.Length != plaintext.Length)
            throw new ArgumentException(Msg.T("密文缓冲区长度必须与明文相同", "The ciphertext buffer must be as long as the plaintext"), nameof(ciphertext));

        Span<byte> otk = stackalloc byte[KeySize];
        Poly1305KeyGen(key, nonce, otk);

        ChaCha20Xor(key, nonce, initialCounter: 1, plaintext, ciphertext);
        Poly1305Mac(otk, aad, ciphertext, tag);
    }

    /// <summary>校验 tag 并解密；tag 不符抛 <see cref="CryptographicException"/>。</summary>
    public static void Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
                               ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag,
                               Span<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        Validate(key, nonce, tag);
        if (plaintext.Length != ciphertext.Length)
            throw new ArgumentException(Msg.T("明文缓冲区长度必须与密文相同", "The plaintext buffer must be as long as the ciphertext"), nameof(plaintext));

        Span<byte> otk = stackalloc byte[KeySize];
        Poly1305KeyGen(key, nonce, otk);

        Span<byte> expected = stackalloc byte[TagSize];
        Poly1305Mac(otk, aad, ciphertext, expected);

        if (!CryptographicOperations.FixedTimeEquals(expected, tag))
            throw new CryptographicException(Msg.T("ChaCha20-Poly1305 认证标签校验失败", "ChaCha20-Poly1305 tag verification failed"));

        ChaCha20Xor(key, nonce, initialCounter: 1, ciphertext, plaintext);
    }

    private static void Validate(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> tag)
    {
        if (key.Length != KeySize) throw new ArgumentException(Msg.T($"密钥必须 {KeySize} 字节", $"The key must be {KeySize} bytes"), nameof(key));
        if (nonce.Length != NonceSize) throw new ArgumentException(Msg.T($"nonce 必须 {NonceSize} 字节", $"The nonce must be {NonceSize} bytes"), nameof(nonce));
        if (tag.Length != TagSize) throw new ArgumentException(Msg.T($"tag 必须 {TagSize} 字节", $"The tag must be {TagSize} bytes"), nameof(tag));
    }

    // ------------------------------------------------------------------ ChaCha20

    private static void Poly1305KeyGen(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, Span<byte> otk)
    {
        Span<byte> block = stackalloc byte[BlockSize];
        ChaCha20Block(key, nonce, counter: 0, block);
        block[..KeySize].CopyTo(otk);
    }

    private static void ChaCha20Xor(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
                                    uint initialCounter, ReadOnlySpan<byte> input, Span<byte> output)
    {
        Span<byte> keyStream = stackalloc byte[BlockSize];
        uint counter = initialCounter;

        for (int offset = 0; offset < input.Length; offset += BlockSize)
        {
            ChaCha20Block(key, nonce, counter++, keyStream);
            int len = Math.Min(BlockSize, input.Length - offset);
            for (int i = 0; i < len; i++)
                output[offset + i] = (byte)(input[offset + i] ^ keyStream[i]);
        }
    }

    private static void ChaCha20Block(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
                                      uint counter, Span<byte> output)
    {
        Span<uint> state = stackalloc uint[16];
        // "expand 32-byte k"
        state[0] = 0x61707865; state[1] = 0x3320646e; state[2] = 0x79622d32; state[3] = 0x6b206574;
        for (int i = 0; i < 8; i++)
            state[4 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(i * 4, 4));
        state[12] = counter;
        for (int i = 0; i < 3; i++)
            state[13 + i] = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(i * 4, 4));

        Span<uint> working = stackalloc uint[16];
        state.CopyTo(working);

        for (int round = 0; round < 10; round++)
        {
            QuarterRound(working, 0, 4, 8, 12);
            QuarterRound(working, 1, 5, 9, 13);
            QuarterRound(working, 2, 6, 10, 14);
            QuarterRound(working, 3, 7, 11, 15);
            QuarterRound(working, 0, 5, 10, 15);
            QuarterRound(working, 1, 6, 11, 12);
            QuarterRound(working, 2, 7, 8, 13);
            QuarterRound(working, 3, 4, 9, 14);
        }

        for (int i = 0; i < 16; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(i * 4, 4), working[i] + state[i]);
    }

    private static void QuarterRound(Span<uint> s, int a, int b, int c, int d)
    {
        s[a] += s[b]; s[d] = BitOperations.RotateLeft(s[d] ^ s[a], 16);
        s[c] += s[d]; s[b] = BitOperations.RotateLeft(s[b] ^ s[c], 12);
        s[a] += s[b]; s[d] = BitOperations.RotateLeft(s[d] ^ s[a], 8);
        s[c] += s[d]; s[b] = BitOperations.RotateLeft(s[b] ^ s[c], 7);
    }

    // ------------------------------------------------------------------ Poly1305

    private static void Poly1305Mac(ReadOnlySpan<byte> otk, ReadOnlySpan<byte> aad,
                                    ReadOnlySpan<byte> ciphertext, Span<byte> tag)
    {
        (BigInteger r, BigInteger s) = SplitOneTimeKey(otk);
        BigInteger acc = BigInteger.Zero;

        // 17 字节的工作块复用：第 17 字节用来放"满块"时追加的那个 1 位。
        // 注意不能在循环里 stackalloc —— C# 的 stackalloc 到方法结束才回收。
        Span<byte> buf = stackalloc byte[17];

        // AEAD 里 aad 与密文都零填充到 16 字节边界，所以喂给 Poly1305 的每一块都是满块
        AbsorbPadded(ref acc, r, aad, buf, zeroPadToBlock: true);
        AbsorbPadded(ref acc, r, ciphertext, buf, zeroPadToBlock: true);

        // 长度块：len(aad) u64 LE ‖ len(ct) u64 LE
        buf.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(buf[..8], (ulong)aad.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(8, 8), (ulong)ciphertext.Length);
        buf[16] = 0x01;
        acc = (acc + new BigInteger(buf, isUnsigned: true, isBigEndian: false)) * r % P;

        Finish(acc, s, tag);
    }

    /// <summary>
    /// 裸 Poly1305 MAC（不带 AEAD 的补齐与长度块），只为对 RFC 8439 §2.5.2 的官方向量。
    /// 生产路径走 <see cref="Poly1305Mac"/>。
    /// </summary>
    internal static void Poly1305Raw(ReadOnlySpan<byte> otk, ReadOnlySpan<byte> message, Span<byte> tag)
    {
        (BigInteger r, BigInteger s) = SplitOneTimeKey(otk);
        BigInteger acc = BigInteger.Zero;
        Span<byte> buf = stackalloc byte[17];
        AbsorbPadded(ref acc, r, message, buf, zeroPadToBlock: false);
        Finish(acc, s, tag);
    }

    /// <summary>一次性密钥拆成 clamp 过的 r 与 s（RFC 8439 §2.5）。</summary>
    private static (BigInteger R, BigInteger S) SplitOneTimeKey(ReadOnlySpan<byte> otk)
    {
        Span<byte> rBytes = stackalloc byte[16];
        otk[..16].CopyTo(rBytes);
        rBytes[3] &= 15; rBytes[7] &= 15; rBytes[11] &= 15; rBytes[15] &= 15;
        rBytes[4] &= 252; rBytes[8] &= 252; rBytes[12] &= 252;

        return (new BigInteger(rBytes, isUnsigned: true, isBigEndian: false),
                new BigInteger(otk[16..], isUnsigned: true, isBigEndian: false));
    }

    private static void Finish(BigInteger acc, BigInteger s, Span<byte> tag)
    {
        BigInteger result = (acc + s) & ((BigInteger.One << 128) - 1);
        byte[] resultBytes = result.ToByteArray(isUnsigned: true, isBigEndian: false);
        tag.Clear();
        resultBytes.AsSpan(0, Math.Min(TagSize, resultBytes.Length)).CopyTo(tag);
    }

    /// <summary>
    /// 逐 16 字节吸收：acc = (acc + n) * r mod (2^130−5)，n 是块尾追加一个 0x01 位的小端整数。
    ///
    /// 残块的 1 位放哪儿，两种语义必须分清（写反了密文全对、只有 tag 错）：
    /// <list type="bullet">
    /// <item>裸 Poly1305（<paramref name="zeroPadToBlock"/> = false）：最后一个残块的 1 位
    ///   **紧跟数据**，即 2^(8·len)。</item>
    /// <item>AEAD 构造（= true）：mac_data 里 aad 与密文各自先零填充到 16 字节边界，
    ///   于是每一块都是满块，1 位**永远落在第 17 字节**，即 2^128。</item>
    /// </list>
    /// </summary>
    private static void AbsorbPadded(ref BigInteger acc, BigInteger r, ReadOnlySpan<byte> data,
                                     Span<byte> buf, bool zeroPadToBlock)
    {
        for (int offset = 0; offset < data.Length; offset += 16)
        {
            int len = Math.Min(16, data.Length - offset);
            buf.Clear();
            data.Slice(offset, len).CopyTo(buf);
            buf[zeroPadToBlock ? 16 : len] = 0x01;
            acc = (acc + new BigInteger(buf, isUnsigned: true, isBigEndian: false)) * r % P;
        }
    }
}

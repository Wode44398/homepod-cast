using System.Security.Cryptography;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Crypto;

/// <summary>
/// AirPlay/HAP 用到的 ChaCha20-Poly1305（规格 §3 会话封帧、§4 音频包）。
///
/// nonce 一律是 <c>4 个零字节 ‖ 计数器 u64 小端</c>。协议里出现两套独立计数器：
/// HAP 帧计数器（收发各一，每帧 +1）与音频包计数器（每包 +1），互不相干。
///
/// 优先用系统实现（CNG/OpenSSL，硬件加速）；系统不支持时退回
/// <see cref="ManagedChaCha20Poly1305"/>。两条路由同一组 RFC 8439 向量守着。
/// </summary>
public sealed class HapCrypto : IDisposable
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;

    /// <summary>当前进程是否走系统实现（诊断面板会显示）。</summary>
    public static bool UsesNativeImplementation => ChaCha20Poly1305.IsSupported;

    private readonly byte[] _key;
    private readonly ChaCha20Poly1305? _native;

    public HapCrypto(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeySize)
            throw new ArgumentException(Msg.T($"ChaCha20 密钥必须 {KeySize} 字节，收到 {key.Length}", $"The ChaCha20 key must be {KeySize} bytes, got {key.Length}"), nameof(key));
        _key = key.ToArray();
        _native = ChaCha20Poly1305.IsSupported ? new ChaCha20Poly1305(_key) : null;
    }

    /// <summary>12 字节 nonce：4 个零字节 ‖ <paramref name="counter"/> 的 u64 小端。</summary>
    public static byte[] Nonce(ulong counter)
    {
        byte[] nonce = new byte[NonceSize];
        ByteOps.WriteUInt64LE(nonce.AsSpan(4), counter);
        return nonce;
    }

    /// <summary>加密，返回 <c>密文 ‖ 16 字节 tag</c>（协议线上就是这样紧挨着的）。</summary>
    public byte[] Encrypt(ReadOnlySpan<byte> plaintext, ulong counter, ReadOnlySpan<byte> aad) =>
        Encrypt(plaintext, Nonce(counter), aad);

    public byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> aad)
    {
        byte[] output = new byte[plaintext.Length + TagSize];
        Span<byte> ciphertext = output.AsSpan(0, plaintext.Length);
        Span<byte> tag = output.AsSpan(plaintext.Length, TagSize);

        if (_native is not null)
            _native.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        else
            ManagedChaCha20Poly1305.Encrypt(_key, nonce, plaintext, ciphertext, tag, aad);

        return output;
    }

    /// <summary>
    /// 加密到调用方给的缓冲里，<b>不分配</b>。音频包每秒 125 个，走上面那个返回数组的重载
    /// 就是每秒几百 KB 的垃圾，而且重传环要留 8 秒 —— 这些数组全都会活过 Gen0，
    /// 把 Gen1/Gen2 回收的频率抬上去。低延迟档下一次几毫秒的 GC 停顿就够听见。
    /// </summary>
    /// <param name="output">长度必须是 <c>plaintext.Length + TagSize</c>：密文在前，tag 紧跟。</param>
    public void Encrypt(ReadOnlySpan<byte> plaintext, ulong counter, ReadOnlySpan<byte> aad, Span<byte> output)
    {
        if (output.Length != plaintext.Length + TagSize)
            throw new ArgumentException(
                Msg.T($"输出缓冲必须是 {plaintext.Length + TagSize} 字节，收到 {output.Length}", $"The output buffer must be {plaintext.Length + TagSize} bytes, got {output.Length}"), nameof(output));

        Span<byte> nonce = stackalloc byte[NonceSize];
        nonce.Clear();
        ByteOps.WriteUInt64LE(nonce[4..], counter);

        Span<byte> ciphertext = output[..plaintext.Length];
        Span<byte> tag = output.Slice(plaintext.Length, TagSize);

        if (_native is not null)
            _native.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        else
            ManagedChaCha20Poly1305.Encrypt(_key, nonce, plaintext, ciphertext, tag, aad);
    }

    /// <summary><paramref name="ciphertextAndTag"/> = 密文 ‖ 16 字节 tag；tag 不符抛异常。</summary>
    public byte[] Decrypt(ReadOnlySpan<byte> ciphertextAndTag, ulong counter, ReadOnlySpan<byte> aad) =>
        Decrypt(ciphertextAndTag, Nonce(counter), aad);

    public byte[] Decrypt(ReadOnlySpan<byte> ciphertextAndTag, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> aad)
    {
        if (ciphertextAndTag.Length < TagSize)
            throw new CryptographicException(Msg.T($"密文短于 tag 长度（{ciphertextAndTag.Length} < {TagSize}）", $"The ciphertext is shorter than the tag ({ciphertextAndTag.Length} < {TagSize})"));

        ReadOnlySpan<byte> ciphertext = ciphertextAndTag[..^TagSize];
        ReadOnlySpan<byte> tag = ciphertextAndTag[^TagSize..];
        byte[] plaintext = new byte[ciphertext.Length];

        if (_native is not null)
            _native.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        else
            ManagedChaCha20Poly1305.Decrypt(_key, nonce, ciphertext, tag, plaintext, aad);

        return plaintext;
    }

    public void Dispose()
    {
        _native?.Dispose();
        CryptographicOperations.ZeroMemory(_key);
    }
}

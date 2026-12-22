using System.Security.Cryptography;
using System.Text;
using HomePodCast.Core.Crypto;

namespace HomePodCast.Core.Tests.Crypto;

public class HapCryptoTests
{
    private static byte[] Hex(string s) => Convert.FromHexString(s);

    /// <summary>RFC 8439 §2.8.2 官方 AEAD 向量。</summary>
    private static readonly byte[] VecKey =
        Hex("808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f");
    private static readonly byte[] VecAad = Hex("50515253c0c1c2c3c4c5c6c7");
    private static readonly byte[] VecNonce = Hex("070000004041424344454647");
    private static readonly byte[] VecPlaintext = Encoding.ASCII.GetBytes(
        "Ladies and Gentlemen of the class of '99: If I could offer you only one tip "
        + "for the future, sunscreen would be it.");
    private static readonly byte[] VecExpected = Hex(
        "d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d63dbea45e8ca9671282fafb69"
        + "da92728b1a71de0a9e060b2905d6a5b67ecd3b3692ddbd7f2d778b8c9803aee328091b58fab324e4fad6759"
        + "45585808b4831d7bc3ff4def08e4b7a9de576d26586cec64b6116"
        + "1ae10b594f09e26a7e902ecbd0600691"); // 末 16 字节是 tag

    [Fact]
    public void Rfc8439_Vector_SystemImplementation()
    {
        using var crypto = new HapCrypto(VecKey);
        byte[] encrypted = crypto.Encrypt(VecPlaintext, VecNonce, VecAad);

        Assert.Equal(VecExpected, encrypted);
        Assert.Equal(VecPlaintext, crypto.Decrypt(encrypted, VecNonce, VecAad));
    }

    /// <summary>兜底实现走同一条向量 —— 老系统上跑的是这条路。</summary>
    [Fact]
    public void Rfc8439_Vector_ManagedFallback()
    {
        byte[] ciphertext = new byte[VecPlaintext.Length];
        byte[] tag = new byte[16];
        ManagedChaCha20Poly1305.Encrypt(VecKey, VecNonce, VecPlaintext, ciphertext, tag, VecAad);

        byte[] combined = new byte[ciphertext.Length + tag.Length];
        ciphertext.CopyTo(combined, 0);
        tag.CopyTo(combined, ciphertext.Length);
        Assert.Equal(VecExpected, combined);

        byte[] roundTrip = new byte[VecPlaintext.Length];
        ManagedChaCha20Poly1305.Decrypt(VecKey, VecNonce, ciphertext, tag, roundTrip, VecAad);
        Assert.Equal(VecPlaintext, roundTrip);
    }

    /// <summary>
    /// 托管兜底与系统实现在各种长度上必须逐字节一致 —— 尤其是不满 16 字节的尾块
    /// （Poly1305 的 1 位要紧跟数据而不是补零后再放，这是最常写错的一处）与空 aad。
    /// </summary>
    [Fact]
    public void ManagedFallback_MatchesSystemImplementation_AcrossLengths()
    {
        // 系统不支持时这条比对无从谈起（那种机器上本来就只跑托管兜底，由上一条向量守着）
        if (!ChaCha20Poly1305.IsSupported) return;

        var rng = new Random(20260906);
        int[] lengths = [0, 1, 15, 16, 17, 31, 32, 63, 64, 351, 1024, 1408];
        int[] aadLengths = [0, 1, 8, 12, 16, 17];

        byte[] key = new byte[32];
        rng.NextBytes(key);
        using var native = new ChaCha20Poly1305(key);

        foreach (int len in lengths)
        {
            foreach (int aadLen in aadLengths)
            {
                byte[] plaintext = new byte[len];
                byte[] aad = new byte[aadLen];
                rng.NextBytes(plaintext);
                rng.NextBytes(aad);
                byte[] nonce = HapCrypto.Nonce((ulong)(len * 31 + aadLen));

                byte[] nativeCt = new byte[len], nativeTag = new byte[16];
                native.Encrypt(nonce, plaintext, nativeCt, nativeTag, aad);

                byte[] managedCt = new byte[len], managedTag = new byte[16];
                ManagedChaCha20Poly1305.Encrypt(key, nonce, plaintext, managedCt, managedTag, aad);

                Assert.Equal(nativeCt, managedCt);
                Assert.Equal(nativeTag, managedTag);
            }
        }
    }

    [Fact]
    public void ManagedFallback_RejectsTamperedTag()
    {
        byte[] key = new byte[32];
        byte[] nonce = HapCrypto.Nonce(7);
        byte[] plaintext = Encoding.ASCII.GetBytes("hello hap");
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        ManagedChaCha20Poly1305.Encrypt(key, nonce, plaintext, ciphertext, tag, []);

        tag[^1] ^= 1;
        Assert.Throws<CryptographicException>(() =>
            ManagedChaCha20Poly1305.Decrypt(key, nonce, ciphertext, tag, new byte[plaintext.Length], []));
    }

    /// <summary>nonce = 4 个零字节 ‖ u64 小端计数器（规格 §3）。</summary>
    [Fact]
    public void NonceLayout_Is4ZeroBytesPlusUInt64LittleEndian()
    {
        Assert.Equal(Hex("000000000100000000000000"), HapCrypto.Nonce(1));
        Assert.Equal(Hex("000000008877665544332211"), HapCrypto.Nonce(0x1122334455667788UL));
        Assert.Equal(Hex("000000000000000000000000"), HapCrypto.Nonce(0));
        Assert.Equal(Hex("00000000ffffffffffffffff"), HapCrypto.Nonce(ulong.MaxValue));
    }

    [Fact]
    public void RoundTrip_AndTamperDetection()
    {
        byte[] key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        using var crypto = new HapCrypto(key);
        byte[] aad = [0x55, 0x02];
        byte[] message = Encoding.ASCII.GetBytes("hello hap");

        byte[] encrypted = crypto.Encrypt(message, 0, aad);
        Assert.Equal(message.Length + HapCrypto.TagSize, encrypted.Length);
        Assert.Equal(message, crypto.Decrypt(encrypted, 0, aad));

        byte[] tampered = (byte[])encrypted.Clone();
        tampered[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => crypto.Decrypt(tampered, 0, aad));

        // 换了 aad 也必须失败（HAP 封帧的 aad 就是那 2 个长度字节）
        Assert.ThrowsAny<CryptographicException>(() => crypto.Decrypt(encrypted, 0, [0x55, 0x03]));
        // 换了计数器同样失败
        Assert.ThrowsAny<CryptographicException>(() => crypto.Decrypt(encrypted, 1, aad));
    }

    [Fact]
    public void Constructor_RejectsWrongKeySize()
    {
        Assert.Throws<ArgumentException>(() => new HapCrypto(new byte[31]));
        Assert.Throws<ArgumentException>(() => new HapCrypto(new byte[64]));
    }
}

public class Poly1305Tests
{
    private static byte[] Hex(string s) => Convert.FromHexString(s.Replace(":", "").Replace(" ", ""));

    /// <summary>RFC 8439 §2.5.2 的官方 Poly1305 MAC 向量（裸 MAC，不含 AEAD 框架）。</summary>
    [Fact]
    public void Rfc8439_Section_2_5_2()
    {
        byte[] otk = Hex("85:d6:be:78:57:55:6d:33:7f:44:52:fe:42:d5:06:a8:"
                       + "01:03:80:8a:fb:0d:b2:fd:4a:bf:f6:af:41:49:f5:1b");
        byte[] message = System.Text.Encoding.ASCII.GetBytes("Cryptographic Forum Research Group");

        byte[] tag = new byte[16];
        ManagedChaCha20Poly1305.Poly1305Raw(otk, message, tag);

        Assert.Equal(Hex("a8:06:1d:c1:30:51:36:c6:c2:2b:8b:af:0c:01:27:a9"), tag);
    }
}

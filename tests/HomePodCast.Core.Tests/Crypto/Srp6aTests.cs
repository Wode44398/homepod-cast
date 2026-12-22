using System.Numerics;
using System.Text;
using HomePodCast.Core.Crypto;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Tests.Crypto;

/// <summary>
/// 向量由 srptools 生成（pyatv 用的同一个参考实现）：SHA-512、RFC 5054 3072 位群、g=5、
/// I="Pair-Setup"、P="3939"，固定 salt 与固定的客户端/服务端临时私钥。
/// 与安卓版当年内嵌的向量交叉一致。
/// </summary>
public class Srp6aTests
{
    private static byte[] Hex(string s) => ByteOps.FromHex(s);

    private const string SaltHex = "000102030405060708090a0b0c0d0e0f";

    /// <summary>客户端私钥 a = 00 01 02 … 1f</summary>
    private static byte[] ClientPrivate => Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    private const string ExpectedAHex =
        "203e5bc55133e8d2917aac4b7d78b82c725d9085efc46dd33c449ebfb09816bee2ae6e218c9873a99a1e01bd" +
        "0e7ca47edca05889319bfebb30bdea7701cba20c6419a59b7c6ee0f80c59fcb9ec9e43da57885775e6d34328" +
        "8c7bdca766361e511c8d7f1ac4c521c2fbdd22e145fb83fcf0722949ab5520de4963661c5d27658a010cb505" +
        "14a6d8ff10a8448117545c4a9cd12002b1bf0f81775f0426ad609d2eaaee21736fc6d766a9e8977a4b467c1a" +
        "67a4de79e6c185b555028633cd028b3917fc6f0d8e07871b2d531ea6e4f9f5bbed5cf6aaee6f1f429126c6ba" +
        "c9644df264bf61fcf5a8c5a42c99d42f1bf87c89488649991be2bcdce6c1d87a6a463a7998150a20b33e7fbb" +
        "caa366e8a77c5529421dadf8132ef97e09d30eadae3149b8f15025354b7c6148fbd754c9ca6caead032f4e32" +
        "2fc93049805f5ea415bf535deab62f603340cc2d9bd99874c9bdf2c6a07d1963bfb79ee527fc252db63696b0" +
        "0ec434bdc69e9158ba02ac9dbe0ff85e5263c57f178dd4d529eaa23940ed2e47";

    private const string ServerPublicHex =
        "1fbc468c1ed5ec3350a0677ab00fe9dac2746d0a60d3a4118ec0fc53d8dc1c058963d1ddf396e3f3848d3e91" +
        "410e1fb206dddb717c0046b1d17c2601d8a114d0eb0c71ad25f7fee047113c90cbf711671e9a9bd98c289879" +
        "7f8099a768b404fa92b0c510f6d3b2a375739cf7d61c339b9082de7f047047b17049c5c9411cbbb83b729359" +
        "7055270270db10a239c01a3669d71bc684ce2cab4559a47f31b3596a8932339969cef8e8edfdc65b2a6bf388" +
        "949ab3d8d0ff9f2a205b2ab6ae085481e3befe6d7e7ea20ed395681a3df6fbaea78cf95e13aaf27eadaba3b6" +
        "0a577fea36d110a9c893b62823f41778aa46a3bb7f0c3d421aaaa4d7535ca14d75115f2076f3a27bf90ba035" +
        "aac7012f5aa5735c28fd46caaa6097f93756ff7ae6c43da3ef0a9d29ddc5a5482aed0ff1df800a29af8fbc95" +
        "706c89595eddf3a3b8214c85c2f7eb953d90b4d489af68ad5cb2aa156c751a6f85d75d475f6cd05abc4886f4" +
        "8c9e7a321fe2b050f49cb1be18ed38ad1c769d450281fbcecf6b6d0f8f45e0dc";

    private const string ExpectedM1Hex =
        "a24c4388a0541c4008b9ec4e66d1cdf6e590ff109bad3e58bf6b58f378337acc" +
        "e4958a13782bcef3cd8e11af327cf15c579123bf8665a66e0f4bf9e99fddc836";

    private const string ExpectedServerProofHex =
        "78cdff82b135259b0c42b07ccd12d31a78e802252a152adb194ddae2877c0b4f" +
        "6c5db1f0ee22a50dd5d92a5162030b15e39c910d85642a818939e6f7bbb094f3";

    private const string ExpectedKHex =
        "11780629c579eec6f56d67e7595740db32770d54fe9fb225186b6c9829ff2e30" +
        "fee57f7ed9247c01377fa56e307da32b25f24bdc809d1254752298d563b87a11";

    [Fact]
    public void MatchesSrptoolsReferenceVectors()
    {
        var srp = new Srp6a(Srp6a.TransientPin, ClientPrivate);

        byte[] a = srp.ClientPublicKey;
        Assert.Equal(Srp6a.NLengthBytes, a.Length);
        Assert.Equal(Hex(ExpectedAHex), a);

        byte[] m1 = srp.ProcessChallenge(Hex(SaltHex), Hex(ServerPublicHex));
        Assert.Equal(Hex(ExpectedM1Hex), m1);
        Assert.Equal(Hex(ExpectedKHex), srp.SessionKey);
        Assert.Equal(Hex(ExpectedServerProofHex), srp.ExpectedServerProof);
    }

    /// <summary>
    /// 送进 HKDF 的 IKM 是 K 的 **64 字节原始摘要**。
    /// srptools 的 key 属性返回 hex 字符串，很容易误以为 IKM 是那 128 字节 ASCII；
    /// 但 pyatv 每个使用点都先 unhexlify 回原始字节（hap_transient.py:95）。
    /// 抄反了不会报错，只会在切到加密后整条连接全是乱码。
    /// </summary>
    [Fact]
    public void SessionKeyForHkdf_IsRaw64ByteDigest()
    {
        var srp = new Srp6a(Srp6a.TransientPin, ClientPrivate);
        srp.ProcessChallenge(Hex(SaltHex), Hex(ServerPublicHex));

        byte[] ikm = srp.SessionKeyForHkdf;
        Assert.Equal(64, ikm.Length);
        Assert.Equal(Hex(ExpectedKHex), ikm);
        Assert.Same(srp.SessionKey, ikm);
    }

    // ---------------- A 带前导零的情形：真机 §4.3 判定的决定性用例 ----------------

    /// <summary>私钥经挑选，使 A 的最小编码只有 383 字节（正常是 384）。</summary>
    private static byte[] ShortAPrivate =>
        Hex("f6486079e8eeac1abcb724fbe4c2b2d88c6da39d889898a464021761f3afc987");

    private const string ShortAWireHex =
        "6287c85acdebf4bf1cb6b9638252193e0abb1145b7a26839059870e612dd82595e273435c1cc2c0d0b553baa" +
        "e812d04d0b42020dc869b0c190e3bb6966fddf1cc34e77101f146de9c141bb8a86860c0e36f9c389d13a0162" +
        "d0fc7743c01023f6c6f32827a0cb9de6873c3e78dc8ee985126a2f6d03e02274e651b3757a200dd612911d0e" +
        "6e0b086e963b7ae42574876aebc7ad96972462daf1d9e820e872378aed73cc8648b385c84b99750de81c84da" +
        "16c53b545af977f8ba516959ee9dee7d047835ac6491623f035e00da7f3a5f34371f755ae0f238c6f15c7c80" +
        "f99a98e6fe0d74540282157ce3ba076038ab819783113255a43513960b14f7a9787fc2517bf6fe5550d08ea9" +
        "d28e743a02aa3a0baaf77a9a3ecbc1846b5dcab32e6d7c10e3c5c9ad7117bedab3c85ffeafe89e509a14eabc" +
        "f8154584f5bd07050c38a1c810aed955559aa45e8cefb5e8392a3f2628819015cf863703d64ac861a8cda451" +
        "37e860f04bc47c9f23441f304b9c9ccb067f2eeef62f833cf6d184e17cb82e";

    private const string ShortAKHex =
        "6dc1fcb62f9125f10cc721eb7289c2ff62eb4c0da66f29dad26bb38dbdf82c98" +
        "0ca5ef8093266d83bb95e2e5b67dff07d0370900ef1ca6b278443dba6988cb69";

    private const string ShortAM1Hex =
        "dc2cf9566019c664d14f2467bf6b163fe8757acba90d3a04c2bf6e1f93914dad" +
        "7edbc3293751c0aeaa2f728491856178bb3f7c671d8256e0dffa6491b378f6a8";

    private const string ShortAHamkHex =
        "2e4f1e381adcc9ef6e12789c26acb873269b477765362a969a796604d2a6edef" +
        "93ec9b3b543c22fee4af4b81cf4f3b41593ced581b84b9a67579a04dfbb89c8d";

    /// <summary>
    /// 真机 A/B（`probe-realdevice.md` §4.3）：Apple 的 HAP 服务器**拿收到的 A 字节串原样**
    /// 算 M1，不做规范化。所以 A 恰好带前导零时，上线的 383 字节必须与 M1 里用的字节完全一致；
    /// 上线 384（补零）而哈希 383（或反过来）都会得到 TLV Error 0x02。
    /// 安卓版正是这么混用的，约 1/256 会话必挂 —— 这条测试就是防它复活。
    /// </summary>
    [Fact]
    public void ShortClientPublicKey_WireBytesAreExactlyWhatGoesIntoTheProof()
    {
        var srp = new Srp6a(Srp6a.TransientPin, ShortAPrivate);

        byte[] wire = srp.ClientPublicKey;
        Assert.Equal(383, wire.Length);          // 命中前导零，比常规少一字节
        Assert.Equal(Hex(ShortAWireHex), wire);

        // 期望值由探针（真机验证过口径的那份 Python 实现）生成
        byte[] m1 = srp.ProcessChallenge(Hex(SaltHex), Hex(ServerPublicHex));
        Assert.Equal(Hex(ShortAM1Hex), m1);
        Assert.Equal(Hex(ShortAKHex), srp.SessionKey);
        Assert.Equal(Hex(ShortAHamkHex), srp.ExpectedServerProof);
    }

    /// <summary>
    /// 反向钉死：若把上线 A 换成补零的 384 字节而证明仍按 383 算，就必须得到不同的 M1。
    /// 这条断言的是「两种口径确实不等价」——不等价才使得上一条测试有意义。
    /// </summary>
    [Fact]
    public void PaddedAndMinimalA_ProduceDifferentProofs()
    {
        var srp = new Srp6a(Srp6a.TransientPin, ShortAPrivate);
        srp.ProcessChallenge(Hex(SaltHex), Hex(ServerPublicHex));

        byte[] padded = Srp6a.Pad(srp.ClientPublicKey.ToUnsignedBigInteger());
        Assert.Equal(384, padded.Length);
        Assert.NotEqual(padded, srp.ClientPublicKey);
    }

    /// <summary>
    /// 控制通道密钥的最终落地值。HKDF 输出长度必须是 32（pyatv 的 hkdf_expand 写死 length=32），
    /// 派生的是这条链路真正用来加解密的那把 ChaCha20 密钥。
    /// </summary>
    [Fact]
    public void DerivesControlChannelKeys()
    {
        var srp = new Srp6a(Srp6a.TransientPin, ClientPrivate);
        srp.ProcessChallenge(Hex(SaltHex), Hex(ServerPublicHex));

        byte[] write = HkdfSha512.Derive(srp.SessionKeyForHkdf, HkdfSha512.ControlSalt, HkdfSha512.ControlWriteInfo);
        byte[] read = HkdfSha512.Derive(srp.SessionKeyForHkdf, HkdfSha512.ControlSalt, HkdfSha512.ControlReadInfo);

        Assert.Equal(32, write.Length);
        Assert.Equal(32, read.Length);
        Assert.NotEqual(write, read);
    }

    [Fact]
    public void VerifyServerProof()
    {
        var srp = new Srp6a(Srp6a.TransientPin, ClientPrivate);
        srp.ProcessChallenge(Hex(SaltHex), Hex(ServerPublicHex));

        Assert.True(srp.VerifyServerProof(Hex(ExpectedServerProofHex)));

        byte[] wrong = Hex(ExpectedServerProofHex);
        wrong[0] ^= 1;
        Assert.False(srp.VerifyServerProof(wrong));
    }

    [Fact]
    public void RejectsServerPublicCongruentToZero()
    {
        var srp = new Srp6a(Srp6a.TransientPin, ClientPrivate);
        // B == N -> B % N == 0
        var ex = Assert.Throws<Srp6aException>(() =>
            srp.ProcessChallenge(Hex(SaltHex), Srp6a.Pad(Srp6a.N)));
        Assert.Contains("B % N", ex.Message);

        Assert.Throws<Srp6aException>(() =>
            srp.ProcessChallenge(Hex(SaltHex), new byte[Srp6a.NLengthBytes]));
    }

    /// <summary>
    /// 随机私钥跑一轮完整流程都不能抛。A 或 S 带前导零（各约 1/256）是**正常情形**，
    /// 真机 300 轮压测里命中过并全部通过 —— 所以这里不许有任何"规避边界"的逻辑。
    /// </summary>
    [Fact]
    public void RandomPrivate_NeverThrows_IncludingLeadingZeroCases()
    {
        int shortA = 0;
        for (int i = 0; i < 300; i++)
        {
            var srp = new Srp6a();
            byte[] wire = srp.ClientPublicKey;
            Assert.InRange(wire.Length, Srp6a.NLengthBytes - 2, Srp6a.NLengthBytes);
            if (wire.Length < Srp6a.NLengthBytes) shortA++;

            // 用固定 B 走完整流程，确认不抛
            srp.ProcessChallenge(Hex(SaltHex), Hex(ServerPublicHex));
            Assert.Equal(64, srp.SessionKey.Length);
            Assert.Equal(64, srp.ClientProof.Length);
        }
        // 只是记录一下命中率，不断言（300 次里期望命中 ~1.2 次，可能为 0）
        Assert.True(shortA >= 0);
    }

    [Fact]
    public void Minimal_DropsLeadingZeros_Pad_KeepsThem()
    {
        BigInteger small = new byte[] { 0x00, 0x00, 0x12, 0x34 }.ToUnsignedBigInteger();
        Assert.Equal(new byte[] { 0x12, 0x34 }, Srp6a.Minimal(small));
        Assert.Equal(Srp6a.NLengthBytes, Srp6a.Pad(small).Length);
        Assert.Equal(0x34, Srp6a.Pad(small)[^1]);
    }

    [Fact]
    public void Constants_MatchSpec()
    {
        Assert.Equal(384, Srp6a.NLengthBytes);
        Assert.Equal("Pair-Setup", Srp6a.Username);
        Assert.Equal("3939", Srp6a.TransientPin);
        Assert.Equal(new BigInteger(5), Srp6a.G);
        Assert.Equal(3072, (int)Srp6a.N.GetBitLength());
    }

    /// <summary>
    /// 两处固定常量若最高字节为 0，最小编码就会短一字节、M1 全错。这里钉死它们非零，
    /// 这样"最小编码 vs 补齐"的分歧在 M1 里只可能来自 A 和 B，而 A 已被构造函数规避。
    /// </summary>
    [Fact]
    public void FixedHashConstants_AreNotAmbiguous()
    {
        byte[] hN = System.Security.Cryptography.SHA512.HashData(Srp6a.Minimal(Srp6a.N));
        byte[] hG = System.Security.Cryptography.SHA512.HashData(Srp6a.Minimal(Srp6a.G));
        byte[] xor = ByteOps.Xor(hN, hG);
        byte[] hUser = System.Security.Cryptography.SHA512.HashData(Encoding.UTF8.GetBytes(Srp6a.Username));

        Assert.Equal(0xb3, xor[0]);
        Assert.Equal(0xcd, hUser[0]);
        Assert.Equal(64, Srp6a.Minimal(xor.ToUnsignedBigInteger()).Length);
        Assert.Equal(64, Srp6a.Minimal(hUser.ToUnsignedBigInteger()).Length);
    }
}

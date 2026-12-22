using System.Text;
using HomePodCast.Core.Crypto;

namespace HomePodCast.Core.Tests.Crypto;

/// <summary>
/// HKDF-SHA512。RFC 5869 只给了 SHA-256 的官方向量，这里用它的三个用例结构配
/// SHA-512，期望值由 Python 的 hashlib/hmac 独立算出，并与安卓版内嵌向量交叉比对一致。
/// </summary>
public class HkdfTests
{
    private static byte[] Hex(string s) => Convert.FromHexString(s);

    [Fact]
    public void Case1_WithSha512()
    {
        byte[] ikm = Enumerable.Repeat((byte)0x0b, 22).ToArray();
        byte[] salt = Hex("000102030405060708090a0b0c");
        byte[] info = Hex("f0f1f2f3f4f5f6f7f8f9");

        byte[] prk = HkdfSha512.Extract(salt, ikm);
        Assert.Equal(
            Hex("665799823737ded04a88e47e54a5890bb2c3d247c7a4254a8e61350723590a26"
              + "c36238127d8661b88cf80ef802d57e2f7cebcf1e00e083848be19929c61b4237"),
            prk);

        Assert.Equal(
            Hex("832390086cda71fb47625bb5ceb168e4c8e26a1a16ed34d9fc7fe92c1481579338da362cb8d9f925d7cb"),
            HkdfSha512.Expand(prk, info, 42));
    }

    [Fact]
    public void Case2_LongInputs()
    {
        byte[] ikm = Enumerable.Range(0x00, 0x50).Select(i => (byte)i).ToArray();
        byte[] salt = Enumerable.Range(0x60, 0x50).Select(i => (byte)i).ToArray();
        byte[] info = Enumerable.Range(0xb0, 0x50).Select(i => (byte)i).ToArray();

        byte[] prk = HkdfSha512.Extract(salt, ikm);
        Assert.Equal(
            Hex("35672542907d4e142c00e84499e74e1de08be86535f924e022804ad775dde27e"
              + "c86cd1e5b7d178c74489bdbeb30712beb82d4f97416c5a94ea81ebdf3e629e4a"),
            prk);

        Assert.Equal(
            Hex("ce6c97192805b346e6161e821ed165673b84f400a2b514b2fe23d84cd189ddf1"
              + "b695b48cbd1c8388441137b3ce28f16aa64ba33ba466b24df6cfcb021ecff235"
              + "f6a2056ce3af1de44d572097a8505d9e7a93"),
            HkdfSha512.Expand(prk, info, 82));
    }

    [Fact]
    public void Case3_EmptySaltAndInfo()
    {
        // 空 salt 必须按 HashLen 个零字节处理（RFC 5869 §2.2）——写成真空串会得到完全不同的密钥
        byte[] ikm = Enumerable.Repeat((byte)0x0b, 22).ToArray();
        byte[] prk = HkdfSha512.Extract([], ikm);

        Assert.Equal(
            Hex("fd200c4987ac491313bd4a2a13287121247239e11c9ef82802044b66ef357e5b"
              + "194498d0682611382348572a7b1611de54764094286320578a863f36562b0df6"),
            prk);

        Assert.Equal(
            Hex("f5fa02b18298a72a8c23898a8703472c6eb179dc204c03425c970e3b164bf90fff22d04836d0e2343bac"),
            HkdfSha512.Expand(prk, [], 42));
    }

    [Fact]
    public void Derive_MatchesExtractThenExpand()
    {
        byte[] ikm = Hex("11780629c579eec6f56d67e7595740db32770d54fe9fb225186b6c9829ff2e30");
        byte[] salt = Encoding.ASCII.GetBytes(HkdfSha512.ControlSalt);
        byte[] info = Encoding.ASCII.GetBytes(HkdfSha512.ControlWriteInfo);

        Assert.Equal(
            HkdfSha512.Expand(HkdfSha512.Extract(salt, ikm), info, 32),
            HkdfSha512.Derive(ikm, salt, info));
    }

    [Fact]
    public void SaltAndInfoConstants_HaveExactSpelling()
    {
        // 拼错不会报错，只会静默配不上对 —— 所以钉死在测试里
        Assert.Equal("Control-Salt", HkdfSha512.ControlSalt);
        Assert.Equal("Control-Write-Encryption-Key", HkdfSha512.ControlWriteInfo);
        Assert.Equal("Control-Read-Encryption-Key", HkdfSha512.ControlReadInfo);
        Assert.Equal("Events-Salt", HkdfSha512.EventsSalt);
        Assert.Equal("Events-Write-Encryption-Key", HkdfSha512.EventsWriteInfo);
        Assert.Equal("Events-Read-Encryption-Key", HkdfSha512.EventsReadInfo);
    }
}

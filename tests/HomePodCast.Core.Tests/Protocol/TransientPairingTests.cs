using HomePodCast.Core.Crypto;
using HomePodCast.Core.Protocol;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Tests.Protocol;

/// <summary>
/// 用 <see cref="Crypto.Srp6aTests"/> 那套 srptools 确定性向量脚本化一台假 HomePod，
/// 把 M1/M3 的报文逐字节钉死。
/// </summary>
public class TransientPairingTests
{
    private const string SaltHex = "000102030405060708090a0b0c0d0e0f";

    private static byte[] ClientPrivate => [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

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

    private static TestTransport ScriptedHomePod(byte[]? m4Body = null)
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("HTTP/1.1", 200, "OK");
        transport.EnqueueResponse("HTTP/1.1", 200, "OK", null, Tlv8.Encode(
            (TlvType.Salt, ByteOps.FromHex(SaltHex)),
            (TlvType.PublicKey, ByteOps.FromHex(ServerPublicHex))));
        transport.EnqueueResponse("HTTP/1.1", 200, "OK", null,
            m4Body ?? Tlv8.Encode((TlvType.Proof, ByteOps.FromHex(ExpectedServerProofHex))));
        return transport;
    }

    private static TransientPairing Pairing(TestTransport transport, List<string>? log = null) =>
        new(transport, Srp6a.TransientPin,
            srpFactory: pin => new Srp6a(pin, ClientPrivate),
            log: log is null ? null : log.Add);

    [Fact]
    public void 完整握手_报文与派生密钥都对得上()
    {
        TestTransport transport = ScriptedHomePod();
        TransientPairing pairing = Pairing(transport);

        PairingResult result = pairing.Pair();

        // ── 三条请求的顺序与协议版本
        string text = transport.WrittenText;
        Assert.Contains("POST /pair-pin-start HTTP/1.1\r\n", text, StringComparison.Ordinal);
        Assert.Contains("POST /pair-setup HTTP/1.1\r\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("RTSP/1.0", text, StringComparison.Ordinal);
        // 配对用的 UA 是 320.20，不是 RTSP 那个 550.10
        Assert.Contains("User-Agent: AirPlay/320.20\r\n", text, StringComparison.Ordinal);
        Assert.Contains("X-Apple-HKP: 4\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Connection: keep-alive\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Content-Type: application/octet-stream\r\n", text, StringComparison.Ordinal);

        // ── M1 与 M3 的 TLV
        List<byte[]> bodies = ExtractBodies(transport.WrittenBytes);
        Assert.Equal(3, bodies.Count);
        Assert.Empty(bodies[0]); // /pair-pin-start 无 body

        Dictionary<byte, byte[]> m1 = Tlv8.Decode(bodies[1]);
        Assert.Equal<byte>([0x00], m1[TlvType.Method]);
        Assert.Equal<byte>([0x01], m1[TlvType.SeqNo]);
        Assert.Equal<byte>([0x10], m1[TlvType.Flags]); // TransientPairing

        Dictionary<byte, byte[]> m3 = Tlv8.Decode(bodies[2]);
        Assert.Equal<byte>([0x03], m3[TlvType.SeqNo]);
        Assert.Equal<byte>(ByteOps.FromHex(ExpectedAHex), m3[TlvType.PublicKey]);
        Assert.Equal(384, m3[TlvType.PublicKey].Length);
        Assert.Equal<byte>(ByteOps.FromHex(ExpectedM1Hex), m3[TlvType.Proof]);

        // ── 派生的密钥
        byte[] k = ByteOps.FromHex(ExpectedKHex);
        Assert.Equal<byte>(k, result.SessionKey);
        Assert.Equal<byte>(k, result.HkdfIkm); // IKM 是 64 字节原始摘要，不是 128 字节 hex ASCII
        Assert.Equal(64, result.HkdfIkm.Length);
        Assert.Equal<byte>(
            HkdfSha512.Derive(k, HkdfSha512.ControlSalt, HkdfSha512.ControlWriteInfo), result.WriteKey);
        Assert.Equal<byte>(
            HkdfSha512.Derive(k, HkdfSha512.ControlSalt, HkdfSha512.ControlReadInfo), result.ReadKey);
        Assert.Equal(32, result.WriteKey.Length);
        Assert.Equal(32, result.ReadKey.Length);

        Assert.True(pairing.ServerProofVerified);
    }

    [Fact]
    public void 无body的pair_pin_start不发ContentLength()
    {
        TestTransport transport = ScriptedHomePod();
        Pairing(transport).Pair();

        string first = transport.WrittenText[..transport.WrittenText.IndexOf("\r\n\r\n", StringComparison.Ordinal)];
        Assert.DoesNotContain("Content-Length", first, StringComparison.Ordinal);
    }

    [Fact]
    public void 服务器证明不对只记日志不中断()
    {
        byte[] wrongProof = new byte[64];
        TestTransport transport = ScriptedHomePod(Tlv8.Encode((TlvType.Proof, wrongProof)));
        var log = new List<string>();
        TransientPairing pairing = Pairing(transport, log);

        PairingResult result = pairing.Pair(); // 不抛

        Assert.False(pairing.ServerProofVerified);
        Assert.Equal<byte>(ByteOps.FromHex(ExpectedKHex), result.SessionKey);
        Assert.Contains(log, line => line.Contains("服务器证明", StringComparison.Ordinal));
    }

    [Fact]
    public void M4没带证明就跳过校验()
    {
        TestTransport transport = ScriptedHomePod(Tlv8.Encode((TlvType.SeqNo, [0x04])));
        TransientPairing pairing = Pairing(transport);

        pairing.Pair();

        Assert.Null(pairing.ServerProofVerified);
    }

    [Fact]
    public void pair_pin_start非200直接抛()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("HTTP/1.1", 500, "Internal Server Error");

        var ex = Assert.Throws<PairingException>(() => Pairing(transport).Pair());
        Assert.Equal(500, ex.StatusCode);
    }

    [Theory]
    [InlineData(TlvError.Authentication, "认证失败")]
    [InlineData(TlvError.Backoff, "退避")]
    [InlineData(TlvError.Unavailable, "不可配对")]
    [InlineData(TlvError.Busy, "设备忙")]
    public void TLV错误码被翻成人话(TlvError error, string expectedFragment)
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("HTTP/1.1", 200, "OK");
        transport.EnqueueResponse("HTTP/1.1", 200, "OK", null,
            Tlv8.Encode((TlvType.Error, [(byte)error])));

        var ex = Assert.Throws<PairingException>(() => Pairing(transport).Pair());
        Assert.Equal(error, ex.TlvErrorCode);
        Assert.Contains(expectedFragment, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Backoff会把设备建议的等待秒数带出来()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("HTTP/1.1", 200, "OK");
        transport.EnqueueResponse("HTTP/1.1", 200, "OK", null, Tlv8.Encode(
            (TlvType.Error, [(byte)TlvError.Backoff]),
            (TlvType.BackOff, [30, 0]))); // 小端 30 秒

        var ex = Assert.Throws<PairingException>(() => Pairing(transport).Pair());
        Assert.Contains("30 秒", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void M2缺Salt或PublicKey会明确报出缺了什么()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("HTTP/1.1", 200, "OK");
        transport.EnqueueResponse("HTTP/1.1", 200, "OK", null,
            Tlv8.Encode((TlvType.Salt, new byte[16])));

        var ex = Assert.Throws<InvalidOperationException>(() => Pairing(transport).Pair());
        Assert.Contains("服务器公钥", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>把连着写出的若干条报文按空行切开，取每条的 body。</summary>
    private static List<byte[]> ExtractBodies(byte[] stream)
    {
        var bodies = new List<byte[]>();
        int offset = 0;
        while (offset < stream.Length)
        {
            int headerEnd = -1;
            for (int i = offset; i + 3 < stream.Length; i++)
            {
                if (stream[i] == '\r' && stream[i + 1] == '\n' && stream[i + 2] == '\r' && stream[i + 3] == '\n')
                {
                    headerEnd = i + 4;
                    break;
                }
            }
            if (headerEnd < 0) break;

            string head = System.Text.Encoding.ASCII.GetString(stream, offset, headerEnd - offset);
            int length = 0;
            foreach (string line in head.Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(line["Content-Length:".Length..].Trim());
            }

            bodies.Add(stream.AsSpan(headerEnd, length).ToArray());
            offset = headerEnd + length;
        }
        return bodies;
    }
}

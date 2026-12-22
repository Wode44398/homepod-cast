using System.Text;
using HomePodCast.Core.Protocol;

namespace HomePodCast.Core.Tests.Protocol;

public class RtspClientTests
{
    private static RtspClient Make(TestTransport transport) =>
        new(transport, "10.0.0.5", sessionId: 123, dacpId: "1A2B3C4D5E6F7890", activeRemote: 42);

    [Fact]
    public void 无body时一个ContentLength都不发()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "0")]);

        Make(transport).Record();

        // 逐字符：请求行 → User-Agent → 四个通用头 → 空行。没有 Content-Type，没有 Content-Length
        Assert.Equal(
            "RECORD rtsp://10.0.0.5/123 RTSP/1.0\r\n" +
            "User-Agent: AirPlay/550.10\r\n" +
            "CSeq: 0\r\n" +
            "DACP-ID: 1A2B3C4D5E6F7890\r\n" +
            "Active-Remote: 42\r\n" +
            "Client-Instance: 1A2B3C4D5E6F7890\r\n" +
            "\r\n",
            transport.WrittenText);
        Assert.DoesNotContain("Content-Length", transport.WrittenText, StringComparison.Ordinal);
    }

    [Fact]
    public void 有body时头序是_UA_ContentType_ContentLength_其余()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "0")]);

        Make(transport).SetParameter("volume", "-15.0");

        Assert.Equal(
            "SET_PARAMETER rtsp://10.0.0.5/123 RTSP/1.0\r\n" +
            "User-Agent: AirPlay/550.10\r\n" +
            "Content-Type: text/parameters\r\n" +
            "Content-Length: 13\r\n" +
            "CSeq: 0\r\n" +
            "DACP-ID: 1A2B3C4D5E6F7890\r\n" +
            "Active-Remote: 42\r\n" +
            "Client-Instance: 1A2B3C4D5E6F7890\r\n" +
            "\r\n" +
            "volume: -15.0",
            transport.WrittenText);
    }

    [Fact]
    public void 音量格式必须带一位小数()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "0")]);
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "1")]);
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "2")]);

        RtspClient rtsp = Make(transport);
        rtsp.SetVolume(-15.0);
        rtsp.SetVolume(-144.0);
        rtsp.SetVolume(-20.7);

        string text = transport.WrittenText;
        Assert.Contains("volume: -15.0", text, StringComparison.Ordinal);
        Assert.Contains("volume: -144.0", text, StringComparison.Ordinal);
        Assert.Contains("volume: -20.7", text, StringComparison.Ordinal);
        Assert.DoesNotContain("volume: -15\r", text, StringComparison.Ordinal);
    }

    [Fact]
    public void CSeq从零递增()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "0")]);
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "1")]);

        RtspClient rtsp = Make(transport);
        rtsp.Record();
        rtsp.Teardown();

        Assert.Contains("CSeq: 0", transport.WrittenText, StringComparison.Ordinal);
        Assert.Contains("CSeq: 1", transport.WrittenText, StringComparison.Ordinal);
        Assert.Equal(2, rtsp.NextCSeq);
    }

    [Fact]
    public void FLUSH的三个头()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "0")]);

        Make(transport).Flush(0x1234, 66150);

        string text = transport.WrittenText;
        Assert.Contains("Range: npt=0-\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Session: 0\r\n", text, StringComparison.Ordinal);
        Assert.Contains("RTP-Info: seq=4660;rtptime=66150\r\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TEARDOWN带Session零()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "0")]);

        Make(transport).Teardown();

        Assert.StartsWith("TEARDOWN rtsp://10.0.0.5/123 RTSP/1.0\r\n", transport.WrittenText, StringComparison.Ordinal);
        Assert.Contains("Session: 0\r\n", transport.WrittenText, StringComparison.Ordinal);
    }

    [Fact]
    public void feedback用裸路径但仍是RTSP协议版本()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "0")]);

        Make(transport).Feedback();

        // 不是 rtsp:// 完整 URI，也不是 HTTP/1.1
        Assert.StartsWith("POST /feedback RTSP/1.0\r\n", transport.WrittenText, StringComparison.Ordinal);
    }

    [Fact]
    public void info用裸路径且非200返回空map不抛()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 500, "Internal Server Error", [new("CSeq", "0")]);

        Dictionary<string, object?> info = Make(transport).Info();

        Assert.Empty(info);
        Assert.StartsWith("GET /info RTSP/1.0\r\n", transport.WrittenText, StringComparison.Ordinal);
    }

    [Fact]
    public void info连流都断了也只是返回空map()
    {
        var transport = new TestTransport(); // 什么都没排，读会抛 EndOfStream
        Assert.Empty(Make(transport).Info());
    }

    [Fact]
    public void SETUP的body是bplist_响应也当bplist解()
    {
        var body = new Dictionary<string, object?> { ["eventPort"] = 5999L };
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "0")], Bplist.Write(body));

        var request = new Dictionary<string, object?> { ["timingPort"] = 51234L, ["timingProtocol"] = "NTP" };
        Dictionary<string, object?> response = Make(transport).Setup(request);

        Assert.Contains("Content-Type: application/x-apple-binary-plist\r\n",
            transport.WrittenText, StringComparison.Ordinal);
        Assert.Equal(5999, response.GetInt32("eventPort"));

        // 写出去的 body 能读回原 dict
        byte[] written = transport.WrittenBytes;
        int headerEnd = FindHeaderEnd(written);
        Dictionary<string, object?> sent = Bplist.Read(written.AsSpan(headerEnd));
        Assert.Equal(51234, sent.GetInt32("timingPort"));
        Assert.Equal("NTP", sent["timingProtocol"]);
    }

    [Fact]
    public void SETUP不带任何XApple头()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "0")], Bplist.Write(new Dictionary<string, object?>()));

        Make(transport).Setup(new Dictionary<string, object?> { ["a"] = 1L });

        Assert.DoesNotContain("X-Apple", transport.WrittenText, StringComparison.Ordinal);
    }

    [Fact]
    public void 非2xx抛RtspException并带上body()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 403, "Forbidden", [new("CSeq", "0")], "denied"u8.ToArray());

        var ex = Assert.Throws<RtspException>(() => Make(transport).Record());
        Assert.Equal(403, ex.StatusCode);
        Assert.Equal("denied", Encoding.ASCII.GetString(ex.ResponseBody));
    }

    [Fact]
    public void 中途收到反向请求会回200OK然后继续等自己的响应()
    {
        var transport = new TestTransport();
        // HomePod 先塞一条自己的请求过来
        var reqHeaders = new HttpHeaders();
        reqHeaders.Add("CSeq", "9");
        reqHeaders.Add("Server", "AirTunes/366.0");
        reqHeaders.Add("Content-Length", "0");
        transport.Enqueue(HttpSerializer.SerializeRequest(
            "POST", "/feedback", "RTSP/1.0", userAgent: null, contentType: null, headers: reqHeaders));
        // 然后才是我们要的响应
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "0")]);

        Make(transport).Record();

        string text = transport.WrittenText;
        Assert.Contains("RTSP/1.0 200 OK\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Audio-Latency: 0\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Content-Length: 0\r\n", text, StringComparison.Ordinal);
        Assert.Contains("CSeq: 9\r\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 会话URI是十进制的session_id()
    {
        var transport = new TestTransport();
        transport.EnqueueResponse("RTSP/1.0", 200, "OK", [new("CSeq", "0")]);

        var rtsp = new RtspClient(transport, "192.168.1.7", sessionId: 0xDEADBEEF, dacpId: "AB", activeRemote: 7);
        Assert.Equal("rtsp://192.168.1.7/3735928559", rtsp.SessionUri);

        rtsp.Record();
        Assert.StartsWith("RECORD rtsp://192.168.1.7/3735928559 RTSP/1.0\r\n",
            transport.WrittenText, StringComparison.Ordinal);
    }

    [Fact]
    public void 默认DACPID是大写hex且不补零()
    {
        var rtsp = new RtspClient(new TestTransport(), "1.2.3.4");

        Assert.Matches("^[0-9A-F]{1,16}$", rtsp.DacpId);
        Assert.DoesNotMatch("^0", rtsp.DacpId); // f"{n:X}" 不会有前导零
    }

    private static int FindHeaderEnd(byte[] message)
    {
        for (int i = 0; i + 3 < message.Length; i++)
            if (message[i] == '\r' && message[i + 1] == '\n' && message[i + 2] == '\r' && message[i + 3] == '\n')
                return i + 4;
        throw new InvalidOperationException("报文里找不到头尾的空行");
    }
}

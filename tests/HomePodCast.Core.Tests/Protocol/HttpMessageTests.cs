using System.Text;
using HomePodCast.Core.Protocol;

namespace HomePodCast.Core.Tests.Protocol;

public class HttpMessageTests
{
    private const string Crlf = "\r\n";

    private static string Serialize(
        string method, string uri, string protocol, string? ua = null, string? ct = null,
        HttpHeaders? headers = null, byte[]? body = null) =>
        Encoding.ASCII.GetString(HttpSerializer.SerializeRequest(method, uri, protocol, ua, ct, headers, body));

    [Fact]
    public void 头序_UA_ContentType_ContentLength_其余()
    {
        var headers = new HttpHeaders();
        headers.Add("CSeq", 0);
        headers.Add("Custom", "v");

        string text = Serialize("SETUP", "rtsp://1.2.3.4/9", "RTSP/1.0",
            ua: "AirPlay/550.10", ct: "application/x-apple-binary-plist", headers: headers, body: [1, 2, 3]);
        string head = text[..(text.IndexOf(Crlf + Crlf, StringComparison.Ordinal) + 4)];

        Assert.Equal(
            "SETUP rtsp://1.2.3.4/9 RTSP/1.0" + Crlf +
            "User-Agent: AirPlay/550.10" + Crlf +
            "Content-Type: application/x-apple-binary-plist" + Crlf +
            "Content-Length: 3" + Crlf +
            "CSeq: 0" + Crlf +
            "Custom: v" + Crlf +
            Crlf,
            head);
        Assert.Equal(head.Length + 3, text.Length);
    }

    [Fact]
    public void 无body时绝不发ContentLength()
    {
        Assert.DoesNotContain("Content-Length",
            Serialize("RECORD", "rtsp://x/1", "RTSP/1.0", ua: "UA"), StringComparison.Ordinal);
        // 零长度 body 与 null 一样对待（Python 那句是 if body:）
        Assert.DoesNotContain("Content-Length",
            Serialize("RECORD", "rtsp://x/1", "RTSP/1.0", ua: "UA", body: []), StringComparison.Ordinal);
    }

    [Fact]
    public void 调用方自带UserAgent时不再补默认的()
    {
        var headers = new HttpHeaders();
        headers.Add("User-Agent", "AirPlay/320.20");

        string text = Serialize("POST", "/pair-setup", "HTTP/1.1", ua: "AirPlay/550.10", headers: headers);

        Assert.Contains("User-Agent: AirPlay/320.20", text, StringComparison.Ordinal);
        Assert.DoesNotContain("AirPlay/550.10", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 两套协议版本各写各的()
    {
        Assert.StartsWith("POST /pair-pin-start HTTP/1.1" + Crlf,
            Serialize("POST", "/pair-pin-start", HttpSerializer.HttpProtocol), StringComparison.Ordinal);
        Assert.StartsWith("GET /info RTSP/1.0" + Crlf,
            Serialize("GET", "/info", HttpSerializer.RtspProtocol), StringComparison.Ordinal);
    }

    [Fact]
    public void 解析响应_头大小写不敏感_按ContentLength读body()
    {
        byte[] wire = Encoding.ASCII.GetBytes(
            "RTSP/1.0 200 OK" + Crlf + "cseq: 3" + Crlf + "CONTENT-LENGTH: 5" + Crlf + Crlf + "hello");

        HttpMessage message = ReadFrom(wire);

        Assert.False(message.IsRequest);
        Assert.True(message.IsSuccess);
        Assert.Equal("RTSP/1.0", message.Protocol);
        Assert.Equal(200, message.StatusCode);
        Assert.Equal("OK", message.ReasonPhrase);
        Assert.Equal("3", message.Headers.Get("CSeq"));
        Assert.Equal("hello", Encoding.ASCII.GetString(message.Body));
    }

    [Fact]
    public void 解析请求_起始行不以协议串打头就是请求()
    {
        byte[] wire = Encoding.ASCII.GetBytes(
            "POST /feedback RTSP/1.0" + Crlf + "CSeq: 9" + Crlf + Crlf);

        HttpMessage message = ReadFrom(wire);

        Assert.True(message.IsRequest);
        Assert.Equal("POST", message.Method);
        Assert.Equal("/feedback", message.Uri);
        Assert.Equal("RTSP/1.0", message.Protocol);
        Assert.Empty(message.Body);
    }

    [Fact]
    public void 带原因短语空格的状态行()
    {
        HttpMessage message = ReadFrom(
            Encoding.ASCII.GetBytes("RTSP/1.0 500 Internal Server Error" + Crlf + Crlf));

        Assert.Equal(500, message.StatusCode);
        Assert.Equal("Internal Server Error", message.ReasonPhrase);
        Assert.False(message.IsSuccess);
    }

    [Fact]
    public void 连续两条报文能各读各的()
    {
        byte[] wire = Encoding.ASCII.GetBytes(
            "RTSP/1.0 200 OK" + Crlf + "CSeq: 0" + Crlf + "Content-Length: 2" + Crlf + Crlf + "ab" +
            "RTSP/1.0 200 OK" + Crlf + "CSeq: 1" + Crlf + Crlf);

        var stream = new MemoryStream(wire);
        byte[] Read(int n)
        {
            byte[] buffer = new byte[n];
            stream.ReadExactly(buffer);
            return buffer;
        }

        HttpMessage first = HttpSerializer.Read(Read);
        HttpMessage second = HttpSerializer.Read(Read);

        Assert.Equal("ab", Encoding.ASCII.GetString(first.Body));
        Assert.Equal("1", second.Headers.Get("CSeq"));
    }

    [Fact]
    public void 响应序列化时状态行协议回显()
    {
        var headers = new HttpHeaders();
        headers.Add("Content-Length", "0");

        Assert.StartsWith("RTSP/1.0 200 OK" + Crlf,
            Encoding.ASCII.GetString(HttpSerializer.SerializeResponse("RTSP/1.0", 200, "OK", headers)),
            StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 200 OK" + Crlf,
            Encoding.ASCII.GetString(HttpSerializer.SerializeResponse("HTTP/1.1", 200, "OK", headers)),
            StringComparison.Ordinal);
    }

    [Fact]
    public void 坏报文明确抛IOException()
    {
        Assert.Throws<IOException>(() => ReadFrom(Encoding.ASCII.GetBytes("garbage" + Crlf + Crlf)));
        Assert.Throws<IOException>(() => ReadFrom(
            Encoding.ASCII.GetBytes("RTSP/1.0 200 OK" + Crlf + "no-colon-here" + Crlf + Crlf)));
    }

    private static HttpMessage ReadFrom(byte[] wire)
    {
        var stream = new MemoryStream(wire);
        return HttpSerializer.Read(n =>
        {
            byte[] buffer = new byte[n];
            stream.ReadExactly(buffer);
            return buffer;
        });
    }
}

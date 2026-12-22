using System.Globalization;
using System.Text;

namespace HomePodCast.Core.Protocol;

/// <summary>
/// 报文的头集合：**保序** + 大小写不敏感查找。
///
/// 顺序不是洁癖：pyatv 的 <c>_format_message</c> 是按固定次序拼字符串的，
/// 我们要和它逐字节一致才敢说"抓包对得上"。
/// </summary>
public sealed class HttpHeaders : IEnumerable<KeyValuePair<string, string>>
{
    private readonly List<KeyValuePair<string, string>> _items = [];

    public int Count => _items.Count;

    public void Add(string name, string value) => _items.Add(new(name, value));

    public void Add(string name, int value) =>
        _items.Add(new(name, value.ToString(CultureInfo.InvariantCulture)));

    public bool Contains(string name) =>
        _items.Exists(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase));

    public string? Get(string name)
    {
        foreach (var kv in _items)
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        return null;
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _items.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>解析出来的一条报文 —— 请求与响应共用一个类型，靠 <see cref="IsRequest"/> 区分。</summary>
public sealed class HttpMessage
{
    /// <summary>请求行的协议串（<c>RTSP/1.0</c> 或 <c>HTTP/1.1</c>）；响应里是状态行的那个。</summary>
    public required string Protocol { get; init; }

    public string? Method { get; init; }

    public string? Uri { get; init; }

    public int StatusCode { get; init; }

    public string ReasonPhrase { get; init; } = "";

    public HttpHeaders Headers { get; init; } = new();

    public byte[] Body { get; init; } = [];

    public bool IsRequest => Method is not null;

    public bool IsSuccess => StatusCode is >= 200 and <= 299;

    /// <summary>body 当 bplist dict 解析；空 body 返回空 dict。</summary>
    public Dictionary<string, object?> BodyAsPlist() =>
        Body.Length == 0 ? [] : Bplist.Read(Body);
}

/// <summary>
/// 报文序列化与解析（修正表 §D3）。
///
/// **头的输出顺序是硬约定**，照抄 pyatv <c>support/http.py:49-77</c> 的 <c>_format_message</c>：
///
/// <code>
/// 请求行
/// User-Agent          ← 仅当调用方没在 headers 里自带 User-Agent
/// Content-Type        ← 仅当传了 contentType
/// Content-Length      ← 仅当 body 非空
/// 其余 headers（按传入顺序）
/// 空行
/// body
/// </code>
///
/// <b>无 body 时一个 Content-Length 都不发</b>（不是发 <c>Content-Length: 0</c>）——
/// Python 那句是 <c>if body:</c>，空 bytes 为假。有些接收端会对多出来的
/// <c>Content-Length: 0</c> 挑刺（必改清单第 7 条）。
///
/// 请求行的协议版本分两套（§A9）：三个 pair-setup 的 POST 走 <c>HTTP/1.1</c>，
/// 其余全部 RTSP 方法（含 <c>GET /info</c> 和 <c>POST /feedback</c>）走 <c>RTSP/1.0</c>。
/// 写反了 HomePod 直接不认。
/// </summary>
public static class HttpSerializer
{
    public const string RtspProtocol = "RTSP/1.0";
    public const string HttpProtocol = "HTTP/1.1";

    private const string Crlf = "\r\n";

    public static byte[] SerializeRequest(
        string method, string uri, string protocol,
        string? userAgent = null, string? contentType = null,
        HttpHeaders? headers = null, byte[]? body = null)
    {
        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(uri).Append(' ').Append(protocol);

        if (userAgent is not null && (headers is null || !headers.Contains("User-Agent")))
            sb.Append(Crlf).Append("User-Agent: ").Append(userAgent);

        if (contentType is not null)
            sb.Append(Crlf).Append("Content-Type: ").Append(contentType);

        if (body is { Length: > 0 })
            sb.Append(Crlf).Append("Content-Length: ")
              .Append(body.Length.ToString(CultureInfo.InvariantCulture));

        if (headers is not null)
            foreach (var (name, value) in headers)
                sb.Append(Crlf).Append(name).Append(": ").Append(value);

        sb.Append(Crlf).Append(Crlf);

        byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
        if (body is not { Length: > 0 }) return head;

        byte[] message = new byte[head.Length + body.Length];
        head.CopyTo(message, 0);
        body.CopyTo(message, head.Length);
        return message;
    }

    /// <summary>
    /// 序列化一条响应（事件通道要回 200 OK）。
    /// <paramref name="protocol"/> 必须**回显请求里的那个**（§D11）。
    /// </summary>
    public static byte[] SerializeResponse(
        string protocol, int statusCode, string reasonPhrase, HttpHeaders headers, byte[]? body = null)
    {
        var sb = new StringBuilder();
        sb.Append(protocol).Append(' ')
          .Append(statusCode.ToString(CultureInfo.InvariantCulture)).Append(' ')
          .Append(reasonPhrase);

        foreach (var (name, value) in headers)
            sb.Append(Crlf).Append(name).Append(": ").Append(value);

        sb.Append(Crlf).Append(Crlf);

        byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
        if (body is not { Length: > 0 }) return head;

        byte[] message = new byte[head.Length + body.Length];
        head.CopyTo(message, 0);
        body.CopyTo(message, head.Length);
        return message;
    }

    /// <summary>
    /// 从字节流里读一条完整报文。<paramref name="readExactly"/> 每次必须返回恰好 n 字节，
    /// 不够就抛（<see cref="HapSession.ReadExactly"/> 与明文流都满足这个约定）。
    ///
    /// 逐字节读行看着傻，但底下是环形缓冲，实际开销可以忽略；换成"先猜一大块再回退"
    /// 反而会把 HAP 帧的边界搞乱。
    /// </summary>
    public static HttpMessage Read(Func<int, byte[]> readExactly)
    {
        string startLine = ReadLine(readExactly);
        if (startLine.Length == 0)
            throw new IOException(Msg.T("报文起始行为空", "The message start line is empty"));

        var headers = new HttpHeaders();
        while (true)
        {
            string line = ReadLine(readExactly);
            if (line.Length == 0) break;

            int colon = line.IndexOf(':');
            if (colon < 0) throw new IOException(Msg.T($"报文头没有冒号：\"{line}\"", $"A header has no colon: \"{line}\""));
            headers.Add(line[..colon].Trim(), line[(colon + 1)..].Trim());
        }

        int contentLength = 0;
        string? lengthHeader = headers.Get("Content-Length");
        if (lengthHeader is not null &&
            !int.TryParse(lengthHeader, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength))
        {
            throw new IOException(Msg.T($"Content-Length 不是整数：\"{lengthHeader}\"", $"Content-Length is not an integer: \"{lengthHeader}\""));
        }

        byte[] body = contentLength > 0 ? readExactly(contentLength) : [];

        // 起始行以协议串打头 ⇒ 是响应；否则是请求（HomePod 会在控制通道上反向发请求）
        string[] parts = startLine.Split(' ', 3);
        if (parts.Length < 2) throw new IOException(Msg.T($"报文起始行无法解析：\"{startLine}\"", $"The message start line cannot be parsed: \"{startLine}\""));

        if (parts[0].StartsWith("RTSP/", StringComparison.Ordinal) ||
            parts[0].StartsWith("HTTP/", StringComparison.Ordinal))
        {
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
                throw new IOException(Msg.T($"状态码不是整数：\"{startLine}\"", $"The status code is not an integer: \"{startLine}\""));

            return new HttpMessage
            {
                Protocol = parts[0],
                StatusCode = code,
                ReasonPhrase = parts.Length > 2 ? parts[2] : "",
                Headers = headers,
                Body = body,
            };
        }

        if (parts.Length < 3) throw new IOException(Msg.T($"请求行缺少协议版本：\"{startLine}\"", $"The request line lacks the protocol version: \"{startLine}\""));
        return new HttpMessage
        {
            Protocol = parts[2],
            Method = parts[0],
            Uri = parts[1],
            Headers = headers,
            Body = body,
        };
    }

    /// <summary>读到 CRLF 为止，返回不含行尾的内容。单个 LF 也当行尾（宽容一点）。</summary>
    private static string ReadLine(Func<int, byte[]> readExactly)
    {
        var line = new List<byte>(96);
        while (true)
        {
            byte b = readExactly(1)[0];
            if (b == (byte)'\n')
            {
                if (line.Count > 0 && line[^1] == (byte)'\r') line.RemoveAt(line.Count - 1);
                return Encoding.ASCII.GetString(line.ToArray());
            }
            line.Add(b);
            if (line.Count > 8192) throw new IOException(Msg.T("报文行超过 8192 字节，多半是解码错位", "A message line is longer than 8192 bytes, probably misaligned decoding"));
        }
    }
}

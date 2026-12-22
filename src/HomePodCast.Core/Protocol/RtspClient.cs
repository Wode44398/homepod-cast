using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HomePodCast.Core.Protocol;

/// <summary>非 2xx 的 RTSP 响应。</summary>
public sealed class RtspException(int statusCode, byte[] body, string message) : IOException(message)
{
    public int StatusCode { get; } = statusCode;
    public byte[] ResponseBody { get; } = body;
}

/// <summary>
/// RAOP 用的最小 RTSP 客户端（修正表 §D）。
///
/// 三处硬约定，抄错了不会立刻报错但一定连不通：
/// <list type="number">
/// <item><b>请求行的协议版本</b>：这里全部是 <c>RTSP/1.0</c>；只有三个 pair-setup 的 POST
///   走 <c>HTTP/1.1</c>（那三个在 <see cref="TransientPairing"/> 里，不走本类）。§A9</item>
/// <item><b>URI</b> = <c>rtsp://&lt;本机IP&gt;/&lt;session_id&gt;</c>，session_id 是随机 u32 的
///   **十进制**打印，不是 hex。§D1。<c>/info</c> 与 <c>/feedback</c> 例外，用裸路径。</item>
/// <item><b>DACP-ID</b> = <c>randrange(2**64)</c> 的**大写 hex 且不补零** —— 可能短于 16 字符。
///   补零成 16 位不会报错，但就和 pyatv 的抓包对不上了。§D2</item>
/// </list>
///
/// 响应按 CSeq 匹配，总超时 4 秒。HomePod 可能在同一条 TCP 上**反向发请求**过来，
/// 遇到就按事件通道的规矩回一个 200 OK 再继续等自己的响应（否则它会一直等我们）。
/// </summary>
public sealed class RtspClient
{
    public const string UserAgent = "AirPlay/550.10";
    public const int DefaultTimeoutMs = 4000;

    public const string BplistContentType = "application/x-apple-binary-plist";
    public const string ParametersContentType = "text/parameters";
    public const string OctetStreamContentType = "application/octet-stream";

    private readonly string _localIp;
    private readonly Action<string>? _log;

    /// <summary>
    /// 一次 <see cref="Exchange"/> 是"发请求 + 读响应"的不可分割对，必须串行化：
    /// feedback 线程每 2 秒发一次，UI 线程随时可能改音量，两者撞在一起会各自读走对方的响应
    /// （CSeq 也会错位）。HapSession 只保证单帧完整，管不了这一层。
    /// </summary>
    private readonly Lock _exchangeLock = new();

    private IByteTransport _transport;
    private int _cseq;

    public RtspClient(
        IByteTransport transport,
        string localIp,
        uint? sessionId = null,
        string? dacpId = null,
        uint? activeRemote = null,
        int timeoutMs = DefaultTimeoutMs,
        Action<string>? log = null)
    {
        _transport = transport;
        _localIp = localIp;
        SessionId = sessionId ?? RandomUInt32();
        // f"{randrange(2**64):X}" —— 大写、不补零
        DacpId = dacpId ?? RandomUInt64().ToString("X", CultureInfo.InvariantCulture);
        ActiveRemote = activeRemote ?? RandomUInt32();
        TimeoutMs = timeoutMs;
        _log = log;
    }

    /// <summary>随机 u32。既是 RTSP URI 里的 session_id，也是音频包的 ssrc 和 streamConnectionID。</summary>
    public uint SessionId { get; }

    public string DacpId { get; }

    public uint ActiveRemote { get; }

    /// <summary>
    /// 等一条响应的上限，默认 4 秒（§D2）。本类不碰 socket，
    /// 真正的读超时要由持有 socket 的一方设到 <c>NetworkStream.ReadTimeout</c> 上。
    /// </summary>
    public int TimeoutMs { get; set; }

    /// <summary>下一次请求要用的 CSeq。</summary>
    public int NextCSeq => _cseq;

    public string SessionUri => $"rtsp://{_localIp}/{SessionId.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>配对完成后切到 HAP 封帧（§A8）。此后同一条 TCP 上的每个字节都过封帧层。</summary>
    public void UseTransport(IByteTransport transport) => _transport = transport;

    /// <summary>
    /// 发一条请求并等它的响应。
    /// </summary>
    /// <param name="allowError">true 时非 2xx 也照常返回（<c>GET /info</c> 用）。</param>
    public HttpMessage Exchange(
        string method,
        string? uri = null,
        HttpHeaders? extraHeaders = null,
        string? contentType = null,
        byte[]? body = null,
        bool allowError = false)
    {
        lock (_exchangeLock)
        {
            int cseq = _cseq++;

            var headers = new HttpHeaders();
            headers.Add("CSeq", cseq);
            headers.Add("DACP-ID", DacpId);
            headers.Add("Active-Remote", ActiveRemote.ToString(CultureInfo.InvariantCulture));
            headers.Add("Client-Instance", DacpId);
            if (extraHeaders is not null)
                foreach (var (name, value) in extraHeaders)
                    headers.Add(name, value);

            byte[] request = HttpSerializer.SerializeRequest(
                method, uri ?? SessionUri, HttpSerializer.RtspProtocol,
                UserAgent, contentType, headers, body);

            _transport.Write(request);

            HttpMessage response = ReadResponseFor(cseq, method);

            if (!allowError && !response.IsSuccess)
                throw new RtspException(response.StatusCode, response.Body,
                    Msg.T($"{method} 失败：{response.StatusCode} {response.ReasonPhrase}", $"{method} failed: {response.StatusCode} {response.ReasonPhrase}"));

            return response;
        }
    }

    /// <summary>
    /// 读到 CSeq 匹配的那条响应为止。中途收到的**请求**回 200 OK，
    /// 收到 CSeq 对不上的响应记一条日志后丢弃。
    ///
    /// 真正掐"对端一声不吭"的是**底层流的读超时**（<c>NetworkStream.ReadTimeout</c>，
    /// 由 <see cref="RaopSession"/> 按 <see cref="TimeoutMs"/> 设好）；这里的 deadline
    /// 只兜住"对端一直发无关报文把我们拖住"的情况。
    /// </summary>
    private HttpMessage ReadResponseFor(int cseq, string method)
    {
        long deadline = Stopwatch.GetTimestamp() + (long)(TimeoutMs / 1000.0 * Stopwatch.Frequency);

        while (true)
        {
            HttpMessage message = HttpSerializer.Read(_transport.ReadExactly);

            if (message.IsRequest)
            {
                // HomePod 在控制通道上反向发的请求：和事件通道一样回个 200 OK
                _transport.Write(EventChannel.BuildAcknowledgement(message));
                _log?.Invoke(Msg.T($"RTSP 通道收到反向请求 {message.Method} {message.Uri}，已回 200 OK", $"The RTSP channel received a reverse request {message.Method} {message.Uri}, answered 200 OK"));
            }
            else
            {
                string? seq = message.Headers.Get("CSeq");
                if (seq is null ||
                    !int.TryParse(seq, NumberStyles.Integer, CultureInfo.InvariantCulture, out int got) ||
                    got == cseq)
                {
                    return message;
                }
                _log?.Invoke(Msg.T($"丢弃 CSeq 不匹配的响应：期望 {cseq}，收到 {got}", $"Dropped a response with the wrong CSeq: expected {cseq}, got {got}"));
            }

            if (Stopwatch.GetTimestamp() > deadline)
                throw new TimeoutException(Msg.T($"{method} 等响应超过 {TimeoutMs} ms（CSeq {cseq}）", $"{method} got no response within {TimeoutMs} ms (CSeq {cseq})"));
        }
    }

    // ---------------------------------------------------------------- 便捷方法

    /// <summary>
    /// <c>GET /info RTSP/1.0</c>，明文阶段就发（配对之前，§D10）。
    /// 允许非 200；任何失败都返回空 dict，绝不抛 —— 它只是拿来读 <c>initialVolume</c> 的。
    /// </summary>
    public Dictionary<string, object?> Info()
    {
        try
        {
            HttpMessage response = Exchange("GET", "/info", allowError: true);
            return response.IsSuccess ? response.BodyAsPlist() : [];
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or BplistException)
        {
            _log?.Invoke(Msg.T($"GET /info 失败（忽略）：{ex.Message}", $"GET /info failed (ignored): {ex.Message}"));
            return [];
        }
    }

    /// <summary>SETUP，body 是 bplist dict，响应也是。SETUP 请求**不带** X-Apple-* 头（§D5）。</summary>
    public Dictionary<string, object?> Setup(IReadOnlyDictionary<string, object?> body)
    {
        HttpMessage response = Exchange(
            "SETUP", contentType: BplistContentType, body: Bplist.Write(body));
        return response.BodyAsPlist();
    }

    /// <summary>
    /// RECORD：只带 4 个通用头，无 body（§D7）。
    /// 返回响应是为了读设备自报的 <c>Audio-Latency</c> 头（真机常数 2554）——
    /// pyatv 完全忽略它，但它是我们能拿到的少数几个设备侧延迟数字之一。
    /// </summary>
    public HttpMessage Record() => Exchange("RECORD");

    /// <summary>
    /// FLUSH。三个头照抄 pyatv（§D6）：
    /// <c>Range: npt=0-</c> / <c>Session: 0</c> / <c>RTP-Info: seq=…;rtptime=…</c>。
    /// <c>Session: 0</c> 是死值 —— AirPlay 2 路径下 pyatv 从不给 <c>rtsp_session</c> 赋值。
    /// </summary>
    public void Flush(int seq, long rtptime)
    {
        var headers = new HttpHeaders();
        headers.Add("Range", "npt=0-");
        headers.Add("Session", "0");
        headers.Add("RTP-Info",
            $"seq={seq.ToString(CultureInfo.InvariantCulture)};rtptime={rtptime.ToString(CultureInfo.InvariantCulture)}");
        Exchange("FLUSH", extraHeaders: headers);
    }

    /// <summary>SET_PARAMETER，body 是 <c>"&lt;名&gt;: &lt;值&gt;"</c>，冒号后一个空格、末尾无 CRLF（§H2）。</summary>
    public void SetParameter(string name, string value) =>
        Exchange("SET_PARAMETER",
            contentType: ParametersContentType,
            body: Encoding.UTF8.GetBytes($"{name}: {value}"));

    /// <summary>
    /// 音量。值是 dBFS，且必须带一位小数（<c>-15.0</c> 而不是 <c>-15</c>）——
    /// 用 <c>ToString("0.0###")</c> 而不是插值，插值在某些区域设置下会出小数点变逗号。
    /// </summary>
    public void SetVolume(double dbfs) =>
        SetParameter("volume", dbfs.ToString("0.0###", CultureInfo.InvariantCulture));

    /// <summary>
    /// <c>POST /feedback RTSP/1.0</c>，每 2 秒一次，失败忽略（§D9）。
    /// 注意 URI 是裸路径 <c>/feedback</c>，不是完整的 <c>rtsp://</c>，协议版本也仍是 RTSP/1.0。
    ///
    /// 响应带一个 <c>{"streams": []}</c> 的 bplist body，**正常推流时这个数组也一直是空的**
    /// （真机已验）。<c>/info</c> 里的 <c>keepAliveSendStatsAsBody: true</c> 会让人误以为
    /// 这里有播放统计 —— 没有，别拿它当"音频在不在播"的判据。
    /// </summary>
    public void Feedback() => Exchange("POST", "/feedback");

    /// <summary>TEARDOWN，带 <c>Session: 0</c>（§D8）。</summary>
    public void Teardown()
    {
        var headers = new HttpHeaders();
        headers.Add("Session", "0");
        Exchange("TEARDOWN", extraHeaders: headers);
    }

    private static uint RandomUInt32()
    {
        Span<byte> buffer = stackalloc byte[4];
        RandomNumberGenerator.Fill(buffer);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buffer);
    }

    private static ulong RandomUInt64()
    {
        Span<byte> buffer = stackalloc byte[8];
        RandomNumberGenerator.Fill(buffer);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(buffer);
    }
}

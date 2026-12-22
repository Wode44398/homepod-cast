using System.Net.Sockets;
using HomePodCast.Core.Crypto;

namespace HomePodCast.Core.Protocol;

/// <summary>设备从事件通道推过来的一条请求。</summary>
public sealed class DeviceEventArgs(HttpMessage request, Dictionary<string, object?>? body) : EventArgs
{
    public HttpMessage Request { get; } = request;

    /// <summary>body 能当 bplist 解出来就在这里，否则 null。</summary>
    public Dictionary<string, object?>? Body { get; } = body;

    /// <summary>
    /// <c>updateInfo</c> 推送里的 <c>value</c> —— 内容与 <c>GET /info</c> 几乎一致。
    /// 别人改了音量、设备被别人占用，都从这里读（真机上一次会话通常收到 2 条）。
    /// </summary>
    public Dictionary<string, object?>? UpdatedInfo =>
        Body is not null
        && Body.TryGetValue("type", out object? type) && (type as string) == "updateInfo"
        && Body.TryGetValue("value", out object? value)
            ? value as Dictionary<string, object?>
            : null;
}

/// <summary>
/// 事件通道（修正表 §A3/§D11/§D12）：SETUP #1 的响应给一个 <c>eventPort</c>，
/// 我们主动连过去开第二条 TCP，用 Events 密钥做 HAP 封帧。
/// 收到任何请求只回 200 OK，别的什么都不做。
///
/// <b>这条通道是"连上 30 秒被掐"的真凶</b>（probe-realdevice §5.1，真机 A/B）：
/// 有活着的读线程并回 200 OK → 推流 50 秒无事；完全不应答 → 设备在 <b>30.1 秒</b>后
/// 同时关掉事件通道和 RTSP 连接。旧项目把这个现象归因到 <c>shk</c>、老规格归因到多发的
/// <c>Content-Length</c>，**两个都错** —— <c>Content-Length: 0</c> 加不加真机都接受。
/// 强制的只有一件事：**必须有人在读，并且收到请求就回**。
///
/// <b>读写方向是故意反的</b>（§A3）：这是我们"反向"连出去的连接，所以
/// <code>
/// 发送用 Events-Read-Encryption-Key
/// 接收用 Events-Write-Encryption-Key
/// </code>
/// 与控制通道（发送用 Control-Write）正好相反。移植时不要"顺手改正"。
///
/// 连接失败重试 5 次、间隔 1 秒（receiver 是懒启动的，第一次多半连不上，§D12）。
/// </summary>
public sealed class EventChannel : IDisposable
{
    public const int MaxAttempts = 5;
    public const int DefaultRetryDelayMs = 1000;

    private readonly Func<Stream> _connector;
    private readonly byte[] _outKey;
    private readonly byte[] _inKey;
    private readonly int _retryDelayMs;
    private readonly int _maxAttempts;
    private readonly Action<string>? _log;

    private Stream? _stream;
    private HapSession? _session;
    private Thread? _reader;
    private volatile bool _running;
    private bool _disposed;

    public EventChannel(
        string host, int port, byte[] hkdfIkm,
        int retryDelayMs = DefaultRetryDelayMs, int maxAttempts = MaxAttempts, Action<string>? log = null)
        : this(() => Connect(host, port), hkdfIkm, retryDelayMs, maxAttempts, log)
    {
    }

    /// <summary>测试用：注入一个"建连接"的委托，返回的 Stream 由本类负责关闭。</summary>
    internal EventChannel(
        Func<Stream> connector, byte[] hkdfIkm,
        int retryDelayMs = DefaultRetryDelayMs, int maxAttempts = MaxAttempts, Action<string>? log = null)
    {
        _connector = connector;
        _retryDelayMs = retryDelayMs;
        _maxAttempts = maxAttempts;
        _log = log;

        // ★ 方向与控制通道相反，见类注释
        _outKey = HkdfSha512.Derive(hkdfIkm, HkdfSha512.EventsSalt, HkdfSha512.EventsReadInfo);
        _inKey = HkdfSha512.Derive(hkdfIkm, HkdfSha512.EventsSalt, HkdfSha512.EventsWriteInfo);
    }

    /// <summary>实际尝试过的连接次数（单测断言用）。</summary>
    public int Attempts { get; private set; }

    /// <summary>
    /// 设备推来一条请求。真机上只见过 <c>POST /command RTSP/1.0</c> + <c>updateInfo</c>
    /// （RECORD 后一条、改音量后一条）——**这是拿到设备状态变化的唯一推送通道**。
    /// 处理器在读线程上同步执行，别在里面干重活。
    /// </summary>
    public event EventHandler<DeviceEventArgs>? RequestReceived;

    /// <summary>建连接并起读线程。5 次都失败抛 <see cref="IOException"/>。</summary>
    public void Connect()
    {
        Exception? last = null;

        for (Attempts = 1; Attempts <= _maxAttempts; Attempts++)
        {
            try
            {
                _stream = _connector();
                break;
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                last = ex;
                _log?.Invoke(Msg.T($"事件通道第 {Attempts}/{_maxAttempts} 次连接失败：{ex.Message}", $"Event channel connection attempt {Attempts}/{_maxAttempts} failed: {ex.Message}"));
                if (Attempts < _maxAttempts) Thread.Sleep(_retryDelayMs);
            }
        }

        if (_stream is null)
        {
            Attempts = _maxAttempts;
            throw new IOException(Msg.T($"事件通道连了 {_maxAttempts} 次都没连上", $"The event channel could not connect after {_maxAttempts} attempts"), last);
        }

        _session = new HapSession(_stream, _stream, _outKey, _inKey);
        _running = true;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "raop-events" };
        _reader.Start();
    }

    /// <summary>
    /// 读循环：收到什么都只回 200 OK。任何异常（EOF / 连接关闭 / 封帧错）直接退出，不重连 ——
    /// 事件通道断了说明整个会话已经没了，重连没有意义，由上层重建会话。
    /// </summary>
    private void ReadLoop()
    {
        HapSession session = _session!;
        try
        {
            while (_running)
            {
                HttpMessage request = HttpSerializer.Read(session.ReadExactly);
                if (!request.IsRequest)
                {
                    _log?.Invoke(Msg.T($"事件通道收到的不是请求（状态 {request.StatusCode}），忽略", $"The event channel received something other than a request (status {request.StatusCode}), ignored"));
                    continue;
                }

                // 先回 200 再处理 —— 应答晚了就是 30 秒被掐，别让事件处理器拖住它
                session.Write(BuildAcknowledgement(request));
                Publish(request);
            }
        }
        catch (Exception ex)
        {
            if (!_running) return; // 我们自己在关，不算事
            _log?.Invoke(Msg.T($"事件通道读循环结束：{ex.Message}", $"Event channel read loop ended: {ex.Message}"));

            // 对端把事件通道关了 = 这个会话在设备那边已经没了（被别的发送端顶掉、设备重启、网络断）。
            // 以前这里只记一行日志，上层要再等 feedback 连续失败 3 次（约 6 秒）才知道，
            // 而如果 RTSP 那条 TCP 碰巧还活着，就永远不知道 —— 界面一直亮着"推流中"。
            try { Closed?.Invoke(this, ex.Message); }
            catch (Exception handlerEx) { _log?.Invoke(Msg.T($"事件通道关闭回调抛异常（已吞掉）：{handlerEx.Message}", $"The event channel close handler threw (ignored): {handlerEx.Message}")); }
        }
    }

    /// <summary>
    /// 对端关掉了事件通道（不是我们自己 Dispose 的）。参数是原因描述。在读线程上触发，别在里面干重活，
    /// 更不要在里面 Dispose 本对象（会 Join 自己）。
    /// </summary>
    public event Action<EventChannel, string>? Closed;

    private void Publish(HttpMessage request)
    {
        if (RequestReceived is null) return;

        Dictionary<string, object?>? body = null;
        try
        {
            if (request.Body.Length > 0) body = Bplist.Read(request.Body);
        }
        catch (Exception ex) when (ex is BplistException or FormatException)
        {
            _log?.Invoke(Msg.T($"事件通道推送的 body 不是 bplist，跳过解析：{ex.Message}", $"The event channel body is not a bplist, skipped: {ex.Message}"));
        }

        try { RequestReceived.Invoke(this, new DeviceEventArgs(request, body)); }
        catch (Exception ex) { _log?.Invoke(Msg.T($"事件处理器抛异常（已吞掉，不影响会话）：{ex.Message}", $"An event handler threw (ignored, the session continues): {ex.Message}")); }
    }

    /// <summary>
    /// 事件通道（以及 RTSP 通道上收到反向请求时）统一的 200 OK 应答（§D11）。
    ///
    /// <code>
    /// &lt;回显请求的协议版本&gt; 200 OK
    /// Content-Length: 0        ← pyatv 有这个头，老规格漏了
    /// Audio-Latency: 0
    /// [Server: 回显]            ← 请求里有才回
    /// [CSeq: 回显]              ← 请求里有才回
    /// </code>
    ///
    /// 状态行的协议版本**回显请求的**（HomePod 发的是 <c>RTSP/1.0</c>），
    /// 不要写死成 HTTP/1.1。
    /// </summary>
    internal static byte[] BuildAcknowledgement(HttpMessage request)
    {
        var headers = new HttpHeaders();
        headers.Add("Content-Length", "0");
        headers.Add("Audio-Latency", "0");

        string? server = request.Headers.Get("Server");
        if (server is not null) headers.Add("Server", server);

        string? cseq = request.Headers.Get("CSeq");
        if (cseq is not null) headers.Add("CSeq", cseq);

        return HttpSerializer.SerializeResponse(request.Protocol, 200, "OK", headers);
    }

    private static Stream Connect(string host, int port)
    {
        var client = new TcpClient();
        client.Connect(host, port);
        // GetStream() 拿到的 NetworkStream 拥有 socket，Dispose 它就会关连接
        return client.GetStream();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;

        try { _stream?.Dispose(); } catch (Exception ex) { _log?.Invoke(Msg.T($"关事件通道 socket：{ex.Message}", $"Closing the event channel socket: {ex.Message}")); }

        // 读线程阻塞在 Read 上，关流会让它抛异常退出
        _reader?.Join(2000);
        _session?.Dispose();
    }
}

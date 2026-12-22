using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HomePodCast.Core.Discovery;

/// <summary>浏览器可调参数。</summary>
public sealed record MdnsBrowserOptions
{
    /// <summary>第一次重发查询前等多久。RFC 6762 §5.2 的起点就是 1 秒。</summary>
    public TimeSpan InitialQueryInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 退避上限。RFC 允许一路翻倍到 60 分钟，但那是给「常驻缓存」用的；
    /// 我们这是个投放选择器，用户开着窗口时希望几秒内能看到新插电的音箱，
    /// 所以封在几秒的量级：1s → 2s → 4s → 8s 之后就恒定 8s。
    /// </summary>
    public TimeSpan MaxQueryInterval { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>TTL 过期扫描周期。</summary>
    public TimeSpan ExpirySweepInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 第一次查询是否置 QU（请求单播应答）位。RFC 6762 §5.4 只允许第一次这么干，
    /// 好处是刚启动时能立刻收到应答而不必等对方的组播窗口。
    /// </summary>
    public bool UnicastFirstQuery { get; init; } = true;

    /// <summary>诊断日志回调（可为 null）。绑不上某块网卡之类的软失败都从这里出来。</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>
/// 自写的 mDNS 浏览器，持续浏览 <c>_raop._tcp.local</c> 与 <c>_airplay._tcp.local</c>。
///
/// <para><b>为什么每块网卡一个 socket。</b>
/// 组播是不路由的，只走「发出去的那一块网卡」。这台开发机除了以太网 192.168.1.110
/// 还有一块 WSL 虚拟网卡 172.19.64.1，而 Windows 选默认组播出口靠的是路由表跃点数——
/// 虚拟网卡经常赢。只用一个默认 socket 的表现是「代码没报任何错，就是一台设备都扫不到」。
/// 所以这里枚举所有 up 且有 IPv4 的非回环网卡，每个地址各开一个 socket，
/// 各自 <c>AddMembership</c> + <c>MulticastInterface</c>，查询往每一块上都发一遍。</para>
///
/// <para>收到的报文交给 <see cref="MdnsServiceCache"/> 攒记录、装配设备、算 TTL。</para>
/// </summary>
public sealed class MdnsBrowser : IAirplayDiscovery, IDisposable
{
    /// <summary>IPv4 mDNS 组播地址（RFC 6762 §3）。</summary>
    public static readonly IPAddress MulticastAddress = IPAddress.Parse("224.0.0.251");

    /// <summary>mDNS 端口。</summary>
    public const int MulticastPort = 5353;

    /// <summary>
    /// 收包缓冲。以太网 MTU 下 mDNS 包不会超过 1500，但 RFC 6762 §17 允许到 9000
    /// （IP 分片重组后），HomePod 的应答又长，一次开够免得被截断。
    /// </summary>
    private const int ReceiveBufferSize = 9000;

    /// <summary>Windows 专有 ioctl：关掉「UDP 收到 ICMP 端口不可达就让下一次收包报错」的行为。</summary>
    private const int SioUdpConnReset = -1744830452;

    private static readonly DnsName[] ServiceTypes =
    [
        MdnsServiceCache.RaopServiceType,
        MdnsServiceCache.AirplayServiceType,
    ];

    private readonly MdnsBrowserOptions _options;
    private readonly MdnsServiceCache _cache = new();
    private readonly object _gate = new();
    private readonly IPEndPoint _multicastEndPoint = new(MulticastAddress, MulticastPort);

    private List<Socket> _sockets = [];
    private List<Task> _tasks = [];
    private CancellationTokenSource? _cts;

    public MdnsBrowser(MdnsBrowserOptions? options = null) => _options = options ?? new MdnsBrowserOptions();

    public event EventHandler<AirplayDeviceEventArgs>? DeviceFound;

    public event EventHandler<AirplayDeviceEventArgs>? DeviceUpdated;

    public event EventHandler<AirplayDeviceEventArgs>? DeviceLost;

    public bool IsRunning
    {
        get { lock (_gate) return _cts is not null; }
    }

    public IReadOnlyList<AirplayDevice> Devices
    {
        get { lock (_gate) return _cache.Devices; }
    }

    /// <summary>实际成功绑上的本机地址，诊断面板可显示（用来确认没漏掉哪块网卡）。</summary>
    public IReadOnlyList<IPAddress> BoundAddresses
    {
        get
        {
            lock (_gate)
            {
                return _sockets
                    .Select(s => (s.LocalEndPoint as IPEndPoint)?.Address ?? IPAddress.None)
                    .ToArray();
            }
        }
    }

    public void Start()
    {
        StopAsync().GetAwaiter().GetResult();

        var cts = new CancellationTokenSource();
        var sockets = new List<Socket>();
        foreach (IPAddress local in EnumerateLocalIPv4Addresses())
        {
            Socket? socket = TryCreateSocket(local);
            if (socket is not null) sockets.Add(socket);
        }

        if (sockets.Count == 0)
        {
            cts.Dispose();
            throw new InvalidOperationException(
                Msg.T("没有任何一块网卡能绑上 mDNS 组播（UDP 5353）。检查网卡是否都断开，", "No network adapter could join mDNS multicast (UDP 5353). Check whether all adapters are disconnected, ")
                + Msg.T("以及是否被防火墙/其他 Bonjour 服务独占。", "or whether a firewall or another Bonjour service has exclusive use of the port."));
        }

        MdnsCacheChanges cleared;
        lock (_gate)
        {
            cleared = _cache.Clear();
            _cts = cts;
            _sockets = sockets;
            _tasks = [];
            foreach (Socket socket in sockets)
                _tasks.Add(Task.Run(() => ReceiveLoopAsync(socket, cts.Token), CancellationToken.None));
            _tasks.Add(Task.Run(() => QueryLoopAsync(cts.Token), CancellationToken.None));
            _tasks.Add(Task.Run(() => ExpiryLoopAsync(cts.Token), CancellationToken.None));
        }
        Raise(cleared);
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        List<Socket> sockets;
        List<Task> tasks;
        lock (_gate)
        {
            cts = _cts;
            sockets = _sockets;
            tasks = _tasks;
            _cts = null;
            _sockets = [];
            _tasks = [];
        }
        if (cts is null) return;

        await cts.CancelAsync().ConfigureAwait(false);
        foreach (Socket socket in sockets)
        {
            try { socket.Dispose(); }
            catch (Exception ex) { _options.Log?.Invoke(Msg.T($"关闭 socket 失败：{ex.Message}", $"Closing a socket failed: {ex.Message}")); }
        }
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* 正常收尾 */ }
        catch (Exception ex) { _options.Log?.Invoke(Msg.T($"后台任务收尾异常：{ex.Message}", $"Background task ended with an error: {ex.Message}")); }
        cts.Dispose();
    }

    public async Task<IReadOnlyList<AirplayDevice>> BrowseOnceAsync(
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        bool startedHere = false;
        if (!IsRunning)
        {
            Start();
            startedHere = true;
        }

        try
        {
            // RFC 6762 §5.2 的首轮节奏：立刻一次，250ms 后一次，再 500ms 后一次；
            // 单个 UDP 包丢了也还有两次机会。之后就纯等应答。
            var burst = new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500) };
            TimeSpan spent = TimeSpan.Zero;
            for (int i = 0; i < burst.Length; i++)
            {
                if (burst[i] > TimeSpan.Zero)
                {
                    await Task.Delay(burst[i], cancellationToken).ConfigureAwait(false);
                    spent += burst[i];
                }
                await SendQueryAsync(unicastResponse: i == 0 && _options.UnicastFirstQuery, cancellationToken)
                    .ConfigureAwait(false);
            }

            TimeSpan remaining = timeout - spent;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);

            return Devices;
        }
        finally
        {
            if (startedHere) await StopAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    // ------------------------------------------------------------------ 网卡枚举

    /// <summary>
    /// 枚举所有可用于组播的本机 IPv4 地址。跳过 down、回环、不支持组播的网卡；
    /// 一块网卡上有多个 IPv4 就每个都算一份（各开一个 socket）。
    /// </summary>
    public static IReadOnlyList<IPAddress> EnumerateLocalIPv4Addresses()
    {
        var result = new List<IPAddress>();
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            if (!nic.SupportsMulticast) continue;

            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }

            foreach (UnicastIPAddressInformation info in props.UnicastAddresses)
            {
                if (info.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(info.Address)) continue;
                if (!result.Contains(info.Address)) result.Add(info.Address);
            }
        }
        return result;
    }

    private Socket? TryCreateSocket(IPAddress local)
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

            // 5353 上很可能已经蹲着一个 Bonjour（iTunes/Adobe 装的 mDNSResponder）。
            // 不设 ReuseAddress 就直接 AddressAlreadyInUse。
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            try { socket.ExclusiveAddressUse = false; }
            catch (SocketException) { /* 某些平台上与 ReuseAddress 互斥，忽略 */ }

            try { socket.IOControl((IOControlCode)SioUdpConnReset, [0, 0, 0, 0], null); }
            catch (Exception) { /* 非 Windows 平台没有这个 ioctl */ }

            // 绑到具体网卡地址（而不是 Any）：这样发出去的源地址是确定的，
            // 收到的也只有这块网卡上的组播，不必在应用层去重。
            socket.Bind(new IPEndPoint(local, MulticastPort));

            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                new MulticastOption(MulticastAddress, local));
            // MulticastInterface 决定发出去走哪块网卡。少了这一句，即使 socket 绑在
            // 192.168.1.110 上，Windows 也可能按路由表把组播从 WSL 网卡发出去。
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                local.GetAddressBytes());
            // TTL 必须是 255：mDNS 用它做「同链路」校验（RFC 6762 §11），给小了会被丢弃。
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);

            return socket;
        }
        catch (Exception ex)
        {
            _options.Log?.Invoke(Msg.T($"网卡 {local} 绑 mDNS 失败，跳过：{ex.Message}", $"Adapter {local} could not bind mDNS, skipped: {ex.Message}"));
            socket?.Dispose();
            return null;
        }
    }

    // ------------------------------------------------------------------ 后台循环

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken ct)
    {
        byte[] buffer = new byte[ReceiveBufferSize];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, remote, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                // 单次收包失败（ICMP 不可达、网卡被拔）不该让整个浏览器停摆。
                _options.Log?.Invoke(Msg.T($"收包失败：{ex.SocketErrorCode}", $"Receiving failed: {ex.SocketErrorCode}"));
                if (ex.SocketErrorCode is SocketError.Interrupted or SocketError.NotSocket) break;
                continue;
            }

            if (result.ReceivedBytes <= 0) continue;

            DnsMessage message;
            try
            {
                message = DnsMessage.Parse(buffer, result.ReceivedBytes);
            }
            catch (FormatException ex)
            {
                _options.Log?.Invoke(Msg.T($"丢弃畸形 mDNS 报文：{ex.Message}", $"Dropped a malformed mDNS message: {ex.Message}"));
                continue;
            }

            // 网段上别人的查询也会打到这个组播地址上，只处理应答。
            if (!message.IsResponse) continue;

            MdnsCacheChanges changes;
            lock (_gate) changes = _cache.Apply(message, DateTimeOffset.UtcNow);
            Raise(changes);
        }
    }

    private async Task QueryLoopAsync(CancellationToken ct)
    {
        TimeSpan interval = _options.InitialQueryInterval;
        bool first = true;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SendQueryAsync(first && _options.UnicastFirstQuery, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _options.Log?.Invoke(Msg.T($"发查询失败：{ex.Message}", $"Sending a query failed: {ex.Message}")); }
            first = false;

            try { await Task.Delay(interval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            // 指数退避，封在上限。不这么做就是每秒一个组播包，Wi-Fi 上会实打实地掉吞吐。
            interval = interval + interval;
            if (interval > _options.MaxQueryInterval) interval = _options.MaxQueryInterval;
        }
    }

    private async Task ExpiryLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(_options.ExpirySweepInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            MdnsCacheChanges changes;
            lock (_gate) changes = _cache.Expire(DateTimeOffset.UtcNow);
            Raise(changes);
        }
    }

    private async Task SendQueryAsync(bool unicastResponse, CancellationToken ct)
    {
        byte[] payload = DnsMessage.BuildQuery(ServiceTypes, DnsRecordType.Ptr, unicastResponse);
        List<Socket> sockets;
        lock (_gate) sockets = _sockets;

        foreach (Socket socket in sockets)
        {
            try
            {
                await socket.SendToAsync(payload, SocketFlags.None, _multicastEndPoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (ObjectDisposedException) { }
            catch (SocketException ex)
            {
                IPAddress? local = (socket.LocalEndPoint as IPEndPoint)?.Address;
                _options.Log?.Invoke(Msg.T($"从 {local} 发查询失败：{ex.SocketErrorCode}", $"Sending a query from {local} failed: {ex.SocketErrorCode}"));
            }
        }
    }

    private void Raise(MdnsCacheChanges changes)
    {
        if (changes.IsEmpty) return;
        foreach (AirplayDevice device in changes.Added) DeviceFound?.Invoke(this, new AirplayDeviceEventArgs(device));
        foreach (AirplayDevice device in changes.Updated) DeviceUpdated?.Invoke(this, new AirplayDeviceEventArgs(device));
        foreach (AirplayDevice device in changes.Removed) DeviceLost?.Invoke(this, new AirplayDeviceEventArgs(device));
    }
}

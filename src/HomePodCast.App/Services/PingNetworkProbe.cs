using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using HomePodCast.App.Contracts;

namespace HomePodCast.App.Services;

/// <summary>
/// ui-spec 2.5 那句「你的网络很好，可以试试 500ms」背后的链路探测。
///
/// <para>探测本身是 ICMP（<see cref="Ping"/>），和真正走 UDP 的音频路径**不是同一条队列** ——
/// 家用 AP 常给 ICMP 单独的优先级，测出来的 RTT 只能当「链路大致好不好」的粗指标，
/// 不能当成音频抖动的保证。所以它只用来**建议**降档，降档失败仍要靠会话状态兜底。</para>
///
/// <para>结果的 <c>P95RttMs</c>/<c>PacketLossPercent</c> 为 <see cref="double.NaN"/> 表示
/// 「一个回包都没收到」—— HomePod 并不保证回 ICMP，家用路由器也可能整段拦掉。
/// 这时不能报错，也不能当成 100% 丢包去吓用户，UI 应显示「未知」并且**不建议降档**
/// （<see cref="NetworkProbeResult.RecommendsLowLatency"/> 对 NaN 的比较天然为 false）。</para>
/// </summary>
public sealed class PingNetworkProbe : INetworkProbe
{
    /// <summary>ui-spec 要求「约 5 秒」的探测：25 次 × 200ms。</summary>
    public const int DefaultPingCount = 25;

    /// <summary>发包间隔。</summary>
    private static readonly TimeSpan PingInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>单次超时。局域网里 1 秒还不回就当丢了；再长会把 5 秒的预算撑爆。</summary>
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 32 字节负载，和 Windows <c>ping.exe</c> 一致。用固定缓冲区是为了别在循环里反复分配 ——
    /// 这个类可能在推流期间被调用，托管堆抖动会顺带影响音频线程的 GC 暂停。
    /// </summary>
    private static readonly byte[] Payload = new byte[32];

    /// <summary>
    /// 虚拟网卡的名字特征。Hyper-V / WSL / VPN 的虚拟适配器
    /// <see cref="NetworkInterface.NetworkInterfaceType"/> **也报 Ethernet**，
    /// 只看类型会把「Wi-Fi 上架的虚拟交换机」当成有线，从而建议一个在 Wi-Fi 上必然爆音的 500ms 档。
    /// 认不准时宁可判成非有线（只是少给一条建议，代价可控）。
    /// </summary>
    private static readonly string[] VirtualAdapterMarkers =
    [
        "vethernet", "virtual", "hyper-v", "vmware", "virtualbox", "vpn", "tap-", "tun",
        "wsl", "loopback", "wintun", "wireguard", "zerotier", "tailscale",
    ];

    private readonly int _pingCount;
    private readonly Action<string>? _log;

    public PingNetworkProbe(int pingCount = DefaultPingCount, Action<string>? log = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pingCount, 1);
        _pingCount = pingCount;
        _log = log;
    }

    /// <summary>
    /// 对设备做一次约 5 秒的探测。全程 async，绝不阻塞调用线程（UI 可以直接 await）。
    /// <paramref name="ct"/> 取消时抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    public async Task<NetworkProbeResult> ProbeAsync(DiscoveredDevice device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);

        bool isWired = IsWiredRouteTo(device.Address, _log);

        var rtts = new List<double>(_pingCount);
        int sent = 0;
        int received = 0;

        using var ping = new Ping();
        // 用「起点 + k×间隔」的绝对时刻排程，不是每轮 sleep 200ms：
        // 后者会把每次 ping 的实际耗时累加进去，25 轮下来能漂到七八秒，探测窗口就不是 5 秒了。
        long start = Environment.TickCount64;

        for (int i = 0; i < _pingCount; i++)
        {
            ct.ThrowIfCancellationRequested();

            long due = start + (long)(i * PingInterval.TotalMilliseconds);
            long wait = due - Environment.TickCount64;
            if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), ct).ConfigureAwait(false);

            sent++;
            try
            {
                PingReply reply = await ping
                    .SendPingAsync(device.Address, PingTimeout, Payload, options: null, ct)
                    .ConfigureAwait(false);

                if (reply.Status == IPStatus.Success)
                {
                    received++;
                    rtts.Add(reply.RoundtripTime);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (PingException ex)
            {
                // 目标不可达、名字解析失败之类。算作一次丢包继续跑，不能让整次探测失败 ——
                // 探测只是个锦上添花的建议，炸掉它会连累「已经连上了」的正常流程。
                _log?.Invoke(Msg.T($"ping {device.Address} 失败：{ex.InnerException?.Message ?? ex.Message}", $"ping {device.Address} failed: {ex.InnerException?.Message ?? ex.Message}"));
            }
            catch (SocketException ex)
            {
                _log?.Invoke(Msg.T($"ping {device.Address} socket 失败：{ex.SocketErrorCode}", $"ping {device.Address} socket failed: {ex.SocketErrorCode}"));
            }
        }

        if (received == 0)
        {
            // 一个都没回：可能设备根本不回 ICMP（HomePod 不保证回），也可能真断了。
            // 两者用 ICMP 分不开，所以如实报「未知」而不是「100% 丢包」。
            _log?.Invoke(Msg.T($"{device.Address} 未回应任何 ICMP，链路质量未知，不建议降档。", $"{device.Address} did not answer any ICMP; link quality unknown, a lower preset is not recommended."));
            return new NetworkProbeResult(double.NaN, double.NaN, isWired);
        }

        double loss = (sent - received) * 100.0 / sent;
        return new NetworkProbeResult(Percentile95(rtts), loss, isWired);
    }

    /// <summary>
    /// p95：排序后取 ceil(0.95×n) 的那一个（1-based），即「95% 的样本不比它差」。
    ///
    /// <para><b>坑</b>：Windows 上 <see cref="PingReply.RoundtripTime"/> 是**整毫秒**，
    /// 局域网里大量样本会是 0 或 1。所以 p95 &lt; 10ms 这条阈值实际是很粗的判定，
    /// 别再往上加「p95 &lt; 2ms」之类的细分档，那只是在读量化噪声。</para>
    /// </summary>
    public static double Percentile95(List<double> samples)
    {
        if (samples.Count == 0) return double.NaN;
        samples.Sort();
        int rank = (int)Math.Ceiling(0.95 * samples.Count);
        if (rank < 1) rank = 1;
        if (rank > samples.Count) rank = samples.Count;
        return samples[rank - 1];
    }

    /// <summary>
    /// 判断**到该地址的出口网卡**是不是有线。
    ///
    /// <para>做法：开一个 UDP socket <c>Connect</c> 到目标（UDP 的 Connect 不发任何包，
    /// 只是让内核查一次路由表并绑定源地址），读回 <c>LocalEndPoint</c> 拿到本地 IP，
    /// 再用这个 IP 去网卡表里反查类型。</para>
    ///
    /// <para><b>为什么不能按「哪块网卡有默认路由」猜</b>：本机除以太网 192.168.1.110 外还有
    /// WSL 虚拟网卡 172.19.64.1，Windows 的接口跃点数经常让虚拟网卡排在前面；
    /// 而且 HomePod 在同网段时压根不走默认路由。猜错不会报任何错，
    /// 只会让「你的网络很好」这条建议出现在一台 Wi-Fi 笔记本上。</para>
    /// </summary>
    public static bool IsWiredRouteTo(IPAddress target, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(target);

        IPAddress? local = GetLocalAddressFor(target, log);
        if (local is null) return false;

        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;

            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }

            bool owns = props.UnicastAddresses.Any(u => u.Address.Equals(local));
            if (!owns) continue;

            return IsWiredInterface(nic, log);
        }

        log?.Invoke(Msg.T($"出口地址 {local} 没匹配到任何网卡，按非有线处理。", $"Outgoing address {local} matches no network adapter; treated as not wired."));
        return false;
    }

    /// <summary>
    /// 出口 IP。UDP <c>Connect</c> 只做路由查询与源地址选择，不产生任何流量，
    /// 所以对 HomePod 完全无副作用（端口取 discard/9）。
    /// </summary>
    internal static IPAddress? GetLocalAddressFor(IPAddress target, Action<string>? log)
    {
        try
        {
            using var socket = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(new IPEndPoint(target, 9));
            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException ex)
        {
            // 目标网段没有路由（设备刚掉线、切了 Wi-Fi）时会到这里。
            log?.Invoke(Msg.T($"查不到到 {target} 的出口网卡：{ex.SocketErrorCode}", $"No outgoing adapter found for {target}: {ex.SocketErrorCode}"));
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private static bool IsWiredInterface(NetworkInterface nic, Action<string>? log)
    {
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211)
            return false;

        bool wiredType = nic.NetworkInterfaceType
            is NetworkInterfaceType.Ethernet
            or NetworkInterfaceType.Ethernet3Megabit
            or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.GigabitEthernet;

        if (!wiredType) return false;

        string name = $"{nic.Name} {nic.Description}".ToLowerInvariant();
        if (VirtualAdapterMarkers.Any(marker => name.Contains(marker, StringComparison.Ordinal)))
        {
            // 虚拟适配器背后可能是 Wi-Fi，这里看不到。宁可不建议降档。
            log?.Invoke(Msg.T($"出口网卡「{nic.Name}」疑似虚拟适配器，按非有线处理。", $"Outgoing adapter \"{nic.Name}\" looks virtual; treated as not wired."));
            return false;
        }

        return true;
    }
}

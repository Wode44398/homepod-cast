using System.Diagnostics;
using System.Net;
using HomePodCast.App.Contracts;
using HomePodCast.App.Services;

namespace HomePodCast.App.Tests.Discovery;

/// <summary>
/// 链路探测与 ui-spec 2.5 那条「可以试试 500ms」建议的判据。
///
/// 真正打 ICMP 的用例只打本机回环，且对「打不通」也给出确定断言 ——
/// CI/沙箱里 ICMP 可能整段被禁，探测失败必须表现为「不建议降档」，而不是抛异常。
/// </summary>
public class PingNetworkProbeTests
{
    private static DiscoveredDevice DeviceAt(string ip) => new(
        Id: "raop:02:00:00:AA:BB:01",
        Name: "卧室",
        Model: "AudioAccessory6,1",
        Address: IPAddress.Parse(ip),
        Port: 7000,
        Generation: AirPlayGeneration.AirPlay2,
        RequiresPassword: false,
        HomeMembersOnly: false,
        Firmware: "AirTunes/960.13.1");

    // ---------------------------------------------------------------- 建议降档的边界

    [Theory]
    // 有线 + p95<10ms + 零丢包 → 唯一会建议降档的组合
    [InlineData(9.9, 0.0, true, true)]
    [InlineData(0.0, 0.0, true, true)]
    // p95 恰好 10ms 不算「很好」：阈值是严格小于
    [InlineData(10.0, 0.0, true, false)]
    [InlineData(10.1, 0.0, true, false)]
    // 一点点丢包就够毁掉 500ms 档（RTP 重传窗口本来就被延迟档压住了）
    [InlineData(1.0, 0.1, true, false)]
    [InlineData(1.0, 4.0, true, false)]
    // Wi-Fi 无论多快都不建议：AP 的重传与省电轮询是突发的，p95 量不出来
    [InlineData(1.0, 0.0, false, false)]
    public void 建议降档的边界(double p95, double loss, bool wired, bool expected)
    {
        Assert.Equal(expected, new NetworkProbeResult(p95, loss, wired).RecommendsLowLatency);
    }

    [Fact]
    public void 设备不回ICMP时的NaN结果不会建议降档()
    {
        // ProbeAsync 在零回包时返回 (NaN, NaN, isWired)：NaN 的比较恒为 false，
        // 所以哪怕出口是有线也不会建议。UI 该显示「未知」，不是「丢包 100%」——
        // HomePod 并不保证回 ICMP，报 100% 丢包会把用户吓去查路由器。
        Assert.False(new NetworkProbeResult(double.NaN, double.NaN, true).RecommendsLowLatency);
        Assert.False(new NetworkProbeResult(double.NaN, 0, true).RecommendsLowLatency);
        Assert.False(new NetworkProbeResult(0, double.NaN, true).RecommendsLowLatency);
    }

    // ---------------------------------------------------------------- p95

    [Fact]
    public void p95取排序后第ceil95百分位个样本()
    {
        // 20 个样本 → ceil(0.95×20)=19 → 1-based 第 19 个 = 索引 18。
        var samples = Enumerable.Range(1, 20).Select(i => (double)i).ToList();
        Assert.Equal(19, PingNetworkProbe.Percentile95(samples));

        // 单样本时就是它自己，不能因为 rank 计算取到索引 -1。
        Assert.Equal(7, PingNetworkProbe.Percentile95([7]));
        Assert.True(double.IsNaN(PingNetworkProbe.Percentile95([])));
    }

    [Fact]
    public void p95不受输入顺序影响()
    {
        Assert.Equal(
            PingNetworkProbe.Percentile95([1, 2, 3, 99]),
            PingNetworkProbe.Percentile95([99, 3, 1, 2]));
    }

    // ---------------------------------------------------------------- 出口网卡

    [Fact]
    public void 回环地址的出口不算有线()
    {
        // 「机器上有没有网线」和「到这台设备的出口是不是有线」是两回事。
        // 到 127.0.0.1 的出口是 Loopback 网卡，不该被当成以太网。
        Assert.False(PingNetworkProbe.IsWiredRouteTo(IPAddress.Loopback));
    }

    [Fact]
    public void 判定出口网卡不抛异常也不阻塞()
    {
        // UDP Connect 只查路由表、不发包，所以对一台不存在的地址也应当立刻返回。
        var sw = Stopwatch.StartNew();
        PingNetworkProbe.IsWiredRouteTo(IPAddress.Parse("192.0.2.1"));   // TEST-NET-1，必不可达
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 500, $"查出口网卡花了 {sw.ElapsedMilliseconds}ms，说明真发包了");
    }

    // ---------------------------------------------------------------- 探测本身

    [Fact]
    public async Task 探测回环不抛异常且结论保守()
    {
        var probe = new PingNetworkProbe(pingCount: 3);

        NetworkProbeResult result = await probe.ProbeAsync(DeviceAt("127.0.0.1"));

        // 回环走 Loopback 网卡 → 非有线 → 无论 RTT 多低都不建议降档。
        Assert.False(result.IsWired);
        Assert.False(result.RecommendsLowLatency);
        // ICMP 被禁时是 NaN，通时是 0 丢包；两种环境都不能抛。
        Assert.True(double.IsNaN(result.PacketLossPercent) || result.PacketLossPercent is >= 0 and <= 100);
    }

    [Fact]
    public async Task 设备不回ICMP时返回未知而不是抛异常()
    {
        // TEST-NET-1 保证没有主机应答（RFC 5737）。
        var probe = new PingNetworkProbe(pingCount: 2);

        NetworkProbeResult result = await probe.ProbeAsync(DeviceAt("192.0.2.1"));

        Assert.True(double.IsNaN(result.P95RttMs));
        Assert.True(double.IsNaN(result.PacketLossPercent));
        Assert.False(result.RecommendsLowLatency);
    }

    [Fact]
    public async Task 取消时立刻抛OperationCanceled()
    {
        // 用户在探测中途断开设备/关窗口，不能让这 5 秒卡住退出流程。
        var probe = new PingNetworkProbe(pingCount: 25);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => probe.ProbeAsync(DeviceAt("127.0.0.1"), cts.Token));
    }

    [Fact]
    public async Task 探测不阻塞调用线程()
    {
        // 全程 async：调用后应立刻把控制权交回来（UI 线程要继续画界面）。
        var probe = new PingNetworkProbe(pingCount: 5);

        var sw = Stopwatch.StartNew();
        Task<NetworkProbeResult> probing = probe.ProbeAsync(DeviceAt("192.0.2.1"));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 200, $"ProbeAsync 同步占用了 {sw.ElapsedMilliseconds}ms");
        await probing;
    }
}

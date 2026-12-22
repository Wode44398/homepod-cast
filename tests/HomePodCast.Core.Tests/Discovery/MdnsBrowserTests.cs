using System.Net;
using System.Net.Sockets;
using HomePodCast.Core.Discovery;

namespace HomePodCast.Core.Tests.Discovery;

/// <summary>
/// 浏览器里不碰网络的部分。真正的组播收发在 CI/无网环境下不可复现，
/// 放在下面 <c>Skip</c> 掉的手动用例里（见各自注释里的跑法）。
/// </summary>
public class MdnsBrowserTests
{
    [Fact]
    public void 常量对得上RFC6762()
    {
        Assert.Equal(IPAddress.Parse("224.0.0.251"), MdnsBrowser.MulticastAddress);
        Assert.Equal(5353, MdnsBrowser.MulticastPort);
    }

    [Fact]
    public void 枚举网卡_只给出非回环的IPv4且不重复()
    {
        IReadOnlyList<IPAddress> addresses = MdnsBrowser.EnumerateLocalIPv4Addresses();

        Assert.All(addresses, a =>
        {
            Assert.Equal(AddressFamily.InterNetwork, a.AddressFamily);
            Assert.False(IPAddress.IsLoopback(a));
        });
        Assert.Equal(addresses.Count, addresses.Distinct().Count());
    }

    [Fact]
    public void 退避上限是几秒量级不是每秒猛发()
    {
        var options = new MdnsBrowserOptions();
        Assert.Equal(TimeSpan.FromSeconds(1), options.InitialQueryInterval);
        Assert.True(options.MaxQueryInterval >= TimeSpan.FromSeconds(4));
        Assert.True(options.MaxQueryInterval <= TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task 没启动时Devices为空且StopAsync是幂等的()
    {
        await using var browser = new MdnsBrowser();
        Assert.False(browser.IsRunning);
        Assert.Empty(browser.Devices);
        Assert.Empty(browser.BoundAddresses);
        await browser.StopAsync();
        await browser.StopAsync();
    }

    /// <summary>
    /// 手动跑的联网用例：去掉 <c>Skip</c> 后
    /// <c>./dn.sh test tests/HomePodCast.Core.Tests --artifacts-path .artifacts/disco
    /// --filter FullyQualifiedName~真机扫描</c>。
    /// 会往局域网发 mDNS 组播查询（只是查询，不会连任何设备的 RTSP 端口）。
    /// Windows 首次绑 UDP 5353 会弹防火墙授权框。
    /// </summary>
    [Fact(Skip = "需要真实局域网，手动去掉 Skip 再跑")]
    public async Task 真机扫描()
    {
        var log = new List<string>();
        await using var browser = new MdnsBrowser(new MdnsBrowserOptions { Log = log.Add });

        IReadOnlyList<AirplayDevice> devices = await browser.BrowseOnceAsync(TimeSpan.FromSeconds(6));

        foreach (string line in log) Console.WriteLine($"[log] {line}");
        foreach (AirplayDevice device in devices)
        {
            Console.WriteLine($"{device}");
            Console.WriteLine($"    id={device.Id}  mac={device.MacAddress}  ft={device.FormatFeatures()}");
            Console.WriteLine($"    AP2={device.SupportsAirPlay2} transient={device.SupportsTransientPairing} "
                            + $"pw={device.RequiresPassword} acl={device.HomeMembersOnly}");
            Console.WriteLine($"    原因={device.UnavailableReason ?? "可连"}");
            foreach (KeyValuePair<string, string> kv in device.Txt.Raw.OrderBy(k => k.Key))
                Console.WriteLine($"      {kv.Key}={kv.Value}");
        }

        Assert.NotEmpty(devices);
    }
}

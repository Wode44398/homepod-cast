using System.Net;
using HomePodCast.Core.Discovery;

namespace HomePodCast.Core.Tests.Discovery;

/// <summary>
/// 记录攒集 + 设备装配 + TTL 记账。时间全部由外部注入，所以不需要 sleep。
/// </summary>
public class MdnsServiceCacheTests
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero);

    private const string HomePodInstance = "020000AABB01@客厅";
    private const string HomePodHost = "woshi.local";
    private static readonly IPAddress HomePodIp = IPAddress.Parse("192.168.1.120");

    private static readonly Dictionary<string, string> HomePodRaopTxt = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ft"] = "0x4A7FCA00,0x3C354BD0",
        ["sf"] = "0x80404",
        ["md"] = "0,1,2",
        ["am"] = "AudioAccessory6,1",
        ["et"] = "0,3,5",
        ["vs"] = "960.13.1",
    };

    private static readonly Dictionary<string, string> HomePodAirplayTxt = new(StringComparer.OrdinalIgnoreCase)
    {
        ["acl"] = "0",
        ["model"] = "AudioAccessory6,1",
        ["flags"] = "0x80404",
        ["protovers"] = "1.1",
    };

    private static DnsName Raop(string instance) =>
        new(instance, "_raop", "_tcp", "local");

    private static DnsName Airplay(string instance) =>
        new(instance, "_airplay", "_tcp", "local");

    private static DnsMessage Response(params DnsRecord[] records) =>
        new() { Flags = 0x8400, Records = records };

    private static DnsTxtRecord Txt(DnsName name, uint ttl, IReadOnlyDictionary<string, string> pairs) =>
        new(name, ttl, true, pairs.Select(kv => $"{kv.Key}={kv.Value}").ToArray(), pairs);

    /// <summary>一台完整的 HomePod：PTR + SRV + TXT + A（_raop），外加 _airplay 那三条。</summary>
    private static DnsRecord[] FullHomePodRecords(
        uint ptrTtl = 4500, uint srvTtl = 120, uint txtTtl = 4500, uint aTtl = 120)
    {
        DnsName raop = Raop(HomePodInstance);
        DnsName airplay = Airplay("客厅");
        var host = new DnsName("woshi", "local");
        return
        [
            new DnsPtrRecord(MdnsServiceCache.RaopServiceType, ptrTtl, false, raop),
            new DnsSrvRecord(raop, srvTtl, true, 0, 0, 7000, host),
            Txt(raop, txtTtl, HomePodRaopTxt),
            new DnsPtrRecord(MdnsServiceCache.AirplayServiceType, ptrTtl, false, airplay),
            new DnsSrvRecord(airplay, srvTtl, true, 0, 0, 7000, host),
            Txt(airplay, txtTtl, HomePodAirplayTxt),
            new DnsARecord(host, aTtl, true, HomePodIp),
        ];
    }

    [Fact]
    public void 一个完整应答装配出一台设备()
    {
        var cache = new MdnsServiceCache();
        MdnsCacheChanges changes = cache.Apply(Response(FullHomePodRecords()), T0);

        AirplayDevice device = Assert.Single(changes.Added);
        Assert.Empty(changes.Updated);
        Assert.Empty(changes.Removed);

        Assert.Equal("020000AABB01@客厅._raop._tcp.local", device.Id);
        Assert.Equal(HomePodInstance, device.InstanceName);
        Assert.Equal("客厅", device.DisplayName);
        Assert.Equal("02:00:00:AA:BB:01", device.MacAddress);
        Assert.Equal(HomePodHost, device.HostName);
        Assert.Equal(HomePodIp, device.Address);
        Assert.Equal(7000, device.Port);
        Assert.Equal(7000, device.AirPlayPort);

        Assert.True(device.SupportsAirPlay2);
        Assert.True(device.SupportsTransientPairing);
        Assert.False(device.RequiresPassword);
        Assert.False(device.HomeMembersOnly);
        Assert.True(device.CanConnect);
        Assert.Null(device.UnavailableReason);

        // _airplay 那条 TXT 的字段必须合并进来（acl/protovers 只在它身上）。
        Assert.Equal("1.1", device.Txt.ProtocolVersion);
        Assert.Equal("0x4A7FCA00,0x3C354BD0", device.FormatFeatures());
    }

    [Fact]
    public void 记录分批到达_攒齐了才出设备()
    {
        var cache = new MdnsServiceCache();
        DnsName raop = Raop(HomePodInstance);
        var host = new DnsName("woshi", "local");

        // 只有 PTR：知道有这么个实例，但既没端口也没 IP。
        Assert.True(cache.Apply(
            Response(new DnsPtrRecord(MdnsServiceCache.RaopServiceType, 4500, false, raop)), T0).IsEmpty);
        Assert.Empty(cache.Devices);

        // 加上 SRV：有主机名和端口了，但 A 还没到。
        Assert.True(cache.Apply(
            Response(new DnsSrvRecord(raop, 120, true, 0, 0, 7000, host)), T0).IsEmpty);
        Assert.Empty(cache.Devices);

        // TXT 到了也还差 IP。
        Assert.True(cache.Apply(Response(Txt(raop, 4500, HomePodRaopTxt)), T0).IsEmpty);
        Assert.Empty(cache.Devices);

        // A 一到，设备成形。
        MdnsCacheChanges changes = cache.Apply(
            Response(new DnsARecord(host, 120, true, HomePodIp)), T0);
        AirplayDevice device = Assert.Single(changes.Added);
        Assert.Equal(HomePodIp, device.Address);
    }

    [Fact]
    public void 重复收到同样的应答不产生任何事件()
    {
        var cache = new MdnsServiceCache();
        Assert.Single(cache.Apply(Response(FullHomePodRecords()), T0).Added);

        // mDNS 会周期性重播同一份记录。若相等性写错（比如按字典引用比），
        // 这里就会每收一个包报一次"设备已更新"，UI 列表一秒一跳。
        MdnsCacheChanges again = cache.Apply(Response(FullHomePodRecords()), T0.AddSeconds(30));
        Assert.True(again.IsEmpty);
    }

    [Fact]
    public void TXT变了报更新()
    {
        var cache = new MdnsServiceCache();
        cache.Apply(Response(FullHomePodRecords()), T0);

        var newTxt = new Dictionary<string, string>(HomePodRaopTxt, StringComparer.OrdinalIgnoreCase)
        {
            ["vs"] = "999.0.0",
        };
        MdnsCacheChanges changes = cache.Apply(
            Response(Txt(Raop(HomePodInstance), 4500, newTxt)), T0.AddSeconds(5));

        AirplayDevice device = Assert.Single(changes.Updated);
        Assert.Empty(changes.Added);
        Assert.Equal("999.0.0", device.Txt.SourceVersion);
    }

    [Fact]
    public void 换IP报更新()
    {
        var cache = new MdnsServiceCache();
        cache.Apply(Response(FullHomePodRecords()), T0);

        var host = new DnsName("woshi", "local");
        // 旧地址 goodbye + 新地址，模拟 DHCP 换租约。
        MdnsCacheChanges changes = cache.Apply(Response(
            new DnsARecord(host, 0, true, HomePodIp),
            new DnsARecord(host, 120, true, IPAddress.Parse("192.168.1.121"))), T0.AddSeconds(5));

        AirplayDevice device = Assert.Single(changes.Updated);
        Assert.Equal(IPAddress.Parse("192.168.1.121"), device.Address);
    }

    [Fact]
    public void PTR的goodbye立刻移除设备()
    {
        var cache = new MdnsServiceCache();
        cache.Apply(Response(FullHomePodRecords()), T0);

        MdnsCacheChanges changes = cache.Apply(Response(
            new DnsPtrRecord(MdnsServiceCache.RaopServiceType, 0, false, Raop(HomePodInstance))),
            T0.AddSeconds(5));

        AirplayDevice device = Assert.Single(changes.Removed);
        Assert.Equal(HomePodInstance, device.InstanceName);
        Assert.Empty(cache.Devices);
    }

    [Fact]
    public void SRV的goodbye也移除设备()
    {
        var cache = new MdnsServiceCache();
        cache.Apply(Response(FullHomePodRecords()), T0);

        MdnsCacheChanges changes = cache.Apply(Response(
            new DnsSrvRecord(Raop(HomePodInstance), 0, true, 0, 0, 7000, new DnsName("woshi", "local"))),
            T0.AddSeconds(5));

        Assert.Single(changes.Removed);
        Assert.Empty(cache.Devices);
    }

    [Fact]
    public void SRV的TTL到期后设备消失()
    {
        var cache = new MdnsServiceCache();
        // SRV TTL 120s，A TTL 120s，PTR/TXT 4500s。
        cache.Apply(Response(FullHomePodRecords()), T0);

        // 119 秒时还在。
        Assert.True(cache.Expire(T0.AddSeconds(119)).IsEmpty);
        Assert.Single(cache.Devices);

        // 121 秒时 SRV 与 A 都过期了 → 设备下线。
        MdnsCacheChanges changes = cache.Expire(T0.AddSeconds(121));
        Assert.Single(changes.Removed);
        Assert.Empty(cache.Devices);
    }

    [Fact]
    public void A记录到期也让设备消失()
    {
        var cache = new MdnsServiceCache();
        // A 的 TTL 比 SRV 短：只有 IP 过期。
        cache.Apply(Response(FullHomePodRecords(srvTtl: 4500, aTtl: 30)), T0);
        Assert.Single(cache.Devices);

        MdnsCacheChanges changes = cache.Expire(T0.AddSeconds(31));
        Assert.Single(changes.Removed);
    }

    [Fact]
    public void TTL上限被夹住不会算溢出()
    {
        var cache = new MdnsServiceCache();
        cache.Apply(Response(FullHomePodRecords(srvTtl: uint.MaxValue, aTtl: uint.MaxValue)), T0);
        Assert.Single(cache.Devices);
        // 夹到 1 天，第二天就过期。
        Assert.Single(cache.Expire(T0.AddDays(1).AddSeconds(1)).Removed);
    }

    [Fact]
    public void acl为1的设备被标为不可连且给出原因()
    {
        var cache = new MdnsServiceCache();
        DnsName airplay = Airplay("客厅");
        var restricted = new Dictionary<string, string>(HomePodAirplayTxt, StringComparer.OrdinalIgnoreCase)
        {
            ["acl"] = "1",
        };
        DnsRecord[] records =
        [
            .. FullHomePodRecords().Where(r => !(r is DnsTxtRecord t && t.Name == airplay)),
            Txt(airplay, 4500, restricted),
        ];

        AirplayDevice device = Assert.Single(cache.Apply(Response(records), T0).Added);
        Assert.True(device.HomeMembersOnly);
        Assert.False(device.CanConnect);
        Assert.Contains("仅限家庭成员", device.UnavailableReason);
    }

    [Fact]
    public void 乐播伪装的AppleTV被判成AirPlay1且不可连()
    {
        var cache = new MdnsServiceCache();
        DnsName raop = Raop("1A2B3C4D5E6F@客厅电视");
        var host = new DnsName("lebo", "local");
        var txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ft"] = "0x527FFFF7,0x1E",
            ["sf"] = "0x4",
            ["am"] = "AppleTV3,2",
            ["ch"] = "2",
            ["ss"] = "16",
            ["sr"] = "44100",
            ["pw"] = "false",
            ["md"] = "0,1,2",
        };

        AirplayDevice device = Assert.Single(cache.Apply(Response(
            new DnsPtrRecord(MdnsServiceCache.RaopServiceType, 4500, false, raop),
            new DnsSrvRecord(raop, 120, true, 0, 0, 52244, host),
            Txt(raop, 4500, txt),
            new DnsARecord(host, 120, true, IPAddress.Parse("192.168.1.130"))), T0).Added);

        Assert.Equal("客厅电视", device.DisplayName);
        Assert.Equal(52244, device.Port);
        Assert.Null(device.AirPlayPort);
        Assert.False(device.SupportsAirPlay2);
        Assert.True(device.IsAirPlay1);
        Assert.False(device.CanConnect);
        Assert.Contains("只支持 AirPlay 1", device.UnavailableReason);
        Assert.Contains("0x527FFFF7,0x1E", device.UnavailableReason);
    }

    [Fact]
    public void 需要密码的设备不可连()
    {
        var cache = new MdnsServiceCache();
        DnsName raop = Raop("AABBCCDDEEFF@书房");
        var host = new DnsName("study", "local");
        var txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ft"] = "0x0,0x10000",     // 只有 bit48 → AP2 + 瞬态
            ["sf"] = "0x80",            // 密码位
            ["am"] = "AudioAccessory5,1",
        };

        AirplayDevice device = Assert.Single(cache.Apply(Response(
            new DnsPtrRecord(MdnsServiceCache.RaopServiceType, 4500, false, raop),
            new DnsSrvRecord(raop, 120, true, 0, 0, 7000, host),
            Txt(raop, 4500, txt),
            new DnsARecord(host, 120, true, IPAddress.Parse("192.168.1.50"))), T0).Added);

        Assert.True(device.RequiresPassword);
        Assert.False(device.CanConnect);
        Assert.Contains("访问密码", device.UnavailableReason);
        Assert.Equal("HomePod mini", device.Txt.ModelDisplayName);
    }

    [Fact]
    public void 只广播airplay没有raop的设备不进列表()
    {
        var cache = new MdnsServiceCache();
        DnsName airplay = Airplay("电视");
        var host = new DnsName("appletv", "local");

        MdnsCacheChanges changes = cache.Apply(Response(
            new DnsPtrRecord(MdnsServiceCache.AirplayServiceType, 4500, false, airplay),
            new DnsSrvRecord(airplay, 120, true, 0, 0, 7000, host),
            Txt(airplay, 4500, HomePodAirplayTxt),
            new DnsARecord(host, 120, true, IPAddress.Parse("192.168.1.99"))), T0);

        Assert.True(changes.IsEmpty);
        Assert.Empty(cache.Devices);
    }

    [Fact]
    public void 不同主机的airplay记录不会串到别的设备上()
    {
        var cache = new MdnsServiceCache();
        // 另一台设备的 _airplay 记录（不同主机名）带 acl=1，绝不能影响 HomePod。
        DnsName otherAirplay = Airplay("别人家的音箱");
        var otherHost = new DnsName("other", "local");
        var restricted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["acl"] = "1" };

        DnsRecord[] records =
        [
            .. FullHomePodRecords(),
            new DnsSrvRecord(otherAirplay, 120, true, 0, 0, 7000, otherHost),
            Txt(otherAirplay, 4500, restricted),
        ];

        AirplayDevice device = Assert.Single(cache.Apply(Response(records), T0).Added);
        Assert.False(device.HomeMembersOnly);
        Assert.True(device.CanConnect);
    }

    [Fact]
    public void 无MAC前缀的实例名整个当显示名()
    {
        var cache = new MdnsServiceCache();
        DnsName raop = Raop("Living Room Speaker");
        var host = new DnsName("spk", "local");

        AirplayDevice device = Assert.Single(cache.Apply(Response(
            new DnsPtrRecord(MdnsServiceCache.RaopServiceType, 4500, false, raop),
            new DnsSrvRecord(raop, 120, true, 0, 0, 5000, host),
            Txt(raop, 4500, new Dictionary<string, string> { ["am"] = "Shairport" }),
            new DnsARecord(host, 120, true, IPAddress.Parse("192.168.1.77"))), T0).Added);

        Assert.Equal("Living Room Speaker", device.DisplayName);
        Assert.Null(device.MacAddress);
    }

    [Fact]
    public void 多个IP时挑一个稳定的()
    {
        var cache = new MdnsServiceCache();
        var host = new DnsName("woshi", "local");
        DnsRecord[] records =
        [
            .. FullHomePodRecords(),
            new DnsARecord(host, 120, true, IPAddress.Parse("192.168.1.9")),
        ];

        AirplayDevice first = Assert.Single(cache.Apply(Response(records), T0).Added);
        // 顺序反过来再来一遍，结果必须一样，否则设备列表会无端抖动。
        var cache2 = new MdnsServiceCache();
        AirplayDevice second = Assert.Single(cache2.Apply(Response([.. records.Reverse()]), T0).Added);
        Assert.Equal(first.Address, second.Address);
        Assert.Equal(IPAddress.Parse("192.168.1.9"), first.Address);
    }

    [Fact]
    public void Clear把所有设备当成已移除()
    {
        var cache = new MdnsServiceCache();
        cache.Apply(Response(FullHomePodRecords()), T0);
        MdnsCacheChanges changes = cache.Clear();
        Assert.Single(changes.Removed);
        Assert.Empty(cache.Devices);
        Assert.True(cache.Clear().IsEmpty);
    }

    [Fact]
    public void 不相关服务类型的记录被忽略()
    {
        var cache = new MdnsServiceCache();
        var other = new DnsName("_googlecast", "_tcp", "local");
        MdnsCacheChanges changes = cache.Apply(Response(
            new DnsPtrRecord(other, 4500, false, new DnsName("chromecast", "_googlecast", "_tcp", "local"))), T0);
        Assert.True(changes.IsEmpty);
    }
}

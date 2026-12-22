using System.Net;
using HomePodCast.App.Contracts;
using HomePodCast.App.Services;
using HomePodCast.Core.Discovery;

namespace HomePodCast.App.Tests.Discovery;

/// <summary>
/// Core 的 <see cref="AirplayDevice"/> → 契约 <see cref="DiscoveredDevice"/> 的映射。
///
/// TXT 全部是真机实抓（HomePod 2 代 192.168.1.120 与乐播投屏 192.168.1.130，
/// 见 docs/research/probe-realdevice.md §6 与 Core.Tests 的 AirplayTxtTests）。
/// 位号是手算过的，别改成"想当然"的值。
/// </summary>
public class MdnsDeviceMappingTests
{
    private const string HomePodInstance = "020000AABB01@卧室._raop._tcp.local";

    /// <summary>HomePod 二代 <c>_raop._tcp</c> 的 TXT（实抓）。</summary>
    private static Dictionary<string, string> HomePodRaopTxt() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["ft"] = "0x4A7FCA00,0x3C354BD0",
        ["sf"] = "0x80404",
        ["md"] = "0,1,2",
        ["am"] = "AudioAccessory6,1",
        ["et"] = "0,3,5",
        ["cn"] = "0,1,2,3",
        ["tp"] = "UDP",
        ["vs"] = "960.13.1",
        ["ov"] = "26.6",
        ["vn"] = "65537",
        ["da"] = "true",
        ["vv"] = "1",
        ["pk"] = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f",
    };

    /// <summary>同一台 HomePod 的 <c>_airplay._tcp</c> TXT（实抓）。<c>acl</c> 只在这一条上。</summary>
    private static Dictionary<string, string> HomePodAirplayTxt() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["acl"] = "0",
        ["model"] = "AudioAccessory6,1",
        ["flags"] = "0x80404",
        ["protovers"] = "1.1",
    };

    /// <summary>乐播投屏伪装成 <c>AppleTV3,2</c> 的接收端 192.168.1.130:52244（实抓）。</summary>
    private static Dictionary<string, string> LebocastTxt() => new(StringComparer.OrdinalIgnoreCase)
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

    private static AirplayDevice HomePod(
        string instance = HomePodInstance,
        Dictionary<string, string>? raop = null,
        Dictionary<string, string>? airplay = null) =>
        AirplayDevice.Create(
            instanceName: instance[..instance.IndexOf("._raop", StringComparison.Ordinal)],
            hostName: "woshi.local",
            address: IPAddress.Parse("192.168.1.120"),
            port: 7000,
            txt: AirplayTxt.Parse(raop ?? HomePodRaopTxt(), airplay ?? HomePodAirplayTxt()),
            airPlayPort: 7000,
            id: instance);

    // ---------------------------------------------------------------- 真机 TXT → 契约模型

    [Fact]
    public void HomePod二代_映射出的每个字段()
    {
        DiscoveredDevice d = MdnsDeviceDiscovery.ToDiscoveredDevice(HomePod());

        Assert.Equal("卧室", d.Name);                       // 实例名剥掉 <MAC>@ 前缀
        Assert.Equal("AudioAccessory6,1", d.Model);
        Assert.Equal("HomePod（二代）", d.ModelText);
        Assert.Equal(DeviceIconKind.HomePod, d.IconKind);
        Assert.Equal(IPAddress.Parse("192.168.1.120"), d.Address);
        Assert.Equal(7000, d.Port);                          // _raop._tcp 的端口
        Assert.Equal(AirPlayGeneration.AirPlay2, d.Generation);
        Assert.False(d.RequiresPassword);                    // sf=0x80404 → &0x80 == 0
        Assert.False(d.HomeMembersOnly);                     // acl=0
        Assert.True(d.IsSelectable);
        Assert.Equal("AirTunes/960.13.1", d.Firmware);       // TXT 的 vs
    }

    [Fact]
    public void 端口取的是raop那条而不是airplay那条()
    {
        // 部分 Apple TV 上 _raop 与 _airplay 的端口不同。连错端口的表现是
        // TCP 连得上、RTSP 一直被拒，看起来像"配对失败"，很难查到是端口选错。
        AirplayDevice device = AirplayDevice.Create(
            instanceName: "020000AABB01@卧室",
            hostName: "woshi.local",
            address: IPAddress.Parse("192.168.1.120"),
            port: 7000,
            txt: AirplayTxt.Parse(HomePodRaopTxt(), HomePodAirplayTxt()),
            airPlayPort: 49152,
            id: HomePodInstance);

        Assert.Equal(7000, MdnsDeviceDiscovery.ToDiscoveredDevice(device).Port);
    }

    [Fact]
    public void 乐播伪装成AppleTV机型_仍按ft位判成AirPlay1()
    {
        AirplayDevice device = AirplayDevice.Create(
            instanceName: "1122334455CC@乐播投屏",
            hostName: "lebo.local",
            address: IPAddress.Parse("192.168.1.130"),
            port: 52244,
            txt: AirplayTxt.Parse(LebocastTxt()),
            id: "1122334455CC@乐播投屏._raop._tcp.local");

        DiscoveredDevice d = MdnsDeviceDiscovery.ToDiscoveredDevice(device);

        // 机型串说自己是 Apple TV，图标也照它画（只影响显示）……
        Assert.Equal("AppleTV3,2", d.Model);
        Assert.Equal(DeviceIconKind.AppleTv, d.IconKind);
        // ……但能力必须只认 ft：0x0000001E_527FFFF7 的 bit38/43/48 全是 0。
        Assert.Equal(AirPlayGeneration.AirPlay1, d.Generation);
    }

    [Fact]
    public void 仅限家庭成员_acl为1时整行不可选()
    {
        Dictionary<string, string> airplay = HomePodAirplayTxt();
        airplay["acl"] = "1";

        DiscoveredDevice d = MdnsDeviceDiscovery.ToDiscoveredDevice(HomePod(airplay: airplay));

        Assert.True(d.HomeMembersOnly);
        Assert.False(d.IsSelectable);       // ui-spec 2.1：整行置灰不可点
        Assert.False(d.RequiresPassword);   // 这是账号级 ACL，不是密码，两个徽章别混
    }

    [Fact]
    public void 需要密码_看sf的0x80位()
    {
        Dictionary<string, string> raop = HomePodRaopTxt();
        raop["sf"] = "0x80484";             // 空闲位 0x80404 + 密码位 0x80

        DiscoveredDevice d = MdnsDeviceDiscovery.ToDiscoveredDevice(HomePod(raop: raop));

        Assert.True(d.RequiresPassword);
        Assert.False(d.HomeMembersOnly);
        Assert.True(d.IsSelectable);        // 需密码只是点了给提示，不是置灰
    }

    [Fact]
    public void 没有ft的老设备判成AirPlay1()
    {
        AirplayDevice device = AirplayDevice.Create(
            instanceName: "AABBCCDDEEFF@旧音箱",
            hostName: "old.local",
            address: IPAddress.Parse("192.168.1.88"),
            port: 5000,
            txt: AirplayTxt.Parse(new Dictionary<string, string> { ["am"] = "Shairport" }),
            id: "AABBCCDDEEFF@旧音箱._raop._tcp.local");

        DiscoveredDevice d = MdnsDeviceDiscovery.ToDiscoveredDevice(device);

        Assert.Equal(AirPlayGeneration.AirPlay1, d.Generation);
        Assert.Equal(DeviceIconKind.ThirdPartySpeaker, d.IconKind);
        Assert.Null(d.Firmware);            // 没有 vs → null，别拼成 "AirTunes/"
    }

    [Fact]
    public void 没有am时Model为null而不是空串()
    {
        // 空串会让 UI 的 "Model 有没有值" 判断（?? / IsNullOrEmpty 混用）在不同地方给出不同答案。
        AirplayDevice device = AirplayDevice.Create(
            instanceName: "AABBCCDDEEFF@匿名",
            hostName: "x.local",
            address: IPAddress.Parse("192.168.1.90"),
            port: 7000,
            txt: AirplayTxt.Parse(new Dictionary<string, string> { ["ft"] = "0x0,0x10000" }),
            id: "AABBCCDDEEFF@匿名._raop._tcp.local");

        Assert.Null(MdnsDeviceDiscovery.ToDiscoveredDevice(device).Model);
    }

    [Fact]
    public void 固件串已带AirTunes前缀时不重复拼()
    {
        Dictionary<string, string> raop = HomePodRaopTxt();
        raop["vs"] = "AirTunes/366.0";

        Assert.Equal("AirTunes/366.0", MdnsDeviceDiscovery.ToDiscoveredDevice(HomePod(raop: raop)).Firmware);
    }

    // ---------------------------------------------------------------- Id 的稳定性

    [Fact]
    public void 设备改名后Id不变()
    {
        // 「家庭」App 里把「卧室」改成「主卧」：_raop 实例名整条跟着变
        // （房间名就嵌在 <MAC>@ 后面），但 MAC 段不变。
        DiscoveredDevice before = MdnsDeviceDiscovery.ToDiscoveredDevice(HomePod());
        DiscoveredDevice after = MdnsDeviceDiscovery.ToDiscoveredDevice(
            HomePod("020000AABB01@主卧._raop._tcp.local"));

        Assert.Equal("卧室", before.Name);
        Assert.Equal("主卧", after.Name);
        Assert.Equal(before.Id, after.Id);
        // 用的是 GET /info 里的 deviceID（注意它与真实网卡 macAddress 不是一个值）。
        Assert.Equal("raop:02:00:00:AA:BB:01", after.Id);
    }

    [Fact]
    public void 换IP后Id也不变()
    {
        AirplayDevice moved = AirplayDevice.Create(
            instanceName: "020000AABB01@卧室",
            hostName: "woshi.local",
            address: IPAddress.Parse("192.168.1.77"),
            port: 7000,
            txt: AirplayTxt.Parse(HomePodRaopTxt(), HomePodAirplayTxt()),
            id: HomePodInstance);

        Assert.Equal(
            MdnsDeviceDiscovery.ToDiscoveredDevice(HomePod()).Id,
            MdnsDeviceDiscovery.ToDiscoveredDevice(moved).Id);
    }

    [Fact]
    public void 两台不同设备的Id不相同()
    {
        DiscoveredDevice a = MdnsDeviceDiscovery.ToDiscoveredDevice(HomePod());
        DiscoveredDevice b = MdnsDeviceDiscovery.ToDiscoveredDevice(
            HomePod("AABBCCDDEEFF@卧室._raop._tcp.local"));

        Assert.NotEqual(a.Id, b.Id);
    }

    [Fact]
    public void 实例名没有MAC前缀时退回完整实例名()
    {
        // 第三方接收端（Shairport 之类）常常直接用房间名当实例名，没有 <MAC>@ 前缀。
        // 这时只能拿完整实例名兜底：它跨改名不稳，但至少在一次会话内唯一。
        AirplayDevice device = AirplayDevice.Create(
            instanceName: "Shairport 客厅",
            hostName: "pi.local",
            address: IPAddress.Parse("192.168.1.50"),
            port: 5000,
            txt: AirplayTxt.Parse(new Dictionary<string, string>()),
            id: "Shairport 客厅._raop._tcp.local");

        Assert.Equal("Shairport 客厅._raop._tcp.local", MdnsDeviceDiscovery.ToDiscoveredDevice(device).Id);
    }
}

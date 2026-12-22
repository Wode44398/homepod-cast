using HomePodCast.Core.Discovery;

namespace HomePodCast.Core.Tests.Discovery;

/// <summary>
/// TXT 解析。真机数据来自本局域网实抓（见类内注释），位号是手算过的，别改成"想当然"的值。
/// </summary>
public class AirplayTxtTests
{
    /// <summary>HomePod 二代 192.168.1.120:7000 的 <c>_raop._tcp</c> TXT（实抓）。</summary>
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

    /// <summary>同一台 HomePod 的 <c>_airplay._tcp</c> TXT（实抓）。acl 只在这一条上。</summary>
    private static Dictionary<string, string> HomePodAirplayTxt() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["acl"] = "0",
        ["model"] = "AudioAccessory6,1",
        ["flags"] = "0x80404",
        ["protovers"] = "1.1",
    };

    /// <summary>乐播投屏伪装成 AppleTV3,2 的接收端 192.168.1.130:52244（实抓）。</summary>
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

    // ---------------------------------------------------------------- features 位算

    [Fact]
    public void ParseFeatures_拼成64位_高32在上()
    {
        // "0x低32,0x高32" → high<<32 | low（pyatv utils.py:104-116）
        Assert.Equal(0x3C354BD04A7FCA00UL, AirplayTxt.ParseFeatures("0x4A7FCA00,0x3C354BD0"));
        Assert.Equal(0x0000001E527FFFF7UL, AirplayTxt.ParseFeatures("0x527FFFF7,0x1E"));
    }

    [Fact]
    public void ParseFeatures_只有一段时当低32位()
    {
        Assert.Equal(0x4A7FCA00UL, AirplayTxt.ParseFeatures("0x4A7FCA00"));
        Assert.Equal(0UL, AirplayTxt.ParseFeatures(null));
        Assert.Equal(0UL, AirplayTxt.ParseFeatures(""));
    }

    [Fact]
    public void HomePod的三个关键位都置位()
    {
        // 0x3C354BD0_4A7FCA00：
        //   bit38 → 高 32 位的 bit6 → 0xD0 = 1101_0000，bit6 = 1 ✓
        //   bit43 → 高 32 位的 bit11 → 0x4B = 0100_1011（bit8..15），bit11 = 1 ✓
        //   bit48 → 高 32 位的 bit16 → 0x35 = 0011_0101（bit16..23），bit16 = 1 ✓
        ulong f = AirplayTxt.ParseFeatures("0x4A7FCA00,0x3C354BD0");
        Assert.NotEqual(0UL, f & (1UL << 38));
        Assert.NotEqual(0UL, f & (1UL << 43));
        Assert.NotEqual(0UL, f & (1UL << 48));
    }

    [Fact]
    public void 乐播的三个关键位都没置位()
    {
        // 0x0000001E_527FFFF7：高 32 位 = 0x1E = 0001_1110，只有 bit1..4。
        // bit38(高6) / bit43(高11) / bit48(高16) 全是 0 → AirPlay 1。
        ulong f = AirplayTxt.ParseFeatures("0x527FFFF7,0x1E");
        Assert.Equal(0UL, f & (1UL << 38));
        Assert.Equal(0UL, f & (1UL << 43));
        Assert.Equal(0UL, f & (1UL << 48));
    }

    [Fact]
    public void 位号必须在64位上数_不能在低32位里数38()
    {
        // 低 32 位是 0x4A7FCA00。误把「高 32 位里的第 6 位」当成「低 32 位里的第 6 位」来数，
        // 拿到的就是 0（0xCA00 的 bit6 = 0）→ HomePod 被判成不支持 AP2，且不会有任何报错。
        const ulong low = 0x4A7FCA00UL;
        Assert.Equal(0UL, low & (1UL << 6));
        // 反过来，低 32 位的 bit11/bit16 恰好是 1（0xCA00 的 bit11、0x7F 的 bit16），
        // 所以「在低 32 位里数 43/48」还会给出**假阳性**——两个方向都错，更难自查。
        Assert.NotEqual(0UL, low & (1UL << 11));
        Assert.NotEqual(0UL, low & (1UL << 16));

        AirplayTxt txt = AirplayTxt.Parse(HomePodRaopTxt());
        Assert.True(txt.SupportsAirPlay2);
    }

    // ---------------------------------------------------------------- 真机 TXT

    [Fact]
    public void HomePod二代_全字段()
    {
        AirplayTxt txt = AirplayTxt.Parse(HomePodRaopTxt(), HomePodAirplayTxt());

        Assert.True(txt.SupportsAirPlay2);
        Assert.True(txt.SupportsTransientPairing);
        // sf=0x80404 → 0x80404 & 0x80 == 0（置位的是 bit2 / bit10 / bit19），不需要密码。
        Assert.False(txt.RequiresPassword);
        Assert.False(txt.HomeMembersOnly);       // acl=0
        Assert.Equal(0x80404UL, txt.StatusFlags);

        Assert.Equal("AudioAccessory6,1", txt.Model);
        Assert.Equal("HomePod（二代）", txt.ModelDisplayName);
        Assert.Equal(DeviceIconKind.HomePod, txt.IconKind);

        Assert.Equal(MetadataSupport.Text | MetadataSupport.Artwork | MetadataSupport.Progress, txt.Metadata);
        Assert.Equal(new[] { 0, 1, 2 }, txt.MetadataCodes);
        Assert.Equal(new[] { 0, 3, 5 }, txt.EncryptionTypes);
        Assert.Equal(new[] { 0, 1, 2, 3 }, txt.AudioCodecs);

        // 这台没报 sr/ch/ss，要落到缺省。
        Assert.Equal(44100, txt.SampleRate);
        Assert.Equal(2, txt.Channels);
        Assert.Equal(16, txt.BitsPerSample);

        Assert.Equal("UDP", txt.TransportProtocols);
        Assert.Equal("960.13.1", txt.SourceVersion);
        Assert.Equal("26.6", txt.OsVersion);
        Assert.Equal("65537", txt.VersionNumber);
        Assert.Equal("1", txt.VerificationVersion);
        Assert.Equal("1.1", txt.ProtocolVersion);
        Assert.Equal("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f", txt.PublicKey);
        Assert.Equal("true", txt.Raw["da"]);
    }

    [Fact]
    public void 乐播AppleTV3_2_被判成AirPlay1()
    {
        AirplayTxt txt = AirplayTxt.Parse(LebocastTxt());

        Assert.False(txt.SupportsAirPlay2);
        Assert.False(txt.SupportsTransientPairing);
        Assert.False(txt.RequiresPassword);     // sf=0x4 且 pw=false
        Assert.False(txt.HomeMembersOnly);
        Assert.Equal("AppleTV3,2", txt.Model);
        Assert.Equal(DeviceIconKind.AppleTv, txt.IconKind);
        Assert.Equal(44100, txt.SampleRate);
        Assert.Equal(2, txt.Channels);
        Assert.Equal(16, txt.BitsPerSample);
    }

    // ---------------------------------------------------------------- 各字段规则

    [Fact]
    public void 没有ft时全部能力为false()
    {
        AirplayTxt txt = AirplayTxt.Parse(new Dictionary<string, string> { ["am"] = "Shairport" });
        Assert.False(txt.SupportsAirPlay2);
        Assert.False(txt.SupportsTransientPairing);
        Assert.Equal(DeviceIconKind.ThirdPartySpeaker, txt.IconKind);
    }

    [Fact]
    public void features键是ft的后备()
    {
        AirplayTxt txt = AirplayTxt.Parse(new Dictionary<string, string>
        {
            ["features"] = "0x4A7FCA00,0x3C354BD0",
        });
        Assert.True(txt.SupportsAirPlay2);
    }

    [Fact]
    public void 只有bit38时_支持AP2但不支持瞬态配对()
    {
        // 高 32 位 0x40 = bit6 → 全局 bit38。
        AirplayTxt txt = AirplayTxt.Parse(new Dictionary<string, string> { ["ft"] = "0x4A7FCA00,0x40" });
        Assert.True(txt.SupportsAirPlay2);
        Assert.False(txt.SupportsTransientPairing);
    }

    [Fact]
    public void 只有bit43时_支持瞬态配对但不算AP2()
    {
        // 高 32 位 0x800 = bit11 → 全局 bit43。
        AirplayTxt txt = AirplayTxt.Parse(new Dictionary<string, string> { ["ft"] = "0x0,0x800" });
        Assert.False(txt.SupportsAirPlay2);
        Assert.True(txt.SupportsTransientPairing);
    }

    [Fact]
    public void acl为1时是仅限家庭成员()
    {
        AirplayTxt txt = AirplayTxt.Parse(
            new Dictionary<string, string> { ["ft"] = "0x0,0x10000" },
            new Dictionary<string, string> { ["acl"] = "1" });
        Assert.True(txt.HomeMembersOnly);
    }

    [Fact]
    public void sf的0x80位是密码位()
    {
        Assert.True(AirplayTxt.Parse(new Dictionary<string, string> { ["sf"] = "0x80" }).RequiresPassword);
        Assert.True(AirplayTxt.Parse(new Dictionary<string, string> { ["sf"] = "0x484" }).RequiresPassword);
        Assert.False(AirplayTxt.Parse(new Dictionary<string, string> { ["sf"] = "0x404" }).RequiresPassword);
    }

    [Fact]
    public void legacy的pw为true也算需要密码()
    {
        Assert.True(AirplayTxt.Parse(new Dictionary<string, string> { ["pw"] = "true" }).RequiresPassword);
        Assert.True(AirplayTxt.Parse(new Dictionary<string, string> { ["pw"] = "TRUE" }).RequiresPassword);
        Assert.False(AirplayTxt.Parse(new Dictionary<string, string> { ["pw"] = "false" }).RequiresPassword);
    }

    [Fact]
    public void 采样率等字段解析出0时回落缺省()
    {
        AirplayTxt txt = AirplayTxt.Parse(new Dictionary<string, string>
        {
            ["sr"] = "0",
            ["ch"] = "垃圾",
            ["ss"] = "24",
        });
        Assert.Equal(44100, txt.SampleRate);
        Assert.Equal(2, txt.Channels);
        Assert.Equal(24, txt.BitsPerSample);
    }

    [Fact]
    public void raop的字段优先于airplay的同名字段()
    {
        AirplayTxt txt = AirplayTxt.Parse(
            new Dictionary<string, string> { ["am"] = "AudioAccessory6,1" },
            new Dictionary<string, string> { ["am"] = "冒牌货", ["acl"] = "1" });
        Assert.Equal("AudioAccessory6,1", txt.Model);
        Assert.True(txt.HomeMembersOnly);
    }

    [Fact]
    public void TXT键大小写无关()
    {
        AirplayTxt txt = AirplayTxt.Parse(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["FT"] = "0x0,0x10000",
            ["AM"] = "AudioAccessory5,1",
        });
        Assert.True(txt.SupportsAirPlay2);
        Assert.Equal("HomePod mini", txt.ModelDisplayName);
        Assert.Equal(DeviceIconKind.HomePodMini, txt.IconKind);
    }

    [Fact]
    public void 相等性按TXT内容而不是字典引用()
    {
        AirplayTxt a = AirplayTxt.Parse(HomePodRaopTxt(), HomePodAirplayTxt());
        AirplayTxt b = AirplayTxt.Parse(HomePodRaopTxt(), HomePodAirplayTxt());
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());

        Dictionary<string, string> changed = HomePodRaopTxt();
        changed["vs"] = "999.0.0";
        Assert.NotEqual(a, AirplayTxt.Parse(changed, HomePodAirplayTxt()));
    }

    [Theory]
    [InlineData("AudioAccessory1,1", "HomePod（一代）", DeviceIconKind.HomePod)]
    [InlineData("AudioAccessory5,1", "HomePod mini", DeviceIconKind.HomePodMini)]
    [InlineData("AudioAccessory6,1", "HomePod（二代）", DeviceIconKind.HomePod)]
    [InlineData("AppleTV3,2", "Apple TV（AppleTV3,2）", DeviceIconKind.AppleTv)]
    [InlineData("AirPort10,115", "AirPort Express（AirPort10,115）", DeviceIconKind.AirPortExpress)]
    public void 机型映射(string model, string display, DeviceIconKind icon)
    {
        Assert.Equal(display, AirplayModel.DisplayName(model));
        Assert.Equal(icon, AirplayModel.IconKind(model));
    }

    [Theory]
    [InlineData("AudioAccessory6,1", "HomePod (2nd generation)")]
    [InlineData("AudioAccessory5,1", "HomePod mini")]
    [InlineData("AppleTV14,1", "Apple TV (AppleTV14,1)")]
    [InlineData(null, "Unknown Device")]
    public void 机型的英文显示名(string? model, string expected)
        => Assert.Equal(expected, AirplayModel.EnglishName(model));
}

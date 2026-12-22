using System.Text;
using HomePodCast.Core.Protocol;

namespace HomePodCast.Core.Tests.Protocol;

public class BplistTests
{
    [Fact]
    public void 往返_嵌套dict含全部支持的类型()
    {
        var map = new Dictionary<string, object?>
        {
            ["name"] = "Pod",
            ["audioFormat"] = 0x800L,
            ["latencyMax"] = 88200L,
            ["isMultiSelectAirPlay"] = true,
            ["groupContainsGroupLeader"] = false,
            ["initialVolume"] = -14.5,
            ["shk"] = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(),
            ["streams"] = new List<object?>
            {
                new Dictionary<string, object?>
                {
                    ["ct"] = 1L,
                    ["sr"] = 44100L,
                    ["audioMode"] = "default",
                    ["tags"] = new List<object?> { "a", "b" },
                },
            },
            ["empty"] = new Dictionary<string, object?>(),
        };

        byte[] bytes = Bplist.Write(map);
        Assert.Equal("bplist00", Encoding.ASCII.GetString(bytes, 0, 8));

        Dictionary<string, object?> back = Bplist.Read(bytes);
        AssertDeepEqual(map, back);
    }

    [Fact]
    public void bool必须是真bool_不能退化成整数()
    {
        byte[] bytes = Bplist.Write(new Dictionary<string, object?> { ["isMedia"] = true });
        Dictionary<string, object?> back = Bplist.Read(bytes);

        Assert.IsType<bool>(back["isMedia"]);
        Assert.True((bool)back["isMedia"]!);
        // 0x09 = true 的单字节标记，整份 body 里必须出现
        Assert.Contains((byte)0x09, bytes);
    }

    [Fact]
    public void 端口是整数_不是字符串()
    {
        byte[] bytes = Bplist.Write(new Dictionary<string, object?> { ["timingPort"] = 51234L });
        Dictionary<string, object?> back = Bplist.Read(bytes);

        Assert.IsType<long>(back["timingPort"]);
        Assert.Equal(51234, back.GetInt32("timingPort"));
    }

    [Fact]
    public void 超出int范围的整数仍是long()
    {
        var map = new Dictionary<string, object?> { ["big"] = 5_000_000_000L };
        Dictionary<string, object?> back = Bplist.Read(Bplist.Write(map));

        Assert.Equal(5_000_000_000L, back["big"]);
    }

    [Fact]
    public void 负数走八字节补码()
    {
        var map = new Dictionary<string, object?> { ["neg"] = -144L, ["negBig"] = -5_000_000_000L };
        Dictionary<string, object?> back = Bplist.Read(Bplist.Write(map));

        Assert.Equal(-144L, back["neg"]);
        Assert.Equal(-5_000_000_000L, back["negBig"]);
    }

    [Fact]
    public void 边界_超过255个对象时objectRef宽度自动升到两字节()
    {
        // 300 个键 + 300 个值 + 1 个 dict = 601 个对象 > 255
        var map = new Dictionary<string, object?>();
        for (int i = 0; i < 300; i++) map[$"key{i:D4}"] = (long)i;

        byte[] bytes = Bplist.Write(map);

        // trailer[7] 是 objectRefSize
        Assert.Equal(2, bytes[bytes.Length - 32 + 7]);
        Dictionary<string, object?> back = Bplist.Read(bytes);
        Assert.Equal(300, back.Count);
        Assert.Equal(299L, back["key0299"]);
    }

    [Fact]
    public void 边界_超过64KB时offset宽度自动升到四字节()
    {
        byte[] blob = new byte[70_000];
        for (int i = 0; i < blob.Length; i++) blob[i] = (byte)(i % 256);

        byte[] bytes = Bplist.Write(new Dictionary<string, object?> { ["blob"] = blob });

        // trailer[6] 是 offsetIntSize
        Assert.Equal(4, bytes[bytes.Length - 32 + 6]);
        Dictionary<string, object?> back = Bplist.Read(bytes);
        Assert.Equal<byte>(blob, (byte[])back["blob"]!);
    }

    [Fact]
    public void 边界_长度恰好十五的data走扩展长度形式()
    {
        // 低 4 位只能表示 0..14，长度 15 必须走 0x4F + int
        byte[] fifteen = new byte[15];
        byte[] fourteen = new byte[14];

        Assert.Equal<byte>(fifteen,
            (byte[])Bplist.Read(Bplist.Write(new Dictionary<string, object?> { ["d"] = fifteen }))["d"]!);
        Assert.Equal<byte>(fourteen,
            (byte[])Bplist.Read(Bplist.Write(new Dictionary<string, object?> { ["d"] = fourteen }))["d"]!);
    }

    [Fact]
    public void 非ASCII字符串走UTF16BE()
    {
        var map = new Dictionary<string, object?> { ["name"] = "客厅的 HomePod" };
        Dictionary<string, object?> back = Bplist.Read(Bplist.Write(map));

        Assert.Equal("客厅的 HomePod", back["name"]);
    }

    [Fact]
    public void 键按码点排序_与plistlib的sort_keys默认行为一致()
    {
        var map = new Dictionary<string, object?> { ["zz"] = 1L, ["aa"] = 2L, ["mm"] = 3L };
        byte[] bytes = Bplist.Write(map);

        // 顶层 dict 之后紧跟着三个键对象，按 aa < mm < zz 的顺序落盘
        string ascii = Encoding.ASCII.GetString(bytes);
        Assert.True(ascii.IndexOf("aa", StringComparison.Ordinal) < ascii.IndexOf("mm", StringComparison.Ordinal));
        Assert.True(ascii.IndexOf("mm", StringComparison.Ordinal) < ascii.IndexOf("zz", StringComparison.Ordinal));
    }

    [Fact]
    public void 真实的SETUP响应形状能读出端口()
    {
        // 模拟 HomePod 的 SETUP #2 响应：{"streams":[{"dataPort":n,"controlPort":m,"type":96}]}
        var response = new Dictionary<string, object?>
        {
            ["streams"] = new List<object?>
            {
                new Dictionary<string, object?>
                {
                    ["dataPort"] = 52345L,
                    ["controlPort"] = 52346L,
                    ["type"] = 96L,
                },
            },
            ["eventPort"] = 49152L,
        };

        Dictionary<string, object?> back = Bplist.Read(Bplist.Write(response));
        var streams = (List<object?>)back["streams"]!;
        var stream = (Dictionary<string, object?>)streams[0]!;

        Assert.Equal(49152, back.GetInt32OrDefault("eventPort", 0));
        Assert.Equal(0, back.GetInt32OrDefault("noSuchPort", 0));
        Assert.Equal(52345, stream.GetInt32("dataPort"));
        Assert.Equal(52346, stream.GetInt32("controlPort"));
    }

    [Fact]
    public void initialVolume是real不是百分比()
    {
        var info = new Dictionary<string, object?> { ["initialVolume"] = -14.5 };
        Dictionary<string, object?> back = Bplist.Read(Bplist.Write(info));

        Assert.Equal(-14.5, back.GetDoubleOrNull("initialVolume"));
        Assert.Null(back.GetDoubleOrNull("missing"));
    }

    [Fact]
    public void 坏输入一律抛BplistException()
    {
        Assert.Throws<BplistException>(() => Bplist.Read("not a plist at all"u8.ToArray()));
        Assert.Throws<BplistException>(() => Bplist.Read([1, 2, 3]));
    }

    [Fact]
    public void 不支持的类型明确报错而不是静默写坏()
    {
        Assert.Throws<NotSupportedException>(() =>
            Bplist.Write(new Dictionary<string, object?> { ["x"] = new object() }));
    }

    private static void AssertDeepEqual(object? expected, object? actual)
    {
        switch (expected)
        {
            case byte[] eb:
                Assert.Equal<byte>(eb, Assert.IsType<byte[]>(actual));
                break;
            case IReadOnlyDictionary<string, object?> ed:
                var ad = Assert.IsType<Dictionary<string, object?>>(actual);
                Assert.Equal(ed.Count, ad.Count);
                foreach ((string key, object? value) in ed)
                {
                    Assert.True(ad.ContainsKey(key), $"缺少键 {key}");
                    AssertDeepEqual(value, ad[key]);
                }
                break;
            case List<object?> el:
                var al = Assert.IsType<List<object?>>(actual);
                Assert.Equal(el.Count, al.Count);
                for (int i = 0; i < el.Count; i++) AssertDeepEqual(el[i], al[i]);
                break;
            default:
                Assert.Equal(expected, actual);
                break;
        }
    }
}

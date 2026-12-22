using HomePodCast.Core.Protocol;

namespace HomePodCast.Core.Tests.Protocol;

/// <summary>
/// 用**真机产的 bplist** 喂我们自己写的解析器。
///
/// 素材来自 2026-09-06 对 HomePod 2 代（<c>woshi.local</c>）的参考抓包
/// <c>tools/probe/captures/20260906-231900-REFERENCE/</c>，是 Apple 自己序列化出来的字节，
/// 不是我们的往返测试能覆盖的东西 —— 往返只能证明"自己写的自己读得回来"。
///
/// 这个 <c>/info</c> 响应正好把 bplist 的类型面覆盖了个遍：27 个键、嵌套 dict、
/// 整数数组、32 字节 data、float、bool，以及一个 <b>非 ASCII 字符串</b>（房间名"卧室"，
/// bplist 里用 UTF-16BE 存，marker 0x6X）—— 只支持 ASCII 的解析器会在这里挂掉或读出乱码。
/// </summary>
public class RealDeviceBplistTests
{
    private static byte[] Load(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", name));

    [Fact]
    public void 解析真机的_info_响应()
    {
        Dictionary<string, object?> info = Bplist.Read(Load("info-plaintext.bin"));

        Assert.Equal(27, info.Count);
        Assert.Equal("AudioAccessory6,1", info["model"]);
        Assert.Equal("02:00:00:AA:BB:01", info["deviceID"]);
        Assert.Equal("960.13.1", info["sourceVersion"]);
        Assert.Equal("23L773", info["osBuildVersion"]);
        Assert.Equal("1.1", info["protocolVersion"]);

        // 非 ASCII：房间名"卧室"，bplist 里是 UTF-16BE
        Assert.Equal("卧室", info["name"]);

        // 大整数：features 是 64 位位图，超出 int32
        Assert.Equal(0x3C354BD04A7FCA00L, Assert.IsType<long>(info["features"]));
        Assert.Equal(0x80404L, Assert.IsType<long>(info["statusFlags"]));

        // 浮点：initialVolume 是 dBFS，不是 0..1 的比例
        Assert.Equal(-15.0, Assert.IsType<double>(info["initialVolume"]), 6);

        // bool 两个方向都要能读对
        Assert.True(Assert.IsType<bool>(info["hasUDPMirroringSupport"]));
        Assert.False(Assert.IsType<bool>(info["canRecordScreenStream"]));

        // data：32 字节公钥
        Assert.Equal(32, Assert.IsType<byte[]>(info["pk"]).Length);

        // 嵌套 dict + 里面的大整数
        var formats = Assert.IsType<Dictionary<string, object?>>(info["supportedFormats"]);
        Assert.Equal(4, formats.Count);
        Assert.Equal(4398080065536L, Assert.IsType<long>(formats["lowLatencyAudioStream"]));

        // 嵌套 dict + 整数数组
        var extended = Assert.IsType<Dictionary<string, object?>>(info["supportedAudioFormatsExtended"]);
        var bufferStream = Assert.IsType<List<object?>>(extended["bufferStream"]);
        Assert.Equal(31, bufferStream.Count);
        Assert.All(bufferStream, v => Assert.IsType<long>(v));
    }

    /// <summary>SETUP #1 的响应只有 <c>eventPort</c> 一个键 —— 真机实测如此。</summary>
    [Fact]
    public void 解析真机的_SETUP1_响应()
    {
        Dictionary<string, object?> response = Bplist.Read(Load("setup1-response.bin"));

        Assert.Single(response);
        Assert.Equal(49193, response.GetInt32("eventPort"));
    }

    /// <summary>
    /// SETUP #2 的响应里 <c>streams[0]</c> 除了两个端口，还多一个
    /// <c>arrivalToRenderLatencyMs</c>（真机 85）—— 值得读出来给诊断面板。
    /// </summary>
    [Fact]
    public void 解析真机的_SETUP2_响应()
    {
        Dictionary<string, object?> response = Bplist.Read(Load("setup2-response.bin"));

        var streams = Assert.IsType<List<object?>>(response["streams"]);
        var stream = Assert.IsType<Dictionary<string, object?>>(Assert.Single(streams));

        Assert.Equal(51867, stream.GetInt32("dataPort"));
        Assert.Equal(62499, stream.GetInt32("controlPort"));
        Assert.Equal(85, stream.GetInt32("arrivalToRenderLatencyMs"));
        Assert.Equal(96, stream.GetInt32("type"));   // 0x60，RTP 动态负载类型
    }

    /// <summary>
    /// 我们写出去的 bplist 再由我们读回来必须完全一致 —— 这条与上面三条互补：
    /// 上面证明"读得懂 Apple 写的"，这条证明"写出去的自洽"。
    /// 两边都过，才说明写出去的东西 Apple 也读得懂。
    /// </summary>
    [Fact]
    public void 我们写的_SETUP_body_能被自己读回()
    {
        var setup2 = new Dictionary<string, object?>
        {
            ["streams"] = new List<object?>
            {
                new Dictionary<string, object?>
                {
                    ["audioFormat"] = 0x800,
                    ["audioMode"] = "default",
                    ["controlPort"] = 62499,
                    ["ct"] = 1,
                    ["isMedia"] = true,
                    ["latencyMax"] = 88200,
                    ["latencyMin"] = 11025,
                    ["shk"] = new byte[32],
                    ["spf"] = 352,
                    ["sr"] = 44100,
                    ["type"] = 0x60,
                    ["supportsDynamicStreamID"] = false,
                    ["streamConnectionID"] = 305419896,
                },
            },
        };

        Dictionary<string, object?> roundTrip = Bplist.Read(Bplist.Write(setup2));
        var stream = Assert.IsType<Dictionary<string, object?>>(
            Assert.Single(Assert.IsType<List<object?>>(roundTrip["streams"])));

        Assert.Equal(2048, stream.GetInt32("audioFormat"));
        Assert.Equal(352, stream.GetInt32("spf"));
        Assert.Equal(44100, stream.GetInt32("sr"));
        Assert.Equal(96, stream.GetInt32("type"));
        Assert.Equal(32, Assert.IsType<byte[]>(stream["shk"]).Length);
        Assert.True(Assert.IsType<bool>(stream["isMedia"]));
        Assert.False(Assert.IsType<bool>(stream["supportsDynamicStreamID"]));
        Assert.Equal("default", stream["audioMode"]);
    }
}

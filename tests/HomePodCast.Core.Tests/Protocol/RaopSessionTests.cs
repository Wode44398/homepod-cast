using HomePodCast.Core.Crypto;
using HomePodCast.Core.Protocol;

namespace HomePodCast.Core.Tests.Protocol;

/// <summary>
/// 建链本身要真设备才能验（那部分靠 <c>tools/</c> 下的手动脚本），
/// 这里覆盖能纯逻辑验证的部分：音量映射、SETUP body 的键与类型、Close 的幂等。
/// </summary>
public class RaopSessionTests
{
    private static RaopSession Make() =>
        new(new RaopSessionOptions { Host = "192.0.2.1", DeviceName = "Pod" });

    // ---------------------------------------------------------------- 音量

    [Theory]
    [InlineData(0, -144.0)]     // 0% 是特判，不是线性延长线上的点
    [InlineData(1, -29.7)]
    [InlineData(50, -15.0)]
    [InlineData(100, 0.0)]
    public void 百分比映射到dBFS(int percent, double expected) =>
        Assert.Equal(expected, RaopSession.PercentToDbfs(percent), 6);

    [Fact]
    public void 音量越界直接拒绝()
    {
        using RaopSession session = Make();
        Assert.Throws<ArgumentOutOfRangeException>(() => session.SetVolume(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.SetVolume(101));
    }

    [Theory]
    [InlineData(-144.0, 0)]
    [InlineData(-30.0, 0)]
    [InlineData(-15.0, 50)]
    [InlineData(0.0, 100)]
    public void dBFS反算回百分比(double dbfs, int expected) =>
        Assert.Equal(expected, RaopSession.DbfsToPercent(dbfs));

    // ---------------------------------------------------------------- SETUP body

    [Fact]
    public void SETUP1的十五个键与类型()
    {
        using RaopSession session = Make();
        Dictionary<string, object?> body = session.BuildSetup1Body(51234);

        Assert.Equal(15, body.Count);

        // 类型必须对：端口是整数，四个 bool 是真 bool（§E1）
        Assert.IsType<long>(body["timingPort"]);
        Assert.Equal(51234L, body["timingPort"]);
        Assert.IsType<bool>(body["isMultiSelectAirPlay"]);
        Assert.IsType<bool>(body["groupContainsGroupLeader"]);
        Assert.IsType<bool>(body["senderSupportsRelay"]);
        Assert.IsType<bool>(body["statsCollectionEnabled"]);
        Assert.True((bool)body["isMultiSelectAirPlay"]!);
        Assert.False((bool)body["groupContainsGroupLeader"]!);

        Assert.Equal("NTP", body["timingProtocol"]);
        Assert.Equal("iPhone14,3", body["model"]);
        Assert.Equal("iPhone OS", body["osName"]);
        Assert.Equal("16.5", body["osVersion"]);
        Assert.Equal("20F66", body["osBuildVersion"]);
        Assert.Equal("690.7.1", body["sourceVersion"]);
        Assert.Equal("Pod", body["name"]);
        Assert.Equal(body["deviceID"], body["macAddress"]); // 两个键同值

        // sessionUUID 是带连字符的大写 UUID
        string uuid = Assert.IsType<string>(body["sessionUUID"]);
        Assert.Matches("^[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}$", uuid);

        // 整份 body 能编成 bplist 再读回来
        Dictionary<string, object?> back = Bplist.Read(Bplist.Write(body));
        Assert.Equal(51234, back.GetInt32("timingPort"));
        Assert.True((bool)back["isMultiSelectAirPlay"]!);
    }

    [Fact]
    public void SETUP2的十三个键与类型()
    {
        using RaopSession session = Make();
        byte[] shk = new byte[32];
        Dictionary<string, object?> body = session.BuildSetup2Body(shk, 52000, 0xDEADBEEF);

        var streams = Assert.IsType<List<object?>>(body["streams"]);
        var stream = Assert.IsType<Dictionary<string, object?>>(streams[0]);

        Assert.Equal(13, stream.Count);
        Assert.Equal(0x800L, stream["audioFormat"]);   // 裸 PCM 44100/16/2
        Assert.Equal(1L, stream["ct"]);                // ct=1 ⇒ 不用实现 ALAC
        Assert.Equal(352L, stream["spf"]);
        Assert.Equal(44100L, stream["sr"]);
        Assert.Equal(0x60L, stream["type"]);
        Assert.Equal(88200L, stream["latencyMax"]);
        Assert.Equal(11025L, stream["latencyMin"]);
        Assert.Equal(52000L, stream["controlPort"]);
        Assert.Equal(0xDEADBEEFL, stream["streamConnectionID"]);
        Assert.Equal("default", stream["audioMode"]);
        Assert.IsType<bool>(stream["isMedia"]);
        Assert.IsType<bool>(stream["supportsDynamicStreamID"]);

        // shk 必须以 data 形式、恰好 32 字节落进 bplist
        byte[] declared = Assert.IsType<byte[]>(stream["shk"]);
        Assert.Equal(32, declared.Length);

        Dictionary<string, object?> back = Bplist.Read(Bplist.Write(body));
        var backStream = (Dictionary<string, object?>)((List<object?>)back["streams"]!)[0]!;
        Assert.Equal<byte>(shk, (byte[])backStream["shk"]!);
    }

    [Fact]
    public void SETUP2拒绝非三十二字节的shk()
    {
        using RaopSession session = Make();
        Assert.Throws<ArgumentException>(() => session.BuildSetup2Body(new byte[64], 1, 1));
    }

    [Fact]
    public void shk就是Events_Write密钥且正好三十二字节()
    {
        // 这一步是"连上了没声音"的高危点：HKDF 直接要 32 字节，不要"先取 64 再截断"
        byte[] ikm = new byte[64];
        byte[] shk = HkdfSha512.Derive(ikm, HkdfSha512.EventsSalt, HkdfSha512.EventsWriteInfo);

        Assert.Equal(HapCrypto.KeySize, shk.Length);
        // HKDF-Expand 的构造保证「64 字节输出的前 32」≡「直接要 32 字节」
        byte[] sixtyFour = HkdfSha512.Derive(ikm, HkdfSha512.EventsSalt, HkdfSha512.EventsWriteInfo, 64);
        Assert.Equal<byte>(shk, sixtyFour[..32]);
    }

    // ---------------------------------------------------------------- 生命周期

    [Fact]
    public void 初始状态是Idle()
    {
        using RaopSession session = Make();
        Assert.Equal(RaopSessionState.Idle, session.State);
    }

    [Fact]
    public void Close是幂等的_重复调用不抛()
    {
        var session = Make();
        var states = new List<RaopSessionState>();
        session.StateChanged += (_, e) => states.Add(e.State);

        session.Close();
        session.Close();
        session.Dispose();

        Assert.Equal(RaopSessionState.Closed, session.State);
        Assert.Equal([RaopSessionState.Closed], states); // 只发一次事件
    }

    [Fact]
    public void 没建链时推流会明确报错而不是空指针()
    {
        using RaopSession session = Make();
        Assert.Throws<InvalidOperationException>(() => session.SendPcm(new byte[1408]));
        Assert.Throws<InvalidOperationException>(() => session.SendSilence());
        Assert.Throws<InvalidOperationException>(() => session.BeginStreaming());
    }

    [Fact]
    public void 默认延迟是66150且可配置()
    {
        Assert.Equal(66150L, new RaopSessionOptions { Host = "x" }.Latency);
        Assert.Equal(11025L, new RaopSessionOptions { Host = "x", Latency = 11025 }.Latency);
    }
}

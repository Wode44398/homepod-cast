using HomePodCast.Audio.Capture;

namespace HomePodCast.Audio.Tests.Capture;

/// <summary>
/// 音量补偿的判定逻辑。里面的数字都是真机上量出来的那几种端点（见 EndpointVolumeState.CanCompensate 的注释）。
/// </summary>
public sealed class EndpointVolumeStateTests
{
    [Fact]
    public void 软件音量_削多少就补多少()
    {
        // 显示器（NVIDIA HDMI）：音量软件做、静音硬件做。Windows 音量 50% = −10.51 dB
        var s = new EndpointVolumeState(LevelDb: -10.51f, MinDb: -96f, Scalar: 0.5f, Muted: true, HardwareSupport: 0x2);

        Assert.True(s.CanCompensate);
        Assert.Equal(10.51f, s.CompensationDb, 3);
    }

    [Fact]
    public void 音量拉满_不用补()
    {
        var s = new EndpointVolumeState(0f, -96f, 1f, Muted: true, HardwareSupport: 0x2);

        Assert.True(s.CanCompensate);
        Assert.Equal(0f, s.CompensationDb);
    }

    [Fact]
    public void 硬件音量_采到的本来就是原始电平_不补()
    {
        // 蓝牙耳机：音量 37%（−14.72 dB）时 loopback 仍是原始电平
        var s = new EndpointVolumeState(-14.72f, -63.5f, 0.37f, Muted: false, HardwareSupport: 0x3);

        Assert.True(s.CanCompensate);
        Assert.Equal(0f, s.CompensationDb);
    }

    [Fact]
    public void 软件静音不影响判定()
    {
        // 虚拟声卡：软件静音，实测静音时 loopback 电平与不静音时一样
        var s = new EndpointVolumeState(0f, -96f, 1f, Muted: true, HardwareSupport: 0x0);

        Assert.True(s.CanCompensate);
        Assert.Equal(0f, s.CompensationDb);
    }

    [Fact]
    public void 音量拉到零_仍然补得回来()
    {
        // 0% = −96 dB，float32 里信号还在
        var s = new EndpointVolumeState(-96f, -96f, 0f, Muted: false, HardwareSupport: 0x2);

        Assert.True(s.CanCompensate);
        Assert.Equal(96f, s.CompensationDb);
    }

    [Fact]
    public void 要补的量超过上限就不补()
    {
        var s = new EndpointVolumeState(-120f, -120f, 0f, Muted: false, HardwareSupport: 0x0);

        Assert.False(s.CanCompensate);
    }
}

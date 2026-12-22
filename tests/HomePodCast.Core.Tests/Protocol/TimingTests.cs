using HomePodCast.Core.Protocol;

namespace HomePodCast.Core.Tests.Protocol;

public class TimingTests
{
    [Theory]
    [InlineData(1UL << 32, 44100L)]
    [InlineData((2UL << 32) | (1UL << 31), 110250L)]
    [InlineData(0UL, 0L)]
    public void ntp2ts_基准值(ulong ntp, long expected) =>
        Assert.Equal(expected, Timing.Ntp2Ts(ntp, 44100));

    [Theory]
    [InlineData(44100L, 1UL << 32)]
    [InlineData(0L, 0UL)]
    public void ts2ntp_基准值(long ts, ulong expected) =>
        Assert.Equal(expected, Timing.Ts2Ntp(ts, 44100));

    [Fact]
    public void ntp2ts_中间值超过long_必须用128位算()
    {
        // 2026 年的 NTP 秒约 0x8C4xxxxx，(ntp >> 16) * 44100 ≈ 2^63.4 —— 用 long 会翻负。
        // 这里直接取一个高位置满的 NTP：秒 = 0xF0000000，小数 = 0。
        ulong ntp = 0xF000_0000UL << 32;
        long ts = Timing.Ntp2Ts(ntp, 44100);

        Assert.True(ts > 0, $"溢出了：得到 {ts}（用 long 做中间值就会是负数）");
        Assert.Equal((long)(ulong)((((UInt128)ntp >> 16) * 44100) >> 16), ts);
    }

    [Fact]
    public void 真实时刻不溢出()
    {
        ulong now = Timing.NtpNow();
        long ts = Timing.Ntp2Ts(now, 44100);

        Assert.True(ts > 0, $"当前时刻换算出负的时间戳：{ts}");
        // 2026 年距 1900 年约 126 年，×44100 Hz ≈ 1.75e14
        Assert.InRange(ts, 1.6e14, 2.0e14);
    }

    [Theory]
    [InlineData(44100L)]
    [InlineData(48000L)]
    [InlineData(11025L)]
    public void 往返误差不超过一个采样(long rate)
    {
        // 最后那个是**真实量级**的 start_ts（2026 年约 1.75e14）：
        // (ts << 16) 到 1.15e19，已经逼近 ulong 上限，只有 128 位中间值才不会翻车
        long realistic = Timing.Ntp2Ts(Timing.NtpNow(), rate);
        foreach (long ts in new long[] { 0, 1, 352, 66150, 123456789, 1L << 40, realistic })
        {
            long back = Timing.Ntp2Ts(Timing.Ts2Ntp(ts, rate), rate);
            Assert.True(Math.Abs(back - ts) <= 1, $"rate={rate} ts={ts} 回来是 {back}");
        }
    }

    [Fact]
    public void microsToNtp_秒与小数部分()
    {
        ulong half = Timing.MicrosToNtp(500_000);
        Assert.Equal((uint)Timing.NtpEpochOffset, Timing.NtpSeconds(half));
        Assert.Equal(0x80000000u, Timing.NtpFraction(half));

        ulong quarterPastOne = Timing.MicrosToNtp(1_250_000);
        Assert.Equal((uint)(Timing.NtpEpochOffset + 1), Timing.NtpSeconds(quarterPastOne));
        Assert.Equal(0x40000000u, Timing.NtpFraction(quarterPastOne));
    }

    [Fact]
    public void ntpNow的秒部分与系统时钟一致()
    {
        long unixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        uint seconds = Timing.NtpSeconds(Timing.NtpNow());

        Assert.True(Math.Abs((long)seconds - (unixSeconds + (long)Timing.NtpEpochOffset)) <= 1);
    }

    [Fact]
    public void 采样率必须为正()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Timing.Ntp2Ts(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Timing.Ts2Ntp(1, -1));
    }
}

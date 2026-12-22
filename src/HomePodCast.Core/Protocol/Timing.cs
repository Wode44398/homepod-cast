namespace HomePodCast.Core.Protocol;

/// <summary>
/// NTP 时刻与 RTP 时间戳的换算（修正表 §G1/§G2，对应 pyatv <c>raop/timing.py</c>）。
///
/// NTP 这里指 64 位定点：高 32 位 = 1900 纪元的秒，低 32 位 = 秒的小数部分。
/// 一律用 <see cref="ulong"/> 表示 —— 2026 年的秒数是 0x8Cxxxxxx，左移 32 位后
/// 最高位是 1，用 <c>long</c> 存会变成负数，之后每一处移位都错。
/// </summary>
public static class Timing
{
    /// <summary>1900-01-01 到 1970-01-01 的秒差（2208988800）。</summary>
    public const ulong NtpEpochOffset = 0x83AA7E80UL;

    /// <summary>AirPlay 音频固定 44100 Hz。</summary>
    public const long AudioSampleRate = 44100;

    /// <summary>进程起来那一刻的 UNIX 微秒（取一次），之后只靠单调时钟往前走。</summary>
    private static readonly long BaseMicros =
        (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMicrosecond;

    private static readonly long BaseTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>
    /// 当前 UNIX 微秒 —— <b>单调时钟</b>：进程启动时对一次系统时间，之后全靠 QPC 累加。
    ///
    /// 为什么不直接读 <see cref="DateTime.UtcNow"/>：我们是这条链路的时间主，HomePod 靠
    /// timing 应答持续拟合我们的时钟、按 sync 包里的映射决定每一帧什么时候出声。
    /// 系统时间会被 Windows 校时拨动（步进或几百 ppm 的慢调），拨一下 HomePod 那头就得
    /// 跟着追，表现是偶发的断续或延迟漂移；而漂移环（发了多少帧 vs 该发多少帧）用的是 QPC，
    /// 两个时钟不是同一个，校时慢调期间环路会去补一个并不存在的误差。
    /// 统一成 QPC 之后，时间轴、timing 应答、漂移环看到的是同一只表。
    ///
    /// 绝对值只在进程启动时对过一次表，之后与系统时间的偏差不影响任何东西：
    /// 接收端只关心我们的时钟**自洽**，不关心它是不是真的 UTC。
    /// </summary>
    public static long MicrosNow() =>
        BaseMicros
        + System.Diagnostics.Stopwatch.GetElapsedTime(BaseTimestamp).Ticks / TimeSpan.TicksPerMicrosecond;

    /// <summary>当前时刻换算成 44100 Hz 的帧计数（与 <see cref="Ntp2Ts"/> 同一口径）。</summary>
    public static long NowTs() => Ntp2Ts(NtpNow(), AudioSampleRate);

    /// <summary>UNIX 微秒 → NTP 64 位定点。</summary>
    public static ulong MicrosToNtp(long micros)
    {
        long seconds = micros >= 0
            ? micros / 1_000_000
            : (micros - 999_999) / 1_000_000; // 向下取整，对齐 Python 的 //
        long frac = micros - seconds * 1_000_000;
        // (frac << 32) 最大约 4.3e15，long 装得下；整除与 pyatv 的 int() 截断一致
        ulong fraction = (ulong)((frac << 32) / 1_000_000);
        return (((ulong)seconds + NtpEpochOffset) << 32) | fraction;
    }

    /// <summary>当前 NTP 时刻。</summary>
    public static ulong NtpNow() => MicrosToNtp(MicrosNow());

    public static uint NtpSeconds(ulong ntp) => (uint)(ntp >> 32);

    public static uint NtpFraction(ulong ntp) => (uint)(ntp & 0xFFFFFFFFUL);

    /// <summary>
    /// NTP → RTP 时间戳：<c>((ntp &gt;&gt; 16) * rate) &gt;&gt; 16</c>。
    ///
    /// **必须用 128 位中间值**：<c>ntp &gt;&gt; 16</c> 约 2^48，乘 44100 后约 2^63.4，
    /// 用 <c>long</c> 会溢出成负数（修正表 §G2 / 必改清单第 9 条）。
    /// </summary>
    public static long Ntp2Ts(ulong ntp, long rate)
    {
        if (rate <= 0) throw new ArgumentOutOfRangeException(nameof(rate), Msg.T("采样率必须为正", "The sample rate must be positive"));
        UInt128 wide = ((UInt128)ntp >> 16) * (ulong)rate;
        return (long)(ulong)(wide >> 16);
    }

    /// <summary>
    /// RTP 时间戳 → NTP：<c>((ts &lt;&lt; 16) / rate) &lt;&lt; 16</c>，除法向零截断。
    /// sync 包里的 NTP 字段就是 <c>Ts2Ntp(head_ts, 44100)</c>，不是 <c>NtpNow()</c>（§G7）。
    /// </summary>
    public static ulong Ts2Ntp(long ts, long rate)
    {
        if (rate <= 0) throw new ArgumentOutOfRangeException(nameof(rate), Msg.T("采样率必须为正", "The sample rate must be positive"));
        UInt128 wide = ((UInt128)(ulong)ts << 16) / (ulong)rate;
        return (ulong)(wide << 16);
    }
}

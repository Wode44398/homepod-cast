using HomePodCast.Audio.Dsp;
using Xunit.Abstractions;

namespace HomePodCast.Audio.Tests.Dsp;

/// <summary>
/// 漂移环。全部是纯仿真，不需要真机——被控对象是一个纯积分器 <c>dq/dt = fs·(ε − trim)</c>，
/// 这在数学上就是真实系统，仿真结果可以直接当验收。
/// </summary>
public sealed class DriftControllerTests(ITestOutputHelper output)
{
    private const double Fs = 44100.0;
    private const double T = 352.0 / Fs;          // 控制周期 = 一个包 = 7.982 ms
    private const double Target = 4410.0;         // 100 ms

    private sealed record SimResult(
        double FinalQueue, double MinQueue, double MaxQueue,
        double FinalTrimPpm, double MeanSteadyTrimPpm,
        double MaxSlewPpmPerSec, double SteadyPeakToPeakMs);

    /// <summary>
    /// 一小时闭环仿真。<paramref name="stepAtSec"/> 之前 ε = 0，之后 ε = <paramref name="epsPpm"/>
    /// ——这是最狠的输入（阶跃），比真实的缓慢温漂难对付得多。
    /// </summary>
    private static SimResult Simulate(double epsPpm, double durationSec = 3600.0,
                                      double stepAtSec = 600.0, double queueJitterFrames = 0.0,
                                      int seed = 1)
    {
        var pi = new DriftController(48000) { TargetFrames = Target };
        double q = Target;
        pi.Prime(q);

        double trim = 0.0, prevTrim = 0.0, maxSlew = 0.0;
        double mn = q, mx = q, steadyMin = double.MaxValue, steadyMax = double.MinValue;
        var rng = new Random(seed);
        int steps = (int)(durationSec / T);
        double trimSum = 0.0;
        int trimCount = 0;

        for (int i = 0; i < steps; i++)
        {
            double t = i * T;
            double eps = (t < stepAtSec ? 0.0 : epsPpm) * 1e-6;
            q += Fs * T * (eps - trim * 1e-6);

            double measured = q;
            if (queueJitterFrames > 0)
                measured += (rng.NextDouble() * 2.0 - 1.0) * queueJitterFrames * 1.732;  // 均匀→指定 RMS

            prevTrim = trim;
            trim = pi.Update(measured, T);
            maxSlew = Math.Max(maxSlew, Math.Abs(trim - prevTrim) / T);

            if (t > stepAtSec + 300.0)
            {
                mn = Math.Min(mn, q); mx = Math.Max(mx, q);
                steadyMin = Math.Min(steadyMin, q); steadyMax = Math.Max(steadyMax, q);
                trimSum += trim; trimCount++;
            }
            else { mn = Math.Min(mn, q); mx = Math.Max(mx, q); }
        }
        return new SimResult(q, mn, mx, trim,
            trimCount > 0 ? trimSum / trimCount : trim, maxSlew,
            (steadyMax - steadyMin) * 1000.0 / Fs);
    }

    /// <summary>规格 §4.3 的长跑断言：稳态水位、trim 收敛、斜率限。</summary>
    [Theory]
    [InlineData(-100.0)]
    [InlineData(-50.0)]
    [InlineData(0.0)]
    [InlineData(50.0)]
    [InlineData(100.0)]
    public void OneHourSimulation_ConvergesWithoutOscillation(double epsPpm)
    {
        var r = Simulate(epsPpm);
        output.WriteLine($"ε {epsPpm,+7:F1} ppm → trim {r.FinalTrimPpm,+8:F3} ppm | " +
                         $"队列 {r.MinQueue,7:F1}…{r.MaxQueue,7:F1} 帧 (目标 {Target}) | " +
                         $"稳态波动 {r.SteadyPeakToPeakMs:F3} ms | 最大斜率 {r.MaxSlewPpmPerSec:F2} ppm/s");

        Assert.True(Math.Abs(r.FinalQueue - Target) < 100.0,
            $"稳态队列偏差 {r.FinalQueue - Target:F1} 帧");
        Assert.True(Math.Abs(r.FinalTrimPpm - epsPpm) < 1.0,
            $"trim {r.FinalTrimPpm} 未收敛到 ε {epsPpm}");
        Assert.True(r.MaxSlewPpmPerSec <= 20.0 * 1.001,
            $"斜率 {r.MaxSlewPpmPerSec} ppm/s 超过 20 ppm/s 限制");
        Assert.True(r.SteadyPeakToPeakMs < 1.0, $"稳态波动 {r.SteadyPeakToPeakMs} ms —— 疑似振荡");
    }

    /// <summary>任务书点名的场景：+50 ppm，水位收敛且不振荡。</summary>
    [Fact]
    public void Plus50Ppm_SettlesMonotonicallyWithoutRinging()
    {
        var pi = new DriftController(48000) { TargetFrames = Target };
        double q = Target;
        pi.Prime(q);

        const double eps = 50e-6;
        double trim = 0.0;
        var queue = new List<double>();
        int steps = (int)(1800.0 / T);
        for (int i = 0; i < steps; i++)
        {
            q += Fs * T * (eps - trim * 1e-6);
            trim = pi.Update(q, T);
            queue.Add(q);
        }

        double peak = queue.Max(), settle = queue[^1];
        // 振荡的判据：稳态后队列不能反复穿越目标值。临界阻尼下最多穿越一次。
        int crossings = 0;
        bool above = queue[(int)(400.0 / T)] > Target;
        for (int i = (int)(400.0 / T); i < queue.Count; i++)
        {
            bool nowAbove = queue[i] > Target;
            if (nowAbove != above) { crossings++; above = nowAbove; }
        }

        output.WriteLine($"+50 ppm：峰值 {peak:F1} 帧（+{(peak - Target) * 1000 / Fs:F2} ms），" +
                         $"30 分钟后 {settle:F1} 帧，trim {trim:F3} ppm，400 s 后穿越目标 {crossings} 次");
        Assert.True(peak - Target < 50.0, $"超调 {peak - Target:F1} 帧过大");
        Assert.True(crossings <= 1, $"穿越 {crossings} 次 —— 在振荡");
        Assert.Equal(50.0, trim, 2);
    }

    /// <summary>
    /// 队列测量带抖动（真实 pacer 的调度抖动）时环路仍然稳。
    /// <para>注意断言的是稳态<b>平均</b> trim，不是最后一拍的瞬时值：3 ms RMS 抖动
    /// = 132 帧，经 EWMA（τ=2 s，控制周期 8 ms，≈250 拍）压到 8.4 帧，
    /// 乘 Kp = 1.42e−6 仍有约 ±12 ppm 的瞬时 trim 噪声。瞬时值一个 σ 就能偏 12 ppm，
    /// 拿它做断言只是在测随机数种子。</para>
    /// </summary>
    [Fact]
    public void SurvivesQueueMeasurementJitter()
    {
        var r = Simulate(80.0, queueJitterFrames: 3.0 * Fs / 1000.0);   // 3 ms RMS 抖动
        output.WriteLine($"ε +80 ppm + 3 ms RMS 队列抖动 → 稳态平均 trim {r.MeanSteadyTrimPpm:F2} ppm " +
                         $"(末拍瞬时 {r.FinalTrimPpm:F2})，队列 {r.MinQueue:F1}…{r.MaxQueue:F1}");
        Assert.True(Math.Abs(r.MeanSteadyTrimPpm - 80.0) < 3.0,
            $"稳态平均 trim {r.MeanSteadyTrimPpm} ppm 偏离 ε=80");
        Assert.True(Math.Abs(r.FinalQueue - Target) < 150.0);
        Assert.True(r.MaxSlewPpmPerSec <= 20.0 * 1.001);
    }

    /// <summary>anti-windup：ε 超出限幅范围时 trim 饱和在 500 ppm，恢复后要能很快回到正确值。</summary>
    [Fact]
    public void AntiWindup_RecoversQuicklyAfterSaturation()
    {
        var pi = new DriftController(48000) { TargetFrames = Target };
        double q = Target;
        pi.Prime(q);

        double trim = 0.0;
        // 阶段一：ε = 5000 ppm（远超限幅），跑 300 s
        for (int i = 0; i < (int)(300.0 / T); i++)
        {
            q += Fs * T * (5000e-6 - trim * 1e-6);
            trim = pi.Update(q, T);
        }
        double saturated = trim;
        double windupIntegral = pi.IntegratorState;

        // 阶段二：ε 回到 +30 ppm，队列由上层拼接兜底拉回目标（模拟 §3.5 的一次性再居中）
        q = Target;
        for (int i = 0; i < (int)(600.0 / T); i++)
        {
            q += Fs * T * (30e-6 - trim * 1e-6);
            trim = pi.Update(q, T);
        }

        output.WriteLine($"饱和阶段 trim {saturated:F1} ppm（限幅 500），积分器 {windupIntegral:E2}；" +
                         $"恢复 600 s 后 trim {trim:F2} ppm（应 ≈ 30）");
        Assert.Equal(500.0, saturated, 3);
        Assert.True(Math.Abs(trim - 30.0) < 2.0, $"恢复后 trim {trim} ppm");
    }

    [Fact]
    public void Freeze_StopsIntegratorAndTrim()
    {
        var pi = new DriftController(48000) { TargetFrames = Target };
        pi.Prime(Target);
        for (int i = 0; i < 500; i++) pi.Update(Target + 500.0, T);
        double before = pi.TrimPpm;
        double integral = pi.IntegratorState;

        pi.Freeze(true);
        Assert.True(pi.IsFrozen);
        for (int i = 0; i < 5000; i++) pi.Update(0.0, T);        // 队列见底也不许动
        Assert.Equal(before, pi.TrimPpm);
        Assert.Equal(integral, pi.IntegratorState);

        pi.Freeze(false);
        pi.Update(0.0, T);
        Assert.NotEqual(before, pi.TrimPpm);
        output.WriteLine($"冻结前 trim {before:F3} ppm，冻结 40 s 后仍是 {before:F3} ppm，解冻后开始动");
    }

    /// <summary>
    /// 前馈的最小二乘率估计。<b>关键点：QPC 是开机以来的绝对时间</b>，
    /// 这里故意用 10 天的开机时长（t ≈ 8.64e5 s）——
    /// 用「Σt² 增量累加 + n·Σt²−(Σt)²」的朴素写法在这个量级会灾难性抵消，
    /// 得到的 ε 误差就在 1 ppm 量级，正好把前馈相对反馈环的优势吃光。
    /// 实现里改成了中心化后重算，所以这条应当精确到 0.01 ppm。
    /// </summary>
    [Theory]
    [InlineData(0.0)]
    [InlineData(37.5)]
    [InlineData(-82.25)]
    public void FeedForward_EstimatesDeviceRateAccurately(double truePpm)
    {
        const int nominal = 48000;
        var pi = new DriftController(nominal, regressionWindowSec: 60.0);

        double realRate = nominal * (1.0 + truePpm * 1e-6);
        const double uptimeSec = 10.0 * 24.0 * 3600.0;              // 开机 10 天
        const double periodSec = 0.01;                              // WASAPI 10 ms 一包

        for (int i = 0; i < 8000; i++)                              // 80 秒
        {
            double t = uptimeSec + i * periodSec;
            ulong qpc100ns = (ulong)Math.Round(t * 1e7);
            ulong devPos = (ulong)Math.Round(i * periodSec * realRate);
            pi.PushClockSample(qpc100ns, devPos);
        }

        double? est = pi.FeedForwardPpm;
        Assert.NotNull(est);
        output.WriteLine($"真值 {truePpm,+8:F2} ppm → 估计 {est.Value,+8:F3} ppm " +
                         $"(误差 {est.Value - truePpm:+0.000;-0.000} ppm, {pi.ClockSampleCount} 个回归点)");
        Assert.True(Math.Abs(est.Value - truePpm) < 0.05, $"前馈估计误差 {est.Value - truePpm} ppm");
    }

    [Fact]
    public void FeedForward_IsNullUntilWindowIsHalfFull()
    {
        var pi = new DriftController(48000, regressionWindowSec: 60.0);
        Assert.Null(pi.FeedForwardPpm);
        for (int i = 0; i < 500; i++) pi.PushClockSample((ulong)(i * 100_000L), (ulong)(i * 480));
        Assert.Null(pi.FeedForwardPpm);                     // 才 5 秒，不足半个窗
        for (int i = 500; i < 4000; i++) pi.PushClockSample((ulong)(i * 100_000L), (ulong)(i * 480));
        Assert.NotNull(pi.FeedForwardPpm);
        output.WriteLine($"40 秒后前馈就绪：{pi.FeedForwardPpm:F3} ppm");
    }

    [Fact]
    public void ResetClockEstimate_ClearsWindow()
    {
        var pi = new DriftController(48000);
        for (int i = 0; i < 4000; i++) pi.PushClockSample((ulong)(i * 100_000L), (ulong)(i * 480));
        Assert.NotNull(pi.FeedForwardPpm);
        pi.ResetClockEstimate();
        Assert.Null(pi.FeedForwardPpm);
        Assert.Equal(0, pi.ClockSampleCount);
    }

    [Fact]
    public void LoopGains_MatchSpecValues()
    {
        output.WriteLine($"Kp = {DriftController.Kp:E5}（规格 1.42476e−6）");
        output.WriteLine($"Ki = {DriftController.Ki:E5}（规格 2.23801e−8）");
        Assert.Equal(1.42476e-6, DriftController.Kp, 11);
        Assert.Equal(2.23801e-8, DriftController.Ki, 13);
    }

    /// <summary>架构 B（推送直发）：目标设 0、传时间线误差 d，同一套增益必须照样收敛。</summary>
    [Fact]
    public void ArchitectureB_TimelineErrorConvergesWithSameGains()
    {
        var pi = new DriftController(48000) { TargetFrames = 0.0, SmoothTauSec = 4.0 };
        double d = 0.0, trim = 0.0;
        pi.Prime(0.0);
        const double eps = 60e-6;
        for (int i = 0; i < (int)(2400.0 / T); i++)
        {
            d += Fs * T * (eps - trim * 1e-6);
            trim = pi.Update(d, T);
        }
        output.WriteLine($"架构 B：ε +60 ppm → trim {trim:F3} ppm，时间线误差 {d:F1} 帧 " +
                         $"({d * 1000 / Fs:F2} ms)");
        Assert.Equal(60.0, trim, 1);
        Assert.True(Math.Abs(d) < 100.0);
    }
}

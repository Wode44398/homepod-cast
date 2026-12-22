using HomePodCast.Audio.Dsp;
using Xunit.Abstractions;

namespace HomePodCast.Audio.Tests.Dsp;

/// <summary>系数表本身的正确性。金标来自 tools/gen_resampler_coeffs.py 的 numpy 参考实现。</summary>
public sealed class ResamplerBankTests(ITestOutputHelper output)
{
    [Fact]
    public void Geometry_MatchesReference()
    {
        var bank = new ResamplerBank(DspGolden.FsIn);
        Assert.Equal(DspGolden.TapCount, bank.TapCount);
        Assert.Equal(DspGolden.PhaseCount, bank.PhaseCount);
        Assert.Equal((DspGolden.PhaseCount + 1) * DspGolden.TapCount, bank.Table.Length);
        Assert.Equal(20000.0, bank.PassbandHz, 6);
        Assert.Equal(22050.0, bank.StopbandHz, 6);
        Assert.Equal(12.26526, bank.KaiserBetaValue, 4);
        output.WriteLine($"fs_in=48000 Kd={bank.TapCount} Pf={bank.PhaseCount} " +
                         $"beta={bank.KaiserBetaValue:F5} 表={bank.Table.Length * 4 / 1024} KiB " +
                         $"群延迟={bank.GroupDelaySeconds * 1000:F3} ms");
    }

    [Fact]
    public void SpotCoefficients_MatchPythonGolden()
    {
        var bank = new ResamplerBank(DspGolden.FsIn);
        int kd = bank.TapCount;
        double worst = 0.0;
        int idx = 0;
        foreach (int p in DspGolden.SpotRows)
        {
            foreach (int k in DspGolden.SpotTaps)
            {
                double expected = DspGolden.SpotCoefficients[idx++];
                double actual = bank.Table[p * kd + k];
                worst = Math.Max(worst, Math.Abs(actual - expected));
            }
        }
        output.WriteLine($"抽查 {idx} 个系数，最大偏差 {worst:E3}（float32 表的量化极限约 6e-8·|c|）");
        Assert.True(worst < 1e-6, $"系数偏差 {worst:E3} 超过 1e-6");
    }

    /// <summary>
    /// <b>坑 1 的专门防线</b>：第 Pf 行必须等于第 0 行「整体右移一个样本」，
    /// 而不是等于第 0 行。写成 <c>tab[(ip+1) % Pf]</c> 的实现会在这里挂掉。
    /// </summary>
    [Fact]
    public void LastPhaseRow_IsFirstRowShiftedByOneSample()
    {
        var bank = new ResamplerBank(DspGolden.FsIn);
        int kd = bank.TapCount, pf = bank.PhaseCount;
        int off0 = 0, offPf = pf * kd;

        double worst = 0.0;
        for (int k = 1; k < kd; k++)
            worst = Math.Max(worst, Math.Abs(bank.Table[offPf + k] - bank.Table[off0 + k - 1]));

        output.WriteLine($"tab[Pf][k] vs tab[0][k−1] 最大偏差 {worst:E3}");
        Assert.True(worst < 1e-6, $"第 Pf 行不是第 0 行右移一个样本（偏差 {worst:E3}）");

        // 反向确认：它确实 *不* 等于第 0 行（否则上面那条会被平凡满足）
        double sameRow = 0.0;
        for (int k = 0; k < kd; k++)
            sameRow = Math.Max(sameRow, Math.Abs(bank.Table[offPf + k] - bank.Table[off0 + k]));
        Assert.True(sameRow > 1e-4, "第 Pf 行与第 0 行相同 —— 说明少建了一行");
    }

    [Fact]
    public void EveryPhase_HasUnityDcGain()
    {
        var bank = new ResamplerBank(DspGolden.FsIn);
        int kd = bank.TapCount;
        double min = double.MaxValue, max = double.MinValue;
        for (int p = 0; p <= bank.PhaseCount; p++)
        {
            double s = 0.0;
            for (int k = 0; k < kd; k++) s += bank.Table[p * kd + k];
            min = Math.Min(min, s);
            max = Math.Max(max, s);
        }
        output.WriteLine($"每相位 DC 和 min={min:F10} max={max:F10} 散布={max - min:E2} " +
                         $"({20 * Math.Log10(max / min):F7} dB)");
        Assert.True(Math.Abs(min - 1.0) < 1e-6 && Math.Abs(max - 1.0) < 1e-6);
        Assert.InRange(min, DspGolden.PhaseDcSumMin - 1e-7, DspGolden.PhaseDcSumMin + 1e-7);
        Assert.InRange(max, DspGolden.PhaseDcSumMax - 1e-7, DspGolden.PhaseDcSumMax + 1e-7);
    }

    [Theory]
    [InlineData(32000, 192)]
    [InlineData(44100, 192)]
    [InlineData(48000, 210)]
    [InlineData(88200, 384)]
    [InlineData(96000, 418)]
    [InlineData(192000, 836)]
    public void TapCount_MatchesSpecTable(int fsIn, int expectedKd)
    {
        var bank = new ResamplerBank(fsIn);
        Assert.Equal(expectedKd, bank.TapCount);
        output.WriteLine($"fs_in={fsIn,6} Kd={bank.TapCount,4} " +
                         $"fp={bank.PassbandHz,7:F0} fst={bank.StopbandHz,7:F0} " +
                         $"表={(long)bank.Table.Length * 4 / 1024,5} KiB");
    }

    [Fact]
    public void BesselI0_MatchesKnownValues()
    {
        // 参考值来自 numpy.i0（double 精度），numpy 1.26.4
        Assert.Equal(1.0, ResamplerBank.BesselI0(0.0), 12);
        Assert.Equal(1.2660658777520082, ResamplerBank.BesselI0(1.0), 12);
        Assert.Equal(11.30192195213633, ResamplerBank.BesselI0(4.0), 10);
        Assert.Equal(427.56411572180474, ResamplerBank.BesselI0(8.0), 8);
        Assert.Equal(2815.716628466254, ResamplerBank.BesselI0(10.0), 6);
    }

    [Fact]
    public void KaiserBeta_MatchesEmpiricalFormula()
    {
        Assert.Equal(12.26526, ResamplerBank.KaiserBeta(120.0), 5);
        Assert.Equal(10.06126, ResamplerBank.KaiserBeta(100.0), 5);
        Assert.Equal(0.0, ResamplerBank.KaiserBeta(15.0), 10);
    }

    /// <summary>
    /// 原型低通的通带纹波与阻带衰减。用等价的「整数多相原型」直接量：
    /// 这条和运行时引擎无关，量的是<b>设计公式</b>本身对不对。
    /// </summary>
    [Fact]
    public void PrototypeFilter_MeetsRippleAndStopbandTargets()
    {
        const int L = 147, K = ResamplerBank.DefaultTapsPerOutput;
        const double fsIn = 48000.0, fp = 20000.0, fst = 22050.0;
        double fsi = fsIn * L;
        int n = L * K;                                     // 28224 抽头
        double center = (n - 1) / 2.0;
        double xc = 2.0 * (0.5 * (fp + fst)) / fsi;
        double beta = ResamplerBank.KaiserBeta(120.0);

        var win = SpectrumTools.KaiserWindow(n, beta);
        var h = new double[n];
        double sum = 0.0;
        for (int i = 0; i < n; i++)
        {
            h[i] = xc * ResamplerBank.Sinc(xc * (i - center)) * win[i];
            sum += h[i];
        }
        double g = L / sum;
        for (int i = 0; i < n; i++) h[i] *= g;

        const int nf = 1 << 20;
        var re = new double[nf];
        var im = new double[nf];
        Array.Copy(h, re, n);
        SpectrumTools.Fft(re, im);

        double ripple = 0.0, stop = double.NegativeInfinity, at22050 = 0.0;
        int bins = nf / 2 + 1;
        for (int i = 0; i < bins; i++)
        {
            double f = i * fsi / nf;
            if (f > 30000.0 && f > fst) { }                // 继续扫，阻带一直到 fsi/2
            double mag = 20.0 * Math.Log10(Math.Sqrt(re[i] * re[i] + im[i] * im[i]) / L + 1e-300);
            if (f <= fp) ripple = Math.Max(ripple, Math.Abs(mag));
            else if (f >= fst) stop = Math.Max(stop, mag);
            if (Math.Abs(f - 22050.0) < fsi / nf) at22050 = mag;
        }

        output.WriteLine($"原型 L={L} K={K} A=120：");
        output.WriteLine($"  通带 0..20000 Hz 纹波 ±{ripple:F6} dB   （门限 ±0.1 dB）");
        output.WriteLine($"  阻带 >=22050 Hz 峰值 {stop:F2} dB      （门限 −100 dB）");
        output.WriteLine($"  |H| @22050 = {at22050:F2} dB");

        Assert.True(ripple < 0.001, $"通带纹波 {ripple} dB");
        Assert.True(stop < -110.0, $"阻带 {stop} dB");
    }
}

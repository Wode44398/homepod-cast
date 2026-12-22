using HomePodCast.Audio.Dsp;
using Xunit.Abstractions;

namespace HomePodCast.Audio.Tests.Dsp;

/// <summary>重采样器的功能正确性 + 客观音质指标（A 组：float 进 float 出，量化之前）。</summary>
public sealed class PolyphaseResamplerTests(ITestOutputHelper output)
{
    [Fact]
    public void MatchesPythonGoldenOutput()
    {
        var bank = new ResamplerBank(DspGolden.FsIn);
        var rs = new PolyphaseResampler(bank, 2048);

        var src = SpectrumTools.ToStereoFloat(DspGolden.GoldenInput);
        var dst = new float[4096 * 2];
        int n = rs.Process(src, DspGolden.GoldenInput.Length, dst);

        Assert.True(n >= DspGolden.GoldenOutput.Length,
            $"输出帧数 {n} < 金标 {DspGolden.GoldenOutput.Length}");

        double worst = 0.0;
        for (int i = 0; i < DspGolden.GoldenOutput.Length; i++)
        {
            worst = Math.Max(worst, Math.Abs(dst[i * 2] - DspGolden.GoldenOutput[i]));
            Assert.Equal(dst[i * 2], dst[i * 2 + 1]);          // 两声道不串扰
        }
        output.WriteLine($"金标 {DspGolden.GoldenOutput.Length} 个输出样本，最大偏差 {worst:E3}");
        output.WriteLine("（不是逐位相同：C# 的系数插值 a+w(b−a) 存回 float32，" +
                         "Python 参考用 float64 的 a(1−w)+bw，末位不同。）");
        Assert.True(worst < 1e-6, $"与金标偏差 {worst:E3}");
    }

    [Fact]
    public void Bypass44100_IsBitExact()
    {
        var bank = new ResamplerBank(44100);
        var rs = new PolyphaseResampler(bank, 4096);
        Assert.True(rs.IsBypass);
        Assert.Equal(0.0, rs.GroupDelaySeconds);

        var rng = new Random(3);
        var src = new float[10000 * 2];
        for (int i = 0; i < src.Length; i++) src[i] = (float)(rng.NextDouble() * 0.4 - 0.2);

        var dst = new float[10000 * 2];
        int n = rs.Process(src, 10000, dst);
        Assert.Equal(10000, n);
        for (int i = 0; i < src.Length; i++)
            Assert.Equal(src[i], dst[i]);                     // 逐 float 相同，不是「接近」

        // 关抖动后量化结果也必须逐字节相同（这是「无损直通」的卖点）
        var a = new byte[10000 * 4];
        var b = new byte[10000 * 4];
        new Dither(DitherMode.None).Convert(dst, 10000, a);
        new Dither(DitherMode.None).Convert(src, 10000, b);
        Assert.Equal(a, b);
        output.WriteLine("44100 旁路：逐 float 相同，量化后逐字节相同");
    }

    [Fact]
    public void Rate88200_IsIntegerDecimation()
    {
        // 88200 → 44100 的 step 恰好是 2，frac 恒 0，插值根本不执行。
        var bank = new ResamplerBank(88200);
        var rs = new PolyphaseResampler(bank, 8192);
        Assert.Equal(2.0, rs.Step, 12);

        var x = SpectrumTools.Sine(1 << 15, 997.0, 88200.0, 0.5);
        var y = DspHarness.ResampleMono(x, 88200, blockFrames: 4096);
        var seg = DspHarness.Segment(y, DspHarness.WarmupFrames, 1 << 13);
        var an = SpectrumTools.AnalyzeTone(seg, 44100.0);
        output.WriteLine($"88200→44100 整数抽取：997 Hz 杂散 {an.NoiseOnlyDbc:F1} dBc");
        Assert.True(an.NoiseOnlyDbc < -130.0);
    }

    [Fact]
    public void DcGain_IsUnity()
    {
        var x = new double[20000];
        Array.Fill(x, 0.5);
        var y = DspHarness.ResampleMono(x, 48000, blockFrames: 997);
        double worst = 0.0;
        for (int i = 500; i < y.Length - 500; i++) worst = Math.Max(worst, Math.Abs(y[i] - 0.5));
        output.WriteLine($"直流 0.5 通过后最大偏差 {worst:E3}");
        Assert.True(worst < 1e-6);
    }

    /// <summary>输入分块大小不该影响输出——WASAPI 给的块大小是不规则的。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(353)]
    [InlineData(4096)]
    public void BlockSize_DoesNotChangeOutput(int block)
    {
        var x = SpectrumTools.Sine(30000, 1234.5, 48000.0, 0.4);
        var reference = DspHarness.ResampleMono(x, 48000, blockFrames: 8192);
        var chunked = DspHarness.ResampleMono(x, 48000, blockFrames: block);

        int n = Math.Min(reference.Length, chunked.Length);
        Assert.True(n > 20000, $"输出太短 {n}");
        for (int i = 0; i < n; i++)
            Assert.Equal(reference[i], chunked[i], 12);
        output.WriteLine($"块大小 {block}：{n} 个样本与 8192 分块结果一致");
    }

    /// <summary>频响平坦度（A 组指标，float 域）。门限 ±0.1 dB，规格实测 ±0.00001 dB。</summary>
    [Fact]
    public void FrequencyResponse_IsFlatFrom20HzTo20kHz()
    {
        const int nw = 1 << 16;
        double[] freqs = [20, 50, 100, 1000, 5000, 10000, 15000, 18000, 19000, 19500, 20000];
        var win = SpectrumTools.KaiserWindow(nw, SpectrumTools.AnalysisBeta);
        double worst = 0.0;

        output.WriteLine("频响（48000 → 44100，float 域）：");
        foreach (double f0 in freqs)
        {
            int nIn = DspHarness.InputLengthFor(DspHarness.WarmupFrames + nw, 48000);
            var x = SpectrumTools.Sine(nIn, f0, 48000.0, 0.5);
            var y = DspHarness.ResampleMono(x, 48000, blockFrames: 8192);
            var seg = DspHarness.Segment(y, DspHarness.WarmupFrames, nw);
            var reference = SpectrumTools.Sine(nw, f0, 44100.0, 0.5);

            var p = SpectrumTools.PowerSpectrum(SpectrumTools.Windowed(seg, win));
            var r = SpectrumTools.PowerSpectrum(SpectrumTools.Windowed(reference, win));
            int kp = ArgMax(p), kr = ArgMax(r);
            double g = 10.0 * Math.Log10(SpectrumTools.BandPower(p, kp, 6) /
                                         SpectrumTools.BandPower(r, kr, 6));
            worst = Math.Max(worst, Math.Abs(g));
            output.WriteLine($"  {f0,6:F0} Hz  {g,+10:F6} dB");
        }
        output.WriteLine($"  最差 20 Hz–20 kHz：{worst:F6} dB   （门限 ±0.1 dB）");
        Assert.True(worst < 0.01, $"频响偏差 {worst} dB");
    }

    /// <summary>阻带抑制的实测形式：输入高于 22.05 kHz 的音调，看带内折回来多少。</summary>
    [Fact]
    public void Aliasing_IsBelowMinus110dBFS()
    {
        const int nw = 1 << 16;
        double[] freqs = [22100, 22500, 23000, 23900];
        var win = SpectrumTools.KaiserWindow(nw, SpectrumTools.AnalysisBeta);
        var refSine = SpectrumTools.Sine(nw, 10000.0, 44100.0, 1.0);
        double refPeak = MaxValue(SpectrumTools.PowerSpectrum(SpectrumTools.Windowed(refSine, win)));
        double worst = double.NegativeInfinity;

        output.WriteLine("镜像/混叠（输入音调高于输出 Nyquist，满幅 1.0）：");
        foreach (double f0 in freqs)
        {
            int nIn = DspHarness.InputLengthFor(DspHarness.WarmupFrames + nw, 48000);
            var x = SpectrumTools.Sine(nIn, f0, 48000.0, 1.0);
            var y = DspHarness.ResampleMono(x, 48000, blockFrames: 8192);
            var seg = DspHarness.Segment(y, DspHarness.WarmupFrames, nw);
            var p = SpectrumTools.PowerSpectrum(SpectrumTools.Windowed(seg, win));
            int k = ArgMax(p);
            double lvl = 10.0 * Math.Log10(p[k] / refPeak);
            worst = Math.Max(worst, lvl);
            output.WriteLine($"  in {f0,5:F0} Hz → 最强输出 {k * 44100.0 / nw,8:F1} Hz @ {lvl,8:F2} dBFS");
        }
        output.WriteLine($"  最差 {worst:F2} dBFS   （门限 −100 dB，规格实测 −124…−134）");
        Assert.True(worst < -110.0, $"混叠 {worst} dBFS");
    }

    /// <summary>
    /// 单音杂散。<b>必须带 trim 测</b>：名义比率下 frac 恒为 j/147，Pf 是 147 的倍数时
    /// 插值权重 w ≡ 0，插值根本不执行，测不出相位插值误差。
    /// </summary>
    [Theory]
    [InlineData(997.0, 137.3)]
    [InlineData(15000.0, 137.3)]
    [InlineData(19000.0, 137.3)]
    [InlineData(15000.0, 0.0)]
    [InlineData(15000.0, 100.0)]
    [InlineData(15000.0, -100.0)]
    public void ToneSpur_IsBelowMinus115dBc(double toneHz, double trimPpm)
    {
        const int nw = 1 << 15;
        int nIn = DspHarness.InputLengthFor(DspHarness.WarmupFrames + nw, 48000);
        var x = SpectrumTools.Sine(nIn, toneHz, 48000.0, 0.5);
        var y = DspHarness.ResampleMono(x, 48000, trimPpm, blockFrames: 8192);
        var seg = DspHarness.Segment(y, DspHarness.WarmupFrames, nw);
        var an = SpectrumTools.AnalyzeTone(seg, 44100.0);

        output.WriteLine($"{toneHz,7:F0} Hz trim {trimPpm,+7:F1} ppm → " +
                         $"总杂散 {an.ThdPlusNoiseDbc,7:F2} dBc  最大单根 {an.WorstSpurDbc,7:F2} dBc");
        Assert.True(an.ThdPlusNoiseDbc < -115.0, $"杂散 {an.ThdPlusNoiseDbc} dBc");
    }

    /// <summary>
    /// <b>坑 1 的行为级防线</b>：若表少建一行、用 <c>% Pf</c> 回绕，杂散谱线会落在
    /// 44100/147 = 300 Hz 的整数倍上。这里直接检查这些频点没有异常能量。
    /// </summary>
    [Fact]
    public void NoSpursAtPhaseWrapFrequencies()
    {
        const int nw = 1 << 15;
        int nIn = DspHarness.InputLengthFor(DspHarness.WarmupFrames + nw, 48000);
        var x = SpectrumTools.Sine(nIn, 15000.0, 48000.0, 0.5);
        var y = DspHarness.ResampleMono(x, 48000, 137.3, blockFrames: 8192);
        var seg = DspHarness.Segment(y, DspHarness.WarmupFrames, nw);

        var win = SpectrumTools.KaiserWindow(nw, SpectrumTools.AnalysisBeta);
        var p = SpectrumTools.PowerSpectrum(SpectrumTools.Windowed(seg, win));
        double sig = SpectrumTools.BandPower(p, ArgMax(p), 40);
        double binHz = 44100.0 / nw;

        double worst = double.NegativeInfinity;
        double worstHz = 0;
        // 规格里实测到的最强几根：3300 / 6900 / 10200 / 13500 / 17100 / 20400 Hz
        foreach (double f in new[] { 3300.0, 6900.0, 10200.0, 13500.0, 17100.0, 20400.0 })
        {
            double lvl = 10.0 * Math.Log10(SpectrumTools.BandPower(p, (int)Math.Round(f / binHz), 8) / sig);
            if (lvl > worst) { worst = lvl; worstHz = f; }
        }
        output.WriteLine($"300 Hz 倍数处最强杂散：{worstHz:F0} Hz @ {worst:F1} dBc " +
                         "（表少建一行的话这里会是 −42 dBc 量级）");
        Assert.True(worst < -110.0, $"{worstHz} Hz 处杂散 {worst} dBc —— 疑似相位表回绕 bug");
    }

    /// <summary>
    /// 运行时把 trim 在 ±100 ppm 之间来回改，输出必须连续（没有爆音）。
    /// 判据：相邻样本差不超过该正弦的理论最大斜率 × 余量。一次咔哒会远远超出。
    /// </summary>
    [Fact]
    public void RuntimeTrimChanges_ProduceNoDiscontinuity()
    {
        const double toneHz = 1000.0;
        const int block = 441;
        var bank = new ResamplerBank(48000);
        var rs = new PolyphaseResampler(bank, block);

        int nIn = 48000 * 4;
        var x = SpectrumTools.Sine(nIn, toneHz, 48000.0, 0.8);
        var src = SpectrumTools.ToStereoFloat(x);
        var dst = new float[(int)(block * 44100.0 / 48000.0 + 64) * 2];

        var y = new List<double>(nIn);
        var rng = new Random(11);
        int blocks = 0;
        for (int i = 0; i + block <= nIn; i += block)
        {
            // 每 4 块随机跳一次 trim，幅度 ±100 ppm —— 比真实环路的 20 ppm/s 斜率限暴力得多
            if (blocks++ % 4 == 0) rs.SetTrimPpm(rng.NextDouble() * 200.0 - 100.0);
            int n = rs.Process(src.AsSpan(i * 2, block * 2), block, dst);
            for (int f = 0; f < n; f++) y.Add(dst[f * 2]);
        }

        // 正弦相邻样本最大差 = A·2π·f/fs；留 1.5 倍余量给重采样过冲与相位。
        double maxSlew = 0.8 * 2.0 * Math.PI * toneHz / 44100.0 * 1.5;
        double worst = 0.0;
        int worstAt = 0;
        for (int i = DspHarness.WarmupFrames + 1; i < y.Count; i++)
        {
            double d = Math.Abs(y[i] - y[i - 1]);
            if (d > worst) { worst = d; worstAt = i; }
        }
        output.WriteLine($"{blocks} 次 ±100 ppm 跳变，最大相邻样本差 {worst:F6}（门限 {maxSlew:F6}）@ {worstAt}");
        Assert.True(worst < maxSlew, $"相邻样本差 {worst} 超过 {maxSlew} —— 疑似爆音");
    }

    [Fact]
    public void GroupDelay_IsExposedAndMatchesSpec()
    {
        var bank = new ResamplerBank(48000);
        var rs = new PolyphaseResampler(bank);
        output.WriteLine($"48000: 群延迟 {rs.GroupDelayOutputFrames:F2} 输出帧 = " +
                         $"{rs.GroupDelaySeconds * 1000:F3} ms");
        Assert.Equal(105.0, bank.GroupDelayInputFrames, 6);
        Assert.Equal(2.1875, rs.GroupDelaySeconds * 1000.0, 4);
        Assert.Equal(0.0, new PolyphaseResampler(new ResamplerBank(44100)).GroupDelaySeconds);
    }

    [Fact]
    public void TrimIsClampedToPlusMinus500Ppm()
    {
        var rs = new PolyphaseResampler(new ResamplerBank(48000));
        rs.SetTrimPpm(5000.0);
        Assert.Equal(500.0, rs.TrimPpm);
        rs.SetTrimPpm(-5000.0);
        Assert.Equal(-500.0, rs.TrimPpm);
        rs.SetTrimPpm(double.NaN);
        Assert.Equal(-500.0, rs.TrimPpm);                 // NaN 被忽略，不污染步进
    }

    private static int ArgMax(double[] p)
    {
        int k = 1;
        for (int i = 1; i < p.Length; i++) if (p[i] > p[k]) k = i;
        return k;
    }

    private static double MaxValue(double[] p)
    {
        double m = 0.0;
        foreach (double v in p) if (v > m) m = v;
        return m;
    }
}

using HomePodCast.Audio.Dsp;
using Xunit.Abstractions;

namespace HomePodCast.Audio.Tests.Dsp;

/// <summary>
/// float32 → s16 大端的正确性与客观指标（B 组：被 16 bit 底噪限死，这是物理上限不是缺陷）。
/// </summary>
public sealed class DitherTests(ITestOutputHelper output)
{
    private const double Q = 1.0 / 32768.0;

    private static double[] Quantized(ReadOnlySpan<double> mono, Dither d)
    {
        var src = SpectrumTools.ToStereoFloat(mono);
        var dst = new short[mono.Length * 2];
        d.Quantize(src, mono.Length, dst);
        var y = new double[mono.Length];
        for (int i = 0; i < mono.Length; i++) y[i] = dst[i * 2] * Q;
        return y;
    }

    [Fact]
    public void BigEndianByteOrder_IsCorrect()
    {
        var d = new Dither(DitherMode.None);
        // 0x1234 = 4660；4660/32768 作为 float 输入应精确回到 4660
        var src = new float[] { 4660f / 32768f, -2f / 32768f };
        var dst = new byte[4];
        d.Convert(src, 1, dst);
        Assert.Equal(new byte[] { 0x12, 0x34, 0xFF, 0xFE }, dst);
        output.WriteLine("大端：0x1234 → 12 34；−2 → FF FE（L,R 交错）");
    }

    [Fact]
    public void FullScaleMapping_UsesTimes32768()
    {
        var d = new Dither(DitherMode.None);
        var src = new float[] { -1.0f, 1.0f };
        var dst = new short[2];
        d.Quantize(src, 1, dst);
        Assert.Equal(-32768, dst[0]);       // −1.0 精确落在负满刻度
        Assert.Equal(32767, dst[1]);        // +1.0 → 32768 → clamp
        Assert.Equal(0, d.ClippedSamples);  // ±1.0 本身不算削幅
    }

    [Fact]
    public void Clipping_IsCountedAndClamped()
    {
        var d = new Dither(DitherMode.None);
        var src = new float[] { 1.5f, -1.5f, 0.25f, -0.25f, float.NaN, 0f };
        var dst = new short[6];
        d.Quantize(src, 3, dst);
        Assert.Equal(32767, dst[0]);
        Assert.Equal(-32768, dst[1]);
        Assert.Equal(8192, dst[2]);
        Assert.Equal(-8192, dst[3]);
        Assert.Equal(0, dst[4]);            // NaN 被吃掉成 0
        Assert.Equal(3, d.ClippedSamples);  // 1.5 / −1.5 / NaN
        output.WriteLine($"削幅计数 {d.ClippedSamples}（含 NaN 一次）");
    }

    /// <summary>
    /// 数字静音输入的底噪。理论：TPDF 总误差 RMS = q/2 = 1.526e−5 → −96.32 dBFS。
    /// <b>这条同时证明了「THD+N &lt; −95 dB 在 16 bit 上物理不可能」</b>：
    /// 相对满幅正弦 RMS（0.7071）就是 −93.3 dBc，链路再好也过不去。
    /// </summary>
    [Theory]
    [InlineData(DitherMode.None,         -104.0, -98.0)]
    [InlineData(DitherMode.Tpdf,          -97.0, -95.5)]
    [InlineData(DitherMode.HighPassTpdf,  -97.0, -95.5)]
    public void NoiseFloor_MatchesTheory(DitherMode mode, double lo, double hi)
    {
        const int n = 1 << 18;
        var silence = new double[n];
        var y = Quantized(silence, new Dither(mode, null, seed: 12345));

        double un = 20.0 * Math.Log10(SpectrumTools.Rms(y) + 1e-300);
        double aw = SpectrumTools.AWeightedRmsDbfs(y, 44100.0);
        output.WriteLine($"{mode,-13} 不计权 {un,8:F2} dBFS   A 计权 {aw,8:F2} dB(A)");

        if (mode == DitherMode.None)
        {
            Assert.True(double.IsNegativeInfinity(un) || un < -300.0,
                "无抖动时数字静音输出必须是纯零");
            return;
        }
        Assert.InRange(un, lo, hi);
        if (mode == DitherMode.HighPassTpdf) Assert.True(aw < -99.5, $"A 计权 {aw}");
    }

    [Fact]
    public void HighPassTpdf_BeatsFlatTpdfOnAWeighting()
    {
        const int n = 1 << 18;
        var silence = new double[n];
        double flat = SpectrumTools.AWeightedRmsDbfs(
            Quantized(silence, new Dither(DitherMode.Tpdf, null, 7)), 44100.0);
        double hp = SpectrumTools.AWeightedRmsDbfs(
            Quantized(silence, new Dither(DitherMode.HighPassTpdf, null, 7)), 44100.0);
        output.WriteLine($"平坦 TPDF {flat:F2} dB(A) vs 高通 TPDF {hp:F2} dB(A) → 白赚 {flat - hp:F2} dB");
        Assert.True(hp < flat - 1.0, "高通 TPDF 应该至少比平坦 TPDF 好 1 dB");
    }

    /// <summary>
    /// <b>抖动的核心价值</b>：−90 dBFS 的正弦（峰值约 1 LSB）量化后，
    /// 开抖动 → 谐波消失在底噪里；关抖动 → 出现严重的谐波失真。
    /// 这是「抖动把与信号相关的量化误差换成与信号独立的噪声」的直接证据。
    /// </summary>
    [Fact]
    public void Dither_RemovesHarmonicDistortionAtMinus90dBFS()
    {
        const int n = 1 << 18;
        const double tone = 997.0;
        double amp = Math.Pow(10.0, -90.0 / 20.0);        // −90 dBFS → 峰值 ≈ 1.04 LSB
        var x = SpectrumTools.Sine(n, tone, 44100.0, amp);

        double undithered = SpectrumTools.HarmonicDistortionDbc(
            Quantized(x, new Dither(DitherMode.None)), 44100.0, tone);
        double dithered = SpectrumTools.HarmonicDistortionDbc(
            Quantized(x, new Dither(DitherMode.HighPassTpdf, null, 99)), 44100.0, tone);

        output.WriteLine($"−90 dBFS / 997 Hz 的 2..9 次谐波：");
        output.WriteLine($"  无抖动 {undithered,8:F2} dBc");
        output.WriteLine($"  HP-TPDF {dithered,8:F2} dBc   → 改善 {undithered - dithered:F1} dB");
        Assert.True(undithered > -30.0, $"无抖动时应有明显谐波，实测 {undithered} dBc");
        Assert.True(dithered < undithered - 15.0, "抖动没有消除谐波失真");
    }

    /// <summary>0 dBFS / −6 dBFS 正弦的 THD+N。规格实测 −93.34 / −87.32 dBc。</summary>
    [Theory]
    [InlineData(997.0, 0.9999)]
    [InlineData(997.0, 0.5)]
    [InlineData(9997.0, 0.5)]
    public void ThdPlusNoise_IsLimitedBy16BitFloor(double tone, double amp)
    {
        const int n = 1 << 18;
        var x = SpectrumTools.Sine(n, tone, 44100.0, amp);
        var y = Quantized(x, new Dither(DitherMode.HighPassTpdf, null, 4242));
        var an = SpectrumTools.AnalyzeTone(y, 44100.0);

        output.WriteLine($"{tone,7:F0} Hz @{20 * Math.Log10(amp),+5:F1} dBFS: " +
                         $"THD+N {an.ThdPlusNoiseDbc,7:F2} | THD only {an.ThdOnlyDbc,8:F2} | " +
                         $"噪声 {an.NoiseOnlyDbc,7:F2} dBc");
        Assert.True(an.ThdOnlyDbc < -110.0, $"THD {an.ThdOnlyDbc} dBc");
        double expected = amp > 0.9 ? -93.3 : -87.3;
        Assert.InRange(an.ThdPlusNoiseDbc, expected - 1.5, expected + 1.5);
    }

    /// <summary>噪声整形环在满幅方波下不能发散（削幅误差反馈必须被夹到 ±2 LSB）。</summary>
    [Fact]
    public void NoiseShaping_StaysStableOnFullScaleSquareWave()
    {
        int n = 44100 * 5;                                 // 5 秒足够暴露发散
        var x = new double[n];
        for (int i = 0; i < n; i++) x[i] = ((i / 22) % 2 == 0) ? 1.2 : -1.2;   // 超满幅方波

        foreach (var (name, shaper) in new (string, double[])[]
                 {
                     ("2 阶 span12", Dither.Shaper2ndOrderSpan12),
                     ("3 阶 span18", Dither.Shaper3rdOrderSpan18),
                     ("3 阶 span24", Dither.Shaper3rdOrderSpan24),
                     ("(1−z⁻¹)²",    Dither.ShaperSimpleSecondDifference),
                 })
        {
            var d = new Dither(DitherMode.HighPassTpdf, shaper, 5);
            var src = SpectrumTools.ToStereoFloat(x);
            var dst = new short[n * 2];
            d.Quantize(src, n, dst);

            int atRail = 0;
            foreach (short s in dst) if (s == 32767 || s == -32768) atRail++;
            // 方波本来就应该顶在两个轨上；关键是没有出现「非法值/NaN 传播/失控振荡」
            double rms = 0.0;
            foreach (short s in dst) rms += (double)s * s;
            rms = Math.Sqrt(rms / dst.Length) * Q;
            output.WriteLine($"{name,-12} 顶轨样本 {atRail * 100.0 / dst.Length:F1}%  RMS {20 * Math.Log10(rms):F2} dBFS");
            Assert.InRange(rms, 0.9, 1.01);                // 就是满幅方波的 RMS，没有发散也没有塌陷
            Assert.True(d.ClippedSamples > 0);             // 1.2 确实被限幅了
        }
    }

    [Fact]
    public void Profiles_MapToExpectedModes()
    {
        Assert.Equal(DitherMode.None, Dither.FromProfile(DitherProfile.Off).Mode);
        Assert.False(Dither.FromProfile(DitherProfile.Off).NoiseShapingEnabled);

        var t = Dither.FromProfile(DitherProfile.TpdfOnly);
        Assert.Equal(DitherMode.HighPassTpdf, t.Mode);
        Assert.False(t.NoiseShapingEnabled);

        var s = Dither.FromProfile(DitherProfile.TpdfNoiseShaped);
        Assert.Equal(DitherMode.HighPassTpdf, s.Mode);
        Assert.True(s.NoiseShapingEnabled);
    }

    /// <summary>两个声道必须用独立随机流，否则 dither 变成可闻的中央相关分量。</summary>
    [Fact]
    public void Channels_UseIndependentDitherStreams()
    {
        const int n = 1 << 14;
        var d = new Dither(DitherMode.HighPassTpdf, null, 1);
        var src = new float[n * 2];                        // 全零输入
        var dst = new short[n * 2];
        d.Quantize(src, n, dst);

        int same = 0;
        for (int i = 0; i < n; i++) if (dst[i * 2] == dst[i * 2 + 1]) same++;
        double corr = (double)same / n;
        output.WriteLine($"左右量化值相同的比例 {corr:P1}（完全相关会是 100%）");
        Assert.True(corr < 0.75, "左右声道 dither 相关性过高");
    }

    /// <summary>关抖动时链路必须是确定性的（44.1k 直通的逐字节一致依赖这一点）。</summary>
    [Fact]
    public void NoDither_IsDeterministic()
    {
        var rng = new Random(8);
        var x = new double[4096];
        for (int i = 0; i < x.Length; i++) x[i] = rng.NextDouble() * 0.6 - 0.3;
        var a = Quantized(x, new Dither(DitherMode.None));
        var b = Quantized(x, new Dither(DitherMode.None));
        Assert.Equal(a, b);
    }
}

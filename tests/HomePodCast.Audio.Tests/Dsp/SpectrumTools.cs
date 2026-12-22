using HomePodCast.Audio.Dsp;

namespace HomePodCast.Audio.Tests.Dsp;

/// <summary>
/// 客观指标测量工具：自写 radix-2 FFT + 超低旁瓣分析窗。<b>不引任何 FFT 库。</b>
///
/// <para><b>测量方法上的两个坑（不注意会得出完全错误的数字）：</b></para>
/// <list type="number">
///   <item><b>分析窗必须用超低旁瓣窗。</b>Hann 窗的主瓣泄漏会把 −147 dBc 的杂散测成 −61 dBc
///     ——差 86 dB 全是泄漏，不是被测物的问题。这里用 Kaiser β=25（旁瓣在 −280 dB 量级），
///     并排除主峰 ±guard 个 bin。</item>
///   <item><b>不要用「整数 bin 对齐」的技巧。</b>48000 → 44100 之后频率不可能同时落在两边的
///     整数 bin 上。用低旁瓣窗 + 排除主瓣，简单可靠。</item>
/// </list>
/// <para>另外：谐波必须单独统计（在 k·h 附近 ±8 bin 求和），否则会被底噪淹没，看不出失真是否变差；
/// 分析前至少丢掉前 Kd + 2000 个输出样本以跳过启动瞬态。</para>
/// <para>出处：docs/research/audio-dsp-chain-48k-to-441k-s16be.md §4.2。</para>
/// </summary>
internal static class SpectrumTools
{
    /// <summary>主峰两侧排除的 bin 数。</summary>
    public const int DefaultGuardBins = 40;

    /// <summary>Kaiser 分析窗的 β。25 → 旁瓣 −280 dB 量级，测 −140 dB 的东西绰绰有余。</summary>
    public const double AnalysisBeta = 25.0;

    /// <summary>原地 radix-2 复数 FFT（Cooley-Tukey，DIT，位反转置换）。长度必须是 2 的幂。</summary>
    public static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        if (n != im.Length || (n & (n - 1)) != 0)
            throw new ArgumentException("长度必须相等且为 2 的幂");

        // 位反转置换
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1.0, ci = 0.0;
                int half = len >> 1;
                for (int k = 0; k < half; k++)
                {
                    int a = i + k, b = a + half;
                    double xr = re[b] * cr - im[b] * ci;
                    double xi = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - xr; im[b] = im[a] - xi;
                    re[a] += xr;        im[a] += xi;
                    double nr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = nr;
                }
            }
        }
    }

    /// <summary>实信号的功率谱（单边，长度 n/2+1）。<paramref name="x"/> 长度必须是 2 的幂。</summary>
    public static double[] PowerSpectrum(ReadOnlySpan<double> x)
    {
        int n = x.Length;
        var re = new double[n];
        var im = new double[n];
        x.CopyTo(re);
        Fft(re, im);
        var p = new double[n / 2 + 1];
        for (int i = 0; i < p.Length; i++) p[i] = re[i] * re[i] + im[i] * im[i];
        return p;
    }

    /// <summary>Kaiser 窗，长度 n，参数 β。与 <c>np.kaiser</c> 同定义（含端点）。</summary>
    public static double[] KaiserWindow(int n, double beta)
    {
        var w = new double[n];
        double denom = ResamplerBank.BesselI0(beta);
        double half = (n - 1) / 2.0;
        for (int i = 0; i < n; i++)
        {
            double r = (i - half) / half;
            w[i] = ResamplerBank.BesselI0(beta * Math.Sqrt(Math.Max(0.0, 1.0 - r * r))) / denom;
        }
        return w;
    }

    /// <summary>加窗（原地返回新数组）。</summary>
    public static double[] Windowed(ReadOnlySpan<double> x, double[] w)
    {
        var y = new double[w.Length];
        for (int i = 0; i < w.Length; i++) y[i] = x[i] * w[i];
        return y;
    }

    /// <summary>单音分析结果，全部单位 dBc（相对基波）。</summary>
    public readonly record struct ToneAnalysis(
        double PeakHz,
        double ThdPlusNoiseDbc,
        double ThdOnlyDbc,
        double NoiseOnlyDbc,
        double WorstSpurDbc);

    /// <summary>
    /// 单音分析：找主峰，把 2..11 次谐波单独统计，其余非主瓣 bin 算噪声。
    /// </summary>
    /// <param name="y">被测信号（长度须是 2 的幂）。</param>
    /// <param name="fs">采样率。</param>
    /// <param name="guard">主峰两侧排除的 bin 数。</param>
    public static ToneAnalysis AnalyzeTone(ReadOnlySpan<double> y, double fs, int guard = DefaultGuardBins)
    {
        int n = y.Length;
        var w = KaiserWindow(n, AnalysisBeta);
        var p = PowerSpectrum(Windowed(y, w));
        double binHz = fs / n;

        int k = 1;
        for (int i = 1; i < p.Length; i++) if (p[i] > p[k]) k = i;

        double sig = 0.0;
        for (int i = Math.Max(0, k - guard); i <= Math.Min(p.Length - 1, k + guard); i++) sig += p[i];

        var mask = new bool[p.Length];              // true = 计入噪声
        for (int i = guard; i < p.Length; i++) mask[i] = true;
        for (int i = Math.Max(0, k - guard); i <= Math.Min(p.Length - 1, k + guard); i++) mask[i] = false;

        double harm = 0.0;
        for (int h = 2; h <= 11; h++)
        {
            int kh = (int)Math.Round((double)k * h);
            if (kh >= p.Length - guard) break;
            for (int i = kh - 8; i <= kh + 8; i++)
            {
                if (i < 0 || i >= p.Length) continue;
                if (mask[i]) { harm += p[i]; mask[i] = false; }
            }
        }

        double noise = 0.0, worst = 0.0;
        for (int i = 0; i < p.Length; i++)
        {
            if (!mask[i]) continue;
            noise += p[i];
            if (p[i] > worst) worst = p[i];
        }

        return new ToneAnalysis(
            k * binHz,
            10.0 * Math.Log10((noise + harm) / sig + 1e-300),
            10.0 * Math.Log10(harm / sig + 1e-300),
            10.0 * Math.Log10(noise / sig + 1e-300),
            10.0 * Math.Log10(worst / sig + 1e-300));
    }

    /// <summary>
    /// 只统计 2..<paramref name="maxHarmonic"/> 次谐波相对基波的功率（dBc）。
    /// 用来验证「开抖动后没有谐波失真，只有底噪抬升」。
    /// </summary>
    public static double HarmonicDistortionDbc(ReadOnlySpan<double> y, double fs,
                                               double toneHz, int maxHarmonic = 9, int guard = 12)
    {
        int n = y.Length;
        var w = KaiserWindow(n, AnalysisBeta);
        var p = PowerSpectrum(Windowed(y, w));
        double binHz = fs / n;

        int k0 = (int)Math.Round(toneHz / binHz);
        double sig = BandPower(p, k0, guard);
        double harm = 0.0;
        for (int h = 2; h <= maxHarmonic; h++)
        {
            double fh = toneHz * h;
            if (fh >= fs / 2 - guard * binHz) break;
            harm += BandPower(p, (int)Math.Round(fh / binHz), guard);
        }
        return 10.0 * Math.Log10(harm / sig + 1e-300);
    }

    /// <summary>某个 bin 附近 ±<paramref name="guard"/> 的功率和。</summary>
    public static double BandPower(double[] p, int center, int guard)
    {
        double s = 0.0;
        for (int i = Math.Max(0, center - guard); i <= Math.Min(p.Length - 1, center + guard); i++) s += p[i];
        return s;
    }

    /// <summary>整段信号的 RMS。</summary>
    public static double Rms(ReadOnlySpan<double> x)
    {
        double s = 0.0;
        for (int i = 0; i < x.Length; i++) s += x[i] * x[i];
        return Math.Sqrt(s / x.Length);
    }

    /// <summary>
    /// A 计权传递函数（dB），IEC 61672 的标准有理式 + 1 kHz 归一化 (+2.00 dB)。
    /// </summary>
    public static double AWeightDb(double f)
    {
        f = Math.Max(f, 1e-6);
        double f2 = f * f;
        double num = 12194.0 * 12194.0 * f2 * f2;
        double den = (f2 + 20.6 * 20.6)
                   * Math.Sqrt((f2 + 107.7 * 107.7) * (f2 + 737.9 * 737.9))
                   * (f2 + 12194.0 * 12194.0);
        return 20.0 * Math.Log10(num / den) + 2.00;
    }

    /// <summary>
    /// A 计权后的 RMS（dBFS(A)，相对满幅 1.0）。频域加权后按 Parseval 求功率，
    /// 免去实现时域 IIR 滤波器（与 Python 参考的 rfft→加权→irfft 等价）。
    /// </summary>
    public static double AWeightedRmsDbfs(ReadOnlySpan<double> x, double fs)
    {
        int n = x.Length;
        var re = new double[n];
        var im = new double[n];
        x.CopyTo(re);
        Fft(re, im);

        double sum = 0.0;
        for (int i = 0; i < n; i++)
        {
            double f = (i <= n / 2 ? i : i - n) * fs / n;
            double g = Math.Pow(10.0, AWeightDb(Math.Abs(f)) / 20.0);
            sum += (re[i] * re[i] + im[i] * im[i]) * g * g;
        }
        double meanSq = sum / ((double)n * n);      // Parseval：Σ|X|²/N² = mean(x²)
        return 10.0 * Math.Log10(meanSq + 1e-300);
    }

    /// <summary>生成正弦（double）。</summary>
    public static double[] Sine(int n, double freq, double fs, double amp = 0.5, double phase = 0.0)
    {
        var x = new double[n];
        for (int i = 0; i < n; i++) x[i] = amp * Math.Sin(2.0 * Math.PI * freq * i / fs + phase);
        return x;
    }

    /// <summary>把单声道 double 变成交错立体声 float（L=R）。</summary>
    public static float[] ToStereoFloat(ReadOnlySpan<double> mono)
    {
        var s = new float[mono.Length * 2];
        for (int i = 0; i < mono.Length; i++)
        {
            float v = (float)mono[i];
            s[i * 2] = v;
            s[i * 2 + 1] = v;
        }
        return s;
    }

    /// <summary>从交错立体声 float 取左声道成 double。</summary>
    public static double[] LeftChannel(ReadOnlySpan<float> stereo, int frames)
    {
        var m = new double[frames];
        for (int i = 0; i < frames; i++) m[i] = stereo[i * 2];
        return m;
    }
}

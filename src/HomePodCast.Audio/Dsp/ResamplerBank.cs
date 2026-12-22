namespace HomePodCast.Audio.Dsp;

/// <summary>
/// 相位主序（phase-major）重采样滤波器组：Kaiser 窗 sinc 原型低通，按 (fs_in, Pf, K, A)
/// 在<b>构造时现场生成</b>，不硬编码任何系数表——因为要同时覆盖 32k/48k/88.2k/96k/192k 等
/// 多种输入率，每种率的 Kd、截止频率都不同。
/// <para>
/// 表摊平成一维 <c>float[(Pf+1)*Kd]</c>，第 p 相位的系数连续存放在 <c>[p*Kd, (p+1)*Kd)</c>。
/// 这样运行时一个输出样本只碰两行连续内存（2×210×4B = 1.7 KB），名义 48→44.1 比率下
/// 只循环碰 147 行 ≈ 124 KB 工作集，L2 常驻。
/// </para>
/// <para>
/// <b>坑（会静默产生 −19 dBc 杂散，不报错）：表必须建 <c>Pf+1</c> 行，不是 <c>Pf</c> 行。</b>
/// 第 <c>Pf</c> 行对应相位 = 1.0，它<b>不等于</b>第 0 行，而等于「第 0 行整体右移一个输入样本」。
/// 直觉上"相位是周期的、用 <c>tab[(ip+1) % Pf]</c> 回绕"是错的：回绕会丢掉整整一个输入样本的
/// 延迟。名义比率下 frac 每 147 个输出回 0 一次，double 累加偶尔算出 0.99999999999
/// → ip = Pf−1、w ≈ 1 → 触发回绕 → 约 1/147 的输出样本错位一个样本。
/// 症状好认：杂散谱线全部落在 44100/147 = 300 Hz 的整数倍上（3300/6900/10200/13500/17100/20400 Hz），
/// 实测把杂散从 −138 dBc 打到 −19 dBc。
/// 出处：docs/research/audio-dsp-chain-48k-to-441k-s16be.md §1.2 与 §10 坑 1。
/// </para>
/// <para>线程安全：构造完成后全只读，可多线程共享。</para>
/// </summary>
public sealed class ResamplerBank
{
    /// <summary>AirPlay 固定输出率。整条 DSP 链的终点，不可配置。</summary>
    public const double FsOut = 44100.0;

    /// <summary>默认相位数。1176 = 147×8，见 <see cref="ResamplerBank(int,int,int,double)"/> 说明。</summary>
    public const int DefaultPhaseCount = 1176;

    /// <summary>默认每输入样本抽头数。K=192 → 阻带 −120.45 dB，通带纹波 ±0.000008 dB。</summary>
    public const int DefaultTapsPerOutput = 192;

    /// <summary>默认阻带衰减（dB）。−120 已在 16 bit dither 底噪（−96.3 dBFS）下面 24 dB。</summary>
    public const double DefaultStopbandDb = 120.0;

    /// <summary>输入采样率（Hz）。等于 44100 时上层应走旁路，本类仍会建表但没人用。</summary>
    public int SampleRateIn { get; }

    /// <summary>相位数 Pf。表实际有 Pf+1 行。</summary>
    public int PhaseCount { get; }

    /// <summary>每个输出样本的抽头数 Kd = ceil(K/g) 凑偶，g = min(1, 44100/fs_in)。</summary>
    public int TapCount { get; }

    /// <summary>摊平的系数表，长度 (Pf+1)*Kd，第 p 行起点 p*Kd。float32 足够：
    /// 实测 float32 表 −138.65 dBc vs float64 表 −139.01 dBc，只差 0.36 dB，却省一半内存。</summary>
    public float[] Table { get; }

    /// <summary>通带上界（Hz）= min(20000, 0.91·f_lim)。</summary>
    public double PassbandHz { get; }

    /// <summary>阻带起点（Hz）= f_lim = min(fs_in, 44100)/2。</summary>
    public double StopbandHz { get; }

    /// <summary>Kaiser β，由阻带衰减经验公式得出。48k/120 dB 下 = 12.26526。</summary>
    public double KaiserBetaValue { get; }

    /// <summary>
    /// 群延迟，单位「输入样本」。等于 Kd/2 —— 第一个输出样本对应的连续位置就是输入索引 Kd/2
    /// （见 <see cref="PolyphaseResampler"/> 里 posInt 的初值）。上层算延迟预算时要用。
    /// </summary>
    public double GroupDelayInputFrames => TapCount / 2.0;

    /// <summary>群延迟，单位「输出（44100 Hz）帧」。= Kd/2 · 44100/fs_in。48k 下 ≈ 96.5 帧 = 2.19 ms。</summary>
    public double GroupDelayOutputFrames => GroupDelayInputFrames * FsOut / SampleRateIn;

    /// <summary>群延迟秒数。48k/Kd=210 下 = 2.1875 ms。</summary>
    public double GroupDelaySeconds => GroupDelayInputFrames / SampleRateIn;

    /// <summary>
    /// 建表。
    /// </summary>
    /// <param name="sampleRateIn">输入采样率。</param>
    /// <param name="phaseCount">
    /// 相位数 Pf。默认 1176 = 147×8：这个值不只是"够好"（−135.8 dBc），它还有一个强测试性质——
    /// 名义 48→44.1 比率下 frac·Pf 恒为整数 → 插值权重 w ≡ 0 → 变比率引擎与「精确 147/160
    /// 有理多相」参考实现逐位可比。内存吃紧可降到 512（−121 dBc，仍在 dither 底噪下 28 dB）。
    /// 误差随 Pf 干净地按 12 dB/倍频程下降（∝ 1/Pf²）。
    /// </param>
    /// <param name="tapsPerOutput">
    /// 每输入样本抽头数 K。经验公式 K = (A−8)·fs_in/(14.357·Δf)：48k/Δf=2050 下
    /// A=100 → 150，A=120 → 183，A=140 → 215。取 192 留余量。
    /// </param>
    /// <param name="stopbandDb">阻带衰减 A（dB），决定 Kaiser β。</param>
    public ResamplerBank(int sampleRateIn,
                         int phaseCount = DefaultPhaseCount,
                         int tapsPerOutput = DefaultTapsPerOutput,
                         double stopbandDb = DefaultStopbandDb)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRateIn, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(phaseCount, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(tapsPerOutput, 8);

        SampleRateIn = sampleRateIn;
        PhaseCount   = phaseCount;

        // 通带/阻带边界：绑定到两端 Nyquist 的较小者。
        // 上采样（fs_in < 44100）时 f_lim = fs_in/2，是输入自己的 Nyquist；
        // 下采样时 f_lim = 22050，是输出的 Nyquist。两种情况这一条公式都对。
        double fLim = Math.Min(sampleRateIn, FsOut) / 2.0;
        PassbandHz  = Math.Min(20000.0, 0.91 * fLim);
        StopbandHz  = fLim;

        // g < 1 表示在下采样，需要把连续核在时间上拉宽 1/g 倍（否则截止频率会按输入率算错）。
        double g   = Math.Min(1.0, FsOut / sampleRateIn);
        double fcN = 0.5 * (PassbandHz + StopbandHz) / sampleRateIn;   // cycles / input-sample

        int kd = (int)Math.Ceiling(tapsPerOutput / g);
        if ((kd & 1) != 0) kd++;                                       // 抽头数凑偶，中心落在 kd/2−1
        TapCount = kd;

        double beta = KaiserBeta(stopbandDb);
        KaiserBetaValue = beta;
        double i0Beta = BesselI0(beta);
        double halfK  = tapsPerOutput / 2.0;                           // 窗支撑半宽（拉宽后的坐标）

        var tab = new float[(phaseCount + 1) * kd];
        Span<double> row = kd <= 1024 ? stackalloc double[kd] : new double[kd];

        for (int p = 0; p <= phaseCount; p++)                          // <<< 是 <=，不是 <。见类注释坑说明。
        {
            double sum = 0.0;
            for (int k = 0; k < kd; k++)
            {
                double tau = (k - kd / 2.0 + 1.0) - (double)p / phaseCount;   // 单位：输入样本
                double a   = g * tau;                                          // 窗自变量（拉宽后）
                double v;
                if (Math.Abs(a) > halfK)
                {
                    v = 0.0;                                                   // 窗外硬截零
                }
                else
                {
                    double r = Math.Min(1.0, Math.Abs(a) / halfK);
                    double w = BesselI0(beta * Math.Sqrt(Math.Max(0.0, 1.0 - r * r))) / i0Beta;
                    v = Sinc(2.0 * fcN * tau) * w;
                }
                row[k] = v;
                sum += v;
            }

            // 每相位单独归一化 DC 增益为 1。不做的话各相位增益散布约 1e-4，
            // 会以「相位切换频率」（44100/147 = 300 Hz 及其谐波）调制信号幅度。
            double inv = 1.0 / sum;
            int off = p * kd;
            for (int k = 0; k < kd; k++) tab[off + k] = (float)(row[k] * inv);
        }

        Table = tab;
    }

    /// <summary>归一化 sinc：sin(πx)/(πx)，sinc(0) = 1。与 numpy 的 <c>np.sinc</c> 同定义。</summary>
    public static double Sinc(double x)
    {
        if (x == 0.0) return 1.0;
        double px = Math.PI * x;
        return Math.Sin(px) / px;
    }

    /// <summary>
    /// Kaiser β 经验公式（A = 阻带衰减 dB）。三段式，来自 Kaiser 原始经验拟合，
    /// 与 <c>scipy.signal.kaiser_beta</c> / tools/gen_resampler_coeffs.py 的 <c>kaiser_beta</c> 一致。
    /// </summary>
    public static double KaiserBeta(double stopbandDb) =>
        stopbandDb > 50.0  ? 0.1102 * (stopbandDb - 8.7)
      : stopbandDb >= 21.0 ? 0.5842 * Math.Pow(stopbandDb - 21.0, 0.4) + 0.07886 * (stopbandDb - 21.0)
      :                      0.0;

    /// <summary>
    /// 第一类零阶修正贝塞尔函数 I0(x)，级数展开 Σ((x/2)^k/k!)²。
    /// double 下 β=12.3 时约 30 项收敛；与 <c>np.i0</c> 在 1e-15 相对精度内一致。
    /// </summary>
    public static double BesselI0(double x)
    {
        double sum = 1.0, term = 1.0, half = x * 0.5;
        for (int k = 1; k < 128; k++)
        {
            double f = half / k;
            term *= f * f;
            sum  += term;
            if (term < sum * 1e-17) break;
        }
        return sum;
    }

    /// <summary>
    /// 经验公式：达到阻带衰减 A、过渡带宽 Δf 所需的「每输入样本抽头数」。
    /// 注意它<b>只跟输入率和过渡带宽有关，跟插值倍数 L 无关</b>——这是相位主序结构的性质。
    /// </summary>
    public static double RequiredTapsPerOutput(double stopbandDb, double sampleRateIn, double transitionHz) =>
        (stopbandDb - 8.0) * sampleRateIn / (14.357 * transitionHz);
}

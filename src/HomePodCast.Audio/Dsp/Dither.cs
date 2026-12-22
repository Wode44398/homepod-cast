using System.Buffers.Binary;

namespace HomePodCast.Audio.Dsp;

/// <summary>抖动类型（底层）。UI 三档见 <see cref="DitherProfile"/>。</summary>
public enum DitherMode
{
    /// <summary>不加抖动。量化误差与信号相关 → 稳态正弦上表现为谐波失真，低电平淡出时表现为
    /// 噪声调制（granulation）。人耳对后者极其敏感，比高 4.8 dB 的平稳底噪难听得多。</summary>
    None,

    /// <summary>平坦 TPDF（两个独立 ±0.5 LSB 均匀分布之和，2 LSB 峰峰）。
    /// 使总误差的一阶和二阶矩都与信号独立（Lipshitz/Vanderkooy 定理），
    /// 这是达到该性质的最低阶抖动。RPDF 只能去掉一阶（失真），去不掉噪声调制。</summary>
    Tpdf,

    /// <summary>高通 TPDF：<c>d[n] = u[n] − u[n−1]</c>。边缘分布仍是三角（两个独立均匀之差），
    /// Lipshitz 条件仍满足；功率谱是 |2sin(πf/fs)|²，总功率不变但能量挪到高频。
    /// 实测 A 计权 −100.37 dB(A)，比平坦 TPDF 的 −98.76 好 1.6 dB，代价是一行代码 + 一个变量。
    /// <b>这是默认值。</b></summary>
    HighPassTpdf,
}

/// <summary>UI 三档抖动设置。</summary>
public enum DitherProfile
{
    /// <summary>关闭。只在做逐位一致性验证（44.1 kHz 直通）时用，正常播放不要选。</summary>
    Off,

    /// <summary>仅 TPDF（实际用高通 TPDF，白送 1.6 dB A 计权）。<b>推荐默认。</b></summary>
    TpdfOnly,

    /// <summary>TPDF + 噪声整形。<b>实测在 44.1 kHz 下按 A 计权是负收益</b>，见
    /// <see cref="Dither.Shaper3rdOrderSpan18"/> 注释。给想折腾的用户留的开关。</summary>
    TpdfNoiseShaped,
}

/// <summary>
/// float32 → s16 大端。<b>顺序严格按规格 §2.5，搞错顺序不会报错、只会静默劣化：</b>
/// <code>
/// ④ 硬限幅到 [−1, +1]（float 域）      ← 必须在 dither 前
/// ⑤ × 32768                           ← 转 LSB 单位
/// ⑥ 减去噪声整形反馈（如启用）
/// ⑦ 加 dither（HP-TPDF，LSB 单位）
/// ⑧ floor(v + d + 0.5)                ← 与 Python 参考实现同定义（round-half-up，不是 away-from-zero）
/// ⑨ clamp 到 [−32768, +32767]          ← 整形/dither 可能再顶出去
/// ⑩ 把 ⑨ 后的实际误差喂回整形环，并夹到 ±2 LSB 防发散
/// ⑪ byteswap → 大端 s16，交错 L,R
/// </code>
/// <para>
/// <b>为什么 ④ 在 ⑦ 前</b>：dither 加在削幅之后，保证削幅本身也被 dither 覆盖，
/// 且不会因为 dither 把一个刚好 1.0 的样本推到 32768.4 而在 ⑨ 处产生一个未被 dither 的硬截断。
/// <b>为什么 ⑨ 之后还要 ⑩ 的夹紧</b>：整形环把削幅误差（可能上千 LSB）反馈回去会瞬间发散成啸叫。
/// </para>
/// <para>
/// <b>为什么 ×32768 而不是 ×32767</b>：−1.0 → −32768（精确满刻度），+1.0 → 32768 → clamp 32767。
/// 这是 libsndfile / 绝大多数专业工具的约定：正负满刻度只差 1 LSB（−90 dB 的直流非对称，无关紧要），
/// 换来 −1.0 的精确表示和「乘数就是 2^15」。用 ×32767「避免削幅」是把整个信号衰减 0.00026 dB
/// 换心理安慰，同时把 −1.0 映射成 −32767 破坏了对称满刻度。
/// </para>
/// <para>
/// <b>float32 真的会 &gt; 1.0</b>，两个来源：(1) WASAPI 共享模式的混音在 float 域进行，
/// 多路流相加 + APO 效果可以超过 ±1.0；(2) 重采样本身会过冲（理论上界 = 各相位系数 L1 范数
/// 最大值 = 2.6015 = +8.30 dB；实测 1 kHz 方波 +2.12 dBFS、满幅白噪 +4.28 dBFS）。
/// 正常音乐削幅数恒为 0，但「响度战争」母带过完重采样会真的超 +2…+3 dBFS。
/// </para>
/// <para>出处：docs/research/audio-dsp-chain-48k-to-441k-s16be.md §2。</para>
/// <para><b>线程安全：无。</b>持有 RNG 与整形历史，只能单线程调用。</para>
/// </summary>
public sealed class Dither
{
    /// <summary>满刻度乘数 2^15。见类注释「为什么 ×32768」。</summary>
    public const double FullScale = 32768.0;

    /// <summary>
    /// 2 阶整形器，span 12 dB。NTF a = 1, −1.0054528188, +0.3755397710；c = −a。
    /// 这一组是<b>本项目按 Gerzon–Craven 正统做法（ATH 倒数加权 + Levinson-Durbin）实测出来的</b>，
    /// 不是从记忆里默写的 Lipshitz / SoX shibata 表。实测 A 计权 −99.98 dB(A)。
    /// </summary>
    public static readonly double[] Shaper2ndOrderSpan12 = [1.0054528188, -0.3755397710];

    /// <summary>
    /// 3 阶整形器，span 18 dB。实测 A 计权 −98.43 dB(A)。
    /// <b>注意：它比不整形（−100.37 dB(A)）更差。</b>实测的 20 个整形器（2–9 阶 × 4 档激进度
    /// + 经典 (1−z⁻¹)²）没有一个赢过 HP-TPDF。物理原因：44.1 kHz 只有 20–22.05 kHz 这 2 kHz
    /// 的「垃圾桶」，而 A 计权在 20 kHz 处只衰减约 −9 dB，往那儿倒噪声几乎白倒。
    /// （换 ATH 加权评价会得出相反结论——选哪把尺子就得到哪个结论，这正是这个话题吵了 30 年的原因。）
    /// 目标设备是智能音箱，−96 dBFS 平坦底噪在任何现实听音条件下都低于房间本底 30 dB 以上，
    /// 所以默认不整形。
    /// </summary>
    public static readonly double[] Shaper3rdOrderSpan18 = [0.9034856487, -0.1025375847, -0.2715216281];

    /// <summary>3 阶整形器，span 24 dB（更激进）。实测 A 计权 −96.86 dB(A)。</summary>
    public static readonly double[] Shaper3rdOrderSpan24 = [1.3277479633, -0.6835433180, 0.0103242001];

    /// <summary>最简 2 阶 (1−z⁻¹)²：c = +2, −1。极简、绝对稳定，但 A 计权 −95.06，比不整形差 5.3 dB。</summary>
    public static readonly double[] ShaperSimpleSecondDifference = [2.0, -1.0];

    private readonly DitherMode _mode;
    private readonly double[]? _shaper;
    private readonly Random _rngL;
    private readonly Random _rngR;
    private readonly double[] _histL;
    private readonly double[] _histR;
    private double _prevUL;      // HP-TPDF 的 u[n−1]，左
    private double _prevUR;      // HP-TPDF 的 u[n−1]，右

    /// <summary>累计被硬限幅的<b>样本</b>数（不是帧；L/R 各算一个）。正常音乐应恒为 0。</summary>
    public long ClippedSamples { get; private set; }

    /// <summary>抖动模式。</summary>
    public DitherMode Mode => _mode;

    /// <summary>是否启用了噪声整形。</summary>
    public bool NoiseShapingEnabled => _shaper is not null;

    /// <param name="mode">抖动模式。</param>
    /// <param name="shaper">
    /// 噪声整形误差反馈系数 c（<c>v -= Σ c[k]·hist[k]</c>）。null = 不整形（<b>推荐</b>）。
    /// </param>
    /// <param name="seed">
    /// 随机种子。null = 用系统熵（生产）。给定值 = 可复现（单测）。
    /// <b>两个声道永远用独立的随机流</b>：共用会让 dither 变成相关的单声道分量，在中央成像里可闻。
    /// </param>
    public Dither(DitherMode mode = DitherMode.HighPassTpdf, double[]? shaper = null, int? seed = null)
    {
        _mode = mode;
        _shaper = shaper is { Length: > 0 } ? shaper : null;
        int n = _shaper?.Length ?? 0;
        _histL = new double[Math.Max(n, 1)];
        _histR = new double[Math.Max(n, 1)];

        _rngL = seed is null ? new Random() : new Random(seed.Value);
        _rngR = seed is null ? new Random() : new Random(unchecked(seed.Value ^ 0x5DEECE66));

        _prevUL = _rngL.NextDouble() - 0.5;
        _prevUR = _rngR.NextDouble() - 0.5;
    }

    /// <summary>按 UI 三档构造。</summary>
    public static Dither FromProfile(DitherProfile profile, int? seed = null) => profile switch
    {
        DitherProfile.Off             => new Dither(DitherMode.None, null, seed),
        DitherProfile.TpdfOnly        => new Dither(DitherMode.HighPassTpdf, null, seed),
        DitherProfile.TpdfNoiseShaped => new Dither(DitherMode.HighPassTpdf, Shaper3rdOrderSpan18, seed),
        _ => throw new ArgumentOutOfRangeException(nameof(profile)),
    };

    /// <summary>
    /// 交错立体声 float（±1.0 名义）→ <b>大端</b> s16 交错 L,R。
    /// <paramref name="dst"/> 需要 <paramref name="frames"/>*4 字节，产出可直接喂 packet framer
    /// （framer <b>不要再 byteswap 一次</b>）。
    /// </summary>
    public void Convert(ReadOnlySpan<float> src, int frames, Span<byte> dst)
    {
        int o = 0;
        for (int i = 0; i < frames; i++)
        {
            short l = QuantizeOne(src[i * 2],     _rngL, ref _prevUL, _histL);
            short r = QuantizeOne(src[i * 2 + 1], _rngR, ref _prevUR, _histR);
            BinaryPrimitives.WriteInt16BigEndian(dst[o..], l); o += 2;
            BinaryPrimitives.WriteInt16BigEndian(dst[o..], r); o += 2;
        }
    }

    /// <summary>同 <see cref="Convert"/>，但输出主机序 <see cref="short"/>（单测/分析用）。</summary>
    public void Quantize(ReadOnlySpan<float> src, int frames, Span<short> dst)
    {
        for (int i = 0; i < frames; i++)
        {
            dst[i * 2]     = QuantizeOne(src[i * 2],     _rngL, ref _prevUL, _histL);
            dst[i * 2 + 1] = QuantizeOne(src[i * 2 + 1], _rngR, ref _prevUR, _histR);
        }
    }

    /// <summary>清零整形历史与削幅计数（流重启用）。RNG 状态不重置。</summary>
    public void Reset()
    {
        Array.Clear(_histL);
        Array.Clear(_histR);
        ClippedSamples = 0;
    }

    private short QuantizeOne(float x, Random rng, ref double prevU, double[] hist)
    {
        // ④ float 域硬限幅。NaN 也在这里被吃掉（两个比较都为 false → s 保持 NaN，
        //    所以显式判一次，否则 NaN 会一路穿到 (short) 转换变成 0 且不计数）。
        double s = x;
        if (double.IsNaN(s)) { s = 0.0; ClippedSamples++; }
        else if (s > 1.0)  { s = 1.0;  ClippedSamples++; }
        else if (s < -1.0) { s = -1.0; ClippedSamples++; }

        // ⑤ 转 LSB 单位
        double v = s * FullScale;

        // ⑥ 噪声整形反馈
        var c = _shaper;
        if (c is not null)
            for (int k = 0; k < c.Length; k++) v -= c[k] * hist[k];

        // ⑦ dither（LSB 单位）
        double d;
        switch (_mode)
        {
            case DitherMode.Tpdf:
                d = (rng.NextDouble() - 0.5) + (rng.NextDouble() - 0.5);
                break;
            case DitherMode.HighPassTpdf:
                double u = rng.NextDouble() - 0.5;
                d = u - prevU;
                prevU = u;
                break;
            default:
                d = 0.0;
                break;
        }

        // ⑧ 取整 ⑨ clamp
        double q = Math.Floor(v + d + 0.5);
        if (q > 32767.0) q = 32767.0;
        else if (q < -32768.0) q = -32768.0;

        // ⑩ 反馈实际误差，夹到 ±2 LSB 防发散
        if (c is not null)
        {
            double e = q - v;
            if (e > 2.0) e = 2.0;
            else if (e < -2.0) e = -2.0;
            for (int k = hist.Length - 1; k > 0; k--) hist[k] = hist[k - 1];
            hist[0] = e;
        }

        return (short)q;
    }
}

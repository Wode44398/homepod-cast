namespace HomePodCast.Audio.Dsp;

/// <summary>
/// 立体声流式重采样器：任意 fs_in → 44100，比率可在<b>运行时</b>用 ppm 微调（时钟漂移校正）。
/// <para>
/// 结构：可变比率相位主序滤波器组 + 相位间线性插值（libresample / SoX / libsamplerate 同族）。
/// 一套代码同时覆盖 48000→44100（步进 160/147）、96000/88200/32000 等其它率、
/// 44100 旁路、以及 ±ppm 漂移微调（<b>只改步进，系数表一个字节都不动</b>）。
/// </para>
/// <para>
/// <b>为什么不用「固定 147/160 精确有理多相」</b>：漂移校正要求比值可连续微调，
/// 而离散地切换 L/M 会造成相位跳变（咔哒声）。
/// <b>为什么不用 Farrow</b>：Farrow 是给「相位表放不下」的嵌入式场景准备的；PC 上一张 966 KiB
/// 的表 + 线性相位插值已经做到 −135.8 dBc，比 3 阶 Farrow 更好且更简单。
/// 实测 trim 从 0 到 ±2000 ppm，杂散稳定在 −135.8 dBc，与 trim 大小无关。
/// 出处：docs/research/audio-dsp-chain-48k-to-441k-s16be.md §1、§3.3。
/// </para>
/// <para>
/// <b>44100 输入必须真旁路</b>，不能「过一遍比率为 1 的滤波器」：那会白白吃掉 2.2 ms 群延迟 +
/// CPU + 一层数值噪声，而且破坏「无损直通」。实测旁路路径量化后与直接量化逐字节相同。
/// </para>
/// <para><b>线程安全：无。</b>只能从一个线程调用（捕获线程）。<see cref="SetTrimPpm"/> 也是。</para>
/// </summary>
public sealed class PolyphaseResampler
{
    /// <summary>trim 的硬限幅（ppm）。超出这个范围说明时钟差已经不是「漂移」而是「配置错误」。</summary>
    public const double MaxAbsTrimPpm = 500.0;

    private readonly ResamplerBank _bank;
    private readonly float[] _table;
    private readonly int _kd;          // 抽头数 Kd
    private readonly int _half;        // Kd/2
    private readonly int _pf;          // 相位数 Pf（表有 Pf+1 行）
    private readonly bool _bypass;
    private readonly double _nominalStep;
    private readonly float[] _coef;    // 每输出样本的插值后系数（复用，不分配）

    private float[] _buf;              // 交错 L,R 的输入历史
    private long _bufBase;             // _buf[0] 对应的绝对输入帧索引
    private int _count;                // _buf 中有效帧数
    private long _posInt;              // 位置整数部分（绝对输入帧索引）
    private double _posFrac;           // 位置小数部分 ∈ [0,1)
    private long _stepInt;
    private double _stepFrac;
    private double _trimPpm;

    /// <summary>当前漂移微调（ppm）。稳态下应等于本机声卡时钟相对 QPC 的误差 ε。</summary>
    public double TrimPpm => _trimPpm;

    /// <summary>是否走旁路（fs_in == 44100）。旁路下输出与输入逐 float 相同。</summary>
    public bool IsBypass => _bypass;

    /// <summary>底层系数表。</summary>
    public ResamplerBank Bank => _bank;

    /// <summary>群延迟（输出 44100 Hz 帧）。旁路时为 0。上层算延迟预算要用。</summary>
    public double GroupDelayOutputFrames => _bypass ? 0.0 : _bank.GroupDelayOutputFrames;

    /// <summary>群延迟秒数。旁路时为 0。</summary>
    public double GroupDelaySeconds => _bypass ? 0.0 : _bank.GroupDelaySeconds;

    /// <summary>缓冲区里尚未被消耗的输入帧数（诊断用）。</summary>
    public int BufferedInputFrames => _count;

    /// <param name="bank">系数表。</param>
    /// <param name="maxInputFramesPerCall">
    /// 预期单次 <see cref="Process"/> 的最大输入帧数。用来预分配历史缓冲，
    /// 使稳态下<b>不发生任何分配</b>（超了会 Array.Resize，那是安全阀不是常态）。
    /// </param>
    /// <param name="allowBypass">
    /// 输入正好 44100 时是否走真旁路（直接 CopyTo，比特透明、群延迟 0）。
    ///
    /// <b>开着漂移控制时必须传 false。</b>旁路分支根本不看步进，
    /// <see cref="SetTrimPpm"/> 的输出会被整个丢掉 —— PI 环照常算、照常输出，
    /// 但一个样本都不会被微调，**不报任何错**，表现为长时间播放后开始周期性爆音。
    ///
    /// 这里有个真取舍：旁路是比特透明的，理论音质更高；但声卡时钟与 QPC 差几十 ppm 时，
    /// 不修漂移就得靠拼接兜底来吸收（50 ppm 下约每 160 秒来一次 5 ms 交叉淡化）。
    /// 连续的 ±ppm 微调远好过周期性拼接，而单位比的 Kaiser 窗 sinc 在设计上就是透明的
    /// （通带纹波 ±0.1 dB、阻带 −100 dB），所以生产路径选后者。
    /// </param>
    public PolyphaseResampler(ResamplerBank bank, int maxInputFramesPerCall = 8192, bool allowBypass = true)
    {
        ArgumentNullException.ThrowIfNull(bank);
        _bank  = bank;
        _table = bank.Table;
        _kd    = bank.TapCount;
        _half  = _kd / 2;
        _pf    = bank.PhaseCount;
        _bypass = allowBypass && bank.SampleRateIn == (int)ResamplerBank.FsOut;
        _nominalStep = bank.SampleRateIn / ResamplerBank.FsOut;
        _coef  = new float[_kd];

        SetStep(_nominalStep);

        // 容量 = 一次输入 + 一个滤波器长度的历史 + 余量。乘 2 是 L/R 交错。
        int cap = Math.Max(maxInputFramesPerCall * 2 + _kd * 4, 16384);
        _buf = new float[cap * 2];

        // 第一个输出样本的卷积窗是 [posInt−half+1, posInt+half]，
        // 取 posInt = half 让它落在 [1, Kd]，与 Python 参考实现（t = float(H)）逐样本对齐。
        _posInt  = _half;
        _posFrac = 0.0;
    }

    /// <summary>
    /// 设置漂移微调（ppm）。
    /// <para>
    /// 符号约定：<b>正值 = 每个输出样本多消耗输入 = 输出率降低 = 队列水位上升被抑制</b>。
    /// 稳态时 trim 收敛到声卡时钟误差 ε（输出率 ≈ fs_out·(1 + ε − trim)）。
    /// </para>
    /// <para>
    /// 音高影响可忽略：100 ppm = 0.173 音分，500 ppm = 0.865 音分，
    /// 而稳态音高辨别阈（JND）约 5–10 音分。真正要限的是<b>变化率</b>（快速变化会产生 FM 边带），
    /// 那由 <see cref="DriftController"/> 的 20 ppm/s 斜率限负责，本类不管。
    /// </para>
    /// </summary>
    public void SetTrimPpm(double ppm)
    {
        if (double.IsNaN(ppm)) return;
        _trimPpm = Math.Clamp(ppm, -MaxAbsTrimPpm, MaxAbsTrimPpm);
        SetStep(_nominalStep * (1.0 + _trimPpm * 1e-6));
    }

    private void SetStep(double step)
    {
        _stepInt  = (long)Math.Floor(step);
        _stepFrac = step - _stepInt;
    }

    /// <summary>当前实际步进（输入样本 / 输出样本）。</summary>
    public double Step => _stepInt + _stepFrac;

    /// <summary>不再追加输入的前提下还能产出多少输出帧。</summary>
    public int Available
    {
        get
        {
            if (_bypass) return _count;
            double last = _bufBase + _count - 1 - _half;      // posInt 的最大可取值
            double pos  = _posInt + _posFrac;
            double step = Step;
            if (last < pos || step <= 0) return 0;
            return (int)((last - pos) / step) + 1;
        }
    }

    /// <summary>
    /// 追加输入并产出。
    /// </summary>
    /// <param name="src">交错立体声 float32，前 <paramref name="frames"/>*2 个元素有效。</param>
    /// <param name="frames">输入帧数。可以是 0（只榨干已缓冲的输入）。</param>
    /// <param name="dst">交错立体声 float32 输出缓冲。写不下的输入会留在内部缓冲里，下次继续。</param>
    /// <returns>写入 <paramref name="dst"/> 的帧数。</returns>
    public int Process(ReadOnlySpan<float> src, int frames, Span<float> dst)
    {
        Append(src, frames);
        int cap = dst.Length / 2;
        if (cap == 0) return 0;

        if (_bypass)
        {
            int n = Math.Min(_count, cap);
            _buf.AsSpan(0, n * 2).CopyTo(dst);
            Consume(n);
            return n;
        }

        var tab = _table;
        var coef = _coef;
        int kd = _kd;
        int outFrames = 0;
        long lastUsable = _bufBase + _count - 1 - _half;

        while (outFrames < cap && _posInt <= lastUsable)
        {
            double fq = _posFrac * _pf;
            int ip = (int)fq;
            double w = fq - ip;

            // 防御：理论上 _posFrac < 1 保证 ip ≤ Pf−1，但 _posFrac 极端接近 1 时
            // (1−2^−53)·1176 可能舍入到恰好 1176.0，那会让 ip+1 行越界。
            // 概率极低但后果是 IndexOutOfRange，值一条分支。
            if (ip >= _pf) { ip = _pf - 1; w = 1.0; }

            int o0 = ip * kd;
            if (w == 0.0)
            {
                // 名义 48→44.1 且 Pf 是 147 的倍数时 w 恒为 0，整条插值省掉。
                tab.AsSpan(o0, kd).CopyTo(coef);
            }
            else
            {
                int o1 = o0 + kd;                       // 合法：表有 Pf+1 行，见 ResamplerBank 的坑说明
                for (int k = 0; k < kd; k++)
                    coef[k] = (float)(tab[o0 + k] + w * (tab[o1 + k] - tab[o0 + k]));
            }

            int b = (int)(_posInt - _half + 1 - _bufBase) * 2;
            // 累加器必须是 double：210 个乘加，float32 累加的相对误差 ≈ sqrt(210)·2^−24 ≈ 8.6e−7
            // （−121 dB），刚好压在指标线上没有余量。x64 上 double 标量 FMA 一样快，别省。
            double accL = 0.0, accR = 0.0;
            for (int k = 0; k < kd; k++, b += 2)
            {
                double c = coef[k];
                accL += c * _buf[b];
                accR += c * _buf[b + 1];
            }
            dst[outFrames * 2]     = (float)accL;
            dst[outFrames * 2 + 1] = (float)accR;
            outFrames++;

            // 两段式位置累加：绝不用单个 double。跑几小时后 double 会掉精度，
            // 而且 frac 会在 0 附近抖到 0.9999999 触发上面那条防御分支（本质上就是坑 1）。
            _posInt  += _stepInt;
            _posFrac += _stepFrac;
            if (_posFrac >= 1.0) { _posFrac -= 1.0; _posInt++; }
        }

        long keepFrom = _posInt - _half + 1;
        Consume((int)Math.Max(0, Math.Min(_count, keepFrom - _bufBase)));
        return outFrames;
    }

    /// <summary>
    /// 清空内部状态（流重启 / glitch 后重新对齐用）。
    /// 注意这会丢掉滤波器历史，重启后前 Kd/2 个输出样本有瞬态——
    /// 上层若在意应丢弃前 Kd 个输出帧。
    /// </summary>
    public void Reset()
    {
        _count = 0;
        _bufBase = 0;
        _posInt = _half;
        _posFrac = 0.0;
    }

    private void Append(ReadOnlySpan<float> src, int frames)
    {
        if (frames <= 0) return;
        int need = (_count + frames) * 2;
        if (need > _buf.Length)
            Array.Resize(ref _buf, Math.Max(need, _buf.Length * 2));   // 安全阀：稳态不该走到这
        src[..(frames * 2)].CopyTo(_buf.AsSpan(_count * 2));
        _count += frames;
    }

    private void Consume(int frames)
    {
        if (frames <= 0) return;
        int rem = _count - frames;
        if (rem > 0) Array.Copy(_buf, frames * 2, _buf, 0, rem * 2);
        _count = rem;
        _bufBase += frames;
    }
}

namespace HomePodCast.Audio.Dsp;

/// <summary>
/// 时钟漂移控制器：前馈（WASAPI 时间戳最小二乘率估计）+ 反馈（水位 PI），
/// 输出 ±ppm 的重采样比微调喂给 <see cref="PolyphaseResampler.SetTrimPpm"/>。
///
/// <para><b>先把问题定义对</b>（很多人这里想错）：在 AirPlay/RAOP 的 NTP 模式里<b>我们是时间主</b>
/// ——我们跑 timing server、每秒发 sync 包声明 rtptime↔NTP 映射，HomePod 自己做自适应重采样
/// 跟随我们的时间线。所以<b>我们不需要知道 HomePod 的晶振有多少 ppm</b>。真正要解决的是本机
/// 内部两个时钟之差：</para>
/// <list type="bullet">
///   <item>声卡采样时钟（驱动 WASAPI 捕获，决定我们<b>收到</b>多少帧）：消费级 ±20…±100 ppm</item>
///   <item>QPC 单调时钟（驱动 pacing 与 NTP 时间戳，决定我们<b>发出</b>多少帧）：通常 &lt;±10 ppm</item>
/// </list>
/// <para>两者之差 ε 让队列单调涨/落：10 ppm → 1 小时 36 ms；50 ppm → 180 ms；100 ppm → 360 ms。
/// 不管的话队列见底就补静音/重复包（爆音），队列涨爆就延迟越来越大。</para>
///
/// <para><b>两种发送端架构下环路是同一个</b>（<see cref="Update"/> 的第一个参数含义不同而已）：</para>
/// <list type="table">
///   <item><term>A 定速 pacer</term><description>传队列帧数 q，<see cref="TargetFrames"/> = 4410（100 ms）</description></item>
///   <item><term>B 推送直发</term><description>传时间线误差 d + target，<see cref="TargetFrames"/> = 0，
///     <see cref="SmoothTauSec"/> 建议提到 4 s（d 只在整包边界更新，量化噪声更大）</description></item>
/// </list>
/// <para>两者被控对象完全相同（<c>dq/dt = fs_out·(ε − trim)</c> 与 <c>dd/dt = fs_out·(ε − trim)</c>
/// 都是同一个纯积分器），所以整定参数一字不用改。
/// 因此把第一个参数理解为<b>「产出进度误差（帧）」</b>更准确。</para>
///
/// <para><b>PI 环不负责初始填充。</b>500 ppm 限幅下补 4410 帧要 200 s。
/// 正确做法是在 RECORD 之前把缓冲预填到目标水位（我们完全控制流启动时机），然后 <see cref="Prime"/>。</para>
///
/// <para>出处：docs/research/audio-dsp-chain-48k-to-441k-s16be.md §3。</para>
/// <para><b>线程安全：无。</b><see cref="PushClockSample"/> 在捕获线程、<see cref="Update"/> 在
/// pacer 线程的话需要外部同步（或把两者放同一线程）。</para>
/// </summary>
public sealed class DriftController
{
    /// <summary>AirPlay 输出率。</summary>
    public const double FsOut = 44100.0;

    /// <summary>环路自然频率 ωn = 2π/200 s。选 200 s 是实测折中：Tn=100 s 队列只动 23 帧但
    /// 对抖动更敏感；Tn=400 s 队列动 85 帧且 300 s 后仍有 0.21 ms 波动。</summary>
    public const double NaturalFrequencyRadPerSec = 2.0 * Math.PI / 200.0;

    /// <summary>阻尼比 ζ = 1（临界阻尼）。实测 0.7/1.0/1.5 都能工作（峰值 4464/4453/4442 帧），
    /// 取 1.0，<b>不要欠阻尼</b>。</summary>
    public const double DampingRatio = 1.0;

    /// <summary>积分增益 Ki = ωn²/fs_out = 2.23801e−8（每帧每秒）。</summary>
    public static readonly double Ki = NaturalFrequencyRadPerSec * NaturalFrequencyRadPerSec / FsOut;

    /// <summary>比例增益 Kp = 2ζωn/fs_out = 1.42476e−6（每帧）≈ 62.8 ppm 每 ms 队列误差。</summary>
    public static readonly double Kp = 2.0 * DampingRatio * NaturalFrequencyRadPerSec / FsOut;

    /// <summary>目标水位（帧）。架构 A：4410 = 100 ms。架构 B：0。</summary>
    public double TargetFrames { get; init; } = 4410.0;

    /// <summary>trim 限幅（ppm）。超过这个值说明不是漂移而是配置错误。</summary>
    public double MaxTrimPpm { get; init; } = 500.0;

    /// <summary>trim 变化率限制（ppm/s）。稳态音高 JND 约 5–10 音分而 500 ppm 只有 0.865 音分，
    /// 所以要限的不是 trim 的<b>大小</b>而是<b>变化率</b>——快速变化会产生 FM 边带。</summary>
    public double SlewPpmPerSec { get; init; } = 20.0;

    /// <summary>水位测量的 EWMA 时间常数（秒）。架构 A 用 2 s，架构 B 建议 4 s。</summary>
    public double SmoothTauSec { get; init; } = 2.0;

    /// <summary>当前 trim（ppm）。</summary>
    public double TrimPpm => _trimPpm;

    /// <summary>平滑后的水位（帧）。诊断用。</summary>
    public double SmoothedFrames => _smoothed;

    /// <summary>积分器状态（帧·秒）。诊断用。</summary>
    public double IntegratorState => _integral;

    /// <summary>是否处于冻结态。</summary>
    public bool IsFrozen => _frozen;

    /// <summary>兜底拼接事件计数。<b>稳态下必须恒为 0</b>——不为 0 就说明这个环没工作，
    /// 去查日志，不要用兜底掩盖 bug。</summary>
    public long SpliceEvents { get; private set; }

    private double _smoothed = double.NaN;
    private double _integral;
    private double _trimPpm;
    private bool _frozen;

    // ---------------------------------------------------------------- 前馈

    private readonly int _nomRateIn;
    private readonly double _windowSec;
    private readonly double _minSpacingSec;
    private readonly double[] _rt;      // 时间（秒），环形
    private readonly double[] _rp;      // 设备位置（帧），环形
    private int _head;                  // 下一个写入槽
    private int _n;                     // 已存点数
    private double _lastStoredT = double.NegativeInfinity;
    private bool _dirty;
    private double? _ffPpm;

    /// <summary>
    /// 前馈估计的声卡时钟误差（ppm），样本不足时为 null。
    /// 精度：60 s 窗、48 kHz，devicePosition 的 1 帧量化 → 1/(48000·60) = 0.35 ppm，
    /// 30–60 秒就能拿到 &lt;1 ppm 的估计，比反馈环快一个量级。
    /// </summary>
    public double? FeedForwardPpm
    {
        get
        {
            if (_dirty) Recompute();
            return _ffPpm;
        }
    }

    /// <summary>回归窗内的点数（诊断用）。</summary>
    public int ClockSampleCount => _n;

    /// <param name="nominalInputRate">名义输入采样率（来自 mix format）。</param>
    /// <param name="regressionWindowSec">回归窗长度。60 s 给出 &lt;1 ppm 精度。</param>
    /// <param name="minSampleSpacingSec">
    /// 回归点最小间隔。WASAPI 每 10 ms 投一包 = 100 点/s，60 s 窗要存 6000 点没必要：
    /// 最小二乘的斜率精度由<b>窗跨度</b>决定，不是点数。抽稀到 100 ms 一点（600 点）精度不变、
    /// 内存和 CPU 都省，也让「每次重算」变得足够便宜。
    /// </param>
    public DriftController(int nominalInputRate, double regressionWindowSec = 60.0,
                           double minSampleSpacingSec = 0.1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(nominalInputRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(regressionWindowSec, 0.0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(minSampleSpacingSec, 0.0);

        _nomRateIn = nominalInputRate;
        _windowSec = regressionWindowSec;
        _minSpacingSec = minSampleSpacingSec;

        int cap = (int)Math.Ceiling(regressionWindowSec / minSampleSpacingSec) + 8;
        _rt = new double[cap];
        _rp = new double[cap];
    }

    /// <summary>
    /// 喂一组 WASAPI 时间戳。<paramref name="qpc100ns"/> 来自
    /// <c>IAudioCaptureClient::GetBuffer</c> 的 <c>pu64QPCPosition</c>（单位 100 ns，已换算好），
    /// <paramref name="devicePosition"/> 来自 <c>pu64DevicePosition</c>（单位帧）。
    /// <para><b>必须处理的失效</b>（否则前馈会给出彻底错误的 ε）：</para>
    /// <list type="bullet">
    ///   <item><c>AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR</c> → 该点对无效，<b>不要</b>调本方法</item>
    ///   <item><c>AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY</c> → devicePosition 会跳，
    ///     必须调 <see cref="ResetClockEstimate"/> 清空窗口重新开始，
    ///     并且不要把这次跳变算进队列误差里</item>
    /// </list>
    /// </summary>
    public void PushClockSample(ulong qpc100ns, ulong devicePosition)
    {
        double t = qpc100ns * 1e-7;
        if (t - _lastStoredT < _minSpacingSec) return;      // 抽稀
        _lastStoredT = t;

        _rt[_head] = t;
        _rp[_head] = devicePosition;
        _head = (_head + 1) % _rt.Length;
        if (_n < _rt.Length) _n++;
        _dirty = true;
    }

    /// <summary>清空前馈回归窗口（DATA_DISCONTINUITY / 流重启后必须调）。</summary>
    public void ResetClockEstimate()
    {
        _n = 0;
        _head = 0;
        _lastStoredT = double.NegativeInfinity;
        _ffPpm = null;
        _dirty = false;
    }

    /// <summary>
    /// 捕获停摆（loopback 完全无音频播放时可能根本不投递包）期间冻结环路。
    /// <b>不冻的话积分器会 windup 到 −500 ppm，恢复瞬间产生一次可闻的音高滑移。</b>
    /// 冻结期间应向 pacer 喂数字静音包（AirPlay 要求连续流）。
    /// </summary>
    public void Freeze(bool frozen) => _frozen = frozen;

    /// <summary>
    /// 预填完成后调用：把状态对齐到当前水位，避免启动瞬态。
    /// 前馈已有估计时直接把 trim 打到前馈值（省掉 PI 慢慢爬）。
    /// </summary>
    public void Prime(double progressErrorFrames)
    {
        _smoothed = progressErrorFrames;
        _integral = 0.0;
        _trimPpm = FeedForwardPpm ?? 0.0;
    }

    /// <summary>
    /// 每个包（架构 A：dt = 352/44100 ≈ 7.98 ms）调用一次，返回新的 trim（ppm）。
    /// </summary>
    /// <param name="progressErrorFrames">
    /// 架构 A：发送队列的帧数 q。架构 B：时间线误差 d 加上 <see cref="TargetFrames"/> 的基准。
    /// </param>
    /// <param name="dtSec">距上次调用的秒数。</param>
    public double Update(double progressErrorFrames, double dtSec)
    {
        if (_frozen || dtSec <= 0.0) return _trimPpm;

        double a = 1.0 - Math.Exp(-dtSec / SmoothTauSec);
        _smoothed = double.IsNaN(_smoothed)
            ? progressErrorFrames
            : _smoothed + a * (progressErrorFrames - _smoothed);

        // 水位高于目标 => 我们产出得太快 => 该放慢产出 => trim 变大。符号别搞反。
        double e = _smoothed - TargetFrames;
        double iNew = _integral + e * dtSec;
        double ff = FeedForwardPpm ?? 0.0;
        double target = ff + (Kp * e + Ki * iNew) * 1e6;      // → ppm

        // anti-windup：只有未饱和时才真正接受新的积分状态
        if (Math.Abs(target) < MaxTrimPpm) _integral = iNew;
        else target = Math.Clamp(target, -MaxTrimPpm, MaxTrimPpm);

        double maxStep = SlewPpmPerSec * dtSec;
        _trimPpm = Math.Clamp(target, _trimPpm - maxStep, _trimPpm + maxStep);
        return _trimPpm;
    }

    /// <summary>硬性欠载/溢出时由上层调用记账（拼接实现在 <see cref="AudioPipeline"/>）。</summary>
    public void NoteSplice() => SpliceEvents++;

    /// <summary>
    /// 最小二乘拟合 devicePosition ~ qpcSeconds，斜率即设备真实采样率。
    /// <para><b>必须先减去均值再累加</b>：QPC 是开机以来的绝对时间，t 可以到 1e5…1e6 秒量级。
    /// 直接累加 Σt² 再算 <c>n·Σt² − (Σt)²</c> 会灾难性抵消——
    /// n=600、t≈1e6 时两项都是 3.6e17 而差只有 1e8，double 只剩 6 位有效数字，
    /// 得到的 ε 误差就在 1 ppm 量级，正好把前馈的全部优势吃光。
    /// 中心化后 t 的量级就是窗长（60 s），条件数好到无所谓。</para>
    /// </summary>
    private void Recompute()
    {
        _dirty = false;
        int n = _n;
        if (n < 8) { _ffPpm = null; return; }

        int cap = _rt.Length;
        int start = (_head - n + cap) % cap;

        // 先按窗长裁掉过老的点（环形里从最老开始扫）
        double newest = _rt[(_head - 1 + cap) % cap];
        int drop = 0;
        while (drop < n - 8 && newest - _rt[(start + drop) % cap] > _windowSec) drop++;
        start = (start + drop) % cap;
        n -= drop;
        if (n < 8) { _ffPpm = null; return; }

        double span = newest - _rt[start];
        if (span < _windowSec * 0.5) { _ffPpm = null; return; }   // 窗还没铺满一半，估计不可信

        double mt = 0.0, mp = 0.0;
        for (int i = 0; i < n; i++)
        {
            int j = (start + i) % cap;
            mt += _rt[j];
            mp += _rp[j];
        }
        mt /= n; mp /= n;

        double stt = 0.0, stp = 0.0;
        for (int i = 0; i < n; i++)
        {
            int j = (start + i) % cap;
            double dt = _rt[j] - mt;
            stt += dt * dt;
            stp += dt * (_rp[j] - mp);
        }
        if (stt <= 0.0) { _ffPpm = null; return; }

        double slope = stp / stt;                                  // frames / s
        _ffPpm = (slope / _nomRateIn - 1.0) * 1e6;
    }
}

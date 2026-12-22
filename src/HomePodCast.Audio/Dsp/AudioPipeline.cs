namespace HomePodCast.Audio.Dsp;

/// <summary>
/// <see cref="AudioPipeline"/> 的构造参数。全部有合理默认值，最少只需要设 <see cref="InputSampleRate"/>
/// / <see cref="InputChannels"/> / <see cref="ChannelMask"/>（三者都来自 WASAPI 的 mix format）。
/// </summary>
public sealed class AudioPipelineOptions
{
    /// <summary>输入采样率（mix format）。44100 会走真旁路。</summary>
    public int InputSampleRate { get; set; } = 48000;

    /// <summary>输入声道数（mix format）。</summary>
    public int InputChannels { get; set; } = 2;

    /// <summary><c>WAVEFORMATEXTENSIBLE.dwChannelMask</c>。0 = 未知布局（退化为取前两声道）。</summary>
    public uint ChannelMask { get; set; }

    /// <summary>抖动档位。默认仅 TPDF（实际是高通 TPDF），整形默认关，理由见 <see cref="DitherProfile"/>。</summary>
    public DitherProfile Dither { get; set; } = DitherProfile.TpdfOnly;

    /// <summary>抖动随机种子。null = 系统熵（生产）；给值 = 可复现（单测）。</summary>
    public int? DitherSeed { get; set; }

    /// <summary>
    /// 目标队列水位（帧），对应 UI 的延迟档位。架构 A（定速 pacer）用 4410 = 100 ms；
    /// 架构 B（推送直发）设 0 并自己驱动 <see cref="AudioPipeline.Drift"/>。
    /// </summary>
    public double TargetQueueFrames { get; set; } = 4410.0;

    /// <summary>下混整体增益。多声道路径实测削幅时可传 <see cref="ChannelMixer.RecommendedMultiChannelHeadroom"/>。</summary>
    public float Headroom { get; set; } = 1.0f;

    /// <summary>单次 <see cref="AudioPipeline.Write"/> 的最大帧数，用来预分配暂存缓冲（超了会内部分块，不分配）。</summary>
    public int MaxInputFramesPerCall { get; set; } = 4096;

    /// <summary>环形缓冲容量（帧），会向上取到 2 的幂。默认 32768 帧 = 743 ms。</summary>
    public int RingCapacityFrames { get; set; } = 32768;

    /// <summary>
    /// 硬性溢出门限（帧）：队列涨过它就丢最老的数据把延迟拉回预算。
    /// 0 = 自动，取规格 §3.5 的 <c>4 × <see cref="TargetQueueFrames"/></c>（默认 17640 帧 = 400 ms）。
    /// <para><b>这个值同时是「一次 Write 之前最多能积压多少」的上限。</b>
    /// 实时 pacer 每 8 ms 取一包，队列永远在目标附近，碰不到它；
    /// 但如果调用方要先灌几秒再一次性取（离线转换、测试），必须把它和
    /// <see cref="RingCapacityFrames"/> 一起调大，否则会看到大量 OverflowSplices。</para>
    /// </summary>
    public int OverflowThresholdFrames { get; set; }

    /// <summary>true = 每取一包自动跑一次漂移环并把 trim 喂回重采样器（架构 A）。</summary>
    public bool AutoDrift { get; set; } = true;

    /// <summary>
    /// 这条管线是否在做漂移控制（<see cref="AutoDrift"/> 自动跑，或调用方自己驱动
    /// <see cref="AudioPipeline.Drift"/> 再 <see cref="AudioPipeline.SetTrimPpm"/>）。
    ///
    /// 它只影响一件事：44100 输入要不要走真旁路。旁路分支不看步进，会把 trim 整个丢掉，
    /// PI 环于是空转 —— **不报任何错**，只在长时间播放后开始周期性爆音。
    /// 所以只要在做漂移控制，就必须让 44100 也过多相路径。
    /// 离线转换、单测这类不需要漂移的场景设 false，可以拿回比特透明的旁路。
    /// </summary>
    public bool DriftCorrectionEnabled { get; set; } = true;

    /// <summary>电平表刷新频率（Hz），上限 60。</summary>
    public double MeterUpdateHz { get; set; } = LevelMeter.MaxUpdateHz;

    /// <summary>回归窗（秒），传给 <see cref="DriftController"/>。</summary>
    public double DriftWindowSec { get; set; } = 60.0;
}

/// <summary>
/// 把整条链串起来：<b>WASAPI float32 任意率任意声道 → 正好 1408 字节的大端 s16 立体声包</b>。
///
/// <code>
/// Write():  下混(ChannelMixer) → 重采样(PolyphaseResampler) → 电平表(LevelMeter) → float 环形缓冲
/// ReadPacket(): 环形缓冲取 352 帧 → 拼接兜底 → 限幅/抖动/量化/大端(Dither) → 1408 B
/// </code>
///
/// <para><b>为什么环形缓冲里存 float 而不是已量化的字节</b>：量化必须是链路的<b>最后一步</b>
/// （规格 §2.5）。放 float 让拼接兜底（交叉淡化）、电平表和限幅都在 float 域发生，
/// 而且每个输出样本只被 dither/量化<b>恰好一次</b>。若先量化再进队列，拼接就得在 s16 上做
/// 交叉淡化，那等于二次量化，会把 dither 的统计性质破坏掉。</para>
///
/// <para><b>输入输出块大小不对齐是常态</b>：WASAPI 一次给 480 帧（10 ms @48k）→ 重采样出 441 帧，
/// 而一个 AirPlay 包要 352 帧。所以中间必须有环形缓冲，两侧各按自己的节奏走。</para>
///
/// <para><b>拼接兜底</b>（规格 §3.5）只在硬性欠载/溢出时发生，<b>稳态下 <see cref="SpliceEvents"/>
/// 必须恒为 0</b>——不为 0 就说明漂移环没工作，去查日志，不要用兜底掩盖 bug。
/// 实现的是「静音处直接丢/补 + 否则 5 ms 等功率交叉淡化」，
/// <b>没有</b>做 WSOLA 的归一化互相关最佳匹配点搜索（规格里提到的加强版）——
/// 单次事件的可闻度已经很低，而稳态下它本来就不该发生。</para>
///
/// <para><b>线程模型</b>：<see cref="Write"/>（捕获线程）与 <see cref="ReadPacket"/>（pacer 线程）
/// <b>不是</b>线程安全的一对，因为它们共享重采样器和拼接状态。两种正确用法：
/// (a) 单线程（架构 B 推送直发，捕获线程里攒够就发）；
/// (b) 双线程但由调用方加一把锁。<see cref="Meter"/> 的 <see cref="LevelMeter.Read"/> 例外，
/// 它本来就是给 UI 线程无锁读的。</para>
///
/// <para>出处：docs/research/audio-dsp-chain-48k-to-441k-s16be.md §2/§3/§5/§11.6。</para>
/// </summary>
public sealed class AudioPipeline
{
    /// <summary>AirPlay 每包帧数（spec 声明值 spf = 352）。</summary>
    public const int FramesPerPacket = 352;

    /// <summary>每帧字节数：2 声道 × 16 bit。</summary>
    public const int BytesPerFrame = 4;

    /// <summary>每包字节数 = 352 × 2ch × 2B = 1408。</summary>
    public const int PacketBytes = FramesPerPacket * BytesPerFrame;

    /// <summary>包时长 = 352/44100 ≈ 7.982 ms，也是漂移环的控制周期。</summary>
    public const double PacketSeconds = FramesPerPacket / 44100.0;

    /// <summary>交叉淡化长度（帧）。5 ms @ 44100 = 220。</summary>
    public const int SpliceFrames = 220;

    /// <summary>「这段是静音、可以随便丢/补」的判据：−60 dBFS。</summary>
    public const float SilencePeakThreshold = 1e-3f;

    private readonly AudioPipelineOptions _opt;
    private readonly ChannelMixer _mixer;
    private readonly PolyphaseResampler _resampler;
    private readonly Dither _dither;
    private readonly LevelMeter _meter;
    private readonly DriftController _drift;

    private readonly float[] _ring;        // 交错立体声
    private readonly int _ringFrames;      // 容量（帧），2 的幂
    private readonly int _ringMask;
    private long _readPos;                 // 绝对帧计数
    private long _writePos;

    private readonly float[] _downmix;
    private readonly float[] _resampled;
    private readonly float[] _packet;      // 352 帧 float
    private readonly float[] _tail;        // 最近发出的 SpliceFrames 帧（拼接用）
    private readonly float[] _fadeOut;     // 等功率 cos 斜坡
    private readonly float[] _fadeIn;      // 等功率 sin 斜坡
    private readonly int _maxInputFrames;
    private readonly int _overflowThreshold;
    private readonly int _overflowRecoverTo;

    private int _crossfadeRemaining;       // >0 表示接下来这么多帧要与 _tail 做交叉淡化
    private float _tailPeak;
    private float _lastL, _lastR;          // 最后发出的那一帧（欠载时从它开始衰减）

    /// <summary>漂移控制器。架构 B 下调用方自己驱动它（把 <see cref="AudioPipelineOptions.AutoDrift"/> 设 false）。</summary>
    public DriftController Drift => _drift;

    /// <summary>电平表。UI 线程可无锁读。</summary>
    public LevelMeter Meter => _meter;

    /// <summary>下混器（诊断用）。</summary>
    public ChannelMixer Mixer => _mixer;

    /// <summary>重采样器（诊断用）。</summary>
    public PolyphaseResampler Resampler => _resampler;

    /// <summary>
    /// 队列里等待发送的帧数（44100 Hz）。这是漂移环的被控量（架构 A）。
    /// <para><b>采样相位会引入常数偏置，量的时候要注意</b>：内部的自动漂移更新是在
    /// <b>弹出这一包之前</b>读它的，所以外部若在 <see cref="ReadPacket"/> 返回<b>之后</b>量，
    /// 读数会恒定低 352 帧（一整包）；若调用方是「攒几包再一次性发」，偏差还会更大。
    /// 这看起来很像稳态误差，其实只是采样点不同——环路本身收敛到零误差。</para>
    /// </summary>
    public int QueuedFrames => (int)(_writePos - _readPos);

    /// <summary>队列毫秒数。</summary>
    public double QueuedMilliseconds => QueuedFrames * 1000.0 / 44100.0;

    /// <summary>环形缓冲容量（帧）。</summary>
    public int CapacityFrames => _ringFrames;

    /// <summary>累计被硬限幅的样本数（来自 <see cref="Dither"/>）。正常音乐应恒为 0。</summary>
    public long ClippedSamples => _dither.ClippedSamples;

    /// <summary>累计拼接事件（欠载 + 溢出）。<b>稳态必须为 0。</b></summary>
    public long SpliceEvents => UnderrunSplices + OverflowSplices;

    /// <summary>欠载拼接次数（队列见底，补了一个包）。</summary>
    public long UnderrunSplices { get; private set; }

    /// <summary>溢出拼接次数（队列涨爆，丢了一段）。</summary>
    public long OverflowSplices { get; private set; }

    /// <summary>因溢出丢弃的帧数。</summary>
    public long DroppedFrames { get; private set; }

    /// <summary>因欠载插入的帧数。</summary>
    public long InsertedFrames { get; private set; }

    /// <summary>累计发出的包数。</summary>
    public long PacketsEmitted { get; private set; }

    /// <summary>整条链的固有群延迟（44100 Hz 帧）：重采样器群延迟。44.1k 输入时为 0。</summary>
    public double GroupDelayOutputFrames => _resampler.GroupDelayOutputFrames;

    public AudioPipeline(AudioPipelineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _opt = options;

        _mixer = new ChannelMixer(options.InputChannels, options.ChannelMask, options.Headroom);
        var bank = new ResamplerBank(options.InputSampleRate);
        _maxInputFrames = Math.Max(64, options.MaxInputFramesPerCall);
        // 开着漂移控制时不许走 44100 真旁路：旁路分支不看步进，SetTrimPpm 会被整个丢掉，
        // PI 环变成空转 —— 不报错，只在长时间播放后周期性爆音。见 PolyphaseResampler 的构造注释。
        _resampler = new PolyphaseResampler(bank, _maxInputFrames,
                                            allowBypass: !options.DriftCorrectionEnabled);
        _dither = Dither.FromProfile(options.Dither, options.DitherSeed);
        _meter = new LevelMeter(44100, options.MeterUpdateHz);
        _drift = new DriftController(options.InputSampleRate, options.DriftWindowSec)
        {
            TargetFrames = options.TargetQueueFrames,
        };

        int cap = 1;
        while (cap < Math.Max(options.RingCapacityFrames, FramesPerPacket * 8)) cap <<= 1;
        _ringFrames = cap;
        _ringMask = cap - 1;
        _ring = new float[cap * 2];

        // 上采样时输出帧数 > 输入帧数；留 0.1% + 8 帧余量覆盖步进的相位零头。
        double ratio = 44100.0 / options.InputSampleRate;
        int maxOut = (int)(_maxInputFrames * ratio * 1.001) + 8;

        _downmix   = new float[_maxInputFrames * 2];
        _resampled = new float[maxOut * 2];
        _packet    = new float[FramesPerPacket * 2];
        _tail      = new float[SpliceFrames * 2];

        _fadeOut = new float[SpliceFrames];
        _fadeIn  = new float[SpliceFrames];
        for (int i = 0; i < SpliceFrames; i++)
        {
            // 等功率（cos/sin）淡化：fadeOut² + fadeIn² ≡ 1，拼接处能量不塌陷。
            double theta = (i + 0.5) / SpliceFrames * (Math.PI / 2.0);
            _fadeOut[i] = (float)Math.Cos(theta);
            _fadeIn[i]  = (float)Math.Sin(theta);
        }

        // 硬性溢出门限：规格 §3.5 的 q > 4·q_target。目标为 0（架构 B）时退化为 2 个包。
        int t = (int)Math.Max(options.TargetQueueFrames, FramesPerPacket * 2);
        int auto = t * 4;
        int threshold = options.OverflowThresholdFrames > 0 ? options.OverflowThresholdFrames : auto;
        _overflowThreshold = Math.Min(threshold, cap - FramesPerPacket);
        _overflowRecoverTo = Math.Min(t, _overflowThreshold - FramesPerPacket);
    }

    /// <summary>
    /// 预填数字静音，让队列一开始就站在目标水位上。
    /// <b>PI 环不负责初始填充</b>：500 ppm 限幅下补 4410 帧要 200 秒。
    /// 正确做法是在 RECORD 之前调本方法（我们完全控制流启动时机），然后调 <see cref="Prime"/>。
    /// </summary>
    public void PrefillSilence(int frames)
    {
        if (frames <= 0) return;
        frames = Math.Min(frames, _ringFrames - QueuedFrames - 1);
        for (int i = 0; i < frames; i++)
        {
            int idx = (int)(_writePos & _ringMask) * 2;
            _ring[idx] = 0f;
            _ring[idx + 1] = 0f;
            _writePos++;
        }
    }

    /// <summary>预填完成后调用，把漂移环状态对齐到当前水位。</summary>
    public void Prime() => _drift.Prime(QueuedFrames);

    /// <summary>手动设置重采样微调（<see cref="AudioPipelineOptions.AutoDrift"/> 为 false 时用）。</summary>
    public void SetTrimPpm(double ppm) => _resampler.SetTrimPpm(ppm);

    /// <summary>
    /// 捕获线程调用：喂一块 WASAPI 数据。
    /// </summary>
    /// <param name="src">交错 float32，<c>frames × <see cref="AudioPipelineOptions.InputChannels"/></c> 个元素。</param>
    /// <param name="frames">输入帧数（输入采样率下的帧）。</param>
    public void Write(ReadOnlySpan<float> src, int frames)
    {
        int ch = _opt.InputChannels;
        int done = 0;
        while (done < frames)
        {
            int take = Math.Min(_maxInputFrames, frames - done);
            var chunk = src.Slice(done * ch, take * ch);

            _mixer.Downmix(chunk, take, _downmix);
            int produced = _resampler.Process(_downmix, take, _resampled);

            // 重采样器一次可能吐不完（_resampled 容量所限），榨干它。
            while (true)
            {
                if (produced > 0)
                {
                    _meter.Process(_resampled, produced);
                    Push(_resampled, produced);
                }
                if (produced < _resampled.Length / 2) break;
                produced = _resampler.Process(ReadOnlySpan<float>.Empty, 0, _resampled);
                if (produced == 0) break;
            }

            done += take;
        }
    }

    /// <summary>
    /// 架构 B（推送直发）：队列够一包才产出，不够就返回 false，不做任何拼接。
    /// </summary>
    /// <param name="dst">至少 <see cref="PacketBytes"/> 字节。</param>
    public bool TryReadPacket(Span<byte> dst)
    {
        if (QueuedFrames < FramesPerPacket) return false;
        EmitPacket(dst, underrun: false);
        return true;
    }

    /// <summary>
    /// 架构 A（定速 pacer）：<b>无论如何都产出一包</b>——AirPlay 要求连续流，
    /// 队列见底也必须发点什么。欠载时按 §3.5 做拼接并计数。
    /// </summary>
    /// <param name="dst">至少 <see cref="PacketBytes"/> 字节。</param>
    /// <returns>true = 正常数据；false = 这一包是拼接兜底出来的。</returns>
    public bool ReadPacket(Span<byte> dst)
    {
        bool underrun = QueuedFrames < FramesPerPacket;
        EmitPacket(dst, underrun);
        return !underrun;
    }

    private void EmitPacket(Span<byte> dst, bool underrun)
    {
        if (dst.Length < PacketBytes)
            throw new ArgumentException(Msg.T($"目标缓冲至少要 {PacketBytes} 字节（352 帧 × 2ch × 2B）", $"The target buffer needs at least {PacketBytes} bytes (352 frames × 2 ch × 2 B)"), nameof(dst));

        if (_opt.AutoDrift)
            _resampler.SetTrimPpm(_drift.Update(QueuedFrames, PacketSeconds));

        bool fadeInAfterwards = false;
        if (underrun) fadeInAfterwards = BuildConcealment();
        else PopFrames(_packet, FramesPerPacket);

        ApplyCrossfade();          // 用<b>上一次</b>留下的 _tail，必须在下面重置之前跑
        RememberTail();

        if (fadeInAfterwards)
        {
            // 这一包已经淡出到零，恢复送数时就从零淡入 —— 把 _tail 清零后走同一条交叉淡化路径。
            Array.Clear(_tail);
            _tailPeak = 0f;
            _lastL = _lastR = 0f;
            _crossfadeRemaining = SpliceFrames;
        }

        _dither.Convert(_packet, FramesPerPacket, dst);
        PacketsEmitted++;
    }

    /// <summary>
    /// 欠载兜底：先把队列里剩的真实数据用掉，再用 5 ms 等功率淡出把它接到数字静音上。
    ///
    /// <para><b>为什么不是直接补零</b>：从最后一个真实样本硬跳到 0 就是一个阶跃，
    /// 那正是咔哒声的来源。淡出到零把阶跃变成 5 ms 的包络变化，单次事件基本不可闻。</para>
    ///
    /// <para><b>踩过的坑</b>：第一版是「把上一包的尾巴 <c>_tail</c> 淡出后贴在真实数据后面」。
    /// 那是错的——<c>_tail</c> 是<b>上一包</b>的最后 220 帧，与本包 <c>have</c> 帧真实数据的
    /// 末尾相位对不上，接缝处直接跳了 0.96 满刻度，比不做兜底还难听。
    /// 正确做法是<b>对真实数据自己的末尾</b>施加淡出斜坡（代价是损失最后 5 ms 的真实音频，
    /// 换来绝对连续）。整包都没数据时（have == 0），从最后发出的那一帧的值按同一斜坡衰减。</para>
    /// </summary>
    /// <returns>true 表示本包已淡出到零，恢复时需要淡入。</returns>
    private bool BuildConcealment()
    {
        int have = Math.Min(QueuedFrames, FramesPerPacket);
        if (have > 0) PopFrames(_packet, have);

        int fill = FramesPerPacket - have;
        InsertedFrames += fill;
        UnderrunSplices++;
        _drift.NoteSplice();

        Array.Clear(_packet, have * 2, fill * 2);

        if (have > 0)
        {
            // 斜坡长度必须是 n 本身，不能拿 220 长的表的前 n 项——那样最后一个系数是
            // cos(183.5/220·π/2) = 0.26 而不是 ~0，接缝处仍然留着 26% 的阶跃。
            // 这条路径每次欠载才走一遍，现算 cos 的开销无所谓。
            int n = Math.Min(SpliceFrames, have);
            int b = have - n;
            for (int i = 0; i < n; i++)
            {
                float g = EqualPowerFadeOut(i, n);
                _packet[(b + i) * 2]     *= g;
                _packet[(b + i) * 2 + 1] *= g;
            }
        }
        else if (MathF.Abs(_lastL) >= SilencePeakThreshold || MathF.Abs(_lastR) >= SilencePeakThreshold)
        {
            // 整包无数据（队列恰好在包边界见底）：从最后发出的那一帧衰减到零。
            // 这段是直流衰减，频谱上不好看，但只有 5 ms 且绝对连续，比阶跃好得多。
            for (int i = 0; i < SpliceFrames; i++)
            {
                _packet[i * 2]     = _lastL * _fadeOut[i];
                _packet[i * 2 + 1] = _lastR * _fadeOut[i];
            }
        }

        // 本包已经淡出到零，重采样器的历史也必须跟着清掉。
        //
        // 不清的话：它内部还留着欠载**之前**的输入样本，恢复时先吐出的是那段陈旧数据的
        // 滤波尾巴，直到跨过一个群延迟（Kd/2 ≈ 96 输出帧）才切到新内容 —— 于是在输出的
        // 第 96 帧处出现一次硬跳变。实测：48 kHz 0.45、44.1 kHz 0.52（满刻度 1.0），
        // 而真旁路路径只有 0.04。这个跳变落在 220 帧交叉淡化窗内，只被淡入增益衰减到六成，
        // 仍然是可闻的咔哒声。
        //
        // 之前没暴露出来，是因为唯一测这条路径的用例用的是 44.1 kHz —— 那时 44.1 kHz 走真旁路，
        // 根本没有群延迟。开启漂移控制让 44.1 kHz 也走多相之后才显形，但 48 kHz 一直就有。
        //
        // 清掉的代价是丢弃不到一个群延迟的未消费输入（欠载时本来就在补静音了，无所谓），
        // 换来的是恢复期从零淡入 —— 正好接上上面那段淡出到零。
        _resampler.Reset();
        return true;
    }

    /// <summary>长度为 n 的等功率淡出斜坡的第 i 个系数（cos 律，配 sin 律淡入时功率恒定）。</summary>
    private static float EqualPowerFadeOut(int i, int n) =>
        (float)Math.Cos((i + 0.5) / n * (Math.PI / 2.0));

    /// <summary>把 <see cref="_tail"/>（淡出）与本包开头（淡入）做等功率交叉淡化。</summary>
    private void ApplyCrossfade()
    {
        if (_crossfadeRemaining <= 0) return;
        int n = Math.Min(_crossfadeRemaining, FramesPerPacket);
        int off = SpliceFrames - _crossfadeRemaining;
        for (int i = 0; i < n; i++)
        {
            int t = (off + i) * 2;
            float fo = _fadeOut[off + i], fi = _fadeIn[off + i];
            _packet[i * 2]     = _tail[t]     * fo + _packet[i * 2]     * fi;
            _packet[i * 2 + 1] = _tail[t + 1] * fo + _packet[i * 2 + 1] * fi;
        }
        _crossfadeRemaining -= n;
    }

    private void RememberTail()
    {
        Array.Copy(_packet, (FramesPerPacket - SpliceFrames) * 2, _tail, 0, SpliceFrames * 2);
        float p = 0f;
        for (int i = 0; i < SpliceFrames * 2; i++)
        {
            float a = MathF.Abs(_tail[i]);
            if (a > p) p = a;
        }
        _tailPeak = p;
        _lastL = _packet[(FramesPerPacket - 1) * 2];
        _lastR = _packet[(FramesPerPacket - 1) * 2 + 1];
    }

    private void Push(ReadOnlySpan<float> stereo, int frames)
    {
        int q = QueuedFrames;
        if (q + frames > _overflowThreshold) HandleOverflow(q + frames);

        for (int i = 0; i < frames; i++)
        {
            int idx = (int)(_writePos & _ringMask) * 2;
            _ring[idx]     = stereo[i * 2];
            _ring[idx + 1] = stereo[i * 2 + 1];
            _writePos++;
        }
    }

    /// <summary>
    /// 溢出兜底：从<b>读端</b>丢掉最老的数据，把水位拉回目标。
    /// 丢读端而不是丢写端，是因为丢的是「还没发出去的旧音频」——延迟能立刻回到预算内；
    /// 丢写端只会让队列继续满着，延迟不降。
    /// </summary>
    private void HandleOverflow(int projected)
    {
        int drop = Math.Min(projected - _overflowRecoverTo, QueuedFrames);
        if (drop <= 0) return;

        // 丢掉的那段本来就是静音的话，连交叉淡化都不需要（完全不可闻）。
        bool silent = RegionPeak(_readPos, drop) < SilencePeakThreshold && _tailPeak < SilencePeakThreshold;

        _readPos += drop;
        DroppedFrames += drop;
        OverflowSplices++;
        _drift.NoteSplice();
        if (!silent) _crossfadeRemaining = SpliceFrames;
    }

    private float RegionPeak(long from, int frames)
    {
        float p = 0f;
        for (int i = 0; i < frames; i++)
        {
            int idx = (int)((from + i) & _ringMask) * 2;
            float a = MathF.Abs(_ring[idx]);
            if (a > p) p = a;
            a = MathF.Abs(_ring[idx + 1]);
            if (a > p) p = a;
        }
        return p;
    }

    private void PopFrames(float[] dst, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            int idx = (int)(_readPos & _ringMask) * 2;
            dst[i * 2]     = _ring[idx];
            dst[i * 2 + 1] = _ring[idx + 1];
            _readPos++;
        }
    }
}

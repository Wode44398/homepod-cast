using System.Threading;

namespace HomePodCast.Audio.Dsp;

/// <summary>
/// 电平表的一次读数。<b>值类型</b>——<see cref="LevelMeter.Read"/> 返回它不产生任何堆分配。
/// 电平是线性值（1.0 = 满刻度），转 dBFS 用 <see cref="ToDbfs"/>。
/// </summary>
public readonly record struct LevelSnapshot(
    float PeakLeft,
    float PeakRight,
    float RmsLeft,
    float RmsRight,
    float PeakHoldLeft,
    float PeakHoldRight,
    bool ClipIndicator,
    long ClippedSamples,
    long TotalFrames)
{
    /// <summary>线性幅度 → dBFS。0 或负数映射到 <paramref name="floorDb"/>（默认 −120）。</summary>
    public static float ToDbfs(float linear, float floorDb = -120f) =>
        linear <= 0f ? floorDb : MathF.Max(floorDb, 20f * MathF.Log10(linear));

    /// <summary>左右峰值里较大的那个（线性）。</summary>
    public float Peak => MathF.Max(PeakLeft, PeakRight);
}

/// <summary>
/// 送进网络那一路的峰值/RMS 电平表，带峰值保持与削波检测，供 UI 电平表用。
///
/// <para><b>两条硬约束</b>（任务书要求，也是音频线程的通用纪律）：</para>
/// <list type="number">
///   <item><b>不在音频线程上分配。</b>所有状态是值字段，<see cref="Read"/> 返回值类型结构。
///     没有 lock、没有事件、没有闭包。</item>
///   <item><b>更新频率不超过 60 Hz。</b>不是靠计时器，而是靠<b>累计帧数</b>：
///     每攒够 <c>fs/60</c> 帧才发布一次。这样更新节奏完全由音频时钟决定，
///     可复现、可单测，也不受 UI 线程调度影响。</item>
/// </list>
///
/// <para><b>测点</b>：应该喂<b>重采样之后、量化之前</b>的 float 立体声——那正是要发出去的信号，
/// 而且重采样的过冲（实测方波 +2.1 dBFS、白噪 +4.3 dBFS）只有在这个点才看得见。
/// 喂输入端会漏掉过冲，喂 s16 会因为已经限幅而永远看不到削波成因。</para>
///
/// <para><b>线程模型</b>：音频线程调 <see cref="Process"/>，UI 线程调 <see cref="Read"/>。
/// 发布用 <see cref="Volatile"/> 单字段写；<b>一次读数有可能混到相邻两个发布周期的字段</b>
/// （比如 PeakL 来自第 n 次、RmsR 来自第 n+1 次）。对电平表这完全无所谓，
/// 换成 seqlock 只会给音频线程加无谓的开销。削波计数用 <see cref="Interlocked"/>，是准确的。</para>
/// </summary>
public sealed class LevelMeter
{
    /// <summary>UI 刷新上限。</summary>
    public const double MaxUpdateHz = 60.0;

    /// <summary>削波判据（线性）。float 域 |x| ≥ 1.0 就是会被 <see cref="Dither"/> 硬限幅的样本。</summary>
    public const float ClipThreshold = 1.0f;

    // 注意：下面三个是<b>构造函数参数</b>而不是 init 属性。init 属性是在构造函数体
    // 跑完之后才赋值的，而这里要在构造时就把它们换算成「多少次发布」的整数计数
    // ——写成 init 会让调用方 `new LevelMeter { PeakHoldSeconds = 0.5 }` 的值被静默忽略，
    // 对象看起来配置好了、行为却还是默认值。这类错误不会报，只会让峰保持永远不下落。

    /// <summary>峰值保持时长（秒）。</summary>
    public double PeakHoldSeconds { get; }

    /// <summary>保持结束后的下落速率（dB/s）。</summary>
    public double PeakDecayDbPerSec { get; }

    /// <summary>削波指示灯的保持时长（秒）。</summary>
    public double ClipHoldSeconds { get; }

    private readonly int _framesPerUpdate;
    private readonly double _secondsPerUpdate;
    private readonly float _decayPerUpdate;      // 每次发布的峰保持衰减因子（线性）
    private readonly int _holdUpdates;
    private readonly int _clipHoldUpdates;

    // --- 音频线程私有累加器（不跨线程读） ---
    private float _accPeakL, _accPeakR;
    private double _accSqL, _accSqR;
    private int _accFrames;
    private bool _accClip;

    private float _holdL, _holdR;
    private int _holdLeftTicks, _holdRightTicks;
    private int _clipTicks;
    private long _totalFrames;

    // --- 发布字段（音频线程写 / UI 线程读） ---
    private float _pubPeakL, _pubPeakR, _pubRmsL, _pubRmsR, _pubHoldL, _pubHoldR;
    private int _pubClip;
    private long _pubClipped;
    private long _pubFrames;
    private long _clipped;

    /// <param name="sampleRate">被测信号的采样率（44100，因为测点在重采样之后）。</param>
    /// <param name="updateHz">发布频率，会被夹到 ≤ <see cref="MaxUpdateHz"/>。</param>
    /// <param name="peakHoldSeconds">峰值保持时长。</param>
    /// <param name="peakDecayDbPerSec">保持结束后的下落速率。</param>
    /// <param name="clipHoldSeconds">削波指示灯保持时长。</param>
    public LevelMeter(int sampleRate = 44100, double updateHz = MaxUpdateHz,
                      double peakHoldSeconds = 1.5, double peakDecayDbPerSec = 20.0,
                      double clipHoldSeconds = 1.5)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(peakHoldSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(peakDecayDbPerSec);
        ArgumentOutOfRangeException.ThrowIfNegative(clipHoldSeconds);

        PeakHoldSeconds = peakHoldSeconds;
        PeakDecayDbPerSec = peakDecayDbPerSec;
        ClipHoldSeconds = clipHoldSeconds;

        double hz = Math.Clamp(updateHz, 1.0, MaxUpdateHz);
        _framesPerUpdate = Math.Max(1, (int)Math.Round(sampleRate / hz));
        _secondsPerUpdate = (double)_framesPerUpdate / sampleRate;
        _decayPerUpdate = (float)Math.Pow(10.0, -peakDecayDbPerSec * _secondsPerUpdate / 20.0);
        _holdUpdates = Math.Max(0, (int)Math.Round(peakHoldSeconds / _secondsPerUpdate));
        _clipHoldUpdates = Math.Max(1, (int)Math.Round(clipHoldSeconds / _secondsPerUpdate));
    }

    /// <summary>每次发布覆盖的帧数（= sampleRate / updateHz）。44100/60 = 735。</summary>
    public int FramesPerUpdate => _framesPerUpdate;

    /// <summary>
    /// 音频线程调用：喂交错立体声 float。<b>零分配。</b>
    /// 内部攒够 <see cref="FramesPerUpdate"/> 帧就发布一次。
    /// </summary>
    public void Process(ReadOnlySpan<float> stereo, int frames)
    {
        if (frames <= 0) return;

        int i = 0;
        while (i < frames)
        {
            int take = Math.Min(frames - i, _framesPerUpdate - _accFrames);
            int end = i + take;

            float pl = _accPeakL, pr = _accPeakR;
            double sl = _accSqL, sr = _accSqR;
            bool clip = _accClip;
            long clipped = 0;

            for (int f = i; f < end; f++)
            {
                float l = stereo[f * 2];
                float r = stereo[f * 2 + 1];
                float al = MathF.Abs(l), ar = MathF.Abs(r);
                if (al > pl) pl = al;
                if (ar > pr) pr = ar;
                sl += (double)l * l;
                sr += (double)r * r;
                if (al >= ClipThreshold) { clip = true; clipped++; }
                if (ar >= ClipThreshold) { clip = true; clipped++; }
            }

            _accPeakL = pl; _accPeakR = pr;
            _accSqL = sl; _accSqR = sr;
            _accClip = clip;
            _accFrames += take;
            if (clipped != 0) _clipped += clipped;
            _totalFrames += take;
            i = end;

            if (_accFrames >= _framesPerUpdate) Publish();
        }
    }

    /// <summary>UI 线程调用。<b>零分配</b>（返回值类型）。</summary>
    public LevelSnapshot Read() => new(
        Volatile.Read(ref _pubPeakL),
        Volatile.Read(ref _pubPeakR),
        Volatile.Read(ref _pubRmsL),
        Volatile.Read(ref _pubRmsR),
        Volatile.Read(ref _pubHoldL),
        Volatile.Read(ref _pubHoldR),
        Volatile.Read(ref _pubClip) != 0,
        Interlocked.Read(ref _pubClipped),
        Interlocked.Read(ref _pubFrames));

    /// <summary>清零所有状态（流重启用）。只在音频线程停了之后调。</summary>
    public void Reset()
    {
        _accPeakL = _accPeakR = 0f;
        _accSqL = _accSqR = 0.0;
        _accFrames = 0;
        _accClip = false;
        _holdL = _holdR = 0f;
        _holdLeftTicks = _holdRightTicks = _clipTicks = 0;
        _totalFrames = 0;
        _clipped = 0;
        Volatile.Write(ref _pubPeakL, 0f);
        Volatile.Write(ref _pubPeakR, 0f);
        Volatile.Write(ref _pubRmsL, 0f);
        Volatile.Write(ref _pubRmsR, 0f);
        Volatile.Write(ref _pubHoldL, 0f);
        Volatile.Write(ref _pubHoldR, 0f);
        Volatile.Write(ref _pubClip, 0);
        Interlocked.Exchange(ref _pubClipped, 0);
        Interlocked.Exchange(ref _pubFrames, 0);
    }

    private void Publish()
    {
        int n = _accFrames;
        float rmsL = n > 0 ? (float)Math.Sqrt(_accSqL / n) : 0f;
        float rmsR = n > 0 ? (float)Math.Sqrt(_accSqR / n) : 0f;

        // 峰值保持：新峰更高就重置保持计时；否则计时耗尽后按 dB/s 线性下落。
        if (_accPeakL >= _holdL) { _holdL = _accPeakL; _holdLeftTicks = _holdUpdates; }
        else if (_holdLeftTicks > 0) _holdLeftTicks--;
        else _holdL *= _decayPerUpdate;

        if (_accPeakR >= _holdR) { _holdR = _accPeakR; _holdRightTicks = _holdUpdates; }
        else if (_holdRightTicks > 0) _holdRightTicks--;
        else _holdR *= _decayPerUpdate;

        if (_accClip) _clipTicks = _clipHoldUpdates;
        else if (_clipTicks > 0) _clipTicks--;

        Volatile.Write(ref _pubPeakL, _accPeakL);
        Volatile.Write(ref _pubPeakR, _accPeakR);
        Volatile.Write(ref _pubRmsL, rmsL);
        Volatile.Write(ref _pubRmsR, rmsR);
        Volatile.Write(ref _pubHoldL, _holdL);
        Volatile.Write(ref _pubHoldR, _holdR);
        Volatile.Write(ref _pubClip, _clipTicks > 0 ? 1 : 0);
        Interlocked.Exchange(ref _pubClipped, _clipped);
        Interlocked.Exchange(ref _pubFrames, _totalFrames);

        _accPeakL = _accPeakR = 0f;
        _accSqL = _accSqR = 0.0;
        _accFrames = 0;
        _accClip = false;
    }
}

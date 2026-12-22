namespace HomePodCast.Audio.Dsp;

/// <summary>
/// 按 <c>WAVEFORMATEXTENSIBLE.dwChannelMask</c> 把任意声道数下混成立体声。
/// <para>
/// <b>为什么需要它</b>：WASAPI 共享模式给的是<b>设备混音格式</b>。默认设备若被配成 5.1/7.1，
/// loopback 就直接给 6/8 声道，不下混的话 AirPlay 那头只会听到前两个声道（通常是 FL/FR，
/// 但配置怪异时可能完全不是）。
/// </para>
/// <para>
/// <b>声道顺序由掩码 bit 从低到高决定</b>（已在 MS Learn "Channel Mask" 页核对）：
/// 例 7.1 家庭影院 = 0x63F → FL, FR, FC, LFE, BL, BR, SL, SR。
/// 掩码里没置位的 bit 不占交错槽位，所以必须按位遍历而不是按固定顺序假设。
/// </para>
/// <para>
/// <b>下混系数出处：ITU-R BS.775</b>（中置 −3 dB、环绕 −3 dB、LFE 丢弃）：
/// <code>
/// c  = 0.70710678  (−3 dB)
/// Lo = FL + c·FC + c·BL + c·SL + c·FLC + 0.5·BC
/// Ro = FR + c·FC + c·BR + c·SR + c·FRC + 0.5·BC
/// </code>
/// LFE 丢弃：BS.775 里 LFE 是可选增强，立体声下混不含它。
/// BC（后中置）的 0.5 是常见做法，<b>未查证到权威条款</b>；7.1 掩码 0x63F 里根本不含 BC，
/// 消费内容里基本不出现。出处：docs/research/audio-dsp-chain-48k-to-441k-s16be.md §5。
/// </para>
/// <para>
/// <b>头空间</b>：Lo 的系数绝对值之和最坏 1 + 0.7071 + 0.7071 = 2.4142（+7.66 dB）。
/// 这里<b>不做任何缩放</b>——严格不削幅要整体 −7.66 dB，衰减太狠。
/// 靠 <see cref="Dither"/> 的硬限幅 + <c>ClippedSamples</c> 计数兜底；
/// 若真实内容上 ClippedSamples 明显非零，再由上层给多声道路径挂固定 −3 dB
/// （<see cref="RecommendedMultiChannelHeadroom"/>）。
/// <b>2 声道路径（99% 的情况）不加任何头空间，保持无损。</b>
/// </para>
/// <para>线程安全：构造后只读状态 + 纯函数 <see cref="Downmix"/>，可并发调用不同缓冲。</para>
/// </summary>
public sealed class ChannelMixer
{
    /// <summary>BS.775 的 −3 dB 系数。</summary>
    public const float MinusThreeDb = 0.70710678f;

    /// <summary>多声道路径可选的固定头空间（−3 dB）。默认<b>不</b>启用，见类注释。</summary>
    public const float RecommendedMultiChannelHeadroom = 0.70794578f;

    // ksmedia.h 的 SPEAKER_* 常量。掩码 bit 从低到高就是交错顺序。
    private const uint SpeakerFrontLeft          = 0x1;
    private const uint SpeakerFrontRight         = 0x2;
    private const uint SpeakerFrontCenter        = 0x4;
    private const uint SpeakerLowFrequency       = 0x8;
    private const uint SpeakerBackLeft           = 0x10;
    private const uint SpeakerBackRight          = 0x20;
    private const uint SpeakerFrontLeftOfCenter  = 0x40;
    private const uint SpeakerFrontRightOfCenter = 0x80;
    private const uint SpeakerBackCenter         = 0x100;
    private const uint SpeakerSideLeft           = 0x200;
    private const uint SpeakerSideRight          = 0x400;

    /// <summary>掩码里最高有意义的 bit + 1。0x400 是 SIDE_RIGHT，再往上是 TOP_* 系列，下混忽略。</summary>
    private const int MaskBitsScanned = 18;

    private readonly int _srcCh;
    private readonly float[] _wl;
    private readonly float[] _wr;

    /// <summary>源声道数。</summary>
    public int SourceChannels => _srcCh;

    /// <summary>是否直通（源已经是立体声）。直通路径逐 float 无损。</summary>
    public bool IsPassthrough => _srcCh == 2;

    /// <summary>左输出的每源声道权重（诊断/单测用，只读快照）。</summary>
    public ReadOnlySpan<float> LeftWeights => _wl;

    /// <summary>右输出的每源声道权重（诊断/单测用，只读快照）。</summary>
    public ReadOnlySpan<float> RightWeights => _wr;

    /// <param name="sourceChannels">源声道数（来自 mix format）。</param>
    /// <param name="channelMask">
    /// <c>WAVEFORMATEXTENSIBLE.dwChannelMask</c>。传 0 表示未知布局，
    /// 此时退化为「取前两个声道」（>2 声道时把 3..N 丢掉，这是最不会出错的保守选择）。
    /// </param>
    /// <param name="headroom">整体增益。多声道下混若实测削幅可传 <see cref="RecommendedMultiChannelHeadroom"/>。</param>
    public ChannelMixer(int sourceChannels, uint channelMask, float headroom = 1.0f)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceChannels, 1);
        _srcCh = sourceChannels;
        _wl = new float[sourceChannels];
        _wr = new float[sourceChannels];

        if (sourceChannels == 1)
        {
            // 单声道 → 立体声：增益 1.0，<b>不衰减</b>。功率上确实 +3 dB，
            // 但所有主流播放器都是直接复制；衰减 3 dB 会让用户觉得「单声道文件音量小了」。
            _wl[0] = headroom;
            _wr[0] = headroom;
            return;
        }

        if (sourceChannels == 2 || channelMask == 0)
        {
            _wl[0] = headroom;
            _wr[1] = headroom;
            return;
        }

        float c = MinusThreeDb * headroom;
        int idx = 0;
        for (int bit = 0; bit < MaskBitsScanned && idx < sourceChannels; bit++)
        {
            uint m = 1u << bit;
            if ((channelMask & m) == 0) continue;      // 未置位的 bit 不占交错槽位

            switch (m)
            {
                case SpeakerFrontLeft:          _wl[idx] = headroom;                        break;
                case SpeakerFrontRight:         _wr[idx] = headroom;                        break;
                case SpeakerFrontCenter:        _wl[idx] = c; _wr[idx] = c;                 break;
                case SpeakerLowFrequency:                                                   break;   // 丢弃
                case SpeakerBackLeft:           _wl[idx] = c;                               break;
                case SpeakerBackRight:          _wr[idx] = c;                               break;
                case SpeakerFrontLeftOfCenter:  _wl[idx] = c;                               break;
                case SpeakerFrontRightOfCenter: _wr[idx] = c;                               break;
                case SpeakerBackCenter:         _wl[idx] = 0.5f * headroom;
                                                _wr[idx] = 0.5f * headroom;                 break;
                case SpeakerSideLeft:           _wl[idx] = c;                               break;
                case SpeakerSideRight:          _wr[idx] = c;                               break;
                default:                                                                    break;   // TOP_* 等，忽略
            }
            idx++;
        }
    }

    /// <summary>
    /// 下混。<paramref name="src"/> 是交错的 <see cref="SourceChannels"/> 声道 float，
    /// <paramref name="dst"/> 收交错立体声 float，长度需 ≥ frames*2。
    /// 立体声源走 <c>CopyTo</c> 直通，不引入任何数值变化。
    /// </summary>
    public void Downmix(ReadOnlySpan<float> src, int frames, Span<float> dst)
    {
        if (frames <= 0) return;

        if (_srcCh == 2 && _wl[0] == 1.0f && _wr[1] == 1.0f)
        {
            src[..(frames * 2)].CopyTo(dst);
            return;
        }

        int ch = _srcCh;
        for (int i = 0; i < frames; i++)
        {
            int b = i * ch;
            float l = 0f, r = 0f;
            for (int k = 0; k < ch; k++)
            {
                float v = src[b + k];
                l += _wl[k] * v;
                r += _wr[k] * v;
            }
            dst[i * 2]     = l;
            dst[i * 2 + 1] = r;
        }
    }
}

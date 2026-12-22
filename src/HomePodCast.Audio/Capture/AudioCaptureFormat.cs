using System.Runtime.InteropServices;
using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>PCM 采样的位深/编码。采集层对外**只发 float32**，这个枚举只用来描述读到的设备格式。</summary>
public enum PcmSampleType
{
    /// <summary>整数 PCM（wFormatTag=1 或 SubFormat=KSDATAFORMAT_SUBTYPE_PCM）。</summary>
    Int,
    /// <summary>IEEE 浮点（wFormatTag=3 或 SubFormat=KSDATAFORMAT_SUBTYPE_IEEE_FLOAT）。</summary>
    Float,
    /// <summary>既不是 PCM 也不是 float（压缩格式等），我们不处理。</summary>
    Unknown
}

/// <summary>
/// 一个 WAVEFORMATEX(EXTENSIBLE) 的托管镜像。
/// 存在的意义是：把那块非托管内存立刻读干净、立刻 CoTaskMemFree，
/// 上层不必抱着一个随时可能被释放的裸指针到处传。
/// </summary>
public readonly record struct AudioCaptureFormat(
    int SampleRate,
    int Channels,
    int BitsPerSample,
    PcmSampleType SampleType,
    uint ChannelMask,
    int ValidBitsPerSample)
{
    /// <summary>一帧（所有声道各一个样本）的字节数 = nBlockAlign。</summary>
    public int BytesPerFrame => Channels * BitsPerSample / 8;

    public int BytesPerSecond => SampleRate * BytesPerFrame;

    /// <summary>AirPlay 送进 ALAC 之前的目标格式：44.1 kHz 立体声 float32。</summary>
    public static AudioCaptureFormat Float32Stereo44100 => Float32(44100, 2);

    /// <summary>
    /// 构造一份 float32 交错格式。
    /// **为什么固定 float32 而不是让 WASAPI 直接转 16 位**：AUTOCONVERTPCM 转 16 位时会加 dither，
    /// 数字静音会变成 ±1 LSB 噪声（实测 176400 个样本里 22.9% 非零）。后果有两个：
    /// 静音检测不能再用 ==0，而且 ALAC 压不动（随机 LSB 不可压，静音段从接近 0 涨到 ~1.4 Mbps）。
    /// float→s16 的量化和要不要 TPDF dither，交给下游 DSP 自己决定。
    /// </summary>
    public static AudioCaptureFormat Float32(int sampleRate, int channels) =>
        new(sampleRate, channels, 32, PcmSampleType.Float,
            channels == 2 ? WaveFormatTag.SPEAKER_STEREO : 0, 32);

    public override string ToString()
    {
        string t = SampleType switch
        {
            PcmSampleType.Float => "float",
            PcmSampleType.Int => "int",
            _ => "?"
        };
        string valid = ValidBitsPerSample != 0 && ValidBitsPerSample != BitsPerSample
                     ? $"({ValidBitsPerSample} valid)" : "";
        return $"{SampleRate} Hz / {Channels}ch / {BitsPerSample}-bit {t}{valid} / mask=0x{ChannelMask:X}";
    }

    // ---------------------------------------------------------------- 非托管互转

    /// <summary>
    /// 解析一块 WAVEFORMATEX。cbSize ≥ 22 且 tag == 0xFFFE 时按 WAVEFORMATEXTENSIBLE 读扩展部分。
    /// EXTENSIBLE 的真实采样类型看 SubFormat.Data1（ksmedia.h 的 GUID 前 4 字节就是 wFormatTag）。
    /// </summary>
    internal static unsafe AudioCaptureFormat FromWaveFormat(IntPtr p)
    {
        if (p == IntPtr.Zero) throw new ArgumentNullException(nameof(p));
        var wf = (WAVEFORMATEX*)p;
        int rate = (int)wf->nSamplesPerSec;
        int ch = wf->nChannels;
        int bits = wf->wBitsPerSample;

        if (wf->wFormatTag == WaveFormatTag.WAVE_FORMAT_EXTENSIBLE && wf->cbSize >= 22)
        {
            var ext = (WAVEFORMATEXTENSIBLE*)p;
            PcmSampleType st = ext->SubFormat == WaveFormatTag.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT ? PcmSampleType.Float
                             : ext->SubFormat == WaveFormatTag.KSDATAFORMAT_SUBTYPE_PCM ? PcmSampleType.Int
                             : PcmSampleType.Unknown;
            return new AudioCaptureFormat(rate, ch, bits, st, ext->dwChannelMask, ext->wValidBitsPerSample);
        }

        PcmSampleType t = wf->wFormatTag switch
        {
            WaveFormatTag.WAVE_FORMAT_IEEE_FLOAT => PcmSampleType.Float,
            WaveFormatTag.WAVE_FORMAT_PCM => PcmSampleType.Int,
            _ => PcmSampleType.Unknown
        };
        return new AudioCaptureFormat(rate, ch, bits, t, 0, bits);
    }

    /// <summary>
    /// 拼一块 CoTaskMem 的 WAVEFORMATEX，调用方负责 <see cref="Marshal.FreeCoTaskMem"/>。
    ///
    /// 声道 ≤ 2 时用 18 字节的 WAVEFORMATEX（实测两条 loopback 后端都接受，
    /// 44.1k/48k/96k × 16/24/32/float × 单双声道全部 Initialize 返回 S_OK）；
    /// &gt; 2 声道才升级成 WAVEFORMATEXTENSIBLE ——没有 dwChannelMask 的话
    /// 引擎不知道哪一路是哪一路，下混结果是错的（不会报错，只是声音不对）。
    /// </summary>
    internal static unsafe IntPtr ToUnmanagedWaveFormat(in AudioCaptureFormat f)
    {
        ushort tag = f.SampleType == PcmSampleType.Float
                   ? WaveFormatTag.WAVE_FORMAT_IEEE_FLOAT
                   : WaveFormatTag.WAVE_FORMAT_PCM;
        var core = new WAVEFORMATEX
        {
            wFormatTag = tag,
            nChannels = (ushort)f.Channels,
            nSamplesPerSec = (uint)f.SampleRate,
            wBitsPerSample = (ushort)f.BitsPerSample,
            nBlockAlign = (ushort)(f.Channels * f.BitsPerSample / 8),
            cbSize = 0
        };
        core.nAvgBytesPerSec = core.nSamplesPerSec * core.nBlockAlign;

        if (f.Channels <= 2)
        {
            IntPtr p18 = Marshal.AllocCoTaskMem(sizeof(WAVEFORMATEX));
            *(WAVEFORMATEX*)p18 = core;
            return p18;
        }

        core.wFormatTag = WaveFormatTag.WAVE_FORMAT_EXTENSIBLE;
        core.cbSize = 22;
        var ext = new WAVEFORMATEXTENSIBLE
        {
            Format = core,
            wValidBitsPerSample = (ushort)(f.ValidBitsPerSample != 0 ? f.ValidBitsPerSample : f.BitsPerSample),
            dwChannelMask = f.ChannelMask != 0 ? f.ChannelMask : DefaultChannelMask(f.Channels),
            SubFormat = f.SampleType == PcmSampleType.Float
                      ? WaveFormatTag.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
                      : WaveFormatTag.KSDATAFORMAT_SUBTYPE_PCM
        };
        IntPtr p40 = Marshal.AllocCoTaskMem(sizeof(WAVEFORMATEXTENSIBLE));
        *(WAVEFORMATEXTENSIBLE*)p40 = ext;
        return p40;
    }

    /// <summary>ksmedia.h 的标准声道排布：前左右 / +中 / +LFE / +后左右。</summary>
    private static uint DefaultChannelMask(int channels) => channels switch
    {
        1 => WaveFormatTag.SPEAKER_FRONT_CENTER,
        2 => WaveFormatTag.SPEAKER_STEREO,
        3 => WaveFormatTag.SPEAKER_STEREO | WaveFormatTag.SPEAKER_FRONT_CENTER,
        4 => WaveFormatTag.SPEAKER_STEREO | WaveFormatTag.SPEAKER_BACK_LEFT | WaveFormatTag.SPEAKER_BACK_RIGHT,
        6 => WaveFormatTag.SPEAKER_STEREO | WaveFormatTag.SPEAKER_FRONT_CENTER |
             WaveFormatTag.SPEAKER_LOW_FREQUENCY | WaveFormatTag.SPEAKER_BACK_LEFT | WaveFormatTag.SPEAKER_BACK_RIGHT,
        _ => 0
    };
}

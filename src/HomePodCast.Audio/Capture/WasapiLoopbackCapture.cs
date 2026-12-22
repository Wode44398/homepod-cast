using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>
/// 经典端点 loopback：抓某个渲染端点的混音输出 —— 用户在电脑上放什么，我们就抓什么。
///
/// 调用序列（全部走共享模式，loopback 不支持独占；开在采集端点上会 AUDCLNT_E_WRONG_ENDPOINT_TYPE）：
/// <code>
/// CoCreateInstance(MMDeviceEnumerator)
///   → GetDefaultAudioEndpoint(eRender, eConsole)     ← 注意是 eRender
///   → IMMDevice::Activate(IID_IAudioClient)
///   → Initialize(SHARED, LOOPBACK|EVENTCALLBACK|AUTOCONVERTPCM|SRC_DEFAULT_QUALITY, 0, 0, fmt)
///   → SetEventHandle → GetService(IAudioCaptureClient) → Start
/// </code>
///
/// 两个必须知道的性质：
/// 1. **系统没声音时一个包都不发**，所以默认开了 <see cref="SilentRenderKeepAlive"/>；
///    即便如此仍然保留基类的墙钟补零作为第二道保险。
/// 2. **被主音量削**：实测主音量 −8 dB 时 0.5 幅正弦被采成 0.199，即抽头在音量之后。
///    所以默认开着<b>音量补偿</b>：盯着这个端点的主音量，削了多少 dB 就乘回多少
///    （引擎全程 float32，削了再乘回来不损失精度）。这样推出去的响度与 Windows 音量无关。
///    实测数据见 <see cref="EndpointVolumeState.CanCompensate"/>：静音不影响 loopback，音量拉到 0%
///    也补得回来。另一条天生在音量之前的路是 <see cref="ProcessLoopbackCapture"/>，
///    但它实测比这条路晚 32~37 ms 才把声音交到手里。
/// </summary>
public sealed class WasapiLoopbackCapture : WasapiCaptureBase
{
    /// <summary>每隔几个包（一个包 10 ms）读一次主音量。</summary>
    private const int VolumePollPackets = 2;

    private readonly string? _deviceId;
    private readonly bool _keepAlive;
    private readonly bool _compensate;

    // 以下只在采集线程上碰
    private EndpointVolumeReader? _volumeReader;
    private float[] _scratch = [];
    private float _gain = 1f;
    private float _targetGain = 1f;
    private int _pollCountdown;

    private volatile bool _compensationUsable = true;
    private volatile float _compensationDb;

    /// <param name="options">采集参数。</param>
    /// <param name="deviceId">
    /// 端点 ID（<see cref="AudioEndpointInfo.Id"/>）。null = 跟随系统默认播放设备。
    /// 指定了 ID 就不跟随默认设备切换（但设备被拔掉仍然会重建并失败重试）。
    /// </param>
    /// <param name="silentRenderKeepAlive">
    /// 开静音保活流。关掉的话系统静音期间全靠补零，时间轴仍然连续，
    /// 但拿不到设备时钟（<c>DevicePosition</c> 不前进），漂移估计会失效。
    /// </param>
    /// <param name="compensateEndpointVolume">
    /// 把 Windows 主音量削掉的那部分乘回来（见类注释第 2 条）。关掉就是老行为：采到什么是什么。
    /// </param>
    public WasapiLoopbackCapture(AudioCaptureOptions? options = null,
                                 string? deviceId = null,
                                 bool silentRenderKeepAlive = true,
                                 bool compensateEndpointVolume = false)
        : base(options)
    {
        _deviceId = deviceId;
        _keepAlive = silentRenderKeepAlive;
        _compensate = compensateEndpointVolume;
    }

    public override string BackendName => "EndpointLoopback";

    /// <summary>是否开了音量补偿。</summary>
    public bool CompensatesEndpointVolume => _compensate;

    /// <summary>此刻还补得回来吗（见 <see cref="EndpointVolumeState.CanCompensate"/>）。没开补偿时恒为 true。</summary>
    public bool CompensationUsable => _compensationUsable;

    /// <summary>此刻正在补多少 dB（0 = Windows 音量拉满或由硬件执行）。</summary>
    public float CompensationDb => _compensationDb;

    private protected override ReadOnlySpan<float> Transform(ReadOnlySpan<float> samples, int channels)
    {
        EndpointVolumeReader? reader = _volumeReader;
        if (reader is null) return samples;

        if (--_pollCountdown <= 0)
        {
            _pollCountdown = VolumePollPackets;
            if (reader.TryRead(out EndpointVolumeState state))
            {
                bool usable = state.CanCompensate;
                float db = usable ? state.CompensationDb : 0f;
                _targetGain = db <= 0.001f ? 1f : MathF.Pow(10f, db / 20f);
                _compensationUsable = usable;
                _compensationDb = db;
            }
        }

        float from = _gain, to = _targetGain;
        if (from == 1f && to == 1f) return samples;      // Windows 音量拉满：原样放行，零拷贝

        if (_scratch.Length < samples.Length) _scratch = new float[samples.Length];
        Span<float> dst = _scratch.AsSpan(0, samples.Length);
        int frames = samples.Length / channels;
        if (from == to)
        {
            for (int i = 0; i < samples.Length; i++) dst[i] = samples[i] * to;
        }
        else
        {
            // 用户正在拖 Windows 音量：增益在这一个包里线性滑过去，不然每 20 ms 一个台阶就是咔哒声。
            float step = (to - from) / frames;
            float g = from;
            for (int f = 0, i = 0; f < frames; f++)
            {
                g += step;
                for (int c = 0; c < channels; c++, i++) dst[i] = samples[i] * g;
            }
            _gain = to;
        }
        return dst;
    }

    /// <summary>
    /// 端点 loopback 的 DevicePosition 可用：实测严格单调、每包步进一个引擎周期，
    /// 而且跨静音间隙**连续不跳**（正因为如此，它不能用来测间隙长度 —— 那个要用 QPC）。
    /// 注意它的单位是端点混音率的帧，见 <see cref="DeviceMixFormat"/>。
    /// </summary>
    protected override bool DevicePositionUsable => true;

    /// <summary>
    /// 当前会话所用端点的混音格式（Start 之后才有值）。它的 <c>SampleRate</c> 就是
    /// <c>DevicePosition</c> 的计数速率，做漂移估计时必须用它当分母。
    /// </summary>
    public AudioCaptureFormat? DeviceMixFormat { get; private set; }

    private static AudioCaptureFormat? TryReadMixFormat(IAudioClient client)
    {
        IntPtr p = IntPtr.Zero;
        try
        {
            if (client.GetMixFormat(out p) < 0 || p == IntPtr.Zero) return null;
            return AudioCaptureFormat.FromWaveFormat(p);
        }
        finally
        {
            // CoTaskMemAlloc 的内存，不放就是每次重建漏 40 字节
            if (p != IntPtr.Zero) Native.CoTaskMemFree(p);
        }
    }

    private protected override IAudioClient CreateClient(IMMDeviceEnumerator enumerator, List<Action> cleanup)
    {
        IMMDevice? device = null;
        try
        {
            if (_deviceId is null)
            {
                // eConsole = 用户在托盘里选的那个"默认设备"，直觉上就是"我听到的声音"。
                // NAudio 用 eMultimedia；本机上两者是同一个设备，但有人把默认通信设备设成耳机时
                // 跟 eConsole 走更符合用户预期。eCommunications 绝对不能用。
                ComUtil.ThrowIfFailed(
                    enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device),
                    "GetDefaultAudioEndpoint(eRender, eConsole)");
            }
            else
            {
                ComUtil.ThrowIfFailed(enumerator.GetDevice(_deviceId, out device),
                                      $"GetDevice({_deviceId})");
            }
            if (device is null) throw new WasapiException(Msg.T("GetDefaultAudioEndpoint 返回了 null 设备", "GetDefaultAudioEndpoint returned a null device"), HResult.E_FAIL);

            // 所有权立刻交给 cleanup（基类保证逆序执行，且 CreateClient 抛异常时也会执行）。
            // 必须**先转移再做后续操作**：如果先做 Activate 再转移，中途抛异常就会同时被
            // catch 和 cleanup 各放一次 —— 双重 Release 会把别人的引用计数打穿。
            IMMDevice dev = device;
            device = null;
            cleanup.Add(() => { IMMDevice? d = dev; ComUtil.Release(ref d); });

            if (_compensate)
            {
                // 读不到（驱动不支持等）就当没开：gain 恒为 1，行为同老版本。
                EndpointVolumeReader? reader = EndpointVolumeReader.TryCreate(dev);
                _volumeReader = reader;
                _gain = _targetGain = 1f;
                _pollCountdown = 0;
                if (reader is not null)
                {
                    // 开场就把增益定到位，免得第一个包从 1 滑过去（那是一声由小变大的"噗"）。
                    if (reader.TryRead(out EndpointVolumeState st) && st.CanCompensate && st.CompensationDb > 0.001f)
                        _gain = _targetGain = MathF.Pow(10f, st.CompensationDb / 20f);
                    cleanup.Add(() => { _volumeReader = null; reader.Dispose(); });
                }
            }

            if (_keepAlive)
            {
                // 保活流必须在 loopback 流之前起来：引擎先转起来，loopback 才有东西可抓。
                SilentRenderKeepAlive? ka = SilentRenderKeepAlive.TryStart(dev);
                if (ka is not null) cleanup.Add(ka.Dispose);
            }

            IAudioClient client = ComUtil.Activate<IAudioClient>(dev, Native.IID_IAudioClient,
                                                                 "IMMDevice::Activate(IAudioClient)");

            // 在 Initialize 之前把端点的混音格式读出来 —— 这是 DevicePosition 的计数速率。
            // 我们请求 44100 而端点跑 48000 时，一个包交付 441 帧但 devPos 前进 480；
            // 下游拿 44100 当分母算漂移会得到 +8.8% 的假 ε（实测，见 CapturedAudioInfo.DevicePosition）。
            DeviceMixFormat = TryReadMixFormat(client);
            DeviceClockRate = DeviceMixFormat?.SampleRate ?? 0;

            return client;
        }
        catch
        {
            ComUtil.Release(ref device);
            throw;
        }
    }
}

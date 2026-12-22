using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>
/// 真·采集端点（麦克风 / 线路输入）的采集。
///
/// 它不是产品功能的一部分 —— 存在的唯一理由是**测量声学端到端延迟**：
/// 在电脑扬声器上放一串脉冲，麦克风会听到**两次**，一次来自电脑喇叭、一次来自 HomePod，
/// 两者的时间差就是这条链路的实际延迟。这是协议层完全测不出来的东西
/// （HomePod 对"音频能不能解密"零反馈，见 <c>probe-realdevice.md</c> §5.2）。
///
/// 与两条 loopback 后端的唯一区别是**不带 <c>AUDCLNT_STREAMFLAGS_LOOPBACK</c>**：
/// 采集端点本来就是输入方向，带上那个标志会直接 <c>AUDCLNT_E_WRONG_ENDPOINT_TYPE</c>。
/// 其余（事件驱动循环、MMCSS、断流重建、COM 释放）全部复用基类。
/// </summary>
public sealed class WasapiMicrophoneCapture : WasapiCaptureBase
{
    private readonly string? _deviceId;

    /// <param name="deviceId">采集端点 ID；null = 系统默认录音设备。</param>
    public WasapiMicrophoneCapture(AudioCaptureOptions? options = null, string? deviceId = null)
        : base(options) => _deviceId = deviceId;

    public override string BackendName => "Microphone";

    private protected override bool UseLoopbackFlag => false;

    /// <summary>
    /// 麦克风一直在产数据，用不上墙钟补零；而且 <c>DevicePosition</c> 在采集端点上可用，
    /// 时间戳直接可信。
    /// </summary>
    protected override bool DevicePositionUsable => true;

    private protected override IAudioClient CreateClient(IMMDeviceEnumerator enumerator, List<Action> cleanup)
    {
        IMMDevice? device = null;
        try
        {
            if (_deviceId is null)
            {
                // eConsole：跟"用户在设置里选的默认录音设备"走，和 loopback 那边保持一致。
                ComUtil.ThrowIfFailed(
                    enumerator.GetDefaultAudioEndpoint(EDataFlow.eCapture, ERole.eConsole, out device),
                    "GetDefaultAudioEndpoint(eCapture, eConsole)");
            }
            else
            {
                ComUtil.ThrowIfFailed(enumerator.GetDevice(_deviceId, out device), $"GetDevice({_deviceId})");
            }
            if (device is null) throw new WasapiException(Msg.T("拿到的采集设备是 null", "The capture device is null"), HResult.E_FAIL);

            // 所有权立刻转给 cleanup：先转移再做后续操作，否则中途抛异常会被 catch 和 cleanup
            // 各放一次，双重 Release 会把别人的引用计数打穿。
            IMMDevice dev = device;
            device = null;
            cleanup.Add(() => { IMMDevice? d = dev; ComUtil.Release(ref d); });

            IAudioClient client = ComUtil.Activate<IAudioClient>(dev, Native.IID_IAudioClient,
                                                                 "IMMDevice::Activate(IAudioClient)");
            DeviceClockRate = Format.SampleRate;   // 采集端点的 DevicePosition 就按我们请求的率计数
            return client;
        }
        catch
        {
            ComUtil.Release(ref device);
            throw;
        }
    }
}

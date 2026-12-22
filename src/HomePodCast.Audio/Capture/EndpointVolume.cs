using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>
/// 某个播放端点此刻的主音量状态（Windows 音量滑块 + 静音键）。
/// </summary>
/// <param name="LevelDb">主音量，dB（0 = 拉满）。</param>
/// <param name="MinDb">这个端点能调到的最小 dB。调到它就等于彻底没声。</param>
/// <param name="Scalar">主音量 0..1（就是滑块上的百分比）。</param>
/// <param name="Muted">是否按了静音。</param>
/// <param name="HardwareSupport">ENDPOINT_HARDWARE_SUPPORT_* 位：1 = 音量是硬件做的，2 = 静音是硬件做的。</param>
public readonly record struct EndpointVolumeState(
    float LevelDb, float MinDb, float Scalar, bool Muted, uint HardwareSupport)
{
    /// <summary>音量由硬件执行：loopback 抽头在它之前，采到的信号不受音量影响。</summary>
    public bool HardwareVolume => (HardwareSupport & 0x1) != 0;

    /// <summary>静音由硬件执行：按了静音 loopback 仍然有声（本项目用户的显示器就是这样）。</summary>
    public bool HardwareMute => (HardwareSupport & 0x2) != 0;

    /// <summary>端点 loopback 采到的信号被主音量削掉了多少，就补回多少（dB，≥ 0）。</summary>
    public float CompensationDb => HardwareVolume ? 0f : Math.Max(0f, -LevelDb);

    /// <summary>
    /// 端点 loopback 采到的东西还能不能还原成「应用本来的响度」。
    ///
    /// 本机实测（2026-12，Windows 11）：
    /// <list type="bullet">
    /// <item>软件音量的端点（范围 −96..0 dB）：采到的信号被削的量与 <see cref="LevelDb"/> 逐档相等
    ///   （50% → −10.52 dB，10% → −34.77，2% → −58.18，0% → −96.00），乘回去后与进程 loopback
    ///   相差 0.00~0.01 dB。拉到 0% 也只是削 96 dB，float32 里信号还在，照样补得回来。</item>
    /// <item><b>静音不影响 loopback</b>：硬件静音的显示器和软件静音的虚拟声卡上，静音时采到的电平都与
    ///   进程 loopback 相同。所以这里不看 <see cref="Muted"/>。</item>
    /// <item>硬件音量的端点（蓝牙耳机，位 0x1）：音量 37% 时采到的仍是原始电平，不需要补。</item>
    /// </list>
    /// 唯一补不了的是要补的量超过 <see cref="EndpointVolume.MaxCompensationDb"/>（现有设备上不会出现）。
    /// </summary>
    public bool CanCompensate => HardwareVolume || -LevelDb <= EndpointVolume.MaxCompensationDb;
}

/// <summary>读（测量工具里也写）播放端点的主音量。</summary>
public static class EndpointVolume
{
    /// <summary>最多补这么多。Windows 软件音量的下限是 −96 dB，实测补到 96 dB 仍然准确。</summary>
    public const float MaxCompensationDb = 100f;

    /// <summary>读一次。deviceId = null 读默认播放设备。任何失败返回 null。</summary>
    public static EndpointVolumeState? TryRead(string? deviceId = null)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        EndpointVolumeReader? reader = null;
        try
        {
            enumerator = ComUtil.CreateDeviceEnumerator();
            int hr = deviceId is null
                ? enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device)
                : enumerator.GetDevice(deviceId, out device);
            if (hr < 0 || device is null) return null;
            reader = EndpointVolumeReader.TryCreate(device);
            return reader is not null && reader.TryRead(out EndpointVolumeState s) ? s : null;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            reader?.Dispose();
            ComUtil.Release(ref device);
            ComUtil.Release(ref enumerator);
        }
    }

    /// <summary>
    /// 把某个端点的主音量设成 0..1。**只给测量工具用**（验证音量补偿时要临时改一下再改回去），
    /// 产品代码不动用户的系统音量。
    /// </summary>
    public static bool TrySetScalar(string? deviceId, float scalar)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioEndpointVolume? volume = null;
        try
        {
            enumerator = ComUtil.CreateDeviceEnumerator();
            int hr = deviceId is null
                ? enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device)
                : enumerator.GetDevice(deviceId, out device);
            if (hr < 0 || device is null) return false;
            volume = ComUtil.Activate<IAudioEndpointVolume>(device, Native.IID_IAudioEndpointVolume,
                                                            "IMMDevice::Activate(IAudioEndpointVolume)");
            Guid ctx = Guid.Empty;
            return volume.SetMasterVolumeLevelScalar(Math.Clamp(scalar, 0f, 1f), ref ctx) >= 0;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            ComUtil.Release(ref volume);
            ComUtil.Release(ref device);
            ComUtil.Release(ref enumerator);
        }
    }
}

/// <summary>
/// 握着一个端点的 IAudioEndpointVolume，反复读。创建和读取必须在同一个 COM 单元里（采集线程是 MTA）。
/// 硬件支持位和音量范围创建时读一次（它们不会变）。
/// </summary>
internal sealed class EndpointVolumeReader : IDisposable
{
    private IAudioEndpointVolume? _volume;
    private readonly uint _hardware;
    private readonly float _minDb;

    private EndpointVolumeReader(IAudioEndpointVolume volume, uint hardware, float minDb)
    {
        _volume = volume;
        _hardware = hardware;
        _minDb = minDb;
    }

    public static EndpointVolumeReader? TryCreate(IMMDevice device)
    {
        IAudioEndpointVolume? volume = null;
        try
        {
            Guid iid = Native.IID_IAudioEndpointVolume;
            if (device.Activate(ref iid, Native.CLSCTX_ALL, IntPtr.Zero, out object? o) < 0 || o is null) return null;
            volume = (IAudioEndpointVolume)o;
            if (volume.QueryHardwareSupport(out uint hardware) < 0) hardware = 0;
            if (volume.GetVolumeRange(out float minDb, out _, out _) < 0) minDb = -96f;
            var reader = new EndpointVolumeReader(volume, hardware, minDb);
            volume = null;
            return reader;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            ComUtil.Release(ref volume);
        }
    }

    public bool TryRead(out EndpointVolumeState state)
    {
        state = default;
        IAudioEndpointVolume? v = _volume;
        if (v is null) return false;
        if (v.GetMasterVolumeLevel(out float db) < 0) return false;
        if (v.GetMute(out bool muted) < 0) return false;
        if (v.GetMasterVolumeLevelScalar(out float scalar) < 0) scalar = 0f;
        state = new EndpointVolumeState(db, _minDb, scalar, muted, _hardware);
        return true;
    }

    public void Dispose() => ComUtil.Release(ref _volume);
}

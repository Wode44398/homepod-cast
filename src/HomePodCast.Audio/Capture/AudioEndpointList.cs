using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>一个渲染端点的可显示信息，给 UI 的"指定设备"下拉用。</summary>
public sealed record AudioEndpointInfo
{
    /// <summary>端点 ID（<c>{0.0.0.00000000}.{guid}</c> 形式），传给
    /// <see cref="WasapiLoopbackCapture"/> 的构造函数即可锁定这个设备。</summary>
    public required string Id { get; init; }

    /// <summary>PKEY_Device_FriendlyName，例如 "扬声器 (Realtek Audio)"。取不到时回落到端点 ID。</summary>
    public required string FriendlyName { get; init; }

    /// <summary>设备接口名（声卡名），例如 "NVIDIA High Definition Audio"。可能为 null。</summary>
    public string? InterfaceName { get; init; }

    public AudioDeviceState State { get; init; }

    /// <summary>是不是 eConsole 默认设备（用户在托盘里选的那个）。</summary>
    public bool IsDefaultConsole { get; init; }

    /// <summary>是不是 eMultimedia 默认设备。绝大多数机器上与 eConsole 相同。</summary>
    public bool IsDefaultMultimedia { get; init; }

    /// <summary>是不是 eCommunications 默认设备（通话设备）。loopback 不该跟着它走。</summary>
    public bool IsDefaultCommunications { get; init; }

    /// <summary>
    /// 当前混音格式。ACTIVE 设备优先用 <c>IAudioClient::GetMixFormat</c>；
    /// 拿不到（设备被禁用/拔出）时回落到属性存储里的 PKEY_AudioEngine_DeviceFormat。
    /// 两条都失败就是 null。
    /// </summary>
    public AudioCaptureFormat? MixFormat { get; init; }

    public override string ToString() =>
        Msg.T($"{FriendlyName}{(IsDefaultConsole ? " [默认]" : "")} — {MixFormat?.ToString() ?? "格式未知"}", $"{FriendlyName}{(IsDefaultConsole ? " [default]" : "")} — {MixFormat?.ToString() ?? "unknown format"}");
}

/// <summary>
/// 枚举渲染端点。纯读取，不持有任何 COM 对象 —— 每次调用现建现放，
/// 免得 UI 抱着一堆 IMMDevice 让设备无法被驱动卸载。
/// </summary>
public static class AudioEndpointList
{
    /// <summary>
    /// 列出所有渲染端点。
    /// </summary>
    /// <param name="stateMask">
    /// 要包含的设备状态。默认只列 ACTIVE —— 把 DISABLED/UNPLUGGED 也列出来只会让用户
    /// 选到一个开不起来的设备。要做"显示已禁用的设备"就传
    /// <c>AudioDeviceState.Active | AudioDeviceState.Unplugged | ...</c>。
    /// </param>
    /// <param name="includeMixFormat">
    /// 是否顺带读混音格式。为 true 时每个 ACTIVE 设备都要 Activate 一次 IAudioClient，
    /// 一二十毫秒的事，但别放在 UI 线程的高频路径上。
    /// </param>
    public static IReadOnlyList<AudioEndpointInfo> GetRenderEndpoints(
        AudioDeviceState stateMask = AudioDeviceState.Active,
        bool includeMixFormat = true)
    {
        var result = new List<AudioEndpointInfo>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator = ComUtil.CreateDeviceEnumerator();

            string? defConsole = TryGetDefaultId(enumerator, ERole.eConsole);
            string? defMultimedia = TryGetDefaultId(enumerator, ERole.eMultimedia);
            string? defComms = TryGetDefaultId(enumerator, ERole.eCommunications);

            ComUtil.ThrowIfFailed(
                enumerator.EnumAudioEndpoints(EDataFlow.eRender, (uint)stateMask, out collection),
                "EnumAudioEndpoints(eRender)");
            ComUtil.ThrowIfFailed(collection.GetCount(out uint count), "IMMDeviceCollection::GetCount");

            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    if (collection.Item(i, out device) < 0 || device is null) continue;
                    AudioEndpointInfo? info = Describe(device, defConsole, defMultimedia, defComms, includeMixFormat);
                    if (info is not null) result.Add(info);
                }
                finally
                {
                    ComUtil.Release(ref device);
                }
            }
        }
        finally
        {
            ComUtil.Release(ref collection);
            ComUtil.Release(ref enumerator);
        }
        return result;
    }

    /// <summary>默认播放设备（eConsole）的混音格式。拿不到返回 null。</summary>
    public static AudioCaptureFormat? GetDefaultRenderMixFormat()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            enumerator = ComUtil.CreateDeviceEnumerator();
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device) < 0 || device is null)
                return null;
            return TryGetMixFormat(device);
        }
        finally
        {
            ComUtil.Release(ref device);
            ComUtil.Release(ref enumerator);
        }
    }

    /// <summary>默认播放设备（eConsole）的端点 ID。拿不到返回 null（系统上没有可用播放设备）。</summary>
    public static string? GetDefaultRenderEndpointId()
    {
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = ComUtil.CreateDeviceEnumerator();
            return TryGetDefaultId(enumerator, ERole.eConsole);
        }
        finally
        {
            ComUtil.Release(ref enumerator);
        }
    }

    // ---------------------------------------------------------------- 内部

    private static string? TryGetDefaultId(IMMDeviceEnumerator enumerator, ERole role)
    {
        IMMDevice? device = null;
        try
        {
            // 一台机器可能一个播放设备都没有（全禁用 / 远程会话），此时返回 E_NOTFOUND，
            // 这是正常状态不是错误，所以这里吞掉 HRESULT。
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, role, out device) < 0 || device is null)
                return null;
            return device.GetId(out string? id) == HResult.S_OK ? id : null;
        }
        finally
        {
            ComUtil.Release(ref device);
        }
    }

    private static AudioEndpointInfo? Describe(IMMDevice device, string? defConsole, string? defMultimedia,
                                               string? defComms, bool includeMixFormat)
    {
        if (device.GetId(out string? id) < 0 || id is null) return null;
        // 拿不到状态就当它未知（0）：不该因为一个属性读失败就把整个端点从列表里抹掉。
        if (device.GetState(out uint state) < 0) state = 0;

        string? friendly = null;
        string? iface = null;
        AudioCaptureFormat? format = null;

        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(Native.STGM_READ, out store) == HResult.S_OK && store is not null)
            {
                friendly = ComUtil.TryGetStringProperty(store, Native.PKEY_Device_FriendlyName);
                iface = ComUtil.TryGetStringProperty(store, Native.PKEY_DeviceInterface_FriendlyName);
                if (includeMixFormat)
                    format = ComUtil.TryGetWaveFormatProperty(store, Native.PKEY_AudioEngine_DeviceFormat);
            }
        }
        finally
        {
            ComUtil.Release(ref store);
        }

        // 属性存储里的 DeviceFormat 是驱动侧格式；ACTIVE 设备上 GetMixFormat 更准
        // （它是引擎实际在用的共享模式格式），所以能拿就用它覆盖。
        if (includeMixFormat && (state & DeviceStateFlags.ACTIVE) != 0)
            format = TryGetMixFormat(device) ?? format;

        return new AudioEndpointInfo
        {
            Id = id,
            FriendlyName = friendly ?? id,
            InterfaceName = iface,
            State = (AudioDeviceState)state,
            IsDefaultConsole = id == defConsole,
            IsDefaultMultimedia = id == defMultimedia,
            IsDefaultCommunications = id == defComms,
            MixFormat = format
        };
    }

    private static AudioCaptureFormat? TryGetMixFormat(IMMDevice device)
    {
        IAudioClient? client = null;
        IntPtr pFormat = IntPtr.Zero;
        try
        {
            Guid iid = Native.IID_IAudioClient;
            if (device.Activate(ref iid, Native.CLSCTX_ALL, IntPtr.Zero, out object? o) < 0 || o is null)
                return null;
            client = (IAudioClient)o;
            if (client.GetMixFormat(out pFormat) < 0 || pFormat == IntPtr.Zero) return null;
            return AudioCaptureFormat.FromWaveFormat(pFormat);
        }
        catch (InvalidCastException)
        {
            return null;
        }
        finally
        {
            // GetMixFormat 返回的是 CoTaskMemAlloc 的内存，不放就是每次枚举漏 40 字节。
            if (pFormat != IntPtr.Zero) Native.CoTaskMemFree(pFormat);
            ComUtil.Release(ref client);
        }
    }
}

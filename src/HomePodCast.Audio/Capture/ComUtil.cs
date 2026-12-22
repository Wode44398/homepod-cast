using System.Runtime.InteropServices;
using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>
/// COM / PROPVARIANT / WAVEFORMATEX 的杂活。
/// 单独抽出来是因为这些地方全都是"抄错了不报错、只是行为不对"的类型：
/// 忘了 PropVariantClear 只表现为慢性内存增长，忘了 CoTaskMemFree 同理，
/// 而 RCW 不显式 Release 只表现为设备一直被占着（音量合成器里赖着不走）。
/// </summary>
internal static class ComUtil
{
    /// <summary>hr &lt; 0 就抛。成功码（S_FALSE / AUDCLNT_S_*）原样放过，调用点自己分辨。</summary>
    public static void ThrowIfFailed(int hr, string what)
    {
        if (hr < 0) throw new WasapiException(what, hr);
    }

    /// <summary>
    /// 显式释放 RCW 并置空。COM 对象不释放会让端点一直保持"被占用"，
    /// 长跑几小时后设备切换会开始失败；等 GC 是不行的（终结器时机不可控）。
    /// </summary>
    public static void Release<T>(ref T? obj) where T : class
    {
        if (obj is null) return;
        object o = obj;
        obj = null;
        if (Marshal.IsComObject(o))
        {
            try { Marshal.ReleaseComObject(o); }
            catch (ArgumentException) { /* 已经被释放过，忽略 */ }
        }
    }

    /// <summary>CoCreateInstance(CLSID_MMDeviceEnumerator)。所有链路的第一步。</summary>
    public static IMMDeviceEnumerator CreateDeviceEnumerator()
    {
        Guid clsid = Native.CLSID_MMDeviceEnumerator;
        Guid iid = Native.IID_IMMDeviceEnumerator;
        ThrowIfFailed(Native.CoCreateInstance(ref clsid, IntPtr.Zero, Native.CLSCTX_ALL, ref iid, out object? o),
                      "CoCreateInstance(MMDeviceEnumerator)");
        return (IMMDeviceEnumerator)o!;
    }

    /// <summary>IMMDevice::Activate 的泛型封装（iid 必须与 T 对应，否则拿到的 vtable 是别的接口）。</summary>
    public static T Activate<T>(IMMDevice device, Guid iid, string what) where T : class
    {
        ThrowIfFailed(device.Activate(ref iid, Native.CLSCTX_ALL, IntPtr.Zero, out object? o), what);
        return (T)o!;
    }

    /// <summary>IAudioClient::GetService 的泛型封装。</summary>
    public static T GetService<T>(IAudioClient client, Guid iid, string what) where T : class
    {
        ThrowIfFailed(client.GetService(ref iid, out object? o), what);
        return (T)o!;
    }

    // ---------------------------------------------------------------- PROPVARIANT

    /// <summary>
    /// 读一个 VT_LPWSTR 属性。失败或类型不符返回 null（设备被拔掉时属性存取会失败，
    /// 这在枚举里是常态，不该抛）。
    /// </summary>
    public static unsafe string? TryGetStringProperty(IPropertyStore store, PROPERTYKEY key)
    {
        int size = sizeof(PROPVARIANT);
        IntPtr pv = Marshal.AllocCoTaskMem(size);
        try
        {
            new Span<byte>((void*)pv, size).Clear();
            if (store.GetValue(ref key, pv) < 0) return null;
            var v = (PROPVARIANT*)pv;
            return v->vt == PROPVARIANT.VT_LPWSTR && v->Union0 != 0
                 ? Marshal.PtrToStringUni(v->Union0)
                 : null;
        }
        finally
        {
            Native.PropVariantClear(pv);
            Marshal.FreeCoTaskMem(pv);
        }
    }

    /// <summary>
    /// 读一个 VT_BLOB 属性并按 WAVEFORMATEX(EXTENSIBLE) 解析。
    /// 用于 PKEY_AudioEngine_DeviceFormat —— 设备不是 ACTIVE 时 GetMixFormat 会失败，
    /// 但属性存储里这份格式仍然读得到，用来给 UI 显示"当前混音格式"。
    /// </summary>
    public static unsafe AudioCaptureFormat? TryGetWaveFormatProperty(IPropertyStore store, PROPERTYKEY key)
    {
        int size = sizeof(PROPVARIANT);
        IntPtr pv = Marshal.AllocCoTaskMem(size);
        try
        {
            new Span<byte>((void*)pv, size).Clear();
            if (store.GetValue(ref key, pv) < 0) return null;
            var v = (PROPVARIANT*)pv;
            if (v->vt != PROPVARIANT.VT_BLOB) return null;
            uint cb = (uint)(v->Union0 & 0xFFFF_FFFF);
            IntPtr blob = v->Union1;
            if (blob == IntPtr.Zero || cb < 18) return null;
            return AudioCaptureFormat.FromWaveFormat(blob);
        }
        finally
        {
            Native.PropVariantClear(pv);
            Marshal.FreeCoTaskMem(pv);
        }
    }

    // ---------------------------------------------------------------- QPC

    private static readonly long QpcFrequency = QueryQpcFrequency();

    private static long QueryQpcFrequency()
    {
        Native.QueryPerformanceFrequency(out long f);
        return f <= 0 ? 10_000_000 : f;
    }

    /// <summary>
    /// 当前 QPC，换算成 100 ns 单位 —— 与 <c>IAudioCaptureClient::GetBuffer</c> 写回的
    /// <c>pu64QPCPosition</c> 同一口径（驱动那边算的是 1e7 * t / QPF），可以直接相减。
    ///
    /// 【为什么不写成 t * (1e7 / freq) 的浮点式】开机久了 t 能到 1e14 量级，
    /// double 只有 53 位尾数，做一次乘法就把亚微秒精度磨掉了；补零逻辑靠这个值算目标帧数，
    /// 磨掉的精度会变成长跑后的静音块尺寸误差。整数商余分解是精确的。
    /// </summary>
    public static long Qpc100ns()
    {
        Native.QueryPerformanceCounter(out long t);
        long f = QpcFrequency;
        return (t / f) * 10_000_000L + (t % f) * 10_000_000L / f;
    }
}

/// <summary>
/// HRESULT 的可读化。单独放在这里而不是 <see cref="WasapiException"/> 里，
/// 是因为 <c>Exception</c> 自己有个 <c>HResult</c> 属性，在异常类内部写
/// <c>HResult.E_NOTIMPL</c> 会被解析成那个属性而编译失败。
/// </summary>
internal static class HrText
{
    /// <summary>设备没了 / 资源被抢走 / 音频服务停了 —— 这几类要重建整条链，不是致命错误。</summary>
    public static bool IsRecoverable(int hr) => hr is
        AudClnt.E_DEVICE_INVALIDATED or
        AudClnt.E_RESOURCES_INVALIDATED or
        AudClnt.E_SERVICE_NOT_RUNNING or
        AudClnt.E_DEVICE_IN_USE or
        AudClnt.E_ENDPOINT_CREATE_FAILED;

    public static string Describe(int hr) => hr switch
    {
        AudClnt.E_NOT_INITIALIZED => "AUDCLNT_E_NOT_INITIALIZED",
        AudClnt.E_ALREADY_INITIALIZED => "AUDCLNT_E_ALREADY_INITIALIZED",
        AudClnt.E_WRONG_ENDPOINT_TYPE => Msg.T("AUDCLNT_E_WRONG_ENDPOINT_TYPE（loopback 开在了采集端点上）", "AUDCLNT_E_WRONG_ENDPOINT_TYPE (loopback opened on a capture endpoint)"),
        AudClnt.E_DEVICE_INVALIDATED => Msg.T("AUDCLNT_E_DEVICE_INVALIDATED（设备被拔出/禁用）", "AUDCLNT_E_DEVICE_INVALIDATED (the device was unplugged or disabled)"),
        AudClnt.E_OUT_OF_ORDER => Msg.T("AUDCLNT_E_OUT_OF_ORDER（GetBuffer/ReleaseBuffer 没有严格交替）", "AUDCLNT_E_OUT_OF_ORDER (GetBuffer/ReleaseBuffer not strictly alternating)"),
        AudClnt.E_UNSUPPORTED_FORMAT => Msg.T("AUDCLNT_E_UNSUPPORTED_FORMAT（漏了 AUTOCONVERTPCM？）", "AUDCLNT_E_UNSUPPORTED_FORMAT (AUTOCONVERTPCM missing?)"),
        AudClnt.E_DEVICE_IN_USE => Msg.T("AUDCLNT_E_DEVICE_IN_USE（别的 app 占了独占模式）", "AUDCLNT_E_DEVICE_IN_USE (another app has exclusive use of the device)"),
        AudClnt.E_SERVICE_NOT_RUNNING => Msg.T("AUDCLNT_E_SERVICE_NOT_RUNNING（Windows Audio 服务没跑）", "AUDCLNT_E_SERVICE_NOT_RUNNING (the Windows Audio service is not running)"),
        AudClnt.E_BUFDURATION_PERIOD_NOT_EQUAL => Msg.T("AUDCLNT_E_BUFDURATION_PERIOD_NOT_EQUAL（共享+事件模式两个时长必须都传 0）", "AUDCLNT_E_BUFDURATION_PERIOD_NOT_EQUAL (both durations must be 0 in shared event mode)"),
        AudClnt.E_EVENTHANDLE_NOT_SET => Msg.T("AUDCLNT_E_EVENTHANDLE_NOT_SET（Start 之前忘了 SetEventHandle）", "AUDCLNT_E_EVENTHANDLE_NOT_SET (SetEventHandle missing before Start)"),
        AudClnt.E_INVALID_DEVICE_PERIOD => "AUDCLNT_E_INVALID_DEVICE_PERIOD",
        AudClnt.E_INVALID_STREAM_FLAG => "AUDCLNT_E_INVALID_STREAM_FLAG",
        AudClnt.E_RESOURCES_INVALIDATED => "AUDCLNT_E_RESOURCES_INVALIDATED",
        AudClnt.E_EXCLUSIVE_MODE_ONLY => "AUDCLNT_E_EXCLUSIVE_MODE_ONLY",
        Interop.HResult.E_NOTIMPL => Msg.T("E_NOTIMPL（进程 loopback 的 GetMixFormat 就是这个，属正常）", "E_NOTIMPL (expected for GetMixFormat on process loopback)"),
        Interop.HResult.E_INVALIDARG => "E_INVALIDARG",
        Interop.HResult.E_NOINTERFACE => "E_NOINTERFACE",
        Interop.HResult.AUDCLNT_E_SESSION_DISCONNECTED => Msg.T("AUDCLNT_E_SESSION_DISCONNECTED（会话随进程退出消失了）", "AUDCLNT_E_SESSION_DISCONNECTED (the session ended with its process)"),
        _ => ""
    };
}

/// <summary>带 HRESULT 的 WASAPI 异常。消息里带上 AUDCLNT_* 符号名，日志里一眼能看出是哪类失败。</summary>
public sealed class WasapiException : Exception
{
    /// <summary>原始 HRESULT。（基类的 <c>Exception.HResult</c> 也设了同一个值。）</summary>
    public int ErrorCode { get; }

    internal WasapiException(string what, int hr)
        : base(Msg.T($"{what} 失败：0x{hr:X8} {HrText.Describe(hr)}", $"{what} failed: 0x{hr:X8} {HrText.Describe(hr)}"))
    {
        ErrorCode = hr;
        HResult = hr;
    }

    /// <summary>true = 重建整条采集链就能恢复；false = 配置/编程错误，重试无意义。</summary>
    public bool IsRecoverable => HrText.IsRecoverable(ErrorCode);
}

using System.Runtime.InteropServices;

namespace HomePodCast.Audio.Capture.Interop;

// =====================================================================================
// WASAPI / MMDevice COM 互操作定义。
//
// 【为什么每个接口都是"平的"，不用 C# 接口继承】
// COM 的 IAudioClient2 : IAudioClient、IAudioSessionControl2 : IAudioSessionControl 在
// 头文件里是继承关系，但 [ComImport] 接口的 vtable 槽位是按**本接口内声明顺序**排的。
// 用 C# 继承再拿 new 重声明父接口方法能跑通，可它把"槽位从哪儿开始数"这件事变成了
// 运行时行为的隐含约定 —— 一旦哪天 CLR 改口径，症状是随机崩溃而不是编译错。
// 这里一律不继承、把父接口方法按 vtable 顺序原样抄进来，槽位 = 声明序号 + 3（IUnknown 三个）
// 这条规则就永远成立，也是 NAudio / CSCore 的写法。
// 代价：拿到 IAudioClient3 想当 IAudioClient 用要重新 QI，不能直接 cast。
//
// 【为什么全部 [PreserveSig]】
// AUDCLNT_S_BUFFER_EMPTY(0x08890001) / AUDCLNT_S_POSITION_STALLED(0x08890003) 是**成功**
// HRESULT。默认 PreserveSig=false 时 CLR 只在 hr<0 抛异常，这些码会被静默吞掉，
// 调用点就分不清"没数据"和"有 0 帧"—— 采集循环会当成有数据继续 ReleaseBuffer，
// 撞 AUDCLNT_E_OUT_OF_ORDER。所以一个不落全部手查 HRESULT。
//
// vtable 顺序核对来源：mingw-w64 头文件 mmdeviceapi.h / audioclient.h / audiopolicy.h /
// endpointvolume.h / audioclientactivationparams.h，与 learn.microsoft.com 的
// "Methods" 章节逐条比对（文档页表格是**按字母排的**，不能照抄，必须按头文件顺序）。
// =====================================================================================

// ---------------------------------------------------------------- 常量

/// <summary>audioclient.h / audiosessiontypes.h 的常量与 HRESULT。</summary>
internal static class AudClnt
{
    public const int SHAREMODE_SHARED = 0;
    public const int SHAREMODE_EXCLUSIVE = 1;

    // audiosessiontypes.h — AUDCLNT_STREAMFLAGS_*
    public const uint STREAMFLAGS_CROSSPROCESS = 0x00010000;
    public const uint STREAMFLAGS_LOOPBACK = 0x00020000;
    public const uint STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    public const uint STREAMFLAGS_NOPERSIST = 0x00080000;
    public const uint STREAMFLAGS_RATEADJUST = 0x00100000;
    public const uint STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    public const uint STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;

    // _AUDCLNT_BUFFERFLAGS —— IAudioCaptureClient::GetBuffer 的 pdwFlags
    public const uint BUFFERFLAGS_DATA_DISCONTINUITY = 0x1;
    public const uint BUFFERFLAGS_SILENT = 0x2;
    public const uint BUFFERFLAGS_TIMESTAMP_ERROR = 0x4;

    // FACILITY_AUDCLNT = 0x889；AUDCLNT_ERR(n)=0x88890000|n，AUDCLNT_SUCCESS(n)=0x08890000|n
    public const int S_BUFFER_EMPTY = unchecked((int)0x08890001);
    public const int S_THREAD_ALREADY_REGISTERED = unchecked((int)0x08890002);
    public const int S_POSITION_STALLED = unchecked((int)0x08890003);

    public const int E_NOT_INITIALIZED = unchecked((int)0x88890001);
    public const int E_ALREADY_INITIALIZED = unchecked((int)0x88890002);
    public const int E_WRONG_ENDPOINT_TYPE = unchecked((int)0x88890003);
    public const int E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    public const int E_NOT_STOPPED = unchecked((int)0x88890005);
    public const int E_BUFFER_TOO_LARGE = unchecked((int)0x88890006);
    public const int E_OUT_OF_ORDER = unchecked((int)0x88890007);
    public const int E_UNSUPPORTED_FORMAT = unchecked((int)0x88890008);
    public const int E_INVALID_SIZE = unchecked((int)0x88890009);
    public const int E_DEVICE_IN_USE = unchecked((int)0x8889000A);
    public const int E_BUFFER_OPERATION_PENDING = unchecked((int)0x8889000B);
    public const int E_THREAD_NOT_REGISTERED = unchecked((int)0x8889000C);
    public const int E_EXCLUSIVE_MODE_NOT_ALLOWED = unchecked((int)0x8889000E);
    public const int E_ENDPOINT_CREATE_FAILED = unchecked((int)0x8889000F);
    public const int E_SERVICE_NOT_RUNNING = unchecked((int)0x88890010);
    public const int E_EVENTHANDLE_NOT_EXPECTED = unchecked((int)0x88890011);
    public const int E_EXCLUSIVE_MODE_ONLY = unchecked((int)0x88890012);
    public const int E_BUFDURATION_PERIOD_NOT_EQUAL = unchecked((int)0x88890013);
    public const int E_EVENTHANDLE_NOT_SET = unchecked((int)0x88890014);
    public const int E_INCORRECT_BUFFER_SIZE = unchecked((int)0x88890015);
    public const int E_BUFFER_SIZE_ERROR = unchecked((int)0x88890016);
    public const int E_CPUUSAGE_EXCEEDED = unchecked((int)0x88890017);
    public const int E_BUFFER_ERROR = unchecked((int)0x88890018);
    public const int E_BUFFER_SIZE_NOT_ALIGNED = unchecked((int)0x88890019);
    public const int E_INVALID_DEVICE_PERIOD = unchecked((int)0x88890020);
    public const int E_INVALID_STREAM_FLAG = unchecked((int)0x88890021);
    public const int E_RESOURCES_INVALIDATED = unchecked((int)0x88890026);
    public const int E_ENGINE_PERIODICITY_LOCKED = unchecked((int)0x88890028);
    public const int E_ENGINE_FORMAT_LOCKED = unchecked((int)0x88890029);
}

/// <summary>常用的通用 HRESULT。</summary>
internal static class HResult
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_NOTIMPL = unchecked((int)0x80004001);
    public const int E_NOINTERFACE = unchecked((int)0x80004002);
    public const int E_POINTER = unchecked((int)0x80004003);
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int E_INVALIDARG = unchecked((int)0x80070057);
    public const int E_OUTOFMEMORY = unchecked((int)0x8007000E);
    /// <summary>会话已经随进程退出而消失；枚举 session 时很常见，不是错误。</summary>
    public const int AUDCLNT_E_SESSION_DISCONNECTED = unchecked((int)0x88890025);
}

internal enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }

internal enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

/// <summary>mmdeviceapi.h 的 DEVICE_STATE_*。</summary>
internal static class DeviceStateFlags
{
    public const uint ACTIVE = 0x1;
    public const uint DISABLED = 0x2;
    public const uint NOTPRESENT = 0x4;
    public const uint UNPLUGGED = 0x8;
    public const uint MASK_ALL = 0xF;
}

/// <summary>audiosessiontypes.h — AudioSessionState。</summary>
internal enum AudioSessionState { Inactive = 0, Active = 1, Expired = 2 }

// ---------------------------------------------------------------- 结构体

/// <summary>
/// mmreg.h 的 WAVEFORMATEX。**必须 Pack=1**：头文件里包在 #include &lt;pshpack1.h&gt; 中，
/// 用默认对齐会变成 20 字节，传给 Initialize 后 nBlockAlign/wBitsPerSample 全部错位，
/// 症状是 AUDCLNT_E_UNSUPPORTED_FORMAT 或者更糟 —— 采到一堆噪声。
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WAVEFORMATEX
{
    public ushort wFormatTag;
    public ushort nChannels;
    public uint nSamplesPerSec;
    public uint nAvgBytesPerSec;
    public ushort nBlockAlign;      // = nChannels * wBitsPerSample / 8
    public ushort wBitsPerSample;   // 容器位数：24-bit packed 时是 24
    public ushort cbSize;           // sizeof == 18；EXTENSIBLE 时 cbSize = 22
}

/// <summary>ksmedia.h 的 WAVEFORMATEXTENSIBLE，40 字节（18 + 22）。</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WAVEFORMATEXTENSIBLE
{
    public WAVEFORMATEX Format;
    /// <summary>union { wValidBitsPerSample; wSamplesPerBlock; wReserved }</summary>
    public ushort wValidBitsPerSample;
    public uint dwChannelMask;      // SPEAKER_* 位掩码
    public Guid SubFormat;
}

internal static class WaveFormatTag
{
    public const ushort WAVE_FORMAT_PCM = 0x0001;
    public const ushort WAVE_FORMAT_IEEE_FLOAT = 0x0003;
    public const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    // ksmedia.h：DEFINE_WAVEFORMATEX_GUID(x) = {0000000x-0000-0010-8000-00AA00389B71}
    // 即 GUID 的前 4 字节就是 wFormatTag —— 判断 EXTENSIBLE 的真实类型读 SubFormat.Data1 即可。
    public static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00aa00389b71");
    public static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");

    // ksmedia.h SPEAKER_*，够拼常见声道掩码即可
    public const uint SPEAKER_FRONT_LEFT = 0x1;
    public const uint SPEAKER_FRONT_RIGHT = 0x2;
    public const uint SPEAKER_FRONT_CENTER = 0x4;
    public const uint SPEAKER_LOW_FREQUENCY = 0x8;
    public const uint SPEAKER_BACK_LEFT = 0x10;
    public const uint SPEAKER_BACK_RIGHT = 0x20;
    public const uint SPEAKER_STEREO = SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PROPERTYKEY
{
    public Guid fmtid;
    public uint pid;
}

/// <summary>
/// PROPVARIANT 的最小可用镜像。x64 = 24 字节，x86 = 16 字节，靠 IntPtr 自动伸缩：
/// <code>
///  +0  ushort vt          VT_LPWSTR=31  VT_BLOB=65
///  +2  ushort wReserved1
///  +4  ushort wReserved2
///  +6  ushort wReserved3
///  +8  union 起点         VT_LPWSTR: LPWSTR pwszVal
///                         VT_BLOB  : { ULONG cbSize; BYTE* pBlobData; } → cbSize 在 +8，指针在 +16
/// </code>
/// 所以 <see cref="Union0"/> 在 VT_BLOB 下低 32 位是 cbSize，<see cref="Union1"/> 是 pBlobData。
/// 进程 loopback 的激活参数正好也是 VT_BLOB，同一个结构两用。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PROPVARIANT
{
    public ushort vt;
    public ushort wReserved1;
    public ushort wReserved2;
    public ushort wReserved3;
    public nint Union0;   // VT_LPWSTR: pwszVal   /  VT_BLOB: (uint)cbSize
    public nint Union1;   // VT_BLOB : pBlobData（x64 下 +16；x86 下这个字段是 union 的第二半）

    public const ushort VT_EMPTY = 0;
    public const ushort VT_LPWSTR = 31;
    public const ushort VT_BLOB = 65;
}

/// <summary>audioclient.h 的 AudioClientProperties，cbSize 必须等于 sizeof(结构体)=16。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct AudioClientProperties
{
    public uint cbSize;
    public int bIsOffload;   // BOOL
    public int eCategory;    // AUDIO_STREAM_CATEGORY
    public int Options;      // AUDCLNT_STREAMOPTIONS
}

// ---------------------------------------------------------------- MMDevice

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
    [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice? ppEndpoint);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);
    [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);
    [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceCollection
{
    [PreserveSig] int GetCount(out uint pcDevices);
    [PreserveSig] int Item(uint nDevice, out IMMDevice? ppDevice);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams,
                               [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
    [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore? ppProperties);
    /// <summary>返回的 LPWSTR 由 CLR 的 out-string 编组器负责 CoTaskMemFree，调用点不要再放。</summary>
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? ppstrId);
    [PreserveSig] int GetState(out uint pdwState);
}

[ComImport, Guid("1BE09788-6894-4089-8586-9A2A6C265AC5"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMEndpoint
{
    [PreserveSig] int GetDataFlow(out EDataFlow pDataFlow);
}

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint cProps);
    [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
    /// <summary>pv 指向调用方分配的 PROPVARIANT，用完必须 PropVariantClear。</summary>
    [PreserveSig] int GetValue(ref PROPERTYKEY key, IntPtr pv);
    [PreserveSig] int SetValue(ref PROPERTYKEY key, IntPtr propvar);
    [PreserveSig] int Commit();
}

/// <summary>
/// IMMNotificationClient。**方法顺序就是 vtable 顺序，写反 = 随机崩溃**。
/// 特别注意 OnDefaultDeviceChanged 排第 4 而不是第 1 —— learn.microsoft.com 的方法表格
/// 是按字母序排的（OnDefaultDeviceChanged / OnDeviceAdded / OnDeviceRemoved /
/// OnDeviceStateChanged / OnPropertyValueChanged），照抄那个顺序会把
/// OnDefaultDeviceChanged 挂到 OnDeviceStateChanged 的槽位上。
/// 正确顺序取自 mmdeviceapi.h 的 DECLARE_INTERFACE_ 块。
/// </summary>
[ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMNotificationClient
{
    [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);
    [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
    [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
    [PreserveSig] int OnDefaultDeviceChanged(EDataFlow flow, ERole role,
                                             [MarshalAs(UnmanagedType.LPWStr)] string? pwstrDefaultDeviceId);
    [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PROPERTYKEY key);
}

// ---------------------------------------------------------------- AudioClient

[ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration,
                                 long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
    [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
    [PreserveSig] int GetStreamLatency(out long phnsLatency);
    [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
    /// <summary>返回 CoTaskMemAlloc 的 WAVEFORMATEX，**用完必须 CoTaskMemFree**。</summary>
    [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
    [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
}

/// <summary>IAudioClient3。前 12 个方法是 IAudioClient 的，第 13-15 是 IAudioClient2 的，末 3 个才是自己的。</summary>
[ComImport, Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient3
{
    // --- IAudioClient（槽位 3..14）---
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration,
                                 long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
    [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
    [PreserveSig] int GetStreamLatency(out long phnsLatency);
    [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
    [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
    [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
    // --- IAudioClient2（槽位 15..17）---
    [PreserveSig] int IsOffloadCapable(int category, out int pbOffloadCapable);
    [PreserveSig] int SetClientProperties(ref AudioClientProperties pProperties);
    [PreserveSig] int GetBufferSizeLimits(IntPtr pFormat, [MarshalAs(UnmanagedType.Bool)] bool bEventDriven,
                                          out long phnsMinBufferDuration, out long phnsMaxBufferDuration);
    // --- IAudioClient3（槽位 18..20）---
    [PreserveSig] int GetSharedModeEnginePeriod(IntPtr pFormat, out uint pDefaultPeriodInFrames,
                                                out uint pFundamentalPeriodInFrames,
                                                out uint pMinPeriodInFrames, out uint pMaxPeriodInFrames);
    [PreserveSig] int GetCurrentSharedModeEnginePeriod(out IntPtr ppFormat, out uint pCurrentPeriodInFrames);
    [PreserveSig] int InitializeSharedAudioStream(uint streamFlags, uint periodInFrames,
                                                  IntPtr pFormat, IntPtr audioSessionGuid);
}

[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    /// <summary>
    /// 与 ReleaseBuffer 必须**同线程严格交替**；连着两次 GetBuffer 会撞 AUDCLNT_E_OUT_OF_ORDER。
    /// 拿到的包要么整包读走，要么一帧不读（ReleaseBuffer(0)，下次原样再给）。
    /// pu64QPCPosition 单位是 100 ns（驱动已按 1e7*t/QPF 换算好），不是原始 QPC 计数。
    /// </summary>
    [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags,
                                out ulong pu64DevicePosition, out ulong pu64QPCPosition);
    [PreserveSig] int ReleaseBuffer(uint numFramesRead);
    [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
    /// <summary>dwFlags 可为 AUDCLNT_BUFFERFLAGS_SILENT(0x2)：不用真写数据，引擎自己当零。</summary>
    [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
}

[ComImport, Guid("CD63314F-3FBA-4A1B-812C-EF96358728E7"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClock
{
    /// <summary>共享模式下 = nAvgBytesPerSec，所以 GetPosition 的单位是**字节**不是帧。</summary>
    [PreserveSig] int GetFrequency(out ulong pu64Frequency);
    [PreserveSig] int GetPosition(out ulong pu64Position, out ulong pu64QPCPosition);
    [PreserveSig] int GetCharacteristics(out uint pdwCharacteristics);
}

// ---------------------------------------------------------------- AudioPolicy（会话枚举）

[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionManager2
{
    // --- IAudioSessionManager（槽位 3..4）---
    [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IAudioSessionControl? ppSessionControl);
    [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint crossProcessSession, out IntPtr ppAudioVolume);
    // --- IAudioSessionManager2（槽位 5..9）---
    [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? ppSessionEnum);
    [PreserveSig] int RegisterSessionNotification(IntPtr sessionNotification);
    [PreserveSig] int UnregisterSessionNotification(IntPtr sessionNotification);
    [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string? sessionID, IntPtr duckNotification);
    [PreserveSig] int UnregisterDuckNotification(IntPtr duckNotification);
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionEnumerator
{
    [PreserveSig] int GetCount(out int sessionCount);
    [PreserveSig] int GetSession(int sessionCount, out IAudioSessionControl? session);
}

[ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl
{
    [PreserveSig] int GetState(out AudioSessionState pRetVal);
    [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
    [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, IntPtr eventContext);
    [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
    [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, IntPtr eventContext);
    [PreserveSig] int GetGroupingParam(out Guid pRetVal);
    [PreserveSig] int SetGroupingParam(ref Guid overrideValue, IntPtr eventContext);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
}

/// <summary>IAudioSessionControl2：前 9 个方法是 IAudioSessionControl 的，后 5 个才是自己的。</summary>
[ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl2
{
    // --- IAudioSessionControl（槽位 3..11）---
    [PreserveSig] int GetState(out AudioSessionState pRetVal);
    [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
    [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, IntPtr eventContext);
    [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
    [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, IntPtr eventContext);
    [PreserveSig] int GetGroupingParam(out Guid pRetVal);
    [PreserveSig] int SetGroupingParam(ref Guid overrideValue, IntPtr eventContext);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
    // --- IAudioSessionControl2（槽位 12..16）---
    [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
    [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
    [PreserveSig] int GetProcessId(out uint pRetVal);
    /// <summary>系统声音会话返回 S_OK，普通会话返回 S_FALSE —— **不是布尔出参**，别写成 !=0 判断。</summary>
    [PreserveSig] int IsSystemSoundsSession();
    [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
}

[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioMeterInformation
{
    [PreserveSig] int GetPeakValue(out float pfPeak);
    [PreserveSig] int GetMeteringChannelCount(out uint pnChannelCount);
    [PreserveSig] int GetChannelsPeakValues(uint u32ChannelCount, IntPtr afPeakValues);
    [PreserveSig] int QueryHardwareSupport(out uint pdwHardwareSupportMask);
}

/// <summary>endpointvolume.h。端点的主音量（Windows 音量滑块）。vtable 顺序不能动。</summary>
[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioEndpointVolume
{
    [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
    [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
    [PreserveSig] int GetChannelCount(out uint pnChannelCount);
    [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
    [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
    [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
    [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
    [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
    [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
    [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
    [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
    [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
    [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    [PreserveSig] int GetVolumeStepInfo(out uint pnStep, out uint pnStepCount);
    [PreserveSig] int VolumeStepUp(ref Guid pguidEventContext);
    [PreserveSig] int VolumeStepDown(ref Guid pguidEventContext);
    [PreserveSig] int QueryHardwareSupport(out uint pdwHardwareSupportMask);
    [PreserveSig] int GetVolumeRange(out float pflVolumeMindB, out float pflVolumeMaxdB, out float pflVolumeIncrementdB);
}

// ---------------------------------------------------------------- 进程级 loopback

internal enum AUDIOCLIENT_ACTIVATION_TYPE { DEFAULT = 0, PROCESS_LOOPBACK = 1 }

internal enum PROCESS_LOOPBACK_MODE { INCLUDE_TARGET_PROCESS_TREE = 0, EXCLUDE_TARGET_PROCESS_TREE = 1 }

[StructLayout(LayoutKind.Sequential)]
internal struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
{
    public uint TargetProcessId;
    public PROCESS_LOOPBACK_MODE ProcessLoopbackMode;
}

/// <summary>audioclientactivationparams.h，sizeof == 12（4 字节 type + 8 字节 union）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct AUDIOCLIENT_ACTIVATION_PARAMS
{
    public AUDIOCLIENT_ACTIVATION_TYPE ActivationType;
    public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
}

[ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceAsyncOperation
{
    [PreserveSig] int GetActivateResult(out int activateResult,
                                        [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
}

[ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceCompletionHandler
{
    [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
}

// ---------------------------------------------------------------- P/Invoke

internal static class Native
{
    public const uint CLSCTX_INPROC_SERVER = 0x1;
    public const uint CLSCTX_ALL = 0x17;
    public const uint STGM_READ = 0x0;

    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IID_IMMEndpoint = new("1BE09788-6894-4089-8586-9A2A6C265AC5");
    public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IID_IAudioClient3 = new("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42");
    public static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    public static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    public static readonly Guid IID_IAudioClock = new("CD63314F-3FBA-4A1B-812C-EF96358728E7");
    public static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    public static readonly Guid IID_IAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    public static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    /// <summary>
    /// VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK。C 头文件里是 L"VAD\\Process_Loopback"，
    /// 那是 C 的转义 —— 实际字符串只有一个反斜杠，C# 里必须写 @"VAD\Process_Loopback"。
    /// 写成 "VAD\\\\Process_Loopback" 会得到 E_INVALIDARG。
    /// </summary>
    public const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = @"VAD\Process_Loopback";

    /// <summary>进程级 loopback 的最低系统版本：Windows 11 / Server 2022 = build 20348。</summary>
    public const int ProcessLoopbackMinBuild = 20348;

    // functiondiscoverykeys_devpkey.h
    public static PROPERTYKEY PKEY_Device_FriendlyName =
        new() { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
    public static PROPERTYKEY PKEY_DeviceInterface_FriendlyName =
        new() { fmtid = new Guid("026e516e-b814-414b-83cd-856d6fef4822"), pid = 2 };
    // mmdeviceapi.h
    public static PROPERTYKEY PKEY_AudioEngine_DeviceFormat =
        new() { fmtid = new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c"), pid = 0 };

    [DllImport("ole32.dll")]
    public static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext,
                                              ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    [DllImport("ole32.dll")]
    public static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("ole32.dll")]
    public static extern int PropVariantClear(IntPtr pvar);

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid, IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation? activationOperation);

    // ---- MMCSS（avrt.dll）：per-thread，必须在要提优先级的那个线程自己上面调 ----
    public const int AVRT_PRIORITY_VERYLOW = -2;
    public const int AVRT_PRIORITY_LOW = -1;
    public const int AVRT_PRIORITY_NORMAL = 0;
    public const int AVRT_PRIORITY_HIGH = 1;
    public const int AVRT_PRIORITY_CRITICAL = 2;

    /// <summary>失败返回 <see cref="IntPtr.Zero"/>（**不是** INVALID_HANDLE_VALUE），taskIndex 首次必须传 0。</summary>
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    public static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AvSetMmThreadPriority(IntPtr avrtHandle, int priority);

    /// <summary>
    /// 解析 "@file.dll,-123" 形式的间接字符串资源。
    /// 系统声音会话的 DisplayName 就是这种（"@%SystemRoot%\System32\AudioSrv.Dll,-202"），
    /// 不解析直接显示给用户就是一串路径。
    /// </summary>
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int SHLoadIndirectString(string pszSource, char[] pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryPerformanceCounter(out long lpPerformanceCount);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryPerformanceFrequency(out long lpFrequency);
}

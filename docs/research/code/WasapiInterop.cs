// WASAPI loopback interop — verified against mingw-w64 / win32metadata headers.
using System;
using System.Runtime.InteropServices;

namespace HomePodCast.Audio.Interop;

// ---------- constants ----------
public static class AudClnt
{
    public const int SHAREMODE_SHARED = 0;
    public const int SHAREMODE_EXCLUSIVE = 1;

    // audiosessiontypes.h
    public const uint STREAMFLAGS_CROSSPROCESS        = 0x00010000;
    public const uint STREAMFLAGS_LOOPBACK            = 0x00020000;
    public const uint STREAMFLAGS_EVENTCALLBACK       = 0x00040000;
    public const uint STREAMFLAGS_NOPERSIST           = 0x00080000;
    public const uint STREAMFLAGS_RATEADJUST          = 0x00100000;
    public const uint STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    public const uint STREAMFLAGS_AUTOCONVERTPCM      = 0x80000000;

    // _AUDCLNT_BUFFERFLAGS
    public const uint BUFFERFLAGS_DATA_DISCONTINUITY = 0x1;
    public const uint BUFFERFLAGS_SILENT             = 0x2;
    public const uint BUFFERFLAGS_TIMESTAMP_ERROR    = 0x4;

    // FACILITY_AUDCLNT = 2185 (0x889); AUDCLNT_ERR(n) = 0x88890000|n, AUDCLNT_SUCCESS(n) = 0x08890000|n
    public const int S_BUFFER_EMPTY               = unchecked((int)0x08890001);
    public const int S_POSITION_STALLED           = unchecked((int)0x08890003);
    public const int E_NOT_INITIALIZED            = unchecked((int)0x88890001);
    public const int E_ALREADY_INITIALIZED        = unchecked((int)0x88890002);
    public const int E_WRONG_ENDPOINT_TYPE        = unchecked((int)0x88890003);
    public const int E_DEVICE_INVALIDATED         = unchecked((int)0x88890004);
    public const int E_OUT_OF_ORDER               = unchecked((int)0x88890007);
    public const int E_UNSUPPORTED_FORMAT         = unchecked((int)0x88890008);
    public const int E_DEVICE_IN_USE              = unchecked((int)0x8889000A);
    public const int E_BUFFER_OPERATION_PENDING   = unchecked((int)0x8889000B);
    public const int E_SERVICE_NOT_RUNNING        = unchecked((int)0x88890010);
    public const int E_BUFFER_ERROR               = unchecked((int)0x88890018);
    public const int E_INVALID_DEVICE_PERIOD      = unchecked((int)0x88890020);
    public const int E_RESOURCES_INVALIDATED      = unchecked((int)0x88890026);
    public const int E_ENGINE_PERIODICITY_LOCKED  = unchecked((int)0x88890028);
    public const int E_ENGINE_FORMAT_LOCKED       = unchecked((int)0x88890029);
}

public enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
public enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

public static class DeviceState
{
    public const uint ACTIVE = 0x1, DISABLED = 0x2, NOTPRESENT = 0x4, UNPLUGGED = 0x8, MASK_ALL = 0xF;
}

// ---------- structs ----------
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct WAVEFORMATEX
{
    public ushort wFormatTag;
    public ushort nChannels;
    public uint   nSamplesPerSec;
    public uint   nAvgBytesPerSec;
    public ushort nBlockAlign;
    public ushort wBitsPerSample;
    public ushort cbSize;          // sizeof == 18
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct WAVEFORMATEXTENSIBLE
{
    public WAVEFORMATEX Format;
    public ushort wValidBitsPerSample; // union { wValidBitsPerSample; wSamplesPerBlock; wReserved }
    public uint   dwChannelMask;
    public Guid   SubFormat;           // sizeof == 40
}

public static class WaveFormatTag
{
    public const ushort WAVE_FORMAT_PCM        = 0x0001;
    public const ushort WAVE_FORMAT_IEEE_FLOAT = 0x0003;
    public const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;
    // ksmedia.h — 00000001/00000003-0000-0010-8000-00aa00389b71
    public static readonly Guid KSDATAFORMAT_SUBTYPE_PCM        = new("00000001-0000-0010-8000-00aa00389b71");
    public static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");
}

// ---------- COM interfaces ----------
// All methods use PreserveSig so AUDCLNT_S_BUFFER_EMPTY / AUDCLNT_S_POSITION_STALLED
// (success HRESULTs) can be distinguished from S_OK.

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
    [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
    [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);
    [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDeviceCollection
{
    [PreserveSig] int GetCount(out uint pcDevices);
    [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams,
                               [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    [PreserveSig] int GetState(out uint pdwState);
}

[ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint cProps);
    [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
    [PreserveSig] int GetValue(ref PROPERTYKEY key, IntPtr pv);   // PROPVARIANT (24 bytes on x64)
    [PreserveSig] int SetValue(ref PROPERTYKEY key, IntPtr propvar);
    [PreserveSig] int Commit();
}

[StructLayout(LayoutKind.Sequential)]
public struct PROPERTYKEY { public Guid fmtid; public uint pid; }

[ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMNotificationClient
{
    [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);
    [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
    [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
    [PreserveSig] int OnDefaultDeviceChanged(EDataFlow flow, ERole role,
                                             [MarshalAs(UnmanagedType.LPWStr)] string pwstrDefaultDeviceId);
    [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PROPERTYKEY key);
}

[ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration,
                                 long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
    [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
    [PreserveSig] int GetStreamLatency(out long phnsLatency);
    [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
    [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);          // CoTaskMemFree the result
    [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
}

[ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioClient2 : IAudioClient
{
    // IAudioClient (must be re-declared: C# COM inheritance is vtable order)
    [PreserveSig] new int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration,
                                     long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
    [PreserveSig] new int GetBufferSize(out uint pNumBufferFrames);
    [PreserveSig] new int GetStreamLatency(out long phnsLatency);
    [PreserveSig] new int GetCurrentPadding(out uint pNumPaddingFrames);
    [PreserveSig] new int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
    [PreserveSig] new int GetMixFormat(out IntPtr ppDeviceFormat);
    [PreserveSig] new int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
    [PreserveSig] new int Start();
    [PreserveSig] new int Stop();
    [PreserveSig] new int Reset();
    [PreserveSig] new int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] new int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    // IAudioClient2
    [PreserveSig] int IsOffloadCapable(int category, out int pbOffloadCapable);
    [PreserveSig] int SetClientProperties(ref AudioClientProperties pProperties);
    [PreserveSig] int GetBufferSizeLimits(IntPtr pFormat, [MarshalAs(UnmanagedType.Bool)] bool bEventDriven,
                                          out long phnsMinBufferDuration, out long phnsMaxBufferDuration);
}

[ComImport, Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioClient3 : IAudioClient2
{
    // IAudioClient
    [PreserveSig] new int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration,
                                     long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
    [PreserveSig] new int GetBufferSize(out uint pNumBufferFrames);
    [PreserveSig] new int GetStreamLatency(out long phnsLatency);
    [PreserveSig] new int GetCurrentPadding(out uint pNumPaddingFrames);
    [PreserveSig] new int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
    [PreserveSig] new int GetMixFormat(out IntPtr ppDeviceFormat);
    [PreserveSig] new int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
    [PreserveSig] new int Start();
    [PreserveSig] new int Stop();
    [PreserveSig] new int Reset();
    [PreserveSig] new int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] new int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    // IAudioClient2
    [PreserveSig] new int IsOffloadCapable(int category, out int pbOffloadCapable);
    [PreserveSig] new int SetClientProperties(ref AudioClientProperties pProperties);
    [PreserveSig] new int GetBufferSizeLimits(IntPtr pFormat, [MarshalAs(UnmanagedType.Bool)] bool bEventDriven,
                                              out long phnsMinBufferDuration, out long phnsMaxBufferDuration);
    // IAudioClient3
    [PreserveSig] int GetSharedModeEnginePeriod(IntPtr pFormat, out uint pDefaultPeriodInFrames,
                                                out uint pFundamentalPeriodInFrames,
                                                out uint pMinPeriodInFrames, out uint pMaxPeriodInFrames);
    [PreserveSig] int GetCurrentSharedModeEnginePeriod(out IntPtr ppFormat, out uint pCurrentPeriodInFrames);
    [PreserveSig] int InitializeSharedAudioStream(uint streamFlags, uint periodInFrames,
                                                  IntPtr pFormat, IntPtr audioSessionGuid);
}

[StructLayout(LayoutKind.Sequential)]
public struct AudioClientProperties
{
    public uint cbSize;                 // must be sizeof(AudioClientProperties) == 16
    public int  bIsOffload;             // BOOL
    public int  eCategory;              // AUDIO_STREAM_CATEGORY
    public int  Options;                // AUDCLNT_STREAMOPTIONS
}

[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags,
                                out ulong pu64DevicePosition, out ulong pu64QPCPosition);
    [PreserveSig] int ReleaseBuffer(uint numFramesRead);
    [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
    [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint dwFlags);  // 0x2 = AUDCLNT_BUFFERFLAGS_SILENT
}

[ComImport, Guid("CD63314F-3FBA-4A1B-812C-EF96358728E7"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioClock
{
    [PreserveSig] int GetFrequency(out ulong pu64Frequency);
    [PreserveSig] int GetPosition(out ulong pu64Position, out ulong pu64QPCPosition);
    [PreserveSig] int GetCharacteristics(out uint pdwCharacteristics);
}

// ---------- process loopback (Win10 build 20348+) ----------
public enum AUDIOCLIENT_ACTIVATION_TYPE { DEFAULT = 0, PROCESS_LOOPBACK = 1 }
public enum PROCESS_LOOPBACK_MODE { INCLUDE_TARGET_PROCESS_TREE = 0, EXCLUDE_TARGET_PROCESS_TREE = 1 }

[StructLayout(LayoutKind.Sequential)]
public struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
{
    public uint TargetProcessId;
    public PROCESS_LOOPBACK_MODE ProcessLoopbackMode;
}

[StructLayout(LayoutKind.Sequential)]
public struct AUDIOCLIENT_ACTIVATION_PARAMS
{
    public AUDIOCLIENT_ACTIVATION_TYPE ActivationType;
    public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams; // sizeof == 12
}

[ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivateAudioInterfaceAsyncOperation
{
    [PreserveSig] int GetActivateResult(out int activateResult,
                                        [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
}

[ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivateAudioInterfaceCompletionHandler
{
    [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
}

// PROPVARIANT header for VT_BLOB (x64: vt/wRes1/2/3 = 8 bytes, then blob {ULONG cbSize; BYTE* pBlobData})
[StructLayout(LayoutKind.Sequential)]
public struct PROPVARIANT_BLOB
{
    public ushort vt;            // VT_BLOB = 65 (0x41)
    public ushort wReserved1, wReserved2, wReserved3;
    public uint   cbSize;
    public uint   _pad;          // x64 alignment before the pointer
    public IntPtr pBlobData;
}

// ---------- P/Invoke ----------
public static class Native
{
    public const uint CLSCTX_ALL = 0x17; // INPROC_SERVER|INPROC_HANDLER|LOCAL_SERVER|REMOTE_SERVER
    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IID_IAudioClient  = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IID_IAudioClient3 = new("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42");
    public static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    public static readonly Guid IID_IAudioRenderClient  = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    public static readonly Guid IID_IAudioClock         = new("CD63314F-3FBA-4A1B-812C-EF96358728E7");
    public static readonly Guid IID_IUnknown            = new("00000000-0000-0000-C000-000000000046");

    public const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = @"VAD\Process_Loopback";

    // PKEY_Device_FriendlyName = {a45c254e-df1c-4efd-8020-67d146a850e0}, 14
    public static PROPERTYKEY PKEY_Device_FriendlyName =
        new() { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
    // PKEY_AudioEngine_DeviceFormat = {f19f064d-082c-4e27-bc73-6882a1bb8e4c}, 0
    public static PROPERTYKEY PKEY_AudioEngine_DeviceFormat =
        new() { fmtid = new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c"), pid = 0 };

    [DllImport("ole32.dll")]
    public static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext,
                                              ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    [DllImport("ole32.dll")]
    public static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid, IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    public static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);
    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);
    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AvSetMmThreadPriority(IntPtr avrtHandle, int priority); // AVRT_PRIORITY_CRITICAL = 2

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryPerformanceCounter(out long lpPerformanceCount);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryPerformanceFrequency(out long lpFrequency);
}

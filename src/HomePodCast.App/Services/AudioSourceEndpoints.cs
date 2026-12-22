using System.Runtime.InteropServices;

namespace HomePodCast.App.Services;

/// <summary>一个**采集**端点（「立体声混音」「麦克风」这类）。</summary>
/// <param name="Id">MMDevice 端点 ID。</param>
/// <param name="Name">PKEY_Device_FriendlyName。</param>
internal readonly record struct CaptureEndpointEntry(string Id, string Name);

/// <summary>
/// 采集端点（<c>eCapture</c>）枚举。
///
/// 【为什么这块 COM 要在 App 层重写一遍】<c>HomePodCast.Audio</c> 的
/// <c>AudioEndpointList</c> 只枚举 <c>eRender</c>（源码里 <c>EnumAudioEndpoints</c> 写死了
/// <c>EDataFlow.eRender</c>），而 ui-spec 2.2 要求「指定设备」下拉里同时出现
/// 「立体声混音」这类采集端点。Audio 工程的整套 COM 声明都是 <c>internal</c> 且只对
/// <c>capture-probe</c> 开了 InternalsVisibleTo，App 拿不到，所以这里放一份**只读、最小**的镜像：
/// 只有枚举 + 读一个字符串属性，不 Activate 任何 IAudioClient。
/// 集成方若把 <c>eCapture</c> 支持并进 <c>AudioEndpointList</c>，本文件应当整个删掉。
///
/// 【vtable 顺序 = 声明顺序】下面每个 <c>[ComImport]</c> 接口的方法顺序都必须与 mmdeviceapi.h 的
/// <c>DECLARE_INTERFACE_</c> 块一致。写反不会报错，只会在运行时调到隔壁槽位 —— 随机崩溃或者
/// 拿到一堆垃圾数据。顺序是从 <c>src/HomePodCast.Audio/Capture/WasapiInterop.cs</c> 一比一抄的。
/// </summary>
internal static class AudioSourceEndpoints
{
    /// <summary>
    /// 列出所有 ACTIVE 的采集端点。任何一步失败都返回已经收集到的部分，绝不抛 ——
    /// 音频服务没起来、设备正被拔出，这些在枚举里都是常态，不该让整个音源面板挂掉。
    /// </summary>
    public static List<CaptureEndpointEntry> GetActiveCaptureEndpoints()
    {
        var result = new List<CaptureEndpointEntry>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            Guid clsid = CLSID_MMDeviceEnumerator;
            Guid iid = IID_IMMDeviceEnumerator;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_ALL, ref iid, out object? o) < 0 || o is null)
                return result;
            enumerator = (IMMDeviceEnumerator)o;

            if (enumerator.EnumAudioEndpoints(EDataFlow.eCapture, DEVICE_STATE_ACTIVE, out collection) < 0
                || collection is null) return result;
            if (collection.GetCount(out uint count) < 0) return result;

            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    if (collection.Item(i, out device) < 0 || device is null) continue;
                    if (device.GetId(out string? id) < 0 || id is null) continue;
                    result.Add(new CaptureEndpointEntry(id, ReadFriendlyName(device) ?? id));
                }
                catch (COMException) { /* 这一个端点正在消失，跳过 */ }
                finally { Release(ref device); }
            }
        }
        catch (COMException) { }
        catch (InvalidCastException) { }
        finally
        {
            Release(ref collection);
            Release(ref enumerator);
        }
        return result;
    }

    private static string? ReadFriendlyName(IMMDevice device)
    {
        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(STGM_READ, out store) < 0 || store is null) return null;
            return TryGetStringProperty(store, PKEY_Device_FriendlyName);
        }
        finally { Release(ref store); }
    }

    /// <summary>
    /// 读一个 VT_LPWSTR 属性。
    ///
    /// 【两个必须做对、做错了只会慢性漏内存的地方】
    /// ① PROPVARIANT 在 x64 下是 24 字节、x86 下 16 字节（<c>vt</c> + 3 个保留 ushort = 8 字节头，
    ///    之后是两个指针大小的联合体），按 16 字节分配会让 <c>GetValue</c> 写出界。
    /// ② 用完必须 <c>PropVariantClear</c>：字符串是 CoTaskMem 分配的，只 FreeCoTaskMem 那块
    ///    PROPVARIANT 本身等于把字符串漏掉，一次几十字节，枚举频繁时是可见的增长。
    /// </summary>
    private static string? TryGetStringProperty(IPropertyStore store, PROPERTYKEY key)
    {
        int size = IntPtr.Size == 8 ? 24 : 16;
        IntPtr pv = Marshal.AllocCoTaskMem(size);
        try
        {
            for (int i = 0; i < size; i += IntPtr.Size) Marshal.WriteIntPtr(pv, i, IntPtr.Zero);
            if (store.GetValue(ref key, pv) < 0) return null;
            ushort vt = (ushort)Marshal.ReadInt16(pv, 0);
            if (vt != VT_LPWSTR) return null;
            IntPtr psz = Marshal.ReadIntPtr(pv, 8);
            return psz == IntPtr.Zero ? null : Marshal.PtrToStringUni(psz);
        }
        catch (COMException) { return null; }
        finally
        {
            PropVariantClear(pv);
            Marshal.FreeCoTaskMem(pv);
        }
    }

    /// <summary>
    /// 显式放 RCW。不放的话端点会一直挂着「被占用」，长跑之后设备切换开始失败 ——
    /// 等 GC 不行，终结器时机不可控。（与 Audio 层 ComUtil.Release 同一口径。）
    /// </summary>
    private static void Release<T>(ref T? obj) where T : class
    {
        if (obj is null) return;
        object o = obj;
        obj = null;
        if (Marshal.IsComObject(o))
        {
            try { Marshal.ReleaseComObject(o); }
            catch (ArgumentException) { }
        }
    }

    // ------------------------------------------------------------- P/Invoke 与常量

    private const uint CLSCTX_ALL = 0x17;
    private const uint STGM_READ = 0x0;
    private const uint DEVICE_STATE_ACTIVE = 0x1;
    private const ushort VT_LPWSTR = 31;

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");

    // functiondiscoverykeys_devpkey.h
    private static PROPERTYKEY PKEY_Device_FriendlyName =
        new() { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext,
                                               ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(IntPtr pvar);

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection? ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice? ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams,
                                   [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore? ppProperties);
        /// <summary>返回的 LPWSTR 由 CLR 的 out-string 编组器 CoTaskMemFree，调用点不要再放。</summary>
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, IntPtr pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, IntPtr propvar);
        [PreserveSig] int Commit();
    }
}

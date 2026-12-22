using System.Diagnostics;
using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>会话状态，对应 audiosessiontypes.h 的 AudioSessionState。</summary>
public enum AudioSessionStatus
{
    /// <summary>会话存在但当前没在推流（app 暂停了）。</summary>
    Inactive = 0,
    /// <summary>正在推流。</summary>
    Active = 1,
    /// <summary>进程已退出，会话是残骸。</summary>
    Expired = 2
}

/// <summary>一个音频会话（≈ 一个正在出声的进程），给 UI 的"指定应用"下拉用。</summary>
public sealed record AudioSessionInfo
{
    /// <summary>进程 ID。系统声音会话是 0。</summary>
    public required uint ProcessId { get; init; }

    /// <summary>进程名（不含 .exe）。进程已退出或无权限时是 null。</summary>
    public string? ProcessName { get; init; }

    /// <summary>进程主模块路径。跨权限级别时常常拿不到（普通用户看不到提权进程），null 很正常。</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>
    /// 显示名。多数 app 不设这个（返回空串），所以这里已经回落成
    /// 进程名 →"系统声音"→"PID xxx"，UI 可以直接拿去显示。
    /// </summary>
    public required string DisplayName { get; init; }

    /// <summary>
    /// 会话图标路径，形如 <c>C:\path\app.exe,-101</c>（文件,资源 ID）。
    /// 多数 app 不设，为 null 时 UI 应回落到从 <see cref="ExecutablePath"/> 提取图标。
    /// </summary>
    public string? IconPath { get; init; }

    public AudioSessionStatus State { get; init; }

    /// <summary>Windows 认为这是系统声音会话（提示音等）。</summary>
    public bool IsSystemSounds { get; init; }

    /// <summary>
    /// 当前峰值电平（0..1，来自 IAudioMeterInformation）。
    /// **这是"是否正在出声"的唯一可靠判据** —— <see cref="State"/> = Active 只说明会话开着，
    /// 播放器暂停时它照样是 Active。UI 想显示跳动的电平条就周期性重新枚举。
    /// </summary>
    public float PeakLevel { get; init; }

    /// <summary>峰值超过阈值 = 此刻真的在出声。</summary>
    public bool IsMakingSound => State == AudioSessionStatus.Active && PeakLevel > 0.0001f;

    public override string ToString() =>
        Msg.T($"[{ProcessId}] {DisplayName} — {State}{(IsMakingSound ? $" 出声中 peak={PeakLevel:F3}" : "")}", $"[{ProcessId}] {DisplayName} — {State}{(IsMakingSound ? $" audible peak={PeakLevel:F3}" : "")}");
}

/// <summary>
/// 枚举当前有音频会话的进程（<c>IAudioSessionManager2::GetSessionEnumerator</c>）。
///
/// 【口径】会话是**挂在端点上**的，所以这里枚举的是"某个渲染端点上的会话"，默认取默认播放设备。
/// 一个 app 把声音单独指到别的声卡时，它不会出现在默认设备的列表里 —— 需要的话
/// 对每个端点各调一次并合并。
///
/// 【与进程 loopback 的关系】这个列表只是给 UI 选进程用；真正抓声音要把选中的
/// <see cref="AudioSessionInfo.ProcessId"/> 交给 <see cref="ProcessLoopbackCapture"/>。
/// 两者没有任何 COM 层面的关联。
/// </summary>
public static class AudioSessionList
{
    /// <summary>
    /// 列出默认播放设备上的所有音频会话。
    /// </summary>
    /// <param name="includeExpired">
    /// 是否包含已过期的会话（进程退出后残留的空壳）。默认剔除 —— 给用户看一堆已经关掉的 app
    /// 只会让人困惑。
    /// </param>
    /// <param name="deviceId">端点 ID，null = 默认播放设备。</param>
    public static IReadOnlyList<AudioSessionInfo> GetSessions(bool includeExpired = false, string? deviceId = null)
    {
        var result = new List<AudioSessionInfo>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioSessionManager2? manager = null;
        IAudioSessionEnumerator? sessions = null;
        try
        {
            enumerator = ComUtil.CreateDeviceEnumerator();
            int hr = deviceId is null
                ? enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device)
                : enumerator.GetDevice(deviceId, out device);
            if (hr < 0 || device is null) return result;

            manager = ComUtil.Activate<IAudioSessionManager2>(device, Native.IID_IAudioSessionManager2,
                                                              "Activate(IAudioSessionManager2)");
            ComUtil.ThrowIfFailed(manager.GetSessionEnumerator(out sessions), "GetSessionEnumerator");
            if (sessions is null) return result;
            ComUtil.ThrowIfFailed(sessions.GetCount(out int count), "IAudioSessionEnumerator::GetCount");

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? control = null;
                try
                {
                    // 枚举期间 app 可能刚好退出，单个会话失败不该毁掉整张表。
                    if (sessions.GetSession(i, out control) < 0 || control is null) continue;
                    AudioSessionInfo? info = Describe(control);
                    if (info is null) continue;
                    if (!includeExpired && info.State == AudioSessionStatus.Expired) continue;
                    result.Add(info);
                }
                catch (WasapiException)
                {
                    // AUDCLNT_E_SESSION_DISCONNECTED 之类，跳过这一条
                }
                finally
                {
                    ComUtil.Release(ref control);
                }
            }
        }
        finally
        {
            ComUtil.Release(ref sessions);
            ComUtil.Release(ref manager);
            ComUtil.Release(ref device);
            ComUtil.Release(ref enumerator);
        }
        return result;
    }

    private static AudioSessionInfo? Describe(IAudioSessionControl control)
    {
        if (control is not IAudioSessionControl2 control2) return null;

        if (control2.GetProcessId(out uint pid) < 0) pid = 0;
        control2.GetState(out AudioSessionState state);

        // IsSystemSoundsSession 用 **HRESULT 本身**表态：S_OK = 是，S_FALSE = 否。
        // 写成 `!= 0` 判断会把"不是"当成"是"（S_FALSE == 1）。
        bool isSystem = control2.IsSystemSoundsSession() == HResult.S_OK;

        string? displayName = control2.GetDisplayName(out string? dn) == HResult.S_OK
                            ? ResolveIndirectString(NullIfEmpty(dn)) : null;
        string? iconPath = control2.GetIconPath(out string? ip) == HResult.S_OK ? NullIfEmpty(ip) : null;

        string? processName = null;
        string? exePath = null;
        if (pid != 0)
        {
            try
            {
                using Process p = Process.GetProcessById((int)pid);
                processName = p.ProcessName;
                // MainModule 对提权进程会抛 Win32Exception —— 这在普通用户下太常见了，
                // 单独 try 一层，别因为拿不到路径就丢掉整个会话。
                try { exePath = p.MainModule?.FileName; } catch { }
            }
            catch (ArgumentException) { /* 进程已经退出 */ }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        float peak = 0f;
        if (control is IAudioMeterInformation meter && meter.GetPeakValue(out float p2) == HResult.S_OK)
            peak = p2;

        return new AudioSessionInfo
        {
            ProcessId = pid,
            ProcessName = processName,
            ExecutablePath = exePath,
            DisplayName = displayName
                       ?? processName
                       ?? (isSystem ? Msg.T("系统声音", "System Sounds") : $"PID {pid}"),
            IconPath = iconPath,
            State = (AudioSessionStatus)state,
            IsSystemSounds = isSystem,
            PeakLevel = peak
        };
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>
    /// 把 "@%SystemRoot%\System32\AudioSrv.Dll,-202" 这种间接字符串资源解析成真正的显示名。
    /// 系统声音会话用的就是这个形式；不解析的话 UI 上会出现一串 DLL 路径。
    /// 解析失败返回 null（让调用点回落到进程名），不返回原串 —— 原串对用户毫无意义。
    /// </summary>
    private static string? ResolveIndirectString(string? s)
    {
        if (s is null || s.Length == 0 || s[0] != '@') return s;
        try
        {
            char[] buf = new char[512];
            if (Native.SHLoadIndirectString(s, buf, buf.Length, IntPtr.Zero) != HResult.S_OK) return null;
            int len = Array.IndexOf(buf, '\0');
            string result = new(buf, 0, len < 0 ? buf.Length : len);
            return NullIfEmpty(result);
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    }
}

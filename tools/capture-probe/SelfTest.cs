using System.Reflection;
using System.Runtime.InteropServices;
using HomePodCast.Audio.Capture;
using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Tools.CaptureProbe;

/// <summary>
/// 不需要声卡就能跑的断言集合 —— 结构体布局、GUID、vtable 槽位数、格式往返、参数校验。
///
/// 【为什么这些检查值得单独写】COM interop 的错法几乎全是"编译通过、运行时随机崩溃"：
/// 结构体少了 Pack=1 就多两个字节、接口漏声明一个父接口方法就整体错位一格。
/// 这类错误在功能测试里表现为"偶尔崩在某个不相干的地方"，靠人眼 review 极难发现，
/// 但用反射一查方法数就当场现形。
///
/// 【为什么不是 xunit】仓库里唯一的测试工程 tests/HomePodCast.Core.Tests 是 net10.0，
/// 引用不了 net10.0-windows 的 HomePodCast.Audio。要真正的单测需要新增一个
/// net10.0-windows 测试工程并登记进 slnx —— 那是共享文件，得由集成方来做。
/// 在那之前这里就是这块代码的自动化验证：<c>--selftest</c>。
/// </summary>
internal static class SelfTest
{
    private static int _passed;
    private static int _failed;

    public static int Run()
    {
        _passed = _failed = 0;

        Section("结构体布局（写错不会报错，只会拿到错位的字段）");
        Check("sizeof(WAVEFORMATEX) == 18", Marshal.SizeOf<WAVEFORMATEX>() == 18,
              $"实际 {Marshal.SizeOf<WAVEFORMATEX>()}；不是 18 就说明漏了 Pack=1");
        Check("sizeof(WAVEFORMATEXTENSIBLE) == 40", Marshal.SizeOf<WAVEFORMATEXTENSIBLE>() == 40,
              $"实际 {Marshal.SizeOf<WAVEFORMATEXTENSIBLE>()}");
        Check("sizeof(AUDIOCLIENT_ACTIVATION_PARAMS) == 12",
              Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>() == 12,
              $"实际 {Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>()}");
        Check("sizeof(AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS) == 8",
              Marshal.SizeOf<AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS>() == 8,
              $"实际 {Marshal.SizeOf<AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS>()}");
        Check("sizeof(AudioClientProperties) == 16", Marshal.SizeOf<AudioClientProperties>() == 16,
              $"实际 {Marshal.SizeOf<AudioClientProperties>()}");
        int pvSize = Marshal.SizeOf<PROPVARIANT>();
        Check($"sizeof(PROPVARIANT) == {(IntPtr.Size == 8 ? 24 : 16)}",
              pvSize == (IntPtr.Size == 8 ? 24 : 16), $"实际 {pvSize}");
        Check("PROPVARIANT.Union1 偏移 == 16 (x64)",
              IntPtr.Size != 8 || Marshal.OffsetOf<PROPVARIANT>(nameof(PROPVARIANT.Union1)) == 16,
              $"实际 {Marshal.OffsetOf<PROPVARIANT>(nameof(PROPVARIANT.Union1))}；" +
              "VT_BLOB 的 pBlobData 写到 +12 会拿到垃圾指针");
        Check("PROPERTYKEY 偏移 pid == 16", Marshal.OffsetOf<PROPERTYKEY>(nameof(PROPERTYKEY.pid)) == 16,
              $"实际 {Marshal.OffsetOf<PROPERTYKEY>(nameof(PROPERTYKEY.pid))}");

        Section("接口 GUID（抄错一位 = QueryInterface 直接 E_NOINTERFACE）");
        CheckGuid<IMMDeviceEnumerator>("A95664D2-9614-4F35-A746-DE8DB63617E6");
        CheckGuid<IMMDeviceCollection>("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E");
        CheckGuid<IMMDevice>("D666063F-1587-4E43-81F1-B948E807363F");
        CheckGuid<IMMEndpoint>("1BE09788-6894-4089-8586-9A2A6C265AC5");
        CheckGuid<IMMNotificationClient>("7991EEC9-7E89-4D85-8390-6C703CEC60C0");
        CheckGuid<IPropertyStore>("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
        CheckGuid<IAudioClient>("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        CheckGuid<IAudioClient3>("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42");
        CheckGuid<IAudioCaptureClient>("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        CheckGuid<IAudioRenderClient>("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        CheckGuid<IAudioClock>("CD63314F-3FBA-4A1B-812C-EF96358728E7");
        CheckGuid<IAudioSessionManager2>("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        CheckGuid<IAudioSessionEnumerator>("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8");
        CheckGuid<IAudioSessionControl>("F4B1A599-7266-4319-A8CA-E70ACB11E8CD");
        CheckGuid<IAudioSessionControl2>("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
        CheckGuid<IAudioMeterInformation>("C02216F6-8C67-4B5B-9D00-D008E73E0064");
        CheckGuid<IActivateAudioInterfaceAsyncOperation>("72A22D78-CDE4-431D-B8CC-843A71199B6D");
        CheckGuid<IActivateAudioInterfaceCompletionHandler>("41D949AB-9862-444A-80F6-C261334DA5EB");
        Check("CLSID_MMDeviceEnumerator",
              Native.CLSID_MMDeviceEnumerator == new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), "");

        Section("vtable 槽位数（少声明一个父接口方法 = 整体错位一格 = 随机崩溃）");
        // 这些接口全部**不用 C# 继承**，父接口方法原样抄进来，所以方法数 = 完整 vtable 长度 − 3。
        CheckMethods<IMMDeviceEnumerator>(5, "EnumAudioEndpoints", "GetDefaultAudioEndpoint", "GetDevice",
                                          "RegisterEndpointNotificationCallback", "UnregisterEndpointNotificationCallback");
        CheckMethods<IMMDeviceCollection>(2, "GetCount", "Item");
        CheckMethods<IMMDevice>(4, "Activate", "OpenPropertyStore", "GetId", "GetState");
        CheckMethods<IMMEndpoint>(1, "GetDataFlow");
        CheckMethods<IPropertyStore>(5, "GetCount", "GetAt", "GetValue", "SetValue", "Commit");
        // OnDefaultDeviceChanged 必须排第 4 —— MS 文档页的方法表是按字母排的，照抄会错位。
        CheckMethods<IMMNotificationClient>(5, "OnDeviceStateChanged", "OnDeviceAdded", "OnDeviceRemoved",
                                            "OnDefaultDeviceChanged", "OnPropertyValueChanged");
        CheckMethods<IAudioClient>(12, "Initialize", "GetBufferSize", "GetStreamLatency", "GetCurrentPadding",
                                   "IsFormatSupported", "GetMixFormat", "GetDevicePeriod", "Start", "Stop",
                                   "Reset", "SetEventHandle", "GetService");
        // 12 (IAudioClient) + 3 (IAudioClient2) + 3 (IAudioClient3)
        CheckMethods<IAudioClient3>(18);
        CheckMethods<IAudioCaptureClient>(3, "GetBuffer", "ReleaseBuffer", "GetNextPacketSize");
        CheckMethods<IAudioRenderClient>(2, "GetBuffer", "ReleaseBuffer");
        CheckMethods<IAudioClock>(3, "GetFrequency", "GetPosition", "GetCharacteristics");
        // 2 (IAudioSessionManager) + 5 (IAudioSessionManager2)
        CheckMethods<IAudioSessionManager2>(7);
        CheckMethods<IAudioSessionEnumerator>(2, "GetCount", "GetSession");
        CheckMethods<IAudioSessionControl>(9);
        // 9 (IAudioSessionControl) + 5 (IAudioSessionControl2)
        CheckMethods<IAudioSessionControl2>(14);
        CheckMethods<IAudioMeterInformation>(4, "GetPeakValue", "GetMeteringChannelCount",
                                             "GetChannelsPeakValues", "QueryHardwareSupport");
        CheckMethods<IActivateAudioInterfaceAsyncOperation>(1, "GetActivateResult");
        CheckMethods<IActivateAudioInterfaceCompletionHandler>(1, "ActivateCompleted");

        Section("常量");
        Check("STREAMFLAGS_LOOPBACK == 0x00020000", AudClnt.STREAMFLAGS_LOOPBACK == 0x00020000, "");
        Check("STREAMFLAGS_EVENTCALLBACK == 0x00040000", AudClnt.STREAMFLAGS_EVENTCALLBACK == 0x00040000, "");
        Check("STREAMFLAGS_AUTOCONVERTPCM == 0x80000000", AudClnt.STREAMFLAGS_AUTOCONVERTPCM == 0x80000000, "");
        Check("AUDCLNT_S_BUFFER_EMPTY 是成功码 (>= 0)", AudClnt.S_BUFFER_EMPTY >= 0,
              "它必须 >= 0，否则 PreserveSig 的 hr<0 判断会把'没数据'当成错误");
        Check("AUDCLNT_E_DEVICE_INVALIDATED 是失败码 (< 0)", AudClnt.E_DEVICE_INVALIDATED < 0, "");
        Check(@"VAD 路径只有一个反斜杠",
              Native.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK == "VAD" + '\\' + "Process_Loopback",
              $"实际 \"{Native.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK}\"；" +
              "C 头文件里的 L\"VAD\\\\Process_Loopback\" 是 C 转义，C# 里要写 @\"VAD\\Process_Loopback\"");
        Check("进程 loopback 门槛 build == 20348", Native.ProcessLoopbackMinBuild == 20348, "");
        Check("KSDATAFORMAT_SUBTYPE_IEEE_FLOAT 的 Data1 == 3",
              BitConverter.ToUInt32(WaveFormatTag.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT.ToByteArray(), 0) == 3,
              "GUID 前 4 字节必须等于 wFormatTag，这是 DEFINE_WAVEFORMATEX_GUID 的规律");

        Section("WAVEFORMATEX 往返");
        RoundTrip(AudioCaptureFormat.Float32(44100, 2), expectExtensible: false);
        RoundTrip(AudioCaptureFormat.Float32(48000, 2), expectExtensible: false);
        RoundTrip(AudioCaptureFormat.Float32(96000, 1), expectExtensible: false);
        RoundTrip(new AudioCaptureFormat(44100, 2, 16, PcmSampleType.Int, 0x3, 16), expectExtensible: false);
        RoundTrip(AudioCaptureFormat.Float32(48000, 6), expectExtensible: true);
        RoundTrip(new AudioCaptureFormat(48000, 8, 32, PcmSampleType.Int, 0, 24), expectExtensible: true);

        var f = AudioCaptureFormat.Float32Stereo44100;
        Check("Float32Stereo44100 = 44100/2/32f", f is { SampleRate: 44100, Channels: 2, BitsPerSample: 32 }
              && f.SampleType == PcmSampleType.Float, f.ToString());
        Check("BytesPerFrame(44100/2/float32) == 8", f.BytesPerFrame == 8, $"实际 {f.BytesPerFrame}");
        Check("BytesPerSecond == 352800", f.BytesPerSecond == 352800, $"实际 {f.BytesPerSecond}");

        Section("参数校验与平台门槛");
        CheckThrows<ArgumentOutOfRangeException>("SampleRate=0 被拒",
            () => new AudioCaptureOptions { SampleRate = 0 }.Validate());
        CheckThrows<ArgumentOutOfRangeException>("Channels=0 被拒",
            () => new AudioCaptureOptions { Channels = 0 }.Validate());
        CheckThrows<ArgumentOutOfRangeException>("Channels=99 被拒",
            () => new AudioCaptureOptions { Channels = 99 }.Validate());
        Check("默认参数合法", TryNoThrow(() => new AudioCaptureOptions().Validate()), "");
        Check("IsSupported 与 OSVersion.Build 一致",
              ProcessLoopbackCapture.IsSupported ==
                  (OperatingSystem.IsWindows() && Environment.OSVersion.Version.Build >= 20348),
              $"IsSupported={ProcessLoopbackCapture.IsSupported}, build={Environment.OSVersion.Version.Build}");
        CheckThrows<ArgumentOutOfRangeException>("进程 loopback PID=0 被拒（会 E_INVALIDARG）",
            () => ProcessLoopbackCapture.Activate(0, ProcessLoopbackMode.ExcludeProcessTree, new List<Action>()),
            skipIf: !ProcessLoopbackCapture.IsSupported);

        Section("CapturedAudioInfo 的 flag 解读");
        var disc = new CapturedAudioInfo { Flags = AudClnt.BUFFERFLAGS_DATA_DISCONTINUITY };
        Check("DATA_DISCONTINUITY 被识别", disc.IsDiscontinuity && !disc.IsSilentFlagged, "");
        var silent = new CapturedAudioInfo { Flags = AudClnt.BUFFERFLAGS_SILENT };
        Check("SILENT 被识别", silent.IsSilentFlagged && !silent.IsDiscontinuity, "");
        var tsErr = new CapturedAudioInfo { Flags = AudClnt.BUFFERFLAGS_TIMESTAMP_ERROR };
        Check("TIMESTAMP_ERROR 被识别", tsErr.IsTimestampError, "");
        var all = new CapturedAudioInfo { Flags = 0x7 };
        Check("三个 flag 同时置位都识别得出",
              all.IsDiscontinuity && all.IsSilentFlagged && all.IsTimestampError, "");

        Section("统计计数器");
        var st = new CaptureStatistics();
        st.AddCaptured(441);
        st.AddCaptured(441);
        st.AddInjected(4096);
        st.NoteFlags(AudClnt.BUFFERFLAGS_DATA_DISCONTINUITY | AudClnt.BUFFERFLAGS_TIMESTAMP_ERROR);
        st.NoteEventTimeout();
        Check("TotalFrames = 真实 + 补零", st.TotalFrames == 441 * 2 + 4096, $"实际 {st.TotalFrames}");
        Check("CapturedFrames 只数真实帧", st.CapturedFrames == 882, $"实际 {st.CapturedFrames}");
        Check("InjectedSilenceFrames 只数补零", st.InjectedSilenceFrames == 4096, $"实际 {st.InjectedSilenceFrames}");
        Check("Packets == 2", st.Packets == 2, $"实际 {st.Packets}");
        Check("SilenceBlocks == 1", st.SilenceBlocks == 1, $"实际 {st.SilenceBlocks}");
        Check("Discontinuities == 1", st.Discontinuities == 1, $"实际 {st.Discontinuities}");
        Check("TimestampErrors == 1", st.TimestampErrors == 1, $"实际 {st.TimestampErrors}");
        Check("EventTimeouts == 1", st.EventTimeouts == 1, $"实际 {st.EventTimeouts}");
        st.Reset();
        Check("Reset 清零", st.TotalFrames == 0 && st.Packets == 0 && st.Discontinuities == 0, "");

        Section("QPC 换算（补零逻辑靠它算目标帧数，磨掉精度就会长跑漂移）");
        long q1 = ComUtil.Qpc100ns();
        Thread.Sleep(120);
        long q2 = ComUtil.Qpc100ns();
        double ms = (q2 - q1) / 1e4;
        Check("QPC 单调递增", q2 > q1, $"{q1} -> {q2}");
        Check("QPC 100ns 换算量级正确（Sleep 120ms 落在 100..400ms）", ms is > 100 and < 400, $"实际 {ms:F1} ms");

        Console.WriteLine();
        Console.WriteLine(_failed == 0
            ? $"✅ 自检全过：{_passed} 项"
            : $"❌ 自检失败 {_failed} 项（通过 {_passed} 项）");
        return _failed == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- 断言原语

    private static void Section(string title)
    {
        Console.WriteLine();
        Console.WriteLine($"--- {title} ---");
    }

    private static void Check(string name, bool ok, string detail)
    {
        if (ok) { _passed++; Console.WriteLine($"  ✓ {name}"); }
        else { _failed++; Console.WriteLine($"  ✗ {name}{(detail.Length > 0 ? "  ← " + detail : "")}"); }
    }

    private static void CheckGuid<T>(string expected)
    {
        Guid actual = typeof(T).GUID;
        Check($"IID_{typeof(T).Name}", actual == new Guid(expected), $"实际 {actual:B}，期望 {expected}");
    }

    /// <summary>
    /// 方法数 = vtable 长度 − 3。传了 <paramref name="expectedOrder"/> 就连声明顺序一起校
    /// （反射对接口返回的是元数据顺序 = 声明顺序 = vtable 顺序）。
    /// </summary>
    private static void CheckMethods<T>(int expectedCount, params string[] expectedOrder)
    {
        MethodInfo[] methods = typeof(T).GetMethods(BindingFlags.Public | BindingFlags.Instance);
        Check($"{typeof(T).Name} 方法数 == {expectedCount}", methods.Length == expectedCount,
              $"实际 {methods.Length}：{string.Join(", ", methods.Select(m => m.Name))}");
        if (expectedOrder.Length == 0) return;

        bool orderOk = methods.Length == expectedOrder.Length;
        for (int i = 0; orderOk && i < expectedOrder.Length; i++)
            orderOk = methods[i].Name == expectedOrder[i];
        Check($"{typeof(T).Name} 方法顺序", orderOk,
              $"实际 {string.Join(" > ", methods.Select(m => m.Name))}");
    }

    private static void RoundTrip(AudioCaptureFormat f, bool expectExtensible)
    {
        IntPtr p = IntPtr.Zero;
        try
        {
            p = AudioCaptureFormat.ToUnmanagedWaveFormat(f);
            unsafe
            {
                var wf = (WAVEFORMATEX*)p;
                bool isExt = wf->wFormatTag == WaveFormatTag.WAVE_FORMAT_EXTENSIBLE;
                Check($"{f} → {(expectExtensible ? "EXTENSIBLE" : "WAVEFORMATEX")}", isExt == expectExtensible,
                      $"tag=0x{wf->wFormatTag:X4} cbSize={wf->cbSize}");
                Check($"{f} nBlockAlign 正确",
                      wf->nBlockAlign == f.Channels * f.BitsPerSample / 8, $"实际 {wf->nBlockAlign}");
                Check($"{f} nAvgBytesPerSec 正确",
                      wf->nAvgBytesPerSec == (uint)f.BytesPerSecond, $"实际 {wf->nAvgBytesPerSec}");
                Check($"{f} EXTENSIBLE 的 cbSize == 22", !isExt || wf->cbSize == 22, $"实际 {wf->cbSize}");
            }
            AudioCaptureFormat back = AudioCaptureFormat.FromWaveFormat(p);
            Check($"{f} 往返一致（率/声道/位深/类型）",
                  back.SampleRate == f.SampleRate && back.Channels == f.Channels &&
                  back.BitsPerSample == f.BitsPerSample && back.SampleType == f.SampleType,
                  $"回读 {back}");
        }
        finally
        {
            if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
        }
    }

    private static void CheckThrows<TEx>(string name, Action action, bool skipIf = false) where TEx : Exception
    {
        if (skipIf) { Console.WriteLine($"  - {name}（本机不支持，跳过）"); return; }
        try
        {
            action();
            Check(name, false, $"没有抛 {typeof(TEx).Name}");
        }
        catch (TEx) { Check(name, true, ""); }
        catch (Exception ex) { Check(name, false, $"抛的是 {ex.GetType().Name}: {ex.Message}"); }
    }

    private static bool TryNoThrow(Action a)
    {
        try { a(); return true; }
        catch { return false; }
    }
}


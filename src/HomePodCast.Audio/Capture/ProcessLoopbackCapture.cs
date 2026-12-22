using System.Runtime.InteropServices;
using System.Threading;
using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>进程级 loopback 的过滤方向。</summary>
public enum ProcessLoopbackMode
{
    /// <summary>只抓目标进程**及其子进程**的声音。用于"指定应用"。</summary>
    IncludeProcessTree = 0,
    /// <summary>抓除目标进程树之外的所有声音。用自己的 PID 就等于"全系统但不含自己"。</summary>
    ExcludeProcessTree = 1
}

/// <summary>
/// 进程级 loopback（<c>ActivateAudioInterfaceAsync</c> + <c>AUDIOCLIENT_ACTIVATION_PARAMS</c>）。
///
/// 相对端点 loopback 的三条硬优势（都是实测出来的，不是推测）：
/// <list type="bullet">
/// <item>**系统没声音时照样匀速吐包**（3 秒 300 包 = 3.000 s），因为它是个自带时钟的虚拟设备。
///       这条路径下补零逻辑基本不会触发。</item>
/// <item>**不受主音量影响**：主音量 −8 dB 时 0.5 幅正弦仍然采成 0.5000，比特级透明。</item>
/// <item>用 EXCLUDE 自己的进程树时，**结构性地不可能录到自己**（不会自激）。</item>
/// </list>
///
/// 代价：
/// <list type="bullet">
/// <item>要 Windows 11 / Server 2022（build ≥ 20348）。Win10 客户端最高 19045，**一定用不了** ——
///       见 <see cref="IsSupported"/>，不支持时 UI 要把这个选项置灰。</item>
/// <item><c>GetMixFormat</c> 返回 <c>E_NOTIMPL</c>（虚拟设备没有"原生格式"），
///       所以必须自己造 WAVEFORMATEX 并且**必须带 AUTOCONVERTPCM**（基类已经带了）。</item>
/// <item><c>DevicePosition</c> **每包重置**（实测 1500 包里 1499 次不连续），不能用来做漂移拟合，
///       所以 <see cref="DevicePositionUsable"/> = false。</item>
/// <item>缓冲区只有一个引擎周期（44.1k 下 441 帧 = 10 ms），比端点 loopback 的 1056 帧紧得多，
///       排空必须及时；<c>DATA_DISCONTINUITY</c> 统计一定要盯着。</item>
/// <item>**比端点 loopback 慢 32~37 ms**，见 <see cref="ExtraCaptureLatencyMs"/>。</item>
/// </list>
/// </summary>
public sealed class ProcessLoopbackCapture : WasapiCaptureBase
{
    /// <summary>等 <c>ActivateCompleted</c> 回调的上限。正常是毫秒级；超时说明音频服务有问题。</summary>
    private const int ActivationTimeoutMs = 5000;

    private readonly uint _targetProcessId;
    private readonly ProcessLoopbackMode _mode;

    /// <param name="options">采集参数。</param>
    /// <param name="targetProcessId">
    /// 目标进程 PID。**不能传 0**（会 E_INVALIDARG，没有"0 = 全部"这种偷懒写法）；
    /// 想抓全系统就用 <see cref="ProcessLoopbackMode.ExcludeProcessTree"/> + 自己的 PID。
    /// 传 0 时本类自动替换成当前进程 ID。
    /// </param>
    /// <param name="mode">包含还是排除目标进程树。</param>
    public ProcessLoopbackCapture(AudioCaptureOptions? options = null,
                                  uint targetProcessId = 0,
                                  ProcessLoopbackMode mode = ProcessLoopbackMode.ExcludeProcessTree)
        : base(options)
    {
        _targetProcessId = targetProcessId != 0 ? targetProcessId : (uint)Environment.ProcessId;
        _mode = mode;
    }

    /// <summary>
    /// 本机是否支持进程级 loopback。false 时 UI 必须把"只抓某个应用"的选项置灰 ——
    /// 硬去调只会拿到一个 E_NOTFOUND，用户看不懂。
    /// 门槛来自 <c>audioclientactivationparams.h</c> 的 <c>NTDDI_WIN10_FE</c> = build 20348
    /// （Windows 11 / Windows Server 2022）。
    /// </summary>
    public static bool IsSupported { get; } =
        OperatingSystem.IsWindows() && Environment.OSVersion.Version.Build >= Native.ProcessLoopbackMinBuild;

    public override string BackendName => "ProcessLoopback";

    /// <summary>
    /// 同一段声音，进程 loopback 比端点 loopback 晚 32~37 ms 才到手（本机实测：两路同时抓同一串突发噪声，
    /// 逐个突发比到手时刻，十几组的散布不到 1 ms；与请求的缓冲大小、采样率都无关）。
    /// 这是这条 API 自己的开销，省不掉 —— 所以「系统声音」不再走它，只有「只推某个应用」才用。
    /// </summary>
    public override int ExtraCaptureLatencyMs => 35;

    /// <summary>实测每包重置，不可用于漂移拟合。</summary>
    protected override bool DevicePositionUsable => false;

    private protected override IAudioClient CreateClient(IMMDeviceEnumerator enumerator, List<Action> cleanup)
    {
        // enumerator 用不上：VAD\Process_Loopback 不是端点，不走 MMDevice 那套。
        // 基类仍然注册了设备变化通知 —— 进程 loopback 理论上不绑定端点，
        // 但默认设备切换时重建一次代价很小，保守起见留着。
        _ = enumerator;
        return Activate(_targetProcessId, _mode, cleanup);
    }

    /// <summary>
    /// 走 <c>ActivateAudioInterfaceAsync</c> 拿一个进程 loopback 的 <c>IAudioClient</c>。
    /// 单独暴露成 internal static，是为了让探针工具能不启动整条采集就验证激活是否成功。
    /// </summary>
    internal static IAudioClient Activate(uint targetProcessId, ProcessLoopbackMode mode, List<Action> cleanup)
    {
        if (!IsSupported)
            throw new PlatformNotSupportedException(
                Msg.T($"进程级 loopback 需要 Windows build ≥ {Native.ProcessLoopbackMinBuild}（Windows 11 / Server 2022），", $"Capturing a single app needs Windows build {Native.ProcessLoopbackMinBuild} or later (Windows 11 / Server 2022); ") +
                Msg.T($"本机是 {Environment.OSVersion.Version}。请改用 WasapiLoopbackCapture。", $"this PC runs {Environment.OSVersion.Version}. Use system audio instead."));
        if (targetProcessId == 0)
            throw new ArgumentOutOfRangeException(nameof(targetProcessId), Msg.T("PID 不能为 0（会 E_INVALIDARG）", "The PID cannot be 0 (E_INVALIDARG)"));

        var ap = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.PROCESS_LOOPBACK,
            ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
            {
                TargetProcessId = targetProcessId,
                ProcessLoopbackMode = (PROCESS_LOOPBACK_MODE)mode
            }
        };

        int cb = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();   // 12
        IntPtr pParams = Marshal.AllocCoTaskMem(cb);
        IntPtr pPropVariant = IntPtr.Zero;
        ActivationHandler? handler = null;
        IActivateAudioInterfaceAsyncOperation? operation = null;
        try
        {
            Marshal.StructureToPtr(ap, pParams, false);

            // 激活参数要包成 VT_BLOB 的 PROPVARIANT。x64 下 cbSize 在 +8、指针在 +16
            // （中间 4 字节是对齐填充）—— 把指针写到 +12 是这块最容易犯的错，
            // 症状是 E_INVALIDARG 或者更糟：拿到一个抓错进程的流。
            var pv = new PROPVARIANT
            {
                vt = PROPVARIANT.VT_BLOB,
                Union0 = (nint)(uint)cb,
                Union1 = pParams
            };
            pPropVariant = Marshal.AllocCoTaskMem(Marshal.SizeOf<PROPVARIANT>());
            Marshal.StructureToPtr(pv, pPropVariant, false);

            handler = new ActivationHandler();
            Guid iid = Native.IID_IAudioClient;
            int hr = Native.ActivateAudioInterfaceAsync(
                Native.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, ref iid, pPropVariant, handler, out operation);
            ComUtil.ThrowIfFailed(hr, "ActivateAudioInterfaceAsync(VAD\\Process_Loopback)");

            // 回调在 MTA 线程上来。必须等它 —— GetActivateResult 在完成之前是没有结果的。
            if (!handler.Done.Wait(ActivationTimeoutMs))
                throw new TimeoutException(Msg.T($"ActivateCompleted 在 {ActivationTimeoutMs} ms 内没有触发", $"ActivateCompleted did not fire within {ActivationTimeoutMs} ms"));

            ComUtil.ThrowIfFailed(handler.ResultHr, Msg.T("进程 loopback 激活", "Process loopback activation"));
            if (handler.Interface is not IAudioClient client)
                throw new WasapiException(Msg.T("激活成功但返回的不是 IAudioClient", "Activation succeeded but did not return an IAudioClient"), HResult.E_NOINTERFACE);

            // handler 里那个 RCW 的所有权转给调用方；剩下的在 finally 里放。
            handler.Interface = null;
            return client;
        }
        finally
        {
            // 激活操作对象也是个 COM 对象，不放会一直挂着（研究骨架里 out _ 丢掉了，属于泄漏）。
            ComUtil.Release(ref operation);
            if (handler?.Interface is not null)
            {
                object? leftover = handler.Interface;
                handler.Interface = null;
                ComUtil.Release(ref leftover);
            }
            handler?.Done.Dispose();
            if (pPropVariant != IntPtr.Zero) Marshal.FreeCoTaskMem(pPropVariant);
            // PROPVARIANT 里只是**引用**这块内存，激活调用返回后就不再需要了。
            Marshal.FreeCoTaskMem(pParams);
            _ = cleanup;   // 进程 loopback 没有额外要拆的东西
        }
    }

    /// <summary>
    /// <c>IActivateAudioInterfaceCompletionHandler</c> 的实现（我们是被调方，CLR 帮我们造 CCW）。
    /// 回调里只取结果 + 置事件，绝不做别的 —— 它跑在音频服务的 MTA 线程上。
    /// </summary>
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler
    {
        public readonly ManualResetEventSlim Done = new(false);
        public int ResultHr;
        public object? Interface;

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                // 两层 HRESULT：外层是"取结果这个动作成没成"，
                // 内层 activateResult 才是"激活成没成"。只查外层会漏掉真正的失败原因。
                int hr = activateOperation.GetActivateResult(out int activateResult, out object? iface);
                ResultHr = hr < 0 ? hr : activateResult;
                if (ResultHr >= 0) Interface = iface;
                else if (iface is not null) ComUtil.Release(ref iface);
            }
            catch (Exception ex)
            {
                ResultHr = ex.HResult < 0 ? ex.HResult : HResult.E_FAIL;
            }
            finally
            {
                Done.Set();
            }
            return HResult.S_OK;
        }
    }
}

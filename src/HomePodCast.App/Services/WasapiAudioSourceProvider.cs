using System.Collections.Concurrent;
using System.Threading;
using System.Windows.Threading;
using HomePodCast.App.Contracts;
using HomePodCast.App.Localization;
using HomePodCast.Audio.Capture;

// 【必须起别名】Contracts 和 Audio.Capture 里各有一对同名类型
// （AudioEndpointInfo / AudioSessionInfo），两个命名空间同时 using 会直接 CS0104。
// 更坏的情况是只 using 一个、心里想的是另一个 —— 编译能过，字段含义却全错
// （Audio 那边的 AudioSessionInfo.ProcessId 是 uint，契约里是 int）。所以本文件里
// 这四个类型一律走别名，不写裸名。
using UiEndpoint = HomePodCast.App.Contracts.AudioEndpointInfo;
using UiSession = HomePodCast.App.Contracts.AudioSessionInfo;
using CapSession = HomePodCast.Audio.Capture.AudioSessionInfo;

namespace HomePodCast.App.Services;

/// <summary>
/// 「当前选中的音源」的不可变快照。集成方（StreamController）拿它去
/// <see cref="WasapiAudioSourceProvider.CreateCapture"/> 造采集器。
/// </summary>
/// <param name="Kind">音源种类。</param>
/// <param name="EndpointId">
/// <see cref="AudioSourceKind.SpecificDevice"/> 时是端点 ID；
/// <see cref="AudioSourceKind.SystemMix"/> 时是 null —— **null 不等于"默认设备的 ID"**：
/// 传 null 给 <see cref="WasapiLoopbackCapture"/> 才会跟着默认设备走，
/// 填死当前默认设备的 ID 会让"用户切默认播放设备"这个动作彻底失效（不报错，就是不跟随）。
/// </param>
/// <param name="ProcessId"><see cref="AudioSourceKind.SpecificProcess"/> 时的目标 PID。</param>
/// <param name="Files"><see cref="AudioSourceKind.LocalFile"/> 时记住的文件列表（v1 不播）。</param>
/// <param name="CaptureFormat">
/// 交付给 DSP 管线的格式，恒为 float32 交错。<c>SampleRate</c> = 端点的**原生混音率**，
/// 不是 44100 —— 见 <see cref="WasapiAudioSourceProvider"/> 类注释里的「为什么不请求 44100」。
/// </param>
public sealed record AudioSourceSelection(
    AudioSourceKind Kind,
    string? EndpointId,
    int ProcessId,
    IReadOnlyList<string> Files,
    AudioCaptureFormat CaptureFormat);

/// <summary>
/// <see cref="IAudioSourceProvider"/> 的真实现：把 <c>HomePodCast.Audio.Capture</c> 的
/// 端点/会话枚举、设备监听、两条 loopback 后端接到外壳契约上。
///
/// ── 为什么按**原生混音率**采集而不是直接请求 44100 ────────────────────────────
/// <c>WasapiCaptureBase</c> 建流时带了 <c>AUTOCONVERTPCM | SRC_DEFAULT_QUALITY</c>，
/// 所以请求 44100 是能跑的 —— 代价是重采样由 WASAPI 的引擎 SRC 做，质量远不如本仓库
/// <c>Dsp/PolyphaseResampler</c> 的 Kaiser 窗多相实现（阻带 −100 dB）。
/// 本机实测的判据（docs/research/windows-audio-capture.md + CapturedAudioInfo.DevicePosition 注释）：
/// 请求原生率时一个包交付 480 帧、<c>devPos</c> 也前进 480；请求 44100 时是交付 441 帧、
/// <c>devPos</c> 前进 480（即 480/440.9 那组数）。后者说明引擎在替我们重采样。
/// 所以这里一律用端点的 <c>GetMixFormat</c> 采样率去建流，44.1k 的转换留给我们自己的管线。
///
/// ── 线程模型 ──────────────────────────────────────────────────────────────
/// 一条专属 MTA 工作线程 <c>AudioSourceRefresh</c> 干掉所有 COM 活（端点枚举、会话枚举、
/// 图标提取）和所有 <c>SelectXxxAsync</c>。UI 线程只读两个 volatile 快照字段，永不阻塞。
/// <see cref="AudioDeviceWatcher"/> 的回调**只置一个到期时间戳 + Set 一个事件**：
/// 它那条线程是 watcher 自己的排空线程，在上面做几十毫秒的枚举会拖住后续所有设备事件，
/// 而且 watcher 的 Dispose 只等 2 秒 Join，卡住就是关不掉。
///
/// ── 事件 ──────────────────────────────────────────────────────────────────
/// <see cref="Changed"/>：列表/格式变了，UI 重读（在工作线程上触发，契约允许）。
/// <see cref="CaptureInvalidated"/>：**当前正在跑的采集器已经不对了，必须重建**。
/// 这条是给 StreamController 的，不是给 UI 的，见它自己的注释。
/// </summary>
public sealed class WasapiAudioSourceProvider : IAudioSourceProvider, IDisposable
{
    /// <summary>会话列表的轮询周期。会话增删**不产生任何设备通知**，只能轮询。</summary>
    private const int SessionPollMs = 3000;

    /// <summary>
    /// 设备事件的合并窗口。切一次默认播放设备，系统会连着发 eConsole/eMultimedia/eCommunications
    /// 三条 <c>OnDefaultDeviceChanged</c> 再加若干 <c>OnDeviceStateChanged</c>；
    /// 不合并就是一次操作触发五六次全量枚举（每次都要 Activate 一遍所有端点）。
    /// </summary>
    private const int DeviceEventDebounceMs = 250;

    /// <summary>
    /// 进程 loopback 的最低 build。与 <c>ProcessLoopbackCapture.IsSupported</c> 用的
    /// <c>Native.ProcessLoopbackMinBuild</c> 同源（audioclientactivationparams.h 的 NTDDI_WIN10_FE），
    /// 但那个常量是 internal，这里只能重复一份 —— 改的时候两边一起改。
    /// </summary>
    private const int ProcessLoopbackMinBuild = 20348;

    /// <summary>混音率都拿不到时的兜底。48k 是 Windows 共享模式最常见的引擎率。</summary>
    private const int FallbackSampleRate = 48000;

    /// <summary>
    /// 采集声道数固定 2。&gt;2 声道的下混交给 <c>AUTOCONVERTPCM</c>（实测 5.1→2ch 直接 S_OK），
    /// 单声道源也会被引擎补成立体声 —— AirPlay 那头只收立体声，早晚要下混，
    /// 放在引擎里做比我们自己写下混矩阵少一个出错点（下混错了不报错，只是声场不对）。
    /// </summary>
    private const int CaptureChannels = 2;

    private readonly ConcurrentQueue<Action> _work = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly Thread _worker;
    private readonly AudioDeviceWatcher? _watcher;

    /// <summary>只在工作线程上访问，无需加锁。key = 可执行文件路径。</summary>
    private readonly Dictionary<string, byte[]?> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    private volatile IReadOnlyList<UiEndpoint> _endpoints = [];
    private volatile IReadOnlyList<UiSession> _sessions = [];
    private volatile AudioSourceSelection? _selection;
    private volatile WasapiCaptureBase? _running;

    /// <summary>端点 ID → 混音格式。全量枚举时整个换一份新字典（只读，天然线程安全）。</summary>
    private volatile Dictionary<string, AudioCaptureFormat> _endpointFormats =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>会话枚举要遍历的渲染端点。见 <see cref="BuildSessions"/> 的口径说明。</summary>
    private volatile string[] _renderEndpointIds = [];

    /// <summary>全量刷新的到期时刻（<see cref="Environment.TickCount64"/>）；0 = 没有待办。</summary>
    private long _fullRefreshDue;

    /// <summary>见 <see cref="SetSessionWatch"/>。</summary>
    private volatile bool _sessionWatch;
    private int _sessionRefreshNow;

    private int _disposed;

    /// <param name="watchDevices">
    /// 是否挂 <see cref="AudioDeviceWatcher"/>。测试/探针里可以关掉，产品里必须开 ——
    /// 关掉之后设备热插拔和默认设备切换只能靠 3 秒轮询里的那次全量刷新兜底。
    /// </param>
    public WasapiAudioSourceProvider(bool watchDevices = true)
    {
        _worker = new Thread(WorkerMain)
        {
            IsBackground = true,
            Name = "AudioSourceRefresh"
        };
        // MTA：MMDevice 那套是 both-threaded，但图标提取和后续 COM 调用都在这条线程上串行跑，
        // 用 MTA 免得 CLR 给我们套一层 STA 消息泵。
        _worker.SetApartmentState(ApartmentState.MTA);

        // 构造函数里**同步**做一次全量枚举：MainViewModel 一造好就要读 Endpoints 去恢复
        // 上次选中的设备（AppSettings.SourceEndpointId）。异步补数据的话第一帧列表是空的，
        // 恢复逻辑静默落空 —— 不报错，用户只会觉得"我上次选的设备没记住"。
        // 代价是启动多花几十毫秒（每个 ACTIVE 端点要 Activate 一次 IAudioClient 读混音格式）。
        try { RefreshCore(full: true, raise: false); }
        catch (Exception) { /* 音频服务没起来也要让界面开出来，列表留空即可 */ }

        _worker.Start();

        if (!watchDevices) return;
        try
        {
            _watcher = new AudioDeviceWatcher();
            // 回调里只置时间戳 + Set，一行重活都没有（原因见类注释）。
            _watcher.Changed += _ => RequestFullRefresh();
            _watcher.Faulted += ex => DeviceWatchFault = ex.Message;

            // 注册是异步完成的，构造函数返回时可能还没就绪。**必须显式确认一次**：
            // 注册失败时 watcher 只是安静地不发事件，界面表现是"拔了耳机列表不动" ——
            // 典型的静默失效。等待放在工作线程上（最多 3 秒），不拖慢启动。
            AudioDeviceWatcher w = _watcher;
            _work.Enqueue(() =>
            {
                IsDeviceWatchRunning = w.WaitUntilReady();
                if (!IsDeviceWatchRunning) DeviceWatchFault ??= Msg.T("设备变化监听注册失败或超时", "Registering for audio device changes failed or timed out");
            });
            _signal.Set();
        }
        catch (Exception ex)
        {
            DeviceWatchFault = ex.Message;
        }
    }

    // ================================================================ 契约

    public AudioSourceKind Kind => _selection?.Kind ?? AudioSourceKind.SystemMix;

    /// <summary>
    /// 契约写的是「未开始采集时为 null」。这里的口径：
    /// 正在跑就报**采集器自己的 Format**（那是真正送进管线的东西）；
    /// 没跑但已经选好了源，就报"按当前选择即将采到的格式" —— ui-spec 2.2 那行副标题
    /// （「48000 Hz · 32-bit float · 2ch → 44100/16 重采样」）在按下"开始"之前就要显示，
    /// 严格返回 null 会让副标题一直空着。真正的 null 只出现在"一个源都还没选"的时候，
    /// 以及本地文件这一路（v1 根本不采集，报个格式是骗人）。
    /// </summary>
    public AudioFormatInfo? CurrentFormat
    {
        get
        {
            AudioCaptureFormat? f = _running?.Format;
            if (f is null && _selection is { Kind: not AudioSourceKind.LocalFile } s) f = s.CaptureFormat;
            return f is { } v
                ? new AudioFormatInfo(v.SampleRate, v.BitsPerSample, v.SampleType == PcmSampleType.Float, v.Channels)
                : null;
        }
    }

    public IReadOnlyList<UiEndpoint> Endpoints => _endpoints;

    public IReadOnlyList<UiSession> Sessions => _sessions;

    public bool IsProcessLoopbackSupported => ProcessLoopbackCapture.IsSupported;

    public string? ProcessLoopbackUnavailableReason => IsProcessLoopbackSupported
        ? null
        : LF("S.Source.ProcessUnsupportedFmt", ProcessLoopbackMinBuild, Environment.OSVersion.Version.ToString());

    /// <summary>列表或格式变化。**在工作线程上触发**，契约允许任意线程。</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// 「现在这个采集器已经不对了，请重建」。给 StreamController 用。
    ///
    /// 【为什么非有不可】<c>WasapiCaptureBase.Format</c> 是构造时定死的，整个生命周期不变。
    /// 而 <c>WasapiLoopbackCapture(deviceId: null)</c> 在默认设备切换后会自己重建到新端点 ——
    /// 如果新端点跑 44.1k 而我们当初按 48k 建的流，引擎会**默默**用它自己的 SRC 把 44.1k 转成 48k
    /// 交给我们，我们再用多相滤波转回 44.1k：两次重采样，没有任何报错，只有音质变差。
    /// 所以采样率一变就必须整个重建采集器，而只有本类看得见这个变化。
    /// 用户主动切音源时也会触发这条事件（选择变了，采集器当然要换）。
    /// </summary>
    public event EventHandler? CaptureInvalidated;

    /// <summary>设备监听挂掉的原因（音频服务没起来等）。null = 正常。诊断面板可以显示它。</summary>
    public string? DeviceWatchFault { get; private set; }

    /// <summary>
    /// <c>IMMNotificationClient</c> 注册成功了没有。false = 热插拔/默认设备切换**不会**反映到列表上，
    /// 只能靠 3 秒轮询里的会话刷新兜底。构造函数返回后几十毫秒内才会置位。
    /// </summary>
    public bool IsDeviceWatchRunning { get; private set; }

    /// <summary>当前选择的快照。集成方在 <see cref="CaptureInvalidated"/> 之后重读它。</summary>
    public AudioSourceSelection? Selection => _selection;

    public Task RefreshAsync() => RunOnWorkerAsync(() => RefreshCore(full: true, raise: true));

    public Task SelectSystemMixAsync() => RunOnWorkerAsync(() =>
    {
        int rate = DefaultRenderRate();
        SetSelection(new AudioSourceSelection(AudioSourceKind.SystemMix, null, 0, [],
                                              AudioCaptureFormat.Float32(rate, CaptureChannels)));
    });

    public Task SelectEndpointAsync(string endpointId) => RunOnWorkerAsync(() =>
    {
        UiEndpoint? ep = FindEndpoint(endpointId);
        if (ep is null)
        {
            // 列表可能是几秒前的快照，先刷一次再判死。
            RefreshCore(full: true, raise: true);
            ep = FindEndpoint(endpointId);
        }
        if (ep is null)
            throw new InvalidOperationException(LF("S.Source.EndpointGoneFmt", endpointId));

        // 采集端点（「立体声混音」）只能列、不能选：loopback 流必须开在**渲染**端点上，
        // 开在采集端点会 AUDCLNT_E_WRONG_ENDPOINT_TYPE (0x88890003)
        // （docs/research/windows-audio-capture.md 第 86 行）。而 WasapiCaptureBase 把
        // STREAMFLAGS_LOOPBACK 写死在 Initialize 里，App 这层无法绕开 ——
        // 真要支持得在 Audio 工程加一条不带 LOOPBACK 的后端，见交付说明 needs_shared_changes。
        if (ep.IsCapture)
            throw new NotSupportedException(LF("S.Source.CaptureEndpointUnsupportedFmt", ep.Name));

        int rate = _endpointFormats.TryGetValue(endpointId, out AudioCaptureFormat f)
                 ? f.SampleRate
                 : DefaultRenderRate();
        SetSelection(new AudioSourceSelection(AudioSourceKind.SpecificDevice, endpointId, 0, [],
                                              AudioCaptureFormat.Float32(rate, CaptureChannels)));
    });

    public Task SelectProcessAsync(int processId) => RunOnWorkerAsync(() =>
    {
        if (!ProcessLoopbackCapture.IsSupported)
            throw new NotSupportedException(ProcessLoopbackUnavailableReason ?? "process loopback unavailable");
        // PID 0 会让 ActivateAudioInterfaceAsync 返回 E_INVALIDARG。UI 那边已经把"系统声音"
        // 会话（PID 0）过滤掉了，这里再挡一道 —— 传 0 给 ProcessLoopbackCapture 会被它悄悄
        // 替换成**我们自己的 PID**，结果是"选了个应用，却一点声音都抓不到"。
        if (processId <= 0)
            throw new ArgumentOutOfRangeException(nameof(processId), processId, Msg.T("PID 必须 > 0", "The PID must be > 0"));

        // 进程 loopback 是虚拟设备，GetMixFormat 返回 E_NOTIMPL，没有"原生格式"可问。
        // 借默认渲染端点的混音率：引擎就是按那个率在混音，请求同一个率仍然能避开引擎 SRC。
        // （这条是推断，不是实测 —— 真机验证时要盯 DATA_DISCONTINUITY 和交付帧率。）
        SetSelection(new AudioSourceSelection(AudioSourceKind.SpecificProcess, null, processId, [],
                                              AudioCaptureFormat.Float32(DefaultRenderRate(), CaptureChannels)));
    });

    /// <summary>
    /// 本地文件：**v1 不实现**。这里先把文件列表记进 <see cref="Selection"/>（用户拖进来的东西
    /// 不能凭空消失），然后让返回的 Task 以 <see cref="NotSupportedException"/> 失败。
    ///
    /// 【为什么是"让 Task 失败"而不是直接 throw】MainViewModel 的三个调用点全是
    /// <c>_ = _audio.SelectXxxAsync(...)</c>（MainViewModel.cs 的 SelectedEndpoint/SelectedSession
    /// setter 与 DropFiles）。同步抛出会直接在 UI 线程上炸掉；而一个没人 await 的失败 Task
    /// 在 .NET Core 下只是"未观察异常"，不会杀进程。所以本类所有 SelectXxxAsync 的异常
    /// 一律经由 <see cref="RunOnWorkerAsync"/> 进 TaskCompletionSource，**绝不同步抛**。
    /// </summary>
    public Task SelectFilesAsync(IReadOnlyList<string> paths) => RunOnWorkerAsync(() =>
    {
        SetSelection(new AudioSourceSelection(AudioSourceKind.LocalFile, null, 0, [.. paths],
                                              AudioCaptureFormat.Float32(44100, CaptureChannels)));
        throw new NotSupportedException(L("S.Source.FileUnsupported"));
    });

    // ================================================================ 集成点

    /// <summary>
    /// 按当前选择造一个**还没 Start** 的采集器。调用方拿到就是所有者，用完必须 Dispose。
    /// 开关由 StreamController 控制，本类只负责"造对"。
    ///
    /// 造出来之后请调 <see cref="NotifyCaptureStarted"/>，否则 <see cref="CurrentFormat"/>
    /// 只能报"计划中的格式"而不是真正在跑的那个。
    /// </summary>
    /// <exception cref="InvalidOperationException">一个音源都还没选。</exception>
    /// <exception cref="NotSupportedException">本地文件这一路（v1 未实现）。</exception>
    /// <param name="compatibility">
    /// true = 「系统声音」不走端点 loopback，改走进程 loopback（慢三十几毫秒，但不依赖播放设备）。
    /// 只在端点 loopback 在这台机器上起不来时由控制器传进来。
    /// </param>
    public WasapiCaptureBase CreateCapture(bool compatibility = false)
    {
        AudioSourceSelection s = _selection
            ?? throw new InvalidOperationException(Msg.T("还没有选择音源：先 await 一次 SelectXxxAsync", "No source selected yet: await SelectXxxAsync first"));

        var opt = new AudioCaptureOptions
        {
            SampleRate = s.CaptureFormat.SampleRate,
            Channels = s.CaptureFormat.Channels,
            UseMmcss = true,
            // 端点 loopback 在系统没声音时一个包都不发，而 AirPlay 一断供接收端就判死会话，
            // 所以补零必须开。进程 loopback 自带时钟用不上它，开着也没有副作用。
            ZeroFillOnStall = true
        };

        // 进程 loopback 的缓冲默认只有一个引擎周期（10 ms）：采集线程晚到一次就丢帧。要 200 ms
        // （实测缓冲给多大都不影响它交付的早晚）。
        var processOpt = new AudioCaptureOptions
        {
            SampleRate = opt.SampleRate,
            Channels = opt.Channels,
            UseMmcss = true,
            ZeroFillOnStall = true,
            BufferDurationMs = 200
        };

        return s.Kind switch
        {
            // 「系统声音」= 默认播放设备的端点 loopback + 音量补偿。
            //
            // 端点 loopback 抓的是混音器**出口**、主音量**之后**的信号（多数声卡的主音量是软件做的）。
            // 老版本原样推出去，于是 HomePod 的响度 = 应用里的音量 × Windows 主音量：把 Windows 音量拉低，
            // HomePod 也跟着变小，而用户平时恰恰会把电脑那边静音或拉低。
            // 现在采集器盯着这个端点的主音量，削了多少 dB 就乘回多少（实测与原始电平相差 0.00~0.01 dB，
            // 见 EndpointVolumeState.CanCompensate）。静音本来就不影响 loopback。
            //
            // 试过另一条路：进程 loopback（排除自己）天生在主音量之前，不用补。但实测它比端点 loopback
            // 晚 32~37 ms 才把声音交到手里，对「尽量低延迟」是白白多出来的一截，所以只留作兼容后路。
            //
            // deviceId = null 才会跟随默认播放设备切换，别在这里填死 ID。
            AudioSourceKind.SystemMix when compatibility && ProcessLoopbackCapture.IsSupported =>
                new ProcessLoopbackCapture(processOpt, (uint)Environment.ProcessId,
                                           ProcessLoopbackMode.ExcludeProcessTree),
            AudioSourceKind.SystemMix =>
                new WasapiLoopbackCapture(opt, null, silentRenderKeepAlive: true, compensateEndpointVolume: true),
            AudioSourceKind.SpecificDevice =>
                new WasapiLoopbackCapture(opt, s.EndpointId, silentRenderKeepAlive: true, compensateEndpointVolume: true),
            // INCLUDE = 只抓这棵进程树。EXCLUDE + 自己的 PID 是"全系统但不含自己"，是另一个用途。
            AudioSourceKind.SpecificProcess =>
                new ProcessLoopbackCapture(processOpt, (uint)s.ProcessId, ProcessLoopbackMode.IncludeProcessTree),
            _ => throw new NotSupportedException(L("S.Source.FileUnsupported"))
        };
    }


    /// <summary>
    /// 要不要盯着「哪些应用在出声」那张表。只有界面上开着应用选择器时才需要。
    ///
    /// 会话的增删没有系统通知，只能轮询；而每轮要对每个播放设备枚举一遍会话、再对每个进程
    /// 查路径和窗口标题。老版本不管界面开没开都每 3 秒查一轮 —— 实测这条线程常年吃掉
    /// 一个核的 15%，应用缩在托盘里什么都不干也一样。
    /// </summary>
    public void SetSessionWatch(bool enabled)
    {
        if (_sessionWatch == enabled) return;
        _sessionWatch = enabled;
        if (!enabled) return;
        Interlocked.Exchange(ref _sessionRefreshNow, 1);
        try { _signal.Set(); }
        catch (ObjectDisposedException) { /* 正在 Dispose */ }
    }

    /// <summary>采集器已经 Start，从此 <see cref="CurrentFormat"/> 报它的真实格式。</summary>
    public void NotifyCaptureStarted(WasapiCaptureBase capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        _running = capture;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>采集器已经停了。传进来的实例由调用方负责 Dispose，本类不碰它的生命周期。</summary>
    public void NotifyCaptureStopped()
    {
        _running = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _watcher?.Dispose();
        _stop.Set();
        _signal.Set();
        bool joined = _worker.Join(2000);
        _stop.Dispose();
        // Join 超时说明工作线程还卡在某个 COM 调用里，它手上还握着这个事件 ——
        // 这时候 Dispose 掉就是 use-after-free。宁可漏一个句柄（进程本来也要退了）。
        if (joined) _signal.Dispose();
    }

    // ================================================================ 工作线程

    private void RequestFullRefresh()
    {
        // 每来一条事件就把到期时间往后推：一串事件只换来一次枚举。
        Interlocked.Exchange(ref _fullRefreshDue, Environment.TickCount64 + DeviceEventDebounceMs);
        try { _signal.Set(); }
        catch (ObjectDisposedException) { /* 正在 Dispose */ }
    }

    private Task RunOnWorkerAsync(Action action)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Task.FromException(new ObjectDisposedException(nameof(WasapiAudioSourceProvider)));

        // RunContinuationsAsynchronously：不加的话 SetResult 会在**工作线程**上同步跑掉
        // await 之后的所有代码（MainViewModel 那边 ConfigureAwait(true) 想回 UI 线程，
        // 但如果调用点是从工作线程发起的就没有同步上下文了），一路直到某个 UI 元素访问才炸。
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Enqueue(() =>
        {
            try { action(); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        try { _signal.Set(); }
        catch (ObjectDisposedException) { tcs.TrySetCanceled(); }
        return tcs.Task;
    }

    private void WorkerMain()
    {
        var handles = new WaitHandle[] { _signal, _stop.WaitHandle };
        long nextPoll = Environment.TickCount64 + SessionPollMs;
        try
        {
            while (!_stop.IsSet)
            {
                WaitHandle.WaitAny(handles, ComputeTimeout(nextPoll));
                if (_stop.IsSet) break;

                while (_work.TryDequeue(out Action? a))
                {
                    // 单个请求失败（异常已经进了它自己的 TCS）不能带走整条线程。
                    try { a(); } catch (Exception) { }
                    if (_stop.IsSet) return;
                }

                long now = Environment.TickCount64;
                long due = Interlocked.Read(ref _fullRefreshDue);
                if (due != 0 && now >= due)
                {
                    Interlocked.CompareExchange(ref _fullRefreshDue, 0, due);
                    SafeRefresh(full: true);
                    nextPoll = Environment.TickCount64 + SessionPollMs;
                }
                else if (Interlocked.Exchange(ref _sessionRefreshNow, 0) == 1 || now >= nextPoll)
                {
                    // 会话增删没有任何系统通知，只能轮询。这一档不重新枚举端点
                    // （每个端点要 Activate 一次 IAudioClient，3 秒一轮太贵）。
                    // 没人看那张表的时候连这一档也不跑（见 SetSessionWatch）。
                    if (_sessionWatch) SafeRefresh(full: false);
                    nextPoll = Environment.TickCount64 + SessionPollMs;
                }
            }
        }
        finally
        {
            // 图标编码用的 BitmapSource 是 DispatcherObject，第一次 new 会给这条线程
            // **创建并永久留下一个 Dispatcher**。线程要退了就把它关掉，否则它连同它引用的
            // 那堆 WPF 对象一直挂在 Dispatcher 的静态表里。
            try { Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown(); }
            catch (Exception) { }
        }
    }

    private int ComputeTimeout(long nextPoll)
    {
        long now = Environment.TickCount64;
        long due = Interlocked.Read(ref _fullRefreshDue);
        long t = nextPoll - now;
        if (due != 0) t = Math.Min(t, due - now);
        return (int)Math.Clamp(t, 1, 1000);
    }

    private void SafeRefresh(bool full)
    {
        // 设备正在被拔掉时枚举里什么都可能抛。刷新失败就保留上一份快照，
        // 下一轮（3 秒后）自然会补上 —— 绝不能让它冒到工作线程外面去。
        try { RefreshCore(full, raise: true); }
        catch (Exception) { }
    }

    // ================================================================ 枚举

    private void RefreshCore(bool full, bool raise)
    {
        bool changed = false;

        if (full)
        {
            var list = new List<UiEndpoint>();
            var formats = new Dictionary<string, AudioCaptureFormat>(StringComparer.OrdinalIgnoreCase);

            // 渲染端点：默认设备排最前（ui-spec 2.2 的下拉第一项就该是它）。
            // 只列 ACTIVE —— DISABLED/UNPLUGGED 列出来只会让用户选到一个开不起来的设备。
            var render = AudioEndpointList.GetRenderEndpoints();
            var ids = new List<string>(render.Count);
            foreach (var e in render.OrderByDescending(e => e.IsDefaultConsole)
                                    .ThenBy(e => e.FriendlyName, StringComparer.CurrentCulture))
            {
                list.Add(new UiEndpoint(e.Id, e.FriendlyName, e.IsDefaultConsole, IsCapture: false));
                ids.Add(e.Id);
                if (e.MixFormat is { } mf) formats[e.Id] = mf;
            }

            // 采集端点（「立体声混音」这类）。IsDefault 恒为 false —— 契约里那个字段问的是
            // "是不是当前默认**播放**设备"，采集端点永远不是。
            foreach (var c in AudioSourceEndpoints.GetActiveCaptureEndpoints()
                                                  .OrderBy(c => c.Name, StringComparer.CurrentCulture))
            {
                list.Add(new UiEndpoint(c.Id, c.Name, IsDefault: false, IsCapture: true));
            }

            _endpointFormats = formats;
            _renderEndpointIds = [.. ids];
            if (!_endpoints.SequenceEqual(list)) { _endpoints = list; changed = true; }

            changed |= ReconcileSelection();
        }

        // 会话表只在有人看的时候才建（启动时那一次 raise=false 的也跳过：没人用得上）。
        if (_sessionWatch)
        {
            List<UiSession> sessions = BuildSessions();
            if (!_sessions.SequenceEqual(sessions)) { _sessions = sessions; changed = true; }
        }

        if (raise && changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 默认设备/端点格式变了之后，把当前选择对齐过去。返回是否真的变了。
    ///
    /// 这是本类最重要的一段：采样率一旦对不上，管线不会报任何错，只会悄悄多一次
    /// 引擎重采样（见 <see cref="CaptureInvalidated"/> 的注释）。
    /// </summary>
    private bool ReconcileSelection()
    {
        AudioSourceSelection? sel = _selection;
        if (sel is null) return false;

        int? rate = sel.Kind switch
        {
            AudioSourceKind.SystemMix => DefaultRenderRate(),
            AudioSourceKind.SpecificProcess => DefaultRenderRate(),
            AudioSourceKind.SpecificDevice when sel.EndpointId is { } id
                => _endpointFormats.TryGetValue(id, out AudioCaptureFormat f) ? f.SampleRate : null,
            _ => null
        };

        // 选中的端点整个消失了（被拔掉/禁用）：不擅自替用户改选，保留选择让重建自己去失败重试
        // —— WasapiCaptureBase 的退避重建正是为这种情况写的，设备插回来会自动恢复。
        if (rate is not { } r || r == sel.CaptureFormat.SampleRate) return false;

        _selection = sel with { CaptureFormat = AudioCaptureFormat.Float32(r, CaptureChannels) };
        CaptureInvalidated?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// 会话列表。
    ///
    /// 【口径】会话是**挂在端点上**的，<c>AudioSessionList.GetSessions()</c> 默认只看默认播放设备。
    /// 一个 app 把输出单独指到别的声卡时它就不在那张表里，所以这里对上一次枚举到的每个
    /// 渲染端点各查一遍再按 PID 合并。端点列表为空（还没枚举过）时退回默认设备。
    /// </summary>
    private List<UiSession> BuildSessions()
    {
        var best = new Dictionary<int, CapSession>();
        string?[] endpoints = _renderEndpointIds.Length == 0 ? [null] : [.. _renderEndpointIds];

        foreach (string? deviceId in endpoints)
        {
            IReadOnlyList<CapSession> found;
            try { found = AudioSessionList.GetSessions(includeExpired: false, deviceId: deviceId); }
            catch (Exception) { continue; }   // 这个端点正在消失，跳过它而不是丢掉整张表

            foreach (CapSession s in found)
            {
                int pid = (int)s.ProcessId;
                // PID 0 = 系统声音会话，进程 loopback 用不了它（E_INVALIDARG）；
                // 自己的进程排掉，免得用户选中我们自己造成回环。
                if (pid <= 0 || s.IsSystemSounds || pid == Environment.ProcessId) continue;
                // 一个进程可以有多个会话（浏览器每个标签一个）。留峰值最大的那条，
                // 这样 UI 上"正在出声"的判断跟着最响的那一路走。
                if (!best.TryGetValue(pid, out CapSession? old) || s.PeakLevel > old.PeakLevel)
                    best[pid] = s;
            }
        }

        var result = new List<UiSession>(best.Count);
        foreach (CapSession s in best.Values)
        {
            int pid = (int)s.ProcessId;
            string? exe = s.ExecutablePath ?? AudioSourceProcesses.TryGetImagePath(pid);
            string name = s.ProcessName ?? s.DisplayName;
            // DisplayName 多数 app 不设，设了的（播放器）往往是曲目名，比窗口标题还好用。
            string? title = AudioSourceProcesses.TryGetWindowTitle(pid)
                         ?? (s.DisplayName != name ? s.DisplayName : null);
            result.Add(new UiSession(pid, name, title, GetIcon(exe, s.IconPath)));
        }

        result.Sort(static (a, b) => string.Compare(a.ProcessName, b.ProcessName, StringComparison.CurrentCulture));
        return result;
    }

    /// <summary>
    /// 图标（带缓存）。缓存**连失败一起缓存**：取不到图标的 exe 每 3 秒重试一次纯属浪费，
    /// 而 PrivateExtractIcons 对网络盘上的文件可能一等就是几百毫秒。
    /// </summary>
    private byte[]? GetIcon(string? exePath, string? iconPath)
    {
        string key = exePath ?? (iconPath is null ? "" : "icon:" + iconPath);
        if (key.Length == 0) return null;
        if (_iconCache.TryGetValue(key, out byte[]? cached)) return cached;

        // 长跑几天可能积一堆已经退出的进程的路径。上限很松，够用就行。
        if (_iconCache.Count > 128) _iconCache.Clear();

        byte[]? png = AudioSourceIcons.TryGetPng(exePath, iconPath);
        _iconCache[key] = png;
        return png;
    }

    private UiEndpoint? FindEndpoint(string id) =>
        _endpoints.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>默认播放设备的混音率。拿不到时兜底 48k。</summary>
    private int DefaultRenderRate()
    {
        foreach (UiEndpoint e in _endpoints)
        {
            if (e is { IsDefault: true, IsCapture: false } &&
                _endpointFormats.TryGetValue(e.Id, out AudioCaptureFormat f))
                return f.SampleRate;
        }
        try { return AudioEndpointList.GetDefaultRenderMixFormat()?.SampleRate ?? FallbackSampleRate; }
        catch (Exception) { return FallbackSampleRate; }
    }

    /// <summary>换选择。总是同时发 <see cref="Changed"/>（UI 要重画副标题）和
    /// <see cref="CaptureInvalidated"/>（正在跑的采集器必须换掉）。</summary>
    private void SetSelection(AudioSourceSelection selection)
    {
        _selection = selection;
        CaptureInvalidated?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ================================================================ 本地化

    // Loc 会去摸 Application.Current.Resources；本类大部分代码跑在工作线程上，
    // 而且探针/测试进程里根本没有 Application。取字符串失败不该炸掉一次音源切换，
    // 所以统一包一层：拿不到就退回键名（界面上直接看得见 "S.Source.Xxx"，比静默空串好）。
    private static string L(string key)
    {
        try { return Loc.T(key); }
        catch (Exception) { return key; }
    }

    private static string LF(string key, params object?[] args)
    {
        try { return Loc.F(key, args); }
        catch (Exception) { return key; }
    }
}

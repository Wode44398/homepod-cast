using System.Diagnostics;
using HomePodCast.App.Contracts;
using HomePodCast.App.Localization;
using HomePodCast.Audio.Capture;
using HomePodCast.Audio.Dsp;
using HomePodCast.Core.Protocol;

namespace HomePodCast.App.Services;

/// <summary>
/// 把「采集 → DSP → AirPlay 会话」串成一条会跑的流水线，并对上层暴露 <see cref="IStreamController"/>。
///
/// <para><b>架构：推送直发。</b>采集线程写进管线、当场把攒够的包发出去，不再叠第二层定速。
/// 音源本身就是实时采集，WASAPI 每个引擎周期给一块，它已经是节拍器了。</para>
///
/// <para><b>被控量只有一个：缓冲提前量</b>（<see cref="RaopSession.ScheduledLeadFrames"/>）——
/// 此刻发出去的一帧，被声明成多少帧之后播放。端到端延迟 = 它 + 一个固定量（真机实测，见
/// <see cref="LatencyPresets.FixedOverheadMs"/>）。所以：
/// <list type="bullet">
/// <item>档位 = 提前量的目标值；切档 = 用新目标重建会话。</item>
/// <item>起流之后量一次实际提前量，差多少就补/丢几个包对齐到目标（老版本不做这一步，
///   同一个档位每次起流的延迟能差出 70 ms）。</item>
/// <item>运行中提前量偏离目标超过 3 个包（采集丢帧、设备切换留下的空洞）就再补/丢一次；
///   小偏差交给 PI 环用 ±ppm 的重采样比慢慢拉回，那是声卡时钟与 QPC 之间的漂移。</item>
/// <item>界面上的「当前延迟」就是这个量的实测值加固定量，不是档位的标称值。</item>
/// </list></para>
///
/// <para><b>「想要的状态」与「实际状态」分开。</b><see cref="_wantStreaming"/> 记用户要不要推流。
/// 连接、重连、切档、换音源，凡是会话重新建起来的地方都按它决定要不要接着推 ——
/// 老版本是各条路径各自记一个临时变量，漏掉一条就是「连上了但没在推」。</para>
///
/// <para><b>线程模型。</b>
/// <list type="bullet">
/// <item>采集线程：<see cref="OnCaptured"/> 里做下混/重采样/抖动/封包/发送/提前量调节。不分配、不取锁。</item>
/// <item>控制操作（连/断/起停/切档/换音源/恢复）：全部经 <see cref="_gate"/> 串行化，跑在线程池上。
///   用户发起的操作会先取消掉排在前面的后台恢复（重连退避等），所以点「断开」不用等退避走完。</item>
/// <item>拆链顺序永远是 <c>_streaming=false → capture.Stop()（会 join 采集线程）→ 动会话</c>。</item>
/// </list></para>
/// </summary>
public sealed class AirplayStreamController : IStreamController, ILatencyCalibration, IDisposable
{
    /// <summary>SETUP 里声明的 latency。固定用真机验证过的 11025，更低的提前量靠挪锚点。</summary>
    private const int DeclaredLatencyFrames = 11025;

    /// <summary>
    /// 锚定时额外多留的提前量。锚定到采集真正出数之间有几十毫秒（WASAPI 起流），这段时间时间轴在
    /// 空转；不留余量的话头几个包的播放时刻会比目标还早，低档位下直接落到设备来不及处理的区间。
    /// 多留的部分在对齐时丢掉。
    /// </summary>
    private const int StartupAllowanceFrames = 2205;

    /// <summary>起流后至少等这么久再做第一次对齐：要等采集的启动积压吐完，量到的才是稳态。</summary>
    private const double SettleSeconds = 0.35;

    /// <summary>
    /// 光等固定时间不够：有的播放设备（实测蓝牙耳机）起流后先空转半秒、再一口气把积压交出来，
    /// 0.35 秒那一刻量到的提前量比稳态低了四百多毫秒 —— 照它补了 52 包静音，一秒后又丢掉 50 包。
    /// 所以还要求平滑值连续这么久没再动（<see cref="StableBandFrames"/> 以内）才算稳。
    /// </summary>
    private const double StableSeconds = 0.25;

    /// <summary>判稳的带宽：半个包（约 4 ms）。</summary>
    private const double StableBandFrames = AudioPipeline.FramesPerPacket / 2.0;

    /// <summary>等稳态最多等这么久，到点不管稳没稳都对齐（之后还有复核和大偏差纠正兜底）。</summary>
    private const double MaxSettleSeconds = 2.5;

    /// <summary>
    /// 第一次对齐之后再过这么久复核一次。有的播放设备（实测蓝牙耳机那个 44.1k 端点）起流头一秒
    /// 交付得很不均匀，0.35 秒时量到的提前量比稳态差了十来毫秒；等平滑值真正稳下来再看一眼，
    /// 还差大半个包以上就再补/丢一次。只做这一次，之后不再为这种小偏差动包（每动一次都是一声轻微的咔）。
    /// </summary>
    private const double RefineSeconds = 2.0;

    /// <summary>复核时偏差超过这么多（0.6 个包 ≈ 5 ms）才动。</summary>
    private const double RefineThresholdFrames = 0.6 * AudioPipeline.FramesPerPacket;

    /// <summary>提前量偏离目标超过这么多才动手补/丢包（3 个包 ≈ 24 ms）。更小的偏差交给 PI 环。</summary>
    private const int CorrectThresholdFrames = 3 * AudioPipeline.FramesPerPacket;

    /// <summary>两次补/丢之间至少隔这么久，让平滑值先跟上。</summary>
    private const double CorrectHoldoffSeconds = 1.0;

    /// <summary>时间轴落后超过这么多（1 秒）就不补了，直接重建会话：多半是电脑睡过一觉。</summary>
    private const int RebuildDeficitFrames = 44100;

    /// <summary>提前量平滑系数。采集回调约 10 ms 一次，0.1 ≈ 100 ms 时间常数。</summary>
    private const double LeadEmaAlpha = 0.1;

    /// <summary>设备稳态每 2.57 秒来对一次表；这么久没来就判定它已经不听我们了。</summary>
    private const int TimingSilenceLimitMs = 15000;

    /// <summary>推流中这么久没有任何采集回调，就重建采集链。</summary>
    private const int CaptureSilenceLimitMs = 3000;

    /// <summary>重连退避（毫秒）：1/2/4/8/16 秒。</summary>
    private static readonly int[] BackoffMs = [1000, 2000, 4000, 8000, 16000];

    /// <summary>快速重试用完之后的慢速重试间隔。只对「曾经连上过」的设备生效。</summary>
    private const int SlowRetryMs = 30000;

    private readonly Func<bool, WasapiCaptureBase> _captureFactory;
    private readonly AppSettings _settings;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _healthTimer;

    /// <summary>用户每发起一次操作就换一个新的，旧的取消掉 —— 排在前面的后台恢复据此让路。</summary>
    private CancellationTokenSource _opCts = new();

    private RaopSession? _session;
    private int _sessionBufferFrames; // v2 档位标识，校准后与实际提前量分离
    private readonly WasapiAudioSourceProvider? _source;
    private volatile LatencyTuning? _tuning;
    private int _lastTarget;
    private RecentGuard? _recentGuard;
    private int EffectiveTarget => _tuning?.Target ?? _sessionBufferFrames;
    TuningView ILatencyCalibration.Tuning => Tuning;
    internal TuningView Tuning => _tuning?.View ?? TuningView.Default;
    public void CancelCalibration() => _tuning?.Cancel();
    public Task ResetCalibrationAsync() => SerializedAsync(() => Task.Run(() => _tuning?.Reset()));

    public Task CalibrateAsync(string? mic)
    {
        if (!_streaming || _tuning is not { } tuning || _session is not { } session || _device is not { } device)
            return Task.CompletedTask;
        bool audible = !_muted && _volume > 0;
        return tuning.Calibrate(device, session.ArrivalToRenderLatencyMs, audible, mic);
    }
    private long _sessionStartTick;
    private WasapiCaptureBase? _capture;
    private AudioPipeline? _pipeline;

    /// <summary>封包缓冲。采集线程独占。</summary>
    private readonly byte[] _packet = new byte[AudioPipeline.PacketBytes];

    /// <summary>采集线程唯一读的开关。false 时回调直接返回，不碰会话。</summary>
    private volatile bool _streaming;

    /// <summary>用户要不要推流。会话每次重新建好都按它决定是否接着推。</summary>
    private volatile bool _wantStreaming;

    /// <summary>用户主动断开了：任何后台恢复都不许再动。</summary>
    private volatile bool _userStopped;

    /// <summary>
    /// 上一次建会话是被「后来的用户操作」打断的（<see cref="BeginUserOperation"/> 取消了它的令牌），不是用户要断开。
    /// 打断它的那次操作做完自己的事要接着建（<see cref="ResumeInterruptedAsync"/>），否则再没有人建：
    /// 切档重建的那一秒里再点一次档位或停止推流，握手成功的会话被丢掉，界面永远停在「正在配对」、没有声音。
    /// 只在操作队列里读写。
    /// </summary>
    private bool _establishInterrupted;

    /// <summary>这台设备连上过。连上过的设备掉线后会一直慢速重试，没连上过的重试几次就放弃。</summary>
    private bool _everConnected;

    private int _recoveryPending;
    private int _captureRestartPending;
    private int _captureFaultsWithoutData;
    private bool _useFallbackCapture;
    private int _reconnects;

    // ---- 以下只在采集线程上读写（StartCapture 在起线程之前复位）----
    private long _captureStartTimestamp;
    private bool _aligned;
    private bool _refined;
    private double _settleRef;
    private long _settleRefTimestamp;
    private bool _leadEmaValid;
    private double _leadEma;
    private long _lastCorrectionTimestamp;
    private long _lastDriftTimestamp;

    /// <summary>
    /// PI 环的参照点 = 上一次按整包对齐<b>之后</b>实际落在的提前量。
    /// 整包对齐的分辨率是一个包（8 ms），对完总会剩下最多 ±4 ms 的零头；拿档位目标当参照的话，
    /// PI 环会把这点零头当误差、顶着限幅拧几十秒重采样比去追它（实测 10 秒就拧到了 +193 ppm）。
    /// 零头不值得追 —— 界面显示的本来就是实测值 —— PI 环只负责让它别再漂。
    /// </summary>
    private double _driftReference;
    private int _dropPackets;
    private long _dropDeadlineTimestamp;

    // ---- 采集线程写、别的线程读 ----
    private long _framesSent;
    private long _paddedPackets;
    private long _droppedPackets;
    private long _lastCallbackTick;
    private long _captureStartTick;
    private double _leadPublished = double.NaN;
    private long _streamStartTimestamp;
    private long _lastVolumeSetTick;
    private long _lastFaultLogTick;

    private SessionSnapshot _snapshot = new(SessionState.Idle, null, null, null, 0, 0);
    private DiscoveredDevice? _device;
    private int _volume;
    private bool _muted;

    /// <param name="captureFactory">
    /// 造一个还没 Start 的采集器。参数 true = 要「兼容后端」（进程 loopback 起不来时退回端点 loopback）。
    /// </param>
    public AirplayStreamController(
        Func<bool, WasapiCaptureBase> captureFactory, AppSettings settings, Action<string>? log = null,
        WasapiAudioSourceProvider? source = null)
    {
        _source = source;
        _captureFactory = captureFactory;
        _settings = settings;
        _log = log;
        _volume = settings.Volume;
        _muted = settings.Muted;
        _healthTimer = new Timer(OnHealthTick, null, 1000, 1000);
    }

    // ---------------------------------------------------------------- IStreamController

    public SessionSnapshot Snapshot => _snapshot;
    public DiscoveredDevice? CurrentDevice => _device;
    public int Volume => _volume;
    public bool IsMuted => _muted;
    public double VolumeDbfs => _muted ? RaopSession.PercentToDbfs(0) : RaopSession.PercentToDbfs(_volume);
    public int LatencyFrames => _settings.LatencyFrames;

    public event EventHandler<SessionSnapshot>? SnapshotChanged;
    public event EventHandler? VolumeChanged;

    public Task ConnectAsync(DiscoveredDevice device, CancellationToken ct = default)
    {
        CancellationToken token = BeginUserOperation();
        return SerializedAsync(async () =>
        {
            await TeardownAsync().ConfigureAwait(false);
            _userStopped = false;
            _wantStreaming = _settings.StreamOnConnect;
            _everConnected = false;
            _reconnects = 0;
            _useFallbackCapture = false;
            _device = device;
            await EstablishAsync(device, token).ConfigureAwait(false);
        });
    }

    public Task DisconnectAsync()
    {
        _userStopped = true;
        BeginUserOperation();
        return SerializedAsync(async () =>
        {
            _wantStreaming = false;
            _establishInterrupted = false;
            await TeardownAsync().ConfigureAwait(false);
            _device = null;
            Publish(SessionState.Idle, null, null);
        });
    }

    public Task StartStreamingAsync(CancellationToken ct = default)
    {
        CancellationToken token = BeginUserOperation();
        return SerializedAsync(async () =>
        {
            _wantStreaming = true;
            if (_streaming) return;
            RaopSession? session = _session;
            DiscoveredDevice? device = _device;
            if (device is null || _userStopped) return;

            // 推过包的会话不能接着用：时间轴停在了上次停流的地方，再发出去的每一帧都排在「过去」，
            // 设备全部丢弃 —— 界面显示推流中、实际没声音。老版本这里只打了一行警告就继续发。
            // 重建一次会话只要一秒左右，换来的是确定有声。
            if (session is null || session.State != RaopSessionState.Connected || session.Stats.PacketsSent > 0)
            {
                await TeardownAsync().ConfigureAwait(false);
                await EstablishAsync(device, token).ConfigureAwait(false);
                return;
            }

            await StartStreamingOnAsync(session).ConfigureAwait(false);
        });
    }

    public Task StopStreamingAsync()
    {
        CancellationToken token = BeginUserOperation();
        return SerializedAsync(async () =>
        {
            _wantStreaming = false;
            if (!_streaming)
            {
                // 没在推。但如果这次操作打断了正在建的会话，要接着把它建完（建好停在「已连接」）。
                await ResumeInterruptedAsync(token).ConfigureAwait(false);
                return;
            }
            await Task.Run(StopCapture).ConfigureAwait(false);
            if (_session is not null) Publish(SessionState.Connected, null, null);
        });
    }

    public Task SetVolumeAsync(int volume0To100)
    {
        if (volume0To100 <= 0) CancelCalibration();
        _volume = Math.Clamp(volume0To100, 0, 100);
        _settings.Volume = _volume;
        VolumeChanged?.Invoke(this, EventArgs.Empty);
        return SerializedAsync(() => Task.Run(SendVolume));
    }

    public Task SetMutedAsync(bool muted)
    {
        if (muted) CancelCalibration();
        _muted = muted;
        _settings.Muted = muted;
        VolumeChanged?.Invoke(this, EventArgs.Empty);
        return SerializedAsync(() => Task.Run(SendVolume));
    }

    /// <summary>
    /// 切延迟档。<b>必然是 TEARDOWN + 重建整个会话</b>（中断约 1 秒）。
    ///
    /// 判断「要不要重建」看的是<b>正在跑的会话</b>用的是哪一档，而不是设置里存的值。
    /// 老版本拿设置比：界面先把新档写进设置再调这里，于是这里永远看到「没变」直接返回 ——
    /// 切档从来没有生效过，只有下次重新连接才会用上新档位。
    /// </summary>
    public Task SetLatencyAsync(int frames)
    {
        CancellationToken token = BeginUserOperation();
        return SerializedAsync(async () =>
        {
            _settings.LatencyFrames = frames;
            DiscoveredDevice? device = _device;
            if (_session is null || device is null || _userStopped)
            {
                // 没有活着的会话：下次连接自然用新档。例外是这次操作打断了正在建的会话 —— 接着建，用的就是新档。
                await ResumeInterruptedAsync(token).ConfigureAwait(false);
                return;
            }
            if (_sessionBufferFrames == frames) return;

            _log?.Invoke(Msg.T($"切换延迟档：缓冲提前量 {FramesToMs(_sessionBufferFrames):F0} → {FramesToMs(frames):F0} ms，重建会话", $"Changing latency preset: buffer lead {FramesToMs(_sessionBufferFrames):F0} → {FramesToMs(frames):F0} ms, rebuilding the session"));
            await TeardownAsync().ConfigureAwait(false);
            await EstablishAsync(device, token).ConfigureAwait(false);
        });
    }

    public Task RetryAsync()
    {
        CancellationToken token = BeginUserOperation();
        return SerializedAsync(async () =>
        {
            DiscoveredDevice? device = _device;
            if (device is null) return;
            _userStopped = false;
            if (_settings.StreamOnConnect) _wantStreaming = true;
            await TeardownAsync().ConfigureAwait(false);
            await EstablishAsync(device, token).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// 音源变了（用户换了音源，或默认播放设备换了采样率）：只换采集器和管线，会话不动。
    /// 换的那几十毫秒里时间轴会落后，由提前量调节在重新对齐时补上。
    /// </summary>
    public Task RestartCaptureAsync(string reason) =>
        SerializedAsync(async () =>
        {
            RaopSession? session = _session;
            if (!_streaming || session is null) return;
            _log?.Invoke(Msg.T($"重建采集链：{reason}", $"Rebuilding the capture chain: {reason}"));
            try
            {
                await Task.Run(() =>
                {
                    StopCapture();
                    StartCapture(session);
                }).ConfigureAwait(false);
                Publish(SessionState.Streaming, null, null);
            }
            catch (Exception ex)
            {
                // 新音源起不来（比如选了还不支持的本地文件）。会话已经在推了、时间轴不能停着等，拆掉。
                _log?.Invoke(Msg.T($"换音源失败：{ex.Message}", $"Changing the source failed: {ex.Message}"));
                await TeardownAsync().ConfigureAwait(false);
                Publish(SessionState.Failed, null, Loc.F("S.Error.CaptureFailedFmt", ex.Message));
            }
        });

    /// <summary>**诊断专用**：掐断底层传输，用来验证断线自动重连。见 RaopSession 上的说明。</summary>
    public void SimulateConnectionLoss() => _session?.SimulateConnectionLoss();

    // ---------------------------------------------------------------- 连接与恢复

    /// <summary>
    /// 建会话，按 <see cref="_wantStreaming"/> 决定要不要接着推流。失败按退避重试；
    /// 调用方须持 <see cref="_gate"/>。<paramref name="token"/> 被取消（用户发起了别的操作）就安静退出。
    /// </summary>
    private async Task EstablishAsync(DiscoveredDevice device, CancellationToken token, bool recovering = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            _establishInterrupted = false;
            if (token.IsCancellationRequested || _userStopped) { MarkInterrupted(); return; }
            // 第一次连是「正在配对」；断线恢复和重试一律显示成「正在重连」
            //（重试的那一条在上一轮失败时已经发过了，这里不再盖掉它）。
            if (attempt == 0 && !recovering) Publish(SessionState.Pairing, Loc.T("S.State.Pairing"), null);

            int bufferFrames = _settings.LatencyFrames;
            RaopSession session = CreateSession(device, bufferFrames);
            Exception? failure = null;
            try
            {
                await Task.Run(session.Connect).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            if (failure is null && (token.IsCancellationRequested || _userStopped))
            {
                // 握手期间用户改了主意：这个会话没人要了
                DisposeSession(session);
                MarkInterrupted();
                return;
            }

            if (failure is null)
            {
                _session = session;
                _sessionBufferFrames = bufferFrames;
                _sessionStartTick = Environment.TickCount64;
                _everConnected = true;
                AdoptDeviceVolume(session);
                _log?.Invoke(Msg.T($"已连接 {device.Name}（档位标识 {bufferFrames} 帧）", $"Connected to {device.Name} (preset {bufferFrames} frames)"));

                if (_wantStreaming) await StartStreamingOnAsync(session).ConfigureAwait(false);
                else Publish(SessionState.Connected, null, null);
                return;
            }

            DisposeSession(session);
            _log?.Invoke(Msg.T($"连接失败：{failure.Message}", $"Connection failed: {failure.Message}"));

            bool fastLeft = attempt < _settings.ReconnectAttempts;
            bool mayRetry = !_userStopped && !token.IsCancellationRequested && _settings.AutoReconnect
                            && (fastLeft || _everConnected);
            if (!mayRetry)
            {
                if (!token.IsCancellationRequested && !_userStopped)
                    Publish(SessionState.Failed, null, Explain(failure, device));
                else MarkInterrupted();
                return;
            }

            int delay;
            if (fastLeft)
            {
                int next = attempt + 1;
                Publish(SessionState.Reconnecting,
                        Loc.F("S.State.ReconnectingFmt", next, _settings.ReconnectAttempts), null,
                        next, _settings.ReconnectAttempts);
                delay = BackoffMs[Math.Min(attempt, BackoffMs.Length - 1)];
            }
            else
            {
                // 快速重试用完了。设备可能在重启、在升级、或者路由器刚断电 —— 这些都会自己好。
                // 老版本到这里就亮红灯等用户来点，于是「早上起来发现没声音」。
                Publish(SessionState.Reconnecting, Loc.T("S.State.ReconnectingSlow"), null);
                delay = SlowRetryMs;
            }

            try { await Task.Delay(delay, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { MarkInterrupted(); return; }
        }
    }

    /// <summary>建会话的途中让路了。是用户要断开就到此为止；是被别的操作抢了先，记下来，由那次操作接着建。</summary>
    private void MarkInterrupted() => _establishInterrupted = !_userStopped;

    /// <summary>
    /// 这次用户操作打断了正在建的会话（见 <see cref="_establishInterrupted"/>）：接着建。
    /// 建的时候读的是当前设置，所以用的是最新的延迟档；建好后按 <see cref="_wantStreaming"/> 决定推不推。
    /// </summary>
    private Task ResumeInterruptedAsync(CancellationToken token)
    {
        if (!_establishInterrupted) return Task.CompletedTask;
        DiscoveredDevice? device = _device;
        if (_session is not null || device is null || _userStopped)
        {
            _establishInterrupted = false;
            return Task.CompletedTask;
        }
        _log?.Invoke(Msg.T("上一次建立会话被新的操作打断，接着建", "The previous connection attempt was interrupted by a new action, continuing"));
        return EstablishAsync(device, token, recovering: true);
    }

    private RaopSession CreateSession(DiscoveredDevice device, int bufferFrames)
    {
        // 提前量 ≥ 11025：直接当 latency 声明（老行为，验证过到 88200）。
        // 更低：latency 停在 11025，差额靠把锚点往过去挪。两种情况都再多留一段起流余量。
        long declared = Math.Max(bufferFrames, DeclaredLatencyFrames);
        long advance = declared - bufferFrames - StartupAllowanceFrames;

        var session = new RaopSession(new RaopSessionOptions
        {
            Host = device.Address.ToString(),
            Port = device.Port,
            DeviceName = string.IsNullOrWhiteSpace(_settings.LocalDeviceName)
                ? Environment.MachineName
                : _settings.LocalDeviceName!,
            Latency = declared,
            AnchorAdvanceFrames = advance,
            // 服务器证明对不上说明双方算出的 K 不同，后面每一帧都会是乱码。
            // 这是唯一能在配对期就暴露密钥错误的检查点，必须中止而不是只记日志。
            AbortOnServerProofMismatch = true,
            Log = _log,
        });
        session.StateChanged += OnSessionStateChanged;
        session.DeviceEventReceived += OnDeviceEvent;
        return session;
    }

    private void DisposeSession(RaopSession session)
    {
        session.StateChanged -= OnSessionStateChanged;
        session.DeviceEventReceived -= OnDeviceEvent;
        try { session.Dispose(); } catch { /* 拆链失败不该盖住真正的错误 */ }
    }

    private async Task StartStreamingOnAsync(RaopSession session)
    {
        try
        {
            await Task.Run(() => StartCapture(session)).ConfigureAwait(false);
            Publish(SessionState.Streaming, null, null);
        }
        catch (Exception ex)
        {
            // 采集器造不出来（没选音源、选的是本地文件……）。会话留着没有意义：它已经锚定过了。
            _log?.Invoke(Msg.T($"开始推流失败：{ex.Message}", $"Streaming failed to start: {ex.Message}"));
            await TeardownAsync().ConfigureAwait(false);
            Publish(SessionState.Failed, null, Loc.F("S.Error.CaptureFailedFmt", ex.Message));
        }
    }

    /// <summary>
    /// 把异常翻译成「必须给出下一步动作」的话术（ui-spec 第 5 节）。
    /// 光说"连接失败"对用户毫无用处 —— 三种最常见的原因各有各的解法。
    /// </summary>
    private static string Explain(Exception ex, DiscoveredDevice device)
    {
        string message = ex.Message;

        if (device.HomeMembersOnly || message.Contains("Authentication", StringComparison.OrdinalIgnoreCase))
            return Loc.T("S.Error.HomeMembersOnly");
        if (device.RequiresPassword)
            return Loc.T("S.Error.PasswordRequired");
        if (message.Contains("Busy", StringComparison.OrdinalIgnoreCase))
            return Loc.T("S.Error.Preempted");
        return Loc.F("S.Error.ConnectFailedFmt", message.TrimEnd('.', '。', ' '));    // 系统的报错自带句号，模板里还有一个
    }

    private void OnSessionStateChanged(object? sender, RaopStateChangedEventArgs e)
    {
        // 会话自己掉了（网络断、被别的设备接管、接收端 TEARDOWN）。
        if (e.State is not (RaopSessionState.Error or RaopSessionState.Closed)) return;
        if (!ReferenceEquals(sender, _session)) return;      // 已经被换掉的旧会话
        ScheduleRecovery(e.Message ?? Msg.T("会话已关闭", "session closed"));
    }

    /// <summary>
    /// 排一次恢复：拆掉当前会话、重新建、按 <see cref="_wantStreaming"/> 接着推。
    /// 可从任意线程调用；已经排着一个就不重复排。
    /// </summary>
    private void ScheduleRecovery(string reason)
    {
        if (_userStopped || _device is null) return;
        if (Interlocked.Exchange(ref _recoveryPending, 1) == 1) return;
        CancellationToken token = Volatile.Read(ref _opCts).Token;

        _ = SerializedAsync(async () =>
        {
            Interlocked.Exchange(ref _recoveryPending, 0);
            DiscoveredDevice? device = _device;
            if (token.IsCancellationRequested || _userStopped || device is null) return;
            if (_snapshot.State is SessionState.Idle or SessionState.Failed) return;

            _reconnects++;
            _log?.Invoke(Msg.T($"链路中断（{reason}），第 {_reconnects} 次恢复", $"Link lost ({reason}), recovery attempt {_reconnects}"));
            // 先把状态改掉再拆：拆会话要一点时间，这段时间界面不能还亮着「推流中」。
            Publish(SessionState.Reconnecting,
                    Loc.F("S.State.ReconnectingFmt", 1, Math.Max(1, _settings.ReconnectAttempts)), null,
                    1, Math.Max(1, _settings.ReconnectAttempts));
            await TeardownAsync().ConfigureAwait(false);
            await EstablishAsync(device, token, recovering: true).ConfigureAwait(false);
            if (_streaming) _log?.Invoke(Msg.T("恢复后已自动接着推流", "Recovered, streaming resumed"));
        });
    }

    // ---------------------------------------------------------------- 采集与推流

    private void StartCapture(RaopSession session)
    {
        WasapiCaptureBase capture = _captureFactory(_useFallbackCapture);

        // 管线要按**采集的实际格式**建。采集侧按端点原生率采（不让 WASAPI 的 AUTOCONVERTPCM
        // 替我们转），重采样交给我们自己的 Kaiser 窗多相实现（阻带 −100 dB）。
        var pipeline = new AudioPipeline(new AudioPipelineOptions
        {
            InputSampleRate = capture.Format.SampleRate,
            InputChannels = capture.Format.Channels,
            Dither = _settings.Dither switch
            {
                Contracts.DitherMode.Off => DitherProfile.Off,
                Contracts.DitherMode.TpdfOnly => DitherProfile.TpdfOnly,
                _ => DitherProfile.TpdfNoiseShaped,
            },
            // 被控量是提前量误差，目标取**半个包**（176 帧）：我们一次发一整包，
            // 发完那一刻管线里还剩 0…352 帧没凑够一包，均值就是 176。
            TargetQueueFrames = AudioPipeline.FramesPerPacket / 2.0,
            AutoDrift = false,
            DriftWindowSec = 60.0,
            // 推送直发下队列永远是「写进去立刻读光」，管线自己的溢出兜底只会误伤：
            // 一次写进来的块稍大（补零块、启动积压）它就丢掉队列里那不到一包的真实音频。
            // 提前量的大偏差由本类按整包补/丢，这里把门限顶到环的容量。
            RingCapacityFrames = 32768,
            OverflowThresholdFrames = 32768,
        });

        _pipeline = pipeline;
        _capture = capture;
        if (_source is not null && _device is { } device)
        {
            _tuning = new LatencyTuning(
                () => LatencyProfiles.Key(device, _source, capture.BackendName, capture.Format.SampleRate),
                _sessionBufferFrames, capture.ExtraCaptureLatencyMs, ReadDiagnostics, _log, _recentGuard);
        }
        _lastTarget = EffectiveTarget;

        _aligned = false;
        _refined = false;
        _settleRefTimestamp = 0;
        _leadEmaValid = false;
        _leadEma = 0;
        _dropPackets = 0;
        _lastCorrectionTimestamp = 0;
        _lastDriftTimestamp = 0;
        Volatile.Write(ref _leadPublished, double.NaN);
        Interlocked.Exchange(ref _framesSent, 0);
        _captureFaultsWithoutData = 0;

        capture.DataAvailable += OnCaptured;
        capture.Faulted += OnCaptureFaulted;
        capture.StreamRestarted += OnCaptureStreamRestarted;

        // 顺序要紧：先让会话把时间轴锚到此刻并发出首个 sync 包，再开采集。
        // 换采集器（会话已经在推）时不重锚 —— 时间轴照旧往前走，空洞由对齐补上。
        if (session.State == RaopSessionState.Connected)
        {
            session.BeginStreaming(_lastTarget - _sessionBufferFrames);
            _streamStartTimestamp = Stopwatch.GetTimestamp();
        }

        long now = Environment.TickCount64;
        Interlocked.Exchange(ref _captureStartTick, now);
        Interlocked.Exchange(ref _lastCallbackTick, now);
        _captureStartTimestamp = Stopwatch.GetTimestamp();
        _streaming = true;
        capture.Start();

        _log?.Invoke(Msg.T($"开始推流：{capture.BackendName} {capture.Format}，生效提前量 {FramesToMs(_lastTarget):F0} ms", $"Streaming started: {capture.BackendName} {capture.Format}, effective lead {FramesToMs(_lastTarget):F0} ms"));
    }

    private void StopCapture()
    {
        _streaming = false;
        if (_tuning is { } tuning) _recentGuard = tuning.Close();
        _tuning = null;

        WasapiCaptureBase? capture = _capture;
        _capture = null;
        if (capture is not null)
        {
            capture.DataAvailable -= OnCaptured;
            capture.Faulted -= OnCaptureFaulted;
            capture.StreamRestarted -= OnCaptureStreamRestarted;
            try { capture.Stop(); } catch { /* 停采集失败不该拦住后面的拆链 */ }
            capture.Dispose();
        }

        _pipeline = null;
        Volatile.Write(ref _leadPublished, double.NaN);

        // 这里以前有一步「流尾补零到 latency 帧」。去掉了：它在停流/切档/断开之前先往网络上
        // 灌一口气的静音包（低延迟档下这些包全是过期的），而停下来的会话我们反正不再复用。
    }

    /// <summary>
    /// 采集线程回调。<b>这条路径上不许分配、不许取锁、不许做任何可能阻塞的事。</b>
    /// 引擎周期只有 10 ms，顶穿了就是可闻的断续。
    /// </summary>
    private void OnCaptured(ReadOnlySpan<float> interleaved, in CapturedAudioInfo info)
    {
        if (!_streaming) return;
        AudioPipeline? pipeline = _pipeline;
        RaopSession? session = _session;
        if (pipeline is null || session is null) return;

        Volatile.Write(ref _lastCallbackTick, Environment.TickCount64);
        pipeline.Write(interleaved, info.FrameCount);

        // 前馈：用设备时钟做最小二乘率估计。DevicePosition 的计数速率是端点混音率，
        // 不是 44100 —— 拿错分母会得到一个天大的假 ε（采集层的注释里有实测数字）。
        if (info.IsDevicePositionUsable)
            pipeline.Drift.PushClockSample((ulong)info.Qpc100ns, info.DevicePosition);

        try
        {
            while (pipeline.TryReadPacket(_packet))
            {
                if (_dropPackets > 0 && ShouldDropNow())
                {
                    _dropPackets--;
                    _leadEma -= AudioPipeline.FramesPerPacket;
                    Interlocked.Increment(ref _droppedPackets);
                    continue;
                }
                if (_tuning?.Scan is { BlockingAudio: true } scan)
                    scan.Fill(_packet, session.ScheduledLeadFrames ?? 0);
                session.SendPcm(_packet);
                Interlocked.Add(ref _framesSent, AudioPipeline.FramesPerPacket);
            }

            RegulateLead(session, pipeline);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // 会话正在被拆（恢复/切档与采集线程擦肩而过）。这一块丢掉即可，
            // 不能让异常冒回采集泵 —— 它会当成采集故障去重建整条采集链。
        }
    }

    /// <summary>
    /// 要丢的包优先挑静音的丢（听不出来）；等了 3 秒还没有静音包就不挑了 ——
    /// 延迟一直比目标大，比一次几十毫秒的跳变更让人难受。
    /// </summary>
    private bool ShouldDropNow()
    {
        if (Stopwatch.GetTimestamp() >= _dropDeadlineTimestamp) return true;

        // s16 大端。抖动噪声在 ±2 LSB 以内，超过就算有声。
        ReadOnlySpan<byte> p = _packet;
        for (int i = 0; i < p.Length; i += 2)
        {
            int v = (short)((p[i] << 8) | p[i + 1]);
            if (v is > 3 or < -3) return false;
        }
        return true;
    }

    /// <summary>
    /// 提前量调节：起流对齐一次；之后大偏差按整包补/丢，小偏差走 PI 环微调重采样比。
    /// 在采集线程上、每次回调发完包之后调用。
    /// </summary>
    private void RegulateLead(RaopSession session, AudioPipeline pipeline)
    {
        if (session.ScheduledLeadFrames is not { } lead) return;
        long now = Stopwatch.GetTimestamp();
        int target = EffectiveTarget;
        bool retarget = target != _lastTarget;
        _lastTarget = target;
        if (retarget) _dropPackets = 0;

        if (!_leadEmaValid)
        {
            _leadEma = lead;
            _leadEmaValid = true;
        }
        else
        {
            _leadEma += LeadEmaAlpha * (lead - _leadEma);
        }

        if (!_aligned)
        {
            // 等采集稳定下来再对齐：WASAPI 的启动积压不是一次回调就交付完的。
            double sinceStart = Stopwatch.GetElapsedTime(_captureStartTimestamp, now).TotalSeconds;
            if (sinceStart < SettleSeconds || Interlocked.Read(ref _framesSent) == 0)
            {
                _settleRefTimestamp = 0;
                return;
            }
            if (sinceStart < MaxSettleSeconds)
            {
                if (_settleRefTimestamp == 0 || Math.Abs(_leadEma - _settleRef) > StableBandFrames)
                {
                    // 还在动：以现在的值为新基准重新计时
                    _settleRef = _leadEma;
                    _settleRefTimestamp = now;
                    return;
                }
                if (Stopwatch.GetElapsedTime(_settleRefTimestamp, now).TotalSeconds < StableSeconds) return;
            }

            double measured = _leadEma;
            int corrected = Correct(session, target, now, dropImmediately: true);
            _aligned = true;
            _refined = false;
            _lastDriftTimestamp = now;
            _driftReference = measured + corrected * (double)AudioPipeline.FramesPerPacket;
            pipeline.Drift.Prime(pipeline.Drift.TargetFrames);
            _log?.Invoke(Msg.T($"起流对齐：实测提前量 {FramesToMs(measured):F0} ms，", $"Start alignment: measured lead {FramesToMs(measured):F0} ms, ")
                         + Msg.T($"目标 {FramesToMs(target):F0} ms，", $"target {FramesToMs(target):F0} ms, ")
                         + (corrected == 0 ? Msg.T("不用调", "no change needed") : corrected > 0 ? Msg.T($"补 {corrected} 包静音", $"added {corrected} silent packets") : Msg.T($"丢 {-corrected} 包", $"dropped {-corrected} packets")));
            Volatile.Write(ref _leadPublished, _leadEma);
            return;
        }

        Volatile.Write(ref _leadPublished, _leadEma);

        double error = _leadEma - target;
        if (!retarget && _dropPackets == 0 && Math.Abs(error) < CorrectThresholdFrames)
            _tuning?.Scan?.ObserveRaw(FramesToMs(target - lead));

        // 校准过程只改变实际提前量。时间轴和会话保持不变，探测时补/丢的都是测试间隙的静音。
        // 运行中的小步调节也可能不到 3 包，不能被平时的纠偏死区吞掉。
        if (retarget)
        {
            int changed = Correct(session, target, now, dropImmediately: _tuning?.Scan?.BlockingAudio == true);
            _driftReference = target + error + changed * (double)AudioPipeline.FramesPerPacket;
            pipeline.Drift.Prime(pipeline.Drift.TargetFrames);
            _lastDriftTimestamp = now;
            _refined = false;
            return;
        }

        // 短音测量窗口内不做可推迟的小修正，否则控制器自己补丢包会被误当成断音。
        if (!_refined && _tuning?.Scan?.BlockingAudio != true && _dropPackets == 0
            && Stopwatch.GetElapsedTime(_lastCorrectionTimestamp, now).TotalSeconds >= RefineSeconds)
        {
            _refined = true;
            int refine = Math.Abs(error) > RefineThresholdFrames
                ? Correct(session, target, now, dropImmediately: false)
                : 0;
            // 不管动没动包，都把 PI 环的基准重新钉在「现在稳下来的这个值」上：0.35 秒那次量到的
            // 可能偏了几毫秒，让环去追一个量错的基准只会白白把重采样比拉偏上百 ppm。
            _driftReference = target + error + refine * (double)AudioPipeline.FramesPerPacket;
            pipeline.Drift.Prime(pipeline.Drift.TargetFrames);
            _lastDriftTimestamp = now;
            if (refine != 0)
            {
                _log?.Invoke(Msg.T($"起流复核：提前量稳在 {FramesToMs(target + error):F0} ms，离目标差 {FramesToMs(error):F0} ms，", $"Start check: lead settled at {FramesToMs(target + error):F0} ms, {FramesToMs(error):F0} ms off target, ")
                             + (refine > 0 ? Msg.T($"补 {refine} 包静音", $"added {refine} silent packets") : Msg.T($"丢 {-refine} 包", $"dropped {-refine} packets")));
                return;
            }
        }

        if (Math.Abs(error) > CorrectThresholdFrames && _dropPackets == 0
            && Stopwatch.GetElapsedTime(_lastCorrectionTimestamp, now).TotalSeconds > CorrectHoldoffSeconds)
        {
            if (error < -RebuildDeficitFrames)
            {
                // 落后一秒以上：电脑睡过、或采集线程被卡了很久。补几百个静音包没有意义，重建。
                ScheduleRecovery(Msg.T($"时间轴落后 {FramesToMs(-error):F0} ms", $"timeline {FramesToMs(-error):F0} ms behind"));
                _lastCorrectionTimestamp = now;
                return;
            }

            int corrected = Correct(session, target, now, dropImmediately: false);
            if (corrected != 0)
            {
                _driftReference = target + error + corrected * (double)AudioPipeline.FramesPerPacket;
                pipeline.Drift.Prime(pipeline.Drift.TargetFrames);
                _lastDriftTimestamp = now;
                _log?.Invoke(Msg.T($"提前量偏了 {FramesToMs(error):F0} ms，", $"Lead off by {FramesToMs(error):F0} ms, ")
                             + (corrected > 0 ? Msg.T($"补 {corrected} 包静音", $"added {corrected} silent packets") : Msg.T($"丢 {-corrected} 包", $"dropped {-corrected} packets")) + Msg.T("拉回目标", " to return to target"));
            }
            return;
        }

        // 小偏差：PI 环。带宽约 200 秒，5 Hz 更新足够。还有包等着丢的时候先不跑 ——
        // 那段时间的偏差是已知的、马上会消掉的，别让积分器把它吃进去。
        if (_dropPackets > 0) return;
        double dt = Stopwatch.GetElapsedTime(_lastDriftTimestamp, now).TotalSeconds;
        if (dt < 0.2) return;
        _lastDriftTimestamp = now;
        pipeline.SetTrimPpm(pipeline.Drift.Update(lead - _driftReference + pipeline.Drift.TargetFrames, dt));
    }

    /// <summary>
    /// 按整包把提前量拉到目标。返回补的包数（负数 = 安排丢这么多包）。
    /// <paramref name="dropImmediately"/>：要丢的包立刻丢（起流对齐，反正刚开始）；
    /// 否则先等静音包，最多等 3 秒（见 <see cref="ShouldDropNow"/>）。
    /// </summary>
    private int Correct(RaopSession session, double target, long now, bool dropImmediately)
    {
        int packets = (int)Math.Round((target - _leadEma) / AudioPipeline.FramesPerPacket);
        if (packets > 0)
        {
            session.SendSilence(packets);
            _leadEma += packets * (double)AudioPipeline.FramesPerPacket;
            Interlocked.Add(ref _paddedPackets, packets);
        }
        else if (packets < 0)
        {
            _dropPackets = -packets;
            _dropDeadlineTimestamp = dropImmediately ? now : now + 3 * Stopwatch.Frequency;
        }
        _lastCorrectionTimestamp = now;
        return packets;
    }

    private void OnCaptureFaulted(Exception ex)
    {
        // 采集层自己会退避重建（设备切换、被独占、音频服务重启都走这条路），所以这里**不停流**。
        // 老版本一收到 Faulted 就把推流整个停掉并亮红灯，而那多半只是切了一下默认设备。
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastFaultLogTick) > 2000)
        {
            Interlocked.Exchange(ref _lastFaultLogTick, now);
            _log?.Invoke(Msg.T($"采集出错（会自动重试）：{ex.Message}", $"Capture error (retrying automatically): {ex.Message}"));
        }

        // 一帧都没采到就连着出错：这个后端在这台机器上起不来。有兼容后端就换过去。
        if (Interlocked.Read(ref _framesSent) != 0) return;
        if (Interlocked.Increment(ref _captureFaultsWithoutData) < 3 || _useFallbackCapture) return;
        _useFallbackCapture = true;
        RequestCaptureRestart(Msg.T("当前采集方式起不来，改用兼容方式", "the current capture method did not start, using the compatible one"));
    }

    /// <summary>采集层重建了一次会话（在采集线程上触发）：空洞有多大不知道，重新对齐一次。</summary>
    private void OnCaptureStreamRestarted()
    {
        _aligned = false;
        _refined = false;
        _settleRefTimestamp = 0;
        _leadEmaValid = false;
        _captureStartTimestamp = Stopwatch.GetTimestamp();
        _tuning?.Cancel();
        _log?.Invoke(Msg.T("采集链已自动重建（音频设备变了）", "Capture chain rebuilt automatically (audio device changed)"));
    }

    private void RequestCaptureRestart(string reason)
    {
        if (Interlocked.Exchange(ref _captureRestartPending, 1) == 1) return;
        _ = RestartCaptureAsync(reason).ContinueWith(
            _ => Interlocked.Exchange(ref _captureRestartPending, 0), TaskScheduler.Default);
    }

    /// <summary>
    /// 每秒一次的体检。两件事协议和采集层自己发现不了：
    /// <list type="bullet">
    /// <item>设备不再来对表了。RTSP 那条 TCP 和事件通道都还活着、feedback 照常成功，但设备其实
    ///   已经不播我们的流（它稳态每 2.57 秒必来问一次时间）。这就是「显示推流中但没声音」。</item>
    /// <item>采集线程不出数了（卡在某个 COM 调用里）。</item>
    /// </list>
    /// </summary>
    private void OnHealthTick(object? state)
    {
        if (!_streaming || _userStopped) return;
        RaopSession? session = _session;
        if (session is null) return;
        long now = Environment.TickCount64;

        _tuning?.Tick(now);
        if (now - Interlocked.Read(ref _lastCallbackTick) > CaptureSilenceLimitMs
            && now - Interlocked.Read(ref _captureStartTick) > CaptureSilenceLimitMs)
        {
            Interlocked.Exchange(ref _lastCallbackTick, now);   // 别每秒都触发
            RequestCaptureRestart(Msg.T($"{CaptureSilenceLimitMs / 1000} 秒没有采集到数据", $"no audio captured for {CaptureSilenceLimitMs / 1000} s"));
            return;
        }

        // 只在「设备问过、后来不问了」时才判定：从头到尾一次都不问的接收端（用别的对时方式）不算。
        if (now - _sessionStartTick > TimingSilenceLimitMs + 5000
            && session.TimingRequestAgeMs is { } timingAge && timingAge > TimingSilenceLimitMs)
        {
            ScheduleRecovery(Msg.T($"设备 {TimingSilenceLimitMs / 1000} 秒没有来对表", $"no clock sync from the device for {TimingSilenceLimitMs / 1000} s"));
        }
    }

    // ---------------------------------------------------------------- 音量

    /// <summary>
    /// 刚连上时对齐音量。没静音：跟随设备现值（不替用户改他家音箱的音量）。
    /// 静音：把静音真的发下去 —— 老版本只恢复了界面上的静音图标，设备照响。
    /// </summary>
    private void AdoptDeviceVolume(RaopSession session)
    {
        if (_muted)
        {
            SendVolume();
            return;
        }

        // 设备上报的是 dBFS（不是 0..1 的比例）。−30 以下（含静音的 −144）一律当 0%。
        if (session.InitialVolumeDbfs is { } dbfs)
        {
            _volume = RaopSession.DbfsToPercent(dbfs);
            _settings.Volume = _volume;
            VolumeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>设备推来状态更新：有人在别处（Siri、触摸、家庭 App）改了音量，界面跟着变。</summary>
    private void OnDeviceEvent(object? sender, DeviceEventArgs e)
    {
        if (sender is not RaopSession session || !ReferenceEquals(session, _session)) return;
        if (_muted || session.CurrentDeviceVolumeDbfs is not { } dbfs) return;
        // 我们自己刚设过音量：这是设备的回声，而且可能比滑条慢半拍，照单全收会把滑条拽回去。
        if (Environment.TickCount64 - Interlocked.Read(ref _lastVolumeSetTick) < 2000) return;

        int percent = RaopSession.DbfsToPercent(dbfs);
        if (percent == _volume) return;
        _volume = percent;
        _settings.Volume = percent;
        _log?.Invoke(Msg.T($"设备音量被改成 {percent}%，界面跟随", $"Device volume changed to {percent}%, UI updated"));
        VolumeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SendVolume()
    {
        RaopSession? session = _session;
        if (session is null) return;
        Interlocked.Exchange(ref _lastVolumeSetTick, Environment.TickCount64);
        try
        {
            session.SetVolume(_muted ? 0 : _volume);
        }
        catch (Exception ex)
        {
            _log?.Invoke(Msg.T($"设置音量失败：{ex.Message}", $"Setting the volume failed: {ex.Message}"));
        }
    }

    // ---------------------------------------------------------------- 杂务

    private async Task TeardownAsync()
    {
        await Task.Run(() =>
        {
            StopCapture();

            RaopSession? session = _session;
            _session = null;
            if (session is not null) DisposeSession(session);
        }).ConfigureAwait(false);
    }

    private void Publish(SessionState state, string? detail, string? error,
                         int attempt = 0, int max = 0)
    {
        _snapshot = new SessionSnapshot(state, _device?.Id, detail, error, attempt, max);
        SnapshotChanged?.Invoke(this, _snapshot);
    }

    /// <summary>
    /// 用户发起了一次新操作：换一个新的取消令牌，并把旧的取消掉。排在操作队列里的后台恢复
    /// （重连、退避等待）拿的是旧令牌，会立刻让路。
    /// </summary>
    private CancellationToken BeginUserOperation()
    {
        var fresh = new CancellationTokenSource();
        CancellationTokenSource old = Interlocked.Exchange(ref _opCts, fresh);
        try { old.Cancel(); } catch (ObjectDisposedException) { }
        // 旧的不 Dispose：还握着它令牌的操作可能正要注册回调。交给 GC。
        return fresh.Token;
    }

    /// <summary>
    /// 所有控制操作串行化。契约要求"从 UI 线程调用必须立刻返回" ——
    /// <see cref="SemaphoreSlim.WaitAsync()"/> 不阻塞，第一个 await 就把控制权交还调用方。
    /// </summary>
    private async Task SerializedAsync(Func<Task> action)
    {
        try { await _gate.WaitAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }          // 应用正在退出
        try { await action().ConfigureAwait(false); }
        catch (Exception ex)
        {
            // 契约：失败不抛给 UI，走快照推 Failed + 话术。
            _log?.Invoke(Msg.T($"控制操作失败：{ex}", $"Control action failed: {ex}"));
            Publish(SessionState.Failed, null, Loc.F("S.Error.ConnectFailedFmt", ex.Message));
        }
        finally
        {
            try { _gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private static double FramesToMs(double frames) => frames * 1000.0 / DriftController.FsOut;

    // ---------------------------------------------------------------- 给 UI 的数据源

    /// <summary>电平表数据源。拉模型，UI 每个合成帧调一次，读它不产生任何堆分配。</summary>
    public LevelSample ReadLevel() =>
        _pipeline is { } p && _streaming
            ? Convert(p.Meter.Read())
            : LevelSample.Silence;

    /// <summary>
    /// 用**峰值保持**而不是瞬时峰值喂 UI：电平表 60fps 刷新而音频块 ~86Hz 到达，
    /// 直接读瞬时峰值会漏掉两帧之间的尖峰，表现为表针抖而不满。
    /// </summary>
    private static LevelSample Convert(in LevelSnapshot level) =>
        new(level.PeakHoldLeft, level.RmsLeft, level.PeakHoldRight, level.RmsRight);

    /// <summary>诊断面板数据（1 Hz 拉取）。界面上的「当前延迟」也从这里来。</summary>
    public DiagnosticsSnapshot ReadDiagnostics()
    {
        RaopSession? session = _session;
        AudioPipeline? pipeline = _pipeline;
        WasapiCaptureBase? capture = _capture;
        AudioSenderStats stats = session?.Stats ?? default;

        double trimPpm = pipeline?.Drift.TrimPpm ?? 0;
        double inputRate = capture?.Format.SampleRate ?? 44100;
        double ratio = 44100.0 / inputRate * (1.0 + trimPpm / 1e6);

        double lead = Volatile.Read(ref _leadPublished);
        bool live = _streaming && session is not null && !double.IsNaN(lead);
        double targetMs = session is null ? FramesToMs(_settings.LatencyFrames) : FramesToMs(EffectiveTarget);
        double actualMs = live ? FramesToMs(lead) : 0;

        return new DiagnosticsSnapshot(
            Elapsed: _streaming ? Stopwatch.GetElapsedTime(_streamStartTimestamp) : TimeSpan.Zero,
            PacketsSent: stats.PacketsSent,
            FramesSent: stats.FramesSent,
            RetransmitRequests: (int)stats.RetransmitRequests,
            RetransmitAnswered: (int)stats.RetransmitPacketsSent,
            QueueTargetMs: (int)Math.Round(targetMs),
            QueueActualMs: (int)Math.Round(actualMs),
            ClockDriftPpm: trimPpm,
            ResampleRatio: ratio,
            RtspRoundTripMs: (int)Math.Round(session?.LastFeedbackRttMs ?? 0),
            SessionKeyEstablished: session is not null,
            ReceiverAgent: _device?.Firmware,
            ReceiverModel: _device?.Model,
            BufferActualMs: actualMs,
            BufferTargetMs: targetMs,
            EstimatedLatencyMs: live
                ? (int)Math.Round(actualMs + LatencyPresets.FixedOverheadMs + (capture?.ExtraCaptureLatencyMs ?? 0))
                : 0,
            PaddedPackets: Interlocked.Read(ref _paddedPackets),
            DroppedPackets: Interlocked.Read(ref _droppedPackets),
            CaptureDiscontinuities: capture?.Statistics.Discontinuities ?? 0,
            CaptureRebuilds: capture?.Statistics.Rebuilds ?? 0,
            SendErrors: stats.SendErrors,
            TimingAgeMs: session?.TimingRequestAgeMs ?? -1,
            CaptureBackend: capture is WasapiLoopbackCapture { CompensatesEndpointVolume: true, CompensationDb: > 0.05f } lb
                ? FormattableString.Invariant($"{lb.BackendName} +{lb.CompensationDb:F1} dB")
                : capture?.BackendName,
            Reconnects: _reconnects);
    }

    public void Dispose()
    {
        _userStopped = true;
        BeginUserOperation();
        _healthTimer.Dispose();
        try
        {
            // 等排在前面的操作让路（它们看到取消会很快退出），再同步拆链。
            if (_gate.Wait(3000))
            {
                try { TeardownAsync().GetAwaiter().GetResult(); }
                finally { _gate.Release(); }
            }
            else
            {
                TeardownAsync().GetAwaiter().GetResult();
            }
        }
        catch { /* 退出路径，尽力而为 */ }
        _gate.Dispose();
    }
}

using HomePodCast.App.Contracts;
using HomePodCast.App.Services;
using HomePodCast.App.Localization;

namespace HomePodCast.App.DesignTime;

/// <summary>
/// 假的会话控制器：把 ui-spec 第 5 节的状态机整条走一遍，让界面上的
/// 状态点、话术、按钮可用性都能在没有协议栈的情况下被看见。
///
/// 连接流程：Idle → Pairing（800ms）→ Connected。开始推流后 45 秒
/// 故意掉一次线走 Reconnecting → Streaming，用来验证重连文案与橙点。
/// </summary>
public sealed class DesignTimeStreamController : IStreamController, ILatencyCalibration, IDisposable
{
    // 演示和界面自检只走模拟数据。没有麦克风、网络或配置文件访问。
    private TuningView _view = TuningView.Default;
    private CancellationTokenSource? _demoScan;
    TuningView ILatencyCalibration.Tuning => _view;
    public void CancelCalibration() => _demoScan?.Cancel();
    public Task ResetCalibrationAsync()
    {
        _view = TuningView.Default;
        return Task.CompletedTask;
    }
    public async Task CalibrateAsync(string? mic)
    {
        using var stop = new CancellationTokenSource();
        _demoScan = stop;
        var previous = _view;
        _view = previous with { Running = true, Phase = "Search", Testing = -144 };
        try
        {
            await Task.Delay(1200, stop.Token);
            var plan = LatencyPlan.Combine(-144, 87, new(9, 0, true), 5, 5, 0, 0);
            _view = TuningView.Default with { Plan = plan };
        }
        catch (OperationCanceledException) { _view = previous; }
        finally { _demoScan = null; }
    }
    private readonly System.Threading.Timer _timer;
    private SessionSnapshot _snapshot = new(SessionState.Idle, null, null, null, 0, 5);
    private DateTime _streamStart = DateTime.MaxValue;
    private bool _dropSimulated;

    public DesignTimeStreamController()
    {
        _timer = new System.Threading.Timer(Tick, null, 1000, 1000);
    }

    public SessionSnapshot Snapshot => _snapshot;
    public DiscoveredDevice? CurrentDevice { get; private set; }
    public int Volume { get; private set; } = 33;
    public bool IsMuted { get; private set; }

    /// <summary>
    /// AirPlay 的音量域是 -30…0 dB，静音是 -144。这里用线性映射只为演示，
    /// 真实现要按接收端 <c>/info</c> 回报的范围来算。
    /// </summary>
    public double VolumeDbfs => IsMuted ? -144 : -30 + Volume * 0.30;

    public int LatencyFrames { get; private set; } = LatencyPresets.Balanced.Frames;

    public event EventHandler<SessionSnapshot>? SnapshotChanged;
    public event EventHandler? VolumeChanged;

    private void Push(SessionState state, string? detail = null, string? error = null, int attempt = 0)
    {
        if (state != SessionState.Streaming) CancelCalibration();
        _snapshot = new SessionSnapshot(state, CurrentDevice?.Id, detail, error, attempt, 5);
        SnapshotChanged?.Invoke(this, _snapshot);
    }

    /// <summary>
    /// 连上就接着开始推流（真控制器在 <c>StreamOnConnect</c> 设置打开时就是这样，而那是出厂默认）。
    /// 默认关，保持这个假实现原来的行为；<c>--ui-demo</c> 会打开它，让演示走的流程和真程序一致。
    /// </summary>
    public bool StreamOnConnect { get; set; }

    public async Task ConnectAsync(DiscoveredDevice device, CancellationToken ct = default)
    {
        CurrentDevice = device;
        Push(SessionState.Pairing, Loc.T("S.State.Pairing"));
        await Task.Delay(800, ct).ConfigureAwait(true);
        Push(SessionState.Connected, Loc.T("S.State.Connected"));
        if (!StreamOnConnect) return;
        await Task.Delay(400, ct).ConfigureAwait(true);
        if (CurrentDevice is not null && _snapshot.State == SessionState.Connected)
            await StartStreamingAsync(ct).ConfigureAwait(true);
    }

    public Task DisconnectAsync()
    {
        CurrentDevice = null;
        _streamStart = DateTime.MaxValue;
        _dropSimulated = false;
        Push(SessionState.Idle);
        return Task.CompletedTask;
    }

    public Task StartStreamingAsync(CancellationToken ct = default)
    {
        _streamStart = DateTime.UtcNow;
        Push(SessionState.Streaming, Loc.T("S.State.Streaming"));
        return Task.CompletedTask;
    }

    public Task StopStreamingAsync()
    {
        _streamStart = DateTime.MaxValue;
        Push(SessionState.Connected, Loc.T("S.State.Connected"));
        return Task.CompletedTask;
    }

    public Task SetVolumeAsync(int volume0To100)
    {
        Volume = Math.Clamp(volume0To100, 0, 100);
        VolumeChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task SetMutedAsync(bool muted)
    {
        IsMuted = muted;
        VolumeChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public async Task SetLatencyAsync(int frames)
    {
        LatencyFrames = frames;
        if (_snapshot.State is SessionState.Streaming or SessionState.Connected)
        {
            // 真实现这里是 TEARDOWN + 重建整个会话，中断 1–2 秒。
            bool wasStreaming = _snapshot.State == SessionState.Streaming;
            Push(SessionState.Pairing, Loc.T("S.State.Pairing"));
            await Task.Delay(1200).ConfigureAwait(true);
            Push(wasStreaming ? SessionState.Streaming : SessionState.Connected);
        }
    }

    public Task RetryAsync()
    {
        if (CurrentDevice is { } d) return ConnectAsync(d);
        return Task.CompletedTask;
    }

    private void Tick(object? _)
    {
        if (_streamStart == DateTime.MaxValue) return;
        var elapsed = DateTime.UtcNow - _streamStart;
        if (!_dropSimulated && elapsed > TimeSpan.FromSeconds(45))
        {
            _dropSimulated = true;
            Push(SessionState.Reconnecting, Loc.F("S.State.ReconnectingFmt", 2, 5), attempt: 2);
            _ = Task.Delay(2500).ContinueWith(_ => Push(SessionState.Streaming, Loc.T("S.State.Streaming")));
        }
    }

    public void Dispose() { CancelCalibration(); _timer.Dispose(); }
}

using HomePodCast.App.Contracts;

namespace HomePodCast.App.Services;

internal interface ILatencyCalibration
{
    TuningView Tuning { get; }
    Task CalibrateAsync(string? mic);
    void CancelCalibration();
    Task ResetCalibrationAsync();
}

internal sealed record TuningView(LatencyPlan? Plan, int Guard, string Phase, int? Testing, int CaptureMs,
                                  bool Running, bool Saved)
{
    public static readonly TuningView Default = new(null, 0, "", null, 0, false, true);
    public int Resolve(int nominal) => Plan?.Resolve(nominal, Guard) ?? nominal;
}

internal sealed record RecentGuard(string Route, int Milliseconds, long Tick);

// 生命周期与采集器相同，不能让被替换的流在后台完成后覆盖新设备的结果。
internal sealed class LatencyTuning
{
    private readonly object _lock = new();
    private readonly LatencyProfiles _store;
    private readonly Func<string?> _key;
    private readonly int _preset, _extra;
    private volatile LatencyScan? _scan;
    private volatile TuningView _current;
    private string? _route;
    private bool _closed;
    private volatile CancellationTokenSource? _stop;
    private LiveGuard _guard = new();
    private DiagnosticsSnapshot? _previous;
    private long _nextCheck;
    private readonly Func<DiagnosticsSnapshot> _read;
    private readonly Action<string>? _log;

    public LatencyTuning(Func<string?> key, int preset, int extra,
                         Func<DiagnosticsSnapshot> read, Action<string>? log,
                         RecentGuard? recent = null, LatencyProfiles? profiles = null)
    {
        _store = profiles ?? new();
        _key = key;
        _route = key();
        _preset = preset;
        _extra = extra;
        _read = read;
        _log = log;
        _current = TuningView.Default with { Plan = _store.Load(_route), CaptureMs = _extra };
        if (recent is not null && _current.Plan is not null && _route == recent.Route &&
            Environment.TickCount64 - recent.Tick < 60000)
        {
            _guard = new(recent.Milliseconds);
            _current = _current with { Guard = _guard.ExtraMs };
        }
    }

    public TuningView View
    {
        get
        {
            var scan = _scan;
            var current = _current;
            return scan is null ? current : current with
            {
                Running = true, Phase = scan.Phase, Testing = scan.TargetFrames is int f ? (int)Math.Round(f / 44.1) : null
            };
        }
    }
    public int Target => _scan?.TargetFrames ?? _current.Resolve(_preset);
    public LatencyScan? Scan => _scan;
    public void Cancel()
    {
        try { _ = _stop?.CancelAsync(); }
        catch (ObjectDisposedException) { /* 已自然结束 */ }
    }
    public RecentGuard? Close()
    {
        lock (_lock)
        {
            _closed = true;
            _stop?.Cancel();
            return _route is null ? null : new RecentGuard(_route, _current.Guard, Environment.TickCount64);
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            if (_closed || _scan is not null) return;
            bool saved = _route is null || _store.Save(_route, null);
            _current = TuningView.Default with { CaptureMs = _extra, Saved = saved };
            _guard = new();
            _previous = null;
        }
    }

    public async Task Calibrate(DiscoveredDevice device, int? arrival, bool audible, string? mic)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(105));
        LatencyScan scan;
        lock (_lock)
        {
            if (_closed || _scan is not null) return;
            _stop = stop;
            scan = _scan = new LatencyScan(_read, _log, stop.Token);
        }
        try
        {
            var result = await Task.Run(() => scan.Run(device, arrival, audible, mic)).ConfigureAwait(false);
            string? route = _key();
            lock (_lock)
            {
                if (_closed || _route != route || stop.IsCancellationRequested) return;
                // 新一次静默估算不能越过同一路径曾经实测得出的更高下限。
                if (!result.Acoustic && _current.Plan is { Acoustic: true } old)
                    result = result with { FloorMs = Math.Max(old.FloorMs, result.FloorMs) };
                bool saved = _store.Save(_route, result);
                _guard = new();
                _current = new(result, 0, result.Acoustic ? "Combined" : "Estimated", null, _extra, false, saved);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log?.Invoke(Msg.T($"校准中止 ({ex.GetType().Name})", $"Calibration aborted ({ex.GetType().Name})"));
            lock (_lock) _current = _current with { Phase = "Failed" };
        }
        finally
        {
            lock (_lock) { _previous = null; _stop = null; _scan = null; }
        }
    }

    // 健康巡检线程调用。独立看每 10 s 的增量，忽略起流期及测试产生的补丢包。
    public void Tick(long now)
    {
        if (now < Interlocked.Read(ref _nextCheck)) return;
        Interlocked.Exchange(ref _nextCheck, now + 10000);
        string? route = _key();
        lock (_lock)
        {
            if (_closed) return;
            if (route != _route)
            {
                _stop?.Cancel();
                _route = route;
                _current = TuningView.Default with { Plan = _store.Load(route), CaptureMs = _extra };
                _guard = new();
                _previous = null;
                return;
            }
            if (_scan is not null || _current.Plan is null) return;
            var d = _read();
            var prior = _previous;
            _previous = d;
            if (prior is not { } p || p.Elapsed.TotalSeconds < 4 || d.PacketsSent <= p.PacketsSent) return;
            bool stressed = d.SendErrors > p.SendErrors || d.CaptureDiscontinuities > p.CaptureDiscontinuities ||
                            d.RetransmitRequests - p.RetransmitRequests >= 3 || d.RtspRoundTripMs > 100 ||
                            d.BufferTargetMs - d.BufferActualMs > 20;
            int extra = _guard.Update(stressed);
            if (extra == _current.Guard) return;
            _current = _current with { Guard = extra };
            _log?.Invoke(Msg.T($"根据最近的链路状况，额外缓冲调整至 {extra} ms", $"Extra buffer adjusted to {extra} ms for the recent link conditions"));
        }
    }
}

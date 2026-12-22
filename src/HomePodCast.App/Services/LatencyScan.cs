using System.Diagnostics;
using HomePodCast.App.Contracts;
using HomePodCast.Audio.Capture;

namespace HomePodCast.App.Services;

// 一轮校准只属于一个采集器。换源、重连、断开和取消都会使本轮失效。
internal sealed class LatencyScan(Func<DiagnosticsSnapshot> read, Action<string>? log, CancellationToken token,
                                 INetworkProbe? probe = null)
{
    private volatile AcousticTrial? _trial;
    private volatile bool _micFailed;
    private int _micFrames;
    private readonly List<double> _late = [];
    private int _feedback;
    private readonly int[] _lateHistogram = new int[101];

    // 仅采集线程写。按回调统计原始尾部，避免 100 ms 的显示平滑吞掉短时卡顿。
    internal void ObserveRaw(double lateMs)
    {
        if (BlockingAudio && _trial is null) return;
        int bucket = (int)Math.Clamp(Math.Ceiling(lateMs), 0, 100);
        _lateHistogram[bucket]++;
    }

    internal int RawP99()
    {
        int[] snapshot = (int[])_lateHistogram.Clone();
        int total = snapshot.Sum();
        if (total < 100) return 0;
        int rank = (int)Math.Ceiling(total * .99);
        for (int i = 0; i < snapshot.Length; i++)
            if ((rank -= snapshot[i]) <= 0) return i;
        return 0;
    }
    private readonly Random _random = new();
    public volatile string Phase = "Preparing";
    public volatile int TrialMs = int.MinValue;
    public int? TargetFrames
    {
        get
        {
            int ms = TrialMs;
            return ms != int.MinValue && !token.IsCancellationRequested ? (int)Math.Round(ms * 44.1) : null;
        }
    }
    public bool BlockingAudio => TrialMs != int.MinValue && !token.IsCancellationRequested;
    public void Fill(Span<byte> packet, long lead)
    {
        if (!BlockingAudio) return;
        if (_trial is { } active) active.Fill(packet, lead);
        else packet.Clear();
    }

    private void Record(ReadOnlySpan<float> samples, in CapturedAudioInfo info)
    {
        Interlocked.Add(ref _micFrames, samples.Length);
        _trial?.Record(samples, in info);
    }

    private async Task<NetworkProbeResult> Probe(DiscoveredDevice device)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        try { return await (probe ?? new PingNetworkProbe()).ProbeAsync(device, timeout.Token).ConfigureAwait(false); }
        catch (Exception) { return new(double.NaN, double.NaN, false); }
    }

    public async Task<LatencyPlan> Run(DiscoveredDevice device, int? arrival, bool audible, string? microphone)
    {
        token.ThrowIfCancellationRequested();
        var first = read();
        var network = Probe(device);
        int? floor = null;
        if (audible)
        {
            try
            {
                using var mic = new WasapiMicrophoneCapture(
                    new AudioCaptureOptions { SampleRate = 48000, Channels = 1, ZeroFillOnStall = false }, microphone);
                mic.DataAvailable += Record;
                mic.Faulted += _ => _micFailed = true;
                mic.Start();
                for (int i = 0; i < 50 && !_micFailed && Volatile.Read(ref _micFrames) < 12000; i++)
                    await Task.Delay(50, token).ConfigureAwait(false);
                if (!_micFailed && Volatile.Read(ref _micFrames) >= 12000)
                    floor = await SearchAsync(Measure).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log?.Invoke(Msg.T($"声学测试不可用，转静默估算 ({ex.GetType().Name})", $"Acoustic test unavailable, estimating silently ({ex.GetType().Name})")); }
            finally { _trial = null; if (floor is null) { TrialMs = int.MinValue; _late.Clear(); } }
        }
        token.ThrowIfCancellationRequested();
        Phase = floor.HasValue ? "Combining" : "Silent";
        // 静默路径也必须有真实推流样本。避开起流、切换目标和回到原档位时的过渡期。
        for (int i = 0; i < 180 && (_late.Count < 70 || !network.IsCompleted); i++)
        {
            await Task.Delay(50, token).ConfigureAwait(false);
            var d = read();
            if (d.EstimatedLatencyMs > 0 && Math.Abs(d.BufferActualMs - d.BufferTargetMs) < 80)
                Observe(d);
        }
        NetworkProbeResult net = await network.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var last = read();
        if (last.PacketsSent - first.PacketsSent < 200 || _late.Count < 30)
            throw new InvalidOperationException(Msg.T("没有足够的稳态样本", "not enough steady samples"));
        _late.Sort();
        double tail = Math.Max(RawP99(), _late[(int)((_late.Count - 1) * .99)]);
        var plan = LatencyPlan.Combine(floor, arrival, net, _feedback, tail,
            last.RetransmitRequests - first.RetransmitRequests,
            last.CaptureDiscontinuities - first.CaptureDiscontinuities + last.SendErrors - first.SendErrors);
        log?.Invoke(Msg.T($"校准 {(plan.Acoustic ? "聚合" : "静默估算")}，下限 {plan.FloorMs} ms，余量 {plan.ReserveMs} ms，", $"Calibration {(plan.Acoustic ? "combined" : "estimated")}, limit {plan.FloorMs} ms, margin {plan.ReserveMs} ms, ") +
                    Msg.T($"RTT p95 {net.P95RttMs:F1} ms，反馈 {_feedback} ms，提前量落后 p99 {tail:F1} ms", $"RTT p95 {net.P95RttMs:F1} ms, feedback {_feedback} ms, lead lag p99 {tail:F1} ms"));
        return plan;
    }

    private void Observe(DiagnosticsSnapshot d)
    {
        _feedback = Math.Max(_feedback, d.RtspRoundTripMs);
        _late.Add(Math.Max(0, d.BufferTargetMs - d.BufferActualMs));
    }

    // 先找一个确实在响的基准点。后续脉冲必须随提前量同向移动；固定的直达声无法通过复核。
    // 每步约 8 ms 是一个音频包。最边缘的成功值必须用更长的一轮复核。
    internal static async Task<int?> SearchAsync(Func<int, int, double?, Task<AcousticEvidence>> test)
    {
        int pass = 96;
        var baseline = await test(pass, 6, null).ConfigureAwait(false);
        if (!baseline.Passed)
        {
            pass = 256;
            baseline = await test(pass, 6, null).ConfigureAwait(false);
            if (!baseline.Passed) return null;
        }
        double reference = baseline.Offset;
        int? fail = null;
        bool moved = false;
        while (pass > -208)
        {
            int next = Math.Max(-208, pass - 80);
            if (!(await test(next, 5, reference).ConfigureAwait(false)).Passed) { fail = next; break; }
            moved = true;
            pass = next;
        }
        if (fail is int low)
        {
            while (pass - low > 8)
            {
                int mid = low + ((pass - low) / 16) * 8;
                if ((await test(mid, 5, reference).ConfigureAwait(false)).Passed)
                {
                    if (pass - mid >= 32) moved = true;
                    pass = mid;
                }
                else low = mid;
            }
        }
        if (!moved) return null;
        if ((await test(pass, 12, reference).ConfigureAwait(false)).Passed) return pass;
        int safer = pass + 32;
        return (await test(safer, 12, reference).ConfigureAwait(false)).Passed ? safer : null;
    }

    private async Task<AcousticEvidence> Measure(int targetMs, int pulses, double? reference)
    {
        if (_micFailed) return default;
        token.ThrowIfCancellationRequested();
        Phase = reference is null ? "Reference" : pulses >= 10 ? "Verify" : "Search";
        TrialMs = targetMs;
        // 在同一 RTP 时间轴上用静音包对齐到下一点。连续稳定后才发送标记。
        int stable = 0;
        for (int i = 0; i < 110 && stable < 9; i++)
        {
            await Task.Delay(50, token).ConfigureAwait(false);
            var d = read();
            stable = d.EstimatedLatencyMs > 0 && Math.Abs(d.BufferActualMs - targetMs) <= 9 ? stable + 1 : 0;
        }
        if (stable < 9 || _micFailed) return default;
        var trial = new AcousticTrial(pulses, _random);
        var before = read();
        _trial = trial;
        try
        {
            long start = Stopwatch.GetTimestamp();
            long end = 0;
            while (!_micFailed && Stopwatch.GetElapsedTime(start).TotalSeconds < 9)
            {
                await Task.Delay(50, token).ConfigureAwait(false);
                var d = read();
                if (d.EstimatedLatencyMs == 0) return default;
                Observe(d);
                if (!trial.Sent) continue;
                if (end == 0) end = Stopwatch.GetTimestamp();
                // 留足尾音，避免把最后一声错算为丢失。未知麦克风延迟时按较长的窗口收尾。
                if (Stopwatch.GetElapsedTime(end).TotalMilliseconds > Math.Max(300, targetMs + (reference ?? 1250) + 200))
                    break;
            }
            var after = read();
            if (_micFailed || !trial.Sent || after.SendErrors != before.SendErrors ||
                after.CaptureDiscontinuities != before.CaptureDiscontinuities ||
                after.DroppedPackets != before.DroppedPackets || after.PaddedPackets != before.PaddedPackets)
                return default;
            var result = trial.Assess(reference);
            log?.Invoke(Msg.T($"校准 {targetMs} ms，识别 {result.Heard}/{pulses}，残差 {result.Offset:F1} ms", $"Calibration {targetMs} ms, heard {result.Heard}/{pulses}, residual {result.Offset:F1} ms"));
            return result;
        }
        finally { _trial = null; }
    }
}

using System.Diagnostics;
using System.IO;
using HomePodCast.App.Contracts;

namespace HomePodCast.App.DesignTime;

/// <summary>
/// 假诊断数据。数字随时间自增、队列水位在目标值附近抖动，
/// 好让 ui-spec 2.6 的表格和 60 秒折线图都有东西可画。
/// </summary>
public sealed class DesignTimeDiagnosticsSource : IDiagnosticsSource
{
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly List<string> _events = [];
    private readonly Random _rng = new(20260906);
    private int _retransmit;

    /// <summary>false 时计时停住（对应没在推流）。</summary>
    public bool IsActive { get; set; }

    public int TargetQueueMs { get; set; } = 1000;

    public DesignTimeDiagnosticsSource()
    {
        _events.Add(Msg.T("已建立 RTSP 会话", "RTSP session established"));
        _events.Add(Msg.T("SETUP 成功，latency=44100", "SETUP succeeded, latency=44100"));
        _events.Add(Msg.T("开始发送 RTP", "RTP streaming started"));
    }

    public DiagnosticsSnapshot Read()
    {
        double sec = IsActive ? _sw.Elapsed.TotalSeconds : 0;
        long packets = (long)(sec * 344);          // 44100 / 128 帧每包 ≈ 344 包/秒
        long frames = packets * 352;
        if (IsActive && sec > 20 && _retransmit < 3 && _rng.NextDouble() < 0.02)
        {
            _retransmit++;
            _events.Insert(0, Msg.T($"收到重传请求 seq={_rng.Next(1000, 60000)}", $"Retransmit request received, seq={_rng.Next(1000, 60000)}"));
            if (_events.Count > 10) _events.RemoveAt(_events.Count - 1);
        }

        // 和真控制器同一个口径（见 AirplayStreamController.ReadDiagnostics）：队列的目标 / 实际就是
        // 「缓冲提前量」，可为负；端到端延迟 = 实测提前量 + 固定量。TargetQueueMs 由视图模型按所选档位
        // 的端到端毫秒数写进来，所以这里先减掉固定量换回提前量。
        int target = TargetQueueMs - LatencyPresets.FixedOverheadMs;
        double actual = IsActive ? target - 2 + _rng.Next(-6, 7) : 0;

        return new DiagnosticsSnapshot(
            Elapsed: TimeSpan.FromSeconds(sec),
            PacketsSent: packets,
            FramesSent: frames,
            RetransmitRequests: _retransmit,
            RetransmitAnswered: _retransmit,
            QueueTargetMs: target,
            QueueActualMs: (int)Math.Round(actual),
            ClockDriftPpm: 4.2,
            ResampleRatio: 0.918752,
            RtspRoundTripMs: 4,
            SessionKeyEstablished: IsActive,
            ReceiverAgent: "AirTunes/960.13.1",
            ReceiverModel: "AudioAccessory6,1",
            BufferActualMs: actual,
            BufferTargetMs: target,
            EstimatedLatencyMs: IsActive ? (int)Math.Round(actual + LatencyPresets.FixedOverheadMs) : 0,
            TimingAgeMs: IsActive ? 1200 + _rng.Next(0, 1600) : -1,
            CaptureBackend: IsActive ? Msg.T("端点 loopback", "Endpoint loopback") : null);
    }

    public IReadOnlyList<string> RecentEvents => _events;

    /// <summary>导出到哪个文件夹。null = 桌面（原来的行为）；<c>--ui-demo</c> 指到临时目录，不往用户桌面上丢文件。</summary>
    public string? ExportDirectory { get; set; }

    public Task<string> ExportAsync(CancellationToken ct = default)
    {
        // 真实现要打 zip，且**绝不能**把任何密钥写进去。这里只落一个占位文本。
        string dir = ExportDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"HomePodCast-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        File.WriteAllLines(path, _events);
        return Task.FromResult(path);
    }
}

/// <summary>假的链路探测：直接返回一组「网络很好」的数字，好让那条一键降档提示能被看见。</summary>
public sealed class DesignTimeNetworkProbe : INetworkProbe
{
    public async Task<NetworkProbeResult> ProbeAsync(DiscoveredDevice device, CancellationToken ct = default)
    {
        await Task.Delay(1500, ct).ConfigureAwait(true);
        return new NetworkProbeResult(P95RttMs: 3.4, PacketLossPercent: 0, IsWired: true);
    }
}

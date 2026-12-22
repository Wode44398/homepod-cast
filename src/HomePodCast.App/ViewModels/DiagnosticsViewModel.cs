using System.Collections.ObjectModel;
using System.Globalization;
using HomePodCast.App.Contracts;
using HomePodCast.App.Localization;

namespace HomePodCast.App.ViewModels;

/// <summary>诊断折叠面板（ui-spec 2.6）。1Hz 由 <see cref="MainViewModel"/> 驱动。</summary>
public sealed class DiagnosticsViewModel : ObservableObject
{
    /// <summary>折线图的窗口长度：60 秒 × 1Hz。</summary>
    private const int HistorySize = 60;

    private readonly IDiagnosticsSource _source;
    private readonly double[] _queueHistory = new double[HistorySize];
    private int _historyCount;

    public DiagnosticsViewModel(IDiagnosticsSource source)
    {
        _source = source;
        ExportCommand = new AsyncRelayCommand(ExportAsync);
    }

    private bool _isExpanded;
    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }

    private string _summary = Loc.T("S.Diag.SummaryIdle");
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    private string _packets = "0 / 0";
    public string Packets { get => _packets; private set => SetProperty(ref _packets, value); }

    private string _retransmit = "0 / 0";
    public string Retransmit { get => _retransmit; private set => SetProperty(ref _retransmit, value); }

    private string _queue = "-";
    public string Queue { get => _queue; private set => SetProperty(ref _queue, value); }

    private string _drift = "-";
    public string Drift { get => _drift; private set => SetProperty(ref _drift, value); }

    private string _rtt = "-";
    public string Rtt { get => _rtt; private set => SetProperty(ref _rtt, value); }

    private string _sessionKey = Loc.T("S.Diag.SessionKeyNo");
    public string SessionKey { get => _sessionKey; private set => SetProperty(ref _sessionKey, value); }

    private string _receiver = "-";
    public string Receiver { get => _receiver; private set => SetProperty(ref _receiver, value); }

    private string _capture = "-";
    /// <summary>采集后端 + 提前量修正了几次 + 采集丢帧次数。</summary>
    public string Capture { get => _capture; private set => SetProperty(ref _capture, value); }

    private string _link = "-";
    /// <summary>设备上次来对表是多久之前、重连过几次、UDP 发送失败几次。</summary>
    public string Link { get => _link; private set => SetProperty(ref _link, value); }

    /// <summary>最近一次读到的快照。主界面的「当前延迟」从这里取，省得再读一遍。</summary>
    public DiagnosticsSnapshot Latest { get; private set; }

    private double _queueTarget = 1000;
    public double QueueTarget { get => _queueTarget; private set => SetProperty(ref _queueTarget, value); }

    /// <summary>
    /// 给 Sparkline 用的窗口。返回的是内部数组的**引用**，
    /// 所以 <see cref="Refresh"/> 里必须显式发一次属性变更让控件重画
    /// （数组内容变了但引用没变，WPF 收不到通知）。
    /// </summary>
    public IReadOnlyList<double> QueueHistory => _queueHistory.AsSpan(0, _historyCount).ToArray();

    public ObservableCollection<string> Events { get; } = [];

    private string? _exportedPath;
    /// <summary>最近一次导出的文件路径，导出后在按钮旁边显示。</summary>
    public string? ExportedPath { get => _exportedPath; private set => SetProperty(ref _exportedPath, value); }

    public AsyncRelayCommand ExportCommand { get; }

    /// <summary>一轮 <see cref="Refresh"/> 做完（1 Hz）。新界面的桥借这个节拍把诊断推给页面，省得再起一个定时器。</summary>
    public event EventHandler? Refreshed;

    /// <summary>每秒调一次。</summary>
    public void Refresh(bool streaming)
    {
        DiagnosticsSnapshot d = _source.Read();
        Latest = d;

        QueueTarget = d.QueueTargetMs;
        if (streaming)
        {
            if (_historyCount < HistorySize)
            {
                _queueHistory[_historyCount++] = d.QueueActualMs;
            }
            else
            {
                Array.Copy(_queueHistory, 1, _queueHistory, 0, HistorySize - 1);
                _queueHistory[HistorySize - 1] = d.QueueActualMs;
            }
            OnPropertyChanged(nameof(QueueHistory));
        }

        var ci = CultureInfo.CurrentCulture;
        Packets = $"{d.PacketsSent:N0} / {d.FramesSent:N0}";
        Retransmit = $"{d.RetransmitRequests} / {d.RetransmitAnswered}";
        Queue = Loc.F("S.Diag.QueueFmt", d.QueueTargetMs, d.QueueActualMs);
        Drift = Loc.F("S.Diag.DriftFmt", d.ClockDriftPpm.ToString("+0.0;-0.0", ci), d.ResampleRatio.ToString("0.000000", ci));
        Rtt = $"{d.RtspRoundTripMs} ms";
        SessionKey = Loc.T(d.SessionKeyEstablished ? "S.Diag.SessionKeyOk" : "S.Diag.SessionKeyNo");
        Receiver = d.ReceiverAgent is null ? "-" : $"{d.ReceiverAgent} · {d.ReceiverModel}";
        Capture = d.CaptureBackend is null
            ? "-"
            : Loc.F("S.Diag.CaptureFmt", d.CaptureBackend, d.PaddedPackets, d.DroppedPackets, d.CaptureDiscontinuities);
        Link = d.SessionKeyEstablished
            ? Loc.F("S.Diag.LinkFmt",
                    d.TimingAgeMs < 0 ? "-" : (d.TimingAgeMs / 1000.0).ToString("0.0", ci),
                    d.Reconnects, d.SendErrors)
            : "-";

        Summary = streaming
            ? Loc.F("S.Diag.SummaryFmt",
                    d.Elapsed.TotalHours >= 1
                        ? $"{(int)d.Elapsed.TotalHours}:{d.Elapsed.Minutes:00}:{d.Elapsed.Seconds:00}"
                        : $"{(int)d.Elapsed.TotalMinutes:00}:{d.Elapsed.Seconds:00}",
                    d.RetransmitRequests,
                    // 摘要行报的是用户关心的那个数：估计的端到端延迟（实测提前量 + 固定量）。
                    d.EstimatedLatencyMs,
                    d.ClockDriftPpm.ToString("+0.0;-0.0", ci))
            : Loc.T("S.Diag.SummaryIdle");

        SyncEvents();
        Refreshed?.Invoke(this, EventArgs.Empty);
    }

    private void SyncEvents()
    {
        var src = _source.RecentEvents;
        // 只在真的不一样时重建，否则每秒清空重填会让列表一直在闪。
        if (Events.Count == src.Count)
        {
            bool same = true;
            for (int i = 0; i < src.Count; i++) if (Events[i] != src[i]) { same = false; break; }
            if (same) return;
        }
        Events.Clear();
        foreach (var s in src) Events.Add(s);
    }

    private async Task ExportAsync()
    {
        ExportedPath = await _source.ExportAsync().ConfigureAwait(true);
    }
}

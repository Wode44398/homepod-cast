using System.IO;
using System.IO.Compression;
using System.Text;
using HomePodCast.App.Contracts;
using HomePodCast.Audio.Capture;
using HomePodCast.Core.Crypto;

namespace HomePodCast.App.Services;

/// <summary>
/// 会话事件日志：固定容量的环，最新在前。
///
/// 协议栈、采集层、控制器都往这里写，诊断面板从这里读。用环而不是无限增长的列表，
/// 是因为这东西在整个应用生命周期里一直在写 —— 推 8 小时音乐也不能让它吃掉内存。
/// </summary>
public sealed class SessionLog
{
    /// <summary>ui-spec 2.6 只要求显示最近 10 条，但导出诊断时多留一些才有用。</summary>
    public const int Capacity = 500;

    /// <summary>磁盘日志保留几天。</summary>
    public const int KeepDays = 7;

    private readonly Lock _lock = new();
    private readonly string[] _lines = new string[Capacity];
    private int _next;
    private int _count;

    private readonly string? _directory;
    private StreamWriter? _file;
    private DateTime _fileDate;
    private bool _fileBroken;

    /// <summary>默认的磁盘日志目录：<c>%APPDATA%\HomePodCast\logs</c>。</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), SettingsStore.ProfileName, "logs");

    /// <param name="directory">
    /// 给了就同时写一份到磁盘（按天一个文件 <c>yyyyMMdd.log</c>，留 <see cref="KeepDays"/> 天）；
    /// null = 只留在内存里（命令行工具用）。
    /// </param>
    public SessionLog(string? directory = null) => _directory = directory;

    /// <summary>磁盘日志所在目录；没开磁盘日志时为 null。</summary>
    public string? Directory => _directory;

    public void Write(string message)
    {
        DateTime now = DateTime.Now;
        string stamped = $"{now:HH:mm:ss.fff}  {message}";
        lock (_lock)
        {
            _lines[_next] = stamped;
            _next = (_next + 1) % Capacity;
            if (_count < Capacity) _count++;
            WriteToFile(now, stamped);
        }
    }

    /// <summary>调用方须持锁。写盘失败（磁盘满、被杀软锁住）就放弃磁盘这一路，绝不能影响推流。</summary>
    private void WriteToFile(DateTime now, string line)
    {
        if (_directory is null || _fileBroken) return;
        try
        {
            if (_file is null || _fileDate != now.Date)
            {
                _file?.Dispose();
                System.IO.Directory.CreateDirectory(_directory);
                _fileDate = now.Date;
                _file = new StreamWriter(
                    new FileStream(Path.Combine(_directory, $"{now:yyyyMMdd}.log"),
                                   FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                    new UTF8Encoding(false))
                { AutoFlush = true };
                Prune(now.Date);
            }
            _file.WriteLine(line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _fileBroken = true;
            try { _file?.Dispose(); } catch { /* 已经坏了 */ }
            _file = null;
        }
    }

    private void Prune(DateTime today)
    {
        try
        {
            foreach (string path in System.IO.Directory.EnumerateFiles(_directory!, "*.log"))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                if (DateTime.TryParseExact(name, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                                           System.Globalization.DateTimeStyles.None, out DateTime day)
                    && (today - day).TotalDays > KeepDays)
                {
                    File.Delete(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 清不掉就留着 */ }
    }

    /// <summary>最新在前。<paramref name="max"/> 限制条数。</summary>
    public IReadOnlyList<string> Recent(int max)
    {
        lock (_lock)
        {
            int n = Math.Min(max, _count);
            var result = new string[n];
            for (int i = 0; i < n; i++)
                result[i] = _lines[((_next - 1 - i) % Capacity + Capacity) % Capacity];
            return result;
        }
    }
}

/// <summary>
/// 电平表数据源。拉模型 —— UI 每个合成帧调一次 <see cref="Read"/>。
///
/// 为什么不是推模型：44.1kHz / 512 帧 ≈ 86Hz，每个缓冲区 <c>Dispatcher.BeginInvoke</c> 一次
/// 会分配 DispatcherOperation + 闭包，还和输入消息抢 Normal 优先级队列 ——
/// 结果是拖窗口卡顿、Gen0 压力大，而电平表反而更新不齐。
/// </summary>
public sealed class StreamLevelSource(AirplayStreamController controller) : ILevelSource
{
    public LevelSample Read() => controller.ReadLevel();
}

/// <summary>诊断面板数据源（ui-spec 2.6）。1Hz 拉取。</summary>
public sealed class StreamDiagnosticsSource(
    AirplayStreamController controller, SessionLog log, AppSettings settings) : IDiagnosticsSource
{
    public DiagnosticsSnapshot Read() => controller.ReadDiagnostics();

    public IReadOnlyList<string> RecentEvents => log.Recent(10);

    /// <summary>导出到哪个文件夹。null = 桌面。</summary>
    public string? ExportDirectory { get; init; }

    /// <summary>
    /// 导出诊断包到桌面。
    ///
    /// <b>产物里绝不能有任何密钥。</b>所以只写：设置（不含密钥字段，本来也没有）、
    /// 事件日志、当前统计、环境信息。协议交互只落"发生了什么"，不落任何字节。
    /// </summary>
    public async Task<string> ExportAsync(CancellationToken ct = default)
    {
        string desktop = ExportDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string path = Path.Combine(desktop, Msg.T($"HomePodCast-诊断-{DateTime.Now:yyyyMMdd-HHmmss}.zip", $"HomePodCast-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip"));

        DiagnosticsSnapshot d = controller.ReadDiagnostics();
        DiscoveredDevice? device = controller.CurrentDevice;

        var report = new StringBuilder();
        report.AppendLine(Msg.T("HomePod Cast 诊断报告", "HomePod Cast diagnostics report"));
        report.AppendLine(Msg.T($"生成时间   : {DateTime.Now:yyyy-MM-dd HH:mm:ss}", $"Generated    : {DateTime.Now:yyyy-MM-dd HH:mm:ss}"));
        report.AppendLine();
        report.AppendLine(Msg.T("== 环境 ==", "== Environment =="));
        report.AppendLine(Msg.T($"操作系统   : {Environment.OSVersion}", $"OS           : {Environment.OSVersion}"));
        report.AppendLine(Msg.T($"运行时     : {Environment.Version}", $"Runtime      : {Environment.Version}"));
        report.AppendLine(Msg.T($"进程       : {(Environment.Is64BitProcess ? "x64" : "x86")}", $"Process      : {(Environment.Is64BitProcess ? "x64" : "x86")}"));
        report.AppendLine(Msg.T($"ChaCha20   : {(HapCrypto.UsesNativeImplementation ? "系统实现" : "托管兜底")}", $"ChaCha20     : {(HapCrypto.UsesNativeImplementation ? "system" : "managed fallback")}"));
        report.AppendLine(Msg.T($"渲染模式   : {(settings.SoftwareRendering ? "软件（已降级）" : "硬件")}", $"Rendering    : {(settings.SoftwareRendering ? "software" : "hardware")}"));
        report.AppendLine(Msg.T($"进程 loopback: {(ProcessLoopbackCapture.IsSupported ? "可用" : "不可用")}", $"App loopback : {(ProcessLoopbackCapture.IsSupported ? "available" : "unavailable")}"));
        report.AppendLine();
        report.AppendLine(Msg.T("== 会话 ==", "== Session =="));
        report.AppendLine(Msg.T($"状态       : {controller.Snapshot.State}", $"State        : {controller.Snapshot.State}"));
        report.AppendLine(Msg.T($"设备       : {device?.Name ?? "无"} {device?.Model} {device?.Address}", $"Device       : {device?.Name ?? "none"} {device?.Model} {device?.Address}"));
        report.AppendLine(Msg.T($"固件       : {device?.Firmware ?? "未知"}", $"Firmware     : {device?.Firmware ?? "unknown"}"));
        var tuning = controller.Tuning;
        report.AppendLine(Msg.T($"延迟档     : {LatencyPresets.FromFrames(settings.LatencyFrames).Key}，生效提前量 {d.BufferTargetMs:F0} ms", $"Latency      : {LatencyPresets.FromFrames(settings.LatencyFrames).Key}, effective lead {d.BufferTargetMs:F0} ms"));
        if (tuning.Plan is { } plan)
            report.AppendLine(Msg.T($"延迟校准   : {(plan.Acoustic ? "聚合" : "静默估算")}，下限 {plan.FloorMs} ms，余量 {plan.ReserveMs} ms，动态追加 {tuning.Guard} ms", $"Calibration  : {(plan.Acoustic ? "combined" : "estimated")}, limit {plan.FloorMs} ms, margin {plan.ReserveMs} ms, extra {tuning.Guard} ms"));
        report.AppendLine(Msg.T($"音量       : {controller.Volume}% = {controller.VolumeDbfs:F1} dBFS{(controller.IsMuted ? "（静音）" : "")}", $"Volume       : {controller.Volume}% = {controller.VolumeDbfs:F1} dBFS{(controller.IsMuted ? " (muted)" : "")}"));
        report.AppendLine();
        report.AppendLine(Msg.T("== 统计 ==", "== Statistics =="));
        report.AppendLine(Msg.T($"已推流     : {d.Elapsed:hh\\:mm\\:ss}", $"Streamed     : {d.Elapsed:hh\\:mm\\:ss}"));
        report.AppendLine(Msg.T($"已发包/帧  : {d.PacketsSent} / {d.FramesSent}", $"Packets/frames: {d.PacketsSent} / {d.FramesSent}"));
        report.AppendLine(Msg.T($"重传请求/应答: {d.RetransmitRequests} / {d.RetransmitAnswered}", $"Retransmits requested/answered: {d.RetransmitRequests} / {d.RetransmitAnswered}"));
        report.AppendLine(Msg.T($"缓冲提前量 : 实测 {d.BufferActualMs:F1} ms（目标 {d.BufferTargetMs:F0}），估计端到端 {d.EstimatedLatencyMs} ms", $"Buffer lead  : measured {d.BufferActualMs:F1} ms (target {d.BufferTargetMs:F0}), estimated end to end {d.EstimatedLatencyMs} ms"));
        report.AppendLine(Msg.T($"提前量修正 : 补 {d.PaddedPackets} 包静音，丢 {d.DroppedPackets} 包", $"Corrections  : {d.PaddedPackets} silent packets added, {d.DroppedPackets} packets dropped"));
        report.AppendLine(Msg.T($"采集       : {d.CaptureBackend ?? "未在采集"}，断点 {d.CaptureDiscontinuities}，重建 {d.CaptureRebuilds}", $"Capture      : {d.CaptureBackend ?? "not capturing"}, gaps {d.CaptureDiscontinuities}, rebuilds {d.CaptureRebuilds}"));
        report.AppendLine(Msg.T($"链路       : 上次对表 {d.TimingAgeMs} ms 前，重连 {d.Reconnects} 次，发送失败 {d.SendErrors}", $"Link         : last clock sync {d.TimingAgeMs} ms ago, {d.Reconnects} reconnects, {d.SendErrors} send errors"));
        report.AppendLine(Msg.T($"时钟微调   : {d.ClockDriftPpm:F2} ppm，重采样比 {d.ResampleRatio:F9}", $"Clock drift  : {d.ClockDriftPpm:F2} ppm, resample ratio {d.ResampleRatio:F9}"));
        report.AppendLine(Msg.T($"RTSP 往返  : {d.RtspRoundTripMs} ms", $"RTSP RTT     : {d.RtspRoundTripMs} ms"));
        report.AppendLine();
        report.AppendLine(Msg.T("注：HomePod 对「音频能不能解密」零反馈，协议层面没有「有没有声音」的自检手段。", "Note: the HomePod gives no feedback on whether it can decrypt the audio, so the protocol offers no way to check for actual sound."));
        report.AppendLine(Msg.T("    统计全绿不等于扬声器在响。", "      Healthy statistics do not prove that the speaker is audible."));

        var events = new StringBuilder();
        foreach (string line in log.Recent(SessionLog.Capacity)) events.AppendLine(line);

        await Task.Run(() =>
        {
            using var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
            Write(zip, Msg.T("诊断报告.txt", "report.txt"), report.ToString());
            Write(zip, Msg.T("事件日志.txt", "events.txt"), events.ToString());

            // 磁盘上那几天的日志一起带上：问题往往发生在很久以前，内存里的 500 条早就翻过去了。
            if (log.Directory is { } dir && System.IO.Directory.Exists(dir))
            {
                foreach (string file in System.IO.Directory.EnumerateFiles(dir, "*.log"))
                {
                    try
                    {
                        using var src = new FileStream(file, FileMode.Open, FileAccess.Read,
                                                       FileShare.ReadWrite | FileShare.Delete);
                        using Stream dst = zip.CreateEntry("logs/" + Path.GetFileName(file)).Open();
                        src.CopyTo(dst);
                    }
                    catch (IOException) { /* 这个文件带不上就算了 */ }
                }
            }
        }, ct).ConfigureAwait(false);

        log.Write(Msg.T($"诊断已导出到 {path}", $"Diagnostics exported to {path}"));
        return path;

        static void Write(ZipArchive zip, string name, string content)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(true));
            writer.Write(content);
        }
    }
}

/// <summary>把持久化的音源选择恢复到提供者上。</summary>
public static class AudioSourceRestore
{
    /// <summary>
    /// 按 <see cref="AppSettings.SourceKind"/> 恢复上次选的音源。
    ///
    /// 必须在第一次推流之前 await 一次：<see cref="WasapiAudioSourceProvider.CreateCapture"/>
    /// 在没选过音源时会抛异常，症状是"连上了、一按开始推流就失败"，而错误话术还是
    /// 一句只有开发者看得懂的"还没有选择音源"。
    ///
    /// 上次选的设备/进程可能已经不在了（拔了耳机、关了那个 App），所以每条恢复路径
    /// 都要能退回系统混音，而不是把用户卡在一个选不动的状态里。
    /// </summary>
    public static async Task RestoreAsync(this WasapiAudioSourceProvider provider, AppSettings settings,
                                          Action<string>? log = null)
    {
        try
        {
            switch (settings.SourceKind)
            {
                case AudioSourceKind.SpecificDevice when !string.IsNullOrEmpty(settings.SourceEndpointId):
                    await provider.SelectEndpointAsync(settings.SourceEndpointId!).ConfigureAwait(false);
                    return;
                case AudioSourceKind.SpecificProcess when settings.SourceProcessId > 0:
                    await provider.SelectProcessAsync(settings.SourceProcessId).ConfigureAwait(false);
                    return;
                default:
                    await provider.SelectSystemMixAsync().ConfigureAwait(false);
                    return;
            }
        }
        catch (Exception ex)
        {
            // 上次的端点/进程没了。退回系统混音，别把用户卡死。
            log?.Invoke(Msg.T($"恢复上次音源失败（{ex.Message}），退回系统声音", $"Restoring the last source failed ({ex.Message}), using system audio"));
            settings.SourceKind = AudioSourceKind.SystemMix;
            await provider.SelectSystemMixAsync().ConfigureAwait(false);
        }
    }
}

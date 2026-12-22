// WASAPI 采集探针 —— 这块代码没法进 Core.Tests（那是 net10.0，跑不了 Windows 专属 COM），
// 所以「能不能用」只能靠这个手动跑的小程序验证。
//
// 用法（在仓库根）：
//   ./dn.sh run --project tools/capture-probe/capture-probe.csproj --artifacts-path .artifacts/wasapi
//   ./dn.sh run --project tools/capture-probe/capture-probe.csproj --artifacts-path .artifacts/wasapi -- \
//        --backend endpoint --seconds 5 --rate 44100
//
// 参数：
//   --backend auto|endpoint|process   默认 auto（build ≥ 20348 走进程 loopback）
//   --seconds N                       采集时长，默认 5
//   --rate N / --channels N           请求的格式，默认 44100 / 2
//   --endpoint N                      指定端点序号（见列表），默认跟随系统默认设备
//   --pid N                           进程 loopback 的目标 PID，默认当前进程（配合 EXCLUDE = 抓全系统）
//   --include                         进程 loopback 改成 INCLUDE 模式（只抓目标进程树）
//   --no-keepalive                    端点 loopback 不开静音保活流（用来复现"系统没声音就没包"）
//   --sessions                        额外打印音频会话列表
//   --tone [幅度]                     采集期间自己放一段 1 kHz 正弦（默认幅度 0.5），
//                                     用来端到端验证 float32 数据路径和峰值电平。
//                                     进程 loopback 下会自动切成 INCLUDE 自己的 PID，否则采不到自己。
//   --selftest                        不碰声卡的纯逻辑自检（结构体布局/GUID/vtable 槽位数/格式往返），
//                                     退出码 0 = 全过。改完 interop 必跑。
//   --watch [秒]                      只监听设备变化事件（默认 30 秒），手工验证切默认设备/拔耳机。
//   --cycles [N]                      反复建链/拆链 N 轮（默认 20），观察句柄和托管堆有没有单调上涨。
//   --rebuild [毫秒]                  采集期间每隔这么久强制重建一次链（默认 1000）。走的是和
//                                     "默认设备被切换"完全相同的代码路径，用来验证无缝重建：
//                                     时间轴不能出现跳变或倒退，重建那段空洞要被补零填上。

using System.Diagnostics;
using System.Text;
using HomePodCast.Audio.Capture;
using HomePodCast.Tools.CaptureProbe;

Console.OutputEncoding = Encoding.UTF8;

var opts = ProbeArgs.Parse(args);

// --selftest：不碰声卡的纯逻辑自检（结构体布局 / GUID / vtable 槽位数 / 格式往返 / 参数校验）。
// 这是这块代码唯一的自动化检查，改完 interop 一定要跑一遍。
if (opts.SelfTest) return SelfTest.Run();

// --cycles：反复建链/拆链 + 反复枚举，验证 COM 对象和句柄没有泄漏。
// 泄漏的表现是慢性的：跑一次看不出来，设备切换频繁的机器上跑一天就句柄爆表。
if (opts.Cycles is int cycles)
{
    Console.WriteLine($"===== 泄漏检查：{cycles} 轮 建链→采 300 ms→拆链 + 枚举端点/会话 =====");
    using Process self = Process.GetCurrentProcess();
    // 先热一轮，把 JIT / COM 代理 / 一次性缓存都建起来，免得算成泄漏
    RunOneCycle();
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    self.Refresh();
    int handles0 = self.HandleCount;
    long mem0 = GC.GetTotalMemory(true);
    Console.WriteLine($"  基线：句柄 {handles0}，托管堆 {mem0 / 1024} KB");

    for (int c = 0; c < cycles; c++)
    {
        RunOneCycle();
        if ((c + 1) % 5 == 0 || c == cycles - 1)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            self.Refresh();
            Console.WriteLine($"  第 {c + 1,3} 轮：句柄 {self.HandleCount} ({self.HandleCount - handles0:+0;-0;0})，" +
                              $"托管堆 {GC.GetTotalMemory(true) / 1024} KB ({(GC.GetTotalMemory(true) - mem0) / 1024:+0;-0;0} KB)");
        }
    }
    Console.WriteLine("  句柄/内存应该在小范围内震荡而不是单调上涨；单调上涨就是漏了");
    return 0;

    static void RunOneCycle()
    {
        _ = AudioEndpointList.GetRenderEndpoints();
        _ = AudioSessionList.GetSessions();
        using WasapiCaptureBase cap = ProcessLoopbackCapture.IsSupported
            ? new ProcessLoopbackCapture()
            : new WasapiLoopbackCapture();
        cap.Start();
        Thread.Sleep(300);
        cap.Stop();
    }
}

// --watch：只监听设备变化，用来手工验证"拔耳机 / 切默认设备"能不能被感知。
if (opts.WatchSeconds is int watchSeconds)
{
    Console.WriteLine($"===== 监听设备变化 {watchSeconds} 秒（现在去切换默认播放设备或拔插耳机）=====");
    using var watcher = new AudioDeviceWatcher();
    watcher.Faulted += ex => Console.WriteLine($"  [故障] {ex.Message}");
    watcher.Changed += c => Console.WriteLine(
        $"  [{DateTime.Now:HH:mm:ss.fff}] {c.Kind,-15} flow={c.Flow,-7} role={c.Role,-14} " +
        $"state={c.State} id={c.DeviceId}");
    watcher.DefaultRenderDeviceChanged += id => Console.WriteLine($"  ★ 默认播放设备变为 {id}");
    Console.WriteLine(watcher.WaitUntilReady() ? "  注册成功，等待事件…" : "  注册失败");
    Thread.Sleep(watchSeconds * 1000);
    Console.WriteLine("  监听结束");
    return 0;
}

Console.WriteLine("===== 环境 =====");
Console.WriteLine($"OS                     : {Environment.OSVersion.VersionString} (build {Environment.OSVersion.Version.Build})");
Console.WriteLine($"进程 loopback 是否可用  : {ProcessLoopbackCapture.IsSupported} " +
                  $"(需要 build ≥ 20348 = Windows 11 / Server 2022)");
Console.WriteLine($"当前进程 PID           : {Environment.ProcessId}");
Console.WriteLine();

// ---------------------------------------------------------------- 1. 端点列表
Console.WriteLine("===== 渲染端点 =====");
IReadOnlyList<AudioEndpointInfo> endpoints;
try
{
    endpoints = AudioEndpointList.GetRenderEndpoints(
        AudioDeviceState.Active | AudioDeviceState.Unplugged | AudioDeviceState.Disabled);
}
catch (Exception ex)
{
    Console.WriteLine($"枚举失败：{ex.Message}");
    return 1;
}

for (int i = 0; i < endpoints.Count; i++)
{
    AudioEndpointInfo e = endpoints[i];
    string flags = string.Join(",", new[]
    {
        e.IsDefaultConsole ? "默认(Console)" : null,
        e.IsDefaultMultimedia ? "默认(Multimedia)" : null,
        e.IsDefaultCommunications ? "默认(Communications)" : null
    }.Where(s => s is not null));
    Console.WriteLine($"[{i}] {e.FriendlyName}");
    Console.WriteLine($"     接口   : {e.InterfaceName ?? "(无)"}");
    Console.WriteLine($"     状态   : {e.State}{(flags.Length > 0 ? "  " + flags : "")}");
    Console.WriteLine($"     混音格式: {e.MixFormat?.ToString() ?? "(取不到)"}");
    Console.WriteLine($"     ID     : {e.Id}");
}
if (endpoints.Count == 0)
{
    Console.WriteLine("(没有渲染端点，无法继续)");
    return 1;
}
Console.WriteLine();

// ---------------------------------------------------------------- 2. 会话列表（可选）
if (opts.ShowSessions)
{
    Console.WriteLine("===== 音频会话（默认播放设备）=====");
    foreach (AudioSessionInfo s in AudioSessionList.GetSessions())
    {
        Console.WriteLine($"  [{s.ProcessId,6}] {s.DisplayName,-28} {s.State,-8} " +
                          $"peak={s.PeakLevel:F4}{(s.IsMakingSound ? "  ← 正在出声" : "")}" +
                          $"{(s.IsSystemSounds ? "  [系统声音]" : "")}");
        if (s.IconPath is not null) Console.WriteLine($"           图标: {s.IconPath}");
        if (s.ExecutablePath is not null) Console.WriteLine($"           路径: {s.ExecutablePath}");
    }
    Console.WriteLine();
}

// ---------------------------------------------------------------- 3. 选后端 & 目标端点
string? deviceId = null;
if (opts.EndpointIndex is int idx)
{
    if (idx < 0 || idx >= endpoints.Count) { Console.WriteLine($"端点序号 {idx} 越界"); return 1; }
    deviceId = endpoints[idx].Id;
}

Backend backend = opts.Backend;
if (backend == Backend.Auto)
    backend = ProcessLoopbackCapture.IsSupported ? Backend.Process : Backend.Endpoint;

// 放测试音时必须抓得到自己：进程 loopback 默认是 EXCLUDE 自己的进程树，那样一定采到零。
bool includeMode = opts.IncludeMode;
if (opts.ToneAmplitude is not null && backend == Backend.Process && opts.TargetPid == 0)
{
    includeMode = true;
    Console.WriteLine("提示：--tone + 进程 loopback，自动切换成 INCLUDE 自己的进程树（否则采不到自己的声音）");
}

AudioEndpointInfo target = deviceId is null
    ? endpoints.FirstOrDefault(e => e.IsDefaultConsole) ?? endpoints[0]
    : endpoints.First(e => e.Id == deviceId);

var captureOptions = new AudioCaptureOptions
{
    SampleRate = opts.SampleRate,
    Channels = opts.Channels,
    UseMmcss = true,
    ZeroFillOnStall = true
};

Console.WriteLine("===== 采集 =====");
Console.WriteLine($"后端     : {backend}");
Console.WriteLine($"目标端点 : {target.FriendlyName}");
Console.WriteLine($"端点格式 : {target.MixFormat?.ToString() ?? "(取不到)"}");
Console.WriteLine($"请求格式 : {captureOptions.ToFormatString()}   ← WASAPI 带 AUTOCONVERTPCM 替我们转");
Console.WriteLine($"时长     : {opts.Seconds} 秒");
Console.WriteLine();

using WasapiCaptureBase capture = backend == Backend.Process
    ? new ProcessLoopbackCapture(captureOptions, opts.TargetPid,
        includeMode ? ProcessLoopbackMode.IncludeProcessTree : ProcessLoopbackMode.ExcludeProcessTree)
    : new WasapiLoopbackCapture(captureOptions, deviceId, silentRenderKeepAlive: !opts.NoKeepAlive);

var meter = new Meter(captureOptions.SampleRate);
capture.DataAvailable += meter.OnData;
capture.Faulted += ex => Console.WriteLine($"  [故障] {ex.Message}");
capture.StreamRestarted += () => Console.WriteLine("  [重建] 采集链已重建");

TestTonePlayer? tone = null;
if (opts.ToneAmplitude is float amp)
{
    tone = TestTonePlayer.TryStart(out string? toneErr, 1000.0, amp);
    Console.WriteLine(tone is not null
        ? $"测试音     : 1 kHz 正弦，幅度 {amp:F3}，格式 {tone.Format}"
        : $"测试音起不来：{toneErr}");
    Console.WriteLine();
}

// 采集期间的托管分配量 —— 采集回调路径要求零分配，这是唯一能量化验证它的办法。
// 探针主线程在这段时间里只有一个 Thread.Sleep，所以增量基本就是采集线程的。
long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
int[] gc0 = { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };

long wall0 = Stopwatch.GetTimestamp();
capture.Start();
if (opts.RebuildIntervalMs is int rebuildMs)
{
    int elapsed = 0;
    while (elapsed < opts.Seconds * 1000)
    {
        int slice = Math.Min(rebuildMs, opts.Seconds * 1000 - elapsed);
        Thread.Sleep(slice);
        elapsed += slice;
        if (elapsed < opts.Seconds * 1000) capture.RequestRebuild();
    }
}
else
{
    Thread.Sleep(opts.Seconds * 1000);
}
capture.Stop();
double wallSeconds = Stopwatch.GetElapsedTime(wall0).TotalSeconds;
tone?.Dispose();

long allocBytes = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
int[] gc1 = { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };

// ---------------------------------------------------------------- 4. 报告
CaptureStatistics st = capture.Statistics;
int nominal = captureOptions.SampleRate;

double deliveredRate = st.TotalFrames / wallSeconds;
double capturedRate = st.CapturedFrames / wallSeconds;
double deliveredPpm = (deliveredRate / nominal - 1.0) * 1e6;
double capturedPpm = (capturedRate / nominal - 1.0) * 1e6;

Console.WriteLine("===== 结果 =====");
Console.WriteLine($"墙钟时长            : {wallSeconds:F3} s");
Console.WriteLine($"收到帧数(真实)      : {st.CapturedFrames}  = {st.CapturedFrames / (double)nominal:F3} s 的音频");
Console.WriteLine($"静音补零帧数        : {st.InjectedSilenceFrames}  （{st.SilenceBlocks} 块）");
Console.WriteLine($"交付总帧数          : {st.TotalFrames}  = {st.TotalFrames / (double)nominal:F3} s");
Console.WriteLine($"WASAPI 包数         : {st.Packets}" +
                  (st.Packets > 0 ? $"，平均每包 {st.CapturedFrames / (double)st.Packets:F1} 帧" : ""));
Console.WriteLine($"实测采样率(交付)    : {deliveredRate:F1} Hz  偏差 {deliveredPpm:+0;-0;0} ppm（标称 {nominal}）");
Console.WriteLine($"实测采样率(仅真实帧): {capturedRate:F1} Hz  偏差 {capturedPpm:+0;-0;0} ppm");
Console.WriteLine($"峰值电平            : {meter.Peak:F6}  ({ToDb(meter.Peak)})" +
                  (opts.ToneAmplitude is float a
                      ? $"   期望 ≈ {a:F3}（端点 loopback 会被主音量削，进程 loopback 应比特透明）"
                      : ""));
Console.WriteLine($"非零样本占比        : {meter.NonZeroRatio:P2}");
Console.WriteLine($"断流(DISCONTINUITY) : {st.Discontinuities}");
Console.WriteLine($"时间戳错误          : {st.TimestampErrors}");
Console.WriteLine($"事件超时            : {st.EventTimeouts}");
Console.WriteLine($"链路重建            : {st.Rebuilds}");
Console.WriteLine($"时间轴跳变次数      : {meter.TimelineBreaks}" +
                  (meter.TimelineBreaks > 0 ? $"（累计偏差 {meter.TimelineBreakDelta} 帧）← 必须是 0" : "  ✓"));
Console.WriteLine($"SILENT flag 出现次数: {meter.SilentFlagPackets}  （实测 loopback 上恒为 0，别拿它判静音）");

if (meter.DevicePositionSamples >= 2)
{
    // DevicePosition 只有端点 loopback 可用；用首尾两点估设备时钟。
    // 分母必须是 DevicePositionRate（端点混音率），不是我们请求的采样率 ——
    // 拿 44100 去除一个 48000 的计数会得到 +8.8% 的假漂移。
    double devSeconds = (meter.LastQpc - meter.FirstQpc) / 1e7;
    long devFrames = (long)(meter.LastDevicePosition - meter.FirstDevicePosition);
    int devNominal = meter.DevicePositionRate > 0 ? meter.DevicePositionRate : nominal;
    if (devSeconds > 0.5 && devFrames > 0)
    {
        double devRate = devFrames / devSeconds;
        Console.WriteLine($"设备时钟(DevicePosition): {devRate:F1} Hz  偏差 {(devRate / devNominal - 1.0) * 1e6:+0;-0;0} ppm" +
                          $"（对标称 {devNominal}）  {meter.DevicePositionSamples} 个点，跨 {devSeconds:F3} s");
    }
    Console.WriteLine($"devPos 步长            : {meter.DevicePositionStepMin}..{meter.DevicePositionStepMax} 帧" +
                      $"（交付每包 {(st.Packets > 0 ? st.CapturedFrames / st.Packets : 0)} 帧；" +
                      "两者不等就是 AUTOCONVERTPCM 在重采样，单位不同源）");
    Console.WriteLine($"devPos 未前进次数      : {meter.DevicePositionResets} / {meter.DevicePositionSamples}" +
                      "  （进程 loopback 上几乎每包一次 = 不可用；端点 loopback 上应为 0）");
}
else
{
    Console.WriteLine("设备时钟(DevicePosition): 本后端不可用（进程 loopback 每包重置）");
}

if (meter.FirstQpc != 0)
    Console.WriteLine($"时间戳相位 now−packetQPC: {meter.LastPhase100ns / 1e4:F1} ms" +
                      "  （负=时间戳在未来，端点 loopback 约 −11 ms；正=在过去，进程 loopback 约 +10 ms）");

long blocks = st.Packets + st.SilenceBlocks;
Console.WriteLine($"采集期间托管分配    : {allocBytes} 字节" +
                  (blocks > 0 ? $"，摊到每块 {allocBytes / (double)blocks:F1} 字节" : "") +
                  "  （回调路径零分配，这里只应剩下启动时那一次性的几 KB）");
Console.WriteLine($"GC 次数(gen0/1/2)   : {gc1[0] - gc0[0]} / {gc1[1] - gc0[1]} / {gc1[2] - gc0[2]}" +
                  "  （音频线程上一次 GC 就是一次可闻抖动）");

Console.WriteLine();
Console.WriteLine(st.Packets == 0 && st.InjectedSilenceFrames == 0
    ? "❌ 一个包都没收到 —— 检查音频服务 / 后端选择"
    : "✅ 采集链跑通");
return 0;

static string ToDb(double peak) => peak <= 0 ? "-inf dBFS" : $"{20 * Math.Log10(peak):F1} dBFS";

// =====================================================================================

enum Backend { Auto, Endpoint, Process }

/// <summary>回调里做的事要尽量少：这里只有一次线性扫描求峰值，没有分配。</summary>
sealed class Meter
{
    private readonly int _sampleRate;
    private long _nonZero, _total;

    public Meter(int sampleRate) => _sampleRate = sampleRate;

    public float Peak { get; private set; }
    public double NonZeroRatio => _total == 0 ? 0 : _nonZero / (double)_total;
    public long SilentFlagPackets { get; private set; }

    public ulong FirstDevicePosition { get; private set; }
    public ulong LastDevicePosition { get; private set; }
    public long FirstQpc { get; private set; }
    public long LastQpc { get; private set; }
    public int DevicePositionSamples { get; private set; }
    /// <summary>devPos 没有前进（或倒退）的次数。进程 loopback 上几乎每包一次 = 该后端不可用。</summary>
    public int DevicePositionResets { get; private set; }
    public int DevicePositionRate { get; private set; }
    public long DevicePositionStepMin { get; private set; } = long.MaxValue;
    public long DevicePositionStepMax { get; private set; }
    public long LastPhase100ns { get; private set; }
    /// <summary>StreamFrameOffset 与"上一块结束位置"不一致的次数。必须恒为 0 —— 时间轴不许跳。</summary>
    public int TimelineBreaks { get; private set; }
    public long TimelineBreakDelta { get; private set; }

    private ulong _prevDevPos;
    private long _expectedOffset = -1;

    public void OnData(ReadOnlySpan<float> samples, in CapturedAudioInfo info)
    {
        // 时间轴连续性：每一块的起点必须正好接在上一块的终点上，
        // 补零块和真实块都算在同一根轴上。跳一次就意味着 AirPlay 那头会错位。
        if (_expectedOffset >= 0 && info.StreamFrameOffset != _expectedOffset)
        {
            TimelineBreaks++;
            TimelineBreakDelta += info.StreamFrameOffset - _expectedOffset;
        }
        _expectedOffset = info.StreamFrameOffset + info.FrameCount;

        if (!info.IsInjectedSilence)
        {
            float peak = Peak;
            long nz = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                float a = Math.Abs(samples[i]);
                if (a > peak) peak = a;
                if (a != 0f) nz++;
            }
            Peak = peak;
            _nonZero += nz;
            _total += samples.Length;

            if (info.IsSilentFlagged) SilentFlagPackets++;

            if (info.Qpc100ns != 0)
            {
                if (FirstQpc == 0)
                {
                    FirstQpc = info.Qpc100ns;
                    FirstDevicePosition = info.DevicePosition;
                }
                LastQpc = info.Qpc100ns;
                LastPhase100ns = ProbeClock.Now100ns() - info.Qpc100ns;
            }

            if (info.IsDevicePositionUsable)
            {
                DevicePositionRate = info.DevicePositionRate;
                if (DevicePositionSamples > 0)
                {
                    // 注意步长不是 FrameCount：devPos 数的是**设备时钟的帧**，
                    // 我们请求 44100 而设备跑 48000 时，交付 441 帧、devPos 前进 480。
                    long step = (long)info.DevicePosition - (long)_prevDevPos;
                    if (step <= 0) DevicePositionResets++;
                    else
                    {
                        if (step < DevicePositionStepMin) DevicePositionStepMin = step;
                        if (step > DevicePositionStepMax) DevicePositionStepMax = step;
                    }
                }
                _prevDevPos = info.DevicePosition;
                LastDevicePosition = info.DevicePosition;
                DevicePositionSamples++;
            }
        }
        _ = _sampleRate;
    }
}

/// <summary>探针自己的 QPC —— 与采集层用的是同一个换算口径（1e7 * t / QPF）。</summary>
static class ProbeClock
{
    private static readonly long Freq = Stopwatch.Frequency;
    public static long Now100ns()
    {
        long t = Stopwatch.GetTimestamp();
        return (t / Freq) * 10_000_000L + (t % Freq) * 10_000_000L / Freq;
    }
}

sealed class ProbeArgs
{
    public Backend Backend = Backend.Auto;
    public int Seconds = 5;
    public int SampleRate = 44100;
    public int Channels = 2;
    public int? EndpointIndex;
    public uint TargetPid;
    public bool IncludeMode;
    public bool NoKeepAlive;
    public bool ShowSessions;
    public float? ToneAmplitude;
    public bool SelfTest;
    public int? WatchSeconds;
    public int? Cycles;
    public int? RebuildIntervalMs;

    public static ProbeArgs Parse(string[] args)
    {
        var a = new ProbeArgs();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--backend" when i + 1 < args.Length:
                    a.Backend = args[++i].ToLowerInvariant() switch
                    {
                        "endpoint" => Backend.Endpoint,
                        "process" => Backend.Process,
                        _ => Backend.Auto
                    };
                    break;
                case "--seconds" when i + 1 < args.Length: a.Seconds = int.Parse(args[++i]); break;
                case "--rate" when i + 1 < args.Length: a.SampleRate = int.Parse(args[++i]); break;
                case "--channels" when i + 1 < args.Length: a.Channels = int.Parse(args[++i]); break;
                case "--endpoint" when i + 1 < args.Length: a.EndpointIndex = int.Parse(args[++i]); break;
                case "--pid" when i + 1 < args.Length: a.TargetPid = uint.Parse(args[++i]); break;
                case "--include": a.IncludeMode = true; break;
                case "--no-keepalive": a.NoKeepAlive = true; break;
                case "--sessions": a.ShowSessions = true; break;
                case "--selftest": a.SelfTest = true; break;
                case "--rebuild":
                    a.RebuildIntervalMs = i + 1 < args.Length && int.TryParse(args[i + 1], out int rb) ? rb : 1000;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) i++;
                    break;
                case "--cycles":
                    a.Cycles = i + 1 < args.Length && int.TryParse(args[i + 1], out int cy) ? cy : 20;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) i++;
                    break;
                case "--watch":
                    a.WatchSeconds = i + 1 < args.Length && int.TryParse(args[i + 1], out int ws) ? ws : 30;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) i++;
                    break;
                case "--tone":
                    // 幅度是可选的下一个参数；下一个是别的开关时用默认 0.5
                    a.ToneAmplitude = i + 1 < args.Length && float.TryParse(args[i + 1], out float amp)
                                    ? amp : 0.5f;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) i++;
                    break;
            }
        }
        return a;
    }
}

static class OptionExtensions
{
    public static string ToFormatString(this AudioCaptureOptions o) =>
        $"{o.SampleRate} Hz / {o.Channels}ch / 32-bit float";
}

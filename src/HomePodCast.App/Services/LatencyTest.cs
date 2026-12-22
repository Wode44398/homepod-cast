using System.Text;
using HomePodCast.App.Contracts;
using HomePodCast.Audio.Capture;

namespace HomePodCast.App.Services;

/// <summary>
/// 声学端到端延迟测量：麦克风录音对参考信号，量「电脑出声 → HomePod 出声」差多久。
///
/// <para><b>为什么非要用麦克风。</b>协议层测不出这个数：HomePod 对"音频能不能解密"零反馈
/// （<c>probe-realdevice.md</c> §5.2），我们能看到的只有"包发出去了"。用户真正关心的
/// 「电脑出声到音箱出声差多久」只能靠声音本身来量。</para>
///
/// <para><b>方法：突发噪声 + 起点对表。</b>在电脑上放一串间隔随机的 120 ms 噪声脉冲，
/// 同时开两路采集 —— 参考 loopback（电脑在什么时刻放出了每个脉冲）和麦克风（房间里什么时刻听到）。
/// 两边各自找出「从安静突然变响」的时刻，逐个相减，取中位数。十来个脉冲的差值彼此只差一两毫秒
/// 就说明量准了；麦克风没听到、或听到的不是这串脉冲，一眼就能从那张表上看出来。</para>
///
/// <para><b>走过的弯路</b>（都在这台真机上试过）：
/// <list type="bullet">
/// <item>连续白噪声 + 包络互相关：包络是平的，相关 ≈ 0。</item>
/// <item>音乐 + 互相关：节拍有周期性，冒出等间距假峰（测出过 1958 ms 的假值）。</item>
/// <item>连续调制噪声 + 互相关：有线麦克风可以；蓝牙耳机的通话麦克风带降噪，把它当环境噪声压掉了，
///   相关系数 0.16，和随机无异。</item>
/// <item>突发噪声 + 互相关：突发之间会部分匹配，出多个假峰。所以改成直接对起点。</item>
/// </list></para>
///
/// <para><b>绝对值里含麦克风自己的延迟。</b>蓝牙通话麦克风从拾音到电脑拿到数据要几十毫秒，
/// 它原样加在测量值上。不同档位、新旧版本之间的<b>差值</b>不受影响。</para>
///
/// 用法：<c>HomePodCast.exe --latency-test [--buffer-ms N] [--mic 名字片段] [--endpoint 播放设备片段]
/// [--system-mix] [--no-noise] [--quality] [--seconds N] [--volume N]</c>
/// 另有 <c>--play-noise 秒数</c>：只放测试音（给「系统声音」那一路当外部音源用，见 <see cref="PlayNoise"/>）。
/// </summary>
public static class LatencyTest
{
    /// <summary>包络采样率（Hz）。1 kHz = 1 ms 分辨率，对这个量级足够，运算量也压得住。</summary>
    private const int EnvelopeRate = 1000;

    /// <summary>互相关搜索的最大滞后（秒）。</summary>
    private const double MaxLagSec = 3.0;

    /// <summary>小于这个滞后的峰算"电脑扬声器直达"，大于的算"经过 HomePod"。</summary>
    private const double DirectPathMaxSec = 0.15;

    /// <summary>
    /// <c>--play-noise 秒数 [--endpoint 片段] [--noise-amp 百分比] [--steady]</c>：只放测试音然后退出。
    ///
    /// 为什么要单独一个进程来放：「系统声音」那一路是进程 loopback、排除我们自己的进程树，
    /// 测量工具自己放的声音它抓不到（这正是它不会自激的原因）。所以测那一路时，
    /// 测试音必须由另一个不相干的进程放出来。
    /// </summary>
    public static int PlayNoise(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        int seconds = ArgInt(args, "--play-noise", 12);
        double amp = ArgInt(args, "--noise-amp", 30) / 100.0;
        bool steady = HasFlag(args, "--steady");
        string? endpointId = ResolveRenderEndpoint(ArgString(args, "--endpoint"));
        using NoiseTrack noise = NoiseTrack.Play(seconds, amp, endpointId, bursts: !steady);
        Console.WriteLine($"  正在放{(steady ? "连续噪声" : "突发噪声")}（幅度 {amp:P0}），{seconds} 秒后退出");
        Thread.Sleep(seconds * 1000 + 300);
        return 0;
    }

    /// <summary>
    /// <c>--capture-compare 秒数 --endpoint 片段</c>：同一段声音，端点 loopback 和进程 loopback
    /// 各自是什么时刻<b>交到我们手里</b>的。测试音要由另一个进程放（进程 loopback 排除自己）。
    /// 结果决定「系统声音」走哪条采集路径：进程 loopback 与系统音量无关，但如果它交付得晚，那是实打实的延迟。
    /// </summary>
    public static int CaptureCompare(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        int seconds = ArgInt(args, "--capture-compare", 8);
        int bufferMs = ArgInt(args, "--pl-buffer-ms", 0);
        int rate = ArgInt(args, "--rate", 48000);
        string? endpointId = ResolveRenderEndpoint(ArgString(args, "--endpoint"));
        bool compensate = Array.Exists(args, a => a == "--compensate");
        // --ep-volume 0..100：临时把这个端点的 Windows 音量改成它，测完改回原值（不碰静音）。
        int epVolume = ArgInt(args, "--ep-volume", -1);
        EndpointVolumeState? before = EndpointVolume.TryRead(endpointId);
        if (before is { } b0)
            Console.WriteLine(FormattableString.Invariant($"  端点音量：{b0.Scalar * 100:F0}%（{b0.LevelDb:F2} dB，最小 {b0.MinDb:F2} dB） 静音={b0.Muted} 硬件位=0x{b0.HardwareSupport:X} 可补偿={b0.CanCompensate}"));
        try
        {
            if (epVolume >= 0 && before is not null)
            {
                EndpointVolume.TrySetScalar(endpointId, epVolume / 100f);
                if (EndpointVolume.TryRead(endpointId) is { } b1)
                    Console.WriteLine(FormattableString.Invariant($"  临时改成：{b1.Scalar * 100:F0}%（{b1.LevelDb:F2} dB） 可补偿={b1.CanCompensate} 应补 {b1.CompensationDb:F2} dB"));
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 200; i++) EndpointVolume.TryRead(endpointId);
            Console.WriteLine(FormattableString.Invariant($"  整套读一次音量（含开设备）：{sw.Elapsed.TotalMilliseconds / 200:F3} ms"));
            return CaptureCompareCore(seconds, bufferMs, rate, endpointId, compensate);
        }
        finally
        {
            if (epVolume >= 0 && before is { } b2)
            {
                EndpointVolume.TrySetScalar(endpointId, b2.Scalar);
                if (EndpointVolume.TryRead(endpointId) is { } b3)
                    Console.WriteLine(FormattableString.Invariant($"  端点音量已改回 {b3.Scalar * 100:F0}%（静音={b3.Muted}）"));
            }
        }
    }

    private static int CaptureCompareCore(int seconds, int bufferMs, int rate, string? endpointId, bool compensate)
    {
        var ep = new ArrivalRecorder();
        var pl = new ArrivalRecorder();
        using var endpoint = new WasapiLoopbackCapture(
            new AudioCaptureOptions { SampleRate = rate, Channels = 1 }, endpointId,
            silentRenderKeepAlive: true, compensateEndpointVolume: compensate);
        using var process = new ProcessLoopbackCapture(
            new AudioCaptureOptions { SampleRate = rate, Channels = 1, BufferDurationMs = bufferMs },
            (uint)Environment.ProcessId, ProcessLoopbackMode.ExcludeProcessTree);
        endpoint.DataAvailable += ep.OnData;
        process.DataAvailable += pl.OnData;
        endpoint.Faulted += ex => Console.WriteLine($"  ⚠ 端点 loopback 出错：{ex.Message}");
        process.Faulted += ex => Console.WriteLine($"  ⚠ 进程 loopback 出错：{ex.Message}");
        endpoint.Start();
        process.Start();
        Thread.Sleep(seconds * 1000);
        endpoint.Stop();
        process.Stop();

        Console.WriteLine($"  端点 loopback：{ep.Count / (double)rate:F1} 秒，{ep.Packets} 包，缓冲 {endpoint.BufferFrames} 帧，"
                          + $"包时间戳比到手时刻早 {ep.MeanStampLeadMs:F1} ms（负数 = 时间戳在未来）");
        Console.WriteLine($"  进程 loopback：{pl.Count / (double)rate:F1} 秒，{pl.Packets} 包，缓冲 {process.BufferFrames} 帧，"
                          + $"包时间戳比到手时刻早 {pl.MeanStampLeadMs:F1} ms");

        Console.WriteLine(FormattableString.Invariant($"  响度（整段 RMS）：端点 {ep.RmsDb:F2} dBFS，进程 {pl.RmsDb:F2} dBFS，端点比进程 {ep.RmsDb - pl.RmsDb:+0.00;-0.00} dB；补偿={(compensate ? "开" : "关")} 正在补 {endpoint.CompensationDb:F2} dB 可补={endpoint.CompensationUsable}"));
        Console.WriteLine(FormattableString.Invariant($"VOLRESULT epDb={ep.RmsDb:F2} plDb={pl.RmsDb:F2} diffDb={ep.RmsDb - pl.RmsDb:F2} compDb={endpoint.CompensationDb:F2} usable={endpoint.CompensationUsable}"));
        List<double> epOn = ep.OnsetArrivalsMs(rate);
        List<double> plOn = pl.OnsetArrivalsMs(rate);
        Console.WriteLine($"  端点 loopback 突发到手时刻（ms）：{string.Join(' ', epOn.Take(12).Select(x => x.ToString("F0")))}");
        Console.WriteLine($"  进程 loopback 突发到手时刻（ms）：{string.Join(' ', plOn.Take(12).Select(x => x.ToString("F0")))}");
        var diffs = new List<double>();
        foreach (double e in epOn)
        {
            double best = plOn.Select(p => p - e).Where(d => Math.Abs(d) < 200).DefaultIfEmpty(double.NaN)
                              .OrderBy(Math.Abs).First();
            if (!double.IsNaN(best)) diffs.Add(best);
        }
        diffs.Sort();
        if (diffs.Count == 0) { Console.WriteLine("❌ 两路没有对得上的突发"); return 1; }
        Console.WriteLine($"  进程 loopback 比端点 loopback 晚到手：中位数 {diffs[diffs.Count / 2]:F1} ms"
                          + $"（全部：{string.Join(' ', diffs.Select(d => d.ToString("F0")))}）");
        Console.WriteLine(FormattableString.Invariant($"RESULT plLateMs={diffs[diffs.Count / 2]:F1} epStampLeadMs={ep.MeanStampLeadMs:F1} plStampLeadMs={pl.MeanStampLeadMs:F1} plBuffer={process.BufferFrames} epBuffer={endpoint.BufferFrames}"));
        return 0;
    }

    /// <summary>记下每包「到手的时刻」（墙钟）和它自带的时间戳，外加整段波形。</summary>
    private sealed class ArrivalRecorder
    {
        private float[] _samples = new float[48000 * 30];
        private readonly List<(int Start, long ArrivalTicks)> _marks = [];
        private readonly long _origin = System.Diagnostics.Stopwatch.GetTimestamp();
        private double _stampLeadSum;
        private int _stampLeadCount;

        public int Count { get; private set; }
        public int Packets => _marks.Count;

        public double RmsDb
        {
            get
            {
                double sum = 0;
                for (int i = 0; i < Count; i++) sum += (double)_samples[i] * _samples[i];
                return Count == 0 || sum <= 0 ? -200 : 10 * Math.Log10(sum / Count);
            }
        }
        public double MeanStampLeadMs => _stampLeadCount == 0 ? double.NaN : _stampLeadSum / _stampLeadCount;

        public void OnData(ReadOnlySpan<float> interleaved, in CapturedAudioInfo info)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (info.IsInjectedSilence) { /* 补零块也照记，时间轴要连续 */ }
            int n = Math.Min(info.FrameCount * info.Format.Channels, interleaved.Length);
            while (Count + n > _samples.Length) Array.Resize(ref _samples, _samples.Length * 2);
            interleaved[..n].CopyTo(_samples.AsSpan(Count));
            _marks.Add((Count, now));
            if (info.Qpc100ns > 0)
            {
                // QPC 100ns → 与 Stopwatch 同源。时间戳指的是这一包第一帧的时刻。
                double nowMs = now * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double stampMs = info.Qpc100ns / 10_000.0;
                _stampLeadSum += nowMs - stampMs;
                _stampLeadCount++;
            }
            Count += n;
        }

        /// <summary>每个突发起点所在的那一包是什么时刻到手的（相对本记录器创建时刻，ms）。</summary>
        public List<double> OnsetArrivalsMs(int rate)
        {
            float[] env = Envelope(_samples, Count, rate);
            var result = new List<double>();
            foreach (int onsetMs in Onsets(env))
            {
                int sample = onsetMs * (rate / EnvelopeRate);
                int idx = _marks.FindLastIndex(m => m.Start <= sample);
                if (idx < 0) continue;
                result.Add((_marks[idx].ArrivalTicks - _origin) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            }
            return result;
        }
    }

    public static async Task<int> RunAsync(string[] args, AppSettings settings)
    {
        Console.OutputEncoding = Encoding.UTF8;

        int seconds = ArgInt(args, "--seconds", 10);
        string? micName = ArgString(args, "--mic");

        // 缓冲提前量：--buffer-ms 优先，其次 --latency（帧）。都不给就用设置里的档位。可以是负数。
        int bufferMs = ArgInt(args, "--buffer-ms", int.MinValue);
        int bufferFrames = ArgInt(args, "--latency", int.MinValue);
        if (bufferMs != int.MinValue) settings.LatencyFrames = (int)Math.Round(bufferMs * 44.1);
        else if (bufferFrames != int.MinValue) settings.LatencyFrames = bufferFrames;

        bool ownNoise = !HasFlag(args, "--no-noise");
        bool steady = HasFlag(args, "--steady");
        bool quality = HasFlag(args, "--quality");
        bool systemMix = HasFlag(args, "--system-mix");
        double noiseAmp = ArgInt(args, "--noise-amp", 30) / 100.0;
        int? volume = ArgInt(args, "--volume", -1) is var v and >= 0 ? v : null;
        // --ep-volume 0..100：测量期间临时把播放设备的 Windows 音量改成它，测完改回原值（不碰静音）。
        // 用来验证「HomePod 的响度与 Windows 音量无关」：两次不同的 --ep-volume，micDb 应该一样。
        int epVolume = ArgInt(args, "--ep-volume", -1);
        settings.StreamOnConnect = true;

        var log = new SessionLog();
        void Say(string m) { Console.WriteLine($"  {m}"); log.Write(m); }

        using var discovery = new MdnsDeviceDiscovery();
        using var audio = new WasapiAudioSourceProvider(watchDevices: false);
        using var controller = new AirplayStreamController(audio.CreateCapture, settings, Say);

        // --endpoint：测试音放到哪个播放设备、参考 loopback 抓哪个。
        // 推流的音源默认也用它（端点 loopback）；带 --system-mix 则用「系统声音」（进程 loopback），
        // 那时测试音得由另一个进程放（--no-noise + 另起一个 --play-noise）。
        // 不给 --endpoint 就全走系统默认设备（注意：插上蓝牙耳机当麦克风时，默认设备会被 Windows 换成耳机）。
        string? endpointId = ResolveRenderEndpoint(ArgString(args, "--endpoint"));
        if (systemMix) await audio.SelectSystemMixAsync().ConfigureAwait(false);
        else if (endpointId is not null) await audio.SelectEndpointAsync(endpointId).ConfigureAwait(false);
        else await audio.RestoreAsync(settings, Say).ConfigureAwait(false);
        if (systemMix && ownNoise)
            Console.WriteLine("  ⚠ --system-mix 抓不到本进程自己放的测试音，请配合 --no-noise 并另起一个 --play-noise 进程");

        Console.WriteLine("=== 1. 连接并开始推流 ===");
        await discovery.StartAsync().ConfigureAwait(false);
        DiscoveredDevice? target = discovery.Devices.FirstOrDefault(
            d => d is { Generation: AirPlayGeneration.AirPlay2, IsSelectable: true, RequiresPassword: false });
        if (target is null) { Console.WriteLine("❌ 没找到可连的 AirPlay 2 设备"); return 1; }

        await controller.ConnectAsync(target).ConfigureAwait(false);
        if (!await WaitForStateAsync(controller, SessionState.Streaming, 15000).ConfigureAwait(false))
        {
            Console.WriteLine($"❌ 没能进入推流状态：{controller.Snapshot.State} {controller.Snapshot.ErrorMessage}");
            await controller.DisconnectAsync().ConfigureAwait(false);
            return 1;
        }
        double targetMs = settings.LatencyFrames * 1000.0 / 44100.0;
        Console.WriteLine($"  已连接 {target.Name} 并开始推流，缓冲提前量目标 {targetMs:F0} ms");

        // 测量期间可以临时提高设备音量：麦克风收到多少 HomePod 的声音直接决定测不测得出来。
        // 用完必须还原 —— AirPlay 的音量就是设备音量，会留在 HomePod 上。
        int originalVolume = controller.Volume;
        if (volume is { } vol)
        {
            await controller.SetVolumeAsync(vol).ConfigureAwait(false);
            Console.WriteLine($"  设备音量临时调到 {vol}%（{controller.VolumeDbfs:F1} dBFS），"
                              + $"测完还原成 {originalVolume}%");
        }

        EndpointVolumeState? epBefore = epVolume >= 0 ? EndpointVolume.TryRead(endpointId) : null;
        if (epBefore is { } eb && EndpointVolume.TrySetScalar(endpointId, epVolume / 100f))
        {
            EndpointVolumeState? now = EndpointVolume.TryRead(endpointId);
            Console.WriteLine(FormattableString.Invariant(
                $"  Windows 音量临时从 {eb.Scalar * 100:F0}% 改成 {(now?.Scalar ?? 0) * 100:F0}%（{now?.LevelDb ?? 0:F1} dB，静音={eb.Muted} 不动），测完改回"));
        }

        int code;
        try
        {
            // 等起流对齐做完（0.35 秒）再多等一会儿，让设备那头也稳定下来。
            await Task.Delay(2000).ConfigureAwait(false);

            // --switch-buffer-ms M：先按 --buffer-ms 推起来，再像界面那样切到 M，然后才量。
            // 量出来的要是 M 那一档的延迟，才说明「切换延迟」真的生效了。
            int switchMs = ArgInt(args, "--switch-buffer-ms", int.MinValue);
            if (switchMs != int.MinValue)
            {
                int frames = (int)Math.Round(switchMs * 44.1);
                settings.LatencyFrames = frames;                         // 和界面的顺序一样：先写设置，再调控制器
                await controller.SetLatencyAsync(frames).ConfigureAwait(false);
                bool ok = await WaitForStateAsync(controller, SessionState.Streaming, 15000).ConfigureAwait(false);
                Console.WriteLine($"  ⇄ 推流中切档：{targetMs:F0} ms → {switchMs} ms，切完状态 {controller.Snapshot.State}"
                                  + (ok ? "" : "（没回到推流！）"));
                await Task.Delay(2000).ConfigureAwait(false);
            }

            // --restart：停止推流 → 再开始，然后才量。量得出来 = 停了再开 HomePod 真的又出声了。
            if (HasFlag(args, "--restart"))
            {
                await controller.StopStreamingAsync().ConfigureAwait(false);
                Console.WriteLine($"  ⟳ 停止推流，状态 {controller.Snapshot.State}");
                await Task.Delay(1500).ConfigureAwait(false);
                await controller.StartStreamingAsync().ConfigureAwait(false);
                bool ok = await WaitForStateAsync(controller, SessionState.Streaming, 15000).ConfigureAwait(false);
                Console.WriteLine($"  ⟳ 再开始，状态 {controller.Snapshot.State}" + (ok ? "" : "（没回到推流！）"));
                await Task.Delay(2000).ConfigureAwait(false);
            }

            Console.WriteLine($"\n=== 2. 同时录参考信号与麦克风 {seconds} 秒 ===");
            string? micId = FindMicrophone(micName);
            if (micName is not null && micId is null)
                Console.WriteLine($"  ⚠ 没找到名字含「{micName}」的录音设备，改用系统默认");

            var micRec = new Recorder();
            var loopRec = new Recorder();
            using var mic = new WasapiMicrophoneCapture(
                new AudioCaptureOptions { SampleRate = 48000, Channels = 1, ZeroFillOnStall = false }, micId);
            using var loop = new WasapiLoopbackCapture(
                new AudioCaptureOptions { SampleRate = 48000, Channels = 1 }, endpointId,
                silentRenderKeepAlive: true, compensateEndpointVolume: true);
            mic.DataAvailable += micRec.OnData;
            loop.DataAvailable += loopRec.OnData;
            mic.Faulted += ex => Console.WriteLine($"  ⚠ 麦克风出错：{ex.Message}");

            mic.Start();
            loop.Start();

            using NoiseTrack? noise = ownNoise
                ? NoiseTrack.Play(seconds + 2, noiseAmp, endpointId, bursts: !steady && !quality)
                : null;
            Console.WriteLine(ownNoise
                ? $"  正在放测试噪声（幅度 {noiseAmp:P0}），{seconds} 秒后自动停"
                : "  测试音由外部进程提供");

            // 录音期间每 100 ms 读一次控制器自己量的缓冲提前量，
            // 用来把声学实测拆成「提前量」+「其余固定部分」。
            var leads = new List<double>();
            DiagnosticsSnapshot before = controller.ReadDiagnostics();
            for (int i = 0; i < seconds * 10; i++)
            {
                await Task.Delay(100).ConfigureAwait(false);
                DiagnosticsSnapshot d = controller.ReadDiagnostics();
                if (d.EstimatedLatencyMs > 0) leads.Add(d.BufferActualMs);
            }
            mic.Stop();
            loop.Stop();
            DiagnosticsSnapshot after = controller.ReadDiagnostics();
            double leadAvg = leads.Count > 0 ? leads.Average() : double.NaN;
            Console.WriteLine($"  缓冲提前量：目标 {after.BufferTargetMs:F0} ms，实测均值 {leadAvg:F1}"
                              + $"（{(leads.Count > 0 ? leads.Min() : double.NaN):F1} … {(leads.Count > 0 ? leads.Max() : double.NaN):F1}），"
                              + $"界面显示的延迟 {after.EstimatedLatencyMs} ms");
            Console.WriteLine($"  录音期间：发包 {after.PacketsSent - before.PacketsSent}"
                              + $"，重传请求 {after.RetransmitRequests - before.RetransmitRequests}"
                              + $"，补 {after.PaddedPackets} 包 / 丢 {after.DroppedPackets} 包"
                              + $"，采集断点 {after.CaptureDiscontinuities}，时钟微调 {after.ClockDriftPpm:F1} ppm"
                              + $"，对表 {after.TimingAgeMs} ms 前，采集 {after.CaptureBackend}，状态 {controller.Snapshot.State}");
            Console.WriteLine($"  麦克风 {micRec.Count / 48000.0:F1} 秒，参考 {loopRec.Count / 48000.0:F1} 秒");

            Console.WriteLine("\n=== 3. 分析 ===");
            int measuredMs = -1, agree = 0, pairs = 0;
            double micDb = double.NaN;
            string extra = "";
            if (quality)
            {
                code = AnalyzeQuality(micRec, 48000, out string holes);
                extra = " " + holes;
            }
            else
            {
                code = Analyze(micRec, loopRec, 48000, out measuredMs, out agree, out pairs, out micDb);
            }

            Console.WriteLine(FormattableString.Invariant(
                $"RESULT targetMs={after.BufferTargetMs:F0} leadMs={leadAvg:F1} shownMs={after.EstimatedLatencyMs} measuredMs={measuredMs} agree={agree}/{pairs} micDb={micDb:F1} retrans={after.RetransmitRequests - before.RetransmitRequests} pad={after.PaddedPackets} drop={after.DroppedPackets} gaps={after.CaptureDiscontinuities} backend={after.CaptureBackend} code={code} state={controller.Snapshot.State}{extra}"));
        }
        finally
        {
            if (epBefore is { } restore)
            {
                EndpointVolume.TrySetScalar(endpointId, restore.Scalar);
                Console.WriteLine(FormattableString.Invariant(
                    $"  Windows 音量已改回 {(EndpointVolume.TryRead(endpointId)?.Scalar ?? -1) * 100:F0}%"));
            }
            // 音量必须还原：AirPlay 的音量就是设备音量，会话结束后留在 HomePod 上。
            // 放在 finally 里：中途抛异常也要还原（提交历史里有过一次真把设备留在别的音量上）。
            if (volume is not null)
            {
                await controller.SetVolumeAsync(originalVolume).ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);   // 给 SET_PARAMETER 一个往返
                Console.WriteLine($"  设备音量已还原成 {originalVolume}%（{controller.VolumeDbfs:F1} dBFS）");
            }
            await controller.DisconnectAsync().ConfigureAwait(false);
            await discovery.StopAsync().ConfigureAwait(false);
        }
        return code;
    }

    private static async Task<bool> WaitForStateAsync(AirplayStreamController controller, SessionState want, int timeoutMs)
    {
        for (int waited = 0; waited < timeoutMs; waited += 50)
        {
            SessionState s = controller.Snapshot.State;
            if (s == want) return true;
            if (s == SessionState.Failed) return false;
            await Task.Delay(50).ConfigureAwait(false);
        }
        return controller.Snapshot.State == want;
    }

    /// <summary>
    /// 突发起点对表。返回 0 = 量出来了。<paramref name="micDb"/> 是麦克风听到的突发的电平
    /// （包络 99 分位，dBFS）—— 比较不同系统音量下它变不变，就知道 HomePod 的响度受不受系统音量影响。
    /// </summary>
    private static int Analyze(Recorder mic, Recorder loop, int rate,
                               out int measuredMs, out int agree, out int pairs, out double micDb)
    {
        measuredMs = -1;
        agree = 0;
        pairs = 0;
        micDb = double.NaN;

        float[] micEnv = Envelope(mic.Samples, mic.Count, rate);
        float[] loopEnv = Envelope(loop.Samples, loop.Count, rate);

        // 两路是先后 Start 的，起点差多少是随机的（蓝牙麦克风要将近一秒才出数）。
        // 用各自第一包的 QPC 时间戳对齐：真实延迟 = 麦克风起点时刻 + 起点差 − 参考起点时刻。
        if (mic.FirstQpc100ns <= 0 || loop.FirstQpc100ns <= 0)
        {
            Console.WriteLine($"❌ 拿不到采集时间戳（麦克风 {mic.FirstQpc100ns}，参考 {loop.FirstQpc100ns}），两路对不齐");
            return 1;
        }
        int skewMs = (int)((mic.FirstQpc100ns - loop.FirstQpc100ns) / 10_000);
        Console.WriteLine($"  两路起点相差 {skewMs} ms（正数=麦克风起得晚）");

        if (micEnv.Length < 2000 || loopEnv.Length < 2000)
        {
            Console.WriteLine("❌ 录到的太短，没法分析");
            return 1;
        }

        double micLevel = Rms(micEnv), loopLevel = Rms(loopEnv);
        micDb = PercentileDb(micEnv, 0.99);
        Console.WriteLine($"  平均能量：麦克风 {Db(micLevel)} dB，参考 {Db(loopLevel)} dB；"
                          + $"麦克风突发电平 {micDb:F1} dB，参考突发电平 {PercentileDb(loopEnv, 0.99):F1} dB");
        if (loopLevel < 1e-4)
        {
            Console.WriteLine("❌ 参考信号基本是静音 —— 测试音没放出来，或 --endpoint 指错了设备。");
            return 1;
        }
        if (micLevel < 1e-4)
        {
            Console.WriteLine("❌ 麦克风基本没收到声音 —— 检查麦克风是否被静音、是否选错了设备。");
            return 1;
        }

        List<int> loopOnsets = Onsets(loopEnv);
        List<int> micOnsets = Onsets(micEnv);
        Console.WriteLine($"  参考信号突发起点 {loopOnsets.Count} 个（ms）：{string.Join(' ', loopOnsets.Take(16))}");
        Console.WriteLine($"  麦克风突发起点   {micOnsets.Count} 个（ms，已加起点差）："
                          + string.Join(' ', micOnsets.Take(16).Select(o => o + skewMs)));
        if (loopOnsets.Count < 3 || micOnsets.Count < 3)
        {
            Console.WriteLine("❌ 突发太少，测不出来。HomePod 可能没出声，或者麦克风离它太远。");
            return 1;
        }

        // 每个参考起点找它之后最近的麦克风起点，取差值的中位数。
        var diffs = new List<int>();
        foreach (int lo in loopOnsets)
        {
            int best = micOnsets.Select(mo => mo + skewMs - lo).Where(d => d is > 0 and < 3000)
                                .DefaultIfEmpty(-1).Min();
            if (best > 0) diffs.Add(best);
        }
        diffs.Sort();
        if (diffs.Count == 0)
        {
            Console.WriteLine("❌ 麦克风的突发没有一个落在参考突发之后 3 秒内");
            return 1;
        }

        int median = diffs[diffs.Count / 2];
        pairs = diffs.Count;
        agree = diffs.Count(d => Math.Abs(d - median) <= 5);
        Console.WriteLine($"  起点差：中位数 {median} ms（{pairs} 对里 {agree} 对落在 ±5 ms 内；全部：{string.Join(' ', diffs)}）");

        if (pairs < 5 || agree * 2 <= pairs)
        {
            Console.WriteLine("❌ 起点差彼此对不上 —— 声音是碎的（缓冲不够、设备来不及放），或麦克风听到的不是这串突发。");
            measuredMs = median;
            return 1;
        }

        measuredMs = median;
        Console.WriteLine();
        Console.WriteLine($"  ★ 实测端到端延迟 = {median} ms（{agree}/{pairs} 对一致；含麦克风自身的延迟）");
        return 0;
    }

    /// <summary>
    /// 连续噪声下数「洞」：麦克风包络里比周围明显低、持续 6 ms 以上的凹陷。
    /// 丢一个包（8 ms）或设备来不及播，在连续噪声里就是这样一个洞。
    /// 以半秒为一块取中位数当参照（蓝牙麦克风的降噪会让电平慢慢变，不能用全程一个门限）。
    /// </summary>
    private static int AnalyzeQuality(Recorder mic, int rate, out string summary)
    {
        float[] env = Envelope(mic.Samples, mic.Count, rate);
        summary = "holes=-1";
        if (env.Length < 3000)
        {
            Console.WriteLine("❌ 录到的太短，没法分析");
            return 1;
        }

        // 5 ms 滑动最大值，抹掉包络里的零点
        var smooth = new float[env.Length];
        for (int i = 0; i < env.Length; i++)
        {
            float m = 0;
            for (int k = Math.Max(0, i - 4); k <= i; k++) if (env[k] > m) m = env[k];
            smooth[i] = m;
        }

        const int block = 500;
        int start = 1500;                       // 开头 1.5 秒不算（降噪还在适应）
        int holes = 0, holeMs = 0, longest = 0, deadBlocks = 0, blocks = 0;
        var blockDb = new List<string>();
        var scratch = new float[block];
        float overall = 0;
        {
            float[] all = (float[])smooth.Clone();
            Array.Sort(all);
            overall = all[all.Length / 2];
        }

        for (int b = start; b + block <= smooth.Length; b += block)
        {
            Array.Copy(smooth, b, scratch, 0, block);
            Array.Sort(scratch);
            float median = scratch[block / 2];
            blocks++;
            blockDb.Add(Db(median));
            if (median < overall * 0.2f) { deadBlocks++; continue; }   // 整块都没声

            float threshold = median * 0.2f;
            int run = 0;
            for (int i = b; i < b + block; i++)
            {
                if (smooth[i] < threshold) { run++; continue; }
                if (run >= 6) { holes++; holeMs += run; longest = Math.Max(longest, run); }
                run = 0;
            }
            if (run >= 6) { holes++; holeMs += run; longest = Math.Max(longest, run); }
        }

        Console.WriteLine($"  麦克风包络中位数 {Db(overall)} dB，各半秒块（dB）：{string.Join(' ', blockDb)}");
        Console.WriteLine($"  洞 {holes} 个，共 {holeMs} ms，最长 {longest} ms；整块无声 {deadBlocks}/{blocks}");
        summary = FormattableString.Invariant($"holes={holes} holeMs={holeMs} longest={longest} dead={deadBlocks}/{blocks}");
        if (overall < 1e-4f)
        {
            Console.WriteLine("❌ 麦克风基本没收到声音");
            return 1;
        }
        return 0;
    }

    private static double PercentileDb(float[] env, double q)
    {
        if (env.Length == 0) return double.NegativeInfinity;
        float[] sorted = (float[])env.Clone();
        Array.Sort(sorted);
        float v = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * q))];
        return v <= 1e-9f ? -200 : 20 * Math.Log10(v);
    }

    private static bool HasFlag(string[] args, string name) =>
        Array.Exists(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>1 ms 一格的峰值包络。用包络而不是原始波形做相关：对房间反射、</summary>
    /// <remarks>两只喇叭频响不同、相位差异都不敏感，只关心"能量什么时候到"。</remarks>
    private static float[] Envelope(float[] samples, int count, int rate)
    {
        int win = rate / EnvelopeRate;
        int bins = count / win;
        var env = new float[Math.Max(0, bins)];
        for (int b = 0; b < bins; b++)
        {
            float peak = 0;
            int start = b * win;
            for (int i = 0; i < win; i++)
            {
                float a = Math.Abs(samples[start + i]);
                if (a > peak) peak = a;
            }
            env[b] = peak;
        }
        return env;
    }

    /// <summary>
    /// 归一化互相关：<c>corr[lag] = corr(mic[t], loop[t-lag])</c>。
    ///
    /// 两条包络都先去均值再除以标准差，这样输出就是 −1…1 的相关系数，
    /// 可以直接拿阈值判断"这个峰算不算数"，而不用管两路的绝对音量差多少。
    /// </summary>
    private static float[] CrossCorrelate(float[] mic, float[] loop, int maxLag)
    {
        int n = Math.Min(mic.Length, loop.Length) - maxLag;
        if (n < EnvelopeRate) return new float[1];

        double[] a = Normalize(mic, maxLag, n);       // 麦克风从 maxLag 处开始取，保证每个滞后都有数据
        var result = new float[maxLag];

        for (int lag = 0; lag < maxLag; lag++)
        {
            double[] b = Normalize(loop, maxLag - lag, n);
            double sum = 0;
            for (int i = 0; i < n; i++) sum += a[i] * b[i];
            result[lag] = (float)(sum / n);
        }
        return result;

        static double[] Normalize(float[] src, int offset, int n)
        {
            var d = new double[n];
            double mean = 0;
            for (int i = 0; i < n; i++) mean += src[offset + i];
            mean /= n;

            double var = 0;
            for (int i = 0; i < n; i++)
            {
                d[i] = src[offset + i] - mean;
                var += d[i] * d[i];
            }
            double sd = Math.Sqrt(var / n);
            if (sd < 1e-12) sd = 1;
            for (int i = 0; i < n; i++) d[i] /= sd;
            return d;
        }
    }

    /// <summary>
    /// 找包络里「从安静突然变响」的时刻（ms）。门限取整段最大值的 30%，
    /// 要求之前 80 ms 都在门限的一半以下（真正的起点，而不是突发中间的起伏）。
    /// </summary>
    private static List<int> Onsets(float[] env)
    {
        var result = new List<int>();
        if (env.Length < 200) return result;

        // 5 ms 滑动最大值，抹掉包络里的零点
        var smooth = new float[env.Length];
        for (int i = 0; i < env.Length; i++)
        {
            float m = 0;
            for (int k = Math.Max(0, i - 4); k <= i; k++) if (env[k] > m) m = env[k];
            smooth[i] = m;
        }

        float[] sorted = (float[])smooth.Clone();
        Array.Sort(sorted);
        float top = sorted[(int)(sorted.Length * 0.99)];      // 99 分位当"最大值"，不被单个尖刺带偏
        float high = top * 0.30f, low = top * 0.15f;
        if (top < 1e-4f) return result;

        // 状态机：连续安静满 80 ms 才"上膛"，上膛后第一次越过高门限记一个起点。
        // 低、高门限之间的样本只打断安静计数，不解除上膛 —— 上升沿本身要走几毫秒。
        int quiet = 0;
        bool armed = false;
        for (int i = 0; i < smooth.Length; i++)
        {
            if (smooth[i] < low)
            {
                if (++quiet >= 80) armed = true;
                continue;
            }
            quiet = 0;
            if (smooth[i] >= high && armed)
            {
                result.Add(i);
                armed = false;
            }
        }
        return result;
    }

    private static (int Lag, float R) BestPeak(float[] corr, int from, int to)
    {
        int best = from;
        for (int i = from; i <= to && i < corr.Length; i++)
            if (corr[i] > corr[best]) best = i;
        return (best, corr.Length > best ? corr[best] : 0f);
    }

    private static double Rms(float[] v)
    {
        double s = 0;
        foreach (float x in v) s += (double)x * x;
        return v.Length == 0 ? 0 : Math.Sqrt(s / v.Length);
    }

    private static string Db(double v) => v <= 1e-9 ? "-∞" : $"{20 * Math.Log10(v):F1}";

    /// <summary>按名字片段或 ID 片段找一个渲染端点。null/找不到 = 用默认设备。</summary>
    private static string? ResolveRenderEndpoint(string? fragment)
    {
        var all = AudioEndpointList.GetRenderEndpoints();
        Console.WriteLine($"  播放设备 {all.Count} 个：");
        foreach (var e in all)
            Console.WriteLine($"    · {e.FriendlyName}{(e.IsDefaultConsole ? "（默认）" : "")}  {e.Id}  {e.MixFormat}");
        if (fragment is null) return null;
        foreach (var e in all)
        {
            if (!e.FriendlyName.Contains(fragment, StringComparison.OrdinalIgnoreCase)
                && !e.Id.Contains(fragment, StringComparison.OrdinalIgnoreCase)) continue;
            Console.WriteLine($"  → 测试音与参考 loopback 用：{e.FriendlyName}");
            return e.Id;
        }
        Console.WriteLine($"  ⚠ 没找到含「{fragment}」的播放设备，改用系统默认");
        return null;
    }

    private static string? FindMicrophone(string? nameFragment)
    {
        List<CaptureEndpointEntry> all = AudioSourceEndpoints.GetActiveCaptureEndpoints();
        Console.WriteLine($"  可用录音设备 {all.Count} 个：");
        foreach (CaptureEndpointEntry e in all) Console.WriteLine($"    · {e.Name}");

        if (nameFragment is null) return null;
        foreach (CaptureEndpointEntry e in all)
        {
            if (!e.Name.Contains(nameFragment, StringComparison.OrdinalIgnoreCase)) continue;
            Console.WriteLine($"  → 选中：{e.Name}");
            return e.Id;
        }
        return null;
    }

    private static int ArgInt(string[] args, string name, int fallback)
    {
        int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out int v) ? v : fallback;
    }

    private static string? ArgString(string[] args, string name)
    {
        int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>把采集来的帧攒起来。单声道 float。</summary>
    private sealed class Recorder
    {
        // 用字段而不是属性：Array.Resize 要 ref，属性传不进去。
        private float[] _samples = new float[48000 * 60];

        public float[] Samples => _samples;
        public int Count { get; private set; }

        /// <summary>
        /// 第一包的 QPC（100ns 单位）。两路采集是先后 Start 的，两次之间隔多久完全随机；
        /// 不拿它对齐的话，互相关算出来的"滞后"里混着这个任意偏移，绝对值毫无意义。
        /// </summary>
        public long FirstQpc100ns { get; private set; } = -1;

        public void OnData(ReadOnlySpan<float> interleaved, in CapturedAudioInfo info)
        {
            // 取第一个**有效**时间戳（首包可能是墙钟补零、没有时间戳），
            // 再按当时已经收了多少帧回推到"第 0 帧对应的时刻"。
            // 只认第一包的话，碰上补零开头就永远拿不到时间戳，对齐会被整个跳过。
            if (FirstQpc100ns < 0 && info.Qpc100ns > 0)
                FirstQpc100ns = info.Qpc100ns - Count * 10_000_000L / info.Format.SampleRate;
            int n = Math.Min(info.FrameCount * info.Format.Channels, interleaved.Length);
            while (Count + n > _samples.Length) Array.Resize(ref _samples, _samples.Length * 2);
            interleaved[..n].CopyTo(_samples.AsSpan(Count));
            Count += n;
        }
    }
}

/// <summary>
/// 测量用的白噪声激励。
///
/// 为什么必须是噪声而不是音乐：互相关要求激励的**自相关是一根尖针**。
/// 白噪声正好如此；音乐则带着节拍与小节的周期性，自相关上有一串等间距的旁瓣，
/// 于是互相关曲线上会冒出一串假峰 —— 真机第一次测就被这个坑到，报出个 1958 ms 的假值。
/// </summary>
internal sealed class NoiseTrack : IDisposable
{
    private readonly HomePodCast.Audio.Capture.TestSignalPlayer _player;
    private NoiseTrack(HomePodCast.Audio.Capture.TestSignalPlayer p) => _player = p;

    /// <param name="endpointId">放到哪个播放设备；null = 系统默认。</param>
    /// <param name="bursts">true = 突发噪声（120 ms 响、随机 350–900 ms 静），false = 连续调制噪声。</param>
    public static NoiseTrack Play(int seconds, double amplitude, string? endpointId = null, bool bursts = false) =>
        new(HomePodCast.Audio.Capture.TestSignalPlayer.Start(
            endpointId, bursts ? GenerateBursts(seconds, amplitude) : Generate(seconds, amplitude)));

    /// <summary>
    /// 突发噪声：120 ms 的噪声脉冲，脉冲之间隔随机的 350–900 ms 静音。
    ///
    /// 给**通话麦克风**（蓝牙耳机的 HFP 麦）用的激励。那种麦克风带降噪和自动增益，
    /// 连续的噪声会被当成环境噪声压掉 —— 实测连续调制噪声下相关系数只有 0.16，和纯随机无异。
    /// 「安静之后突然响一下」是降噪算法压不掉的，而且每个起点的时刻可以直接读出来对表。
    /// 间隔随机，所以整串突发没有周期，互相关峰唯一。
    /// </summary>
    public static float[] GenerateBursts(int seconds, double amplitude)
    {
        const int rate = 44100;
        int frames = rate * seconds;
        var signal = new float[frames * 2];
        var rng = new Random(4321);
        int burst = rate * 120 / 1000;
        int ramp = rate * 4 / 1000;

        int pos = rate / 2;                                   // 开头留 0.5 秒安静
        while (pos + burst < frames)
        {
            for (int i = 0; i < burst; i++)
            {
                double env = Math.Min(1.0, Math.Min(i, burst - 1 - i) / (double)ramp);
                signal[(pos + i) * 2] = (float)((rng.NextDouble() * 2 - 1) * amplitude * env);
                signal[(pos + i) * 2 + 1] = (float)((rng.NextDouble() * 2 - 1) * amplitude * env);
            }
            pos += burst + rate * (350 + rng.Next(550)) / 1000;
        }
        return signal;
    }

    /// <summary>生成交错立体声 float32 / 44100 Hz 的调制噪声。</summary>
    public static float[] Generate(int seconds, double amplitude)
    {
        const int rate = 44100;
        int frames = rate * seconds;
        var signal = new float[frames * 2];

        // 固定种子：同一段噪声可复现，出了问题好对比。
        var rng = new Random(1234);

        // **必须是调制过的噪声，不能是稳态白噪声。**
        // 我们在**包络域**做互相关，而稳态白噪声的包络几乎是一条直线 ——
        // 去均值之后没剩什么可相关的，实测相关系数只有 0.018（麦克风电平明明有 −27 dB）。
        //
        // 三种激励的对比（都在这台真机上试过）：
        //   稳态白噪声：波形自相关是尖针，但**包络是平的** → 包络相关 ≈ 0，测不出来
        //   音乐      ：包络起伏大，但有节拍/小节的**周期性** → 冒出等间距假峰（测出过 1958 ms 的假值）
        //   调制噪声  ：包络起伏大 **且** 无周期性 → 正是我们要的
        //
        // 这里用采样保持的随机增益：每 20–90 ms 换一个新的随机幅度，段长本身也是随机的，
        // 所以既没有固定的节拍，也没有平坦的包络。
        double gain = 1.0;
        int holdLeft = 0;
        for (int i = 0; i < frames; i++)
        {
            if (holdLeft-- <= 0)
            {
                holdLeft = rate * (20 + rng.Next(70)) / 1000;      // 段长 20–90 ms，随机
                gain = 0.15 + rng.NextDouble() * 0.85;             // 幅度 0.15–1.0，随机
            }

            // 左右**不同**的噪声：两只喇叭不相干，房间里不会形成驻波式的强梳状滤波。
            signal[i * 2] = (float)((rng.NextDouble() * 2 - 1) * gain * amplitude);
            signal[i * 2 + 1] = (float)((rng.NextDouble() * 2 - 1) * gain * amplitude);
        }
        return signal;
    }

    public void Dispose() => _player.Dispose();
}
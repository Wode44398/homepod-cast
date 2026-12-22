using System.Diagnostics;
using System.IO;
using System.Text;
using HomePodCast.App.Contracts;
using HomePodCast.Audio.Capture;

namespace HomePodCast.App.Services;

/// <summary>
/// 无界面端到端冒烟：发现 → 连接 → 推流 N 秒 → 断开，全程打统计。
///
/// 为什么要有它：真机验收是这个项目**唯一**能证明"整条链路真的通"的手段，而
/// 用 UI 自动化去点按钮既不可重复也看不到内部统计。这条路径跑的是和界面**完全相同**的
/// <see cref="AirplayStreamController"/> + <see cref="WasapiAudioSourceProvider"/> +
/// <see cref="MdnsDeviceDiscovery"/>，所以它过了就等于界面那条路也过了。
///
/// <para><b>它证明不了什么</b>：HomePod 对"音频能不能解密"零反馈
/// （<c>probe-realdevice.md</c> §5.2 —— 用错的 shk 推 50 秒，设备照样保持会话、照发 timing、
/// 照请求重传）。所以"统计全绿"只说明协议层没问题，**扬声器到底响没响只能靠耳朵**。</para>
///
/// 用法：<c>HomePodCast.exe --smoke [秒数] [--device &lt;IP或名字&gt;] [--tone]</c>
/// </summary>
public static class SmokeTest
{
    public static async Task<int> RunAsync(string[] args, AppSettings settings)
    {
        Console.OutputEncoding = Encoding.UTF8;

        int seconds = ArgInt(args, "--smoke", 15);
        string? want = ArgString(args, "--device");
        bool tone = Array.Exists(args, a => a.Equals("--tone", StringComparison.OrdinalIgnoreCase));
        int? volume = ArgInt(args, "--volume", -1) is var v and >= 0 ? v : null;
        double toneAmp = ArgInt(args, "--tone-amp", 25) / 100.0;
        bool keepVolume = Array.Exists(args, a => a.Equals("--keep-volume", StringComparison.OrdinalIgnoreCase));
        // 缓冲提前量（毫秒，可为负）。不给就用设置里的档位。
        int bufferMs = ArgInt(args, "--buffer-ms", int.MinValue);
        if (bufferMs != int.MinValue) settings.LatencyFrames = (int)Math.Round(bufferMs * 44.1);
        // 冒烟走「连接 → 手动开始推流」两步，把手动那条路也测到；--auto 则测「连上就推」。
        bool auto = Array.Exists(args, a => a.Equals("--auto", StringComparison.OrdinalIgnoreCase));
        settings.StreamOnConnect = auto;
        int restartAt = ArgInt(args, "--restart-at", 0);          // 第几秒「停止推流 → 再开始」
        int switchAt = ArgInt(args, "--switch-at", 0);            // 第几秒切延迟档
        int switchBufferMs = ArgInt(args, "--switch-buffer-ms", 0);
        bool expectPreempt = Array.Exists(args, a => a.Equals("--expect-preempt", StringComparison.OrdinalIgnoreCase));
        int dropAt = ArgInt(args, "--drop-at", 0);   // 第几秒掐断传输（0 = 不掐）
        if (dropAt > 0) expectPreempt = true;        // 掐断后同样是"看能不能自己回来"

        var log = new SessionLog();
        void Say(string m) { Console.WriteLine($"  {m}"); log.Write(m); }

        using var discovery = new MdnsDeviceDiscovery();
        using var audio = new WasapiAudioSourceProvider(watchDevices: false);
        using var controller = new AirplayStreamController(audio.CreateCapture, settings, Say);

        await audio.RestoreAsync(settings, Say).ConfigureAwait(false);
        Console.WriteLine($"音源：{audio.Kind}"
                          + (audio.CurrentFormat is { } f
                             ? $"  {f.SampleRate} Hz / {f.Channels}ch / {(f.IsFloat ? "float" : "int")}{f.BitsPerSample}"
                               + (f.NeedsResample ? " → 44100/16 重采样" : " → 直通")
                             : ""));

        Console.WriteLine("\n=== 1. 设备发现 ===");
        try { await discovery.StartAsync().ConfigureAwait(false); }
        catch (Exception ex) { Console.WriteLine($"❌ 发现失败：{ex.Message}"); return 1; }

        IReadOnlyList<DiscoveredDevice> found = discovery.Devices;
        foreach (DiscoveredDevice d in found)
            Console.WriteLine($"  {d.Name,-16} {d.ModelText,-20} {d.Address}:{d.Port}  "
                              + $"{d.Generation}{(d.RequiresPassword ? " 需密码" : "")}"
                              + $"{(d.HomeMembersOnly ? " 仅限家庭" : "")}");

        DiscoveredDevice? target = want is null
            ? found.FirstOrDefault(d => d is { Generation: AirPlayGeneration.AirPlay2, IsSelectable: true, RequiresPassword: false })
            : found.FirstOrDefault(d => d.Address.ToString() == want || d.Name.Contains(want, StringComparison.OrdinalIgnoreCase));

        if (target is null)
        {
            Console.WriteLine("❌ 没找到可连的 AirPlay 2 设备");
            return 1;
        }
        Console.WriteLine($"→ 目标：{target.Name}（{target.ModelText}）{target.Address}:{target.Port}");

        Console.WriteLine("\n=== 2. 连接 ===");
        var sw = Stopwatch.StartNew();
        await controller.ConnectAsync(target).ConfigureAwait(false);
        SessionState afterConnect = auto ? SessionState.Streaming : SessionState.Connected;
        if (controller.Snapshot.State != afterConnect)
        {
            Console.WriteLine($"❌ 连接失败：{controller.Snapshot.ErrorMessage ?? controller.Snapshot.State.ToString()}");
            return 1;
        }
        Console.WriteLine($"✅ 已连接{(auto ? "并自动开始推流" : "")}，耗时 {sw.ElapsedMilliseconds} ms");

        DiagnosticsSnapshot info = controller.ReadDiagnostics();
        Console.WriteLine($"  接收端 {info.ReceiverModel} / {info.ReceiverAgent}");
        Console.WriteLine($"  设备当前音量 {controller.VolumeDbfs:F1} dBFS（{controller.Volume}%）");
        Console.WriteLine($"  缓冲提前量目标 {settings.LatencyFrames * 1000 / 44100} ms，"
                          + $"预计端到端 {settings.LatencyFrames * 1000 / 44100 + LatencyPresets.FixedOverheadMs} ms");

        // 测试期间可以临时压低设备音量，用完还原成进场时的值 ——
        // AirPlay 的音量**就是设备音量**，会话结束后会留在 HomePod 上（真机已验），
        // 不还原就等于替用户永久改了他家音箱的音量。
        int originalVolume = controller.Volume;
        if (volume is { } vol)
        {
            await controller.SetVolumeAsync(vol).ConfigureAwait(false);
            Console.WriteLine($"  设备音量临时调到 {vol}%（{controller.VolumeDbfs:F1} dBFS），"
                              + $"结束后还原成 {originalVolume}%");
        }

        using var toneSource = tone ? TestTone.StartLooping(amplitude: toneAmp) : null;
        if (tone)
            Console.WriteLine($"  已在本机播放 440 Hz 测试音（幅度 {toneAmp:P0}）—— loopback 会把它抓走推过去");

        Console.WriteLine($"\n=== 3. 推流 {seconds} 秒 ===");
        await controller.StartStreamingAsync().ConfigureAwait(false);
        if (controller.Snapshot.State != SessionState.Streaming)
        {
            Console.WriteLine($"❌ 开流失败：{controller.Snapshot.ErrorMessage}");
            await controller.DisconnectAsync().ConfigureAwait(false);
            return 1;
        }

        // 抢占/断线观察：先看到状态离开 Streaming，之后又自己回到 Streaming = 重连成功
        bool sawDisruption = false, recovered = false;

        Console.WriteLine("   秒   已发包    已发帧   重传  提前量(目标)  显示延迟  微调ppm  补/丢  断点  对表ms   电平L/R");
        for (int i = 1; i <= seconds; i++)
        {
            await Task.Delay(1000).ConfigureAwait(false);
            DiagnosticsSnapshot d = controller.ReadDiagnostics();
            LevelSample lv = controller.ReadLevel();
            Console.WriteLine($"  {i,3}  {d.PacketsSent,8}  {d.FramesSent,9}  {d.RetransmitRequests,4}"
                              + $"  {d.BufferActualMs,6:F1}({d.BufferTargetMs,4:F0})  {d.EstimatedLatencyMs,6} ms"
                              + $"  {d.ClockDriftPpm,7:F2}  {d.PaddedPackets,2}/{d.DroppedPackets,-2}  {d.CaptureDiscontinuities,3}"
                              + $"  {d.TimingAgeMs,5}   {Db(lv.LeftPeak),6}/{Db(lv.RightPeak),-6}");

            if (restartAt > 0 && i == restartAt)
            {
                Console.WriteLine($"  ⟳ 第 {i} 秒：停止推流，再开始（验证停了再开还有没有声音）");
                await controller.StopStreamingAsync().ConfigureAwait(false);
                Console.WriteLine($"    停止后状态 {controller.Snapshot.State}");
                await Task.Delay(1500).ConfigureAwait(false);
                await controller.StartStreamingAsync().ConfigureAwait(false);
                Console.WriteLine($"    再开始后状态 {controller.Snapshot.State}");
            }

            if (switchAt > 0 && i == switchAt)
            {
                int frames = (int)Math.Round(switchBufferMs * 44.1);
                Console.WriteLine($"  ⇄ 第 {i} 秒：切延迟档到缓冲提前量 {switchBufferMs} ms");
                // 和界面的顺序一样：先把新档写进设置，再调控制器（老版本正是栽在这个顺序上）
                settings.LatencyFrames = frames;
                await controller.SetLatencyAsync(frames).ConfigureAwait(false);
                Console.WriteLine($"    切档后状态 {controller.Snapshot.State}，"
                                  + $"会话目标提前量 {controller.ReadDiagnostics().BufferTargetMs:F0} ms");
            }

            if (dropAt > 0 && i == dropAt)
            {
                Console.WriteLine($"  ⚡ 第 {i} 秒：模拟网络掉线（掐断 RTSP 传输）");
                controller.SimulateConnectionLoss();
            }

            // 恢复现在不到一秒就做完，一秒看一次状态可能根本看不到它离开过 Streaming，
            // 所以断没断过以控制器自己记的恢复次数为准。
            if (d.Reconnects > 0) sawDisruption = true;

            if (controller.Snapshot.State == SessionState.Streaming)
            {
                if (sawDisruption && !recovered)
                {
                    recovered = true;
                    Console.WriteLine($"  ✅ 第 {i} 秒：已自动重连回 Streaming");
                }
                continue;
            }
            sawDisruption = true;

            // 被抢占/断线时状态会离开 Streaming。--expect-preempt 下这**正是我们要看的**：
            // 继续跑完，观察自动重连有没有把状态带回来。
            Console.WriteLine($"  ⚠ 状态变为 {controller.Snapshot.State}"
                              + $"{(controller.Snapshot.Detail is { } d2 ? $"（{d2}）" : "")}"
                              + $"{(controller.Snapshot.ErrorMessage is { } e2 ? $" {e2}" : "")}");
            if (!expectPreempt)
            {
                Console.WriteLine("❌ 推流中断");
                break;
            }
        }

        Console.WriteLine("\n=== 4. 断开 ===");
        if (volume is not null && !keepVolume)
        {
            // AirPlay 的音量**就是设备音量**，会话结束后会留在 HomePod 上（真机已验）。
            // 不还原就等于替用户永久改了他家音箱的音量。
            await controller.SetVolumeAsync(originalVolume).ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);   // 给 SET_PARAMETER 一个往返的时间
            Console.WriteLine($"  设备音量已还原成 {originalVolume}%（{controller.VolumeDbfs:F1} dBFS）");
        }
        else if (keepVolume)
        {
            Console.WriteLine($"  按 --keep-volume 保留设备音量 {controller.Volume}%");
        }
        DiagnosticsSnapshot final = controller.ReadDiagnostics();
        await controller.DisconnectAsync().ConfigureAwait(false);
        await discovery.StopAsync().ConfigureAwait(false);

        bool ok = expectPreempt
            ? sawDisruption && recovered
            : final.PacketsSent > seconds * 100             // 44100/352 ≈ 125 包/秒
              && controller.Snapshot.State is SessionState.Idle;

        Console.WriteLine($"\n  共发 {final.PacketsSent} 包 / {final.FramesSent} 帧"
                          + $" = {final.FramesSent / 44100.0:F1} 秒音频");
        Console.WriteLine($"  重传请求 {final.RetransmitRequests}，已应答 {final.RetransmitAnswered}");
        Console.WriteLine($"  最终缓冲提前量 {final.BufferActualMs:F1} ms（目标 {final.BufferTargetMs:F0}），"
                          + $"时钟微调 {final.ClockDriftPpm:F2} ppm，补 {final.PaddedPackets} 包 / 丢 {final.DroppedPackets} 包");
        Console.WriteLine(ok ? "\n✅ 端到端冒烟通过（协议层）" : "\n❌ 冒烟失败");
        Console.WriteLine("   注意：HomePod 对「音频能不能解密」零反馈，统计全绿≠扬声器在响。");
        return ok ? 0 : 1;

        static string Db(float linear) =>
            linear <= 0.0001f ? "  —  " : $"{20 * Math.Log10(linear):F1}";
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
}

/// <summary>
/// 本机测试音：内存里合成一段 WAV 用 <see cref="System.Media.SoundPlayer"/> 循环播。
///
/// 走系统默认输出设备，正好就是端点 loopback 抓的那一路 —— 所以它能端到端验证
/// 「PC 上响的东西真的被抓走并推出去了」，而不用去装播放器或手动放歌。
/// 幅度取 −20 dBFS：足够让电平表动起来，又不至于半夜吓人一跳。
/// </summary>
internal sealed class TestTone : IDisposable
{
    private readonly System.Media.SoundPlayer _player;

    private TestTone(System.Media.SoundPlayer player) => _player = player;

    public static TestTone StartLooping(double hz = 440.0, double amplitude = 0.1, int seconds = 2)
    {
        const int rate = 44100, channels = 2, bits = 16;
        int frames = rate * seconds;
        int dataBytes = frames * channels * bits / 8;

        using var ms = new MemoryStream(44 + dataBytes);
        using (var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)channels);
            w.Write(rate); w.Write(rate * channels * bits / 8);
            w.Write((short)(channels * bits / 8)); w.Write((short)bits);
            w.Write("data"u8); w.Write(dataBytes);

            for (int i = 0; i < frames; i++)
            {
                // 整数个周期，循环接缝处才不会有咔哒声
                short v = (short)(Math.Sin(2 * Math.PI * hz * i / rate) * amplitude * short.MaxValue);
                w.Write(v);
                w.Write(v);
            }
        }

        ms.Position = 0;
        var player = new System.Media.SoundPlayer(ms);
        player.Load();
        player.PlayLooping();
        return new TestTone(player);
    }

    public void Dispose()
    {
        _player.Stop();
        _player.Dispose();
    }
}

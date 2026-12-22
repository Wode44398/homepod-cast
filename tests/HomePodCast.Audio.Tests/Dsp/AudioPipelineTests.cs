using System.Buffers.Binary;
using HomePodCast.Audio.Dsp;
using Xunit.Abstractions;

namespace HomePodCast.Audio.Tests.Dsp;

/// <summary>整条链：任意率任意声道 float32 → 正好 1408 字节的大端 s16 立体声包。</summary>
public sealed class AudioPipelineTests(ITestOutputHelper output)
{
    /// <param name="driftCorrection">
    /// 生产口径是 true。设 false 才会在 44100 输入上走真旁路（比特透明、群延迟 0）——
    /// 旁路分支不看步进，开着漂移控制时用它会让 trim 被整个丢掉、PI 环空转。
    /// 所以只有「就是要测旁路本身」的用例才该传 false。
    /// </param>
    private static AudioPipeline Make(int fsIn = 48000, int ch = 2, uint mask = 0x3,
                                      DitherProfile dither = DitherProfile.TpdfOnly,
                                      double target = 4410.0, bool autoDrift = true,
                                      bool driftCorrection = true) =>
        new(new AudioPipelineOptions
        {
            InputSampleRate = fsIn,
            InputChannels = ch,
            ChannelMask = mask,
            Dither = dither,
            DitherSeed = 1234,
            TargetQueueFrames = target,
            AutoDrift = autoDrift,
            DriftCorrectionEnabled = driftCorrection,
        });

    private static float[] Tone(int frames, int channels, double hz, double fs, double amp = 0.5)
    {
        var b = new float[frames * channels];
        for (int i = 0; i < frames; i++)
        {
            float v = (float)(amp * Math.Sin(2 * Math.PI * hz * i / fs));
            for (int c = 0; c < channels; c++) b[i * channels + c] = v;
        }
        return b;
    }

    [Fact]
    public void PacketIsExactly1408BytesOf352Frames()
    {
        Assert.Equal(352, AudioPipeline.FramesPerPacket);
        Assert.Equal(1408, AudioPipeline.PacketBytes);
        Assert.Equal(352.0 / 44100.0, AudioPipeline.PacketSeconds, 12);

        var p = Make();
        p.Write(Tone(48000, 2, 1000.0, 48000.0), 48000);
        var pkt = new byte[AudioPipeline.PacketBytes];
        Assert.True(p.TryReadPacket(pkt));
        output.WriteLine($"1 秒 48k 输入 → 队列 {p.QueuedFrames} 帧 ({p.QueuedMilliseconds:F1} ms)，" +
                         $"包 {pkt.Length} 字节");
        Assert.Equal(1408, pkt.Length);
    }

    [Fact]
    public void RejectsUndersizedPacketBuffer()
    {
        var p = Make();
        p.Write(Tone(48000, 2, 1000.0, 48000.0), 48000);
        Assert.Throws<ArgumentException>(() => p.TryReadPacket(new byte[1407]));
    }

    /// <summary>输出必须是大端。取一包解回 s16 并与直接量化的参考比较。</summary>
    [Fact]
    public void OutputIsBigEndianStereoS16()
    {
        // 这条测的是「旁路路径的字节确实是大端、且等于直接量化」，所以必须显式关漂移控制
        // 才拿得到真旁路（生产默认开着漂移，44.1k 也会过多相路径）。
        var p = Make(44100, 2, 0x3, DitherProfile.Off, driftCorrection: false);
        var input = Tone(2000, 2, 997.0, 44100.0, 0.5);
        p.Write(input, 2000);

        var pkt = new byte[AudioPipeline.PacketBytes];
        Assert.True(p.TryReadPacket(pkt));

        for (int i = 0; i < 8; i++)
        {
            short got = BinaryPrimitives.ReadInt16BigEndian(pkt.AsSpan(i * 2));
            short want = (short)Math.Clamp(Math.Floor(input[i] * 32768.0 + 0.5), -32768, 32767);
            Assert.Equal(want, got);
        }
        output.WriteLine("44.1k 旁路 + 关抖动：包内字节与直接量化逐样本一致（大端）");
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(88200)]
    [InlineData(96000)]
    [InlineData(32000)]
    public void ProducesExpectedPacketRateForEachInputRate(int fsIn)
    {
        var p = Make(fsIn, autoDrift: false);
        const int seconds = 10;
        var pkt = new byte[AudioPipeline.PacketBytes];
        int packets = 0;

        // 必须边写边取，像真实 pacer 那样：硬性溢出门限是 4×目标 = 400 ms，
        // 一次性灌 10 秒会（正确地）触发溢出丢弃，那是 Overflow_DropsOldestAndCounts 的题目。
        int chunk = fsIn / 100;                              // 10 ms
        var buf = Tone(chunk, 2, 440.0, fsIn);
        for (int i = 0; i < seconds * 100; i++)
        {
            p.Write(buf, chunk);
            while (p.TryReadPacket(pkt)) packets++;
        }

        double expected = seconds * 44100.0 / AudioPipeline.FramesPerPacket;
        output.WriteLine($"fs_in={fsIn,6}：{seconds} 秒 → {packets} 包（期望 ≈{expected:F0}），" +
                         $"残留 {p.QueuedFrames} 帧，拼接 {p.SpliceEvents}");
        Assert.InRange(packets, expected - 3, expected + 1);
        Assert.Equal(0, p.SpliceEvents);
    }

    /// <summary>输入输出块大小不对齐是常态：用素数块大小喂，包数与内容都不能变。</summary>
    [Fact]
    public void RaggedInputBlockSizes_ProduceIdenticalStream()
    {
        byte[] Run(int block)
        {
            var p = Make(48000, 2, 0x3, DitherProfile.Off, autoDrift: false);
            var src = Tone(48000, 2, 997.0, 48000.0, 0.4);
            var all = new List<byte>();
            var pkt = new byte[AudioPipeline.PacketBytes];

            // 边写边取（真实 pacer 的节奏）：不同的输入分块只改变每次能取出几包，
            // 拼起来的字节流必须逐字节相同。
            for (int i = 0; i < 48000; i += block)
            {
                int take = Math.Min(block, 48000 - i);
                p.Write(src.AsSpan(i * 2, take * 2), take);
                while (p.TryReadPacket(pkt)) all.AddRange(pkt);
            }
            Assert.Equal(0, p.SpliceEvents);
            return [.. all];
        }

        var a = Run(4096);
        foreach (int b in new[] { 1, 13, 353, 480, 1024 })
        {
            var x = Run(b);
            int n = Math.Min(a.Length, x.Length);
            Assert.True(n > 100000, $"块 {b} 输出太短");
            Assert.Equal(a.AsSpan(0, n).ToArray(), x.AsSpan(0, n).ToArray());
        }
        output.WriteLine($"块大小 1/13/353/480/1024/4096 产出的字节流前 {a.Length} 字节完全一致");
    }

    [Fact]
    public void MultiChannelInputIsDownmixed()
    {
        var p = Make(48000, 6, 0x3F);                        // 5.1
        var src = new float[480 * 6];
        for (int i = 0; i < 480; i++)
        {
            src[i * 6 + 0] = 0.3f;                           // FL
            src[i * 6 + 1] = -0.3f;                          // FR
            src[i * 6 + 3] = 0.9f;                           // LFE —— 必须被丢弃
        }
        for (int k = 0; k < 20; k++) p.Write(src, 480);      // 200 ms，不到溢出门限

        var pkt = new byte[AudioPipeline.PacketBytes];
        Assert.True(p.TryReadPacket(pkt));
        // 跳过重采样启动瞬态，取包尾
        short l = BinaryPrimitives.ReadInt16BigEndian(pkt.AsSpan(1400));
        short r = BinaryPrimitives.ReadInt16BigEndian(pkt.AsSpan(1402));
        output.WriteLine($"5.1（FL=0.3 FR=−0.3 LFE=0.9）→ L={l} R={r}（LFE 若混入 L 会 ≫ 9830）");
        Assert.InRange(l, 9700, 9970);                       // 0.3 × 32768 = 9830
        Assert.InRange(r, -9970, -9700);
    }

    /// <summary>队列水位是漂移环的被控量，必须如实反映。</summary>
    [Fact]
    public void QueuedFramesTracksProductionAndConsumption()
    {
        var p = Make(48000, 2, 0x3, autoDrift: false);
        Assert.Equal(0, p.QueuedFrames);
        p.PrefillSilence(4410);
        Assert.Equal(4410, p.QueuedFrames);
        p.Prime();

        // 100 ms @48k 名义产出 4410 帧，但第一次调用要先用 Kd = 210 个输入帧把滤波器历史填满，
        // 所以少约 210·(44100/48000) ≈ 193 帧。这不是丢数据，是群延迟——那 193 帧还在
        // 重采样器的历史缓冲里，后续调用会陆续吐出来。
        p.Write(Tone(4800, 2, 1000.0, 48000.0), 4800);
        int q = p.QueuedFrames;
        output.WriteLine($"首次 100 ms 输入产出 {q - 4410} 帧（名义 4410，" +
                         $"差 {4410 - (q - 4410)} 帧 = 重采样器启动时填历史）");
        Assert.InRange(q, 8600, 8830);

        var pkt = new byte[AudioPipeline.PacketBytes];
        p.TryReadPacket(pkt);
        Assert.Equal(q - 352, p.QueuedFrames);
        output.WriteLine($"预填 4410 + 100 ms 输入 → {q} 帧；取一包后 {p.QueuedFrames} 帧");
    }

    /// <summary>欠载：必须仍然产出整包（AirPlay 要求连续流），并且计数。</summary>
    [Fact]
    public void Underrun_StillEmitsAPacketAndCounts()
    {
        var p = Make(48000, 2, 0x3, autoDrift: false);
        p.Write(Tone(4800, 2, 1000.0, 48000.0), 4800);

        var pkt = new byte[AudioPipeline.PacketBytes];
        int good = 0;
        while (p.TryReadPacket(pkt)) good++;

        Assert.False(p.ReadPacket(pkt));                     // 队列见底
        Assert.Equal(1, p.UnderrunSplices);
        Assert.True(p.InsertedFrames > 0);
        output.WriteLine($"{good} 个正常包后欠载：拼接 {p.SpliceEvents} 次，" +
                         $"补 {p.InsertedFrames} 帧，包仍是 {AudioPipeline.PacketBytes} 字节");
        Assert.Equal(good + 1, p.PacketsEmitted);
    }

    /// <summary>
    /// 欠载兜底不能产生咔哒：拼接处必须是 5 ms 等功率淡出，不是硬跳到 0。
    /// 判据同重采样器那条——相邻样本差不超过该正弦的理论最大斜率。
    /// </summary>
    [Fact]
    public void UnderrunConcealment_HasNoStepDiscontinuity()
    {
        var p = Make(44100, 2, 0x3, DitherProfile.Off, autoDrift: false);
        const double amp = 0.8, hz = 400.0;
        p.Write(Tone(3000, 2, hz, 44100.0, amp), 3000);      // 只够 8 个包多一点

        var pkt = new byte[AudioPipeline.PacketBytes];
        var y = new List<double>();
        for (int i = 0; i < 12; i++)                          // 后几包必然欠载
        {
            p.ReadPacket(pkt);
            for (int f = 0; f < AudioPipeline.FramesPerPacket; f++)
                y.Add(BinaryPrimitives.ReadInt16BigEndian(pkt.AsSpan(f * 4)) / 32768.0);
        }

        double maxSlew = amp * 2 * Math.PI * hz / 44100.0 * 1.6;
        double worst = 0.0;
        int at = 0;
        for (int i = 1; i < y.Count; i++)
        {
            double d = Math.Abs(y[i] - y[i - 1]);
            if (d > worst) { worst = d; at = i; }
        }
        output.WriteLine($"欠载 {p.UnderrunSplices} 次，最大相邻样本差 {worst:F5}（门限 {maxSlew:F5}）@ {at}；" +
                         $"末尾电平 {Math.Abs(y[^1]):F6}");
        Assert.True(worst < maxSlew, $"拼接处阶跃 {worst} —— 会听到咔哒");
        Assert.True(Math.Abs(y[^1]) < 1e-3, "欠载持续时最终必须落到数字静音");
    }

    /// <summary>恢复送数时要从零淡入，同样不能有阶跃。</summary>
    [Fact]
    public void RecoveryAfterUnderrun_FadesInWithoutStep()
    {
        // 用直流满幅探接缝是最狠的探针，但它只在**旁路路径**上成立：多相路径会对
        // 输入阶跃振铃，测到的就变成滤波器的阶跃响应而不是接缝质量。
        // 多相路径的恢复质量由下面那条 PolyphasePath 用例守。
        var p = Make(44100, 2, 0x3, DitherProfile.Off, autoDrift: false, driftCorrection: false);
        const double amp = 0.9, hz = 300.0;
        var pkt = new byte[AudioPipeline.PacketBytes];

        p.Write(Tone(1000, 2, hz, 44100.0, amp), 1000);
        for (int i = 0; i < 5; i++) p.ReadPacket(pkt);        // 撑到欠载
        Assert.True(p.UnderrunSplices > 0);

        // 恢复：喂一段直流满幅，最容易暴露阶跃
        var dc = new float[4410 * 2];
        Array.Fill(dc, (float)amp);
        p.Write(dc, 4410);

        var y = new List<double>();
        for (int i = 0; i < 6; i++)
        {
            p.ReadPacket(pkt);
            for (int f = 0; f < AudioPipeline.FramesPerPacket; f++)
                y.Add(BinaryPrimitives.ReadInt16BigEndian(pkt.AsSpan(f * 4)) / 32768.0);
        }
        double worst = 0.0;
        for (int i = 1; i < y.Count; i++) worst = Math.Max(worst, Math.Abs(y[i] - y[i - 1]));
        output.WriteLine($"恢复后最大相邻样本差 {worst:F6}（硬跳变会是 {amp:F1}），末值 {y[^1]:F4}");
        Assert.True(worst < amp / 100.0, $"恢复处阶跃 {worst}");
        Assert.Equal(amp, y[^1], 3);
    }

    /// <summary>溢出：队列涨过 4×目标时丢最老的数据把延迟拉回预算，并计数。</summary>
    [Fact]
    public void Overflow_DropsOldestAndCounts()
    {
        var p = Make(48000, 2, 0x3, autoDrift: false);
        var buf = Tone(48000, 2, 500.0, 48000.0);
        for (int s = 0; s < 3; s++) p.Write(buf, 48000);     // 3 秒不取，必然溢出

        output.WriteLine($"灌 3 秒不取：队列 {p.QueuedFrames} 帧 ({p.QueuedMilliseconds:F0} ms)，" +
                         $"溢出拼接 {p.OverflowSplices} 次，丢 {p.DroppedFrames} 帧");
        Assert.True(p.OverflowSplices > 0);
        Assert.True(p.DroppedFrames > 0);
        Assert.True(p.QueuedFrames <= 4410 * 4 + 352,
            $"溢出后队列 {p.QueuedFrames} 仍超过 4×目标");
        Assert.True(p.QueuedFrames < p.CapacityFrames);
    }

    [Fact]
    public void SilentOverflow_NeedsNoCrossfade()
    {
        var p = Make(48000, 2, 0x3, DitherProfile.Off, autoDrift: false);
        var silence = new float[48000 * 2];
        for (int s = 0; s < 3; s++) p.Write(silence, 48000);

        var pkt = new byte[AudioPipeline.PacketBytes];
        p.ReadPacket(pkt);
        foreach (byte b in pkt) Assert.Equal(0, b);          // 全静音，丢弃完全不可闻
        output.WriteLine($"静音溢出 {p.OverflowSplices} 次，输出仍是纯数字静音（无淡化痕迹）");
    }

    /// <summary>整条链路的稳态：没有削幅、没有拼接。</summary>
    [Fact]
    public void SteadyStateMusicLikeSignal_HasNoClipsOrSplices()
    {
        // autoDrift 关掉：这条测的是削幅/拼接/电平表，而下面的排空策略故意让队列停在
        // 目标之上（>= 4410+352 才取），开着环的话 trim 会一路饱和到 +500 ppm，
        // 打印出来会误导人。闭环本身由 ClosedLoop_WithPlus50PpmSoundcardDrift 覆盖。
        var p = Make(48000, 2, 0x3, autoDrift: false);
        p.PrefillSilence(4410);
        p.Prime();

        // 多正弦（模拟音乐），峰值约 0.8。按 10 ms 一块喂，模拟 WASAPI 的投递节奏。
        const int chunk = 480;
        var pkt = new byte[AudioPipeline.PacketBytes];
        var buf = new float[chunk * 2];
        var rng = new Random(17);
        int packets = 0;
        long frame = 0;

        for (int i = 0; i < 3000; i++)                        // 30 秒
        {
            for (int f = 0; f < chunk; f++, frame++)
            {
                double t = frame / 48000.0;
                double v = 0.25 * Math.Sin(2 * Math.PI * 220 * t)
                         + 0.20 * Math.Sin(2 * Math.PI * 1319 * t + 0.7)
                         + 0.15 * Math.Sin(2 * Math.PI * 4400 * t + 1.9)
                         + 0.05 * (rng.NextDouble() - 0.5);
                buf[f * 2] = (float)v;
                buf[f * 2 + 1] = (float)(v * 0.9);
            }
            p.Write(buf, chunk);
            while (p.QueuedFrames >= 4410 + 352) { p.ReadPacket(pkt); packets++; }
        }
        var lv = p.Meter.Read();
        output.WriteLine($"30 秒多正弦：{packets} 包，削幅 {p.ClippedSamples}，拼接 {p.SpliceEvents}，" +
                         $"队列 {p.QueuedFrames} 帧，trim {p.Resampler.TrimPpm:F2} ppm");
        output.WriteLine($"电平表：峰 {LevelSnapshot.ToDbfs(lv.Peak):F2} dBFS，" +
                         $"RMS L {LevelSnapshot.ToDbfs(lv.RmsLeft):F2} dBFS，削波指示 {lv.ClipIndicator}");
        Assert.Equal(0, p.ClippedSamples);
        Assert.Equal(0, p.SpliceEvents);
        Assert.False(lv.ClipIndicator);
    }

    /// <summary>
    /// 端到端闭环：模拟声卡时钟快 50 ppm（每秒多给 50 ppm 的输入帧），
    /// pacer 按 44100 定速取包。漂移环必须把队列稳住。
    /// </summary>
    [Fact]
    public void ClosedLoop_WithPlus50PpmSoundcardDrift_KeepsQueueStable()
    {
        var p = Make(48000, 2, 0x3, autoDrift: true);
        const double epsPpm = 50.0;
        var pkt = new byte[AudioPipeline.PacketBytes];
        double inputDebt = 0.0;
        var rng = new Random(23);

        // 先热身重采样器再预填：不然启动时那 193 帧的群延迟会变成一个阶跃扰动，
        // 而 20 ppm/s 的斜率限会让 PI 环花好几百秒去追它（规格 §3.4 明说
        // 「PI 环不负责初始填充」，再居中要靠预填/拼接一次性完成）。
        var warm = new float[480 * 2];
        for (int i = 0; i < 20; i++) { p.Write(warm, 480); while (p.TryReadPacket(pkt)) { } }
        p.PrefillSilence(4410 - p.QueuedFrames);
        p.Prime();

        int minQ = int.MaxValue, maxQ = 0;
        var buf = new float[1024 * 2];
        long frame = 0;

        // 定速 pacer：每 352/44100 = 7.982 ms 发<b>一</b>包（架构 A）。
        // 同一拍里声卡给 48000·(1+ε)·7.982 ms ≈ 383 帧。
        // 这就是规格 §3.1 的两个时钟：声卡快 50 ppm，QPC 准。
        //
        // 注意水位要在「与控制器同一个相位」上量：控制器是在弹出这一包<b>之前</b>读
        // QueuedFrames 的，若在弹出<b>之后</b>量就会恒定低 352 帧（一整包），
        // 看起来像稳态误差，其实只是采样相位不同。
        const int packets = 75200;                            // 10 分钟
        for (int i = 0; i < packets; i++)
        {
            inputDebt += 48000.0 * (1.0 + epsPpm * 1e-6) * AudioPipeline.PacketSeconds;
            int frames = (int)inputDebt;
            inputDebt -= frames;

            for (int f = 0; f < frames; f++, frame++)
            {
                float v = (float)(0.3 * Math.Sin(2 * Math.PI * 440 * frame / 48000.0)
                                + 0.02 * (rng.NextDouble() - 0.5));
                buf[f * 2] = v; buf[f * 2 + 1] = v;
            }
            p.Write(buf, frames);

            int qAtControl = p.QueuedFrames;                  // 控制器看到的就是这个值
            p.ReadPacket(pkt);

            if (i % 12500 == 0)
                output.WriteLine($"  t={i * AudioPipeline.PacketSeconds,5:F0} s  队列 {qAtControl,5} 帧  " +
                                 $"trim {p.Resampler.TrimPpm,7:F2} ppm");
            if (i > 37600) { minQ = Math.Min(minQ, qAtControl); maxQ = Math.Max(maxQ, qAtControl); }
        }

        output.WriteLine($"闭环 10 分钟 @+{epsPpm} ppm：队列稳态 {minQ}…{maxQ} 帧（目标 4410），" +
                         $"trim {p.Resampler.TrimPpm:F2} ppm，拼接 {p.SpliceEvents}，削幅 {p.ClippedSamples}");
        Assert.Equal(0, p.SpliceEvents);
        Assert.InRange(p.Resampler.TrimPpm, epsPpm - 3.0, epsPpm + 3.0);
        Assert.InRange(minQ, 4410 - 200, 4410 + 200);
        Assert.InRange(maxQ, 4410 - 200, 4410 + 200);
    }

    [Fact]
    public void GroupDelayIsExposedForLatencyBudget()
    {
        output.WriteLine($"48000 输入：链路群延迟 {Make(48000).GroupDelayOutputFrames:F2} 输出帧 " +
                         $"= {Make(48000).GroupDelayOutputFrames / 44.1:F3} ms");
        // 真旁路（关漂移控制）群延迟为 0。
        Assert.Equal(0.0, Make(44100, driftCorrection: false).GroupDelayOutputFrames);

        // 生产口径（开漂移控制）下 44.1k 也走多相路径，于是有群延迟 —— 这是为修漂移
        // 付的代价，必须计进延迟预算，不能假装还是 0。
        Assert.InRange(Make(44100).GroupDelayOutputFrames, 90.0, 110.0);

        Assert.InRange(Make(48000).GroupDelayOutputFrames, 96.0, 97.0);
    }

    /// <summary>
    /// 欠载恢复：多相路径在**一个群延迟之后**不许出现跳变。
    ///
    /// 守的是一个真实缺陷（已修）：兜底把本包淡出到零后，若不清掉重采样器的历史，
    /// 恢复时它会先吐出欠载**之前**那段陈旧输入的滤波尾巴，跨过群延迟（Kd/2 ≈ 96 输出帧）
    /// 才切到新内容 —— 于是输出第 96 帧处硬跳变。实测修复前 48 kHz 0.45、44.1 kHz 0.52
    /// （满刻度 1.0），修复后两者都回到 0.0385，也就是 300 Hz/0.9 正弦本身的相邻样本差。
    ///
    /// 这条缺陷在 48 kHz（生产主路径）上一直存在，只是原来唯一测恢复质量的用例用的是
    /// 44.1 kHz，而那时 44.1 kHz 走真旁路、根本没有群延迟，所以从没被覆盖到。
    ///
    /// 输入必须**连续**（一直是同一个正弦）：喂直流阶跃的话测到的是滤波器对阶跃的振铃，
    /// 与接缝无关。
    /// </summary>
    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(96000)]
    public void RecoveryAfterUnderrun_PolyphasePath_NoStepAtGroupDelay(int fsIn)
    {
        var p = Make(fsIn, 2, 0x3, DitherProfile.Off, autoDrift: false);   // 生产口径：走多相
        const double amp = 0.9, hz = 300.0;
        var pkt = new byte[AudioPipeline.PacketBytes];

        p.Write(Tone(1000, 2, hz, fsIn, amp), 1000);
        for (int i = 0; i < 5; i++) p.ReadPacket(pkt);
        Assert.True(p.UnderrunSplices > 0, "用例没能制造出欠载");

        p.Write(Tone(4410, 2, hz, fsIn, amp), 4410);                      // 连续信号，无输入阶跃

        var y = new List<double>();
        for (int i = 0; i < 6; i++)
        {
            p.ReadPacket(pkt);
            for (int f = 0; f < AudioPipeline.FramesPerPacket; f++)
                y.Add(BinaryPrimitives.ReadInt16BigEndian(pkt.AsSpan(f * 4)) / 32768.0);
        }

        double worst = 0.0;
        int at = 0;
        for (int i = 1; i < y.Count; i++)
        {
            double d = Math.Abs(y[i] - y[i - 1]);
            if (d > worst) { worst = d; at = i; }
        }

        // 300 Hz / 0.9 幅度正弦的相邻样本差理论上是 0.9·2π·300/44100 = 0.0385。
        // 阈值 0.05 只留了很窄的余量 —— 任何真正的跳变都是 0.4 以上，一抓一个准。
        double natural = amp * 2 * Math.PI * hz / 44100.0;
        output.WriteLine($"fsIn={fsIn} 恢复后最大相邻差 {worst:F4} @ {at}（正弦自然差 {natural:F4}）");
        Assert.True(worst < 0.05, $"恢复处跳变 {worst:F4} @ 第 {at} 帧（群延迟处的跳变会是 0.4+）");
    }
}

using HomePodCast.Audio.Dsp;
using Xunit.Abstractions;

namespace HomePodCast.Audio.Tests.Dsp;

public sealed class LevelMeterTests(ITestOutputHelper output)
{
    private static float[] Stereo(int frames, float l, float r)
    {
        var s = new float[frames * 2];
        for (int i = 0; i < frames; i++) { s[i * 2] = l; s[i * 2 + 1] = r; }
        return s;
    }

    [Fact]
    public void UpdateRate_IsCappedAt60Hz()
    {
        var m = new LevelMeter(44100, 1000.0);              // 请求 1000 Hz
        Assert.Equal(735, m.FramesPerUpdate);               // 被夹到 60 Hz → 44100/60
        output.WriteLine($"请求 1000 Hz → 实际 {44100.0 / m.FramesPerUpdate:F1} Hz（{m.FramesPerUpdate} 帧/次）");
    }

    [Fact]
    public void DoesNotPublishBeforeAFullUpdateWindow()
    {
        var m = new LevelMeter();
        m.Process(Stereo(100, 0.5f, 0.5f), 100);            // 不足 735 帧
        Assert.Equal(0f, m.Read().PeakLeft);
        m.Process(Stereo(700, 0.5f, 0.5f), 700);            // 累计 800 ≥ 735
        Assert.Equal(0.5f, m.Read().PeakLeft, 5);
    }

    [Fact]
    public void PeakAndRms_AreCorrectPerChannel()
    {
        var m = new LevelMeter();
        int n = m.FramesPerUpdate;
        var buf = new float[n * 2];
        for (int i = 0; i < n; i++)
        {
            buf[i * 2]     = (float)(0.8 * Math.Sin(2 * Math.PI * 1000 * i / 44100.0));
            buf[i * 2 + 1] = 0.25f;                          // 右声道直流
        }
        m.Process(buf, n);
        var s = m.Read();

        output.WriteLine($"L: peak {s.PeakLeft:F4} ({LevelSnapshot.ToDbfs(s.PeakLeft):F2} dBFS) " +
                         $"rms {s.RmsLeft:F4} ({LevelSnapshot.ToDbfs(s.RmsLeft):F2} dBFS)");
        output.WriteLine($"R: peak {s.PeakRight:F4} rms {s.RmsRight:F4}");

        Assert.InRange(s.PeakLeft, 0.79f, 0.801f);
        Assert.InRange(s.RmsLeft, 0.8f / 1.4143f * 0.98f, 0.8f / 1.4142f * 1.02f);
        Assert.Equal(0.25f, s.PeakRight, 5);
        Assert.Equal(0.25f, s.RmsRight, 5);
        Assert.False(s.ClipIndicator);
    }

    [Fact]
    public void ClipDetection_IsStickyThenReleases()
    {
        var m = new LevelMeter(clipHoldSeconds: 0.2);
        int n = m.FramesPerUpdate;
        m.Process(Stereo(n, 1.4f, 0.1f), n);
        var s = m.Read();
        Assert.True(s.ClipIndicator);
        Assert.Equal(n, s.ClippedSamples);                   // 只有左声道削波
        output.WriteLine($"削波 {s.ClippedSamples} 个样本，指示灯亮");

        // 静音喂满保持时长后指示灯必须灭
        for (int i = 0; i < 60; i++) m.Process(Stereo(n, 0f, 0f), n);
        Assert.False(m.Read().ClipIndicator);
        Assert.Equal(n, m.Read().ClippedSamples);            // 计数是累计的，不清零
        output.WriteLine("保持超时后指示灯灭，累计计数保留");
    }

    [Fact]
    public void PeakHold_HoldsThenDecays()
    {
        var m = new LevelMeter(peakHoldSeconds: 0.5, peakDecayDbPerSec: 20.0);
        int n = m.FramesPerUpdate;
        m.Process(Stereo(n, 1.0f, 1.0f), n);
        Assert.Equal(1.0f, m.Read().PeakHoldLeft, 4);

        // 保持期内（0.5 s = 30 次更新）不下落
        for (int i = 0; i < 25; i++) m.Process(Stereo(n, 0.01f, 0.01f), n);
        Assert.Equal(1.0f, m.Read().PeakHoldLeft, 4);

        // 再过 1 秒应该下落约 20 dB
        for (int i = 0; i < 65; i++) m.Process(Stereo(n, 0.01f, 0.01f), n);
        float held = m.Read().PeakHoldLeft;
        double db = 20 * Math.Log10(held);
        output.WriteLine($"保持 0.5 s 后再过 1 s：峰保持 {held:F5} = {db:F2} dBFS（期望约 −20 dB）");
        Assert.InRange(db, -24.0, -16.0);
    }

    /// <summary>音频线程零分配：跑 10 秒音频后 GC 分配增量必须为 0。</summary>
    [Fact]
    public void Process_DoesNotAllocateOnAudioThread()
    {
        var m = new LevelMeter();
        var buf = new float[1024 * 2];
        var rng = new Random(2);
        for (int i = 0; i < buf.Length; i++) buf[i] = (float)(rng.NextDouble() - 0.5);

        m.Process(buf, 1024);                                 // 预热（JIT）
        _ = m.Read();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 430; i++)                         // ≈10 秒 @44100
        {
            m.Process(buf, 1024);
            _ = m.Read();
        }
        long delta = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"430 次 Process + Read 的分配增量：{delta} 字节");
        Assert.Equal(0, delta);
    }

    [Fact]
    public void Reset_ClearsEverything()
    {
        var m = new LevelMeter();
        int n = m.FramesPerUpdate;
        m.Process(Stereo(n, 1.5f, 1.5f), n);
        Assert.True(m.Read().ClippedSamples > 0);
        m.Reset();
        var s = m.Read();
        Assert.Equal(0f, s.PeakLeft);
        Assert.Equal(0L, s.ClippedSamples);
        Assert.Equal(0L, s.TotalFrames);
        Assert.False(s.ClipIndicator);
    }

    [Fact]
    public void ToDbfs_HandlesZeroAndFullScale()
    {
        Assert.Equal(0f, LevelSnapshot.ToDbfs(1.0f), 4);
        Assert.Equal(-6.0206f, LevelSnapshot.ToDbfs(0.5f), 3);
        Assert.Equal(-120f, LevelSnapshot.ToDbfs(0f));
        Assert.Equal(-120f, LevelSnapshot.ToDbfs(1e-9f));
    }
}

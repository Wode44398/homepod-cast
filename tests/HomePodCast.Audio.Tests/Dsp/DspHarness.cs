using HomePodCast.Audio.Dsp;

namespace HomePodCast.Audio.Tests.Dsp;

/// <summary>把单声道 double 信号跑过真实的 <see cref="PolyphaseResampler"/> 的测试夹具。</summary>
internal static class DspHarness
{
    /// <summary>启动瞬态要丢掉的输出帧数（规格 §4.2：至少 Kd + 2000）。</summary>
    public const int WarmupFrames = 3000;

    /// <summary>
    /// 单声道 → 重采样 → 单声道（取左声道）。左右喂同一路信号，顺带验证两路无串扰。
    /// </summary>
    /// <param name="mono">输入信号（输入采样率下）。</param>
    /// <param name="fsIn">输入采样率。</param>
    /// <param name="trimPpm">运行时比率微调。</param>
    /// <param name="blockFrames">分块喂入的块大小，用来顺带验证流式一致性。</param>
    public static double[] ResampleMono(ReadOnlySpan<double> mono, int fsIn,
                                        double trimPpm = 0.0, int blockFrames = 1024,
                                        ResamplerBank? bank = null)
    {
        bank ??= new ResamplerBank(fsIn);
        var rs = new PolyphaseResampler(bank, Math.Max(blockFrames, 64));
        if (trimPpm != 0.0) rs.SetTrimPpm(trimPpm);

        var src = SpectrumTools.ToStereoFloat(mono);
        int maxOut = (int)(blockFrames * 44100.0 / fsIn * 1.01) + 64;
        var dst = new float[maxOut * 2];
        var outBuf = new List<double>(mono.Length);

        for (int i = 0; i < mono.Length; i += blockFrames)
        {
            int take = Math.Min(blockFrames, mono.Length - i);
            int produced;
            int offset = i;
            do
            {
                produced = rs.Process(src.AsSpan(offset * 2, take * 2), take, dst);
                for (int f = 0; f < produced; f++) outBuf.Add(dst[f * 2]);
                take = 0;                                  // 后续循环只榨干，不再追加输入
            }
            while (produced == maxOut);
        }
        return [.. outBuf];
    }

    /// <summary>同上但返回交错立体声 float（给需要看两个声道的测试用）。</summary>
    public static (float[] Stereo, int Frames) ResampleStereo(ReadOnlySpan<float> srcStereo, int inFrames,
                                                             int fsIn, double trimPpm = 0.0,
                                                             int blockFrames = 1024)
    {
        var bank = new ResamplerBank(fsIn);
        var rs = new PolyphaseResampler(bank, Math.Max(blockFrames, 64));
        if (trimPpm != 0.0) rs.SetTrimPpm(trimPpm);

        int maxOut = (int)(blockFrames * 44100.0 / fsIn * 1.01) + 64;
        var dst = new float[maxOut * 2];
        var outBuf = new List<float>(inFrames * 2);

        for (int i = 0; i < inFrames; i += blockFrames)
        {
            int take = Math.Min(blockFrames, inFrames - i);
            int produced = rs.Process(srcStereo.Slice(i * 2, take * 2), take, dst);
            for (int f = 0; f < produced * 2; f++) outBuf.Add(dst[f]);
        }
        var arr = outBuf.ToArray();
        return (arr, arr.Length / 2);
    }

    /// <summary>取 <paramref name="x"/> 从 <paramref name="skip"/> 开始的 <paramref name="n"/> 个样本。</summary>
    public static double[] Segment(double[] x, int skip, int n)
    {
        if (skip + n > x.Length)
            throw new ArgumentException($"信号太短：需要 {skip + n}，实际 {x.Length}");
        var s = new double[n];
        Array.Copy(x, skip, s, 0, n);
        return s;
    }

    /// <summary>生成足够长的输入，使重采样后至少有 skip + n 个输出样本。</summary>
    public static int InputLengthFor(int outNeeded, int fsIn, int extra = 8192) =>
        (int)(outNeeded * (double)fsIn / 44100.0) + extra;
}

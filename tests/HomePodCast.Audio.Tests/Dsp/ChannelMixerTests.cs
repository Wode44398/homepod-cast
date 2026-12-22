using HomePodCast.Audio.Dsp;
using Xunit.Abstractions;

namespace HomePodCast.Audio.Tests.Dsp;

public sealed class ChannelMixerTests(ITestOutputHelper output)
{
    private const float C = 0.70710678f;

    [Fact]
    public void Mono_IsDuplicatedAtUnityGain()
    {
        var m = new ChannelMixer(1, 0x4);
        var src = new float[] { 0.25f, -0.5f, 1.0f };
        var dst = new float[6];
        m.Downmix(src, 3, dst);
        Assert.Equal(new float[] { 0.25f, 0.25f, -0.5f, -0.5f, 1.0f, 1.0f }, dst);
        output.WriteLine("单声道 → L=R=x，增益 1.0（不衰减 3 dB：主流播放器都是直接复制）");
    }

    [Fact]
    public void Stereo_IsBitExactPassthrough()
    {
        var m = new ChannelMixer(2, 0x3);
        Assert.True(m.IsPassthrough);
        var rng = new Random(5);
        var src = new float[512];
        for (int i = 0; i < src.Length; i++) src[i] = (float)(rng.NextDouble() * 2 - 1);
        var dst = new float[512];
        m.Downmix(src, 256, dst);
        Assert.Equal(src, dst);
    }

    /// <summary>7.1 家庭影院 = 0x63F → FL, FR, FC, LFE, BL, BR, SL, SR（按掩码 bit 从低到高）。</summary>
    [Fact]
    public void SevenPointOne_MapsByMaskBitOrder()
    {
        var m = new ChannelMixer(8, 0x63F);
        var wl = m.LeftWeights.ToArray();
        var wr = m.RightWeights.ToArray();

        string[] names = ["FL", "FR", "FC", "LFE", "BL", "BR", "SL", "SR"];
        for (int i = 0; i < 8; i++)
            output.WriteLine($"  [{i}] {names[i],-4} L={wl[i]:F7} R={wr[i]:F7}");

        Assert.Equal(new float[] { 1f, 0f, C, 0f, C, 0f, C, 0f }, wl);
        Assert.Equal(new float[] { 0f, 1f, C, 0f, 0f, C, 0f, C }, wr);
        Assert.Equal(0f, wl[3]);            // LFE 丢弃
        Assert.Equal(0f, wr[3]);
    }

    [Fact]
    public void FivePointOne_DownmixesPerBs775()
    {
        // 5.1 = 0x3F → FL, FR, FC, LFE, BL, BR
        var m = new ChannelMixer(6, 0x3F);
        var src = new float[] { 1f, 2f, 4f, 8f, 16f, 32f };
        var dst = new float[2];
        m.Downmix(src, 1, dst);

        float expL = 1f + C * 4f + C * 16f;
        float expR = 2f + C * 4f + C * 32f;
        output.WriteLine($"Lo = FL + c·FC + c·BL = {dst[0]:F6}（期望 {expL:F6}）");
        output.WriteLine($"Ro = FR + c·FC + c·BR = {dst[1]:F6}（期望 {expR:F6}）");
        Assert.Equal(expL, dst[0], 5);
        Assert.Equal(expR, dst[1], 5);
    }

    /// <summary>掩码里有空洞时，未置位的 bit 不占交错槽位。</summary>
    [Fact]
    public void SparseMask_SkipsUnsetBits()
    {
        // 0x207 = FL(0x1) | FR(0x2) | FC(0x4) | SL(0x200)：4 声道，顺序 FL,FR,FC,SL
        var m = new ChannelMixer(4, 0x207);
        Assert.Equal(new float[] { 1f, 0f, C, C }, m.LeftWeights.ToArray());
        Assert.Equal(new float[] { 0f, 1f, C, 0f }, m.RightWeights.ToArray());
    }

    [Fact]
    public void UnknownMask_FallsBackToFirstTwoChannels()
    {
        var m = new ChannelMixer(6, 0);
        var src = new float[] { 1f, 2f, 3f, 4f, 5f, 6f };
        var dst = new float[2];
        m.Downmix(src, 1, dst);
        Assert.Equal(1f, dst[0]);
        Assert.Equal(2f, dst[1]);
        output.WriteLine("掩码未知（0）→ 保守地取前两个声道，不去猜布局");
    }

    [Fact]
    public void Headroom_ScalesAllWeights()
    {
        var m = new ChannelMixer(6, 0x3F, ChannelMixer.RecommendedMultiChannelHeadroom);
        Assert.Equal(ChannelMixer.RecommendedMultiChannelHeadroom, m.LeftWeights[0], 6);
        Assert.Equal(C * ChannelMixer.RecommendedMultiChannelHeadroom, m.LeftWeights[2], 6);
        output.WriteLine($"−3 dB 头空间：FL 权重 {m.LeftWeights[0]:F6}（= 10^(−3/20)）");
    }

    /// <summary>
    /// 下混的增益上界（系数 L1 范数），决定最坏情况需要多少头空间。
    /// <para><b>注意规格 §5 写的「最坏 1 + 0.7071 + 0.7071 = 2.4142（+7.66 dB）」只对 5.1</b>
    /// （FL + c·FC + c·BL）。7.1 的 Lo 还多一路 SL，实际是 1 + 3×0.7071 = 3.1213（+9.89 dB）。
    /// 这里两个都断言，免得后来人照 2.4142 去算头空间而漏掉 7.1。
    /// 不缩放系数是有意的：严格不削幅要整体 −9.89 dB，衰减太狠；
    /// 靠 Dither 的硬限幅 + ClippedSamples 计数兜底。</para>
    /// </summary>
    [Fact]
    public void WorstCaseGain_IsBoundedAndReported()
    {
        static float L1(ChannelMixer m)
        {
            float s = 0f;
            foreach (float w in m.LeftWeights) s += MathF.Abs(w);
            return s;
        }

        float l51 = L1(new ChannelMixer(6, 0x3F));
        float l71 = L1(new ChannelMixer(8, 0x63F));
        output.WriteLine($"5.1 Lo 系数 L1 = {l51:F4}（+{20 * MathF.Log10(l51):F2} dB）—— 规格里的 2.4142");
        output.WriteLine($"7.1 Lo 系数 L1 = {l71:F4}（+{20 * MathF.Log10(l71):F2} dB）—— 多一路 SL");
        Assert.Equal(1f + 2f * C, l51, 5);
        Assert.Equal(1f + 3f * C, l71, 5);
    }
}

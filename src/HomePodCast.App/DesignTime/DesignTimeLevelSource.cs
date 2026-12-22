using System.Diagnostics;
using HomePodCast.App.Contracts;

namespace HomePodCast.App.DesignTime;

/// <summary>
/// 假电平：合成一段「像音乐」的包络，让电平表在没有真音频时也真的在跳。
///
/// 刻意做出来的几个特征，是为了能一眼看出电平表本身有没有写对：
/// 2 秒一循环的段落起伏、每 0.5 秒一次的鼓点冲击、左右声道相位差（不是两条一模一样的条）、
/// 每 11 秒一次故意的过载（&gt; 1.0），用来验证削波红点和峰值保持。
///
/// <see cref="Read"/> 里没有任何堆分配 —— 它每个合成帧被调用一次（60fps）。
/// </summary>
public sealed class DesignTimeLevelSource : ILevelSource
{
    private readonly long _start = Stopwatch.GetTimestamp();

    /// <summary>false 时输出静音（对应「没在推流」）。</summary>
    public bool IsActive { get; set; }

    public LevelSample Read()
    {
        if (!IsActive) return LevelSample.Silence;

        double t = (Stopwatch.GetTimestamp() - _start) / (double)Stopwatch.Frequency;

        // 段落包络：2 秒一循环，0.45 ~ 0.95。
        double section = 0.70 + 0.25 * Math.Sin(t * (2 * Math.PI / 2.0));
        // 鼓点：每 0.5 秒一次，指数衰减。
        double beatPhase = t % 0.5;
        double beat = Math.Exp(-beatPhase * 9.0);
        // 每 11 秒故意推过 0 dBFS 一次，验证削波指示。
        double overload = (t % 11.0) < 0.12 ? 1.35 : 1.0;

        double lPeak = Math.Min(section * (0.55 + 0.45 * beat) * overload, 2.0);
        double rPeak = Math.Min(section * (0.55 + 0.45 * Math.Exp(-((t + 0.25) % 0.5) * 9.0)) * overload, 2.0);

        // RMS 恒低于峰值，且不跟着鼓点抖那么厉害 —— 真实音乐就是这样。
        double lRms = lPeak * 0.55;
        double rRms = rPeak * 0.55;

        return new LevelSample((float)lPeak, (float)lRms, (float)rPeak, (float)rRms);
    }
}

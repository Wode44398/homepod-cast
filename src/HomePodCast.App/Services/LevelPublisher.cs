using System.Runtime.CompilerServices;
using System.Threading;
using HomePodCast.App.Contracts;

namespace HomePodCast.App.Services;

/// <summary>
/// 音频线程 → UI 的电平桥。**零分配、零锁、零 Dispatcher**。
///
/// 规矩：音频线程只调 <see cref="Publish"/>，往四个 int 字段里写 float 的位模式；
/// UI 线程在 CompositionTarget.Rendering 里调 <see cref="Read"/> 取走。
/// 四个字段各自原子、彼此不原子 —— 也就是说 UI 可能读到「左声道是新的、右声道是旧的」
/// 这种撕裂组合。对电平表来说这完全无所谓（差一帧 16ms），
/// 而为此上锁会让音频线程有被 UI 线程阻塞的风险，那才是真事故。
///
/// 用 Volatile.Write + SingleToInt32Bits 而不是裸 float 字段：x64 上裸 float 本来就是原子的，
/// 但这样写在 ARM64 上也正确，且把「这是跨线程字段」这件事写在了脸上。
///
/// ui-spec 2.3 要求电平表反映的是**送进网络的那一路** PCM（重采样与限幅之后），
/// 所以调用点应该在发包前的最后一环，不是采集回调里。
/// </summary>
public sealed class LevelPublisher : ILevelSource
{
    private int _lPeak, _lRms, _rPeak, _rRms;

    /// <summary>由音频线程调用。线性幅度，1.0 = 满刻度。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Publish(float leftPeak, float leftRms, float rightPeak, float rightRms)
    {
        Volatile.Write(ref _lPeak, BitConverter.SingleToInt32Bits(leftPeak));
        Volatile.Write(ref _lRms, BitConverter.SingleToInt32Bits(leftRms));
        Volatile.Write(ref _rPeak, BitConverter.SingleToInt32Bits(rightPeak));
        Volatile.Write(ref _rRms, BitConverter.SingleToInt32Bits(rightRms));
    }

    /// <summary>停流时把表打回零，否则电平条会僵在最后一帧上，看起来像还在推。</summary>
    public void Reset() => Publish(0f, 0f, 0f, 0f);

    public LevelSample Read() => new(
        BitConverter.Int32BitsToSingle(Volatile.Read(ref _lPeak)),
        BitConverter.Int32BitsToSingle(Volatile.Read(ref _lRms)),
        BitConverter.Int32BitsToSingle(Volatile.Read(ref _rPeak)),
        BitConverter.Int32BitsToSingle(Volatile.Read(ref _rRms)));
}

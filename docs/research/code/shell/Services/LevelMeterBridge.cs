using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace HomePodCast.App.Services;

/// <summary>
/// Audio thread -> UI bridge for a 60 fps level meter, with ZERO allocations and
/// ZERO Dispatcher marshalling per audio buffer.
///
/// The rule: the audio thread NEVER touches the Dispatcher, never raises an event,
/// never allocates. It writes a float into a shared field. The UI pulls on
/// CompositionTarget.Rendering, which fires once per composition frame on the UI
/// thread. Push-per-buffer (Dispatcher.BeginInvoke at ~86 Hz for 512-frame buffers
/// at 44.1 kHz) is what makes these meters stutter: each BeginInvoke allocates a
/// DispatcherOperation + closure and can starve input at Normal priority.
/// </summary>
public sealed class LevelMeterBridge : ObservableObject, IDisposable
{
    // Volatile float via Interlocked on the raw bits: a plain float field would be
    // atomic on x64 anyway, but this documents the intent and is correct on ARM64.
    private int _peakBits;
    private int _rmsBits;
    private bool _hooked;

    private float _displayPeak;
    private float _displayRms;

    /// <summary>Called from the audio thread. Lock-free, allocation-free, no barriers beyond the write.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Publish(float peak, float rms)
    {
        Volatile.Write(ref _peakBits, BitConverter.SingleToInt32Bits(peak));
        Volatile.Write(ref _rmsBits, BitConverter.SingleToInt32Bits(rms));
    }

    /// <summary>Bound by the UI. Only ever written on the UI thread.</summary>
    public float Peak { get => _displayPeak; private set => SetProperty(ref _displayPeak, value); }
    public float Rms { get => _displayRms; private set => SetProperty(ref _displayRms, value); }

    public void Attach()
    {
        if (_hooked) return;
        CompositionTarget.Rendering += OnRendering;
        _hooked = true;
    }

    public void Detach()
    {
        if (!_hooked) return;
        CompositionTarget.Rendering -= OnRendering;
        _hooked = false;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        float peak = BitConverter.Int32BitsToSingle(Volatile.Read(ref _peakBits));
        float rms = BitConverter.Int32BitsToSingle(Volatile.Read(ref _rmsBits));

        // Ballistics on the UI thread: fast attack, slow release, so the meter is
        // readable at whatever rate the compositor happens to be running.
        const float attack = 0.6f, release = 0.08f;
        Peak = peak > _displayPeak ? _displayPeak + (peak - _displayPeak) * attack
                                   : _displayPeak + (peak - _displayPeak) * release;
        Rms = rms > _displayRms ? _displayRms + (rms - _displayRms) * attack
                                : _displayRms + (rms - _displayRms) * release;
    }

    public void Dispose() => Detach();
}

/// <summary>
/// For state that is NOT per-frame (connection status, current track, error text)
/// the audio/network thread may marshal, but do it coalesced and at the right
/// priority, never at Send and never at Normal from a realtime thread.
/// </summary>
public static class UiPost
{
    public static void Post(Action a) =>
        Application.Current?.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, a);
}

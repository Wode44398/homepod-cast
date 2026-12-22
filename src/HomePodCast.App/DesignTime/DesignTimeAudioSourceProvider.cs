using HomePodCast.App.Contracts;
using HomePodCast.App.Localization;
using HomePodCast.App.Interop;

namespace HomePodCast.App.DesignTime;

/// <summary>
/// 假音源枚举。端点/会话都是编的，格式故意给 48000/32-bit float/2ch ——
/// 这是 Windows 共享模式最常见的混音格式，正好触发 ui-spec 2.2 里
/// 「→ 44100/16 重采样」那条副标题（44.1k 源才显示「直通」）。
/// </summary>
public sealed class DesignTimeAudioSourceProvider : IAudioSourceProvider
{
    private AudioSourceKind _kind = AudioSourceKind.SystemMix;
    private AudioFormatInfo? _format = new(48000, 32, IsFloat: true, Channels: 2);

    public AudioSourceKind Kind => _kind;
    public AudioFormatInfo? CurrentFormat => _format;

    public IReadOnlyList<AudioEndpointInfo> Endpoints { get; } =
    [
        new("{0.0.0.00000000}.{default}", Msg.T("扬声器 (Realtek(R) Audio)", "Speakers (Realtek(R) Audio)"), IsDefault: true, IsCapture: false),
        new("{0.0.0.00000000}.{hdmi}", "LG TV (NVIDIA High Definition Audio)", IsDefault: false, IsCapture: false),
        new("{0.0.1.00000000}.{stereomix}", Msg.T("立体声混音 (Realtek(R) Audio)", "Stereo Mix (Realtek(R) Audio)"), IsDefault: false, IsCapture: true),
    ];

    public IReadOnlyList<AudioSessionInfo> Sessions { get; } =
    [
        new(9142, "msedge", Msg.T("Bilibili — 4K HDR 演示", "YouTube — 4K HDR demo"), null),
        new(7331, "Spotify", "Spotify Premium", null),
        new(4410, "foobar2000", "foobar2000 v2.1", null),
    ];

    // Win11 22000+ 才有进程 loopback（AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK）。
    public bool IsProcessLoopbackSupported => WindowEffects.IsWin11;

    public string? ProcessLoopbackUnavailableReason =>
        IsProcessLoopbackSupported ? null : Loc.T("S.Source.ProcessUnsupported");

    public event EventHandler? Changed;

    public void SetSessionWatch(bool enabled) { }

    public Task RefreshAsync() { Changed?.Invoke(this, EventArgs.Empty); return Task.CompletedTask; }

    public Task SelectSystemMixAsync()
    {
        _kind = AudioSourceKind.SystemMix;
        _format = new AudioFormatInfo(48000, 32, true, 2);
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task SelectEndpointAsync(string endpointId)
    {
        _kind = AudioSourceKind.SpecificDevice;
        // 故意让「立体声混音」报 44.1k，好让界面上那条「直通，无重采样」分支也能被看到。
        _format = endpointId.Contains("stereomix", StringComparison.Ordinal)
            ? new AudioFormatInfo(44100, 16, false, 2)
            : new AudioFormatInfo(48000, 32, true, 2);
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task SelectProcessAsync(int processId)
    {
        _kind = AudioSourceKind.SpecificProcess;
        _format = new AudioFormatInfo(48000, 32, true, 2);
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task SelectFilesAsync(IReadOnlyList<string> paths)
    {
        _kind = AudioSourceKind.LocalFile;
        _format = new AudioFormatInfo(44100, 16, false, 2);
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}

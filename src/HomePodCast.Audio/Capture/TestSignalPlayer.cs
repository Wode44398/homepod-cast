using System.Runtime.InteropServices;
using System.Threading;
using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>
/// 把一段 float32 立体声 44.1 kHz 的测试信号放到<b>指定</b>渲染端点上（null = 默认设备）。
///
/// 测量工具专用。之所以不用 <c>System.Media.SoundPlayer</c>：它只能放到「当前默认设备」，
/// 而默认设备是会变的 —— 插上蓝牙耳机当测量麦克风的那一刻，Windows 就把默认播放设备换成了耳机，
/// 测试音于是放进了耳机、参考 loopback 也抓到了耳机上，量出来的东西完全不是日常用的那条链路。
/// 指定端点之后，测的永远是用户平时在用的那个输出设备，与当时谁是默认无关。
///
/// push 模式、100 ms 缓冲、10 ms 补一次；带 AUTOCONVERTPCM，端点是什么混音格式都能放。
/// </summary>
public sealed class TestSignalPlayer : IDisposable
{
    private const long BufferDuration100ns = 100 * 10_000L;
    private const int TopUpIntervalMs = 10;

    private readonly IAudioClient _client;
    private readonly IAudioRenderClient _render;
    private readonly uint _bufferFrames;
    private readonly float[] _signal;
    private readonly bool _loop;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly Thread _thread;
    private int _position;      // 帧
    private int _disposed;

    private TestSignalPlayer(IAudioClient client, IAudioRenderClient render, uint bufferFrames,
                             float[] signal, bool loop)
    {
        _client = client;
        _render = render;
        _bufferFrames = bufferFrames;
        _signal = signal;
        _loop = loop;
        _thread = new Thread(Pump) { IsBackground = true, Name = "TestSignalPlayer" };
    }

    /// <summary>信号放完了（非循环模式）。</summary>
    public bool Finished { get; private set; }

    /// <param name="endpointId">渲染端点 ID；null = 默认播放设备。</param>
    /// <param name="interleavedStereo">交错立体声 float32，44100 Hz。</param>
    /// <param name="loop">放完从头再来。</param>
    public static TestSignalPlayer Start(string? endpointId, float[] interleavedStereo, bool loop = false)
    {
        ArgumentNullException.ThrowIfNull(interleavedStereo);
        if (interleavedStereo.Length < 2) throw new ArgumentException(Msg.T("信号是空的", "The signal is empty"), nameof(interleavedStereo));

        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioRenderClient? render = null;
        IntPtr pFormat = IntPtr.Zero;
        TestSignalPlayer? player = null;

        // COM 活放到一条 MTA 线程上做：调用方可能是 WPF 的 STA 线程。
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                enumerator = ComUtil.CreateDeviceEnumerator();
                if (endpointId is null)
                    ComUtil.ThrowIfFailed(
                        enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device),
                        "GetDefaultAudioEndpoint");
                else
                    ComUtil.ThrowIfFailed(enumerator.GetDevice(endpointId, out device), $"GetDevice({endpointId})");
                if (device is null) throw new WasapiException(Msg.T("拿不到渲染端点", "No render endpoint available"), HResult.E_FAIL);

                client = ComUtil.Activate<IAudioClient>(device, Native.IID_IAudioClient, "Activate(IAudioClient)");
                AudioCaptureFormat format = AudioCaptureFormat.Float32(44100, 2);
                pFormat = AudioCaptureFormat.ToUnmanagedWaveFormat(format);
                uint flags = AudClnt.STREAMFLAGS_AUTOCONVERTPCM | AudClnt.STREAMFLAGS_SRC_DEFAULT_QUALITY;
                ComUtil.ThrowIfFailed(
                    client.Initialize(AudClnt.SHAREMODE_SHARED, flags, BufferDuration100ns, 0, pFormat, IntPtr.Zero),
                    "IAudioClient::Initialize(render)");
                ComUtil.ThrowIfFailed(client.GetBufferSize(out uint total), "GetBufferSize");
                render = ComUtil.GetService<IAudioRenderClient>(client, Native.IID_IAudioRenderClient,
                                                                "GetService(IAudioRenderClient)");

                player = new TestSignalPlayer(client, render, total, interleavedStereo, loop);
                player.Fill();                       // 先填满再 Start，免得一启动就欠载
                ComUtil.ThrowIfFailed(client.Start(), "IAudioClient::Start(render)");
                client = null;                       // 所有权已转移
                render = null;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                if (pFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(pFormat);
                ComUtil.Release(ref render);
                ComUtil.Release(ref client);
                ComUtil.Release(ref device);
                ComUtil.Release(ref enumerator);
            }
        })
        { IsBackground = true, Name = "TestSignalPlayer.Start" };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        worker.Join();

        if (failure is not null || player is null)
            throw new InvalidOperationException(Msg.T($"测试信号放不出来：{failure?.Message ?? "未知原因"}", $"The test signal could not be played: {failure?.Message ?? "unknown reason"}"), failure);

        player._thread.Start();
        return player;
    }

    private void Pump()
    {
        while (!_stop.IsSet)
        {
            Fill();
            if (_stop.Wait(TopUpIntervalMs)) return;
        }
    }

    private unsafe void Fill()
    {
        if (_client.GetCurrentPadding(out uint padding) != 0 || padding >= _bufferFrames) return;
        uint avail = _bufferFrames - padding;
        if (_render.GetBuffer(avail, out IntPtr pData) != 0) return;

        var dst = new Span<float>((void*)pData, (int)avail * 2);
        int totalFrames = _signal.Length / 2;
        int written = 0;
        while (written < (int)avail)
        {
            if (_position >= totalFrames)
            {
                if (!_loop) { Finished = true; break; }
                _position = 0;
            }
            int n = Math.Min((int)avail - written, totalFrames - _position);
            _signal.AsSpan(_position * 2, n * 2).CopyTo(dst.Slice(written * 2));
            _position += n;
            written += n;
        }
        dst.Slice(written * 2).Clear();
        _render.ReleaseBuffer(avail, 0);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Set();
        if (_thread.IsAlive) _thread.Join(500);
        try { _client.Stop(); } catch { /* 设备可能已经没了 */ }
        IAudioRenderClient? r = _render;
        IAudioClient? c = _client;
        ComUtil.Release(ref r);
        ComUtil.Release(ref c);
        _stop.Dispose();
    }
}

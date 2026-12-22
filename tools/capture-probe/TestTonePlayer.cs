using System.Runtime.InteropServices;
using HomePodCast.Audio.Capture;
using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Tools.CaptureProbe;

/// <summary>
/// 往默认播放设备推一段正弦波，用来端到端验证采集路径。
///
/// 光捕获一个安静的系统只能证明"包在流动"，证明不了 float32 的字节序/交错/幅度是对的 ——
/// 全零的数据无论怎么解释都是全零。放一个已知幅度的正弦进去，再看采到的峰值对不对，
/// 才能把整条数据路径钉死。
///
/// 顺带还能验证研究报告里那条差异：同样 0.5 幅度，
/// 端点 loopback 会被主音量削（主音量 −8 dB 时采到 0.199），进程 loopback 采到 0.5000。
/// </summary>
internal sealed class TestTonePlayer : IDisposable
{
    private const long BufferDuration100ns = 200 * 10_000L;   // 200 ms，push 模式够用
    private const int TopUpIntervalMs = 20;

    private readonly IAudioClient _client;
    private readonly IAudioRenderClient _render;
    private readonly uint _bufferFrames;
    private readonly AudioCaptureFormat _format;
    private readonly double _frequency;
    private readonly float _amplitude;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly Thread _thread;
    private long _phase;   // 已生成的帧数，保证跨缓冲连续（不连续 = 咔哒声 + 峰值测不准）
    private int _disposed;

    public AudioCaptureFormat Format => _format;

    private TestTonePlayer(IAudioClient client, IAudioRenderClient render, uint bufferFrames,
                           AudioCaptureFormat format, double frequency, float amplitude)
    {
        _client = client;
        _render = render;
        _bufferFrames = bufferFrames;
        _format = format;
        _frequency = frequency;
        _amplitude = amplitude;
        // 线程在 Start() 里才起：构造函数里就起的话，它会和 Start() 的预填并发写同一块缓冲
        // （GetBuffer/ReleaseBuffer 不是线程安全的，撞上就是 AUDCLNT_E_OUT_OF_ORDER）。
        _thread = new Thread(Pump) { IsBackground = true, Name = "TestTonePlayer" };
    }

    /// <summary>起一段测试音。失败返回 null 并把原因写进 <paramref name="error"/>。</summary>
    public static TestTonePlayer? TryStart(out string? error, double frequency = 1000.0, float amplitude = 0.5f)
    {
        error = null;
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioRenderClient? render = null;
        IntPtr pMix = IntPtr.Zero;
        try
        {
            Guid clsid = Native.CLSID_MMDeviceEnumerator;
            Guid iidEnum = Native.IID_IMMDeviceEnumerator;
            if (Native.CoCreateInstance(ref clsid, IntPtr.Zero, Native.CLSCTX_ALL, ref iidEnum, out object? eo) < 0)
            { error = "CoCreateInstance(MMDeviceEnumerator) 失败"; return null; }
            enumerator = (IMMDeviceEnumerator)eo!;

            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device) < 0 || device is null)
            { error = "没有默认播放设备"; return null; }

            Guid iid = Native.IID_IAudioClient;
            if (device.Activate(ref iid, Native.CLSCTX_ALL, IntPtr.Zero, out object? o) < 0 || o is null)
            { error = "Activate(IAudioClient) 失败"; return null; }
            client = (IAudioClient)o;

            if (client.GetMixFormat(out pMix) < 0 || pMix == IntPtr.Zero)
            { error = "GetMixFormat 失败"; return null; }
            AudioCaptureFormat fmt = AudioCaptureFormat.FromWaveFormat(pMix);

            // 只支持 float32 和 16-bit int 两种混音格式。别的（24-bit packed 等）直接放弃，
            // 这是探针不是播放器，写全没意义。
            bool supported = (fmt.SampleType == PcmSampleType.Float && fmt.BitsPerSample == 32)
                          || (fmt.SampleType == PcmSampleType.Int && fmt.BitsPerSample == 16);
            if (!supported) { error = $"混音格式 {fmt} 不在测试音支持范围（只做 float32 / int16）"; return null; }

            int hr = client.Initialize(AudClnt.SHAREMODE_SHARED, 0, BufferDuration100ns, 0, pMix, IntPtr.Zero);
            if (hr < 0) { error = $"Initialize 失败 0x{hr:X8}"; return null; }
            if (client.GetBufferSize(out uint total) < 0 || total == 0) { error = "GetBufferSize 失败"; return null; }

            Guid iidRender = Native.IID_IAudioRenderClient;
            if (client.GetService(ref iidRender, out object? ro) < 0 || ro is null)
            { error = "GetService(IAudioRenderClient) 失败"; return null; }
            render = (IAudioRenderClient)ro;

            var player = new TestTonePlayer(client, render, total, fmt, frequency, amplitude);
            client = null;   // 所有权转移
            render = null;
            if (player.Start(out error)) return player;
            player.Dispose();
            return null;
        }
        finally
        {
            if (pMix != IntPtr.Zero) Native.CoTaskMemFree(pMix);
            ReleaseCom(ref render);
            ReleaseCom(ref client);
            ReleaseCom(ref device);
            ReleaseCom(ref enumerator);
        }
    }

    private bool Start(out string? error)
    {
        error = null;
        Fill(_bufferFrames);          // 先填满再 Start，否则一启动就欠载
        int hr = _client.Start();
        if (hr < 0) { error = $"IAudioClient::Start 失败 0x{hr:X8}"; return false; }
        _thread.Start();
        return true;
    }

    private void Pump()
    {
        while (!_stop.IsSet)
        {
            if (_client.GetCurrentPadding(out uint padding) == 0 && padding < _bufferFrames)
                Fill(_bufferFrames - padding);
            if (_stop.Wait(TopUpIntervalMs)) return;
        }
    }

    private unsafe void Fill(uint frames)
    {
        if (frames == 0) return;
        if (_render.GetBuffer(frames, out IntPtr p) != 0 || p == IntPtr.Zero) return;

        int ch = _format.Channels;
        double step = 2.0 * Math.PI * _frequency / _format.SampleRate;
        long phase = _phase;

        if (_format.SampleType == PcmSampleType.Float)
        {
            float* dst = (float*)p;
            for (uint i = 0; i < frames; i++)
            {
                float v = (float)(_amplitude * Math.Sin(step * (phase + i)));
                for (int c = 0; c < ch; c++) dst[i * ch + c] = v;
            }
        }
        else
        {
            short* dst = (short*)p;
            for (uint i = 0; i < frames; i++)
            {
                short v = (short)(_amplitude * short.MaxValue * Math.Sin(step * (phase + i)));
                for (int c = 0; c < ch; c++) dst[i * ch + c] = v;
            }
        }
        _phase = phase + frames;
        _render.ReleaseBuffer(frames, 0);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Set();
        if (_thread.IsAlive) _thread.Join(500);
        try { _client.Stop(); } catch { }
        IAudioRenderClient? r = _render;
        IAudioClient? c = _client;
        ReleaseCom(ref r);
        ReleaseCom(ref c);
        _stop.Dispose();
    }

    private static void ReleaseCom<T>(ref T? obj) where T : class
    {
        if (obj is null) return;
        object o = obj;
        obj = null;
        if (Marshal.IsComObject(o))
        {
            try { Marshal.ReleaseComObject(o); } catch (ArgumentException) { }
        }
    }
}

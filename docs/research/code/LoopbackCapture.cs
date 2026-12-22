// LoopbackCapture — system-audio capture for the HomePod AirPlay sender.
//
// Two backends, one API:
//   * ProcessLoopback  (Windows 11 / build 20348+) — ActivateAudioInterfaceAsync on the
//     "VAD\Process_Loopback" virtual device, EXCLUDE our own process tree.
//     Delivers a continuous, gap-free stream even when nothing is playing, and taps the
//     audio BEFORE session/master volume. This is the preferred backend.
//   * EndpointLoopback (any Windows 10+) — classic AUDCLNT_STREAMFLAGS_LOOPBACK on the
//     default render endpoint. Produces NOTHING while the audio engine is idle, and is
//     attenuated by the master volume slider. Needs the silent-render keep-alive and the
//     wall-clock zero-fill below.
//
// Both run event-driven (AUDCLNT_STREAMFLAGS_EVENTCALLBACK) on an MMCSS "Pro Audio" thread
// and use AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM so WASAPI does the resample / channel-mix /
// sample-format conversion into whatever the AirPlay stage wants (e.g. 44100/2/float32).
//
// Verified to compile and run on Windows 11 26200 / .NET 10. See
// docs/research/windows-audio-capture.md for the measurements behind every constant here.

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using HomePodCast.Audio.Interop;

namespace HomePodCast.Audio;

public enum CaptureBackend { Auto, ProcessLoopback, EndpointLoopback }

public enum CaptureSampleFormat { Float32, Int16 }

public sealed class LoopbackCaptureOptions
{
    public CaptureBackend Backend { get; init; } = CaptureBackend.Auto;
    public int SampleRate { get; init; } = 44100;
    public int Channels { get; init; } = 2;
    public CaptureSampleFormat SampleFormat { get; init; } = CaptureSampleFormat.Float32;
    /// <summary>Process-loopback only: capture everything EXCEPT this process tree.</summary>
    public uint ExcludeProcessId { get; init; } = 0; // 0 => current process
    public bool UseMmcss { get; init; } = true;
    /// <summary>Endpoint-loopback only: keep the audio engine spinning with a silent render stream.</summary>
    public bool SilentRenderKeepAlive { get; init; } = true;
}

/// <param name="Data">Interleaved PCM in the negotiated format. Valid only for the duration of the callback.</param>
/// <param name="FrameCount">Frames in <paramref name="Data"/>.</param>
/// <param name="StreamFrameOffset">Frame index of the first frame since Start(), including injected silence.</param>
/// <param name="Qpc100ns">Packet timestamp from WASAPI (100 ns units, QPC-derived), 0 if unavailable.</param>
/// <param name="Flags">Raw AUDCLNT_BUFFERFLAGS_* from GetBuffer; 0 for injected silence.</param>
/// <param name="IsInjectedSilence">True when this block was synthesised by the wall clock, not captured.</param>
public readonly record struct CapturedAudio(
    ReadOnlyMemory<byte> Data, int FrameCount, long StreamFrameOffset,
    long Qpc100ns, uint Flags, bool IsInjectedSilence);

public sealed class LoopbackCapture : IDisposable
{
    // ---- tunables, all justified by measurements in the research note ----
    private const int  EventWaitMs        = 100;   // > 2 engine periods; a timeout is a real stall
    private const long StallThreshold100ns = 25 * 10_000; // 25 ms with no packet => stream is stalled
    private const int  MaxSilenceChunkFrames = 4096;

    private readonly LoopbackCaptureOptions _opt;
    private readonly object _gate = new();
    private Thread? _thread;
    private volatile bool _running;
    private ManualResetEventSlim _stop = new(false);
    private volatile bool _rebuildRequested;
    private long _qpcFreq;

    public event Action<CapturedAudio>? DataAvailable;
    public event Action<Exception>? Faulted;
    /// <summary>Raised after a device change / stream loss forced a rebuild.</summary>
    public event Action? StreamRestarted;

    public int SampleRate => _opt.SampleRate;
    public int Channels => _opt.Channels;
    public int BytesPerFrame { get; private set; }
    public CaptureBackend ActiveBackend { get; private set; }
    /// <summary>Frames handed to DataAvailable since Start(), including injected silence.</summary>
    public long TotalFrames => Interlocked.Read(ref _framesEmitted);

    private long _framesEmitted;

    public LoopbackCapture(LoopbackCaptureOptions? options = null)
    {
        _opt = options ?? new LoopbackCaptureOptions();
        Native.QueryPerformanceFrequency(out _qpcFreq);
        int bits = _opt.SampleFormat == CaptureSampleFormat.Float32 ? 32 : 16;
        BytesPerFrame = _opt.Channels * bits / 8;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
            _stop = new ManualResetEventSlim(false);
            _thread = new Thread(ThreadMain)
            { IsBackground = true, Name = "LoopbackCapture", Priority = ThreadPriority.Highest };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    public void Stop()
    {
        Thread? t;
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            _stop.Set();
            t = _thread; _thread = null;
        }
        t?.Join(2000);
    }

    public void Dispose() { Stop(); _stop.Dispose(); }

    // =====================================================================
    private void ThreadMain()
    {
        IntPtr mmcss = IntPtr.Zero;
        if (_opt.UseMmcss)
        {
            uint idx = 0;
            mmcss = Native.AvSetMmThreadCharacteristicsW("Pro Audio", ref idx);
            if (mmcss != IntPtr.Zero) Native.AvSetMmThreadPriority(mmcss, 2 /* AVRT_PRIORITY_CRITICAL */);
        }
        try
        {
            int backoffMs = 0;
            while (_running)
            {
                try { CaptureSession(); }
                catch (Exception ex)
                {
                    Faulted?.Invoke(ex);
                    backoffMs = backoffMs == 0 ? 100 : Math.Min(backoffMs * 2, 2000);
                }
                if (!_running) break;
                if (backoffMs > 0 && _stop.Wait(backoffMs)) break;
                backoffMs = backoffMs == 0 ? 100 : backoffMs;
                StreamRestarted?.Invoke();
            }
        }
        finally
        {
            if (mmcss != IntPtr.Zero) Native.AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    // One attempt: build the graph, pump it until stop or a fatal HRESULT, tear it down.
    private void CaptureSession()
    {
        IMMDeviceEnumerator? enumerator = null;
        DeviceWatcher? watcher = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        SilentRenderKeepAlive? keepAlive = null;
        AutoResetEvent? evt = null;
        IntPtr pFormat = IntPtr.Zero;
        byte[] scratch = new byte[MaxSilenceChunkFrames * BytesPerFrame];

        try
        {
            var clsid = Native.CLSID_MMDeviceEnumerator;
            var iidEnum = typeof(IMMDeviceEnumerator).GUID;
            Hr(Native.CoCreateInstance(ref clsid, IntPtr.Zero, Native.CLSCTX_ALL, ref iidEnum, out object eo),
               "CoCreateInstance(MMDeviceEnumerator)");
            enumerator = (IMMDeviceEnumerator)eo;

            _rebuildRequested = false;
            watcher = new DeviceWatcher(() => _rebuildRequested = true);
            enumerator.RegisterEndpointNotificationCallback(watcher);

            pFormat = BuildFormat();

            var backend = _opt.Backend;
            if (backend == CaptureBackend.Auto)
                backend = IsProcessLoopbackSupported() ? CaptureBackend.ProcessLoopback : CaptureBackend.EndpointLoopback;

            uint flags = AudClnt.STREAMFLAGS_LOOPBACK | AudClnt.STREAMFLAGS_EVENTCALLBACK |
                         AudClnt.STREAMFLAGS_AUTOCONVERTPCM | AudClnt.STREAMFLAGS_SRC_DEFAULT_QUALITY;

            if (backend == CaptureBackend.ProcessLoopback)
            {
                uint pid = _opt.ExcludeProcessId != 0 ? _opt.ExcludeProcessId : (uint)Environment.ProcessId;
                client = ActivateProcessLoopback(pid, PROCESS_LOOPBACK_MODE.EXCLUDE_TARGET_PROCESS_TREE);
                // NOTE: GetMixFormat returns E_NOTIMPL on this client — we MUST supply pFormat ourselves.
                Hr(client.Initialize(AudClnt.SHAREMODE_SHARED, flags, 0, 0, pFormat, IntPtr.Zero),
                   "Initialize(process loopback)");
            }
            else
            {
                Hr(enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out IMMDevice dev),
                   "GetDefaultAudioEndpoint");
                if (_opt.SilentRenderKeepAlive) keepAlive = SilentRenderKeepAlive.Start(dev);
                var iidAc = Native.IID_IAudioClient;
                Hr(dev.Activate(ref iidAc, Native.CLSCTX_ALL, IntPtr.Zero, out object co), "Activate(IAudioClient)");
                client = (IAudioClient)co;
                Hr(client.Initialize(AudClnt.SHAREMODE_SHARED, flags, 0, 0, pFormat, IntPtr.Zero),
                   "Initialize(endpoint loopback)");
            }
            ActiveBackend = backend;

            evt = new AutoResetEvent(false);
            Hr(client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
            var iidCap = Native.IID_IAudioCaptureClient;
            Hr(client.GetService(ref iidCap, out object capO), "GetService(IAudioCaptureClient)");
            capture = (IAudioCaptureClient)capO;

            Hr(client.Start(), "Start");

            long epoch = Qpc100ns();
            long lastPacket = epoch;
            var waitHandles = new WaitHandle[] { evt, _stop.WaitHandle };

            while (_running && !_rebuildRequested)
            {
                int w = WaitHandle.WaitAny(waitHandles, EventWaitMs);
                if (w == 1) break;                       // Stop()
                long now = Qpc100ns();

                bool gotAny = false;
                while (true)
                {
                    int hr = capture.GetBuffer(out IntPtr pData, out uint frames, out uint bflags,
                                               out _, out ulong qpc);
                    if (hr == AudClnt.S_BUFFER_EMPTY) break;
                    if (hr != 0)
                    {
                        if (hr is AudClnt.E_DEVICE_INVALIDATED or AudClnt.E_RESOURCES_INVALIDATED
                                or AudClnt.E_SERVICE_NOT_RUNNING)
                            throw new COMException($"GetBuffer 0x{hr:X8} — rebuilding", hr);
                        if (hr == AudClnt.E_BUFFER_ERROR) break;   // transient, wait for the next pass
                        throw new COMException($"GetBuffer failed 0x{hr:X8}", hr);
                    }
                    if (frames == 0) { capture.ReleaseBuffer(0); break; }

                    gotAny = true;
                    Emit(pData, (int)frames, (bflags & AudClnt.BUFFERFLAGS_TIMESTAMP_ERROR) != 0 ? 0 : (long)qpc,
                         bflags, injected: false);
                    capture.ReleaseBuffer(frames);
                }
                if (gotAny) lastPacket = now;

                // --- wall-clock zero fill (only when the stream is genuinely stalled) ---
                // Never triggers on the process-loopback backend, which never stalls;
                // it is the whole reason the endpoint backend is usable at all.
                if (!gotAny && now - lastPacket > StallThreshold100ns)
                {
                    long target = (long)((now - epoch) * (double)_opt.SampleRate / 10_000_000.0)
                                  - _opt.SampleRate / 100;                // stay ~10 ms behind the wall clock
                    long shortfall = target - Interlocked.Read(ref _framesEmitted);
                    while (shortfall > 0 && _running)
                    {
                        int n = (int)Math.Min(shortfall, MaxSilenceChunkFrames);
                        Array.Clear(scratch, 0, n * BytesPerFrame);
                        EmitManaged(scratch, n, now, 0, injected: true);
                        shortfall -= n;
                    }
                }
            }
            client.Stop();
        }
        finally
        {
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            keepAlive?.Dispose();
            evt?.Dispose();
            if (pFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(pFormat);
            if (enumerator != null)
            {
                if (watcher != null) enumerator.UnregisterEndpointNotificationCallback(watcher);
                Marshal.ReleaseComObject(enumerator);
            }
        }
    }

    private unsafe void Emit(IntPtr p, int frames, long qpc, uint flags, bool injected)
    {
        int bytes = frames * BytesPerFrame;
        var span = new ReadOnlySpan<byte>((void*)p, bytes);
        var buf = new byte[bytes];       // TODO: swap for a pooled ring buffer in production
        span.CopyTo(buf);
        EmitManaged(buf, frames, qpc, flags, injected);
    }

    private void EmitManaged(byte[] buf, int frames, long qpc, uint flags, bool injected)
    {
        long offset = Interlocked.Read(ref _framesEmitted);
        DataAvailable?.Invoke(new CapturedAudio(
            new ReadOnlyMemory<byte>(buf, 0, frames * BytesPerFrame), frames, offset, qpc, flags, injected));
        Interlocked.Add(ref _framesEmitted, frames);
    }

    // ---------------------------------------------------------------------
    private IntPtr BuildFormat()
    {
        // A plain 18-byte WAVEFORMATEX is accepted by both backends when AUTOCONVERTPCM is set
        // (verified for 44100/48000/96000, 16/24/32-bit, mono and stereo).
        // Use WAVEFORMATEXTENSIBLE instead if you need an explicit dwChannelMask.
        var wf = new WAVEFORMATEX
        {
            wFormatTag = _opt.SampleFormat == CaptureSampleFormat.Float32
                       ? WaveFormatTag.WAVE_FORMAT_IEEE_FLOAT : WaveFormatTag.WAVE_FORMAT_PCM,
            nChannels = (ushort)_opt.Channels,
            nSamplesPerSec = (uint)_opt.SampleRate,
            wBitsPerSample = (ushort)(_opt.SampleFormat == CaptureSampleFormat.Float32 ? 32 : 16),
            cbSize = 0
        };
        wf.nBlockAlign = (ushort)(wf.nChannels * wf.wBitsPerSample / 8);
        wf.nAvgBytesPerSec = wf.nSamplesPerSec * wf.nBlockAlign;
        IntPtr p = Marshal.AllocCoTaskMem(Marshal.SizeOf<WAVEFORMATEX>());
        Marshal.StructureToPtr(wf, p, false);
        return p;
    }

    public static bool IsProcessLoopbackSupported() =>
        Environment.OSVersion.Platform == PlatformID.Win32NT && Environment.OSVersion.Version.Build >= 20348;

    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler
    {
        public readonly ManualResetEventSlim Done = new(false);
        public int Hr; public object? Iface;
        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
        {
            Hr = op.GetActivateResult(out int r, out object i);
            if (Hr == 0) { Hr = r; Iface = i; }
            Done.Set();
            return 0;
        }
    }

    private static IAudioClient ActivateProcessLoopback(uint pid, PROCESS_LOOPBACK_MODE mode)
    {
        var ap = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.PROCESS_LOOPBACK,
            ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
            { TargetProcessId = pid, ProcessLoopbackMode = mode }
        };
        int cb = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();   // 12
        IntPtr pAp = Marshal.AllocCoTaskMem(cb);
        IntPtr pPv = IntPtr.Zero;
        try
        {
            Marshal.StructureToPtr(ap, pAp, false);
            var pv = new PROPVARIANT_BLOB { vt = 65 /* VT_BLOB */, cbSize = (uint)cb, pBlobData = pAp };
            pPv = Marshal.AllocCoTaskMem(Marshal.SizeOf<PROPVARIANT_BLOB>());
            Marshal.StructureToPtr(pv, pPv, false);

            var handler = new ActivationHandler();
            var iid = Native.IID_IAudioClient;
            int hr = Native.ActivateAudioInterfaceAsync(
                Native.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, ref iid, pPv, handler, out _);
            if (hr != 0) throw new COMException($"ActivateAudioInterfaceAsync 0x{hr:X8}", hr);
            if (!handler.Done.Wait(5000)) throw new TimeoutException("ActivateCompleted did not fire");
            if (handler.Hr != 0) throw new COMException($"process loopback activation 0x{handler.Hr:X8}", handler.Hr);
            return (IAudioClient)handler.Iface!;
        }
        finally
        {
            if (pPv != IntPtr.Zero) Marshal.FreeCoTaskMem(pPv);
            Marshal.FreeCoTaskMem(pAp);
        }
    }

    private long Qpc100ns()
    {
        Native.QueryPerformanceCounter(out long t);
        return (long)(t * (10_000_000.0 / _qpcFreq));
    }

    private static void Hr(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} failed 0x{hr:X8}", hr);
    }

    // ---- IMMNotificationClient: flag a rebuild, never block, never call back into MMDevice ----
    private sealed class DeviceWatcher : IMMNotificationClient
    {
        private readonly Action _onChange;
        public DeviceWatcher(Action onChange) => _onChange = onChange;
        public int OnDeviceStateChanged(string id, uint state) { _onChange(); return 0; }
        public int OnDeviceAdded(string id) => 0;
        public int OnDeviceRemoved(string id) { _onChange(); return 0; }
        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string id)
        { if (flow == EDataFlow.eRender && role == ERole.eConsole) _onChange(); return 0; }
        public int OnPropertyValueChanged(string id, PROPERTYKEY key) => 0;
    }
}

/// <summary>
/// Endpoint-loopback backend only. WASAPI produces no loopback packets while the audio engine
/// is idle; a shared-mode render stream that pushes silence keeps it spinning so the loopback
/// clock stays locked to the device instead of being synthesised. Measured: without this,
/// 0 packets in 4 s; with it, exactly one 480-frame packet every 10 ms.
/// </summary>
public sealed class SilentRenderKeepAlive : IDisposable
{
    private readonly IAudioClient _client;
    private readonly IAudioRenderClient _render;
    private readonly uint _bufferFrames;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly Thread _thread;

    private SilentRenderKeepAlive(IAudioClient c, IAudioRenderClient r, uint frames)
    {
        _client = c; _render = r; _bufferFrames = frames;
        _thread = new Thread(Pump) { IsBackground = true, Name = "SilentRenderKeepAlive" };
        _thread.Start();
    }

    public static SilentRenderKeepAlive? Start(IMMDevice device)
    {
        var iid = Native.IID_IAudioClient;
        if (device.Activate(ref iid, Native.CLSCTX_ALL, IntPtr.Zero, out object o) != 0) return null;
        var c = (IAudioClient)o;
        if (c.GetMixFormat(out IntPtr pMix) != 0) return null;
        try
        {
            // 100 ms push-mode buffer; no event handle needed, we just top it up.
            if (c.Initialize(AudClnt.SHAREMODE_SHARED, 0, 100 * 10_000L, 0, pMix, IntPtr.Zero) != 0) return null;
            if (c.GetBufferSize(out uint total) != 0) return null;
            var iidR = Native.IID_IAudioRenderClient;
            if (c.GetService(ref iidR, out object ro) != 0) return null;
            var r = (IAudioRenderClient)ro;
            if (r.GetBuffer(total, out _) == 0) r.ReleaseBuffer(total, AudClnt.BUFFERFLAGS_SILENT);
            if (c.Start() != 0) return null;
            return new SilentRenderKeepAlive(c, r, total);
        }
        finally { Native.CoTaskMemFree(pMix); }
    }

    private void Pump()
    {
        while (!_stop.IsSet)
        {
            if (_client.GetCurrentPadding(out uint pad) == 0)
            {
                uint avail = _bufferFrames - pad;
                if (avail > 0 && _render.GetBuffer(avail, out _) == 0)
                    _render.ReleaseBuffer(avail, AudClnt.BUFFERFLAGS_SILENT);
            }
            if (_stop.Wait(20)) return;
        }
    }

    public void Dispose()
    {
        _stop.Set();
        _thread.Join(500);
        _client.Stop();
        Marshal.ReleaseComObject(_render);
        Marshal.ReleaseComObject(_client);
        _stop.Dispose();
    }
}

using System.Collections.Concurrent;
using System.Threading;
using HomePodCast.Audio.Capture.Interop;

namespace HomePodCast.Audio.Capture;

/// <summary>端点方向。</summary>
public enum AudioDataFlow { Render = 0, Capture = 1, All = 2 }

/// <summary>端点角色。<see cref="Communications"/> 是通话设备，做 loopback 时不要跟着它走。</summary>
public enum AudioDeviceRole { Console = 0, Multimedia = 1, Communications = 2 }

/// <summary>DEVICE_STATE_*。</summary>
[Flags]
public enum AudioDeviceState
{
    Active = 0x1,
    Disabled = 0x2,
    NotPresent = 0x4,
    Unplugged = 0x8
}

/// <summary>设备变化事件的类型。</summary>
public enum AudioDeviceChangeKind
{
    /// <summary>默认设备变了。<see cref="AudioDeviceChange.Flow"/> / <see cref="AudioDeviceChange.Role"/> 有效。</summary>
    DefaultChanged,
    DeviceAdded,
    DeviceRemoved,
    /// <summary>启用/禁用/拔插。<see cref="AudioDeviceChange.State"/> 有效。</summary>
    StateChanged
}

/// <summary>一条设备变化。</summary>
public readonly record struct AudioDeviceChange(
    AudioDeviceChangeKind Kind,
    string? DeviceId,
    AudioDataFlow Flow,
    AudioDeviceRole Role,
    AudioDeviceState State);

/// <summary>
/// 监听默认设备切换、设备增删、设备状态变化，用于让上层无缝重建采集。
///
/// 【为什么要单独一条线程】<c>IMMNotificationClient</c> 的回调有三条官方铁律：
/// 不能阻塞、不能在回调里调 Register/Unregister、不能在回调里释放 MMDevice 的最后一个引用。
/// 违反第一条会卡住整个音频服务的通知派发（所有 app 一起卡），违反后两条直接死锁。
/// 所以回调里只做一件事：把事件塞进队列。真正的处理（包括订阅方的任意代码）在这条工作线程上跑。
///
/// 这条线程还是 MTA，并且**枚举器的创建、注册、注销、释放全部在它上面完成** ——
/// 免得从 WPF 的 STA 线程创建 RCW、又从别的线程去调，让 COM 插进一层跨单元代理。
/// </summary>
public sealed class AudioDeviceWatcher : IDisposable
{
    private readonly ConcurrentQueue<AudioDeviceChange> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Thread _thread;
    private int _disposed;

    public AudioDeviceWatcher()
    {
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "AudioDeviceWatcher" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>每条变化一次，在工作线程上触发（不是 UI 线程，要更新界面自己 Dispatcher 过去）。</summary>
    public event Action<AudioDeviceChange>? Changed;

    /// <summary>
    /// 默认播放设备（eConsole / eMultimedia）变了 —— 这是"需要重建采集"的最主要信号。
    /// 参数是新的默认设备 ID，可能为 null（系统上一个可用播放设备都没有）。
    /// </summary>
    public event Action<string?>? DefaultRenderDeviceChanged;

    /// <summary>注册失败时的异常（音频服务没跑等）。抛出后本 watcher 不再产生事件。</summary>
    public event Action<Exception>? Faulted;

    /// <summary>注册是否已经成功。构造函数返回时可能还没就绪，等 <see cref="WaitUntilReady"/>。</summary>
    public bool IsRunning { get; private set; }

    /// <summary>等注册完成。返回 false = 超时或注册失败。</summary>
    public bool WaitUntilReady(int millisecondsTimeout = 3000) =>
        _ready.Wait(millisecondsTimeout) && IsRunning;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Set();
        _signal.Set();
        _thread.Join(2000);
        _signal.Dispose();
        _stop.Dispose();
        _ready.Dispose();
    }

    private void ThreadMain()
    {
        IMMDeviceEnumerator? enumerator = null;
        NotificationClient? client = null;
        try
        {
            enumerator = ComUtil.CreateDeviceEnumerator();
            client = new NotificationClient(_queue, _signal);
            ComUtil.ThrowIfFailed(enumerator.RegisterEndpointNotificationCallback(client),
                                  "RegisterEndpointNotificationCallback");
            IsRunning = true;
            _ready.Set();

            var handles = new WaitHandle[] { _signal, _stop.WaitHandle };
            while (!_stop.IsSet)
            {
                WaitHandle.WaitAny(handles);
                Drain();
            }
            Drain();   // 停止前把队列里剩下的发完
        }
        catch (Exception ex)
        {
            IsRunning = false;
            _ready.Set();
            try { Faulted?.Invoke(ex); } catch { }
        }
        finally
        {
            IsRunning = false;
            if (enumerator is not null && client is not null)
            {
                // 注销必须在回调之外做（在回调里做会死锁）—— 这里是工作线程，安全。
                try { enumerator.UnregisterEndpointNotificationCallback(client); } catch { }
            }
            ComUtil.Release(ref enumerator);
        }
    }

    private void Drain()
    {
        while (_queue.TryDequeue(out AudioDeviceChange change))
        {
            try { Changed?.Invoke(change); } catch { /* 订阅方的异常不能杀掉 watcher */ }

            if (change.Kind == AudioDeviceChangeKind.DefaultChanged &&
                change.Flow == AudioDataFlow.Render &&
                change.Role is AudioDeviceRole.Console or AudioDeviceRole.Multimedia)
            {
                try { DefaultRenderDeviceChanged?.Invoke(change.DeviceId); } catch { }
            }
        }
    }

    /// <summary>
    /// 真正的 COM 回调对象。**只入队 + 置事件**，一行多余的都没有 —— 这就是那三条铁律的直接翻译。
    /// 方法顺序 = vtable 顺序，见 <see cref="IMMNotificationClient"/> 上的注释。
    /// </summary>
    private sealed class NotificationClient : IMMNotificationClient
    {
        private readonly ConcurrentQueue<AudioDeviceChange> _queue;
        private readonly AutoResetEvent _signal;

        public NotificationClient(ConcurrentQueue<AudioDeviceChange> queue, AutoResetEvent signal)
        {
            _queue = queue;
            _signal = signal;
        }

        private void Post(in AudioDeviceChange c)
        {
            _queue.Enqueue(c);
            _signal.Set();
        }

        public int OnDeviceStateChanged(string id, uint state)
        {
            Post(new AudioDeviceChange(AudioDeviceChangeKind.StateChanged, id,
                                       AudioDataFlow.All, AudioDeviceRole.Console, (AudioDeviceState)state));
            return HResult.S_OK;
        }

        public int OnDeviceAdded(string id)
        {
            Post(new AudioDeviceChange(AudioDeviceChangeKind.DeviceAdded, id,
                                       AudioDataFlow.All, AudioDeviceRole.Console, 0));
            return HResult.S_OK;
        }

        public int OnDeviceRemoved(string id)
        {
            Post(new AudioDeviceChange(AudioDeviceChangeKind.DeviceRemoved, id,
                                       AudioDataFlow.All, AudioDeviceRole.Console, 0));
            return HResult.S_OK;
        }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? id)
        {
            Post(new AudioDeviceChange(AudioDeviceChangeKind.DefaultChanged, id,
                                       (AudioDataFlow)flow, (AudioDeviceRole)role, 0));
            return HResult.S_OK;
        }

        // 属性变化（音量、格式……）太吵，且跟"要不要重建采集"无关，直接吞掉。
        public int OnPropertyValueChanged(string id, PROPERTYKEY key) => HResult.S_OK;
    }
}

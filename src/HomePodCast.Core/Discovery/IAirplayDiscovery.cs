namespace HomePodCast.Core.Discovery;

/// <summary>设备上线/更新/下线事件的参数。</summary>
public sealed class AirplayDeviceEventArgs(AirplayDevice device) : EventArgs
{
    public AirplayDevice Device { get; } = device;
}

/// <summary>
/// AirPlay 设备发现。抽出接口是为了让 UI 层能塞一个假实现做界面调试，
/// 不用真的开组播 socket（Windows 首次绑 5353 会弹防火墙）。
/// </summary>
public interface IAirplayDiscovery : IAsyncDisposable
{
    /// <summary>当前已发现且信息完整（SRV + A 都拿到了）的设备。</summary>
    IReadOnlyList<AirplayDevice> Devices { get; }

    bool IsRunning { get; }

    /// <summary>新设备上线。<b>在后台线程上触发</b>，UI 层要自己 marshal 回 UI 线程。</summary>
    event EventHandler<AirplayDeviceEventArgs>? DeviceFound;

    /// <summary>已知设备的信息变了（改名、换 IP、TXT 变化）。同样在后台线程上触发。</summary>
    event EventHandler<AirplayDeviceEventArgs>? DeviceUpdated;

    /// <summary>设备下线（收到 goodbye，或记录 TTL 到期）。同样在后台线程上触发。</summary>
    event EventHandler<AirplayDeviceEventArgs>? DeviceLost;

    /// <summary>开始持续浏览。已经在跑就先停干净再重来。</summary>
    void Start();

    /// <summary>停止浏览。</summary>
    Task StopAsync();

    /// <summary>一次性查询：查、等 <paramref name="timeout"/>、返回这段时间内攒到的设备。</summary>
    Task<IReadOnlyList<AirplayDevice>> BrowseOnceAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}

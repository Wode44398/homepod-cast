using HomePodCast.App.Contracts;
using HomePodCast.Core.Discovery;

namespace HomePodCast.App.Services;

/// <summary>
/// 把 Core 的 <see cref="MdnsBrowser"/> 接到 UI 契约 <see cref="IDeviceDiscovery"/> 上。
///
/// <para>本类**只做适配**：多网卡 socket、DNS 名字压缩、TTL 过期、goodbye、
/// _raop 与 _airplay 两条 TXT 的合并，全部在 Core 里已经做完了，这里再实现一遍
/// 只会多一份会漂移的逻辑。</para>
///
/// <para><b>线程</b>：<see cref="Changed"/> 按契约可在任意线程触发 —— 实际上它就是从
/// <see cref="MdnsBrowser"/> 的收包线程上直接抛出来的。这里刻意不碰 Dispatcher：
/// 外壳层没保证 <c>Application.Current</c> 一定还在（托盘退出时 Dispatcher 先关，
/// 而 mDNS 收包线程还会再跑几十毫秒，那时 <c>Dispatcher.BeginInvoke</c> 会抛
/// <see cref="TaskCanceledException"/>，且发生在后台线程上 —— 直接进程崩溃）。</para>
/// </summary>
public sealed class MdnsDeviceDiscovery : IDeviceDiscovery, IAsyncDisposable, IDisposable
{
    /// <summary>
    /// 主动查询期的默认长度。
    ///
    /// 取 5 秒是为了盖住 <see cref="MdnsBrowser"/> 的首轮节奏（0 / 0.25 / 0.5 s 三连发 +
    /// 之后 1 s、2 s 的重发）。再往后浏览器就退避到 4 s、8 s 的稳态监听，
    /// 这时旋转指示还在转只会让用户以为「还没扫完」，反复点重新扫描。
    /// </summary>
    public static readonly TimeSpan DefaultActiveScanWindow = TimeSpan.FromSeconds(5);

    private readonly IAirplayDiscovery _browser;
    private readonly bool _ownsBrowser;
    private readonly TimeSpan _activeScanWindow;
    private readonly Action<string>? _log;
    private readonly object _gate = new();

    /// <summary>
    /// 当前快照。**整体替换**，绝不就地改：契约要求 <see cref="Devices"/> 是不可变快照，
    /// 而 UI 会在别的线程上遍历它 —— 就地 Add/Remove 会让正在遍历的 UI 线程收到
    /// <see cref="InvalidOperationException"/>（"集合已修改"），而且是偶发的。
    /// </summary>
    private volatile IReadOnlyList<DiscoveredDevice> _devices = Array.Empty<DiscoveredDevice>();

    private bool _subscribed;
    private bool _disposed;

    /// <summary>
    /// 本轮「Start…Stop」的生命周期令牌。<see cref="StopAsync"/> 取消它，
    /// 在跑的主动查询期才会立刻结束 —— 否则旋转指示会在停止之后继续转满 5 秒。
    /// 不能改成直接把 <see cref="_scanDepth"/> 清零：在跑的窗口稍后还会 Decrement 一次，
    /// 计数就变成负数，下一次扫描 Increment 回 0，指示器**再也不会亮**（且不报任何错）。
    /// </summary>
    private CancellationTokenSource _lifetime = new();

    /// <summary>正在进行的主动查询期个数。允许重叠（用户连点「重新扫描」），归零才收指示器。</summary>
    private int _scanDepth;

    /// <param name="browserOptions">
    /// 透传给 <see cref="MdnsBrowser"/>。诊断日志请从 <c>MdnsBrowserOptions.Log</c> 进，
    /// 「某块网卡绑不上」这类软失败只会从那里出来，不会抛异常。
    /// </param>
    /// <param name="activeScanWindow">主动查询期长度，默认 <see cref="DefaultActiveScanWindow"/>。</param>
    public MdnsDeviceDiscovery(MdnsBrowserOptions? browserOptions = null, TimeSpan? activeScanWindow = null)
        : this(new MdnsBrowser(browserOptions), ownsBrowser: true, activeScanWindow, browserOptions?.Log)
    {
    }

    /// <summary>
    /// 注入一个自定义浏览器（单测用假实现，界面调试用 <c>DesignTime</c> 的假数据）。
    /// <paramref name="ownsBrowser"/> 为 true 时本对象 Dispose 会连带释放它。
    /// </summary>
    public MdnsDeviceDiscovery(
        IAirplayDiscovery browser,
        bool ownsBrowser = true,
        TimeSpan? activeScanWindow = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(browser);
        _browser = browser;
        _ownsBrowser = ownsBrowser;
        _activeScanWindow = activeScanWindow ?? DefaultActiveScanWindow;
        _log = log;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<DiscoveredDevice> Devices => _devices;

    public bool IsScanning => Volatile.Read(ref _scanDepth) > 0;

    /// <summary>
    /// 开始持续发现。
    ///
    /// <para>返回的 Task 在**主动查询期结束时**才完成（默认 5 秒），
    /// 因为这段时间正是「正在扫描」。调用方不要拿它 gate 界面初始化 ——
    /// 设备是通过 <see cref="Changed"/> 增量出现的，不是等这个 Task。</para>
    ///
    /// <para>绑 socket 失败（所有网卡都绑不上 UDP 5353）会让返回的 Task 立刻带
    /// <see cref="InvalidOperationException"/> 失败，而不是静悄悄地扫不到设备。</para>
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 已经在跑就别重建 socket：MdnsBrowser.Start() 内部会先 Stop 再 Start，
        // 那会清空缓存、把整张设备列表闪一次，用户看到的是列表突然空掉又长回来。
        if (_browser.IsRunning)
        {
            await RescanAsync(ct).ConfigureAwait(false);
            return;
        }

        Subscribe();
        using CancellationTokenSource linked = LinkToLifetime(ct);

        try
        {
            // Start() 是同步阻塞的：枚举网卡 + 逐块绑 socket，首次还可能弹 Windows 防火墙对话框。
            // 直接在调用线程上跑就等于卡住 UI 线程，必须扔到线程池。
            await Task.Run(_browser.Start, linked.Token).ConfigureAwait(false);
        }
        catch
        {
            // 绑不上 socket 却留着订阅，下次 Start 会重复挂一遍事件 —— 每个变更广播两次。
            Unsubscribe();
            throw;
        }

        // Start() 内部会 Clear 缓存并抛一轮 Removed 事件，但那是在订阅之后、这行之前发生的，
        // 快照可能还停在上一次的内容，这里补一次同步。
        Republish();

        await RunScanWindowAsync(Task.Delay(_activeScanWindow, linked.Token)).ConfigureAwait(false);
    }

    /// <summary>
    /// 用户点「重新扫描」。
    ///
    /// <para>走 <see cref="IAirplayDiscovery.BrowseOnceAsync"/>：它对**已经在跑**的浏览器
    /// 只是立刻补发一轮查询（0 / 250 / 500 ms 三连发），不重建 socket、不清缓存。
    /// 这正是这里要的语义 —— 用户点按钮是因为设备没出现，让他再等浏览器那条
    /// 1→2→4→8 秒的退避是不可接受的。</para>
    /// </summary>
    public async Task RescanAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 没 Start 过就点重新扫描（比如启动时绑 socket 失败、用户重试）：当成一次 Start。
        // 直接调 BrowseOnceAsync 会 Start 完再 Stop，扫完 socket 就没了，之后一台新设备也发现不了。
        if (!_browser.IsRunning)
        {
            await StartAsync(ct).ConfigureAwait(false);
            return;
        }

        using CancellationTokenSource linked = LinkToLifetime(ct);
        await RunScanWindowAsync(_browser.BrowseOnceAsync(_activeScanWindow, linked.Token)).ConfigureAwait(false);
    }

    /// <summary>
    /// 停止发现并释放 socket。没 Start 过也能安全调用（<see cref="MdnsBrowser.StopAsync"/> 直接返回）。
    /// </summary>
    public async Task StopAsync()
    {
        CancellationTokenSource lifetime;
        lock (_gate) lifetime = _lifetime;
        try
        {
            // 在跑的主动查询期会因此立刻结束，它自己的 finally 负责把计数收回去。
            // 正在 await StartAsync/RescanAsync 的调用方会收到 OperationCanceledException —— 这是预期的。
            await lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Dispose 之后又被停一次（退出路径上顺序常常不确定）。已经停干净了，什么都不用做。
        }

        Unsubscribe();
        try
        {
            await _browser.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 停不干净也不能把退出流程炸掉，但必须留痕：socket 没释放的表现是
            // 下次启动绑 5353 失败 → 一台设备都扫不到，而那时已经看不出是这里的锅。
            _log?.Invoke(Msg.T($"停止 mDNS 浏览失败：{ex.Message}", $"Stopping mDNS browsing failed: {ex.Message}"));
        }

        // 停了就不再有设备的实时信息，列表要清空；留着旧列表用户会点进一台早就拔电的音箱。
        _devices = Array.Empty<DiscoveredDevice>();
        RaiseChanged();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        if (_ownsBrowser) await _browser.DisposeAsync().ConfigureAwait(false);
        lock (_gate) _lifetime.Dispose();
    }

    /// <summary>同步释放，给 <c>Application.Exit</c> 那种没法 await 的地方用。</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    // ------------------------------------------------------------------ 映射

    /// <summary>
    /// Core 设备模型 → UI 契约模型。
    ///
    /// <para>三个判据全部来自 TXT 位图，**不看机型串**：本局域网那台乐播投屏就自报
    /// <c>am=AppleTV3,2</c>，按机型推断能力会把它当成 AirPlay 2 设备，
    /// 然后在配对阶段莫名其妙地失败（TXT 里它的 ft 高位全是 0，实际只有 AirPlay 1）。</para>
    /// </summary>
    public static DiscoveredDevice ToDiscoveredDevice(AirplayDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);

        return new DiscoveredDevice(
            Id: StableId(device),
            Name: device.DisplayName,
            Model: string.IsNullOrEmpty(device.Txt.Model) ? null : device.Txt.Model,
            Address: device.Address,
            // _raop._tcp 的端口 —— AirPlay 2 的音频 RTSP 就在这上面（真机 7000）。
            // 不要拿 _airplay._tcp 的端口：两者在部分 Apple TV 上不同，
            // 连错端口的表现是 TCP 连得上、RTSP 请求却一直 404/455。
            Port: device.Port,
            Generation: device.Txt.SupportsAirPlay2 ? AirPlayGeneration.AirPlay2 : AirPlayGeneration.AirPlay1,
            RequiresPassword: device.Txt.RequiresPassword,
            HomeMembersOnly: device.Txt.HomeMembersOnly,
            Firmware: FormatFirmware(device.Txt.SourceVersion));
    }

    /// <summary>
    /// 稳定唯一键。
    ///
    /// <para>契约说「用 mDNS 服务实例名，不是设备名」，但 <c>_raop</c> 的实例名本身长这样：
    /// <c>020000AABB01@卧室._raop._tcp.local</c> —— **房间名就嵌在实例名里**。
    /// 用户在「家庭」App 里把「卧室」改成「主卧」，整条实例名跟着变，
    /// 直接拿实例名当 Id 的表现是：改名后 UI 里多出一台设备、当前会话的 DeviceId 对不上、
    /// 记住的「上次连接的设备」失效 —— 而且不报任何错。</para>
    ///
    /// <para>所以取实例名里 <c>@</c> 之前那段 MAC（= <c>GET /info</c> 的 <c>deviceID</c>，
    /// 见 probe-realdevice.md §6：<c>02:00:00:AA:BB:01</c>，注意它和真实网卡 <c>macAddress</c>
    /// 不是一个值），它跨改名、跨换 IP 都不变。第三方接收端不带这个前缀时才退回完整实例名。</para>
    /// </summary>
    public static string StableId(AirplayDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.MacAddress is { Length: > 0 } mac ? $"raop:{mac}" : device.Id;
    }

    /// <summary>
    /// TXT 的 <c>vs</c>（如 <c>960.13.1</c>）→ UI 展示用的固件串（<c>AirTunes/960.13.1</c>）。
    /// 少数接收端把 <c>AirTunes/</c> 前缀自己带上了，别拼成 <c>AirTunes/AirTunes/…</c>。
    /// </summary>
    private static string? FormatFirmware(string sourceVersion)
    {
        if (string.IsNullOrWhiteSpace(sourceVersion)) return null;
        string v = sourceVersion.Trim();
        return v.StartsWith("AirTunes/", StringComparison.OrdinalIgnoreCase) ? v : $"AirTunes/{v}";
    }

    // ------------------------------------------------------------------ 内部

    /// <summary>
    /// 把调用方的 <paramref name="ct"/> 和本对象的生命周期令牌绑在一起。
    /// 上一轮已经被 <see cref="StopAsync"/> 取消过的令牌要换新的，
    /// 否则 Stop → Start 之后每一次扫描都会立刻"被取消"，表现是列表永远空着。
    /// </summary>
    private CancellationTokenSource LinkToLifetime(CancellationToken ct)
    {
        CancellationTokenSource lifetime;
        lock (_gate)
        {
            if (_lifetime.IsCancellationRequested)
            {
                _lifetime.Dispose();
                _lifetime = new CancellationTokenSource();
            }
            lifetime = _lifetime;
        }
        return CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
    }

    private void Subscribe()
    {
        lock (_gate)
        {
            if (_subscribed) return;
            _browser.DeviceFound += OnBrowserChanged;
            _browser.DeviceUpdated += OnBrowserChanged;
            _browser.DeviceLost += OnBrowserChanged;
            _subscribed = true;
        }
    }

    private void Unsubscribe()
    {
        lock (_gate)
        {
            if (!_subscribed) return;
            _browser.DeviceFound -= OnBrowserChanged;
            _browser.DeviceUpdated -= OnBrowserChanged;
            _browser.DeviceLost -= OnBrowserChanged;
            _subscribed = false;
        }
    }

    /// <summary>
    /// 三个事件都只用来「有变化」这一个信号，真正的列表从 <see cref="IAirplayDiscovery.Devices"/> 整体重建。
    /// 增量维护一份自己的字典没有意义：Core 那边一次 <c>Apply</c> 可能同时产生 Added/Updated/Removed，
    /// 增量合并的顺序一错就是列表里留一台幽灵设备，而且只在特定丢包序列下复现。
    /// </summary>
    private void OnBrowserChanged(object? sender, AirplayDeviceEventArgs e) => Republish();

    /// <summary>
    /// 重建快照并广播。**在 Core 的收包线程上跑**，所以这里只做 O(n) 的纯映射
    /// （n 是局域网里的接收端数量，几十封顶），不做 I/O、不加锁等待、不碰 Dispatcher。
    /// </summary>
    private void Republish()
    {
        lock (_gate)
        {
            // 已经 Stop 过就别再改快照：收包线程可能比 Unsubscribe 慢一拍，
            // 那一两个迟到的事件会让「已停止」的列表死而复生。
            if (!_subscribed) return;

            IReadOnlyList<AirplayDevice> source = _browser.Devices;
            var mapped = new DiscoveredDevice[source.Count];
            for (int i = 0; i < source.Count; i++) mapped[i] = ToDiscoveredDevice(source[i]);

            // 「读 Core 列表」和「写快照」必须在同一把锁里：两条收包线程交错时，
            // 后读到的旧列表会覆盖先读到的新列表，表现是设备偶尔"闪一下就没了"。
            _devices = mapped;
        }

        // 事件在锁外抛：订阅方（视图模型）会同步回读 Devices，在锁内抛就是自找重入。
        RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// 把一段「主动查询」包起来：期间 <see cref="IsScanning"/> 为 true，两头各广播一次
    /// <see cref="Changed"/>（旋转指示由它驱动）。允许重叠调用，归零时才停。
    /// </summary>
    private async Task RunScanWindowAsync(Task window)
    {
        if (Interlocked.Increment(ref _scanDepth) == 1) RaiseChanged();
        try
        {
            await window.ConfigureAwait(false);
        }
        finally
        {
            // 注意用 finally 而不是只在成功路径上收：取消/异常时不收的表现是
            // 旋转指示永远转下去，用户以为还在扫，其实早就停了。
            if (Interlocked.Decrement(ref _scanDepth) == 0) RaiseChanged();
        }
    }
}

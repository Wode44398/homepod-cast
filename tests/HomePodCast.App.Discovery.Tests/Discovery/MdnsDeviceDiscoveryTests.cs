using System.Diagnostics;
using System.Net;
using HomePodCast.App.Contracts;
using HomePodCast.App.Services;
using HomePodCast.Core.Discovery;

namespace HomePodCast.App.Tests.Discovery;

/// <summary>
/// <see cref="MdnsDeviceDiscovery"/> 的生命周期与线程约定。
///
/// 用假浏览器驱动，不开任何 socket：真开 UDP 5353 的单测在 CI 上会被防火墙挡住，
/// 而且和本机上真实存在的 HomePod 抢应答，结果随环境漂移。
/// </summary>
public class MdnsDeviceDiscoveryTests
{
    /// <summary>单测里的主动查询期缩到 60ms，别让每个用例真等 5 秒。</summary>
    private static readonly TimeSpan ShortWindow = TimeSpan.FromMilliseconds(60);

    private static AirplayDevice Device(string room, string mac = "020000AABB01") =>
        AirplayDevice.Create(
            instanceName: $"{mac}@{room}",
            hostName: "woshi.local",
            address: IPAddress.Parse("192.168.1.120"),
            port: 7000,
            txt: AirplayTxt.Parse(new Dictionary<string, string>
            {
                ["ft"] = "0x4A7FCA00,0x3C354BD0",
                ["am"] = "AudioAccessory6,1",
                ["vs"] = "960.13.1",
            }),
            id: $"{mac}@{room}._raop._tcp.local");

    [Fact]
    public async Task Start后设备被映射进快照()
    {
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: ShortWindow);

        await discovery.StartAsync();
        Assert.Equal(1, browser.StartCount);

        browser.Publish(Device("卧室"));

        DiscoveredDevice only = Assert.Single(discovery.Devices);
        Assert.Equal("卧室", only.Name);
        Assert.Equal("raop:02:00:00:AA:BB:01", only.Id);
    }

    [Fact]
    public async Task 每次变更都换一份新列表_旧快照不被就地改()
    {
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: ShortWindow);
        await discovery.StartAsync();

        browser.Publish(Device("卧室"));
        IReadOnlyList<DiscoveredDevice> snapshot = discovery.Devices;

        browser.Publish(Device("卧室"), Device("客厅", "AABBCCDDEEFF"));

        // UI 线程可能正拿着 snapshot 在遍历：就地 Add 会让它抛"集合已修改"，而且是偶发的。
        Assert.Single(snapshot);
        Assert.Equal(2, discovery.Devices.Count);
        Assert.NotSame(snapshot, discovery.Devices);
    }

    [Fact]
    public async Task 设备上线下线都会广播Changed()
    {
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: ShortWindow);

        int changed = 0;
        discovery.Changed += (_, _) => Interlocked.Increment(ref changed);

        await discovery.StartAsync();
        int afterStart = Volatile.Read(ref changed);
        Assert.True(afterStart >= 2, $"Start 前后各要广播一次扫描状态，实际 {afterStart} 次");

        browser.Publish(Device("卧室"));
        browser.Publish();                       // goodbye：设备全下线
        Assert.Empty(discovery.Devices);
        Assert.True(Volatile.Read(ref changed) >= afterStart + 2);
    }

    [Fact]
    public async Task 主动查询期内IsScanning为true_之后回false()
    {
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: TimeSpan.FromMilliseconds(300));

        bool scanningSeenDuringWindow = false;
        discovery.Changed += (s, _) => scanningSeenDuringWindow |= ((MdnsDeviceDiscovery)s!).IsScanning;

        await discovery.StartAsync();

        // 不在 StartAsync 返回后才去读 IsScanning：绑 socket 那步是 Task.Run 出去的，
        // 主动查询期是它完成之后才开的，从外面掐时间点必然是竞态。看事件里的取值才准。
        Assert.True(scanningSeenDuringWindow);   // 稳态监听之前，旋转指示要转
        Assert.False(discovery.IsScanning);      // 进入稳态监听就得停，否则用户以为还没扫完
    }

    [Fact]
    public async Task 重复Start不重建socket_当成一次重扫()
    {
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: ShortWindow);

        await discovery.StartAsync();
        await discovery.StartAsync();

        // 再 Start 一次会走 MdnsBrowser 的 Stop→Start，清空缓存 → 列表闪一下空掉再长回来。
        Assert.Equal(1, browser.StartCount);
        Assert.Equal(1, browser.BrowseOnceCount);
    }

    [Fact]
    public async Task Rescan立刻补发查询而不是等退避()
    {
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: ShortWindow);
        await discovery.StartAsync();

        var sw = Stopwatch.StartNew();
        Task rescan = discovery.RescanAsync();
        sw.Stop();

        // 查询必须在调用的那一刻就发出去，而不是等 QueryLoop 那条 1→2→4→8 秒的退避。
        Assert.Equal(1, browser.BrowseOnceCount);
        Assert.True(sw.ElapsedMilliseconds < 50, $"补发查询晚了 {sw.ElapsedMilliseconds}ms");
        Assert.True(discovery.IsScanning);

        await rescan;
        Assert.False(discovery.IsScanning);
        Assert.Equal(1, browser.StartCount);     // 不重建 socket
    }

    [Fact]
    public async Task 没Start过就Rescan_会先把浏览器开起来()
    {
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: ShortWindow);

        await discovery.RescanAsync();

        // 直接调 BrowseOnceAsync 的话，Core 会 Start 完再 Stop，扫完 socket 就没了，
        // 之后新插电的音箱一台也发现不了 —— 而且完全不报错。
        Assert.Equal(1, browser.StartCount);
        Assert.True(browser.IsRunning);
    }

    [Fact]
    public async Task 没Start过也能安全Stop()
    {
        var browser = new FakeBrowser();
        var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: ShortWindow);

        await discovery.StopAsync();             // 不能抛
        await discovery.StopAsync();             // 幂等

        Assert.Empty(discovery.Devices);
        Assert.False(discovery.IsScanning);
        await discovery.DisposeAsync();
    }

    [Fact]
    public async Task Stop会释放socket并清空列表()
    {
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: ShortWindow);
        await discovery.StartAsync();
        browser.Publish(Device("卧室"));

        await discovery.StopAsync();

        Assert.False(browser.IsRunning);         // socket 真的放掉了
        Assert.Empty(discovery.Devices);         // 留着旧列表用户会点进一台早就拔电的音箱
        Assert.False(discovery.IsScanning);
    }

    [Fact]
    public async Task Stop之后浏览器再抛事件也不会改快照()
    {
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: ShortWindow);
        await discovery.StartAsync();
        await discovery.StopAsync();

        // 收包线程可能比 Stop 慢一拍，还会再抛一两个事件。没退订的话列表会"死而复生"。
        browser.Publish(Device("卧室"));

        Assert.Empty(discovery.Devices);
    }

    [Fact]
    public async Task Stop会立刻掐断在跑的主动查询期()
    {
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: TimeSpan.FromSeconds(30));

        Task start = discovery.StartAsync();
        var sw = Stopwatch.StartNew();
        while (!discovery.IsScanning && sw.ElapsedMilliseconds < 2000) await Task.Delay(5);
        Assert.True(discovery.IsScanning);

        await discovery.StopAsync();

        // 不掐断的表现：用户点了停止，旋转指示还要转满一整个窗口。
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.False(discovery.IsScanning);
    }

    [Fact]
    public async Task Stop之后再Start_旋转指示还能亮起来()
    {
        // 回归：Stop 时若直接把扫描计数清零，在跑的窗口稍后还会减一次 → 计数变负，
        // 下一轮扫描只加回 0，IsScanning 永远 false，而且不报任何错。
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: TimeSpan.FromMilliseconds(80));

        await discovery.StartAsync();
        await discovery.StopAsync();

        bool scanningSeen = false;
        discovery.Changed += (s, _) => scanningSeen |= ((MdnsDeviceDiscovery)s!).IsScanning;

        await discovery.StartAsync();

        Assert.True(scanningSeen);
        Assert.Equal(2, browser.StartCount);
        Assert.True(browser.IsRunning);
    }

    [Fact]
    public async Task Dispose后再调会抛ObjectDisposed()
    {
        var browser = new FakeBrowser();
        var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: ShortWindow);
        await discovery.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => discovery.StartAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => discovery.RescanAsync());
        Assert.True(browser.Disposed);
    }

    [Fact]
    public async Task Changed可以在后台线程上触发()
    {
        var browser = new FakeBrowser();
        await using var discovery = new MdnsDeviceDiscovery(browser, activeScanWindow: ShortWindow);
        await discovery.StartAsync();

        int? raisedOn = null;
        discovery.Changed += (_, _) => raisedOn = Environment.CurrentManagedThreadId;

        // 契约允许任意线程；实现方不得偷偷 marshal 回 UI 线程
        // （那要求 Application.Current 还活着，托盘退出时并不成立，且异常会落在后台线程上）。
        // 用一条自建线程而不是线程池：线程池可能把回调排回当前这条线程，比较线程 id 就成了假阳性。
        var worker = new Thread(() => browser.Publish(Device("卧室"))) { IsBackground = true };
        worker.Start();
        worker.Join();

        Assert.NotNull(raisedOn);
        Assert.NotEqual(Environment.CurrentManagedThreadId, raisedOn);
    }

    /// <summary>假浏览器：只记调用次数、按要求抛事件，不开 socket。</summary>
    private sealed class FakeBrowser : IAirplayDiscovery
    {
        private IReadOnlyList<AirplayDevice> _devices = Array.Empty<AirplayDevice>();

        public int StartCount { get; private set; }

        public int BrowseOnceCount { get; private set; }

        public bool Disposed { get; private set; }

        public IReadOnlyList<AirplayDevice> Devices => _devices;

        public bool IsRunning { get; private set; }

        public event EventHandler<AirplayDeviceEventArgs>? DeviceFound;

        public event EventHandler<AirplayDeviceEventArgs>? DeviceUpdated;

        public event EventHandler<AirplayDeviceEventArgs>? DeviceLost;

        public void Start()
        {
            StartCount++;
            IsRunning = true;
            _devices = Array.Empty<AirplayDevice>();
        }

        public Task StopAsync()
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AirplayDevice>> BrowseOnceAsync(
            TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            BrowseOnceCount++;
            return Delayed();

            async Task<IReadOnlyList<AirplayDevice>> Delayed()
            {
                await Task.Delay(timeout, cancellationToken).ConfigureAwait(false);
                return _devices;
            }
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            IsRunning = false;
            return ValueTask.CompletedTask;
        }

        /// <summary>把当前设备集整体换掉，并按新增/消失抛事件（模拟 Core 的一次 Apply）。</summary>
        public void Publish(params AirplayDevice[] devices)
        {
            IReadOnlyList<AirplayDevice> old = _devices;
            _devices = devices;

            foreach (AirplayDevice d in devices)
            {
                if (old.Any(o => o.Id == d.Id)) DeviceUpdated?.Invoke(this, new AirplayDeviceEventArgs(d));
                else DeviceFound?.Invoke(this, new AirplayDeviceEventArgs(d));
            }
            foreach (AirplayDevice d in old.Where(o => devices.All(n => n.Id != o.Id)))
                DeviceLost?.Invoke(this, new AirplayDeviceEventArgs(d));
        }
    }
}

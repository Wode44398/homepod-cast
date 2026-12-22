using System.Net;
using HomePodCast.App.Contracts;

namespace HomePodCast.App.DesignTime;

/// <summary>
/// 假的设备发现。让界面在协议栈还没接上时也能独立跑起来看效果。
///
/// 三台设备刻意覆盖了 ui-spec 2.1 的三种徽章分支：
/// 正常 AirPlay2、需密码、仅限家庭（整行置灰）。第四台延迟 3 秒才出现，
/// 用来验证列表增量刷新和「发现 N 台设备」计数是不是真的跟着动。
/// </summary>
public sealed class DesignTimeDeviceDiscovery : IDeviceDiscovery, IDisposable
{
    private readonly List<DiscoveredDevice> _devices = [];
    private System.Threading.Timer? _timer;
    private bool _scanning;

    public IReadOnlyList<DiscoveredDevice> Devices => _devices;
    public bool IsScanning => _scanning;
    public event EventHandler? Changed;

    private static string T(string zh, string en) => Localization.Loc.CurrentCulture == "en-US" ? en : zh;

    private static DiscoveredDevice Bedroom => new(
        Id: "bedroom._raop._tcp.local",
        Name: T("卧室", "Bedroom"),
        Model: "AudioAccessory6,1",
        Address: IPAddress.Parse("192.168.1.120"),
        Port: 7000,
        Generation: AirPlayGeneration.AirPlay2,
        RequiresPassword: false,
        HomeMembersOnly: false,
        Firmware: "AirTunes/960.13.1");

    private static DiscoveredDevice Study => new(
        Id: "study._raop._tcp.local",
        Name: T("书房 mini", "Study mini"),
        Model: "AudioAccessory5,1",
        Address: IPAddress.Parse("192.168.1.117"),
        Port: 7000,
        Generation: AirPlayGeneration.AirPlay2,
        RequiresPassword: true,
        HomeMembersOnly: false,
        Firmware: "AirTunes/960.13.1");

    private static DiscoveredDevice Living => new(
        Id: "living._raop._tcp.local",
        Name: T("客厅 Apple TV", "Living Room"),
        Model: "AppleTV14,1",
        Address: IPAddress.Parse("192.168.1.60"),
        Port: 7000,
        Generation: AirPlayGeneration.AirPlay2,
        RequiresPassword: false,
        HomeMembersOnly: true,
        Firmware: "AirTunes/770.8.1");

    private static DiscoveredDevice Legacy => new(
        Id: "legacy._raop._tcp.local",
        Name: T("旧音箱", "Old Speaker"),
        Model: null,
        Address: IPAddress.Parse("192.168.1.88"),
        Port: 5000,
        Generation: AirPlayGeneration.AirPlay1,
        RequiresPassword: false,
        HomeMembersOnly: false,
        Firmware: "AirTunes/105.1");

    public Task StartAsync(CancellationToken ct = default) => RescanAsync(ct);

    public Task RescanAsync(CancellationToken ct = default)
    {
        _devices.Clear();
        _scanning = true;
        Changed?.Invoke(this, EventArgs.Empty);

        _devices.Add(Bedroom);
        _devices.Add(Study);
        Changed?.Invoke(this, EventArgs.Empty);

        _timer?.Dispose();
        _timer = new System.Threading.Timer(_ =>
        {
            _devices.Add(Living);
            _devices.Add(Legacy);
            _scanning = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }, null, 3000, System.Threading.Timeout.Infinite);

        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        _scanning = false;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();
}

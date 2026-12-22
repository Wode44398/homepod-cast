using System.Net;

namespace HomePodCast.Core.Discovery;

/// <summary>一次缓存变更的结果。三个列表互不相交。</summary>
public sealed record MdnsCacheChanges(
    IReadOnlyList<AirplayDevice> Added,
    IReadOnlyList<AirplayDevice> Updated,
    IReadOnlyList<AirplayDevice> Removed)
{
    public static readonly MdnsCacheChanges None =
        new(Array.Empty<AirplayDevice>(), Array.Empty<AirplayDevice>(), Array.Empty<AirplayDevice>());

    public bool IsEmpty => Added.Count == 0 && Updated.Count == 0 && Removed.Count == 0;
}

/// <summary>
/// mDNS 记录缓存 + 设备装配。**纯逻辑，不碰 socket**，时间从外面传进来，所以可以单测。
///
/// 一台 HomePod 的信息分散在四类记录里，缺一不可：
/// <code>
/// PTR  _raop._tcp.local            → 020000AABB01@客厅._raop._tcp.local   （有哪些实例）
/// SRV  020000AABB01@客厅._raop...  → woshi.local:7000                     （主机名 + 端口）
/// TXT  020000AABB01@客厅._raop...  → ft=... sf=... am=...                 （能力）
/// A    woshi.local                 → 192.168.1.120                        （IP）
/// </code>
/// 它们可能分几个包、乱序、甚至跨秒到达，所以必须先攒后装配，不能收到一条就想出一台设备。
///
/// <para>
/// 另一个必须做的合并：<c>acl</c>（仅限家庭成员）**只出现在 <c>_airplay._tcp</c> 那条 TXT 上**，
/// 而我们要连的端口在 <c>_raop._tcp</c> 上。两个服务的实例名不同
/// （<c>&lt;MAC&gt;@房间名</c> vs 单纯的房间名），唯一可靠的关联键是 SRV 指向的**同一个主机名**。
/// </para>
/// </summary>
public sealed class MdnsServiceCache
{
    /// <summary>RAOP（音频）服务类型 —— 我们真正要连的那个。</summary>
    public static readonly DnsName RaopServiceType = DnsName.Parse("_raop._tcp.local");

    /// <summary>AirPlay 服务类型 —— 只为拿 <c>acl</c>/<c>pk</c>/<c>protovers</c> 等补充信息。</summary>
    public static readonly DnsName AirplayServiceType = DnsName.Parse("_airplay._tcp.local");

    /// <summary>TTL 上限，防止对端报一个荒唐大的值把过期时间算溢出。</summary>
    private static readonly TimeSpan MaxTtl = TimeSpan.FromDays(1);

    private sealed class ServiceEntry
    {
        public required DnsName Instance { get; init; }
        public required bool IsRaop { get; init; }
        public DateTimeOffset PtrExpiry { get; set; }
        public DnsName? Target { get; set; }
        public int Port { get; set; }
        public DateTimeOffset SrvExpiry { get; set; }
        public IReadOnlyDictionary<string, string>? Txt { get; set; }
        public DateTimeOffset TxtExpiry { get; set; }

        public bool HasLiveSrv(DateTimeOffset now) => Target is not null && SrvExpiry > now;

        public bool HasLiveTxt(DateTimeOffset now) => Txt is not null && TxtExpiry > now;

        public bool IsDead(DateTimeOffset now) =>
            PtrExpiry <= now && SrvExpiry <= now && TxtExpiry <= now;
    }

    private readonly Dictionary<DnsName, ServiceEntry> _services = new();
    private readonly Dictionary<DnsName, Dictionary<IPAddress, DateTimeOffset>> _hosts = new();
    private Dictionary<string, AirplayDevice> _devices = new(StringComparer.Ordinal);

    /// <summary>当前已装配好的设备（按显示名排序，UI 可直接绑）。</summary>
    public IReadOnlyList<AirplayDevice> Devices =>
        _devices.Values.OrderBy(d => d.DisplayName, StringComparer.CurrentCulture).ToArray();

    /// <summary>吃进一个 mDNS 报文并重新装配设备列表。</summary>
    public MdnsCacheChanges Apply(DnsMessage message, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(message);
        bool touched = false;
        foreach (DnsRecord record in message.Records)
            touched |= ApplyRecord(record, now);

        return touched ? Rebuild(now) : MdnsCacheChanges.None;
    }

    /// <summary>清掉 TTL 到期的记录并重新装配。浏览器每秒调一次。</summary>
    public MdnsCacheChanges Expire(DateTimeOffset now)
    {
        bool touched = false;

        foreach (ServiceEntry entry in _services.Values.ToArray())
        {
            if (entry.Target is not null && entry.SrvExpiry <= now)
            {
                entry.Target = null;
                touched = true;
            }
            if (entry.Txt is not null && entry.TxtExpiry <= now)
            {
                entry.Txt = null;
                touched = true;
            }
            if (entry.IsDead(now))
            {
                _services.Remove(entry.Instance);
                touched = true;
            }
        }

        foreach ((DnsName host, Dictionary<IPAddress, DateTimeOffset> addresses) in _hosts.ToArray())
        {
            foreach ((IPAddress address, DateTimeOffset expiry) in addresses.ToArray())
            {
                if (expiry <= now)
                {
                    addresses.Remove(address);
                    touched = true;
                }
            }
            if (addresses.Count == 0)
            {
                _hosts.Remove(host);
                touched = true;
            }
        }

        return touched ? Rebuild(now) : MdnsCacheChanges.None;
    }

    /// <summary>清空所有缓存（重新扫描时用）。返回把当前所有设备当作「已移除」的变更。</summary>
    public MdnsCacheChanges Clear()
    {
        _services.Clear();
        _hosts.Clear();
        AirplayDevice[] removed = _devices.Values.ToArray();
        _devices = new Dictionary<string, AirplayDevice>(StringComparer.Ordinal);
        return removed.Length == 0
            ? MdnsCacheChanges.None
            : new MdnsCacheChanges(Array.Empty<AirplayDevice>(), Array.Empty<AirplayDevice>(), removed);
    }

    private bool ApplyRecord(DnsRecord record, DateTimeOffset now)
    {
        switch (record)
        {
            case DnsPtrRecord ptr:
            {
                bool isRaop = ptr.Name == RaopServiceType;
                if (!isRaop && ptr.Name != AirplayServiceType) return false;
                if (ptr.IsGoodbye)
                {
                    // PTR goodbye = 整个实例下线（RFC 6762 §10.1）。这里立刻移除而不是按 RFC
                    // 建议的「TTL 改成 1 秒后再删」，是为了让 UI 立即反应；代价是设备重启时
                    // 会先消失再出现，对一个投放选择器来说完全可以接受。
                    return _services.Remove(ptr.Target);
                }
                ServiceEntry entry = GetOrCreate(ptr.Target, isRaop);
                entry.PtrExpiry = Expiry(now, ptr.Ttl);
                return true;
            }

            case DnsSrvRecord srv:
            {
                if (!TryClassify(srv.Name, out bool isRaop)) return false;
                ServiceEntry entry = GetOrCreate(srv.Name, isRaop);
                if (srv.IsGoodbye)
                {
                    entry.Target = null;
                    entry.SrvExpiry = default;
                    return true;
                }
                entry.Target = srv.Target;
                entry.Port = srv.Port;
                entry.SrvExpiry = Expiry(now, srv.Ttl);
                return true;
            }

            case DnsTxtRecord txt:
            {
                if (!TryClassify(txt.Name, out bool isRaop)) return false;
                ServiceEntry entry = GetOrCreate(txt.Name, isRaop);
                if (txt.IsGoodbye)
                {
                    entry.Txt = null;
                    entry.TxtExpiry = default;
                    return true;
                }
                entry.Txt = txt.Pairs;
                entry.TxtExpiry = Expiry(now, txt.Ttl);
                return true;
            }

            case DnsARecord a:
            {
                if (!_hosts.TryGetValue(a.Name, out Dictionary<IPAddress, DateTimeOffset>? addresses))
                {
                    if (a.IsGoodbye) return false;
                    addresses = new Dictionary<IPAddress, DateTimeOffset>();
                    _hosts[a.Name] = addresses;
                }
                if (a.IsGoodbye)
                {
                    bool removed = addresses.Remove(a.Address);
                    if (addresses.Count == 0) _hosts.Remove(a.Name);
                    return removed;
                }
                addresses[a.Address] = Expiry(now, a.Ttl);
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>实例名是否落在我们关心的两个服务类型之下。</summary>
    private static bool TryClassify(DnsName instance, out bool isRaop)
    {
        if (instance.EndsWith(RaopServiceType))
        {
            isRaop = true;
            return true;
        }
        if (instance.EndsWith(AirplayServiceType))
        {
            isRaop = false;
            return true;
        }
        isRaop = false;
        return false;
    }

    private ServiceEntry GetOrCreate(DnsName instance, bool isRaop)
    {
        if (_services.TryGetValue(instance, out ServiceEntry? entry)) return entry;
        entry = new ServiceEntry { Instance = instance, IsRaop = isRaop };
        _services[instance] = entry;
        return entry;
    }

    private static DateTimeOffset Expiry(DateTimeOffset now, uint ttl)
    {
        TimeSpan span = TimeSpan.FromSeconds(ttl);
        return now + (span > MaxTtl ? MaxTtl : span);
    }

    private MdnsCacheChanges Rebuild(DateTimeOffset now)
    {
        var next = new Dictionary<string, AirplayDevice>(StringComparer.Ordinal);

        foreach (ServiceEntry raop in _services.Values)
        {
            // 只有 _raop 实例才成为一台可投放设备：AirPlay 音频流的 RTSP 端口在这条上。
            // 只广播 _airplay 而没有 _raop 的设备（部分 Apple TV 配置）我们放不了音频，直接不列。
            if (!raop.IsRaop || !raop.HasLiveSrv(now)) continue;

            DnsName host = raop.Target!;
            IPAddress? address = PickAddress(host, now);
            if (address is null) continue;   // A 记录还没到，等下一个包

            ServiceEntry? airplay = FindAirplayPeer(host, now);
            var txt = AirplayTxt.Parse(
                raop.HasLiveTxt(now) ? raop.Txt : null,
                airplay is not null && airplay.HasLiveTxt(now) ? airplay.Txt : null);

            AirplayDevice device = AirplayDevice.Create(
                instanceName: raop.Instance.First,
                hostName: host.ToString(),
                address: address,
                port: raop.Port,
                txt: txt,
                airPlayPort: airplay is not null && airplay.HasLiveSrv(now) ? airplay.Port : null,
                id: raop.Instance.ToString());

            next[device.Id] = device;
        }

        var added = new List<AirplayDevice>();
        var updated = new List<AirplayDevice>();
        var removed = new List<AirplayDevice>();

        foreach ((string id, AirplayDevice device) in next)
        {
            if (!_devices.TryGetValue(id, out AirplayDevice? old)) added.Add(device);
            else if (old != device) updated.Add(device);
        }
        foreach ((string id, AirplayDevice device) in _devices)
        {
            if (!next.ContainsKey(id)) removed.Add(device);
        }

        _devices = next;
        return added.Count == 0 && updated.Count == 0 && removed.Count == 0
            ? MdnsCacheChanges.None
            : new MdnsCacheChanges(added, updated, removed);
    }

    /// <summary>挑一个还没过期的 IPv4。按字节序排序只是为了让结果稳定，避免设备列表无端抖动。</summary>
    private IPAddress? PickAddress(DnsName host, DateTimeOffset now)
    {
        if (!_hosts.TryGetValue(host, out Dictionary<IPAddress, DateTimeOffset>? addresses)) return null;
        IPAddress? best = null;
        foreach ((IPAddress address, DateTimeOffset expiry) in addresses)
        {
            if (expiry <= now) continue;
            if (best is null || CompareAddress(address, best) < 0) best = address;
        }
        return best;
    }

    private static int CompareAddress(IPAddress a, IPAddress b)
    {
        byte[] x = a.GetAddressBytes();
        byte[] y = b.GetAddressBytes();
        if (x.Length != y.Length) return x.Length.CompareTo(y.Length);
        for (int i = 0; i < x.Length; i++)
        {
            if (x[i] != y[i]) return x[i].CompareTo(y[i]);
        }
        return 0;
    }

    /// <summary>找同一主机名下的 <c>_airplay._tcp</c> 实例（<c>acl</c> 只在它身上）。</summary>
    private ServiceEntry? FindAirplayPeer(DnsName host, DateTimeOffset now)
    {
        foreach (ServiceEntry entry in _services.Values)
        {
            if (entry.IsRaop) continue;
            if (entry.Target is null || entry.Target != host) continue;
            // SRV 可能已过期但 TXT 还在（两者 TTL 不同），只要还有一样活着就拿来补信息。
            if (entry.HasLiveTxt(now) || entry.SrvExpiry > now) return entry;
        }
        return null;
    }
}

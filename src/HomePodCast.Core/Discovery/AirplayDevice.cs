using System.Net;
using System.Text.RegularExpressions;

namespace HomePodCast.Core.Discovery;

/// <summary>
/// 一台通过 mDNS 发现的 AirPlay 接收端（不可变）。
///
/// 刻意**不带**「最后一次看到的时间」之类的时变字段：这个 record 的相等性
/// 直接用来做上线/更新事件的去重，掺进时间戳会让每收一个包都误报一次「设备已更新」。
/// 存活时间由 <see cref="MdnsServiceCache"/> 内部按 TTL 记账。
/// </summary>
public sealed record AirplayDevice
{
    /// <summary>实例名里的 MAC 前缀：12 个 hex + '@'（如 <c>020000AABB01@客厅</c>）。</summary>
    private static readonly Regex MacPrefix = new("^([0-9A-Fa-f]{12})@", RegexOptions.Compiled);

    /// <summary>稳定标识：<c>_raop._tcp</c> 的完整实例名。UI 用它做列表 key。</summary>
    public required string Id { get; init; }

    /// <summary>mDNS 实例名，形如 <c>020000AABB01@客厅</c>。</summary>
    public required string InstanceName { get; init; }

    /// <summary>
    /// 显示名 = 实例名剥掉 <c>&lt;MAC&gt;@</c> 前缀后的房间名。
    /// mDNS 标签是**任意 UTF-8 字节**，中文房间名要按 UTF-8 解码（见 <see cref="DnsName"/>）；
    /// 按 ASCII/Latin-1 解会显示成乱码，而且不会报任何错。
    /// </summary>
    public required string DisplayName { get; init; }

    /// <summary>实例名前缀里的 MAC（<c>02:00:00:AA:BB:01</c>）。没有前缀时为 null。</summary>
    public string? MacAddress { get; init; }

    /// <summary>SRV 指向的主机名（如 <c>woshi.local</c>）。</summary>
    public required string HostName { get; init; }

    /// <summary>A 记录解析出的 IPv4。</summary>
    public required IPAddress Address { get; init; }

    /// <summary><c>_raop._tcp</c> 的端口，也就是 RTSP 端口。HomePod 是 7000。</summary>
    public required int Port { get; init; }

    /// <summary><c>_airplay._tcp</c> 的端口（若同机也在广播该服务）。</summary>
    public int? AirPlayPort { get; init; }

    /// <summary>解析后的 TXT（已合并 _raop 与 _airplay 两条）。</summary>
    public required AirplayTxt Txt { get; init; }

    public bool SupportsAirPlay2 => Txt.SupportsAirPlay2;

    public bool SupportsTransientPairing => Txt.SupportsTransientPairing;

    public bool RequiresPassword => Txt.RequiresPassword;

    public bool HomeMembersOnly => Txt.HomeMembersOnly;

    /// <summary>没有 AP2 位的老设备（或伪装成 Apple 机型的第三方接收端）。</summary>
    public bool IsAirPlay1 => !Txt.SupportsAirPlay2;

    /// <summary>本发送端能不能连上去。为 false 时 <see cref="UnavailableReason"/> 一定非空。</summary>
    public bool CanConnect => UnavailableReason is null;

    /// <summary>
    /// 不可连的原因文案（可直接显示给用户）。可连时为 null。
    /// 判定顺序是「越硬的挡在越前面」：账号级封锁 &gt; 协议不支持 &gt; 缺凭据。
    /// </summary>
    public string? UnavailableReason
    {
        get
        {
            if (Txt.HomeMembersOnly)
                return Msg.T("该设备设为「仅限家庭成员」（TXT acl=1），只接受同一 Apple 账号家庭内的发送端，", "This device is limited to home members (TXT acl=1) and only accepts senders from the same Apple home. ")
                     + Msg.T("第三方 App 无论如何都连不上。请到「家庭」App → 音箱设置 → 允许扬声器和电视访问，", "Third-party apps cannot connect. In the Home app, open the speaker settings, choose Allow Speaker & TV Access ")
                     + Msg.T("改成「同一网络上的任何人」。", "and select \"Anyone on the Same Network\".");

            if (!Txt.SupportsAirPlay2)
                return Msg.T($"该设备只支持 AirPlay 1（TXT ft={FormatFeatures()} 的 bit 38 与 bit 48 都没置位），", $"This device only supports AirPlay 1 (TXT ft={FormatFeatures()}, bits 38 and 48 are not set). ")
                     + Msg.T("本发送端只实现了 AirPlay 2 的瞬态配对与加密通道。", "This sender only implements the transient pairing and encrypted channel of AirPlay 2.");

            if (!Txt.SupportsTransientPairing)
                return Msg.T($"该设备不支持瞬态配对（TXT ft={FormatFeatures()} 的 bit 43 与 bit 48 都没置位），", $"This device does not support transient pairing (TXT ft={FormatFeatures()}, bits 43 and 48 are not set). ")
                     + Msg.T("需要 X25519/Ed25519 持久配对流程，本发送端未实现。", "It needs X25519/Ed25519 persistent pairing, which this sender does not implement.");

            if (Txt.RequiresPassword)
                return Msg.T($"该设备设了访问密码（TXT sf=0x{Txt.StatusFlags:X} 的 0x80 位置位），", $"This device has a password (TXT sf=0x{Txt.StatusFlags:X}, bit 0x80 is set). ")
                     + Msg.T("本发送端尚未实现密码/PIN 配对。", "This sender does not support password or PIN pairing yet.");

            return null;
        }
    }

    /// <summary>把 64 位 features 还原成线上那种 <c>"0x低32,0x高32"</c> 写法，方便和抓包对照。</summary>
    public string FormatFeatures() =>
        $"0x{Txt.Features & 0xFFFFFFFF:X},0x{Txt.Features >> 32:X}";

    /// <summary>从解析好的各段信息组装一台设备，顺带算出房间名与 MAC。</summary>
    public static AirplayDevice Create(
        string instanceName,
        string hostName,
        IPAddress address,
        int port,
        AirplayTxt txt,
        int? airPlayPort = null,
        string? id = null)
    {
        ArgumentNullException.ThrowIfNull(instanceName);
        ArgumentNullException.ThrowIfNull(hostName);
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(txt);

        Match match = MacPrefix.Match(instanceName);
        string? mac = null;
        string display = instanceName;
        if (match.Success)
        {
            mac = FormatMac(match.Groups[1].Value);
            display = instanceName[match.Length..];
            // 理论上不会出现「只有 MAC 没有房间名」，真出现了就退回完整实例名，别给个空白条目。
            if (display.Length == 0) display = instanceName;
        }

        return new AirplayDevice
        {
            Id = id ?? instanceName,
            InstanceName = instanceName,
            DisplayName = display,
            MacAddress = mac,
            HostName = hostName,
            Address = address,
            Port = port,
            AirPlayPort = airPlayPort,
            Txt = txt,
        };
    }

    private static string FormatMac(string hex12) =>
        string.Join(':', Enumerable.Range(0, 6).Select(i => hex12.Substring(i * 2, 2).ToUpperInvariant()));

    public override string ToString() =>
        Msg.T($"{DisplayName} ({Address}:{Port}, {Txt.ModelDisplayName}{(CanConnect ? string.Empty : ", 不可连")})", $"{DisplayName} ({Address}:{Port}, {Txt.ModelDisplayName}{(CanConnect ? string.Empty : ", cannot connect")})");
}

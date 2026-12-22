using System.Globalization;

namespace HomePodCast.Core.Discovery;

/// <summary>TXT 里 <c>md</c> 声明的元数据能力。</summary>
[Flags]
public enum MetadataSupport
{
    None = 0,
    /// <summary><c>md</c> 含 0：DMAP 文本（曲名/专辑/艺人）。</summary>
    Text = 1,
    /// <summary><c>md</c> 含 1：封面图（image/jpeg）。</summary>
    Artwork = 2,
    /// <summary><c>md</c> 含 2：播放进度（SET_PARAMETER progress）。</summary>
    Progress = 4,
}

/// <summary>
/// AirPlay/RAOP 的 TXT 记录解析结果。
///
/// 权威口径见 <c>docs/research/pyatv-authoritative-corrections.md</c> §H
/// （逐条核对过 pyatv master 源码）。这里只做「字节 → 强类型」，
/// 「能不能连」的判断放在 <see cref="AirplayDevice"/>。
/// </summary>
public sealed record AirplayTxt
{
    /// <summary>bit 38 = SupportsUnifiedMediaControl，pyatv <c>airplay/utils.py:241-256</c>。</summary>
    public const int FeatureBitUnifiedMediaControl = 38;

    /// <summary>bit 43 = SupportsSystemPairing，pyatv <c>airplay/auth/__init__.py:127-132</c>。</summary>
    public const int FeatureBitSystemPairing = 43;

    /// <summary>bit 48 = SupportsCoreUtilsPairingAndEncryption，同时满足 AP2 与瞬态配对两个判定。</summary>
    public const int FeatureBitCoreUtilsPairingAndEncryption = 48;

    /// <summary><c>sf</c>/<c>flags</c> 的 0x80 位 = 设备设了访问密码。</summary>
    public const ulong StatusFlagPasswordRequired = 0x80;

    private static readonly IReadOnlyDictionary<string, string> EmptyTxt =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>原始 TXT 键值（已合并 _raop 与 _airplay 两条记录），键大小写无关，供诊断面板直接展示。</summary>
    public IReadOnlyDictionary<string, string> Raw { get; init; } = EmptyTxt;

    /// <summary>
    /// <c>ft</c>/<c>features</c> 拼成的 64 位位图。
    /// 线上格式是 <c>"0x&lt;低32&gt;,0x&lt;高32&gt;"</c>，值 = <c>high &lt;&lt; 32 | low</c>
    /// （pyatv <c>utils.py:104-116</c> <c>parse_features</c>）。
    /// **位号是在拼成 64 位之后数的**——在低 32 位里去数 bit 38 永远是 0，
    /// 这个错不会报任何异常，只会让每一台 HomePod 都被判成「不支持 AirPlay 2」。
    /// </summary>
    public ulong Features { get; init; }

    /// <summary>bit 38 或 bit 48 置位 → 走 AirPlay 2 通道（修正表 §H8）。</summary>
    public bool SupportsAirPlay2 =>
        HasBit(Features, FeatureBitUnifiedMediaControl) ||
        HasBit(Features, FeatureBitCoreUtilsPairingAndEncryption);

    /// <summary>
    /// bit 43 或 bit 48 置位 → 支持瞬态（transient）配对（修正表 §H8）。
    /// 本项目全靠这一条：瞬态配对只需要 SRP，不必实现 X25519/Ed25519 的持久配对。
    /// </summary>
    public bool SupportsTransientPairing =>
        HasBit(Features, FeatureBitSystemPairing) ||
        HasBit(Features, FeatureBitCoreUtilsPairingAndEncryption);

    /// <summary>
    /// <c>acl == "1"</c>：设备在「家庭」里被设成**仅限家庭成员**。
    /// 这不是密码，是账号层的访问控制，第三方发送端根本无从提供凭据，必须在 UI 上明说。
    /// </summary>
    public bool HomeMembersOnly { get; init; }

    /// <summary><c>sf</c>（_raop）或 <c>flags</c>（_airplay）的状态位图。</summary>
    public ulong StatusFlags { get; init; }

    /// <summary><c>sf</c> 的 0x80 位，或 legacy <c>pw=true</c>。</summary>
    public bool RequiresPassword { get; init; }

    /// <summary><c>sr</c>，缺省 44100。</summary>
    public int SampleRate { get; init; } = 44100;

    /// <summary><c>ch</c>，缺省 2。</summary>
    public int Channels { get; init; } = 2;

    /// <summary><c>ss</c>，缺省 16。</summary>
    public int BitsPerSample { get; init; } = 16;

    /// <summary><c>md</c> 解析出的能力位。</summary>
    public MetadataSupport Metadata { get; init; }

    /// <summary><c>md</c> 的原始数字列表（0=text 1=artwork 2=progress）。</summary>
    public IReadOnlyList<int> MetadataCodes { get; init; } = Array.Empty<int>();

    /// <summary><c>am</c> 机型串，设备自报，可能是伪装的。</summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>机型的中文显示名。</summary>
    public string ModelDisplayName => Msg.English ? AirplayModel.EnglishName(Model) : AirplayModel.DisplayName(Model);

    /// <summary>机型的图标类别。</summary>
    public DeviceIconKind IconKind => AirplayModel.IconKind(Model);

    /// <summary>
    /// <c>et</c> 支持的加密方式：0=不加密 1=RSA 3=FairPlay 4=MFiSAP 5=FairPlaySAPv25。
    /// 注意**没有 2**（pyatv <c>parsers.py:49-72</c>）。含 4 且 <c>am</c> 以 "AirPort" 开头时
    /// 才需要 <c>POST /auth-setup</c>（修正表 §H7），HomePod 不需要。
    /// </summary>
    public IReadOnlyList<int> EncryptionTypes { get; init; } = Array.Empty<int>();

    /// <summary><c>cn</c> 支持的音频编码：0=PCM 1=ALAC 2=AAC 3=AAC-ELD。</summary>
    public IReadOnlyList<int> AudioCodecs { get; init; } = Array.Empty<int>();

    /// <summary><c>tp</c> 传输协议（HomePod 报 "UDP"）。</summary>
    public string TransportProtocols { get; init; } = string.Empty;

    /// <summary><c>vs</c> AirPlay 源码版本（如 "960.13.1"）。</summary>
    public string SourceVersion { get; init; } = string.Empty;

    /// <summary><c>ov</c> 系统版本（如 "26.6"）。</summary>
    public string OsVersion { get; init; } = string.Empty;

    /// <summary><c>vn</c> 版本号（HomePod 报 "65537"）。</summary>
    public string VersionNumber { get; init; } = string.Empty;

    /// <summary><c>pk</c> 设备 Ed25519 公钥（hex）。瞬态配对用不到，留作诊断/持久配对备用。</summary>
    public string PublicKey { get; init; } = string.Empty;

    /// <summary><c>vv</c> 校验版本。</summary>
    public string VerificationVersion { get; init; } = string.Empty;

    /// <summary><c>protovers</c>（_airplay 独有，如 "1.1"）。</summary>
    public string ProtocolVersion { get; init; } = string.Empty;

    /// <summary>
    /// 解析 TXT。
    /// </summary>
    /// <param name="raopTxt">
    /// <c>_raop._tcp</c> 那条 TXT。协议要用的字段（ft/sf/et/cn/sr/ch/ss/md）都在这条上。
    /// </param>
    /// <param name="airplayTxt">
    /// 同一台设备 <c>_airplay._tcp</c> 那条 TXT（可选）。
    /// <c>acl</c> 只出现在这一条上，缺了它就永远判不出「仅限家庭成员」。
    /// 两条冲突时以 _raop 为准（键名也不同：_raop 用 <c>sf</c>/<c>am</c>，_airplay 用 <c>flags</c>/<c>model</c>）。
    /// </param>
    public static AirplayTxt Parse(
        IReadOnlyDictionary<string, string>? raopTxt,
        IReadOnlyDictionary<string, string>? airplayTxt = null)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (airplayTxt is not null)
            foreach (KeyValuePair<string, string> kv in airplayTxt) merged[kv.Key] = kv.Value;
        if (raopTxt is not null)
            foreach (KeyValuePair<string, string> kv in raopTxt) merged[kv.Key] = kv.Value;

        string? Get(params string[] keys)
        {
            foreach (string key in keys)
                if (merged.TryGetValue(key, out string? v) && !string.IsNullOrEmpty(v))
                    return v;
            return null;
        }

        ulong features = ParseFeatures(Get("ft", "features"));
        ulong statusFlags = ParseNumber(Get("sf", "flags"));
        bool legacyPassword = string.Equals(Get("pw")?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        int[] metadataCodes = ParseIntList(Get("md"));
        var metadata = MetadataSupport.None;
        foreach (int code in metadataCodes)
        {
            metadata |= code switch
            {
                0 => MetadataSupport.Text,
                1 => MetadataSupport.Artwork,
                2 => MetadataSupport.Progress,
                _ => MetadataSupport.None,
            };
        }

        return new AirplayTxt
        {
            Raw = merged,
            Features = features,
            // acl 只认字面 "1"。有些设备报 "0"，有些干脆不报，都算不受限。
            HomeMembersOnly = Get("acl")?.Trim() == "1",
            StatusFlags = statusFlags,
            RequiresPassword = (statusFlags & StatusFlagPasswordRequired) != 0 || legacyPassword,
            // 解析出 0 也回落到缺省：0 采样率是无意义值，多半是对端把字段写空了。
            SampleRate = PositiveOr(ParseNumber(Get("sr")), 44100),
            Channels = PositiveOr(ParseNumber(Get("ch")), 2),
            BitsPerSample = PositiveOr(ParseNumber(Get("ss")), 16),
            Metadata = metadata,
            MetadataCodes = metadataCodes,
            Model = Get("am", "model")?.Trim() ?? string.Empty,
            EncryptionTypes = ParseIntList(Get("et")),
            AudioCodecs = ParseIntList(Get("cn")),
            TransportProtocols = Get("tp")?.Trim() ?? string.Empty,
            SourceVersion = Get("vs")?.Trim() ?? string.Empty,
            OsVersion = Get("ov")?.Trim() ?? string.Empty,
            VersionNumber = Get("vn")?.Trim() ?? string.Empty,
            PublicKey = Get("pk")?.Trim() ?? string.Empty,
            VerificationVersion = Get("vv")?.Trim() ?? string.Empty,
            ProtocolVersion = Get("protovers")?.Trim() ?? string.Empty,
        };
    }

    /// <summary>
    /// 解析 <c>"0x&lt;低32&gt;,0x&lt;高32&gt;"</c>。
    /// 只有一个值时视为低 32 位（老设备就这么报）。逗号两边各自屏蔽到 32 位再拼，
    /// 免得某台设备把 64 位值整个塞进第一段时把高位重复算两遍。
    /// </summary>
    internal static ulong ParseFeatures(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        string[] parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ulong low = parts.Length > 0 ? ParseNumber(parts[0]) & 0xFFFFFFFF : 0;
        ulong high = parts.Length > 1 ? ParseNumber(parts[1]) & 0xFFFFFFFF : 0;
        return (high << 32) | low;
    }

    /// <summary>十进制或 <c>0x</c> 十六进制；解析失败返回 0（TXT 是设备自报的，不能因为一个坏字段整台设备丢掉）。</summary>
    internal static ulong ParseNumber(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        string v = value.Trim();
        if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(v.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hex)
                ? hex : 0;
        }
        return ulong.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong dec) ? dec : 0;
    }

    /// <summary><c>"0,1,2"</c> → [0,1,2]；空值 → 空数组。</summary>
    internal static int[] ParseIntList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Array.Empty<int>();
        string[] parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<int>(parts.Length);
        foreach (string part in parts)
        {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                result.Add(n);
        }
        return result.ToArray();
    }

    /// <summary>
    /// 相等性按 <see cref="Raw"/> 的**内容**比，不用 record 自动生成的那套。
    /// 自动生成的版本会按引用比 <see cref="Raw"/>（Dictionary 没有值相等），
    /// 于是每收到一次周期性重播都会判成「变了」，把设备列表刷成一秒一跳。
    /// 其余字段全部由 <see cref="Raw"/> 推导，比 Raw 就够且精确。
    /// </summary>
    public bool Equals(AirplayTxt? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (Raw.Count != other.Raw.Count) return false;
        foreach (KeyValuePair<string, string> kv in Raw)
        {
            if (!other.Raw.TryGetValue(kv.Key, out string? v) ||
                !string.Equals(kv.Value, v, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    public override int GetHashCode()
    {
        // 异或以保证与遍历顺序无关。
        int hash = Raw.Count;
        foreach (KeyValuePair<string, string> kv in Raw)
        {
            hash ^= HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(kv.Key),
                StringComparer.Ordinal.GetHashCode(kv.Value));
        }
        return hash;
    }

    private static bool HasBit(ulong value, int bit) => (value & (1UL << bit)) != 0;

    private static int PositiveOr(ulong parsed, int fallback) =>
        parsed is > 0 and <= int.MaxValue ? (int)parsed : fallback;
}

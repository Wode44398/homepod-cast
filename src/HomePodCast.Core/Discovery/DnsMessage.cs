using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace HomePodCast.Core.Discovery;

/// <summary>DNS 记录类型（只列我们会用到的）。</summary>
public enum DnsRecordType : ushort
{
    A = 1,
    Ptr = 12,
    Txt = 16,
    Aaaa = 28,
    Srv = 33,
    Nsec = 47,
    Any = 255,
}

/// <summary>DNS 问题段的一条。</summary>
public sealed record DnsQuestion(DnsName Name, DnsRecordType Type, ushort Class);

/// <summary>
/// 一条资源记录。rdata 在解析期就按类型展开成强类型子记录，
/// **不能**留到以后再解析：rdata 里的域名可能含压缩指针，指针的基准是整个报文缓冲区，
/// 一旦脱离原缓冲区就再也解不出来了（这是自写 mDNS 最常见的静默错误）。
/// </summary>
public abstract record DnsRecord(DnsName Name, DnsRecordType Type, uint Ttl, bool CacheFlush)
{
    /// <summary>TTL == 0 是 RFC 6762 §10.1 的 goodbye 包：宣告该记录立即失效。</summary>
    public bool IsGoodbye => Ttl == 0;
}

public sealed record DnsPtrRecord(DnsName Name, uint Ttl, bool CacheFlush, DnsName Target)
    : DnsRecord(Name, DnsRecordType.Ptr, Ttl, CacheFlush);

public sealed record DnsSrvRecord(
    DnsName Name, uint Ttl, bool CacheFlush,
    ushort Priority, ushort Weight, ushort Port, DnsName Target)
    : DnsRecord(Name, DnsRecordType.Srv, Ttl, CacheFlush);

public sealed record DnsTxtRecord(
    DnsName Name, uint Ttl, bool CacheFlush,
    IReadOnlyList<string> Strings,
    IReadOnlyDictionary<string, string> Pairs)
    : DnsRecord(Name, DnsRecordType.Txt, Ttl, CacheFlush);

public sealed record DnsARecord(DnsName Name, uint Ttl, bool CacheFlush, IPAddress Address)
    : DnsRecord(Name, DnsRecordType.A, Ttl, CacheFlush);

/// <summary>解析不出（或我们不关心）的记录，保留原始 rdata 供诊断。</summary>
public sealed record DnsRawRecord(DnsName Name, DnsRecordType Type, uint Ttl, bool CacheFlush, byte[] Data)
    : DnsRecord(Name, Type, Ttl, CacheFlush);

/// <summary>
/// 一个 DNS/mDNS 报文。只实现浏览端要用的那一小块：解析应答、拼 PTR 查询。
///
/// 偏移表（RFC 1035 §4.1.1 头部，12 字节，全大端）：
/// <code>
/// 0  ID        u16
/// 2  Flags     u16   bit15=QR
/// 4  QDCOUNT   u16
/// 6  ANCOUNT   u16
/// 8  NSCOUNT   u16
/// 10 ARCOUNT   u16
/// </code>
/// 问题项：name ‖ type u16 ‖ class u16。
/// 资源记录：name ‖ type u16 ‖ class u16 ‖ ttl u32 ‖ rdlen u16 ‖ rdata。
/// mDNS 把 class 的最高位借去当 cache-flush（应答）/ unicast-response（问题）标志，
/// 判 class 时必须先屏蔽掉 0x8000，否则 IN(1) 会变成 0x8001 认不出来。
/// </summary>
public sealed class DnsMessage
{
    /// <summary>class 字段最高位：应答里是 cache-flush，问题里是「请单播回我」。</summary>
    public const ushort ClassTopBit = 0x8000;

    /// <summary>Internet class。</summary>
    public const ushort ClassIn = 0x0001;

    private const int HeaderLength = 12;

    /// <summary>名字压缩指针最多跳这么多次，超过就当成环（损坏/恶意报文防线）。</summary>
    private const int MaxCompressionJumps = 64;

    public ushort Id { get; init; }

    public ushort Flags { get; init; }

    public bool IsResponse => (Flags & 0x8000) != 0;

    public IReadOnlyList<DnsQuestion> Questions { get; init; } = Array.Empty<DnsQuestion>();

    /// <summary>
    /// 答案段 + 授权段 + 附加段合在一起。mDNS 的 SRV/TXT/A 经常挂在**附加段**
    /// （RFC 6763 §12 的搭车应答），只读 ANCOUNT 会漏掉一半记录，表现为「看得见设备名但拿不到 IP」。
    /// </summary>
    public IReadOnlyList<DnsRecord> Records { get; init; } = Array.Empty<DnsRecord>();

    /// <summary>解析一个收到的报文。<paramref name="length"/> 是实际收到的字节数。</summary>
    public static DnsMessage Parse(byte[] buffer, int length)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (length < HeaderLength)
            throw new FormatException(Msg.T($"DNS 报文只有 {length} 字节，装不下 12 字节头部", $"The DNS message has only {length} bytes, less than the 12-byte header"));
        if (length > buffer.Length) length = buffer.Length;

        var span = new ReadOnlySpan<byte>(buffer, 0, length);
        ushort id = BinaryPrimitives.ReadUInt16BigEndian(span);
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(span[2..]);
        int qdCount = BinaryPrimitives.ReadUInt16BigEndian(span[4..]);
        int total = BinaryPrimitives.ReadUInt16BigEndian(span[6..])
                  + BinaryPrimitives.ReadUInt16BigEndian(span[8..])
                  + BinaryPrimitives.ReadUInt16BigEndian(span[10..]);

        int pos = HeaderLength;
        var questions = new List<DnsQuestion>(qdCount);
        for (int i = 0; i < qdCount; i++)
        {
            DnsName name = ReadName(buffer, length, ref pos);
            if (pos + 4 > length) throw new FormatException(Msg.T("问题项被截断", "Question truncated"));
            var type = (DnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(span[pos..]);
            ushort cls = BinaryPrimitives.ReadUInt16BigEndian(span[(pos + 2)..]);
            pos += 4;
            questions.Add(new DnsQuestion(name, type, cls));
        }

        var records = new List<DnsRecord>(total);
        for (int i = 0; i < total; i++)
        {
            // 记录段被截断在 mDNS 里不算稀奇（对端实现各异）：已经解出来的照常用，剩下的丢掉，
            // 千万别整包丢弃——那会把一台正常设备变成永远发现不了。
            if (pos >= length) break;
            DnsRecord record;
            try
            {
                record = ReadRecord(buffer, length, ref pos);
            }
            catch (FormatException)
            {
                break;
            }
            records.Add(record);
        }

        return new DnsMessage
        {
            Id = id,
            Flags = flags,
            Questions = questions,
            Records = records,
        };
    }

    private static DnsRecord ReadRecord(byte[] buffer, int length, ref int pos)
    {
        var span = new ReadOnlySpan<byte>(buffer, 0, length);
        DnsName name = ReadName(buffer, length, ref pos);
        if (pos + 10 > length) throw new FormatException(Msg.T("资源记录头被截断", "Resource record header truncated"));

        var type = (DnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(span[pos..]);
        ushort rawClass = BinaryPrimitives.ReadUInt16BigEndian(span[(pos + 2)..]);
        uint ttl = BinaryPrimitives.ReadUInt32BigEndian(span[(pos + 4)..]);
        int rdLength = BinaryPrimitives.ReadUInt16BigEndian(span[(pos + 8)..]);
        pos += 10;

        if (pos + rdLength > length) throw new FormatException(Msg.T("rdata 被截断", "rdata truncated"));
        int rdStart = pos;
        int rdEnd = pos + rdLength;
        bool cacheFlush = (rawClass & ClassTopBit) != 0;

        DnsRecord record;
        if (type == DnsRecordType.Ptr)
        {
            int p = rdStart;
            DnsName target = ReadName(buffer, length, ref p);
            record = new DnsPtrRecord(name, ttl, cacheFlush, target);
        }
        else if (type == DnsRecordType.Srv && rdLength >= 7)
        {
            ushort priority = BinaryPrimitives.ReadUInt16BigEndian(span[rdStart..]);
            ushort weight = BinaryPrimitives.ReadUInt16BigEndian(span[(rdStart + 2)..]);
            ushort port = BinaryPrimitives.ReadUInt16BigEndian(span[(rdStart + 4)..]);
            int p = rdStart + 6;
            DnsName target = ReadName(buffer, length, ref p);
            record = new DnsSrvRecord(name, ttl, cacheFlush, priority, weight, port, target);
        }
        else if (type == DnsRecordType.Txt)
        {
            (IReadOnlyList<string> strings, IReadOnlyDictionary<string, string> pairs) =
                ReadTxt(span[rdStart..rdEnd]);
            record = new DnsTxtRecord(name, ttl, cacheFlush, strings, pairs);
        }
        else if (type == DnsRecordType.A && rdLength == 4)
        {
            record = new DnsARecord(name, ttl, cacheFlush, new IPAddress(span[rdStart..rdEnd].ToArray()));
        }
        else
        {
            record = new DnsRawRecord(name, type, ttl, cacheFlush, span[rdStart..rdEnd].ToArray());
        }

        // 无论子解析把局部游标停在哪里，一律按 rdlength 前进——rdata 内部的名字压缩指针
        // 会让局部游标落在报文别处，拿它当下一条记录的起点会把整个报文解错位。
        pos = rdEnd;
        return record;
    }

    /// <summary>TXT rdata：一串「1 字节长度 + 内容」。<c>key=value</c>，无 '=' 的视为「有键无值」。</summary>
    private static (IReadOnlyList<string> Strings, IReadOnlyDictionary<string, string> Pairs) ReadTxt(
        ReadOnlySpan<byte> rdata)
    {
        var strings = new List<string>();
        // RFC 6763 §6.4：键大小写无关，同名键以**第一次**出现为准。
        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        while (i < rdata.Length)
        {
            int len = rdata[i++];
            if (len == 0) continue;                       // 空串是合法填充（TXT 至少要一个字节），跳过
            if (i + len > rdata.Length) break;            // 截断，能解多少算多少
            string text = Encoding.UTF8.GetString(rdata.Slice(i, len));
            i += len;
            strings.Add(text);

            int eq = text.IndexOf('=');
            if (eq == 0) continue;                        // "=xxx" 无键，按 RFC 6763 §6.4 丢弃
            string key = eq < 0 ? text : text[..eq];
            string value = eq < 0 ? string.Empty : text[(eq + 1)..];
            pairs.TryAdd(key, value);
        }
        return (strings, pairs);
    }

    /// <summary>
    /// 读一个域名，处理 0xC0 压缩指针。
    /// 指针写法：<c>11xxxxxx yyyyyyyy</c> → 偏移 = <c>((x &amp; 0x3F) &lt;&lt; 8) | y</c>，基准是**报文首字节**。
    /// 关键点：跳走之后 <paramref name="pos"/> 必须停在**第一个指针之后 2 字节**，
    /// 不能跟着跳到目标位置——否则后面所有记录的起点全错，症状是「偶尔能发现设备，
    /// 换个路由器就全瞎」（压缩用不用、指到哪，完全取决于对端实现）。
    /// </summary>
    internal static DnsName ReadName(byte[] buffer, int length, ref int pos)
    {
        var labels = new List<string>(4);
        int p = pos;
        int jumps = 0;
        bool jumped = false;

        while (true)
        {
            if (p >= length) throw new FormatException(Msg.T("域名被截断", "Domain name truncated"));
            byte len = buffer[p];

            if ((len & 0xC0) == 0xC0)
            {
                if (p + 1 >= length) throw new FormatException(Msg.T("压缩指针被截断", "Compression pointer truncated"));
                int target = ((len & 0x3F) << 8) | buffer[p + 1];
                if (!jumped)
                {
                    pos = p + 2;
                    jumped = true;
                }
                if (++jumps > MaxCompressionJumps)
                    throw new FormatException(Msg.T("域名压缩指针成环", "Compression pointer loop in a domain name"));
                if (target >= length) throw new FormatException(Msg.T("压缩指针指到报文外", "Compression pointer points outside the message"));
                p = target;
                continue;
            }

            if ((len & 0xC0) != 0)
                throw new FormatException(Msg.T($"未知的标签类型 0x{len:X2}", $"Unknown label type 0x{len:X2}"));

            p++;
            if (len == 0)
            {
                if (!jumped) pos = p;
                break;
            }
            if (p + len > length) throw new FormatException(Msg.T("标签被截断", "Label truncated"));
            labels.Add(Encoding.UTF8.GetString(buffer, p, len));
            p += len;
        }

        return new DnsName(labels.ToArray());
    }

    /// <summary>
    /// 拼一个 mDNS 查询。多个名字合成一条报文（RFC 6762 §5.2 允许），比一个名字一个包省流量。
    /// </summary>
    /// <param name="names">要查的名字，通常是服务类型 <c>_raop._tcp.local</c>。</param>
    /// <param name="type">查询类型，服务浏览是 PTR。</param>
    /// <param name="unicastResponse">
    /// 置位 class 的 QU 位请求单播应答。只有**第一次**查询才该置位（RFC 6762 §5.4）：
    /// 一直置位会让同网段其他主机收不到应答，也拿不到共享缓存。
    /// </param>
    public static byte[] BuildQuery(IReadOnlyList<DnsName> names, DnsRecordType type, bool unicastResponse)
    {
        ArgumentNullException.ThrowIfNull(names);
        int size = HeaderLength;
        foreach (DnsName name in names) size += NameByteLength(name) + 4;

        byte[] buffer = new byte[size];
        Span<byte> span = buffer;
        // ID 固定 0：mDNS 查询不做事务匹配（RFC 6762 §18.1 要求 ID 为 0）。
        BinaryPrimitives.WriteUInt16BigEndian(span[0..], 0);
        BinaryPrimitives.WriteUInt16BigEndian(span[2..], 0);                 // QR=0 标准查询
        BinaryPrimitives.WriteUInt16BigEndian(span[4..], (ushort)names.Count);
        // ANCOUNT/NSCOUNT/ARCOUNT 保持 0：我们不做 known-answer suppression。
        // 宁可让设备多回一次，也不冒着把自己还没缓存全的记录抑制掉的风险。

        int pos = HeaderLength;
        ushort cls = unicastResponse ? (ushort)(ClassIn | ClassTopBit) : ClassIn;
        foreach (DnsName name in names)
        {
            pos = WriteName(span, pos, name);
            BinaryPrimitives.WriteUInt16BigEndian(span[pos..], (ushort)type);
            BinaryPrimitives.WriteUInt16BigEndian(span[(pos + 2)..], cls);
            pos += 4;
        }
        return buffer;
    }

    private static int NameByteLength(DnsName name)
    {
        int n = 1; // 结尾的 0 字节
        foreach (string label in name.Labels) n += 1 + Encoding.UTF8.GetByteCount(label);
        return n;
    }

    private static int WriteName(Span<byte> dst, int pos, DnsName name)
    {
        foreach (string label in name.Labels)
        {
            int len = Encoding.UTF8.GetBytes(label, dst[(pos + 1)..]);
            if (len > 63) throw new ArgumentException(Msg.T($"标签 '{label}' 超过 63 字节", $"Label '{label}' is longer than 63 bytes"), nameof(name));
            dst[pos] = (byte)len;
            pos += 1 + len;
        }
        dst[pos++] = 0;
        return pos;
    }
}

using System.Net;
using System.Text;
using HomePodCast.Core.Discovery;

namespace HomePodCast.Core.Tests.Discovery;

/// <summary>
/// mDNS 线格式解析。重点是**名字压缩指针**：真机应答里 SRV/TXT/A 的名字几乎全是指针，
/// 指针处理错了不会抛异常，只会让后续记录整体错位，症状是「换个路由器就发现不了设备」。
/// </summary>
public class DnsMessageTests
{
    /// <summary>手工拼字节的小工具，能记住偏移好用来构造压缩指针。</summary>
    private sealed class PacketBuilder
    {
        private readonly List<byte> _bytes = [];

        public int Position => _bytes.Count;

        public void U8(int value) => _bytes.Add((byte)value);

        public void U16(int value)
        {
            _bytes.Add((byte)(value >> 8));
            _bytes.Add((byte)value);
        }

        public void U32(uint value)
        {
            _bytes.Add((byte)(value >> 24));
            _bytes.Add((byte)(value >> 16));
            _bytes.Add((byte)(value >> 8));
            _bytes.Add((byte)value);
        }

        public void Raw(params byte[] value) => _bytes.AddRange(value);

        /// <summary>写一个标签（长度前缀 + UTF-8 内容），不写结尾 0。</summary>
        public void Label(string label)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(label);
            _bytes.Add((byte)utf8.Length);
            _bytes.AddRange(utf8);
        }

        /// <summary>写完整名字（若干标签 + 结尾 0）。</summary>
        public void Name(params string[] labels)
        {
            foreach (string label in labels) Label(label);
            _bytes.Add(0);
        }

        /// <summary>写一个压缩指针（0xC0 | 偏移高 6 位，偏移低 8 位）。</summary>
        public void Pointer(int offset) => U16(0xC000 | offset);

        /// <summary>占位一个 u16，返回它的偏移，稍后用 <see cref="PatchU16"/> 回填。</summary>
        public int PlaceholderU16()
        {
            int pos = Position;
            U16(0);
            return pos;
        }

        public void PatchU16(int offset, int value)
        {
            _bytes[offset] = (byte)(value >> 8);
            _bytes[offset + 1] = (byte)value;
        }

        public byte[] ToArray() => _bytes.ToArray();
    }

    /// <summary>
    /// 造一个"像真机"的应答：PTR 在答案段，SRV/TXT/A 在附加段，
    /// 且后三条的名字全部用压缩指针指回前面。
    /// </summary>
    private static byte[] BuildRealisticResponse(string instanceLabel)
    {
        var b = new PacketBuilder();
        b.U16(0);            // ID：mDNS 固定 0
        b.U16(0x8400);       // QR=1 AA=1
        b.U16(0);            // QDCOUNT
        b.U16(1);            // ANCOUNT
        b.U16(0);            // NSCOUNT
        b.U16(3);            // ARCOUNT

        // --- 答案段：PTR _raop._tcp.local -> <instance>._raop._tcp.local
        int serviceTypeOffset = b.Position;   // 应为 12
        b.Name("_raop", "_tcp", "local");
        b.U16((int)DnsRecordType.Ptr);
        b.U16(0x0001);                        // IN，PTR 是共享记录，不置 cache-flush
        b.U32(4500);
        int ptrLenPos = b.PlaceholderU16();
        int ptrRdStart = b.Position;
        int instanceOffset = b.Position;
        b.Label(instanceLabel);
        b.Pointer(serviceTypeOffset);         // 剩下的 _raop._tcp.local 用指针
        b.PatchU16(ptrLenPos, b.Position - ptrRdStart);

        // --- 附加段 1：SRV
        b.Pointer(instanceOffset);
        b.U16((int)DnsRecordType.Srv);
        b.U16(0x8001);                        // cache-flush | IN
        b.U32(120);
        int srvLenPos = b.PlaceholderU16();
        int srvRdStart = b.Position;
        b.U16(0);                             // priority
        b.U16(0);                             // weight
        b.U16(7000);                          // port
        int hostOffset = b.Position;
        b.Name("woshi", "local");
        b.PatchU16(srvLenPos, b.Position - srvRdStart);

        // --- 附加段 2：TXT
        b.Pointer(instanceOffset);
        b.U16((int)DnsRecordType.Txt);
        b.U16(0x8001);
        b.U32(4500);
        int txtLenPos = b.PlaceholderU16();
        int txtRdStart = b.Position;
        foreach (string entry in new[]
                 {
                     "ft=0x4A7FCA00,0x3C354BD0",
                     "sf=0x80404",
                     "am=AudioAccessory6,1",
                     "md=0,1,2",
                     "da",                     // 无 '=' 的键，值为空
                 })
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(entry);
            b.U8(utf8.Length);
            b.Raw(utf8);
        }
        b.PatchU16(txtLenPos, b.Position - txtRdStart);

        // --- 附加段 3：A
        b.Pointer(hostOffset);
        b.U16((int)DnsRecordType.A);
        b.U16(0x8001);
        b.U32(120);
        b.U16(4);
        b.Raw(192, 168, 1, 120);

        return b.ToArray();
    }

    [Fact]
    public void 解析真机形状的应答_四条记录全对()
    {
        byte[] packet = BuildRealisticResponse("020000AABB01@客厅");
        DnsMessage message = DnsMessage.Parse(packet, packet.Length);

        Assert.True(message.IsResponse);
        Assert.Empty(message.Questions);
        // 答案段 + 附加段都要收进来：SRV/TXT/A 挂在附加段是常态，
        // 只读 ANCOUNT 就会"看得见名字但拿不到 IP"。
        Assert.Equal(4, message.Records.Count);

        var ptr = Assert.IsType<DnsPtrRecord>(message.Records[0]);
        Assert.Equal("_raop._tcp.local", ptr.Name.ToString());
        Assert.Equal("020000AABB01@客厅._raop._tcp.local", ptr.Target.ToString());
        Assert.Equal(4500u, ptr.Ttl);
        Assert.False(ptr.CacheFlush);

        var srv = Assert.IsType<DnsSrvRecord>(message.Records[1]);
        Assert.Equal("020000AABB01@客厅._raop._tcp.local", srv.Name.ToString());
        Assert.Equal(7000, srv.Port);
        Assert.Equal("woshi.local", srv.Target.ToString());
        Assert.True(srv.CacheFlush);

        var txt = Assert.IsType<DnsTxtRecord>(message.Records[2]);
        Assert.Equal("0x4A7FCA00,0x3C354BD0", txt.Pairs["ft"]);
        Assert.Equal("0x80404", txt.Pairs["sf"]);
        Assert.Equal("AudioAccessory6,1", txt.Pairs["am"]);
        Assert.Equal(string.Empty, txt.Pairs["da"]);   // 无 '=' → 有键无值
        Assert.Equal(5, txt.Strings.Count);

        var a = Assert.IsType<DnsARecord>(message.Records[3]);
        Assert.Equal("woshi.local", a.Name.ToString());
        Assert.Equal(IPAddress.Parse("192.168.1.120"), a.Address);
    }

    [Fact]
    public void 中文实例名按UTF8解码()
    {
        byte[] packet = BuildRealisticResponse("020000AABB01@主卧的音箱");
        DnsMessage message = DnsMessage.Parse(packet, packet.Length);
        var ptr = Assert.IsType<DnsPtrRecord>(message.Records[0]);
        Assert.Equal("020000AABB01@主卧的音箱", ptr.Target.First);
    }

    [Fact]
    public void 实例名里的点号不会被切成两个标签()
    {
        // 房间名是用户随手起的，"客厅.2F" 完全合法。线格式是长度前缀的，
        // 这个点号属于标签内部；若把名字拍平成字符串再按 '.' 切，实例名与服务类型就会错位。
        byte[] packet = BuildRealisticResponse("020000AABB01@客厅.2F");
        DnsMessage message = DnsMessage.Parse(packet, packet.Length);
        var ptr = Assert.IsType<DnsPtrRecord>(message.Records[0]);

        Assert.Equal(4, ptr.Target.Count);
        Assert.Equal("020000AABB01@客厅.2F", ptr.Target.First);
        Assert.True(ptr.Target.EndsWith(DnsName.Parse("_raop._tcp.local")));
        // 展示形式会把标签内的点号转义，保证能原样 Parse 回来。
        Assert.Equal(@"020000AABB01@客厅\.2F._raop._tcp.local", ptr.Target.ToString());
    }

    [Fact]
    public void 压缩指针成环时抛FormatException而不是死循环()
    {
        var b = new PacketBuilder();
        b.U16(0); b.U16(0x8400); b.U16(0); b.U16(1); b.U16(0); b.U16(0);
        int here = b.Position;
        b.Pointer(here);              // 指向自己
        b.U16((int)DnsRecordType.Ptr);
        b.U16(0x0001);
        b.U32(120);
        b.U16(0);
        byte[] packet = b.ToArray();

        // 顶层记录解析失败会被吞掉（截断的 mDNS 应答是常态），但至少不能挂死。
        DnsMessage message = DnsMessage.Parse(packet, packet.Length);
        Assert.Empty(message.Records);

        // 直接调名字解析则应显式报错。
        int pos = here;
        Assert.Throws<FormatException>(() => DnsMessage.ReadName(packet, packet.Length, ref pos));
    }

    [Fact]
    public void 指针指到报文外时抛FormatException()
    {
        byte[] packet = [0xC0, 0xFF, 0x00];
        int pos = 0;
        Assert.Throws<FormatException>(() => DnsMessage.ReadName(packet, packet.Length, ref pos));
    }

    [Fact]
    public void 读完名字后游标停在指针之后而不是指针目标处()
    {
        // 布局：偏移 0 写 "local"，偏移 7 写一个指向 0 的指针，之后跟一个哨兵字节。
        var b = new PacketBuilder();
        b.Name("local");           // 0..6（1+5+1）
        int pointerAt = b.Position; // 7
        b.Pointer(0);
        b.U8(0xAB);                 // 哨兵

        byte[] packet = b.ToArray();
        int pos = pointerAt;
        DnsName name = DnsMessage.ReadName(packet, packet.Length, ref pos);

        Assert.Equal("local", name.ToString());
        Assert.Equal(pointerAt + 2, pos);      // 必须是 9，不是 7（跟着指针跳走就全错位）
        Assert.Equal(0xAB, packet[pos]);
    }

    [Fact]
    public void 截断的报文能解多少算多少而不是整包丢弃()
    {
        byte[] packet = BuildRealisticResponse("020000AABB01@客厅");
        DnsMessage message = DnsMessage.Parse(packet, packet.Length - 3);
        Assert.True(message.Records.Count >= 3);
        Assert.IsType<DnsPtrRecord>(message.Records[0]);
    }

    [Fact]
    public void 头部不足12字节直接报错()
    {
        Assert.Throws<FormatException>(() => DnsMessage.Parse(new byte[8], 8));
    }

    [Fact]
    public void 未知记录类型保留原始rdata且不影响后续解析()
    {
        var b = new PacketBuilder();
        b.U16(0); b.U16(0x8400); b.U16(0); b.U16(2); b.U16(0); b.U16(0);
        b.Name("woshi", "local");
        b.U16((int)DnsRecordType.Nsec);
        b.U16(0x8001);
        b.U32(120);
        b.U16(3);
        b.Raw(1, 2, 3);
        b.Name("woshi", "local");
        b.U16((int)DnsRecordType.A);
        b.U16(0x8001);
        b.U32(120);
        b.U16(4);
        b.Raw(10, 0, 0, 1);

        byte[] packet = b.ToArray();
        DnsMessage message = DnsMessage.Parse(packet, packet.Length);

        Assert.Equal(2, message.Records.Count);
        var raw = Assert.IsType<DnsRawRecord>(message.Records[0]);
        Assert.Equal(DnsRecordType.Nsec, raw.Type);
        Assert.Equal(new byte[] { 1, 2, 3 }, raw.Data);
        Assert.Equal(IPAddress.Parse("10.0.0.1"), Assert.IsType<DnsARecord>(message.Records[1]).Address);
    }

    [Fact]
    public void goodbye就是TTL为0()
    {
        var record = new DnsPtrRecord(DnsName.Parse("_raop._tcp.local"), 0, false, DnsName.Parse("x._raop._tcp.local"));
        Assert.True(record.IsGoodbye);
    }

    // ---------------------------------------------------------------- 查询构造

    [Fact]
    public void BuildQuery_两个服务类型一条报文()
    {
        byte[] query = DnsMessage.BuildQuery(
            [DnsName.Parse("_raop._tcp.local"), DnsName.Parse("_airplay._tcp.local")],
            DnsRecordType.Ptr,
            unicastResponse: false);

        DnsMessage parsed = DnsMessage.Parse(query, query.Length);
        Assert.Equal(0, parsed.Id);                       // RFC 6762 §18.1：查询 ID 必须为 0
        Assert.False(parsed.IsResponse);
        Assert.Equal(2, parsed.Questions.Count);
        Assert.Equal("_raop._tcp.local", parsed.Questions[0].Name.ToString());
        Assert.Equal("_airplay._tcp.local", parsed.Questions[1].Name.ToString());
        Assert.All(parsed.Questions, q =>
        {
            Assert.Equal(DnsRecordType.Ptr, q.Type);
            Assert.Equal(DnsMessage.ClassIn, q.Class);    // QU 位没置
        });
        Assert.Empty(parsed.Records);
    }

    [Fact]
    public void BuildQuery_QU位只体现在class最高位()
    {
        byte[] query = DnsMessage.BuildQuery(
            [DnsName.Parse("_raop._tcp.local")], DnsRecordType.Ptr, unicastResponse: true);
        DnsMessage parsed = DnsMessage.Parse(query, query.Length);
        Assert.Equal(DnsMessage.ClassIn | DnsMessage.ClassTopBit, parsed.Questions[0].Class);
    }

    // ---------------------------------------------------------------- DnsName

    [Fact]
    public void DnsName_比较大小写无关()
    {
        Assert.Equal(DnsName.Parse("_RAOP._TCP.Local"), DnsName.Parse("_raop._tcp.local"));
        Assert.True(DnsName.Parse("A._raop._TCP.local").EndsWith(DnsName.Parse("_raop._tcp.local")));
    }

    [Fact]
    public void DnsName_转义可往返()
    {
        var name = new DnsName("客厅.2F", "_raop", "_tcp", "local");
        Assert.Equal(name, DnsName.Parse(name.ToString()));
    }
}

using System.Buffers.Binary;
using System.Text;

namespace HomePodCast.Core.Protocol;

/// <summary>bplist 结构损坏（魔数、trailer、偏移表、递归深度等）。</summary>
public sealed class BplistException(string message) : FormatException(message);

/// <summary>
/// Apple binary property list v0（<c>bplist00</c>）的编解码。
///
/// 为什么自己写：SETUP 的 body 和响应都是 bplist（修正表 §D4），而本项目不引第三方包。
/// 好在 AirPlay 只用到 dict/array/string/int/bool/data/real 这几种，格式本身也不复杂。
///
/// **两个抄错了不会报错、只会被 HomePod 静默拒绝的地方**：
///
/// 1. <b>objectRef / offset 的宽度是动态的</b>。objectRef 宽度由对象总数决定
///    （&lt;256 用 1 字节，&lt;65536 用 2，以此类推），offset 宽度由「偏移表之前的总字节数」决定。
///    写死成 1 字节，只要 body 里对象超过 255 个或长度超过 255 字节就整份报废。
///    单测里专门有 &gt;255 对象与 &gt;64KB 两个边界用例守着。
/// 2. <b>类型必须对</b>。<c>timingPort</c> 必须是 integer、四个 bool 必须是真 bool
///    （修正表 §E1）。C# 这边 <c>bool</c> 走 0x08/0x09 单字节标记，绝不能退化成 int 0/1。
///
/// 键序：pyatv 走 <c>plistlib.dumps(..., fmt=FMT_BINARY)</c>，而 plistlib 的
/// <c>sort_keys</c> 默认为 True —— 所以它输出的 dict 键是按码点排序的。这里照做
/// （<see cref="StringComparer.Ordinal"/>），让我们的 body 和 pyatv 逐字节可比对。
/// 协议本身不关心键序（修正表 §2.1「键序无所谓」）。
///
/// 不做对象去重。Apple 的 CFBinaryPlistWrite 会把相等的字符串/整数合并成一个对象，
/// 我们不合并 —— 输出略大几十字节，但少一整套等值判断的坑，读取端一视同仁。
/// </summary>
public static class Bplist
{
    private static ReadOnlySpan<byte> Magic => "bplist00"u8;

    private const int TrailerLength = 32;
    private const int MaxDepth = 64;

    // 标记字节的高 4 位 = 类型，低 4 位 = 附加信息（长度/宽度）
    private const byte MarkerFalse = 0x08;
    private const byte MarkerTrue = 0x09;
    private const byte TypeInt = 0x1;
    private const byte TypeReal = 0x2;
    private const byte TypeDate = 0x3;
    private const byte TypeData = 0x4;
    private const byte TypeAsciiString = 0x5;
    private const byte TypeUnicodeString = 0x6;
    private const byte TypeUid = 0x8;
    private const byte TypeArray = 0xA;
    private const byte TypeSet = 0xC;
    private const byte TypeDict = 0xD;

    /// <summary>Core Foundation 纪元（2001-01-01 UTC），date 类型的基准。</summary>
    private static readonly DateTime CoreFoundationEpoch = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // ================================================================== 写

    /// <summary>
    /// 序列化成 <c>bplist00</c>。支持的值类型：<c>string</c>、<c>bool</c>、
    /// 整数（sbyte..ulong）、<c>float</c>/<c>double</c>、<c>byte[]</c>、
    /// <c>IEnumerable&lt;object?&gt;</c>、<c>IReadOnlyDictionary&lt;string, object?&gt;</c>、
    /// <c>null</c>。其余类型抛 <see cref="NotSupportedException"/>。
    /// </summary>
    public static byte[] Write(IReadOnlyDictionary<string, object?> root) => WriteValue(root);

    /// <summary>顶层可以是任意受支持的值，不限于 dict（响应解析的往返测试要用）。</summary>
    public static byte[] WriteValue(object? root)
    {
        var nodes = new List<Node>();
        Flatten(root, nodes, 0);

        int objectRefSize = WidthFor(nodes.Count);

        using var ms = new MemoryStream();
        ms.Write(Magic);

        long[] offsets = new long[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
        {
            offsets[i] = ms.Position;
            WriteNode(ms, nodes[i], objectRefSize);
        }

        long offsetTableStart = ms.Position;
        // offset 宽度由「偏移表自身的起始位置」决定 —— 也就是最大的那个偏移值再大不过它。
        int offsetIntSize = WidthFor(offsetTableStart);
        foreach (long offset in offsets)
            WriteBigEndian(ms, (ulong)offset, offsetIntSize);

        Span<byte> trailer = stackalloc byte[TrailerLength];
        trailer.Clear();
        trailer[6] = (byte)offsetIntSize;
        trailer[7] = (byte)objectRefSize;
        BinaryPrimitives.WriteUInt64BigEndian(trailer[8..], (ulong)nodes.Count);
        BinaryPrimitives.WriteUInt64BigEndian(trailer[16..], 0UL); // 顶层对象恒为 0 号
        BinaryPrimitives.WriteUInt64BigEndian(trailer[24..], (ulong)offsetTableStart);
        ms.Write(trailer);

        return ms.ToArray();
    }

    /// <summary>一个待写出的对象。容器只记子对象的编号，值本身在 <see cref="Payload"/>。</summary>
    private readonly struct Node(object? payload, int[]? keyRefs, int[]? valueRefs)
    {
        public object? Payload { get; } = payload;
        public int[]? KeyRefs { get; } = keyRefs;
        public int[]? ValueRefs { get; } = valueRefs;
    }

    /// <summary>
    /// 深度优先展平成对象表并返回本节点的编号。顶层第一个被展平，所以编号恒为 0。
    /// 不查重（见类注释），因此没有引用相等/值相等的歧义。
    /// </summary>
    private static int Flatten(object? value, List<Node> nodes, int depth)
    {
        if (depth > MaxDepth)
            throw new BplistException(Msg.T($"对象嵌套超过 {MaxDepth} 层，多半是自引用的环", $"Objects nested deeper than {MaxDepth} levels, probably a cycle"));

        switch (value)
        {
            case IReadOnlyDictionary<string, object?> dict:
            {
                int index = nodes.Count;
                nodes.Add(default); // 占位，子对象编号要排在自己后面
                // 与 plistlib 的 sort_keys=True 对齐
                string[] keys = [.. dict.Keys.OrderBy(k => k, StringComparer.Ordinal)];
                int[] keyRefs = new int[keys.Length];
                int[] valueRefs = new int[keys.Length];
                for (int i = 0; i < keys.Length; i++) keyRefs[i] = Flatten(keys[i], nodes, depth + 1);
                for (int i = 0; i < keys.Length; i++) valueRefs[i] = Flatten(dict[keys[i]], nodes, depth + 1);
                nodes[index] = new Node(DictMarker.Instance, keyRefs, valueRefs);
                return index;
            }

            case IDictionary<string, object?> mutableDict:
                return Flatten(new Dictionary<string, object?>(mutableDict), nodes, depth);

            case string or byte[]:
                nodes.Add(new Node(value, null, null));
                return nodes.Count - 1;

            case System.Collections.IEnumerable enumerable and not string:
            {
                int index = nodes.Count;
                nodes.Add(default);
                var items = new List<object?>();
                foreach (object? item in enumerable) items.Add(item);
                int[] refs = new int[items.Count];
                for (int i = 0; i < items.Count; i++) refs[i] = Flatten(items[i], nodes, depth + 1);
                nodes[index] = new Node(ArrayMarker.Instance, null, refs);
                return index;
            }

            default:
                nodes.Add(new Node(value, null, null));
                return nodes.Count - 1;
        }
    }

    private sealed class DictMarker { public static readonly DictMarker Instance = new(); }
    private sealed class ArrayMarker { public static readonly ArrayMarker Instance = new(); }

    private static void WriteNode(Stream s, Node node, int objectRefSize)
    {
        switch (node.Payload)
        {
            case null:
                s.WriteByte(0x00); // null 标记
                break;

            case bool b:
                // 必须是 0x08/0x09 —— 退化成整数 0/1 会让 HomePod 拒绝 SETUP（修正表 §E1）
                s.WriteByte(b ? MarkerTrue : MarkerFalse);
                break;

            case string str:
                WriteString(s, str);
                break;

            case byte[] data:
                WriteMarkerWithLength(s, TypeData, data.Length);
                s.Write(data);
                break;

            case float f:
                s.WriteByte((TypeReal << 4) | 2);
                WriteBigEndian(s, BitConverter.SingleToUInt32Bits(f), 4);
                break;

            case double d:
                s.WriteByte((TypeReal << 4) | 3);
                WriteBigEndian(s, BitConverter.DoubleToUInt64Bits(d), 8);
                break;

            case DateTime dt:
                s.WriteByte((TypeDate << 4) | 3);
                WriteBigEndian(s, BitConverter.DoubleToUInt64Bits(
                    (dt.ToUniversalTime() - CoreFoundationEpoch).TotalSeconds), 8);
                break;

            case DictMarker:
            {
                int[] keys = node.KeyRefs!;
                int[] values = node.ValueRefs!;
                WriteMarkerWithLength(s, TypeDict, keys.Length);
                foreach (int r in keys) WriteBigEndian(s, (ulong)r, objectRefSize);
                foreach (int r in values) WriteBigEndian(s, (ulong)r, objectRefSize);
                break;
            }

            case ArrayMarker:
            {
                int[] items = node.ValueRefs!;
                WriteMarkerWithLength(s, TypeArray, items.Length);
                foreach (int r in items) WriteBigEndian(s, (ulong)r, objectRefSize);
                break;
            }

            default:
                WriteInteger(s, node.Payload);
                break;
        }
    }

    /// <summary>
    /// 整数。编码规则照抄 plistlib：非负按 1/2/4/8 最小宽度，
    /// 负数固定 8 字节补码（<c>0x13</c>），≥2^63 用 16 字节（<c>0x14</c>）。
    /// </summary>
    private static void WriteInteger(Stream s, object? value)
    {
        long signed;
        switch (value)
        {
            case ulong u when u > long.MaxValue:
                s.WriteByte((TypeInt << 4) | 4);
                WriteBigEndian(s, 0UL, 8);
                WriteBigEndian(s, u, 8);
                return;
            case sbyte v: signed = v; break;
            case byte v: signed = v; break;
            case short v: signed = v; break;
            case ushort v: signed = v; break;
            case int v: signed = v; break;
            case uint v: signed = v; break;
            case long v: signed = v; break;
            case ulong v: signed = (long)v; break;
            default:
                throw new NotSupportedException(
                    Msg.T($"bplist 不支持写出类型 {value?.GetType().FullName ?? "null"}", $"bplist cannot write type {value?.GetType().FullName ?? "null"}"));
        }

        if (signed < 0)
        {
            s.WriteByte((TypeInt << 4) | 3);
            WriteBigEndian(s, (ulong)signed, 8);
        }
        else if (signed < 1L << 8) { s.WriteByte((TypeInt << 4) | 0); WriteBigEndian(s, (ulong)signed, 1); }
        else if (signed < 1L << 16) { s.WriteByte((TypeInt << 4) | 1); WriteBigEndian(s, (ulong)signed, 2); }
        else if (signed < 1L << 32) { s.WriteByte((TypeInt << 4) | 2); WriteBigEndian(s, (ulong)signed, 4); }
        else { s.WriteByte((TypeInt << 4) | 3); WriteBigEndian(s, (ulong)signed, 8); }
    }

    private static void WriteString(Stream s, string str)
    {
        bool ascii = true;
        foreach (char c in str)
        {
            if (c > 0x7F) { ascii = false; break; }
        }

        if (ascii)
        {
            WriteMarkerWithLength(s, TypeAsciiString, str.Length);
            Span<byte> buf = str.Length <= 256 ? stackalloc byte[str.Length] : new byte[str.Length];
            for (int i = 0; i < str.Length; i++) buf[i] = (byte)str[i];
            s.Write(buf);
        }
        else
        {
            // 长度是 UTF-16 **代码单元**个数，不是字符数也不是字节数
            byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(str);
            WriteMarkerWithLength(s, TypeUnicodeString, utf16.Length / 2);
            s.Write(utf16);
        }
    }

    /// <summary>低 4 位放长度；≥15 时低 4 位填 0xF，紧跟一个 int 对象给真实长度。</summary>
    private static void WriteMarkerWithLength(Stream s, byte type, int length)
    {
        if (length < 0x0F)
        {
            s.WriteByte((byte)((type << 4) | length));
        }
        else
        {
            s.WriteByte((byte)((type << 4) | 0x0F));
            WriteInteger(s, (long)length);
        }
    }

    private static void WriteBigEndian(Stream s, ulong value, int width)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(buf, value);
        s.Write(buf[(8 - width)..]);
    }

    /// <summary>objectRef / offset 的字节宽度：1、2、4、8（与 CFBinaryPlistWrite 一致）。</summary>
    private static int WidthFor(long count)
    {
        if (count < 1L << 8) return 1;
        if (count < 1L << 16) return 2;
        if (count < 1L << 32) return 4;
        return 8;
    }

    // ================================================================== 读

    /// <summary>解析 <c>bplist00</c>，顶层必须是 dict（SETUP 响应都是）。</summary>
    public static Dictionary<string, object?> Read(ReadOnlySpan<byte> bytes) =>
        ReadValue(bytes) as Dictionary<string, object?>
        ?? throw new BplistException(Msg.T("bplist 顶层不是 dict", "The bplist root is not a dict"));

    /// <summary>解析任意顶层类型。</summary>
    public static object? ReadValue(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Magic.Length + TrailerLength)
            throw new BplistException(Msg.T($"bplist 太短：{bytes.Length} 字节", $"The bplist is too short: {bytes.Length} bytes"));
        if (!bytes[..Magic.Length].SequenceEqual(Magic))
            throw new BplistException(Msg.T("bplist 魔数不是 bplist00", "The bplist magic is not bplist00"));

        ReadOnlySpan<byte> trailer = bytes[^TrailerLength..];
        int offsetIntSize = trailer[6];
        int objectRefSize = trailer[7];
        ulong numObjects = BinaryPrimitives.ReadUInt64BigEndian(trailer[8..]);
        ulong topObject = BinaryPrimitives.ReadUInt64BigEndian(trailer[16..]);
        ulong offsetTableStart = BinaryPrimitives.ReadUInt64BigEndian(trailer[24..]);

        if (offsetIntSize is < 1 or > 8) throw new BplistException(Msg.T($"非法的 offset 宽度 {offsetIntSize}", $"Invalid offset size {offsetIntSize}"));
        if (objectRefSize is < 1 or > 8) throw new BplistException(Msg.T($"非法的 objectRef 宽度 {objectRefSize}", $"Invalid objectRef size {objectRefSize}"));
        if (numObjects > int.MaxValue) throw new BplistException(Msg.T("对象数超出可处理范围", "Too many objects"));
        if (topObject >= numObjects) throw new BplistException(Msg.T("trailer 里的顶层对象编号越界", "The root object index in the trailer is out of range"));

        long tableBytes = (long)numObjects * offsetIntSize;
        if (offsetTableStart + (ulong)tableBytes > (ulong)(bytes.Length - TrailerLength))
            throw new BplistException(Msg.T("偏移表越界", "The offset table is out of range"));

        long[] offsets = new long[(int)numObjects];
        for (int i = 0; i < offsets.Length; i++)
        {
            offsets[i] = (long)ReadBigEndian(
                bytes.Slice((int)offsetTableStart + i * offsetIntSize, offsetIntSize));
            if (offsets[i] < 0 || offsets[i] >= bytes.Length)
                throw new BplistException(Msg.T($"第 {i} 号对象的偏移 {offsets[i]} 越界", $"Offset {offsets[i]} of object {i} is out of range"));
        }

        var reader = new Reader(bytes, offsets, objectRefSize);
        return reader.ReadObject((int)topObject, 0);
    }

    private readonly ref struct Reader(ReadOnlySpan<byte> data, long[] offsets, int objectRefSize)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private readonly long[] _offsets = offsets;
        private readonly int _refSize = objectRefSize;

        public object? ReadObject(int index, int depth)
        {
            if (depth > MaxDepth) throw new BplistException(Msg.T("对象嵌套过深，多半是环", "Objects nested too deeply, probably a cycle"));
            if ((uint)index >= _offsets.Length) throw new BplistException(Msg.T($"对象编号 {index} 越界", $"Object index {index} is out of range"));

            int pos = (int)_offsets[index];
            byte marker = _data[pos];
            byte type = (byte)(marker >> 4);
            int info = marker & 0x0F;
            pos++;

            switch (type)
            {
                case 0x0:
                    return info switch
                    {
                        0x0 => null,
                        0x8 => false,
                        0x9 => true,
                        0xF => null, // fill，按 null 处理
                        _ => throw new BplistException(Msg.T($"未知的简单标记 0x{marker:X2}", $"Unknown simple marker 0x{marker:X2}")),
                    };

                case TypeInt:
                {
                    int size = 1 << info;
                    ReadOnlySpan<byte> raw = _data.Slice(pos, size);
                    // 与 plistlib 一致：≥8 字节按有符号解释，1/2/4 字节按无符号
                    if (size >= 8)
                    {
                        // 16 字节整数取低 8 字节（AirPlay 用不到超过 u64 的值）
                        ReadOnlySpan<byte> low = raw[^8..];
                        return BinaryPrimitives.ReadInt64BigEndian(low);
                    }
                    return (long)ReadBigEndian(raw);
                }

                case TypeReal:
                {
                    int size = 1 << info;
                    return size switch
                    {
                        4 => (double)BitConverter.UInt32BitsToSingle(
                            BinaryPrimitives.ReadUInt32BigEndian(_data.Slice(pos, 4))),
                        8 => BitConverter.UInt64BitsToDouble(
                            BinaryPrimitives.ReadUInt64BigEndian(_data.Slice(pos, 8))),
                        _ => throw new BplistException(Msg.T($"real 的宽度 {size} 不支持", $"Unsupported real size {size}")),
                    };
                }

                case TypeDate:
                {
                    double seconds = BitConverter.UInt64BitsToDouble(
                        BinaryPrimitives.ReadUInt64BigEndian(_data.Slice(pos, 8)));
                    return CoreFoundationEpoch.AddSeconds(seconds);
                }

                case TypeData:
                {
                    int length = ReadLength(info, ref pos);
                    return _data.Slice(pos, length).ToArray();
                }

                case TypeAsciiString:
                {
                    int length = ReadLength(info, ref pos);
                    return Encoding.ASCII.GetString(_data.Slice(pos, length));
                }

                case TypeUnicodeString:
                {
                    int units = ReadLength(info, ref pos);
                    return Encoding.BigEndianUnicode.GetString(_data.Slice(pos, units * 2));
                }

                case TypeUid:
                {
                    // UID 的低 4 位是「字节数 − 1」，AirPlay 用不到，按整数返回不致于炸
                    int size = info + 1;
                    return (long)ReadBigEndian(_data.Slice(pos, size));
                }

                case TypeArray:
                case TypeSet:
                {
                    int count = ReadLength(info, ref pos);
                    var list = new List<object?>(count);
                    for (int i = 0; i < count; i++)
                    {
                        int reference = (int)ReadBigEndian(_data.Slice(pos + i * _refSize, _refSize));
                        list.Add(ReadObject(reference, depth + 1));
                    }
                    return list;
                }

                case TypeDict:
                {
                    int count = ReadLength(info, ref pos);
                    var dict = new Dictionary<string, object?>(count);
                    for (int i = 0; i < count; i++)
                    {
                        int keyRef = (int)ReadBigEndian(_data.Slice(pos + i * _refSize, _refSize));
                        int valueRef = (int)ReadBigEndian(
                            _data.Slice(pos + (count + i) * _refSize, _refSize));
                        if (ReadObject(keyRef, depth + 1) is not string key)
                            throw new BplistException(Msg.T("dict 的键不是字符串", "A dict key is not a string"));
                        dict[key] = ReadObject(valueRef, depth + 1);
                    }
                    return dict;
                }

                default:
                    throw new BplistException(Msg.T($"未知的对象类型 0x{type:X1}（标记 0x{marker:X2}）", $"Unknown object type 0x{type:X1} (marker 0x{marker:X2})"));
            }
        }

        /// <summary>低 4 位是长度；等于 0xF 时后面跟一个 int 对象（标记 0x1n）给真实长度。</summary>
        private int ReadLength(int info, ref int pos)
        {
            if (info != 0x0F) return info;

            byte lengthMarker = _data[pos];
            if ((lengthMarker >> 4) != TypeInt)
                throw new BplistException(Msg.T($"长度前缀不是整数对象（标记 0x{lengthMarker:X2}）", $"The length prefix is not an integer object (marker 0x{lengthMarker:X2})"));
            int size = 1 << (lengthMarker & 0x0F);
            pos++;
            long length = (long)ReadBigEndian(_data.Slice(pos, size));
            pos += size;
            if (length is < 0 or > int.MaxValue) throw new BplistException(Msg.T($"非法长度 {length}", $"Invalid length {length}"));
            return (int)length;
        }
    }

    private static ulong ReadBigEndian(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        foreach (byte b in bytes) value = (value << 8) | b;
        return value;
    }

    // ================================================================== 取值辅助

    /// <summary>bplist 的整数一律读成 <c>long</c>；端口号之类要 int 的地方走这里。</summary>
    public static int GetInt32(this IReadOnlyDictionary<string, object?> dict, string key) =>
        dict.TryGetValue(key, out object? v) && v is long l && l is >= int.MinValue and <= int.MaxValue
            ? (int)l
            : throw new BplistException(Msg.T($"bplist 里缺少整数字段 \"{key}\"", $"The bplist lacks the integer field \"{key}\""));

    /// <summary>缺字段或类型不对时返回默认值（<c>eventPort</c> 在 pyatv 里就是这么兜底的）。</summary>
    public static int GetInt32OrDefault(this IReadOnlyDictionary<string, object?> dict, string key, int fallback) =>
        dict.TryGetValue(key, out object? v) && v is long l && l is >= int.MinValue and <= int.MaxValue
            ? (int)l
            : fallback;

    /// <summary><c>initialVolume</c> 是 real（dBFS，不是百分比 —— 修正表 §H3）。</summary>
    public static double? GetDoubleOrNull(this IReadOnlyDictionary<string, object?> dict, string key) =>
        dict.TryGetValue(key, out object? v)
            ? v switch { double d => d, long l => l, _ => null }
            : null;
}

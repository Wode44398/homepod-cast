using System.Buffers.Binary;

namespace HomePodCast.Core.Crypto;

/// <summary>HAP TLV8 的类型码（规格 §2.2）。</summary>
public static class TlvType
{
    public const byte Method = 0x00;
    public const byte Identifier = 0x01;
    public const byte Salt = 0x02;
    public const byte PublicKey = 0x03;
    public const byte Proof = 0x04;
    public const byte EncryptedData = 0x05;
    public const byte SeqNo = 0x06;
    public const byte Error = 0x07;
    public const byte BackOff = 0x08;
    public const byte Certificate = 0x09;
    public const byte Signature = 0x0A;
    public const byte Permissions = 0x0B;
    public const byte FragmentData = 0x0C;
    public const byte FragmentLast = 0x0D;
    public const byte Name = 0x11;
    public const byte Flags = 0x13;
}

/// <summary>HAP 配对里 Error(0x07) 的取值。</summary>
public enum TlvError : byte
{
    Unknown = 0x01,
    Authentication = 0x02,
    Backoff = 0x03,
    MaxPeers = 0x04,
    MaxTries = 0x05,
    Unavailable = 0x06,
    Busy = 0x07,
}

/// <summary>
/// TLV8 编解码（规格 §2.2）。
///
/// 线格式 <c>type(1B) ‖ length(1B) ‖ value</c>；单条 value 超过 255 字节时拆成若干
/// ≤255B 的**同类型连续**条目，解码时把连续同类型条目拼回一条。
/// SRP 的 PublicKey 是 384 字节，必然触发分片 —— 这段逻辑写错就永远配不上对。
/// </summary>
public static class Tlv8
{
    private const int MaxEntryLength = 255;

    public static byte[] Encode(params (byte Type, byte[] Value)[] entries) =>
        Encode((IEnumerable<(byte, byte[])>)entries);

    public static byte[] Encode(IEnumerable<(byte Type, byte[] Value)> entries)
    {
        using var ms = new MemoryStream();
        foreach ((byte type, byte[] value) in entries)
        {
            if (value.Length == 0)
            {
                ms.WriteByte(type);
                ms.WriteByte(0);
                continue;
            }

            int offset = 0;
            while (offset < value.Length)
            {
                int chunk = Math.Min(MaxEntryLength, value.Length - offset);
                ms.WriteByte(type);
                ms.WriteByte((byte)chunk);
                ms.Write(value, offset, chunk);
                offset += chunk;
            }
        }
        return ms.ToArray();
    }

    /// <summary>单字节值的快捷构造（SeqNo / Method / Flags 常用）。</summary>
    public static (byte Type, byte[] Value) Byte(byte type, byte value) => (type, [value]);

    /// <summary>Flags 是小端 u32，且要去掉高位的零字节（HAP 的紧凑整数约定）。</summary>
    public static (byte Type, byte[] Value) UInt32Le(byte type, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        int length = 4;
        while (length > 1 && buf[length - 1] == 0) length--;
        return (type, buf[..length].ToArray());
    }

    /// <summary>解码；连续的同类型条目会被拼接还原成一条。</summary>
    public static Dictionary<byte, byte[]> Decode(ReadOnlySpan<byte> data)
    {
        var result = new Dictionary<byte, byte[]>();
        int offset = 0;
        int lastType = -1;

        while (offset < data.Length)
        {
            if (offset + 2 > data.Length)
                throw new FormatException(Msg.T($"TLV8 头在偏移 {offset} 处被截断", $"TLV8 header truncated at offset {offset}"));

            byte type = data[offset];
            int length = data[offset + 1];
            if (offset + 2 + length > data.Length)
                throw new FormatException(Msg.T($"TLV8 值在偏移 {offset} 处被截断（声明 {length} 字节）", $"TLV8 value truncated at offset {offset} ({length} bytes declared)"));

            byte[] value = data.Slice(offset + 2, length).ToArray();

            if (type == lastType && result.TryGetValue(type, out byte[]? existing))
            {
                byte[] merged = new byte[existing.Length + value.Length];
                existing.CopyTo(merged, 0);
                value.CopyTo(merged, existing.Length);
                result[type] = merged;
            }
            else
            {
                result[type] = value;
            }

            lastType = type;
            offset += 2 + length;
        }

        return result;
    }

    /// <summary>取出 Error 条目（没有则 null）。</summary>
    public static TlvError? GetError(this Dictionary<byte, byte[]> tlv) =>
        tlv.TryGetValue(TlvType.Error, out byte[]? e) && e.Length > 0 ? (TlvError)e[0] : null;

    public static byte[] Require(this Dictionary<byte, byte[]> tlv, byte type, string what) =>
        tlv.TryGetValue(type, out byte[]? v)
            ? v
            : throw new InvalidOperationException(Msg.T($"配对响应缺少 {what}（TLV 0x{type:X2}）", $"The pairing response lacks {what} (TLV 0x{type:X2})"));
}

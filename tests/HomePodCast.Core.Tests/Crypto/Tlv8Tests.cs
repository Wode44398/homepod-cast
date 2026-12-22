using HomePodCast.Core.Crypto;

namespace HomePodCast.Core.Tests.Crypto;

public class Tlv8Tests
{
    [Fact]
    public void Encode_SimpleEntries()
    {
        byte[] encoded = Tlv8.Encode(
            Tlv8.Byte(TlvType.Method, 0x00),
            Tlv8.Byte(TlvType.SeqNo, 0x01),
            Tlv8.Byte(TlvType.Flags, 0x10));

        Assert.Equal(Convert.FromHexString("000100" + "060101" + "130110"), encoded);
    }

    [Fact]
    public void Encode_EmptyValue_YieldsZeroLength()
    {
        Assert.Equal(new byte[] { 0x01, 0x00 }, Tlv8.Encode((TlvType.Identifier, [])));
    }

    /// <summary>255 字节正好一条；256 字节必须拆成 255 + 1 两条同类型条目。</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(254, 1)]
    [InlineData(255, 1)]
    [InlineData(256, 2)]
    [InlineData(510, 2)]
    [InlineData(511, 3)]
    [InlineData(384, 2)]   // SRP 的公钥 A/B 就是这个长度，必然分片
    public void Encode_FragmentsAt255(int valueLength, int expectedEntries)
    {
        byte[] value = Enumerable.Range(0, valueLength).Select(i => (byte)i).ToArray();
        byte[] encoded = Tlv8.Encode((TlvType.PublicKey, value));

        Assert.Equal(valueLength + expectedEntries * 2, encoded.Length);

        // 每条的头都必须是同一个 type
        int offset = 0, entries = 0;
        while (offset < encoded.Length)
        {
            Assert.Equal(TlvType.PublicKey, encoded[offset]);
            offset += 2 + encoded[offset + 1];
            entries++;
        }
        Assert.Equal(expectedEntries, entries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(384)]
    [InlineData(1000)]
    public void RoundTrip_ReassemblesFragments(int valueLength)
    {
        byte[] value = Enumerable.Range(0, valueLength).Select(i => (byte)(i * 7)).ToArray();
        var decoded = Tlv8.Decode(Tlv8.Encode((TlvType.PublicKey, value)));

        Assert.Equal(value, decoded[TlvType.PublicKey]);
    }

    [Fact]
    public void Decode_MultipleTypes_KeepsThemSeparate()
    {
        byte[] salt = Enumerable.Repeat((byte)0xAA, 16).ToArray();
        byte[] publicKey = Enumerable.Repeat((byte)0xBB, 384).ToArray();

        var decoded = Tlv8.Decode(Tlv8.Encode(
            Tlv8.Byte(TlvType.SeqNo, 0x02),
            (TlvType.Salt, salt),
            (TlvType.PublicKey, publicKey)));

        Assert.Equal(3, decoded.Count);
        Assert.Equal([0x02], decoded[TlvType.SeqNo]);
        Assert.Equal(salt, decoded[TlvType.Salt]);
        Assert.Equal(publicKey, decoded[TlvType.PublicKey]);
    }

    /// <summary>
    /// 只有**相邻**的同类型条目才拼接。中间夹了别的类型说明是两条独立记录，
    /// 拼起来就毁了（HAP 用这个规则区分分片与重复字段）。
    /// </summary>
    [Fact]
    public void Decode_NonAdjacentSameType_DoesNotConcatenate()
    {
        byte[] wire = [
            TlvType.Identifier, 0x02, 0xAA, 0xBB,
            TlvType.SeqNo,      0x01, 0x03,
            TlvType.Identifier, 0x02, 0xCC, 0xDD,
        ];

        var decoded = Tlv8.Decode(wire);
        Assert.Equal([0xCC, 0xDD], decoded[TlvType.Identifier]); // 后者覆盖前者，不拼接
    }

    [Fact]
    public void Decode_Truncated_Throws()
    {
        Assert.Throws<FormatException>(() => Tlv8.Decode([TlvType.Salt]));
        Assert.Throws<FormatException>(() => Tlv8.Decode([TlvType.Salt, 0x04, 0x01, 0x02]));
    }

    [Fact]
    public void GetError_DecodesKnownCodes()
    {
        Assert.Equal(TlvError.Authentication,
            Tlv8.Decode(Tlv8.Encode(Tlv8.Byte(TlvType.Error, 0x02))).GetError());
        Assert.Equal(TlvError.Backoff,
            Tlv8.Decode(Tlv8.Encode(Tlv8.Byte(TlvType.Error, 0x03))).GetError());
        Assert.Null(Tlv8.Decode(Tlv8.Encode(Tlv8.Byte(TlvType.SeqNo, 0x02))).GetError());
    }

    [Fact]
    public void UInt32Le_TrimsTrailingZeroBytes()
    {
        // HAP 的紧凑整数：0x10 编成 1 个字节而不是 4 个
        Assert.Equal(new byte[] { TlvType.Flags, 0x01, 0x10 }, Tlv8.Encode(Tlv8.UInt32Le(TlvType.Flags, 0x10)));
        Assert.Equal(new byte[] { TlvType.Flags, 0x02, 0x00, 0x01 }, Tlv8.Encode(Tlv8.UInt32Le(TlvType.Flags, 0x100)));
        Assert.Equal(new byte[] { TlvType.Flags, 0x01, 0x00 }, Tlv8.Encode(Tlv8.UInt32Le(TlvType.Flags, 0)));
    }

    [Fact]
    public void TypeCodes_MatchSpec()
    {
        Assert.Equal(0x00, TlvType.Method);
        Assert.Equal(0x02, TlvType.Salt);
        Assert.Equal(0x03, TlvType.PublicKey);
        Assert.Equal(0x04, TlvType.Proof);
        Assert.Equal(0x06, TlvType.SeqNo);
        Assert.Equal(0x07, TlvType.Error);
        Assert.Equal(0x13, TlvType.Flags);
    }
}

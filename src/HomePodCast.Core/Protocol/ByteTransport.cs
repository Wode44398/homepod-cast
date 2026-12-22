namespace HomePodCast.Core.Protocol;

/// <summary>
/// 字节收发抽象。同一条 TCP 在配对前是明文、配对后是 HAP 封帧，
/// RTSP 客户端只认这个接口，中途换实现即可（§A8）。
/// </summary>
public interface IByteTransport
{
    void Write(ReadOnlySpan<byte> bytes);

    /// <summary>读满 <paramref name="count"/> 字节，不够就抛 <see cref="EndOfStreamException"/>。</summary>
    byte[] ReadExactly(int count);
}

/// <summary>明文传输（配对阶段与 <c>GET /info</c>）。</summary>
public sealed class PlainTransport(Stream input, Stream output) : IByteTransport
{
    public void Write(ReadOnlySpan<byte> bytes)
    {
        output.Write(bytes);
        output.Flush();
    }

    public byte[] ReadExactly(int count)
    {
        byte[] buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = input.Read(buffer, offset, count - offset);
            if (read <= 0)
                throw new EndOfStreamException(Msg.T($"连接在读到 {offset}/{count} 字节时断开", $"The connection closed after {offset}/{count} bytes"));
            offset += read;
        }
        return buffer;
    }
}

/// <summary>HAP 封帧传输（配对完成后）。</summary>
public sealed class HapTransport(HapSession session) : IByteTransport
{
    public HapSession Session { get; } = session;

    public void Write(ReadOnlySpan<byte> bytes) => Session.Write(bytes);

    public byte[] ReadExactly(int count) => Session.ReadExactly(count);
}

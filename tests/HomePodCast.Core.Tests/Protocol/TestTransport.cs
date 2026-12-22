using System.Text;
using HomePodCast.Core.Protocol;

namespace HomePodCast.Core.Tests.Protocol;

/// <summary>
/// 内存里的假传输：写进去的东西记下来给断言看，读出来的是事先排好的脚本。
/// 让 RTSP / 配对的报文能被逐字符检查，不用起 socket。
/// </summary>
internal sealed class TestTransport : IByteTransport
{
    private readonly MemoryStream _written = new();
    private readonly MemoryStream _toRead = new();

    public string WrittenText => Encoding.ASCII.GetString(_written.ToArray());

    public byte[] WrittenBytes => _written.ToArray();

    /// <summary>把一条待读的报文排进队列。</summary>
    public TestTransport Enqueue(byte[] data)
    {
        long position = _toRead.Position;
        _toRead.Position = _toRead.Length;
        _toRead.Write(data);
        _toRead.Position = position;
        return this;
    }

    public TestTransport EnqueueResponse(
        string protocol, int status, string reason,
        IEnumerable<KeyValuePair<string, string>>? headers = null, byte[]? body = null)
    {
        var h = new HttpHeaders();
        if (headers is not null)
            foreach (var (name, value) in headers) h.Add(name, value);
        if (body is { Length: > 0 }) h.Add("Content-Length", body.Length.ToString());
        return Enqueue(HttpSerializer.SerializeResponse(protocol, status, reason, h, body));
    }

    public void Write(ReadOnlySpan<byte> bytes) => _written.Write(bytes);

    public byte[] ReadExactly(int count)
    {
        byte[] buffer = new byte[count];
        int read = _toRead.Read(buffer, 0, count);
        if (read < count) throw new EndOfStreamException($"脚本用完了：想要 {count}，只有 {read}");
        return buffer;
    }

    public void ClearWritten()
    {
        _written.SetLength(0);
        _written.Position = 0;
    }
}

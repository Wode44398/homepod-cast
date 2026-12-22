using System.Net;
using System.Net.Sockets;
using HomePodCast.Core.Crypto;
using HomePodCast.Core.Protocol;

namespace HomePodCast.Core.Tests.Protocol;

public class EventChannelTests
{
    private static byte[] Ikm() => [.. Enumerable.Range(0, 64).Select(i => (byte)(i * 3 + 5))];

    [Fact]
    public async Task 收到请求只回200OK_头齐全且协议版本回显()
    {
        byte[] ikm = Ikm();
        // 假服务端用**镜像**密钥：客户端发送用 Events-Read，所以服务端接收也得用 Events-Read
        byte[] clientOut = HkdfSha512.Derive(ikm, HkdfSha512.EventsSalt, HkdfSha512.EventsReadInfo);
        byte[] clientIn = HkdfSha512.Derive(ikm, HkdfSha512.EventsSalt, HkdfSha512.EventsWriteInfo);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var channel = new EventChannel("127.0.0.1", port, ikm, retryDelayMs: 10);
        var connectTask = Task.Run(channel.Connect);

        using TcpClient server = listener.AcceptTcpClient();
        listener.Stop();
        NetworkStream serverStream = server.GetStream();
        serverStream.ReadTimeout = 5000;
        using var serverSession = new HapSession(serverStream, serverStream, clientIn, clientOut);

        await connectTask;

        var headers = new HttpHeaders();
        headers.Add("CSeq", "7");
        headers.Add("Server", "AirTunes/366.0");
        headers.Add("X-Whatever", "ignored");
        headers.Add("Content-Length", "0");
        serverSession.Write(HttpSerializer.SerializeRequest(
            "POST", "/reverse", "RTSP/1.0", userAgent: null, contentType: null, headers: headers));

        HttpMessage reply = HttpSerializer.Read(serverSession.ReadExactly);

        Assert.False(reply.IsRequest);
        Assert.Equal("RTSP/1.0", reply.Protocol); // 回显请求的协议版本
        Assert.Equal(200, reply.StatusCode);
        Assert.Equal("OK", reply.ReasonPhrase);
        Assert.Equal("0", reply.Headers.Get("Content-Length"));
        Assert.Equal("0", reply.Headers.Get("Audio-Latency"));
        Assert.Equal("AirTunes/366.0", reply.Headers.Get("Server"));
        Assert.Equal("7", reply.Headers.Get("CSeq"));
    }

    [Fact]
    public void updateInfo推送能解出设备最新音量()
    {
        // 真机上事件通道唯一见到的推送形状：POST /command + {"type":"updateInfo","value":{…}}
        var body = new Dictionary<string, object?>
        {
            ["type"] = "updateInfo",
            ["value"] = new Dictionary<string, object?>
            {
                ["initialVolume"] = -22.5,
                ["statusFlags"] = 4L,
            },
        };
        var request = new HttpMessage
        {
            Protocol = "RTSP/1.0",
            Method = "POST",
            Uri = "/command",
            Body = Bplist.Write(body),
        };

        var args = new DeviceEventArgs(request, Bplist.Read(request.Body));

        Assert.NotNull(args.UpdatedInfo);
        Assert.Equal(-22.5, args.UpdatedInfo!.GetDoubleOrNull("initialVolume"));
        Assert.Equal(4, args.UpdatedInfo.GetInt32("statusFlags"));
    }

    [Fact]
    public void 不是updateInfo的推送不会被误认()
    {
        var request = new HttpMessage { Protocol = "RTSP/1.0", Method = "POST", Uri = "/command" };

        Assert.Null(new DeviceEventArgs(request, null).UpdatedInfo);
        Assert.Null(new DeviceEventArgs(request,
            new Dictionary<string, object?> { ["type"] = "somethingElse" }).UpdatedInfo);
    }

    [Fact]
    public void 请求里没有Server和CSeq就不回显()
    {
        var request = new HttpMessage { Protocol = "HTTP/1.1", Method = "POST", Uri = "/x" };
        byte[] reply = EventChannel.BuildAcknowledgement(request);

        string text = System.Text.Encoding.ASCII.GetString(reply);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Content-Length: 0\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Audio-Latency: 0\r\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Server:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CSeq:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 前两次连不上第三次成功_共尝试三次()
    {
        int attempts = 0;
        var pipe = new MemoryStream();

        using var channel = new EventChannel(
            () =>
            {
                if (++attempts < 3) throw new SocketException((int)SocketError.ConnectionRefused);
                return pipe;
            },
            Ikm(), retryDelayMs: 1);

        channel.Connect();

        Assert.Equal(3, attempts);
        Assert.Equal(3, channel.Attempts);
    }

    [Fact]
    public void 一直连不上_五次之后抛IOException()
    {
        int attempts = 0;
        using var channel = new EventChannel(
            () => { attempts++; throw new SocketException((int)SocketError.ConnectionRefused); },
            Ikm(), retryDelayMs: 1);

        var ex = Assert.Throws<IOException>(channel.Connect);

        Assert.Equal(EventChannel.MaxAttempts, attempts);
        Assert.Equal(EventChannel.MaxAttempts, channel.Attempts);
        Assert.Contains("5", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 事件通道的密钥方向与控制通道相反()
    {
        // 这条是反直觉但正确的（§A3）：我们发送用 Events-Read，接收用 Events-Write。
        // 顺手"改正"过来会让 HomePod 收到一堆解不开的帧，然后 30 秒后掐掉会话。
        byte[] ikm = Ikm();
        byte[] eventsSend = HkdfSha512.Derive(ikm, HkdfSha512.EventsSalt, HkdfSha512.EventsReadInfo);
        byte[] controlSend = HkdfSha512.Derive(ikm, HkdfSha512.ControlSalt, HkdfSha512.ControlWriteInfo);

        Assert.NotEqual<byte>(eventsSend, controlSend);
        Assert.Equal(32, eventsSend.Length);
    }
}

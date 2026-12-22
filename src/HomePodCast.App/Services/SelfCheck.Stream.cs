using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HomePodCast.App.Contracts;

namespace HomePodCast.App.Services;

internal static partial class SelfCheck
{
    /// <summary>
    /// 建会话的途中又来了一次用户操作（切档、停止推流）：旧的那次会让路，但<b>必须有人接着建</b>。
    ///
    /// 出过的事：推流中切延迟档，重建会话的那一秒里又来一次操作，握手成功的会话被丢掉，
    /// 之后没有任何人再建 —— 没声音，界面停在「正在配对」。日志里的样子是「RECORD 完成」后面没有「已连接」。
    ///
    /// 这里用真的控制器去连一个「一接上就挂断」的本机端口（不碰任何真设备、不开采集）：
    /// 每次握手立刻失败、进 1 秒退避；在退避里插进别的操作，看重连有没有人接着做。
    /// </summary>
    private static void CheckStreamControllerResume()
    {
        var lines = new List<string>();
        void Log(string s) { lock (lines) lines.Add(s); }
        int Failures() { lock (lines) return lines.Count(l => l.StartsWith("连接失败", StringComparison.Ordinal)); }
        static bool WaitFor(Func<bool> cond, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(15); }
            return cond();
        }

        // 一接上就挂断的「设备」
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try { while (true) (await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false)).Close(); }
            catch { /* 收摊 */ }
        });
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var settings = new AppSettings
        {
            AutoReconnect = true, ReconnectAttempts = 5, StreamOnConnect = true,
            LatencyFrames = LatencyPresets.Extreme.Frames,
        };
        var device = new DiscoveredDevice("selfcheck._raop._tcp.local", "selfcheck", null, IPAddress.Loopback, port,
                                          AirPlayGeneration.AirPlay2, false, false, null);
        var controller = new AirplayStreamController(
            _ => throw new InvalidOperationException("selfcheck：连不上的设备不该走到采集"), settings, Log);
        try
        {
            _ = controller.ConnectAsync(device);
            bool firstFailed = WaitFor(() => Failures() >= 1, 6000);
            Check("stream: 连不上会失败并进入退避（自检前提）", firstFailed, Dump());

            // 退避里切档：没有活着的会话可重建，但重连不能就此没人管
            int n1 = Failures();
            _ = controller.SetLatencyAsync(LatencyPresets.Low.Frames);
            bool afterLatency = WaitFor(() => Failures() > n1, 6000);
            Check("stream: 重连途中切档，重连有人接着做", afterLatency, Dump());

            // 退避里点停止推流：同上，建好之后停在「已连接」，而不是永远卡住
            int n2 = Failures();
            _ = controller.StopStreamingAsync();
            bool afterStop = WaitFor(() => Failures() > n2, 6000);
            Check("stream: 重连途中停止推流，重连有人接着做", afterStop, Dump());

            // 用户断开：到此为止，不许再连
            bool done = controller.DisconnectAsync().Wait(6000);
            int n3 = Failures();
            Thread.Sleep(1700);     // 比 1 秒退避长
            Check("stream: 断开之后不再重连", done && Failures() == n3 && controller.Snapshot.State == SessionState.Idle,
                  $"done={done} state={controller.Snapshot.State} failures {n3} -> {Failures()}");
        }
        finally
        {
            try { controller.Dispose(); } catch { }
            stop.Cancel();
            try { listener.Stop(); } catch { }
        }

        string Dump() { lock (lines) return $"{lines.Count} 行日志，最后：{(lines.Count == 0 ? "（无）" : lines[^1])}"; }
    }
}

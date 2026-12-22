using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using HomePodCast.App.Contracts;
using HomePodCast.App.DesignTime;
using HomePodCast.App.Localization;
using HomePodCast.App.ViewModels;

namespace HomePodCast.App.Services;

/// <summary>
/// 英文界面下不许冒出中文。三路都真跑：推给页面的每一条消息、真控制器连不上时的报错和日志、导出的诊断包。
/// 「有没有哪句忘了配英文」由单元测试扫源码管（EnglishMessagesTests），这里管的是「配了但没接上」。
/// </summary>
internal static partial class SelfCheck
{
    [GeneratedRegex(@"[\u3000-\u303f\u4e00-\u9fff\uff00-\uffef]")]
    private static partial Regex Cjk();

    private static void CheckNoCjk(string name, IEnumerable<string> texts, int atLeast = 1)
    {
        List<string> all = [.. texts];
        // 电脑名、系统自己的报错跟的是 Windows 的语言，不归我们管
        string? bad = all.FirstOrDefault(t => Cjk().IsMatch(t.Replace(Environment.MachineName, "")));
        Match m = bad is null ? Match.Empty : Cjk().Match(bad.Replace(Environment.MachineName, ""));
        Check($"english: {name}", bad is null && all.Count >= atLeast,
            bad is null ? $"only {all.Count} texts" : bad[Math.Max(0, m.Index - 60)..Math.Min(bad.Length, m.Index + 60)]);
    }

    private static void CheckEnglishOnly()
    {
        string dir = Path.Combine(Path.GetTempPath(), "homepodcast-selfcheck-english");
        bool oldDryRun = StartupManager.DryRun;
        StartupManager.DryRun = true;
        Loc.SetCulture("en-US");
        try
        {
            Directory.CreateDirectory(dir);
            CheckEnglishBridge(dir);
            CheckEnglishFailures(dir);
        }
        catch (Exception ex) { Check("english: 跑完", false, ex.ToString()); }
        finally
        {
            Loc.SetCulture("zh-CN");
            StartupManager.DryRun = oldDryRun;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void CheckEnglishBridge(string dir)
    {
        using var discovery = new DesignTimeDeviceDiscovery();
        using var stream = new DesignTimeStreamController { StreamOnConnect = true };
        var settings = new AppSettings { LatencyModel = SettingsStore.CurrentLatencyModel, UiLanguage = "en-US" };
        var store = new SettingsStore(Path.Combine(dir, "settings.json"));
        var theme = new ThemeService();
        theme.Initialize(AppTheme.Dark);
        var vm = new MainViewModel(discovery, stream, new DesignTimeAudioSourceProvider(), new DesignTimeLevelSource(),
                                   new DesignTimeDiagnosticsSource { ExportDirectory = dir }, new DesignTimeNetworkProbe(), settings, store, theme);
        var sent = new List<string>();
        var bridge = new WebBridge(vm, settings, theme, new WebBridge.Host
        {
            Post = sent.Add, Minimize = () => { }, Close = () => { }, RegisterHotkey = g => g != "Ctrl+Alt+F12", Demo = true,
        });
        try
        {
            void Send(string json) { bridge.OnMessage(json); Pump(); }
            bridge.SetActive(true);
            Send("{\"c\":\"ready\"}");
            Send("{\"c\":\"rescan\"}");
            PumpUntil(() => vm.Devices.Count >= 4, 5000);
            Check("english: 演示设备到齐", vm.Devices.Count >= 4, $"{vm.Devices.Count}");
            foreach (string kind in new[] { "SpecificDevice", "SpecificProcess", "SystemMix" }) Send($"{{\"c\":\"setSource\",\"kind\":\"{kind}\"}}");
            Send($"{{\"c\":\"connect\",\"id\":\"{vm.Devices[0].Id}\"}}");
            PumpUntil(() => vm.IsStreaming, 6000);
            foreach (var o in vm.LatencyOptions) Send($"{{\"c\":\"setLatency\",\"frames\":{o.Frames}}}");
            PumpUntil(() => vm.CanCalibrate, 6000);
            Send("{\"c\":\"calibrate\",\"mic\":\"\"}");
            PumpUntil(() => vm.Calibration.Plan is not null, 6000);
            Send("{\"c\":\"set\",\"k\":\"hotkey\",\"v\":\"Ctrl+Alt+F12\"}");
            Send("{\"c\":\"exportDiag\"}");
            Pump(1200);
            Check("english: 推流、校准都走到了", vm.Calibration.Plan is not null);
            CheckNoCjk("推给页面的每一条消息", sent, atLeast: 10);
            CheckNoCjk("读屏文字", vm.Devices.Select(d => d.AccessibleName).Concat(vm.LatencyOptions.Select(o => o.AccessibleName)), atLeast: 9);
            CheckNoCjk("所有会话状态", Enum.GetNames<SessionState>().Select(n => Loc.T("S.State." + n)), atLeast: 5);
            Send("{\"c\":\"disconnect\"}");
        }
        finally { bridge.Dispose(); vm.Dispose(); }
    }

    /// <summary>真控制器连几台「坏设备」（本机回环上的假服务），看报错和日志；再导一份真的诊断包。</summary>
    private static void CheckEnglishFailures(string dir)
    {
        var log = new SessionLog();
        var settings = new AppSettings { LatencyModel = SettingsStore.CurrentLatencyModel, AutoReconnect = false };
        using var controller = new AirplayStreamController(_ => throw new InvalidOperationException("no capture in selfcheck"), settings, log.Write);
        var errors = new List<string>();
        controller.SnapshotChanged += (_, s) => { lock (errors) { if (s.ErrorMessage is { } e) errors.Add(e); if (s.Detail is { } d) errors.Add(d); } };

        string[] replies = ["", "garbage\r\n\r\n", "RTSP/1.0 500 Internal Server Error\r\nCSeq: 0\r\nContent-Length: 0\r\n\r\n", "RTSP/1.0 200 OK\r\nCSeq: 0\r\nContent-Length: x\r\n\r\n"];
        foreach (string reply in replies)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        using TcpClient c = await listener.AcceptTcpClientAsync();
                        NetworkStream s = c.GetStream();
                        _ = await s.ReadAsync(new byte[4096]);
                        await s.WriteAsync(Encoding.ASCII.GetBytes(reply));
                        c.Client.Shutdown(SocketShutdown.Send);      // 正常收尾，等对方先关：强行断开会引出 Windows 自己的报错，那跟系统语言走
                        while (await s.ReadAsync(new byte[4096]) > 0) { }
                    }
                }
                catch { /* 关了 */ }
            });
            var device = new DiscoveredDevice("selfcheck", "Test", "AudioAccessory6,1", IPAddress.Loopback,
                ((IPEndPoint)listener.LocalEndpoint).Port, AirPlayGeneration.AirPlay2, false, false, null);
            Task connect = controller.ConnectAsync(device);
            PumpUntil(() => connect.IsCompleted && controller.Snapshot.State == SessionState.Failed, 8000);
        }
        List<string> seen;
        lock (errors) seen = [.. errors];
        Check("english: 四种坏设备都报了错", seen.Count(e => e.StartsWith("Connection failed", StringComparison.Ordinal)) >= replies.Length, string.Join(" | ", seen));
        CheckNoCjk("连接失败的提示", seen, atLeast: replies.Length);
        CheckNoCjk("事件日志", log.Recent(500), atLeast: replies.Length);

        string path = new StreamDiagnosticsSource(controller, log, settings) { ExportDirectory = dir }.ExportAsync().GetAwaiter().GetResult();
        var texts = new List<string> { Path.GetFileName(path) };
        using (ZipArchive zip = ZipFile.OpenRead(path))
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                texts.Add(e.FullName);
                using var r = new StreamReader(e.Open());
                texts.Add(r.ReadToEnd());
            }
        CheckNoCjk("导出的诊断包（文件名和内容）", texts, atLeast: 5);
    }
}

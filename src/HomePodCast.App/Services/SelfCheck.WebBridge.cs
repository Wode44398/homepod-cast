using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using HomePodCast.App.Contracts;
using HomePodCast.App.DesignTime;
using HomePodCast.App.Localization;
using HomePodCast.App.ViewModels;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Services;

/// <summary>
/// 新界面那座桥（<see cref="WebBridge"/>）的自检：不开窗口、不起 WebView2，拿全套假服务搭一个视图模型，
/// 假装自己是页面往桥里发命令，看视图模型有没有真被改到、桥推出来的 JSON 是不是页面约定的形状。
/// 不读写真的设置文件、不碰注册表（<see cref="StartupManager.DryRun"/>）。跑一遍约 10 秒（要等假设备扫完、「连上」）。
/// </summary>
internal static partial class SelfCheck
{
    // ---------------------------------------------------------------- 热键写法归一
    private static void CheckHotkeyNormalization()
    {
        (string raw, string want)[] cases =
        [
            ("Ctrl+Shift+H", "Ctrl+Shift+H"),
            ("Control+Shift+k", "Ctrl+Shift+K"),
            ("shift+ctrl+KeyH", "Ctrl+Shift+H"),          // 修饰键顺序固定
            ("Alt+1", "Alt+D1"),                          // 数字不能原样交给 Enum.TryParse
            ("Ctrl+Digit7", "Ctrl+D7"),
            ("Meta+ArrowUp", "Win+Up"),
            ("Ctrl+Alt+,", "Ctrl+Alt+OemComma"),
            ("Ctrl+F9", "Ctrl+F9"),
            ("Ctrl+Numpad3", "Ctrl+NumPad3"),
            ("  ", ""),
            ("Ctrl+Shift", "Ctrl+Shift"),                 // 只有修饰键：原样留着，由 TryParse 去拒
        ];
        foreach (var (raw, want) in cases)
        {
            string got = WebBridge.NormalizeGesture(raw);
            Check($"hotkey: 归一「{raw}」→「{want}」", got == want, $"got={got}");
        }
        Check("hotkey: 归一后的数字键能注册",
            GlobalHotkey.TryParse(WebBridge.NormalizeGesture("Alt+1"), out uint m, out uint vk)
            && m == MOD_ALT && vk == 0x31, $"m=0x{m:X} vk=0x{vk:X}");
        Check("hotkey: 归一后的方向键能注册",
            GlobalHotkey.TryParse(WebBridge.NormalizeGesture("Control+Shift+ArrowLeft"), out _, out uint vk2) && vk2 == 0x25);
    }

    // ---------------------------------------------------------------- 经典界面（退路）
    /// <summary>
    /// 经典界面是新界面起不来时的退路，平时没人走到，坏了也没人发现。这里只把它**构造**出来（加载 XAML、
    /// 解析样式 / 转换器 / 自定义控件），不显示 —— 不 Show 就不建窗口句柄，屏幕上什么都不会出现。
    /// </summary>
    private static void CheckClassicWindowLoads()
    {
        string dir = Path.Combine(Path.GetTempPath(), "homepodcast-selfcheck-classic");
        bool oldDryRun = StartupManager.DryRun;
        StartupManager.DryRun = true;
        var discovery = new DesignTimeDeviceDiscovery();
        var stream = new DesignTimeStreamController();
        MainViewModel? vm = null;
        try
        {
            Directory.CreateDirectory(dir);
            var store = new SettingsStore(Path.Combine(dir, "settings.json"));
            var settings = new AppSettings { LatencyModel = SettingsStore.CurrentLatencyModel };
            var theme = new ThemeService();
            theme.Initialize(AppTheme.Dark);
            vm = new MainViewModel(discovery, stream, new DesignTimeAudioSourceProvider(), new DesignTimeLevelSource(),
                                   new DesignTimeDiagnosticsSource { ExportDirectory = dir }, new DesignTimeNetworkProbe(),
                                   settings, store, theme);

            var window = new ClassicWindow(vm, settings, store, theme);
            Check("classic: 经典界面（退路）的 XAML 能加载",
                window.Content is not null && window.Title == "HomePod Cast" && ReferenceEquals(window.DataContext, vm));
            Check("classic: 和新界面是同一个外壳接口", window is IShellWindow);
            Check("classic: 只构造没有显示（没有窗口句柄）",
                !window.IsVisible && new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero);
            window.CloseForReal();
        }
        catch (Exception ex)
        {
            Check("classic: 经典界面（退路）的 XAML 能加载", false, ex.ToString());
        }
        finally
        {
            vm?.Dispose();
            stream.Dispose();
            discovery.Dispose();
            StartupManager.DryRun = oldDryRun;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ---------------------------------------------------------------- 桥
    private static void CheckWebBridge()
    {
        string dir = Path.Combine(Path.GetTempPath(), "homepodcast-selfcheck-bridge");
        bool oldDryRun = StartupManager.DryRun;
        StartupManager.DryRun = true;

        var discovery = new DesignTimeDeviceDiscovery();
        var stream = new DesignTimeStreamController { StreamOnConnect = true };
        MainViewModel? vmToDispose = null;
        WebBridge? bridgeToDispose = null;
        try
        {
            Directory.CreateDirectory(dir);
            var store = new SettingsStore(Path.Combine(dir, "settings.json"));
            var settings = new AppSettings
            {
                LatencyModel = SettingsStore.CurrentLatencyModel, UiLanguage = "zh-CN", Theme = AppTheme.Dark,
            };
            var theme = new ThemeService();
            theme.Initialize(AppTheme.Dark);
            var vm = vmToDispose = new MainViewModel(discovery, stream, new DesignTimeAudioSourceProvider(), new DesignTimeLevelSource(),
                                   new DesignTimeDiagnosticsSource { ExportDirectory = dir }, new DesignTimeNetworkProbe(),
                                   settings, store, theme);

            var sent = new List<string>();
            string? hotkeyAsked = null;
            int minimized = 0, closed = 0;
            var bridge = bridgeToDispose = new WebBridge(vm, settings, theme, new WebBridge.Host
            {
                Post = sent.Add,
                Minimize = () => minimized++,
                Close = () => closed++,
                RegisterHotkey = g => { hotkeyAsked = g; return g != "Ctrl+Alt+F12"; },
                Demo = true,
            });

            // 最近一条某类消息 / 最近一份带某一段的 state
            JsonElement? Last(string type)
            {
                for (int i = sent.Count - 1; i >= 0; i--)
                {
                    JsonElement e = JsonDocument.Parse(sent[i]).RootElement;
                    if (e.GetProperty("t").GetString() == type) return e;
                }
                return null;
            }
            JsonElement? Section(string name)
            {
                for (int i = sent.Count - 1; i >= 0; i--)
                {
                    JsonElement e = JsonDocument.Parse(sent[i]).RootElement;
                    if (e.GetProperty("t").GetString() == "state" && e.GetProperty("s").TryGetProperty(name, out JsonElement sec))
                        return sec;
                }
                return null;
            }
            int Count(string type) => sent.Count(s => s.StartsWith("{\"t\":\"" + type + "\"", StringComparison.Ordinal));
            void Send(string json) { bridge.OnMessage(json); Pump(); }

            // ---- 没 ready、没显示：命令照做，但一条都不推
            Send("{\"c\":\"setVolume\",\"v\":41}");
            Check("bridge: 页面没 ready 之前一条都不推", sent.Count == 0 && vm.Volume == 41, $"sent={sent.Count} vol={vm.Volume}");

            bridge.SetActive(true);
            Check("bridge: 只是窗口显示了、页面还没 ready，也不推", sent.Count == 0);

            // ---- ready：整份 state（七段齐）+ diag + 一条归零的电平
            Send("{\"c\":\"ready\"}");
            JsonElement first = JsonDocument.Parse(sent.Count > 0 ? sent[0] : "{\"t\":\"\",\"s\":{}}").RootElement;
            string[] names = ["app", "session", "devices", "source", "volume", "latency", "settings"];
            Check("bridge: ready 之后第一条是七段齐全的 state",
                first.GetProperty("t").GetString() == "state"
                && names.All(n => first.GetProperty("s").TryGetProperty(n, out _)),
                sent.Count > 0 ? sent[0][..Math.Min(120, sent[0].Length)] : "nothing sent");
            Check("bridge: ready 之后带一条 diag 和一条归零的电平",
                Count("diag") >= 1 && sent.Contains("{\"t\":\"lv\",\"v\":[0,0,0,0]}"), $"diag={Count("diag")}");
            Check("bridge: app 段报语言 / 明暗 / 演示标记",
                Section("app") is { } app && app.GetProperty("lang").GetString() == "zh-CN"
                && app.GetProperty("dark").GetBoolean() && app.GetProperty("demo").GetBoolean()
                && app.GetProperty("machine").GetString() == Environment.MachineName);
            Check("bridge: volume 段带上了 ready 之前改的值",
                Section("volume") is { } v0 && v0.GetProperty("value").GetInt32() == 41 && !v0.GetProperty("muted").GetBoolean());
            Check("bridge: latency 段五档齐全，帧数与毫秒数来自档位表",
                Section("latency") is { } l0 && l0.GetProperty("options").GetArrayLength() == 5
                && l0.GetProperty("fixedMs").GetInt32() == LatencyPresets.FixedOverheadMs
                && l0.GetProperty("options")[0].GetProperty("frames").GetInt32() == LatencyPresets.Extreme.Frames
                && l0.GetProperty("options")[0].GetProperty("ms").GetInt32() == LatencyPresets.Extreme.Milliseconds
                && l0.GetProperty("options")[0].GetProperty("experimental").GetBoolean());
            Check("bridge: source 段四个音源、三个端点、三个应用",
                Section("source") is { } s0 && s0.GetProperty("options").GetArrayLength() == 4
                && s0.GetProperty("endpoints").GetArrayLength() == 3 && s0.GetProperty("sessions").GetArrayLength() == 3
                && s0.GetProperty("kind").GetString() == "SystemMix" && s0.GetProperty("detail").GetString()!.Contains("48000"));
            Check("bridge: settings 段的键和页面约定的一致",
                Section("settings") is { } t0
                && new[]
                {
                    "runAtStartup", "startupBlocked", "startMinimized", "closeExits", "themeIndex", "languageIndex",
                    "notifications", "hotkey", "hotkeyError", "autoReconnect", "reconnectAttempts", "autoConnectLast",
                    "ditherIndex", "resampleIndex", "localName", "logLevel", "logLevels", "softwareRendering",
                }.All(k => t0.TryGetProperty(k, out _))
                && t0.GetProperty("hotkey").GetString() == "Ctrl+Shift+H" && t0.GetProperty("themeIndex").GetInt32() == 2
                && t0.GetProperty("localName").GetString() == Environment.MachineName);

            // ---- 设备：发现器报了两台 → devices 段跟着变
            _ = discovery.StartAsync();
            Pump();
            Check("bridge: 发现设备后 devices 段有两台、正在扫描",
                Section("devices") is { } d0 && d0.GetProperty("items").GetArrayLength() == 2
                && d0.GetProperty("scanning").GetBoolean()
                && d0.GetProperty("items")[0].GetProperty("kind").GetString() == "Round"
                && d0.GetProperty("items")[1].GetProperty("password").GetBoolean()
                && d0.GetProperty("items")[1].GetProperty("hint").GetString() is { Length: > 0 });
        // 等假发现器把剩下两台也报出来（3 秒），后面的断言才不会被这次变化插队
            PumpUntil(() => !vm.IsScanning, 6000);
            Pump();
            Check("bridge: 扫完后四台齐，仅限家庭的不可选，老音箱标 AirPlay 1",
                Section("devices") is { } d1 && d1.GetProperty("items").GetArrayLength() == 4
                && !d1.GetProperty("scanning").GetBoolean()
                && d1.GetProperty("items")[2].GetProperty("homeOnly").GetBoolean()
                && !d1.GetProperty("items")[2].GetProperty("selectable").GetBoolean()
                && d1.GetProperty("items")[2].GetProperty("kind").GetString() == "Box"
                && !d1.GetProperty("items")[3].GetProperty("ap2").GetBoolean()
                && d1.GetProperty("items")[3].GetProperty("kind").GetString() == "Other");

            // ---- 只变了一段就只发那一段
            sent.Clear();
            Send("{\"c\":\"setVolume\",\"v\":60}");
            Check("bridge: setVolume 改到了视图模型", vm.Volume == 60 && settings.Volume == 60, $"vm={vm.Volume} settings={settings.Volume}");
            Check("bridge: 只变了音量就只发 volume 一段",
                Last("state") is { } onlyVol && onlyVol.GetProperty("s").EnumerateObject().Select(p => p.Name).SequenceEqual(["volume"])
                && onlyVol.GetProperty("s").GetProperty("volume").GetProperty("value").GetInt32() == 60,
                string.Join(" | ", sent));
            Send("{\"c\":\"nudgeVolume\",\"d\":-2}");
            Check("bridge: nudgeVolume", vm.Volume == 58);
            Send("{\"c\":\"setVolume\",\"v\":999}");
            Check("bridge: 音量越界被夹住", vm.Volume == 100);
            Send("{\"c\":\"toggleMute\"}");
            Check("bridge: toggleMute", vm.IsMuted && Section("volume") is { } vm1 && vm1.GetProperty("muted").GetBoolean());
            Send("{\"c\":\"toggleMute\"}");

            // ---- 延迟
            Send("{\"c\":\"setLatency\",\"frames\":-3308}");
            Check("bridge: setLatency 改到了视图模型和设置",
                vm.SelectedLatency.Frames == LatencyPresets.Low.Frames && settings.LatencyFrames == LatencyPresets.Low.Frames
                && Section("latency") is { } l1 && l1.GetProperty("frames").GetInt32() == LatencyPresets.Low.Frames);
            Send("{\"c\":\"setLatency\",\"frames\":12345}");
            Check("bridge: 不在档位表里的帧数不认", vm.SelectedLatency.Frames == LatencyPresets.Low.Frames);

            // ---- 音源
            Send("{\"c\":\"setSource\",\"kind\":\"SpecificDevice\"}");
            string endpointId = vm.Endpoints[1].Id;
            Send("{\"c\":\"setEndpoint\",\"id\":" + JsonSerializer.Serialize(endpointId) + "}");
            Check("bridge: setSource + setEndpoint",
                vm.SelectedSource.Kind == AudioSourceKind.SpecificDevice && settings.SourceEndpointId == endpointId
                && Section("source") is { } s1 && s1.GetProperty("kind").GetString() == "SpecificDevice"
                && s1.GetProperty("endpointId").GetString() == endpointId);
            Send("{\"c\":\"setSource\",\"kind\":\"SpecificProcess\"}");
            Send("{\"c\":\"setProcess\",\"pid\":7331}");
            Check("bridge: setProcess",
                settings.SourceProcessId == 7331 && Section("source") is { } s2 && s2.GetProperty("pid").GetInt32() == 7331);
            Send("{\"c\":\"setSource\",\"kind\":\"Nope\"}");
            Check("bridge: 不认识的音源不认", vm.SelectedSource.Kind == AudioSourceKind.SpecificProcess);
            Send("{\"c\":\"setSource\",\"kind\":\"SystemMix\"}");

            // ---- 设置
            Send("{\"c\":\"set\",\"k\":\"runAtStartup\",\"v\":true}");
            Check("bridge: set runAtStartup（演练，不碰注册表）",
                StartupManager.IsEnabled() && Section("settings") is { } t1 && t1.GetProperty("runAtStartup").GetBoolean());
            Send("{\"c\":\"set\",\"k\":\"runAtStartup\",\"v\":false}");
            Send("{\"c\":\"set\",\"k\":\"closeExits\",\"v\":true}");
            Send("{\"c\":\"set\",\"k\":\"startMinimized\",\"v\":true}");
            Send("{\"c\":\"set\",\"k\":\"notifications\",\"v\":false}");
            Send("{\"c\":\"set\",\"k\":\"autoReconnect\",\"v\":false}");
            Send("{\"c\":\"set\",\"k\":\"autoConnectLast\",\"v\":true}");
            Send("{\"c\":\"set\",\"k\":\"ditherIndex\",\"v\":2}");
            Send("{\"c\":\"set\",\"k\":\"resampleIndex\",\"v\":1}");
            Send("{\"c\":\"set\",\"k\":\"logLevel\",\"v\":\"Debug\"}");
            Send("{\"c\":\"set\",\"k\":\"softwareRendering\",\"v\":true}");
            Check("bridge: set 各个开关 / 分段都落到了设置上",
                !StartupManager.IsEnabled() && settings.CloseAction == CloseAction.Exit && settings.StartMinimized
                && !settings.BalloonNotifications && !settings.AutoReconnect && settings.AutoConnectLastDevice
                && settings.Dither == DitherMode.Off && settings.ResampleQuality == ResampleQuality.High
                && settings.LogLevel == "Debug" && settings.SoftwareRendering);
            Send("{\"c\":\"set\",\"k\":\"reconnectAttempts\",\"v\":99}");
            Check("bridge: 重试次数被夹到 10，页面拿到的是夹过的值",
                settings.ReconnectAttempts == 10 && Section("settings") is { } t2 && t2.GetProperty("reconnectAttempts").GetInt32() == 10);
            Send("{\"c\":\"set\",\"k\":\"logLevel\",\"v\":\"Loud\"}");
            Send("{\"c\":\"set\",\"k\":\"ditherIndex\",\"v\":7}");
            Send("{\"c\":\"set\",\"k\":\"closeExits\",\"v\":\"yes\"}");
            Check("bridge: 类型不对、越界的设置值不认",
                settings.LogLevel == "Debug" && settings.Dither == DitherMode.Off && settings.CloseAction == CloseAction.Exit);
            Send("{\"c\":\"set\",\"k\":\"localName\",\"v\":\"书房电脑\"}");
            bool named = settings.LocalDeviceName == "书房电脑";
            Send("{\"c\":\"set\",\"k\":\"localName\",\"v\":\"   \"}");
            Check("bridge: 本机名可改，清空后回到计算机名",
                named && settings.LocalDeviceName is null
                && Section("settings") is { } t3 && t3.GetProperty("localName").GetString() == Environment.MachineName);

            Send("{\"c\":\"set\",\"k\":\"hotkey\",\"v\":\"Control+Shift+k\"}");
            Check("bridge: 改热键当场重新注册（写法先归一）",
                hotkeyAsked == "Ctrl+Shift+K" && settings.GlobalHotkey == "Ctrl+Shift+K" && vm.Settings.HotkeyError is null);
            Send("{\"c\":\"set\",\"k\":\"hotkey\",\"v\":\"Ctrl+Alt+F12\"}");
            Check("bridge: 热键注册不上 → 冲突提示推给页面",
                vm.Settings.HotkeyError is { Length: > 0 }
                && Section("settings") is { } t4 && t4.GetProperty("hotkeyError").GetString() is { Length: > 0 });
            Send("{\"c\":\"set\",\"k\":\"hotkey\",\"v\":\"\"}");
            Check("bridge: 清空热键 = 注销，不算出错", hotkeyAsked == "" && settings.GlobalHotkey == "" && vm.Settings.HotkeyError is null);

            Send("{\"c\":\"set\",\"k\":\"themeIndex\",\"v\":1}");
            Check("bridge: 换浅色 → app.dark 变 false",
                settings.Theme == AppTheme.Light && !theme.IsDark && Section("app") is { } a1 && !a1.GetProperty("dark").GetBoolean());
            Send("{\"c\":\"set\",\"k\":\"themeIndex\",\"v\":2}");
            Send("{\"c\":\"set\",\"k\":\"languageIndex\",\"v\":2}");
            Pump();
            Check("bridge: 换英文 → app.lang 与现算的文字一起变",
                Loc.CurrentCulture == "en-US" && Section("app") is { } a2 && a2.GetProperty("lang").GetString() == "en-US"
                && Section("session") is { } e1 && e1.GetProperty("text").GetString() == Loc.T("S.State.Idle")
                && Section("devices") is { } e2 && e2.GetProperty("items")[1].GetProperty("hint").GetString() == Loc.T("S.Devices.PasswordUnsupported"));
            Send("{\"c\":\"set\",\"k\":\"languageIndex\",\"v\":1}");
            Pump();

            // ---- 换页：页面发起的不回声；宿主发起的（托盘「设置…」）推 nav
            sent.Clear();
            Send("{\"c\":\"nav\",\"to\":\"settings\"}");
            Check("bridge: 页面换到设置页 → 视图模型跟上，不回声", vm.IsSettingsOpen && Count("nav") == 0);
            vm.IsSettingsOpen = false;
            Pump();
            Check("bridge: 宿主关掉设置页 → 推 nav main",
                Last("nav") is { } n1 && n1.GetProperty("to").GetString() == "main");
            vm.IsSettingsOpen = true;
            Pump();
            Check("bridge: 宿主打开设置页（托盘菜单）→ 推 nav settings",
                Last("nav") is { } n2 && n2.GetProperty("to").GetString() == "settings");
            Send("{\"c\":\"nav\",\"to\":\"main\"}");

            // ---- 窗口按钮
            Send("{\"c\":\"win\",\"a\":\"minimize\"}");
            Send("{\"c\":\"win\",\"a\":\"close\"}");
            Send("{\"c\":\"win\",\"a\":\"explode\"}");
            Check("bridge: 最小化 / 关闭交给外壳", minimized == 1 && closed == 1);

            // ---- 连接 → 配对 → 已连接 → 推流（假设备 0.8 s 连上，再 0.4 s 开始推）
            Send("{\"c\":\"connect\",\"id\":\"living._raop._tcp.local\"}");     // 仅限家庭成员
            Send("{\"c\":\"connect\",\"id\":\"nobody._raop._tcp.local\"}");
            Check("bridge: 不可选的、不在列表里的设备连不了", vm.State == SessionState.Idle);
            sent.Clear();
            Send("{\"c\":\"connect\",\"id\":\"bedroom._raop._tcp.local\"}");
            Check("bridge: connect 立刻进入配对", vm.State == SessionState.Pairing
                && Section("session") is { } p1 && p1.GetProperty("state").GetString() == "Pairing"
                && p1.GetProperty("device").GetProperty("name").GetString() == "卧室"
                && p1.GetProperty("device").GetProperty("kind").GetString() == "Round"
                && p1.GetProperty("device").GetProperty("address").GetString() == "192.168.1.120");
            PumpUntil(() => vm.State == SessionState.Streaming, 4000);
            Pump();
            Check("bridge: 连上后接着推流，session 段跟到 Streaming",
                vm.State == SessionState.Streaming && Section("session") is { } p2
                && p2.GetProperty("state").GetString() == "Streaming" && p2.GetProperty("canToggle").GetBoolean(),
                $"state={vm.State}");
            Check("bridge: 设置里记下了上次的设备", settings.LastDeviceId == "bedroom._raop._tcp.local");

            // ---- 推流中：电平约 30 Hz，诊断 1 Hz，实测延迟进 latency 段
            int lvBefore = Count("lv");
            Pump(1500);
            int lvCount = Count("lv") - lvBefore;
            Check("bridge: 推流时电平在推（1.5 秒里应有 30 条上下）", lvCount is >= 15 and <= 60, $"count={lvCount}");
            Check("bridge: 电平不是全零",
                Last("lv") is { } lv && lv.GetProperty("v").GetArrayLength() == 4 && lv.GetProperty("v")[0].GetDouble() > 0);
            Check("bridge: 推流时 diag 报 streaming、延迟、历史曲线",
                Last("diag") is { } dg && dg.GetProperty("d") is var dd && dd.GetProperty("streaming").GetBoolean()
                && dd.GetProperty("latency").GetInt32() > 0 && dd.GetProperty("history").GetArrayLength() >= 1
                && dd.GetProperty("queueTarget").GetInt32() == LatencyPresets.Low.BufferMilliseconds
                && dd.GetProperty("agent").GetString() == "AirTunes/960.13.1");
            Check("bridge: latency 段带上实测延迟",
                Section("latency") is { } l2 && l2.GetProperty("liveMs").GetInt32() > 0
                && Math.Abs(l2.GetProperty("liveMs").GetInt32() - LatencyPresets.Low.Milliseconds) <= 12,
                $"liveMs={vm.LiveLatencyMs}");

            // ---- 聚合校准：只能在推流中启动；下发五档生效值，不改变档位标识
            Send("{\"c\":\"calibrate\",\"mic\":\"not-an-endpoint\"}");
            Check("bridge: 未知麦克风不启动校准", !vm.IsCalibrating);
            Send("{\"c\":\"calibrate\"}");
            Check("bridge: 校准开始", vm.IsCalibrating && Section("latency") is { } ca &&
                  ca.GetProperty("calibrating").GetBoolean());
            Send("{\"c\":\"cancelCalibration\"}");
            PumpUntil(() => !vm.IsCalibrating, 2000);
            Check("bridge: 取消保留旧档位", !vm.IsCalibrating && !vm.CanResetCalibration);
            Send("{\"c\":\"calibrate\"}");
            PumpUntil(() => vm.CanResetCalibration, 3000);
            Pump();
            Check("bridge: 校准结果刷新全部五档", vm.CanResetCalibration &&
                settings.LatencyFrames == LatencyPresets.Low.Frames &&
                Section("latency") is { } cb && cb.GetProperty("calibrated").GetBoolean() &&
                cb.GetProperty("options").EnumerateArray().All(o =>
                    o.GetProperty("frames").GetInt32() != o.GetProperty("effectiveFrames").GetInt32() &&
                    o.GetProperty("ms").GetInt32() == o.GetProperty("bufferMs").GetInt32() + cb.GetProperty("fixedMs").GetInt32()));
            Send("{\"c\":\"resetCalibration\"}");
            Check("bridge: 只重置校准", !vm.CanResetCalibration && vm.SelectedLatency.EstimateMs == LatencyPresets.Low.Milliseconds);
            // ---- 导出诊断
            Send("{\"c\":\"exportDiag\"}");
            Pump(50);
            Check("bridge: 导出诊断 → 路径推给页面",
                Last("diag") is { } dx && dx.GetProperty("d").GetProperty("exportedPath").GetString() is { } path
                && File.Exists(path) && path.StartsWith(dir, StringComparison.OrdinalIgnoreCase));

            // ---- 收进托盘：一条都不推；再显示：整份补发
            bridge.SetActive(false);
            sent.Clear();
            vm.Volume = 20;
            Pump(1300);
            Check("bridge: 窗口不显示时一条都不推（电平、诊断、状态都停）", sent.Count == 0, $"sent={sent.Count}");
            bridge.SetActive(true);
            Pump();
            Check("bridge: 再显示时整份补发，带上隐藏期间的变化",
                sent.Count > 0 && JsonDocument.Parse(sent[0]).RootElement is var full
                && full.GetProperty("t").GetString() == "state" && names.All(n => full.GetProperty("s").TryGetProperty(n, out _))
                && full.GetProperty("s").GetProperty("volume").GetProperty("value").GetInt32() == 20);

            // ---- 停止 / 断开
            Send("{\"c\":\"toggleStream\"}");
            Check("bridge: toggleStream 停止推流，补一条归零的电平",
                vm.State == SessionState.Connected && sent.Contains("{\"t\":\"lv\",\"v\":[0,0,0,0]}"));
            int lvStopped = Count("lv");
            Pump(300);
            Check("bridge: 停流后电平不再推", Count("lv") == lvStopped);
            Send("{\"c\":\"disconnect\"}");
            Check("bridge: disconnect 回到未连接，device 为空",
                vm.State == SessionState.Idle && Section("session") is { } p3
                && p3.GetProperty("device").ValueKind == JsonValueKind.Null);

            // ---- 乱七八糟的输入不能把宿主带崩
            Send("not json");
            Send("[1,2,3]");
            Send("{\"c\":42}");
            Send("{\"c\":\"noSuchCommand\"}");
            Send("{\"c\":\"setVolume\"}");
            Send("{\"c\":\"set\",\"k\":\"noSuchKey\",\"v\":1}");
            Check("bridge: 乱输入不抛、不改状态", vm.Volume == 20 && vm.State == SessionState.Idle);
        }
        catch (Exception ex)
        {
            Check("bridge: 自检本身", false, ex.ToString());
        }
        finally
        {
            bridgeToDispose?.Dispose();
            vmToDispose?.Dispose();
            stream.Dispose();
            discovery.Dispose();
            StartupManager.DryRun = oldDryRun;
            Loc.SetCulture("zh-CN");
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>让 Dispatcher 把排着的活干完（再多转 <paramref name="ms"/> 毫秒）。视图模型和桥都靠它推进。</summary>
    private static void Pump(int ms = 0)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(1, ms)),
        };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void PumpUntil(Func<bool> done, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!done() && Environment.TickCount64 < deadline) Pump(30);
    }
}

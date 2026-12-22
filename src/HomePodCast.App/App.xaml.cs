using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using HomePodCast.App.Contracts;
using HomePodCast.App.DesignTime;
using HomePodCast.App.Interop;
using HomePodCast.App.Localization;
using HomePodCast.App.Services;
using HomePodCast.App.ViewModels;

namespace HomePodCast.App;

/// <summary>
/// 组合根：单实例 → 资源字典 → 服务 → 托盘 → 主窗口。
///
/// 主窗口有两套：平时是 <see cref="WebShellWindow"/>（WPF 外壳 + WebView2，页面在 src/HomePodCast.Web）；
/// WebView2 运行时不在、新界面起不来、或带 <c>--classic-ui</c>（环境变量 <c>HOMEPODCAST_CLASSIC_UI=1</c>）时
/// 用 <see cref="ClassicWindow"/>（原来的 XAML 界面）。两套底下是同一个 <see cref="MainViewModel"/>。
///
/// **不引 DI 容器。** 这个应用的对象图就是「一个会话 + 一个发现器 + 一个采集器 + 几个 VM」，
/// 手工 new 反而让生命周期一目了然，也省掉单文件启动那几十毫秒。
///
/// 真实现（mDNS 发现 / WASAPI 采集 / AirPlay 会话）在 <see cref="BuildServices"/> 里接起来；
/// 设 <c>HOMEPODCAST_FAKE_SERVICES=1</c> 可退回全套 <c>DesignTime*</c> 假实现调界面。
/// </summary>
public partial class App : Application
{
    /// <summary>Application.Resources.MergedDictionaries 的槽位约定。</summary>
    public const int ThemeSlot = 0;
    public const int ControlsSlot = 1;
    public const int LocaleSlot = 2;

    private SingleInstance? _instance;   // 必须字段持有：被 GC 收走单实例就失效了
    private SettingsStore? _store;
    private AppSettings? _settings;
    private ThemeService? _theme;
    private TrayController? _tray;
    private GlobalHotkey? _hotkey;
    private MainViewModel? _vm;
    private Window? _main;               // WebShellWindow 或 ClassicWindow，都实现 IShellWindow
    private IDisposable?[] _disposables = [];
    private SessionLog? _log;

    // --ui-demo（见 DemoOptions）
    private DemoOptions? _demo;
    private StreamWriter? _demoLog;
    private readonly Stopwatch _demoClock = Stopwatch.StartNew();

    private void OnStartup(object sender, StartupEventArgs e)
    {
        // 可手动运行的自检（见 SelfCheck 的注释）。放在单实例闸门**之前**：
        // 自检不该因为后台已经跑着一个正常实例就退出。
        if (Array.Exists(e.Args, a => string.Equals(a, "--selfcheck", StringComparison.OrdinalIgnoreCase)))
        {
            // 自检要用到 Application.Resources 里的字符串字典。
            Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("Themes/Tokens.Dark.xaml", UriKind.Relative) });
            Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("Themes/Controls.xaml", UriKind.Relative) });
            Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(Loc.ChineseUri, UriKind.Relative) });
            Loc.Initialize("zh-CN");
            Environment.ExitCode = SelfCheck.Run();
            Shutdown(Environment.ExitCode);
            return;
        }

        // 只放测试音（给声学测量当外部音源）。放在单实例闸门之前。
        if (Array.Exists(e.Args, a => string.Equals(a, "--play-noise", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = LatencyTest.PlayNoise(e.Args);
            Shutdown(Environment.ExitCode);
            return;
        }

        // 比较两种采集方式谁先拿到声音（开发用）。
        if (Array.Exists(e.Args, a => string.Equals(a, "--capture-compare", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = LatencyTest.CaptureCompare(e.Args);
            Shutdown(Environment.ExitCode);
            return;
        }

        // 声学延迟测量（需要麦克风）。同样放在单实例闸门之前。
        if (Array.Exists(e.Args, a => string.Equals(a, "--latency-test", StringComparison.OrdinalIgnoreCase)))
        {
            _store = new SettingsStore();
            _settings = _store.Load();
            Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(Loc.ChineseUri, UriKind.Relative) });
            Loc.Initialize("zh-CN");
            Environment.ExitCode = LatencyTest.RunAsync(e.Args, _settings).GetAwaiter().GetResult();
            Shutdown(Environment.ExitCode);
            return;
        }

        // 无界面端到端冒烟。和 --selfcheck 一样放在单实例闸门之前。
        if (Array.Exists(e.Args, a => string.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase)))
        {
            _store = new SettingsStore();
            _settings = _store.Load();
            Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(Loc.ChineseUri, UriKind.Relative) });
            Loc.Initialize("zh-CN");
            Environment.ExitCode = SmokeTest.RunAsync(e.Args, _settings).GetAwaiter().GetResult();
            Shutdown(Environment.ExitCode);
            return;
        }

        // 拿假服务看新界面（见 DemoOptions）。必须在单实例闸门之前：它不占也不唤醒单实例，
        // 可以和正在推流的那一份同时开着，互不相干。
        if (DemoOptions.Requested(e.Args))
        {
            StartDemo(e.Args);
            return;
        }

        _instance = SingleInstance.Acquire();
        if (!_instance.IsFirstInstance)
        {
            SingleInstance.SignalExistingInstance();
            Shutdown();
            return;
        }

        SetTaskbarIdentity("HomePodCast.Desktop");

        DispatcherUnhandledException += (_, args) =>
        {
            // 界面层的异常不该整个进程崩掉。真出问题时至少让用户看得见。
            MessageBox.Show(args.Exception.ToString(), "HomePod Cast", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        AsyncRelayCommand.UnhandledCommandException += (_, ex) =>
            MessageBox.Show(ex.ToString(), "HomePod Cast", MessageBoxButton.OK, MessageBoxImage.Error);

        StartupManager.RefreshPathIfStale();

        // 后台 GC 尽量别停顿：采集线程上跑着整条音频管线，一次几十毫秒的阻塞式回收
        // 在低延迟档下就是一次可闻的断音。发送路径本身已经做到零分配，这一条是兜底。
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;

        _store = new SettingsStore();
        _settings = _store.Load();
        // 老版本的设置文件在 Load 里做了档位换算，立刻落盘，免得下次又换一遍
        _store.Save(_settings);

        // 「布局正常但一个像素都不画」——窗口一片纯色、UI Automation 树却完整。
        // 根因通常是系统里装了虚拟显示适配器（远程控制/串流软件的 Indirect Display Driver），
        // 此时 WPF 的硬件呈现路径失效，而 RenderCapability.Tier 仍报全硬件、WPF 自己不降级。
        //
        // 上次跑出过这个问题就直接以软件模式起（RenderHealthCheck 会落盘）；
        // 环境变量是排障用的强制开关，优先级最高。
        if (_settings.SoftwareRendering || Environment.GetEnvironmentVariable("HOMEPODCAST_SOFTWARE_RENDER") == "1")
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        // 槽位顺序必须和 ThemeSlot/ControlsSlot/LocaleSlot 一致。
        var merged = Resources.MergedDictionaries;
        merged.Add(new ResourceDictionary { Source = new Uri("Themes/Tokens.Dark.xaml", UriKind.Relative) });
        merged.Add(new ResourceDictionary { Source = new Uri("Themes/Controls.xaml", UriKind.Relative) });
        merged.Add(new ResourceDictionary { Source = new Uri(Loc.ChineseUri, UriKind.Relative) });

        Loc.Initialize(_settings.UiLanguage);
        _theme = new ThemeService();
        _theme.Initialize(_settings.Theme);

        var services = BuildServices();
        _vm = new MainViewModel(
            services.Discovery, services.Stream, services.Audio, services.Level,
            services.Diagnostics, services.Probe, _settings, _store, _theme);

        _main = CreateMainWindow(
            forceClassic: Array.Exists(e.Args, a => string.Equals(a, "--classic-ui", StringComparison.OrdinalIgnoreCase))
                          || Environment.GetEnvironmentVariable("HOMEPODCAST_CLASSIC_UI") == "1");

        _tray = new TrayController();
        _tray.Activated += (_, _) => ToggleMain();
        _tray.MenuRequested += (_, pt) =>
            TrayContextMenu.ShowAt(_tray.BuildMenu(_vm!, ShowMain, OpenSettings, ExitApp), _tray.Handle, pt);
        _tray.AddHook(TrayHostWndProc);

        _hotkey = new GlobalHotkey(_tray.Handle);
        // 空串 = 用户不要全局热键（新界面里可以清空），那不算注册失败
        if (!string.IsNullOrWhiteSpace(_settings.GlobalHotkey) && !_hotkey.Register(_settings.GlobalHotkey))
            _vm.Settings.HotkeyError = Loc.T("S.Settings.HotkeyConflict");

        _theme.EffectiveThemeChanged += (_, _) => _tray?.RefreshIcon();
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(MainViewModel.State)
                or nameof(MainViewModel.StateText)
                or nameof(MainViewModel.SelectedLatency)
                or nameof(MainViewModel.LatencyShortText))
            {
                _tray?.SetState(TrayController.StateFor(_vm!.State), TrayController.BuildTooltip(_vm));
            }
        };
        _tray.SetState(TrayState.Idle, TrayController.BuildTooltip(_vm));

        // 设备是通过 Changed 增量出现的；这个 Task 要到主动扫描窗口结束（约 5 秒）才完成，
        // 所以不能 await 它来 gate 界面初始化。但失败必须报出来 ——
        // 所有网卡都绑不上时它会抛异常，吞掉的话表现为"永远扫不到设备"且毫无提示。
        _ = services.Discovery.StartAsync().ContinueWith(t =>
        {
            string message = t.Exception?.GetBaseException().Message ?? Msg.T("未知错误", "unknown error");
            _log?.Write(Msg.T($"设备发现启动失败：{message}", $"Device discovery failed to start: {message}"));
            Dispatcher.BeginInvoke(() => _vm!.ReportError(Loc.F("S.Error.DiscoveryFailedFmt", message)));
        }, TaskContinuationOptions.OnlyOnFaulted);

        bool startHidden = _settings.StartMinimized || StartupManager.LaunchedAtStartup(e.Args);
        if (!startHidden) ShowMain();
    }

    private sealed record Services(
        IDeviceDiscovery Discovery,
        IStreamController Stream,
        IAudioSourceProvider Audio,
        ILevelSource Level,
        IDiagnosticsSource Diagnostics,
        INetworkProbe Probe);

    /// <summary>
    /// **集成点。** 把真的协议栈 / 采集 / DSP 接起来。
    ///
    /// 不引 DI 容器：这个应用的对象图就是「一个发现器 + 一个音源提供者 + 一个会话控制器
    /// + 两个数据源」，手工 new 反而让生命周期一目了然。
    ///
    /// 设 <c>HOMEPODCAST_FAKE_SERVICES=1</c> 可以退回全套 <c>DesignTime*</c> 假实现，
    /// 用来在没有 HomePod 的机器上调界面。
    /// </summary>
    private Services BuildServices()
    {
        if (Environment.GetEnvironmentVariable("HOMEPODCAST_FAKE_SERVICES") == "1")
            return BuildFakeServices(demo: null);

        // 事件同时写一份到磁盘（%APPDATA%\HomePodCast\logs，按天一个文件，留 7 天）。
        // 以前只有内存里的 500 条：「昨晚不知道什么时候没声音了」这种事，等发现时早就被冲掉了。
        _log = new SessionLog(SessionLog.DefaultDirectory);
        _log.Write(Msg.T($"启动 HomePod Cast {typeof(App).Assembly.GetName().Version}，", $"Starting HomePod Cast {typeof(App).Assembly.GetName().Version}, ")
                   + Msg.T($"延迟档缓冲提前量 {_settings!.LatencyFrames * 1000 / 44100} ms，音源 {_settings.SourceKind}", $"latency preset lead {_settings!.LatencyFrames * 1000 / 44100} ms, source {_settings.SourceKind}"));

        var discovery = new MdnsDeviceDiscovery();
        var audio = new WasapiAudioSourceProvider();
        var controller = new AirplayStreamController(audio.CreateCapture, _settings!, _log.Write, audio);

        // 音源变了（用户换了音源，或默认播放设备换了采样率）：只换采集器，会话不动。
        // 以前这里是「停止推流 → 开始推流」，而停了再开的会话时间轴是坏的 —— 换一次音源就没声音了。
        audio.CaptureInvalidated += (_, _) =>
        {
            if (controller.Snapshot.State != SessionState.Streaming) return;
            _ = controller.RestartCaptureAsync(Msg.T("音源或音频设备变了", "source or audio device changed"));
        };

        // 必须在第一次推流之前把音源选出来，否则 CreateCapture 会抛
        // "还没有选择音源"——症状是连上了、一按开始推流就失败。
        _ = audio.RestoreAsync(_settings!, _log.Write);

        _disposables = [discovery, controller, audio];
        return new Services(
            discovery, controller, audio,
            new StreamLevelSource(controller),
            new StreamDiagnosticsSource(controller, _log, _settings!),
            new PingNetworkProbe(log: _log.Write));
    }

    /// <summary>
    /// 全套 <c>DesignTime*</c> 假实现：不开 socket、不碰音频设备。<paramref name="demo"/> 非空（<c>--ui-demo</c>）时
    /// 再收两处：连上就接着推流（和真程序的默认行为一致），导出的诊断落到演示用的临时目录而不是桌面。
    /// </summary>
    private Services BuildFakeServices(DemoOptions? demo)
    {
        var fakeDiscovery = new DesignTimeDeviceDiscovery();
        var fakeStream = new DesignTimeStreamController { StreamOnConnect = demo is not null };
        var fakeDiagnostics = new DesignTimeDiagnosticsSource { ExportDirectory = demo?.Directory };
        _disposables = [fakeDiscovery, fakeStream];
        return new Services(fakeDiscovery, fakeStream, new DesignTimeAudioSourceProvider(),
                            new DesignTimeLevelSource(), fakeDiagnostics, new DesignTimeNetworkProbe());
    }

    // ================= 主窗口：新界面，起不来就退回经典界面 =================
    private Window CreateMainWindow(bool forceClassic)
    {
        if (!forceClassic)
        {
            string? why;
            try
            {
                if (WebShellWindow.IsAvailable(out why))
                {
                    var web = new WebShellWindow(_vm!, _settings!, _store!, _theme!,
                        new WebShellOptions { RegisterHotkey = RegisterHotkey });
                    web.CloseRequested += OnMainCloseRequested;
                    web.InitializationFailed += OnWebShellFailed;
                    return web;
                }
            }
            catch (Exception ex)
            {
                why = $"{ex.GetType().Name}: {ex.Message}";
            }
            _log?.Write(Msg.T($"新界面用不了（{why}），改用经典界面", $"New UI unavailable ({why}), using the classic UI"));
        }

        var classic = new ClassicWindow(_vm!, _settings!, _store!, _theme!);
        classic.CloseRequested += OnMainCloseRequested;
        return classic;
    }

    /// <summary>
    /// 新界面是窗口第一次显示时才真正建起来的（见 <see cref="WebShellWindow"/>），所以「起不来」可能发生在启动之后。
    /// 那时把主窗口换成经典界面，用户看到的是界面换了样子，而不是一扇空窗。
    /// </summary>
    private void OnWebShellFailed(object? sender, Exception ex)
    {
        if (sender is not WebShellWindow web || !ReferenceEquals(web, _main)) return;

        if (_demo is not null)
        {
            DemoLog($"! web shell failed: {ex}");
            Environment.ExitCode = 2;
            ExitApp();
            return;
        }

        _log?.Write(Msg.T($"新界面起不来（{ex.GetType().Name}: {ex.Message}），改用经典界面", $"New UI failed to start ({ex.GetType().Name}: {ex.Message}), using the classic UI"));
        bool wasVisible = web.IsVisible;
        var classic = new ClassicWindow(_vm!, _settings!, _store!, _theme!);
        classic.CloseRequested += OnMainCloseRequested;
        _main = classic;
        web.CloseForReal();
        if (wasVisible) ShowMain();
    }

    /// <summary>设置页里改了全局热键：当场重新注册。空串 = 注销。返回 false = 这个组合注册不上。</summary>
    private bool RegisterHotkey(string gesture)
    {
        if (_hotkey is null) return false;
        if (string.IsNullOrWhiteSpace(gesture)) { _hotkey.Unregister(); return true; }
        return _hotkey.Register(gesture);
    }

    // ================= --ui-demo =================
    private void StartDemo(string[] args)
    {
        DemoOptions demo = DemoOptions.Parse(args);
        _demo = demo;

        // 演示不许碰用户的东西：自启项只动内存里的标志，设置落在临时目录，不建托盘、不注册热键、不写会话日志。
        StartupManager.DryRun = true;
        Directory.CreateDirectory(demo.Directory);
        if (demo.LogPath is { } logPath)
        {
            try
            {
                if (Path.GetDirectoryName(Path.GetFullPath(logPath)) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
                _demoLog = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                {
                    AutoFlush = true,
                };
            }
            catch { /* 日志开不了不该拦住演示 */ }
        }
        DemoLog($"# demo start, args: {string.Join(' ', args)}");
        SetTaskbarIdentity("HomePodCast.Demo");   // 演示窗口不和正式那一份并到同一个任务栏按钮里

        DispatcherUnhandledException += (_, a) =>
        {
            DemoLog($"! unhandled: {a.Exception}");
            a.Handled = true;
            // 离屏跑的时候没有人看得见弹窗：记下来，带错误码退出
            if (demo.Offscreen) { Environment.ExitCode = 3; ExitApp(); }
            else MessageBox.Show(a.Exception.ToString(), "HomePod Cast", MessageBoxButton.OK, MessageBoxImage.Error);
        };
        AsyncRelayCommand.UnhandledCommandException += (_, ex) => DemoLog($"! command: {ex}");

        _store = new SettingsStore(Path.Combine(demo.Directory, "settings.json"));
        // 每次都从出厂默认开始（不读上一次演示留下的文件），截图才可重复
        _settings = new AppSettings { LatencyModel = SettingsStore.CurrentLatencyModel };
        if (demo.Theme == "dark") _settings.Theme = AppTheme.Dark;
        else if (demo.Theme == "light") _settings.Theme = AppTheme.Light;
        if (demo.Lang is { } lang)
            _settings.UiLanguage = lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : "en-US";

        var merged = Resources.MergedDictionaries;
        merged.Add(new ResourceDictionary { Source = new Uri("Themes/Tokens.Dark.xaml", UriKind.Relative) });
        merged.Add(new ResourceDictionary { Source = new Uri("Themes/Controls.xaml", UriKind.Relative) });
        merged.Add(new ResourceDictionary { Source = new Uri(Loc.ChineseUri, UriKind.Relative) });

        Loc.Initialize(_settings.UiLanguage);
        _theme = new ThemeService();
        _theme.Initialize(_settings.Theme);

        var services = BuildFakeServices(demo);
        _vm = new MainViewModel(
            services.Discovery, services.Stream, services.Audio, services.Level,
            services.Diagnostics, services.Probe, _settings, _store, _theme);

        if (demo.Classic)
        {
            var classic = new ClassicWindow(_vm, _settings, _store, _theme);
            classic.CloseRequested += OnMainCloseRequested;
            _main = classic;
        }
        else
        {
            if (!WebShellWindow.IsAvailable(out string? why))
            {
                DemoLog($"! web shell unavailable: {why}");
                Environment.ExitCode = 2;
                Shutdown(2);
                return;
            }
            var web = new WebShellWindow(_vm, _settings, _store, _theme, new WebShellOptions
            {
                Demo = true,
                Offscreen = demo.Offscreen,
                DevToolsPort = demo.DevToolsPort,
                UserDataFolder = Path.Combine(demo.Directory, "WebView2"),
                Log = _demoLog is null ? null : DemoLog,
                Steps = demo.Steps,
                Toggle = ToggleMain,
                Quit = code => { Environment.ExitCode = code; ExitApp(); },
            });
            web.CloseRequested += OnMainCloseRequested;
            web.InitializationFailed += OnWebShellFailed;
            _main = web;
        }

        _ = services.Discovery.StartAsync();

        if (demo.Offscreen)
        {
            // 离屏的窗口没人能点关闭：脚本没把它收掉的话，两分钟后自己走，别留一个看不见的进程
            var watchdog = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(120) };
            watchdog.Tick += (_, _) =>
            {
                watchdog.Stop();
                DemoLog("! watchdog: 120 s, quitting");
                Environment.ExitCode = 4;
                ExitApp();
            };
            watchdog.Start();
        }

        ShowMain();
    }

    private void DemoLog(string line)
    {
        try { _demoLog?.WriteLine($"{_demoClock.ElapsedMilliseconds,7} {line}"); }
        catch { /* 日志写不进去就算了 */ }
    }

    /// <summary>
    /// 任务栏按钮用哪张图标：没有明确身份的进程，任务栏按 exe 的路径去系统的图标缓存里取 —— exe 原地换新之后，
    /// 缓存里往往还是旧图标，于是窗口明明已经是新图标，任务栏上却还是旧的。给进程一个明确的身份（AppUserModelID）之后，
    /// 任务栏改用窗口自己报上来的图标，和缓存无关。必须在创建任何窗口之前调用。
    /// </summary>
    private static void SetTaskbarIdentity(string id)
    {
        try { HomePodCast.App.Interop.Win32.SetCurrentProcessExplicitAppUserModelID(id); }
        catch { /* 设不上就按老样子，不该拦住启动 */ }
    }

    // ================= 托盘宿主窗口的消息 =================
    private IntPtr TrayHostWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (SingleInstance.IsWakeMessage(msg))
        {
            // 第二实例已经先调过 AllowSetForegroundWindow(ASFW_ANY)，这里能抢到前台。
            ShowMain();
            handled = true;
            return IntPtr.Zero;
        }

        if (GlobalHotkey.IsOurHotkey(msg, wParam))
        {
            ToggleMain();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == Win32.WM_SETTINGCHANGE)
        {
            // lParam 指向一个区域名。系统明暗切换时是 "ImmersiveColorSet"。
            // 别去比较字符串以外的东西：这条消息还会因为其他上百种设置变化而发过来。
            string? area = lParam == IntPtr.Zero ? null : System.Runtime.InteropServices.Marshal.PtrToStringUni(lParam);
            if (string.Equals(area, "ImmersiveColorSet", StringComparison.Ordinal))
            {
                _theme?.OnSystemThemeMaybeChanged();
                _tray?.RefreshIcon();
            }
            return IntPtr.Zero;
        }

        if (msg == Win32.WM_DPICHANGED)
        {
            _tray?.RefreshIcon();
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    // ================= 窗口显隐 =================
    //
    // 显示 / 隐藏主窗口**不许重入**。Show()、Hide() 途中窗口管理器要等别的进程回话（新界面的网页是另一个进程的子窗口），
    // 这时别的线程发来的消息会当场插进来处理 —— 比如同一次托盘点击的第二条通知。要是它在 Show() 做到一半时
    // 又来一个 Hide()，WPF 的记账和真窗口就对不上了：窗口显示着，里面的网页却按「隐藏」处理，成了一扇黑窗口；
    // 或者反过来，之后最小化、关闭都不听使唤。所以进行中再来的请求：开关类的丢掉（只可能是回声），
    // 「显示」类的（第二实例唤起、托盘菜单）记下来，做完补一次。
    private bool _switching;
    private bool _showAgain;

    private void ShowMain()
    {
        if (_main is null) return;
        if (_switching) { _showAgain = true; return; }
        _switching = true;
        try
        {
            // 离屏演示：只显示，不激活、不抢前台
            WindowActivation.ForceShow(_main, activate: _demo is not { Offscreen: true });
        }
        finally { _switching = false; }
        FlushPendingShow();
    }

    private void HideMain()
    {
        if (_main is null || _switching) return;
        _switching = true;
        try { WindowActivation.Hide(_main); }
        finally { _switching = false; }
        FlushPendingShow();
    }

    private void FlushPendingShow()
    {
        if (!_showAgain) return;
        _showAgain = false;
        Dispatcher.BeginInvoke(new Action(ShowMain));
    }

    private void ToggleMain()
    {
        if (_main is null || _switching) return;
        if (WindowActivation.IsShown(_main)) HideMain();
        else ShowMain();
    }

    private void OpenSettings()
    {
        if (_vm is not null) _vm.IsSettingsOpen = true;
        ShowMain();
    }

    /// <summary>关闭按钮：默认收进托盘，首次收进去时气泡提示一次（ui-spec 第 1 节）。</summary>
    private void OnMainCloseRequested(object? sender, EventArgs e)
    {
        if (_settings is null || _main is null) return;

        // 演示没有托盘：关窗口就是退出
        if (_demo is not null || _settings.CloseAction == CloseAction.Exit) { ExitApp(); return; }

        HideMain();
        if (!_settings.CloseToTrayHintShown && _settings.BalloonNotifications)
        {
            _settings.CloseToTrayHintShown = true;
            _store?.Save(_settings);
            _tray?.ShowBalloon(Loc.T("S.Tray.CloseHintTitle"), Loc.T("S.Tray.CloseHintText"));
        }
    }

    private void ExitApp()
    {
        (_main as IShellWindow)?.CloseForReal();
        Shutdown(Environment.ExitCode);
    }

    private void OnExit(object sender, ExitEventArgs e)
    {
        _hotkey?.Dispose();
        _vm?.Dispose();
        // 不 Dispose 托盘会在通知区留一个「幽灵图标」，要用户鼠标划过才消失。
        _tray?.Dispose();
        foreach (var d in _disposables) d?.Dispose();
        _instance?.Dispose();
        try { _demoLog?.Dispose(); } catch { /* 退出路径 */ }
    }
}

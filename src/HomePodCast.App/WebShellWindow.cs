using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using HomePodCast.App.Interop;
using HomePodCast.App.Localization;
using HomePodCast.App.Services;
using HomePodCast.App.ViewModels;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace HomePodCast.App;

/// <summary>主窗口对组合根露出的那一小面：新旧两套界面都实现它，<see cref="App"/> 里的显隐 / 托盘 / 关闭逻辑不用分情况。</summary>
public interface IShellWindow
{
    /// <summary>关闭按钮（或 Alt+F4）被按下。由 <see cref="App"/> 决定是收进托盘还是真退出。</summary>
    event EventHandler? CloseRequested;

    /// <summary>App 决定真退出时调用：摘掉拦截再关。</summary>
    void CloseForReal();
}

/// <summary><see cref="WebShellWindow"/> 的启动选项。平时全用默认值；<c>--ui-demo</c> 才会填后面那些。</summary>
public sealed class WebShellOptions
{
    /// <summary>重新注册全局热键（见 <see cref="WebBridge.Host.RegisterHotkey"/>）。null = 不注册。</summary>
    public Func<string, bool>? RegisterHotkey { get; init; }
    public bool Demo { get; init; }
    /// <summary>窗口放到所有屏幕之外，不抢焦点、不进任务栏和 Alt+Tab。</summary>
    public bool Offscreen { get; init; }
    public int DevToolsPort { get; init; }
    /// <summary>WebView2 的用户数据目录。null = <c>%APPDATA%\HomePodCast\WebView2</c>。</summary>
    public string? UserDataFolder { get; init; }
    public Action<string>? Log { get; init; }
    public IReadOnlyList<DemoStep> Steps { get; init; } = [];
    /// <summary>演示脚本里的 tray：等同点一下托盘图标（<see cref="App"/> 把它真正的开关主窗口那一手传进来）。</summary>
    public Action? Toggle { get; init; }
    /// <summary>演示脚本里的 quit：带退出码结束进程。</summary>
    public Action<int>? Quit { get; init; }
}

/// <summary>
/// 新界面的窗口：一个很薄的 WPF 外壳，里面是 WebView2，页面是 src/HomePodCast.Web 打出来的那一页。
/// 业务逻辑一概不在这里（在 <see cref="MainViewModel"/>），页面和视图模型之间的来回也不在这里（在 <see cref="WebBridge"/>）；
/// 这里只管窗口本身：无边框 + Win11 圆角、位置记忆、缩放、显隐时让网页那边歇着。
///
/// 几件不显然的事：
/// <list type="bullet">
/// <item><b>WebView2 四周留 <see cref="Inset"/> 像素。</b>WebView2 是个子窗口，鼠标落在它身上时消息到不了 WPF，
///   WindowChrome 的缩放边框就失灵了。所以在它外面留一圈和页面同色的边，缩放热区落在这一圈上。
///   代价是页面比窗口四边各小这么多。</item>
/// <item><b>拖动窗口归页面管。</b>页面顶栏标了 <c>-webkit-app-region: drag</c>，开
///   <c>IsNonClientRegionSupportEnabled</c> 之后 WebView2 会把那一带当标题栏。</item>
/// <item><b>懒创建。</b>WebView2 要起好几个进程，开机自启收进托盘时没人看，窗口第一次显示才建。
///   收进托盘几秒后让它挂起（TrySuspendAsync），再显示时恢复并让桥把状态整份补发。</item>
/// <item><b>不要 Mica。</b>窗口底色 = 页面底色（墨 / 象牙），跟着明暗换。</item>
/// </list>
/// </summary>
public sealed class WebShellWindow : Window, IShellWindow
{
    /// <summary>页面的虚拟来源。没有任何真的网络请求：这个域名下的请求全由 <see cref="OnWebResourceRequested"/> 就地回答。</summary>
    public const string Origin = "https://app.homepodcast";

    private const double Inset = 5;

    // 和页面 app.css 里的 --bg 对齐（夜里的墙 #0e0f12 / 白天的墙 #efeeeb）
    private static readonly Color DarkBackground = Color.FromRgb(0x0e, 0x0f, 0x12);
    private static readonly Color LightBackground = Color.FromRgb(0xef, 0xee, 0xeb);

    private const string ResponseHeaders =
        "Content-Type: text/html; charset=utf-8\r\n"
        + "Cache-Control: no-store\r\n"
        + "X-Content-Type-Options: nosniff\r\n"
        // 页面是自包含的一页（脚本、样式、贴图都内联），不该碰任何外部地址
        + "Content-Security-Policy: default-src 'self' 'unsafe-inline' data: blob:; connect-src 'self' data: blob:; "
        + "object-src 'none'; frame-src 'none'; base-uri 'none'; form-action 'none'";

    private readonly MainViewModel _vm;
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly ThemeService _theme;
    private readonly WebShellOptions _options;
    private readonly Grid _root = new();

    private WebView2? _web;
    private CoreWebView2Environment? _environment;
    private WebBridge? _bridge;
    private DispatcherTimer? _suspendTimer;
    private DispatcherTimer? _saveTimer;
    private bool _initStarted;
    private bool _pageReady;
    private bool _scriptStarted;
    private bool _failed;
    private int _reloads;

    public event EventHandler? CloseRequested;

    /// <summary>WebView2 起不来，或者跑着跑着整个没了。<see cref="App"/> 收到后换成经典界面。</summary>
    public event EventHandler<Exception>? InitializationFailed;

    public WebShellWindow(MainViewModel vm, AppSettings settings, SettingsStore store, ThemeService theme,
                          WebShellOptions? options = null)
    {
        _vm = vm;
        _settings = settings;
        _store = store;
        _theme = theme;
        _options = options ?? new WebShellOptions();

        Title = "HomePod Cast";
        Width = 420;
        Height = 720;
        MinWidth = 380;
        MinHeight = 600;
        MaxWidth = 560;
        MaxHeight = 900;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Content = _root;

        // GlassFrameThickness 至少一边非零，否则 WPF 不再向 DWM 要框架，Win11 的圆角和投影会一起消失
        //（和经典界面同一条经验）。CaptionHeight = 0：标题栏的拖动感应带不归 WPF 管，归页面。
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
            NonClientFrameEdges = NonClientFrameEdges.None,
        });

        if (_options.Offscreen)
        {
            // 自动化核对：别出现在用户眼前，别抢焦点。
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth + 200;
            Top = SystemParameters.VirtualScreenTop;
            ShowActivated = false;
            ShowInTaskbar = false;
        }
        else
        {
            RestorePlacement();
        }

        ApplyTheme();

        SourceInitialized += OnSourceInitialized;
        Closing += OnClosing;
        Closed += OnClosed;
        IsVisibleChanged += (_, _) => OnActiveMaybeChanged();
        StateChanged += (_, _) => OnActiveMaybeChanged();
        LocationChanged += (_, _) => SavePlacementDebounced();
        SizeChanged += (_, _) => SavePlacementDebounced();
        Activated += (_, _) => FocusPage();
        _theme.EffectiveThemeChanged += OnThemeChanged;

        try
        {
            byte[] png = Convert.FromBase64String(Assets.EmbeddedAssetData.AppPng256);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = new MemoryStream(png);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            Icon = bmp;   // 任务栏 / Alt+Tab 图标
        }
        catch { /* 图标解不出来不该拦住窗口显示 */ }
    }

    /// <summary>
    /// 这台机器上新界面能不能用：页面打进来了，并且装着 WebView2 运行时（Win11 自带；Win10 通常随 Edge 装上）。
    /// 很便宜（读注册表 + 加载 WebView2Loader.dll），启动时问一次。
    /// </summary>
    public static bool IsAvailable(out string? reason)
    {
        reason = null;
        if (!WebPage.Exists) { reason = Msg.T("界面页面没有打进程序", "the UI page is missing from the program"); return false; }
        try
        {
            string? version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            if (!string.IsNullOrEmpty(version)) return true;
            reason = Msg.T("没有找到 WebView2 运行时", "the WebView2 Runtime was not found");
            return false;
        }
        catch (Exception ex)
        {
            reason = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private void Log(string message) => _options.Log?.Invoke(message);

    // ================= 窗口观感 =================

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        WindowEffects.SetCorner(hwnd, Win32.DWMWCP_ROUND);

        // 这扇窗有最大尺寸（560×900），「最大化」只会得到一个贴在屏幕左上角的怪样子：
        // 把最大化按钮位去掉，双击顶栏、Win+↑、拖到屏幕顶端就都不会触发它了。
        long style = GetWindowLongPtrW(hwnd, GWL_STYLE).ToInt64();
        SetWindowLongPtrW(hwnd, GWL_STYLE, new IntPtr(style & ~WS_MAXIMIZEBOX));

        if (_options.Offscreen)
        {
            long ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtrW(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
        }

        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        ApplyTheme();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_SYSCOMMAND && ((long)wParam & 0xFFF0) == SC_MAXIMIZE)
            handled = true;     // 兜底：不管从哪条路来的最大化都不接
        else if ((msg == DemoTrayMessage || msg == DemoTrayRawMessage) && _options.Demo)
        {
            // 和真托盘图标同一条路：先去重（TrayIcon 里也是这个 ClickCoalescer），再开关主窗口。raw 那条跳过去重，单看 App 的防重入。
            if (msg == DemoTrayRawMessage || _demoClicks.Accept()) _options.Toggle?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private Color BackgroundColor => _theme.IsDark ? DarkBackground : LightBackground;

    private void ApplyTheme()
    {
        Color c = BackgroundColor;
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        Background = brush;
        _root.Background = brush;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            WindowEffects.SetDarkMode(hwnd, _theme.IsDark);
            // WindowChrome 会把合成目标涂成透明（为了露出玻璃框）；这里涂回页面底色，
            // 拉大窗口时新露出来的那一条就是底色而不是黑的。
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
            {
                // 这扇窗里归 WPF 画的只有四周那圈 5 像素的纯色边。本机有虚拟显卡（远程控制软件装的）时 WPF 的硬件呈现
                // 会一个像素都画不出来，那圈边就成了和墙对不上的纯黑 / 纯白。让它走软件渲染：几乎不花力气，也不影响网页用显卡。
                target.RenderMode = RenderMode.SoftwareOnly;
                target.BackgroundColor = c;
            }
            // 换了呈现方式要重画一遍才看得见。窗口刚建好时这一刻太早（还没有第一帧），所以排到空闲时再画。
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME));
        }

        if (_web is not null)
        {
            _web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, c.R, c.G, c.B);
            try
            {
                if (_web.CoreWebView2 is { } core)
                    core.Profile.PreferredColorScheme = _theme.IsDark
                        ? CoreWebView2PreferredColorScheme.Dark
                        : CoreWebView2PreferredColorScheme.Light;
            }
            catch { /* 页面那头正在重启：下次建好时会再设 */ }
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyTheme();

    // ================= 显隐：网页那边跟着歇和醒 =================

    private bool IsActiveNow => IsVisible && WindowState != WindowState.Minimized;

    private void OnActiveMaybeChanged()
    {
        // 和经典界面同一个口径：只看显示没显示（最小化也算显示着），见 MainViewModel.IsWindowVisible
        _vm.IsWindowVisible = IsVisible;

        if (IsActiveNow)
        {
            _suspendTimer?.Stop();
            EnsureWebView();
            ResumePage();
            _bridge?.SetActive(true);
            ApplyTheme();   // 状态变化后 WindowChrome 会重设合成目标的底色，补一次
        }
        else
        {
            _bridge?.SetActive(false);
            if (_web is null) return;
            // 等一小会儿再挂起：托盘图标连点两下（收起又展开）不值得折腾一轮
            _suspendTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background,
                (_, _) => { _suspendTimer!.Stop(); SuspendPage(); }, Dispatcher);
            _suspendTimer.Stop();
            _suspendTimer.Start();
        }
    }

    private async void SuspendPage()
    {
        if (IsActiveNow || _web?.CoreWebView2 is not { } core) return;
        try
        {
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            bool ok = await core.TrySuspendAsync();
            Log($"# suspend -> {ok}");
        }
        catch (Exception ex)
        {
            // 最小化时 WebView2 认为自己还「可见」，会拒绝挂起：没关系，桥那边已经不推了
            Log($"# suspend failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void ResumePage()
    {
        if (_web?.CoreWebView2 is not { } core) return;
        try
        {
            if (core.IsSuspended) { core.Resume(); Log("# resume"); }
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
        }
        catch (Exception ex) { Log($"# resume failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    private void FocusPage()
    {
        if (_options.Offscreen || _web?.CoreWebView2 is null) return;
        try { _web.Focus(); } catch { /* 正在关窗口 */ }
    }

    // ================= WebView2 =================

    private async void EnsureWebView()
    {
        if (_initStarted) return;
        _initStarted = true;
        try
        {
            string userData = _options.UserDataFolder ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), SettingsStore.ProfileName, "WebView2");
            Directory.CreateDirectory(userData);

            var args = new List<string>();
            // 「软件渲染」对这套界面的含义：网页内核不用显卡。改了要重启才生效（和原来一样）。
            if (_settings.SoftwareRendering || Environment.GetEnvironmentVariable("HOMEPODCAST_SOFTWARE_RENDER") == "1")
                args.Add("--disable-gpu");
            if (_options.Offscreen)
            {
                // 窗口在屏幕外时 Chromium 会判它「被遮住了」而停止渲染，截图就是一片空白
                args.Add("--disable-features=CalculateNativeWinOcclusion");
                args.Add("--disable-backgrounding-occluded-windows");
                args.Add("--disable-renderer-backgrounding");
            }
            if (_options.Demo && _options.DevToolsPort > 0)
                args.Add($"--remote-debugging-port={_options.DevToolsPort}");

            var environmentOptions = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = string.Join(' ', args),
                Language = Loc.CurrentCulture,
            };
            _environment = await CoreWebView2Environment.CreateAsync(null, userData, environmentOptions);

            Color c = BackgroundColor;
            _web = new WebView2
            {
                Margin = new Thickness(Inset),
                DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, c.R, c.G, c.B),
                AllowExternalDrop = false,
            };
            _root.Children.Add(_web);
            await _web.EnsureCoreWebView2Async(_environment);
            if (_failed) return;

            CoreWebView2 core = _web.CoreWebView2;
            Log($"# webview2 {_environment.BrowserVersionString}, page {WebPage.Describe()}, args [{environmentOptions.AdditionalBrowserArguments}]");

            CoreWebView2Settings s = core.Settings;
            s.AreDefaultContextMenusEnabled = false;
            s.IsStatusBarEnabled = false;
            s.IsZoomControlEnabled = false;
            s.IsPinchZoomEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsSwipeNavigationEnabled = false;
            s.IsGeneralAutofillEnabled = false;
            s.IsPasswordAutosaveEnabled = false;
            s.AreDefaultScriptDialogsEnabled = false;
            s.IsBuiltInErrorPageEnabled = false;
            s.AreHostObjectsAllowed = false;
            s.IsReputationCheckingRequired = false;
            s.AreDevToolsEnabled = _options.Demo;
            s.IsWebMessageEnabled = true;
            s.IsNonClientRegionSupportEnabled = true;    // 页面顶栏的 app-region: drag 负责拖动窗口
            core.Profile.PreferredColorScheme = _theme.IsDark
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;

            core.AddWebResourceRequestedFilter(Origin + "/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnFrameNavigationStarting;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.WebMessageReceived += OnWebMessageReceived;
            core.ProcessFailed += OnProcessFailed;
            core.NavigationCompleted += (_, e) =>
                Log($"# navigation completed: success={e.IsSuccess} status={e.HttpStatusCode} error={e.WebErrorStatus}");

            _bridge = new WebBridge(_vm, _settings, _theme, new WebBridge.Host
            {
                Post = PostToPage,
                Minimize = () => WindowActivation.Minimize(this),
                Close = () => CloseRequested?.Invoke(this, EventArgs.Empty),
                RegisterHotkey = _options.RegisterHotkey,
                Demo = _options.Demo,
                Log = _options.Log,
            });
            _bridge.SetActive(IsActiveNow);

            // 起始明暗写在地址里：页面第一帧就是对的颜色，不用等桥的第一份状态
            core.Navigate($"{Origin}/index.html?theme={(_theme.IsDark ? "dark" : "light")}");
            if (IsActive) FocusPage();
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void Fail(Exception ex)
    {
        if (_failed) return;
        _failed = true;
        Log($"# failed: {ex.GetType().Name}: {ex.Message}");
        InitializationFailed?.Invoke(this, ex);
    }

    private void PostToPage(string json) => _web?.CoreWebView2?.PostWebMessageAsJson(json);

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (_environment is null) return;
        try
        {
            string path = new Uri(e.Request.Uri).AbsolutePath;
            bool isPage = path is "/" or "/index.html";
            if (isPage && string.Equals(e.Request.Method, "GET", StringComparison.OrdinalIgnoreCase)
                && WebPage.Open() is { } content)
            {
                e.Response = _environment.CreateWebResourceResponse(content, 200, "OK", ResponseHeaders);
                return;
            }
        }
        catch (Exception ex) { Log($"# resource error: {ex.Message}"); }
        e.Response = _environment.CreateWebResourceResponse(null, 404, "Not Found", "Cache-Control: no-store");
    }

    private static bool IsOurs(string uri) => uri.StartsWith(Origin + "/", StringComparison.OrdinalIgnoreCase);

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        // 这扇窗只显示自己那一页。页面里就算冒出一个外链，也不在这里打开。
        if (!IsOurs(e.Uri)) { e.Cancel = true; Log($"# blocked navigation: {e.Uri}"); return; }
        _pageReady = false;
        _bridge?.OnPageUnloaded();
    }

    private void OnFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        string uri = e.Uri;
        bool local = IsOurs(uri) || uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                     || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                     || uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase);
        if (!local) e.Cancel = true;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsOurs(e.Source)) return;
        string json;
        try { json = e.WebMessageAsJson; }
        catch { return; }

        _bridge?.OnMessage(json);

        if (!_pageReady && json.Contains("\"ready\"", StringComparison.Ordinal))
        {
            _pageReady = true;
            _reloads = 0;
            if (IsActive) FocusPage();
            StartDemoScript();
        }
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        Log($"# process failed: {e.ProcessFailedKind} ({e.Reason})");
        switch (e.ProcessFailedKind)
        {
            case CoreWebView2ProcessFailedKind.RenderProcessExited:
            case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
                // 页面那个进程没了：重新加载。它回来会再报 ready，桥把状态整份补发，用户看到的只是闪一下。
                _pageReady = false;
                _bridge?.OnPageUnloaded();
                if (++_reloads > 3) { Fail(new InvalidOperationException(Msg.T("界面进程反复崩溃", "the UI process keeps crashing"))); break; }
                try { _web?.CoreWebView2?.Reload(); }
                catch (Exception ex) { Fail(ex); }
                break;

            case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                Fail(new InvalidOperationException(Msg.T("WebView2 浏览器进程退出了", "the WebView2 browser process exited")));
                break;

            // 其余（GPU、工具进程）Chromium 自己会重启
        }
    }

    // ================= 位置记忆（和经典界面同一组设置字段）=================

    private void RestorePlacement()
    {
        if (_settings.WindowWidth > 0) Width = Math.Clamp(_settings.WindowWidth, MinWidth, MaxWidth);
        if (_settings.WindowHeight > 0) Height = Math.Clamp(_settings.WindowHeight, MinHeight, MaxHeight);

        if (_settings.WindowLeft is not { } left || _settings.WindowTop is not { } top) return;

        // 上次的位置可能落在一块已经拔掉的显示器上：和所有屏幕的并集还有交集才认，否则居中。
        var screens = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                               SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (!screens.IntersectsWith(new Rect(left, top, Width, Height))) return;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = left;
        Top = top;
    }

    /// <summary>拖动窗口时 LocationChanged 每帧都在触发：延迟 500 ms 合并成一次落盘。</summary>
    private void SavePlacementDebounced()
    {
        if (_options.Offscreen || WindowState != WindowState.Normal) return;
        _saveTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background,
            (_, _) => { _saveTimer!.Stop(); SavePlacement(); }, Dispatcher);
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SavePlacement()
    {
        if (_options.Offscreen || WindowState != WindowState.Normal) return;
        _settings.WindowLeft = Left;
        _settings.WindowTop = Top;
        _settings.WindowWidth = Width;
        _settings.WindowHeight = Height;
        _store.Save(_settings);
    }

    // ================= 关闭 =================

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SavePlacement();
        // Alt+F4 / 系统的关闭走这里；和页面上的关闭按钮一样交给 App 决定。真退出时 App 会先把这个事件摘掉再 Close()。
        if (CloseRequested is not null)
        {
            e.Cancel = true;
            CloseRequested.Invoke(this, EventArgs.Empty);
        }
    }

    public void CloseForReal()
    {
        CloseRequested = null;
        Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _suspendTimer?.Stop();
        _saveTimer?.Stop();
        _theme.EffectiveThemeChanged -= OnThemeChanged;
        _bridge?.Dispose();
        _bridge = null;
        try { _web?.Dispose(); } catch { /* 退出路径，尽力而为 */ }
        _web = null;
    }

    // ================= 演示脚本（--ui-demo --demo-do …）=================

    private void StartDemoScript()
    {
        if (_scriptStarted || _options.Steps.Count == 0) return;
        _scriptStarted = true;
        foreach (DemoStep step in _options.Steps)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(Math.Max(1, step.AtMs)),
            };
            timer.Tick += async (_, _) =>
            {
                timer.Stop();
                try { await RunDemoStep(step); }
                catch (Exception ex) { Log($"# step {step.Action} failed: {ex.GetType().Name}: {ex.Message}"); }
            };
            timer.Start();
        }
    }

    private async Task RunDemoStep(DemoStep step)
    {
        string arg = step.Arg ?? "";
        Log($"# step @{step.AtMs} {step.Action}{(arg.Length > 0 ? "=" + arg : "")}");
        switch (step.Action)
        {
            case "shot":
                if (_web?.CoreWebView2 is { } core)
                {
                    EnsureParent(arg);
                    await using (FileStream file = File.Create(arg))
                        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, file);
                    Log($"# shot saved {arg}");
                }
                break;
            case "winshot": CaptureWindow(arg); break;
            case "tray":
            {
                // 托盘图标被点一下时，资源管理器先后送来两条通知（WM_LBUTTONUP、NIN_SELECT），而且是从它的线程
                // **发送**过来的（SendNotifyMessage），不是投递：我们这边处理第一条、在跨进程的窗口调用里等对方回话时，
                // 第二条会当场插进来（重入）。这里照样从另一个线程发两条，才和真机上是一回事。
                // tray = 两条都过去重（和真托盘一样）；tray=raw = 两条都不去重，单看 App 那层防重入顶不顶得住。
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                int message = arg == "raw" ? DemoTrayRawMessage : DemoTrayMessage;
                _ = Task.Run(() => { for (int i = 0; i < 2; i++) SendNotifyMessageW(hwnd, message, IntPtr.Zero, IntPtr.Zero); });
                break;
            }
            case "hide": Hide(); break;
            case "show": Show(); break;
            case "min": WindowActivation.Minimize(this); break;
            case "restore": WindowState = WindowState.Normal; break;
            case "settings": _vm.IsSettingsOpen = true; break;
            case "main": _vm.IsSettingsOpen = false; break;
            case "theme": _vm.Settings.ThemeIndex = arg switch { "light" => 1, "dark" => 2, _ => 0 }; break;
            case "lang": _vm.Settings.LanguageIndex = arg switch { "zh-CN" => 1, "en-US" => 2, _ => 0 }; break;
            case "size":
            {
                string[] wh = arg.Split('x', 'X');
                if (wh.Length == 2 && double.TryParse(wh[0], out double w) && double.TryParse(wh[1], out double h))
                {
                    Width = Math.Clamp(w, MinWidth, MaxWidth);
                    Height = Math.Clamp(h, MinHeight, MaxHeight);
                }
                break;
            }
            case "js":
            case "jsfile":
                if (_web?.CoreWebView2 is { } page)
                {
                    string script = step.Action == "jsfile" ? await File.ReadAllTextAsync(arg) : arg;
                    string result = await page.ExecuteScriptAsync(script);
                    Log($"# js = {result}");
                }
                break;
            case "quit":
                _options.Quit?.Invoke(0);
                break;
        }
    }

    private static void EnsureParent(string path)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    /// <summary>把整扇窗（WPF 那一圈边 + 网页）截成 PNG。窗口在屏幕外也能截（PrintWindow 让 DWM 把内容画进位图）。</summary>
    private void CaptureWindow(string path)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out RECT r)) return;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) return;

        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr dc = CreateCompatibleDC(screen);
        IntPtr bitmap = CreateCompatibleBitmap(screen, w, h);
        IntPtr old = SelectObject(dc, bitmap);
        try
        {
            bool ok = PrintWindow(hwnd, dc, PW_RENDERFULLCONTENT);
            SelectObject(dc, old);
            BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            EnsureParent(path);
            using FileStream file = File.Create(path);
            encoder.Save(file);
            Log($"# winshot saved {path} ({w}x{h}, printwindow={ok})");
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(dc);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    // ================= Win32 =================

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const long WS_MAXIMIZEBOX = 0x00010000;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const long WS_EX_NOACTIVATE = 0x08000000;
    private const long SC_MAXIMIZE = 0xF030;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int DemoTrayMessage = 0x8000 + 0x3A1;      // WM_APP + n：演示脚本的「点一下托盘图标」
    private const int DemoTrayRawMessage = 0x8000 + 0x3A2;   // 同上，但不过去重
    private readonly ClickCoalescer _demoClicks = ClickCoalescer.ForSystemDoubleClick();

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool SendNotifyMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    private const uint RDW_INVALIDATE = 0x1, RDW_ERASE = 0x4, RDW_FRAME = 0x400;
    [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr hWnd, IntPtr rect, IntPtr region, uint flags);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
}

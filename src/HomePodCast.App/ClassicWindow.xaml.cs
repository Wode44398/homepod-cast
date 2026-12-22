using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HomePodCast.App.Contracts;
using HomePodCast.App.Interop;
using HomePodCast.App.Services;
using HomePodCast.App.ViewModels;

namespace HomePodCast.App;

/// <summary>
/// 经典界面（原来的 XAML 主窗口）：自绘标题栏 + Win11 观感 + 位置记忆 + 键盘。
/// 现在是退路：WebView2 运行时不在、新界面初始化失败、或带 <c>--classic-ui</c> 启动时用它，平时用 <see cref="WebShellWindow"/>。
/// 业务逻辑一概不在这里，全在 <see cref="MainViewModel"/>。
/// </summary>
public partial class ClassicWindow : Window, IShellWindow
{
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly ThemeService _theme;
    private readonly MainViewModel _vm;

    /// <summary>关闭按钮被按下。由 <see cref="App"/> 决定是收进托盘还是真退出。</summary>
    public event EventHandler? CloseRequested;

    public ClassicWindow(MainViewModel vm, AppSettings settings, SettingsStore store, ThemeService theme)
    {
        _vm = vm;
        _settings = settings;
        _store = store;
        _theme = theme;

        InitializeComponent();
        DataContext = vm;

        RestorePlacement();

        SourceInitialized += OnSourceInitialized;
        ContentRendered += OnFirstContentRendered;
        Closing += OnClosing;
        // 收进托盘时界面上没有任何东西要刷新，告诉视图模型一声（见 MainViewModel.IsWindowVisible）。
        IsVisibleChanged += (_, _) => _vm.IsWindowVisible = IsVisible;
        LocationChanged += (_, _) => SavePlacementDebounced();
        SizeChanged += (_, _) => SavePlacementDebounced();
        PreviewKeyDown += OnPreviewKeyDown;

        _theme.EffectiveThemeChanged += OnThemeChanged;

        try
        {
            var png = System.Convert.FromBase64String(Assets.EmbeddedAssetData.AppPng256);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = new System.IO.MemoryStream(png);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            AppLogo.Source = bmp;
            Icon = bmp;   // 任务栏 / Alt+Tab 图标
        }
        catch { /* 图标解不出来不该拦住窗口显示 */ }
    }

    /// <summary>
    /// 首帧画完之后做一次渲染自检。<c>ContentRendered</c> 只保证"WPF 认为画完了"，
    /// 而我们要验的恰恰是"它以为画了但其实没输出"，所以再排一次低优先级 Dispatcher，
    /// 让合成器真的把这一帧交给 DWM 之后再取图。
    /// </summary>
    private void OnFirstContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstContentRendered;   // 只做一次

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
        {
            if (RenderHealthCheck.Check(this) != RenderHealthCheck.Result.RecoveredBySoftwareRendering)
                return;

            // 记住这台机器需要软件渲染，下次启动直接以软件模式起，省掉这一跳白屏。
            _settings.SoftwareRendering = true;
            _store.Save(_settings);
        });
    }

    // ================= Win11 观感 =================
    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        ApplyWindowEffects(hwnd);

        // WindowChrome 在 WindowState 变化后会重设 DwmExtendFrameIntoClientArea，
        // 把我们的 -1,-1,-1,-1 覆盖掉 —— 那会让 Mica 消失。所以状态一变就重设一次。
        StateChanged += (_, _) => ApplyWindowEffects(new WindowInteropHelper(this).Handle);

        // DPI 变了要重挑托盘图标的帧（由 App 处理），这里只需重建电平表位图。
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
    }

    /// <summary>
    /// 排障开关：<c>HOMEPODCAST_NO_BACKDROP=1</c> 跳过 Mica，客户区改刷不透明底色。
    ///
    /// 用来把「窗口一片纯色、什么都不画」这个症状二分定位：Mica 要求把 WPF 的合成目标
    /// 涂成透明并把玻璃框扩到整个客户区，这条路径在个别显卡/驱动状态下会连内容一起吞掉。
    /// 关掉它还不好，那问题就在渲染层（再试 <c>HOMEPODCAST_SOFTWARE_RENDER=1</c>）。
    /// </summary>
    private static readonly bool NoBackdrop =
        Environment.GetEnvironmentVariable("HOMEPODCAST_NO_BACKDROP") == "1";

    private void ApplyWindowEffects(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        // 关掉 backdrop 时仍然要暗色标题栏与圆角，只是不走"客户区涂透明"那条路。
        bool ok = WindowEffects.ApplyCore(
            hwnd, this, NoBackdrop ? Backdrop.None : Backdrop.Mica, _theme.IsDark, Win32.DWMWCP_ROUND)
            && !NoBackdrop;

        // Mica 拿不到时（Win10、Win11 21H2 那个 22000–22620 的空洞、高对比度）
        // 必须自己刷一层不透明底色，否则客户区会是**全透明**的（调研文档坑清单第 10 条）。
        BackdropLayer.SetResourceReference(BackgroundProperty,
            ok ? "Brush.Scrim" : "Brush.WindowBackground");
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        ApplyWindowEffects(new WindowInteropHelper(this).Handle);
        Meter.RefreshTheme();
        QueueChart.RefreshTheme();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_DPICHANGED)
        {
            // 位图要按新 DPI 重建，否则电平表会被拉伸成糊的。
            Dispatcher.BeginInvoke(() => Meter.RefreshTheme());
        }
        return IntPtr.Zero;
    }

    // ================= 位置记忆 =================
    private void RestorePlacement()
    {
        if (_settings.WindowWidth > 0) Width = Math.Clamp(_settings.WindowWidth, MinWidth, MaxWidth);
        if (_settings.WindowHeight > 0) Height = Math.Clamp(_settings.WindowHeight, MinHeight, MaxHeight);

        if (_settings.WindowLeft is not { } left || _settings.WindowTop is not { } top) return;

        // 上次的位置可能落在一块已经拔掉的显示器上。SystemParameters.VirtualScreen*
        // 是所有屏幕的并集矩形，只要还有交集就认，否则退回居中。
        var vs = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                          SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var want = new Rect(left, top, Width, Height);
        if (!vs.IntersectsWith(want)) return;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = left;
        Top = top;
    }

    private System.Windows.Threading.DispatcherTimer? _saveTimer;

    /// <summary>拖动窗口时 LocationChanged 每帧都在触发，直接落盘会把 SSD 写穿。延迟 500ms 合并。</summary>
    private void SavePlacementDebounced()
    {
        if (WindowState != WindowState.Normal) return;
        _saveTimer ??= new System.Windows.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(500), System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => { _saveTimer!.Stop(); SavePlacement(); }, Dispatcher);
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SavePlacement()
    {
        if (WindowState != WindowState.Normal) return;
        _settings.WindowLeft = Left;
        _settings.WindowTop = Top;
        _settings.WindowWidth = Width;
        _settings.WindowHeight = Height;
        _store.Save(_settings);
    }

    // ================= 标题栏按钮 =================
    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SavePlacement();
        // Alt+F4 / 系统菜单的关闭走这里；和标题栏 X 一样交给 App 决定。
        // 真退出时 App 会先把这个事件摘掉再 Close()。
        if (CloseRequested is not null)
        {
            e.Cancel = true;
            CloseRequested.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>App 决定真退出时调用：摘掉拦截再关。</summary>
    public void CloseForReal()
    {
        CloseRequested = null;
        Close();
    }

    // ================= 键盘（ui-spec 第 6 节）=================
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 空格 = 开始/停止推流，但输入框里的空格必须留给输入框。
        if (e.Key == Key.Space && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        {
            if (_vm.ToggleStreamCommand.CanExecute(null)) _vm.ToggleStreamCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _vm.IsSettingsOpen)
        {
            _vm.IsSettingsOpen = false;
            e.Handled = true;
            return;
        }
        // 上下方向键调音量（焦点不在滑条上时；在滑条上时交给滑条自己处理）。
        if (Keyboard.FocusedElement is System.Windows.Controls.Slider) return;
        if (e.Key == Key.Up) { _vm.Volume = Math.Min(100, _vm.Volume + 2); e.Handled = true; }
        else if (e.Key == Key.Down) { _vm.Volume = Math.Max(0, _vm.Volume - 2); e.Handled = true; }
    }

    // ================= 列表与拖放 =================
    private void OnDeviceDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.ConnectCommand.CanExecute(null)) _vm.ConnectCommand.Execute(null);
    }

    private void OnAudioFileDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        _vm.DropFiles(files);
        e.Handled = true;
    }
}

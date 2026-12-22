using System.Windows.Controls;
using System.Windows.Threading;
using HomePodCast.App.Assets;
using HomePodCast.App.Contracts;
using HomePodCast.App.Interop;
using HomePodCast.App.Localization;
using HomePodCast.App.ViewModels;

namespace HomePodCast.App.Services;

/// <summary>托盘图标的三态（ui-spec 第 4 节）。</summary>
public enum TrayState { Idle, Connected, Streaming }

/// <summary>
/// 托盘：图标三态 + tooltip + 右键菜单。
///
/// 两件容易忽略的事：
/// <list type="number">
/// <item>light/dark 选的是**任务栏底色**（<see cref="WindowEffects.IsTaskbarLight"/>），
///   不是应用主题。Windows 允许「应用浅色 + 任务栏深色」，用错了图标会和底色糊在一起。</item>
/// <item>推流态那点动画必须**不抢眼**：800ms 一次、只有两帧。托盘里一直在动的东西
///   会让人想右键卸载。</item>
/// </list>
/// </summary>
public sealed class TrayController : IDisposable
{
    private readonly TrayIcon _icon = new();
    private readonly DispatcherTimer _animation;
    private TrayState _state = TrayState.Idle;
    private bool _animFrame;
    private bool _lastTaskbarLight;
    private ContextMenu? _menu;

    /// <summary>左键单击。</summary>
    public event EventHandler? Activated;
    /// <summary>右键，需要一个菜单。参数是屏幕像素锚点。</summary>
    public event EventHandler<System.Windows.Point>? MenuRequested;

    public TrayController()
    {
        _lastTaskbarLight = WindowEffects.IsTaskbarLight();
        _icon.Activated += (s, e) => Activated?.Invoke(this, e);
        _icon.ContextMenuRequested += (s, p) => MenuRequested?.Invoke(this, p);

        _animation = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(800),
        };
        _animation.Tick += (_, _) => { _animFrame = !_animFrame; ApplyIcon(); };

        ApplyIcon();
        // 先给 tooltip 再 Show：Windows 会把 **NIM_ADD 那一刻**的 tooltip 记进
        // HKCU\Control Panel\NotifyIconSettings 的 InitialTooltip，用于「通知区域图标」
        // 设置页里的条目名。先 Show 再 Modify 的话，那条设置里会是一片空白。
        _icon.Tooltip = Loc.T("S.App.Name");
        _icon.Show();
    }

    public IntPtr Handle => _icon.Handle;

    /// <summary>把外部钩子挂到托盘宿主窗口（单实例唤起、WM_SETTINGCHANGE、全局热键都用它）。</summary>
    public void AddHook(System.Windows.Interop.HwndSourceHook hook) => _icon.AddHook(hook);

    public void SetState(TrayState state, string tooltip)
    {
        bool changed = _state != state;
        _state = state;
        _icon.Tooltip = tooltip;

        if (state == TrayState.Streaming)
        {
            if (!_animation.IsEnabled) _animation.Start();
        }
        else if (_animation.IsEnabled)
        {
            _animation.Stop();
            _animFrame = false;
        }

        if (changed || state != TrayState.Streaming) ApplyIcon();
    }

    /// <summary>系统主题变了（WM_SETTINGCHANGE / ImmersiveColorSet）或 DPI 变了，重挑图标。</summary>
    public void RefreshIcon()
    {
        _lastTaskbarLight = WindowEffects.IsTaskbarLight();
        ApplyIcon();
    }

    private void ApplyIcon()
    {
        bool light = _lastTaskbarLight;
        // 推流态的「2 帧动画」：在 streaming 与 connected 两张图之间轻微交替。
        // 素材里没有第二帧 streaming 图，用 connected 当另一帧，观感就是声波轻轻闪一下。
        TrayState effective = _state == TrayState.Streaming && _animFrame ? TrayState.Connected : _state;

        string b64 = (effective, light) switch
        {
            (TrayState.Streaming, true) => EmbeddedAssetData.TrayStreamingLight,
            (TrayState.Streaming, false) => EmbeddedAssetData.TrayStreamingDark,
            (TrayState.Connected, true) => EmbeddedAssetData.TrayConnectedLight,
            (TrayState.Connected, false) => EmbeddedAssetData.TrayConnectedDark,
            (_, true) => EmbeddedAssetData.TrayIdleLight,
            (_, false) => EmbeddedAssetData.TrayIdleDark,
        };

        try { _icon.SetIconFromIcoBytes(Convert.FromBase64String(b64)); }
        catch { /* 图标挂了不该拖垮整个应用 */ }
    }

    public void ShowBalloon(string title, string text)
        => _icon.ShowBalloon(title, text);

    /// <summary>
    /// 按 ui-spec 第 4 节拼右键菜单。每次右键都重建：设备列表、当前状态、
    /// 自启勾选状态都可能已经变了，缓存一个菜单只会让它显示上一次的世界。
    /// </summary>
    public ContextMenu BuildMenu(
        MainViewModel vm,
        Action showMain,
        Action openSettings,
        Action exit)
    {
        var m = new ContextMenu();

        // 置灰的标题行：设备 · 状态
        string title = vm.CurrentDeviceName is { } n
            ? $"{n} · {vm.StateText}"
            : Loc.T("S.App.Name");
        m.Items.Add(new MenuItem { Header = title, IsEnabled = false });
        m.Items.Add(new Separator());

        var show = new MenuItem { Header = Loc.T("S.Tray.Show") };
        show.Click += (_, _) => showMain();
        m.Items.Add(show);

        var toggle = new MenuItem
        {
            Header = vm.ToggleStreamText,
            IsEnabled = vm.CanToggleStream,
        };
        toggle.Click += (_, _) => { if (vm.ToggleStreamCommand.CanExecute(null)) vm.ToggleStreamCommand.Execute(null); };
        m.Items.Add(toggle);

        // 快速连接 ▸
        var quick = new MenuItem { Header = Loc.T("S.Tray.QuickConnect") };
        if (vm.Devices.Count == 0)
        {
            quick.Items.Add(new MenuItem { Header = Loc.T("S.Tray.NoDevices"), IsEnabled = false });
        }
        else
        {
            foreach (var d in vm.Devices)
            {
                var item = new MenuItem { Header = d.Name, IsEnabled = d.IsSelectable };
                var captured = d;
                item.Click += (_, _) => _ = vm.ConnectToAsync(captured);
                quick.Items.Add(item);
            }
        }
        m.Items.Add(quick);

        // 音量 ▸
        var vol = new MenuItem { Header = Loc.T("S.Tray.Volume") };
        var mute = new MenuItem { Header = Loc.T("S.Tray.Mute"), IsCheckable = true, IsChecked = vm.IsMuted };
        mute.Click += (_, _) => { if (vm.ToggleMuteCommand.CanExecute(null)) vm.ToggleMuteCommand.Execute(null); };
        vol.Items.Add(mute);
        foreach (int v in (int[])[10, 30, 50, 70, 100])
        {
            var item = new MenuItem { Header = $"{v}%", IsCheckable = true, IsChecked = vm.Volume == v };
            int captured = v;
            item.Click += (_, _) => vm.Volume = captured;
            vol.Items.Add(item);
        }
        m.Items.Add(vol);

        // 延迟 ▸
        var lat = new MenuItem { Header = Loc.T("S.Tray.Latency") };
        foreach (var opt in vm.LatencyOptions)
        {
            var item = new MenuItem
            {
                Header = $"{opt.Title} · {opt.MsText}",
                IsCheckable = true,
                IsChecked = ReferenceEquals(opt, vm.SelectedLatency),
            };
            var captured = opt;
            item.Click += (_, _) => vm.SelectedLatency = captured;
            lat.Items.Add(item);
        }
        m.Items.Add(lat);

        m.Items.Add(new Separator());

        var startup = new MenuItem
        {
            Header = Loc.T("S.Tray.RunAtStartup"),
            IsCheckable = true,
            IsChecked = StartupManager.IsEnabled(),
        };
        startup.Click += (_, _) => vm.Settings.RunAtStartup = !StartupManager.IsEnabled();
        m.Items.Add(startup);

        var settings = new MenuItem { Header = Loc.T("S.Tray.Settings") };
        settings.Click += (_, _) => openSettings();
        m.Items.Add(settings);

        var quit = new MenuItem { Header = Loc.T("S.Tray.Exit") };
        quit.Click += (_, _) => exit();
        m.Items.Add(quit);

        _menu = m;
        return m;
    }

    /// <summary>tooltip：`HomePod Cast — 卧室 · 推流中 · 500ms`（ui-spec 第 4 节）。</summary>
    public static string BuildTooltip(MainViewModel vm)
    {
        string name = vm.CurrentDeviceName ?? "";
        string state = vm.StateText;
        string ms = vm.LatencyShortText;      // 推流中是实测的当前延迟
        return string.IsNullOrEmpty(name)
            ? $"{Loc.T("S.App.Name")} — {state}"
            : $"{Loc.T("S.App.Name")} — {name} · {state} · {ms}";
    }

    public static TrayState StateFor(SessionState s) => s switch
    {
        SessionState.Streaming => TrayState.Streaming,
        SessionState.Connected or SessionState.Pairing or SessionState.Reconnecting => TrayState.Connected,
        _ => TrayState.Idle,
    };

    public void Dispose()
    {
        _animation.Stop();
        if (_menu is not null) _menu.IsOpen = false;
        _icon.Dispose();
    }
}

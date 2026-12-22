using System.Reflection;
using HomePodCast.App.Contracts;
using HomePodCast.App.Localization;
using HomePodCast.App.Services;

namespace HomePodCast.App.ViewModels;

/// <summary>
/// 分段控件里的一格。存的是**字符串键**不是已翻译的文本：切语言时只需要
/// 让每一项自己发一次 <c>Title</c> 变更，列表实例不动，选中态就不会丢。
/// </summary>
public sealed class OptionItem(string titleKey) : ObservableObject
{
    public string TitleKey { get; } = titleKey;
    public string Title => Loc.T(TitleKey);
    public void RefreshStrings() => OnPropertyChanged(nameof(Title));
    public override string ToString() => Title;
}

/// <summary>
/// 设置二级页（ui-spec 第 3 节）。
///
/// 每个属性 setter 都直接写回 <see cref="AppSettings"/> 并落盘 —— 设置页没有「确定/取消」，
/// 改了就生效，这是 Win11 设置类应用的一贯做法。落盘本身是原子替换，见 <see cref="SettingsStore"/>。
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _s;
    private readonly SettingsStore _store;
    private readonly ThemeService _theme;
    private readonly Action _onCloseRequested;

    public SettingsViewModel(AppSettings s, SettingsStore store, ThemeService theme, Action onCloseRequested)
    {
        _s = s;
        _store = store;
        _theme = theme;
        _onCloseRequested = onCloseRequested;
        BackCommand = new RelayCommand(() => _onCloseRequested());
    }

    public RelayCommand BackCommand { get; }

    private void Save() => _store.Save(_s);

    // ---- 通用 ----
    public bool RunAtStartup
    {
        get => StartupManager.IsEnabled();
        set
        {
            if (value) StartupManager.Enable(); else StartupManager.Disable();
            _s.RunAtStartup = value;
            Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(StartupBlockedHint));
            OnPropertyChanged(nameof(ShowStartupBlockedHint));
        }
    }

    /// <summary>Run 键在但被任务管理器禁用时，复选框会显示 false —— 必须给用户解释为什么。</summary>
    public string StartupBlockedHint => Loc.T("S.Settings.RunAtStartupBlocked");
    public bool ShowStartupBlockedHint => StartupManager.IsBlockedByUser();

    public bool StartMinimized
    {
        get => _s.StartMinimized;
        set { if (_s.StartMinimized == value) return; _s.StartMinimized = value; Save(); OnPropertyChanged(); }
    }

    public bool CloseExits
    {
        get => _s.CloseAction == CloseAction.Exit;
        set
        {
            var v = value ? CloseAction.Exit : CloseAction.HideToTray;
            if (_s.CloseAction == v) return;
            _s.CloseAction = v; Save(); OnPropertyChanged();
        }
    }

    /// <summary>
    /// 分段控件的选项。
    ///
    /// 索引 setter 里那句 <c>if (value &lt; 0) return;</c> 是必须的：ListBox 在容器重建的
    /// 间隙会把 SelectedIndex 置为 -1，这个 -1 顺着 TwoWay 绑定倒灌进来，
    /// 被 Math.Clamp 变成 0，用户的设置就被静默改回第一项了。
    /// </summary>
    public IReadOnlyList<OptionItem> ThemeOptions { get; } =
        [new("S.Settings.ThemeSystem"), new("S.Settings.ThemeLight"), new("S.Settings.ThemeDark")];

    public int ThemeIndex
    {
        get => (int)_s.Theme;
        set
        {
            if (value < 0) return;
            var v = (AppTheme)Math.Clamp(value, 0, 2);
            if (_s.Theme == v) return;
            _s.Theme = v; Save(); _theme.Mode = v; OnPropertyChanged();
        }
    }

    public IReadOnlyList<OptionItem> LanguageOptions { get; } =
        [new("S.Settings.ThemeSystem"), new("S.Settings.LangChinese"), new("S.Settings.LangEnglish")];

    public int LanguageIndex
    {
        get => _s.UiLanguage switch { null => 0, "zh-CN" => 1, _ => 2 };
        set
        {
            if (value < 0) return;
            string? culture = value switch { 0 => null, 1 => "zh-CN", _ => "en-US" };
            if (_s.UiLanguage == culture) return;
            _s.UiLanguage = culture; Save();
            Loc.SetCulture(culture);
            OnPropertyChanged();
        }
    }

    /// <summary>语言切换后由 <see cref="MainViewModel"/> 调用：重建选项文本并让分段控件回到原选中项。</summary>
    public void RefreshStrings()
    {
        // 只刷每一项的 Title，**不换列表实例** —— 换 ItemsSource 会让 ListBox 先把
        // SelectedIndex 打成 -1 再重选，选中态会闪一下甚至丢失。
        foreach (var o in ThemeOptions) o.RefreshStrings();
        foreach (var o in LanguageOptions) o.RefreshStrings();
        foreach (var o in DitherOptions) o.RefreshStrings();
        foreach (var o in ResampleOptions) o.RefreshStrings();
        OnPropertyChanged(nameof(StartupBlockedHint));
        OnPropertyChanged(nameof(VersionText));
        OnPropertyChanged(nameof(AboutText));
    }

    public bool BalloonNotifications
    {
        get => _s.BalloonNotifications;
        set { if (_s.BalloonNotifications == value) return; _s.BalloonNotifications = value; Save(); OnPropertyChanged(); }
    }

    public string GlobalHotkey
    {
        get => _s.GlobalHotkey;
        set { if (_s.GlobalHotkey == value) return; _s.GlobalHotkey = value; Save(); OnPropertyChanged(); }
    }

    private string? _hotkeyError;
    /// <summary>热键被别的程序占用时的提示。由外壳层在 RegisterHotKey 失败后写入。</summary>
    public string? HotkeyError { get => _hotkeyError; set => SetProperty(ref _hotkeyError, value); }

    // ---- 连接 ----
    public bool AutoReconnect
    {
        get => _s.AutoReconnect;
        set { if (_s.AutoReconnect == value) return; _s.AutoReconnect = value; Save(); OnPropertyChanged(); }
    }

    public int ReconnectAttempts
    {
        get => _s.ReconnectAttempts;
        set
        {
            int v = Math.Clamp(value, 0, 10);
            if (_s.ReconnectAttempts == v) return;
            _s.ReconnectAttempts = v; Save(); OnPropertyChanged();
        }
    }

    public bool AutoConnectLastDevice
    {
        get => _s.AutoConnectLastDevice;
        set { if (_s.AutoConnectLastDevice == value) return; _s.AutoConnectLastDevice = value; Save(); OnPropertyChanged(); }
    }

    // ---- 音频 ----
    public IReadOnlyList<OptionItem> DitherOptions { get; } =
        [new("S.Settings.DitherShaped"), new("S.Settings.DitherTpdf"), new("S.Settings.DitherOff")];

    public int DitherIndex
    {
        get => (int)_s.Dither;
        set
        {
            if (value < 0) return;
            var v = (DitherMode)Math.Clamp(value, 0, 2);
            if (_s.Dither == v) return;
            _s.Dither = v; Save(); OnPropertyChanged();
        }
    }

    public IReadOnlyList<OptionItem> ResampleOptions { get; } =
        [new("S.Settings.ResampleStandard"), new("S.Settings.ResampleHigh")];

    public int ResampleIndex
    {
        get => (int)_s.ResampleQuality;
        set
        {
            if (value < 0) return;
            var v = (ResampleQuality)Math.Clamp(value, 0, 1);
            if (_s.ResampleQuality == v) return;
            _s.ResampleQuality = v; Save(); OnPropertyChanged();
        }
    }

    // ---- 高级 ----
    public string LocalDeviceName
    {
        get => _s.LocalDeviceName ?? Environment.MachineName;
        set
        {
            string? v = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (_s.LocalDeviceName == v) return;
            _s.LocalDeviceName = v; Save(); OnPropertyChanged();
        }
    }

    public IReadOnlyList<string> LogLevels { get; } = ["Error", "Warn", "Info", "Debug", "Trace"];

    public string LogLevel
    {
        get => _s.LogLevel;
        set { if (_s.LogLevel == value) return; _s.LogLevel = value; Save(); OnPropertyChanged(); }
    }

    /// <summary>
    /// 软件渲染。检测到「窗口一个像素都没画出来」时会自动置位（见 <see cref="RenderHealthCheck"/>），
    /// 这里让用户能手动关掉重试，或在自检漏判时手动打开。改完要重启才彻底生效。
    /// </summary>
    public bool SoftwareRendering
    {
        get => _s.SoftwareRendering;
        set { if (_s.SoftwareRendering == value) return; _s.SoftwareRendering = value; Save(); OnPropertyChanged(); }
    }

    // ---- 关于 ----
    public string VersionText => Loc.F("S.Settings.VersionFmt",
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0");

    public string AboutText => Loc.T("S.Settings.AboutText");
}

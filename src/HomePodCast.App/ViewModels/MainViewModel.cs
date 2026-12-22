using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using HomePodCast.App.Contracts;
using HomePodCast.App.Localization;
using HomePodCast.App.Services;

namespace HomePodCast.App.ViewModels;

/// <summary>
/// 音源分段控件的一格。标题存的是**字符串键**而不是已翻译的文本 ——
/// 存文本的话切语言后这一格永远停在旧语言上（而且不报错，最难发现）。
/// </summary>
public sealed class SourceOptionViewModel(AudioSourceKind kind, string titleKey, bool enabled = true) : ObservableObject
{
    public AudioSourceKind Kind { get; } = kind;
    public string TitleKey { get; } = titleKey;
    public string Title => Loc.T(TitleKey);
    private bool _enabled = enabled;
    public bool IsEnabled { get => _enabled; set => SetProperty(ref _enabled, value); }

    public void RefreshStrings() => OnPropertyChanged(nameof(Title));
}

/// <summary>延迟分段控件的一格。</summary>
public sealed class LatencyOptionViewModel(LatencyPreset preset) : ObservableObject
{
    public LatencyPreset Preset { get; } = preset;
    public int Frames => Preset.Frames;
    public string Title => Loc.T("S.Latency." + Preset.Key);
    public string Description => Loc.T("S.Latency.Desc." + Preset.Key);
    /// <summary>预计的端到端延迟（不是缓冲深度）—— 用户关心的是「差多久」，这才是那个数。</summary>
    public int EffectiveFrames { get; private set; } = preset.Frames;
    public int BufferMs => (int)Math.Round(EffectiveFrames / 44.1);
    public int EstimateMs { get; private set; } = preset.Milliseconds;
    public string MsText => $"≈{EstimateMs} ms";

    internal void Apply(TuningView tuning)
    {
        EffectiveFrames = tuning.Resolve(Frames);
        EstimateMs = BufferMs + LatencyPresets.FixedOverheadMs + tuning.CaptureMs;
        OnPropertyChanged(nameof(MsText));
        OnPropertyChanged(nameof(AccessibleName));
    }
    public bool IsExperimental => Preset.Experimental;
    public string ExperimentalTag => Loc.T("S.Latency.Experimental");

    /// <summary>屏幕阅读器念的那一句：档位名 + 毫秒数（+ 实验标）。</summary>
    public string AccessibleName => Preset.Experimental
        ? Msg.T($"{Title}，{MsText}，{ExperimentalTag}", $"{Title}, {MsText}, {ExperimentalTag}")
        : Msg.T($"{Title}，{MsText}", $"{Title}, {MsText}");

    public void RefreshStrings()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(ExperimentalTag));
    }
}

/// <summary>
/// 主界面视图模型。
///
/// 线程纪律：所有服务的事件都可能在**任意线程**触发（见 Contracts 里的注释），
/// 所以每个事件处理器进来第一件事就是 <see cref="Post"/> 到 UI 线程。
/// 忘了这一步的话，ObservableCollection 会在后台线程被改动 —— 那不是必然崩，
/// 是**偶尔**崩，比必然崩难查十倍。
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly IDeviceDiscovery _discovery;
    private readonly IStreamController _stream;
    private readonly IAudioSourceProvider _audio;
    private readonly IDiagnosticsSource _diagSource;
    private readonly INetworkProbe _probe;
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly Dispatcher _dispatcher;

    private readonly DispatcherTimer _tick;          // 1Hz：诊断刷新
    private readonly DispatcherTimer _volumeThrottle; // 100ms：音量节流

    public MainViewModel(
        IDeviceDiscovery discovery,
        IStreamController stream,
        IAudioSourceProvider audio,
        ILevelSource level,
        IDiagnosticsSource diagnostics,
        INetworkProbe probe,
        AppSettings settings,
        SettingsStore store,
        ThemeService theme)
    {
        _discovery = discovery;
        _stream = stream;
        _audio = audio;
        _diagSource = diagnostics;
        _probe = probe;
        _settings = settings;
        _store = store;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        LevelSource = level;
        Diagnostics = new DiagnosticsViewModel(diagnostics);
        Settings = new SettingsViewModel(settings, store, theme, () => IsSettingsOpen = false);

        SourceOptions =
        [
            new SourceOptionViewModel(AudioSourceKind.SystemMix, "S.Source.SystemMix"),
            new SourceOptionViewModel(AudioSourceKind.SpecificDevice, "S.Source.Device"),
            new SourceOptionViewModel(AudioSourceKind.SpecificProcess, "S.Source.Process",
                                      audio.IsProcessLoopbackSupported),
            new SourceOptionViewModel(AudioSourceKind.LocalFile, "S.Source.File"),
        ];
        _selectedSource = SourceOptions.FirstOrDefault(o => o.Kind == settings.SourceKind) ?? SourceOptions[0];

        LatencyOptions = [.. LatencyPresets.All.Select(p => new LatencyOptionViewModel(p))];
        _selectedLatency = LatencyOptions.FirstOrDefault(o => o.Frames == settings.LatencyFrames)
                           ?? LatencyOptions[2];

        _volume = settings.Volume;
        _isMuted = settings.Muted;

        RescanCommand = new AsyncRelayCommand(() => _discovery.RescanAsync());
        ConnectCommand = new AsyncRelayCommand(ConnectAsync);
        DisconnectCommand = new AsyncRelayCommand(() => _stream.DisconnectAsync());
        ToggleStreamCommand = new AsyncRelayCommand(ToggleStreamAsync, () => CanToggleStream);
        RetryCommand = new AsyncRelayCommand(() => _stream.RetryAsync());
        ToggleMuteCommand = new AsyncRelayCommand(() => SetMutedAsync(!IsMuted));
        OpenSettingsCommand = new RelayCommand(() => IsSettingsOpen = true);
        CloseSettingsCommand = new RelayCommand(() => IsSettingsOpen = false);
        ApplyLowLatencyCommand = new AsyncRelayCommand(async () =>
        {
            ShowGoodNetworkHint = false;
            SelectedLatency = LatencyOptions.First(o => o.Frames == LatencyPresets.Low.Frames);
            await Task.CompletedTask.ConfigureAwait(true);
        });
        CalibrateCommand = new AsyncRelayCommand(async parameter =>
        {
            if (!CanCalibrate || _stream is not ILatencyCalibration controller) return;
            string? mic = parameter as string;
            if (!string.IsNullOrEmpty(mic) && !Endpoints.Any(e => e.IsCapture && e.Id == mic)) return;
            var run = controller.CalibrateAsync(string.IsNullOrEmpty(mic) ? null : mic);
            RefreshCalibration();
            try { await run.ConfigureAwait(true); }
            finally { RefreshCalibration(); }
        }, _ => CanCalibrate);
        CancelCalibrationCommand = new RelayCommand(() => (_stream as ILatencyCalibration)?.CancelCalibration());
        ResetCalibrationCommand = new AsyncRelayCommand(async () =>
        {
            if (_stream is ILatencyCalibration controller && CanResetCalibration)
            {
                await controller.ResetCalibrationAsync().ConfigureAwait(true);
                RefreshCalibration();
            }
        });
        NudgeVolumeCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int d))
                Volume = Math.Clamp(Volume + d, 0, 100);
        });

        _discovery.Changed += OnDiscoveryChanged;
        _stream.SnapshotChanged += OnSnapshotChanged;
        _stream.VolumeChanged += OnVolumeChanged;
        _audio.Changed += OnAudioChanged;
        Loc.LanguageChanged += OnLanguageChanged;

        _tick = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _tick.Tick += (_, _) =>
        {
            Diagnostics.Refresh(IsStreaming);
            RefreshLiveLatency();
        };
        _tick.Start();

        _volumeThrottle = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(100),
        };
        _volumeThrottle.Tick += (_, _) => FlushVolume();

        RefreshDevices();
        RefreshSourceText();
        UpdateSessionWatch();
    }

    // ================= 窗口可见性 =================
    private bool _isWindowVisible;

    /// <summary>
    /// 主窗口是否显示着（由 <c>MainWindow</c> 维护）。收进托盘时没人看「选应用」那张表，
    /// 就不要让音源提供者每 3 秒去枚举一遍全系统的音频会话。
    /// </summary>
    public bool IsWindowVisible
    {
        get => _isWindowVisible;
        set
        {
            if (_isWindowVisible == value) return;
            _isWindowVisible = value;
            UpdateSessionWatch();
        }
    }

    private void UpdateSessionWatch() => _audio.SetSessionWatch(_isWindowVisible && ShowProcessPicker);

    /// <summary>电平表直接绑这个（拉模型，见 <see cref="ILevelSource"/>）。</summary>
    public ILevelSource LevelSource { get; }

    public DiagnosticsViewModel Diagnostics { get; }
    public SettingsViewModel Settings { get; }

    // ================= 命令 =================
    public AsyncRelayCommand RescanCommand { get; }
    public AsyncRelayCommand ConnectCommand { get; }
    public AsyncRelayCommand DisconnectCommand { get; }
    public AsyncRelayCommand ToggleStreamCommand { get; }
    public AsyncRelayCommand RetryCommand { get; }
    public AsyncRelayCommand ToggleMuteCommand { get; }
    public AsyncRelayCommand ApplyLowLatencyCommand { get; }
    public AsyncRelayCommand CalibrateCommand { get; }
    public RelayCommand CancelCalibrationCommand { get; }
    public AsyncRelayCommand ResetCalibrationCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand CloseSettingsCommand { get; }
    public RelayCommand NudgeVolumeCommand { get; }

    // ================= 设置页滑入 =================
    private bool _isSettingsOpen;
    public bool IsSettingsOpen { get => _isSettingsOpen; set => SetProperty(ref _isSettingsOpen, value); }

    // ================= 设备 =================
    public ObservableCollection<DeviceItemViewModel> Devices { get; } = [];

    private DeviceItemViewModel? _selectedDevice;
    public DeviceItemViewModel? SelectedDevice
    {
        get => _selectedDevice;
        set { if (SetProperty(ref _selectedDevice, value)) ConnectCommand.RaiseCanExecuteChanged(); }
    }

    private string _deviceCountText = "";
    public string DeviceCountText { get => _deviceCountText; private set => SetProperty(ref _deviceCountText, value); }

    private bool _isScanning;
    public bool IsScanning { get => _isScanning; private set => SetProperty(ref _isScanning, value); }

    public bool HasDevices => Devices.Count > 0;
    /// <summary>空态插画只在「扫完了还是没有」时出现，扫描中不要闪一下空态。</summary>
    public bool ShowEmptyState => Devices.Count == 0 && !IsScanning;

    /// <summary>已连接（含配对中/重连中）时设备列表折叠成单张当前设备卡。</summary>
    public bool HasSession => State is not (SessionState.Idle or SessionState.Failed);

    public string? CurrentDeviceName => _stream.CurrentDevice?.Name;
    public string? CurrentDeviceSubtitle => _stream.CurrentDevice is { } d ? $"{d.ModelText} · {d.Address}" : null;

    /// <summary>当前会话的设备（只读转出，给新界面的桥用；变更通知跟 <see cref="CurrentDeviceName"/> 走）。</summary>
    public DiscoveredDevice? CurrentDevice => _stream.CurrentDevice;

    // ================= 状态 =================
    private SessionState _state = SessionState.Idle;
    public SessionState State
    {
        get => _state;
        private set
        {
            if (!SetProperty(ref _state, value)) return;
            OnPropertyChanged(nameof(HasSession));
            OnPropertyChanged(nameof(IsStreaming));
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(StatusBrushKey));
            OnPropertyChanged(nameof(IsBreathing));
            OnPropertyChanged(nameof(ToggleStreamText));
            OnPropertyChanged(nameof(CanToggleStream));
            OnPropertyChanged(nameof(ShowEmptyState));
            ToggleStreamCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsStreaming => State == SessionState.Streaming;

    private string _stateDetail = "";
    public string StateText
    {
        get => string.IsNullOrEmpty(_stateDetail) ? Loc.T("S.State." + State) : _stateDetail;
    }

    /// <summary>状态点颜色（ui-spec 2.1 / 第 5 节）。返回的是资源键，视图用 DynamicResource 取刷子。</summary>
    public string StatusBrushKey => State switch
    {
        SessionState.Pairing => "Brush.Warning",
        SessionState.Connected => "Brush.Accent",
        SessionState.Streaming => "Brush.Streaming",
        SessionState.Reconnecting => "Brush.Warning",
        SessionState.Failed => "Brush.Error",
        _ => "Brush.Idle",
    };

    /// <summary>只有推流中才做 2 秒的呼吸动画（ui-spec 第 7 节）。</summary>
    public bool IsBreathing => State == SessionState.Streaming;

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set { if (SetProperty(ref _errorMessage, value)) OnPropertyChanged(nameof(HasError)); }
    }
    public bool HasError => !string.IsNullOrEmpty(_errorMessage);

    /// <summary>
    /// 组合根用来上报「会话之外」的失败（比如所有网卡都绑不上、设备发现根本没起来）。
    /// 这类失败不走 <see cref="SessionSnapshot"/>，但同样必须让用户看见 ——
    /// 不然表现就是"永远扫不到设备"却毫无提示。必须在 UI 线程调。
    /// </summary>
    public void ReportError(string message) => ErrorMessage = message;

    public bool CanToggleStream => State is SessionState.Connected or SessionState.Streaming;
    public string ToggleStreamText => Loc.T(IsStreaming ? "S.Action.Stop" : "S.Action.Start");

    // ================= 音源 =================
    public IReadOnlyList<SourceOptionViewModel> SourceOptions { get; }

    private SourceOptionViewModel _selectedSource;
    public SourceOptionViewModel SelectedSource
    {
        get => _selectedSource;
        set
        {
            if (value is null || !value.IsEnabled) return;
            if (!SetProperty(ref _selectedSource, value)) return;
            _settings.SourceKind = value.Kind;
            _store.Save(_settings);
            OnPropertyChanged(nameof(ShowEndpointPicker));
            OnPropertyChanged(nameof(ShowProcessPicker));
            OnPropertyChanged(nameof(ShowFilePicker));
            OnPropertyChanged(nameof(VolumeNote));
            UpdateSessionWatch();
            _ = ApplySourceAsync(value.Kind);
        }
    }

    public bool ShowEndpointPicker => SelectedSource.Kind == AudioSourceKind.SpecificDevice;
    public bool ShowProcessPicker => SelectedSource.Kind == AudioSourceKind.SpecificProcess;
    public bool ShowFilePicker => SelectedSource.Kind == AudioSourceKind.LocalFile;

    public IReadOnlyList<AudioEndpointInfo> Endpoints => _audio.Endpoints;
    public IReadOnlyList<AudioSessionInfo> Sessions => _audio.Sessions;

    private AudioEndpointInfo? _selectedEndpoint;
    public AudioEndpointInfo? SelectedEndpoint
    {
        get => _selectedEndpoint;
        set
        {
            if (!SetProperty(ref _selectedEndpoint, value) || value is null) return;
            _settings.SourceEndpointId = value.Id;
            _store.Save(_settings);
            _ = _audio.SelectEndpointAsync(value.Id);
        }
    }

    private AudioSessionInfo? _selectedSession;
    public AudioSessionInfo? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (!SetProperty(ref _selectedSession, value) || value is null) return;
            _settings.SourceProcessId = value.ProcessId;
            _store.Save(_settings);
            _ = _audio.SelectProcessAsync(value.ProcessId);
        }
    }

    private string _sourceDetail = "";
    /// <summary>ui-spec 2.2 那行实时格式副标题。</summary>
    public string SourceDetail { get => _sourceDetail; private set => SetProperty(ref _sourceDetail, value); }

    public bool IsProcessLoopbackSupported => _audio.IsProcessLoopbackSupported;
    public string? ProcessLoopbackUnavailableReason => _audio.ProcessLoopbackUnavailableReason;

    private async Task ApplySourceAsync(AudioSourceKind kind)
    {
        switch (kind)
        {
            case AudioSourceKind.SystemMix: await _audio.SelectSystemMixAsync().ConfigureAwait(true); break;
            case AudioSourceKind.SpecificDevice when SelectedEndpoint is { } ep:
                await _audio.SelectEndpointAsync(ep.Id).ConfigureAwait(true); break;
            case AudioSourceKind.SpecificProcess when SelectedSession is { } se:
                await _audio.SelectProcessAsync(se.ProcessId).ConfigureAwait(true); break;
        }
    }

    private void RefreshSourceText()
    {
        if (_audio.CurrentFormat is not { } f) { SourceDetail = ""; return; }
        string depth = f.IsFloat ? $"{f.BitsPerSample}-bit float" : $"{f.BitsPerSample}-bit";
        SourceDetail = f.NeedsResample
            ? Loc.F("S.Source.FormatFmt", f.SampleRate, depth, f.Channels)
            : Loc.F("S.Source.FormatPassthroughFmt", f.SampleRate, depth, f.Channels);
    }

    // ================= 音量 =================
    private int _volume;
    private bool _volumeDirty;

    public int Volume
    {
        get => _volume;
        set
        {
            int v = Math.Clamp(value, 0, 100);
            if (!SetProperty(ref _volume, v)) return;
            OnPropertyChanged(nameof(VolumeDbText));
            // 拖动时节流到 100ms 一次 SET_PARAMETER，松手（定时器再触发一次）补发终值。
            _volumeDirty = true;
            if (!_volumeThrottle.IsEnabled) { _volumeThrottle.Start(); FlushVolume(); }
        }
    }

    private void FlushVolume()
    {
        if (!_volumeDirty) { _volumeThrottle.Stop(); return; }
        _volumeDirty = false;
        _settings.Volume = _volume;
        _store.Save(_settings);
        _ = _stream.SetVolumeAsync(_volume);
        OnPropertyChanged(nameof(VolumeDbText));
    }

    private bool _isMuted;
    public bool IsMuted
    {
        get => _isMuted;
        private set
        {
            if (!SetProperty(ref _isMuted, value)) return;
            OnPropertyChanged(nameof(VolumeDbText));
            OnPropertyChanged(nameof(MuteGlyph));
        }
    }

    /// <summary>Segoe MDL2 / Fluent 两边都有的字形：E767 = 喇叭，E74F = 静音。</summary>
    public string MuteGlyph => IsMuted ? "" : "";

    /// <summary>ui-spec 2.4 右侧那行小字。</summary>
    public string VolumeDbText => IsMuted
        ? "-∞ dB"
        : _stream.VolumeDbfs.ToString("0.0", CultureInfo.CurrentCulture) + " dB";

    /// <summary>实际下发的 dBFS 数值（只读转出，给新界面的桥用；变更通知跟 <see cref="VolumeDbText"/> 走）。</summary>
    public double VolumeDbfs => _stream.VolumeDbfs;

    /// <summary>
    /// 音量滑条下面那行说明：三种音源现在都与 Windows 主音量、静音无关
    /// （设备取声靠音量补偿，应用取声本来就在主音量之前）。
    /// </summary>
    public string VolumeNote => Loc.T("S.Volume.Note");

    private async Task SetMutedAsync(bool muted)
    {
        IsMuted = muted;
        _settings.Muted = muted;
        _store.Save(_settings);
        await _stream.SetMutedAsync(muted).ConfigureAwait(true);
    }

    // ================= 延迟 =================
    public IReadOnlyList<LatencyOptionViewModel> LatencyOptions { get; }

    internal TuningView Calibration { get; private set; } = TuningView.Default;
    public bool IsCalibrating => Calibration.Running;
    public bool CanCalibrate => IsStreaming && !IsCalibrating && _stream is ILatencyCalibration;
    public bool CanResetCalibration => CanCalibrate && Calibration.Plan is not null;

    public string CalibrationStatus
    {
        get
        {
            var state = Calibration;
            if (state.Running)
                return Loc.T("S.Cal." + state.Phase) +
                       (state.Testing is { } t ? $" · {t:+0;-0;0} ms" : "");
            if (state.Phase == "Failed") return Loc.T("S.Cal.Failed");
            if (state.Plan is not { } p) return Loc.T("S.Cal.Default") + (state.Saved ? "" : " " + Loc.T("S.Cal.Unsaved"));
            string mode = Loc.T(p.Acoustic ? "S.Cal.Combined" : "S.Cal.Estimated");
            return mode + " " + Loc.F("S.Cal.Guard", p.ReserveMs + state.Guard)
                 + (state.Saved ? "" : " " + Loc.T("S.Cal.Unsaved"));
        }
    }

    private void RefreshCalibration(bool force = false)
    {
        var updated = IsStreaming && _stream is ILatencyCalibration c ? c.Tuning : TuningView.Default;
        if (!force && updated == Calibration) return;
        Calibration = updated;
        foreach (var opt in LatencyOptions) opt.Apply(updated);
        if (_diagSource is DesignTime.DesignTimeDiagnosticsSource demo) demo.TargetQueueMs = SelectedLatency.EstimateMs;
        OnPropertyChanged(nameof(CalibrationStatus));
        OnPropertyChanged(nameof(IsCalibrating));
        OnPropertyChanged(nameof(CanCalibrate));
        OnPropertyChanged(nameof(CanResetCalibration));
        OnPropertyChanged(nameof(LatencyEstimate));
        OnPropertyChanged(nameof(LatencyShortText));
        CalibrateCommand.RaiseCanExecuteChanged();
    }

    private LatencyOptionViewModel _selectedLatency;
    public LatencyOptionViewModel SelectedLatency
    {
        get => _selectedLatency;
        set
        {
            if (value is null || !SetProperty(ref _selectedLatency, value)) return;
            if (IsCalibrating) CancelCalibrationCommand.Execute(null);
            _settings.LatencyFrames = value.Frames;
            _store.Save(_settings);
            OnPropertyChanged(nameof(LatencyDescription));
            OnPropertyChanged(nameof(LatencyEstimate));
            OnPropertyChanged(nameof(LatencyShortText));
            OnPropertyChanged(nameof(ShowLatencyExperimental));
            // 控制器拿「正在跑的会话用的是哪一档」来判断要不要重建，所以这里先写设置没有关系。
            // （老版本的控制器拿设置比，于是永远看到"没变"，切档从未生效。）
            _ = _stream.SetLatencyAsync(value.Frames);
        }
    }

    public string LatencyDescription => SelectedLatency.Description;
    public bool ShowLatencyExperimental => SelectedLatency.IsExperimental;

    // 「当前延迟」的实测值，每秒从诊断数据里刷一次。0 = 没在推流。
    private int _liveLatencyMs;
    private double _liveBufferMs;

    /// <summary>延迟卡片标题右侧的大字：推流中显示实测的当前延迟，否则空。</summary>
    public string LatencyHeadline =>
        _liveLatencyMs > 0 ? Loc.F("S.Latency.HeadlineFmt", _liveLatencyMs) : "";

    /// <summary>
    /// 延迟卡片下面那行说明。推流中是<b>实测</b>：实测的缓冲提前量 + 设备固定量；
    /// 没推流时是所选档位的预计值。固定量的来历见 <see cref="LatencyPresets.FixedOverheadMs"/>。
    /// </summary>
    public string LatencyEstimate => _liveLatencyMs > 0
        ? Loc.F("S.Latency.LiveFmt", _liveLatencyMs,
                Math.Round(_liveBufferMs).ToString("+0;-0;0", CultureInfo.CurrentCulture),
                LatencyPresets.FixedOverheadMs)
        : Loc.F("S.Latency.EstimateFmt",
                SelectedLatency.EstimateMs,
                SelectedLatency.BufferMs.ToString("+0;-0;0", CultureInfo.CurrentCulture),
                LatencyPresets.FixedOverheadMs);

    /// <summary>托盘提示用的短文本：推流中是实测值，否则是档位预计值。</summary>
    public string LatencyShortText => _liveLatencyMs > 0 ? $"{_liveLatencyMs} ms" : SelectedLatency.MsText;

    /// <summary>实测的当前延迟（毫秒），0 = 没在推流。只读转出，给新界面的桥用；变更通知跟 <see cref="LatencyHeadline"/> 走。</summary>
    public int LiveLatencyMs => _liveLatencyMs;

    /// <summary>实测的缓冲提前量（毫秒，可为负）。同上。</summary>
    public double LiveBufferMs => _liveBufferMs;

    private void RefreshLiveLatency()
    {
        RefreshCalibration();
        DiagnosticsSnapshot d = Diagnostics.Latest;
        int ms = IsStreaming ? d.EstimatedLatencyMs : 0;
        double buffer = d.BufferActualMs;
        if (ms == _liveLatencyMs && Math.Abs(buffer - _liveBufferMs) < 0.5) return;
        _liveLatencyMs = ms;
        _liveBufferMs = buffer;
        OnPropertyChanged(nameof(LatencyHeadline));
        OnPropertyChanged(nameof(LatencyEstimate));
        OnPropertyChanged(nameof(LatencyShortText));
    }
    public string LatencySwitchWarning => Loc.T("S.Latency.SwitchWarning");

    private bool _showGoodNetworkHint;
    public bool ShowGoodNetworkHint { get => _showGoodNetworkHint; private set => SetProperty(ref _showGoodNetworkHint, value); }

    // ================= 事件桥接 =================
    /// <summary>把回调搬到 UI 线程。已经在 UI 线程时直接跑，避免白白排一次队。</summary>
    private void Post(Action a)
    {
        if (_dispatcher.CheckAccess()) a();
        else _dispatcher.BeginInvoke(DispatcherPriority.Background, a);
    }

    private void OnDiscoveryChanged(object? sender, EventArgs e) => Post(RefreshDevices);

    private void RefreshDevices()
    {
        IsScanning = _discovery.IsScanning;

        var incoming = _discovery.Devices;
        // 增量同步：整表清空重建会让用户正在点的那一行在手底下消失。
        for (int i = Devices.Count - 1; i >= 0; i--)
            if (!incoming.Any(d => d.Id == Devices[i].Id)) Devices.RemoveAt(i);
        foreach (var d in incoming)
            if (!Devices.Any(v => v.Id == d.Id)) Devices.Add(new DeviceItemViewModel(d));

        DeviceCountText = Loc.F("S.Devices.FoundFmt", Devices.Count);
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(ShowEmptyState));
        TryAutoConnect();
    }

    private bool _autoConnectDone;

    /// <summary>
    /// 「启动时自动连接上次设备」。设置页里一直有这个开关，但老版本从来没有读过它。
    /// 设备是陆续被发现的，所以每次列表变化都看一眼；整个生命周期只自动连一次 ——
    /// 用户手动断开之后设备再次出现，不该又被连上。
    /// </summary>
    private void TryAutoConnect()
    {
        if (_autoConnectDone) return;
        if (!_settings.AutoConnectLastDevice || string.IsNullOrEmpty(_settings.LastDeviceId))
        {
            _autoConnectDone = true;
            return;
        }
        if (State != SessionState.Idle) { _autoConnectDone = true; return; }

        DeviceItemViewModel? last = Devices.FirstOrDefault(d => d.Id == _settings.LastDeviceId && d.IsSelectable);
        if (last is null) return;
        _autoConnectDone = true;
        _ = ConnectToAsync(last);
    }

    private void OnSnapshotChanged(object? sender, SessionSnapshot s) => Post(() =>
    {
        _stateDetail = s.Detail ?? "";
        State = s.State;
        RefreshCalibration(force: true);
        ErrorMessage = s.ErrorMessage;
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(CurrentDeviceName));
        OnPropertyChanged(nameof(CurrentDeviceSubtitle));
        // 用户已经自己动过手了（连了别的、或正在连），自动连接就不要再插一脚。
        if (s.State != SessionState.Idle) _autoConnectDone = true;
        // 不在推流了就立刻把「当前延迟」清掉，别等下一秒的定时器 —— 停流后还挂着一个数会误导人。
        if (s.State != SessionState.Streaming) RefreshLiveLatency();

        // 假数据源也好真实现也好，电平和诊断都要跟着「有没有在推」走，
        // 否则停流后电平条会僵在最后一帧，看着像还在推。
        if (LevelSource is DesignTime.DesignTimeLevelSource fake) fake.IsActive = s.State == SessionState.Streaming;
        if (_diagSource is DesignTime.DesignTimeDiagnosticsSource fd)
        {
            fd.IsActive = s.State == SessionState.Streaming;
            fd.TargetQueueMs = SelectedLatency.EstimateMs;
        }
    });

    private void OnVolumeChanged(object? sender, EventArgs e) => Post(() =>
    {
        if (_volume != _stream.Volume) { _volume = _stream.Volume; OnPropertyChanged(nameof(Volume)); }
        IsMuted = _stream.IsMuted;
        OnPropertyChanged(nameof(VolumeDbText));
    });

    private void OnAudioChanged(object? sender, EventArgs e) => Post(() =>
    {
        RefreshSourceText();
        OnPropertyChanged(nameof(Endpoints));
        OnPropertyChanged(nameof(Sessions));
    });

    private void OnLanguageChanged(object? sender, EventArgs e) => Post(() =>
    {
        foreach (var d in Devices) d.RefreshStrings();
        foreach (var o in SourceOptions) o.RefreshStrings();
        foreach (var o in LatencyOptions) o.RefreshStrings();
        Settings.RefreshStrings();
        OnPropertyChanged(nameof(CalibrationStatus));
        DeviceCountText = Loc.F("S.Devices.FoundFmt", Devices.Count);
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(ToggleStreamText));
        OnPropertyChanged(nameof(LatencyDescription));
        OnPropertyChanged(nameof(LatencyEstimate));
        OnPropertyChanged(nameof(LatencyHeadline));
        OnPropertyChanged(nameof(VolumeNote));
        RefreshSourceText();
    });

    // ================= 动作 =================
    private async Task ConnectAsync()
    {
        if (SelectedDevice is not { IsSelectable: true } vm) return;
        _settings.LastDeviceId = vm.Id;
        _store.Save(_settings);
        await _stream.ConnectAsync(vm.Device).ConfigureAwait(true);

        // 首次连接做一次 5 秒链路探测（ui-spec 2.5）。探测失败不影响使用，静默吞掉。
        try
        {
            var r = await _probe.ProbeAsync(vm.Device).ConfigureAwait(true);
            ShowGoodNetworkHint = r.RecommendsLowLatency && SelectedLatency.Frames > LatencyPresets.Low.Frames;
        }
        catch { ShowGoodNetworkHint = false; }
    }

    private Task ToggleStreamAsync() => IsStreaming ? _stream.StopStreamingAsync() : _stream.StartStreamingAsync();

    /// <summary>拖放进来的文件。只收音频扩展名，其他一律忽略（拖错文件不该弹错误框）。</summary>
    public void DropFiles(IReadOnlyList<string> paths)
    {
        string[] audio = [.. paths.Where(p =>
            Path.GetExtension(p).ToLowerInvariant() is ".flac" or ".wav" or ".mp3" or ".m4a" or ".aac" or ".ogg" or ".opus")];
        if (audio.Length == 0) return;
        SelectedSource = SourceOptions.First(o => o.Kind == AudioSourceKind.LocalFile);
        _ = _audio.SelectFilesAsync(audio);
    }

    /// <summary>托盘菜单要用的：直接连某台设备。</summary>
    public async Task ConnectToAsync(DeviceItemViewModel vm)
    {
        SelectedDevice = vm;
        await ConnectAsync().ConfigureAwait(true);
    }

    public void Dispose()
    {
        (_stream as ILatencyCalibration)?.CancelCalibration();
        _tick.Stop();
        _volumeThrottle.Stop();
        _discovery.Changed -= OnDiscoveryChanged;
        _stream.SnapshotChanged -= OnSnapshotChanged;
        _stream.VolumeChanged -= OnVolumeChanged;
        _audio.Changed -= OnAudioChanged;
        Loc.LanguageChanged -= OnLanguageChanged;
    }
}

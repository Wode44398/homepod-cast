using System.Buffers;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Threading;
using HomePodCast.App.Contracts;
using HomePodCast.App.Localization;
using HomePodCast.App.ViewModels;
using HomePodCast.Core.Discovery;

namespace HomePodCast.App.Services;

/// <summary>
/// 新界面的桥：页面（src/HomePodCast.Web，跑在 WebView2 里）↔ <see cref="MainViewModel"/>。
///
/// 协议以页面那边为准，见 <c>src/HomePodCast.Web/src/lib/host.js</c> 顶部的注释（state 各段的字段见
/// <c>store.svelte.js</c>，假后端 <c>mock.js</c> 是每个字段、每条命令的活样例）。这里只做两件事：
/// 把视图模型的状态写成 JSON 推过去，把页面发来的命令转回视图模型。**业务逻辑一行都不在这里** ——
/// 新旧两套界面底下是同一个视图模型。
///
/// 推送纪律：
/// <list type="bullet">
/// <item>state 分七段（app / session / devices / source / volume / latency / settings）。视图模型一个动作会连发
///   好几条属性变更，所以先记脏、排一次 Background 优先级的 Dispatcher 再统一写；写出来和上次发的逐段比字节，
///   只发真变了的段（页面那边是按段整体替换的）。</item>
/// <item>diag 跟着 <see cref="DiagnosticsViewModel.Refreshed"/> 走（1 Hz）；lv 是自己的 30 ms 定时器，只在推流时开。</item>
/// <item>窗口不显示（收进托盘、最小化）或页面还没报 ready 时一概不推，只记脏；再显示时整份补发。</item>
/// </list>
///
/// 线程：全部在 UI 线程上。视图模型的事件已经 marshal 过，WebView2 的事件本来就在 UI 线程。
/// JSON 用 <see cref="Utf8JsonWriter"/> 手写，不走反射序列化（单文件 + ReadyToRun 下反射序列化又慢又占地方）。
/// </summary>
public sealed class WebBridge : IDisposable
{
    /// <summary>外壳接给桥的几根线。</summary>
    public sealed class Host
    {
        /// <summary>把一条 JSON 发给页面（CoreWebView2.PostWebMessageAsJson）。</summary>
        public required Action<string> Post { get; init; }
        public required Action Minimize { get; init; }
        /// <summary>页面上的关闭按钮：交给外壳决定是收进托盘还是真退出。</summary>
        public required Action Close { get; init; }
        /// <summary>
        /// 重新注册全局热键，返回是否成功；传空串 = 注销。null = 这次运行不注册热键（<c>--ui-demo</c>），
        /// 那时只校验写法。
        /// </summary>
        public Func<string, bool>? RegisterHotkey { get; init; }
        public bool Demo { get; init; }
        /// <summary>调试日志（<c>--ui-demo --demo-log</c>）。平时是 null，一个字符串都不拼。</summary>
        public Action<string>? Log { get; init; }
    }

    [Flags]
    private enum Sec
    {
        None = 0,
        App = 1, Session = 2, Devices = 4, Source = 8, Volume = 16, Latency = 32, Settings = 64,
        Vm = Session | Devices | Source | Volume | Latency,
        All = App | Vm | Settings,
    }

    private static readonly (Sec Bit, string Name)[] Sections =
    [
        (Sec.App, "app"), (Sec.Session, "session"), (Sec.Devices, "devices"), (Sec.Source, "source"),
        (Sec.Volume, "volume"), (Sec.Latency, "latency"), (Sec.Settings, "settings"),
    ];

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        // 中文原样写出去，不转成 \uXXXX（JSON 照样合法，体积小一半）
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string ZeroLevel = "{\"t\":\"lv\",\"v\":[0,0,0,0]}";

    private readonly MainViewModel _vm;
    private readonly AppSettings _settings;
    private readonly ThemeService _theme;
    private readonly Host _host;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _levelTimer;
    private readonly Action _flush;

    private readonly ArrayBufferWriter<byte> _scratch = new(2048);
    private readonly ArrayBufferWriter<byte> _message = new(8192);
    private readonly byte[]?[] _sent = new byte[Sections.Length][];
    private readonly Dictionary<int, (byte[] Png, string Base64)> _iconCache = [];
    private readonly StringBuilder _lv = new(64);

    private Sec _dirty = Sec.All;
    private bool _flushQueued;
    private bool _ready;        // 页面发过 ready 了
    private bool _active;       // 窗口显示着且没最小化
    private bool _navFromPage;
    private bool _disposed;
    private string _pageNav = "main";
    private string? _lastConnectId;
    private long _lastConnectTick;
    private int _levelCount;

    public WebBridge(MainViewModel vm, AppSettings settings, ThemeService theme, Host host)
    {
        _vm = vm;
        _settings = settings;
        _theme = theme;
        _host = host;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _flush = Flush;

        // 30 而不是 33：DispatcherTimer 落在系统时钟的 15.6 ms 格子上，写 33 实际是三格（约 47 ms，实测每秒 22 条），
        // 写 30 是两格（约 31 ms，每秒 32 条上下）。
        _levelTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(30),
        };
        _levelTimer.Tick += OnLevelTick;

        _vm.PropertyChanged += OnVmChanged;
        _vm.Settings.PropertyChanged += OnSettingsChanged;
        _vm.Devices.CollectionChanged += OnDevicesChanged;
        _vm.Diagnostics.Refreshed += OnDiagnosticsRefreshed;
        _vm.Diagnostics.PropertyChanged += OnDiagnosticsChanged;
        _theme.EffectiveThemeChanged += OnThemeChanged;
        Loc.LanguageChanged += OnLanguageChanged;
    }

    private bool CanPush => _ready && _active && !_disposed;

    // ================= 外壳 → 桥 =================

    /// <summary>窗口显示 / 隐藏 / 最小化时由外壳调。</summary>
    public void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (active && _ready) Resync();
        UpdateLevelTimer();
    }

    /// <summary>页面要换文档了（重新加载、渲染进程重启）：等它再报 ready。</summary>
    public void OnPageUnloaded()
    {
        _ready = false;
        UpdateLevelTimer();
    }

    /// <summary>页面发来一条消息（WebMessageAsJson）。</summary>
    public void OnMessage(string json)
    {
        if (_disposed) return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement m = doc.RootElement;
            if (m.ValueKind != JsonValueKind.Object
                || !m.TryGetProperty("c", out JsonElement c) || c.ValueKind != JsonValueKind.String) return;
            _host.Log?.Invoke("< " + json);
            Dispatch(c.GetString()!, m);
        }
        catch (Exception ex)
        {
            // 页面发来的东西再离谱也不该把宿主带崩；设置项写不进去（比如注册表不让写）也走这里，
            // 下面补推一次 settings，页面上的开关就会弹回真实值。
            _host.Log?.Invoke($"! {ex.GetType().Name}: {ex.Message}");
            Mark(Sec.Settings);
        }
    }

    // ================= 命令 =================

    private void Dispatch(string command, JsonElement m)
    {
        switch (command)
        {
            case "ready":
                _ready = true;
                _pageNav = "main";
                if (_active) Resync();
                UpdateLevelTimer();
                break;

            case "connect":
            {
                string? id = Str(m, "id");
                DeviceItemViewModel? d = _vm.Devices.FirstOrDefault(x => x.Id == id);
                if (d is not { IsSelectable: true }) break;
                // 双击、连点：同一台设备 400 ms 内只认一次
                long now = Environment.TickCount64;
                if (id == _lastConnectId && now - _lastConnectTick < 400) break;
                _lastConnectId = id;
                _lastConnectTick = now;
                Observe(_vm.ConnectToAsync(d));
                break;
            }
            case "disconnect": Run(_vm.DisconnectCommand); break;
            case "toggleStream": Run(_vm.ToggleStreamCommand); break;
            case "retry": Run(_vm.RetryCommand); break;
            case "rescan": Run(_vm.RescanCommand); break;

            case "setVolume":
                if (Num(m, "v") is { } v) _vm.Volume = (int)Math.Round(Math.Clamp(v, 0, 100));
                break;
            case "nudgeVolume":
                if (Num(m, "d") is { } delta) _vm.Volume = (int)Math.Clamp(_vm.Volume + Math.Round(delta), 0, 100);
                break;
            case "toggleMute": Run(_vm.ToggleMuteCommand); break;

            case "setSource":
                if (Enum.TryParse(Str(m, "kind"), ignoreCase: false, out AudioSourceKind kind)
                    && _vm.SourceOptions.FirstOrDefault(o => o.Kind == kind) is { } option)
                    _vm.SelectedSource = option;      // 置灰的选项 setter 自己会挡
                break;
            case "setEndpoint":
            {
                string? id = Str(m, "id");
                if (_vm.Endpoints.FirstOrDefault(e => e.Id == id) is { } ep) _vm.SelectedEndpoint = ep;
                break;
            }
            case "setProcess":
                if (Num(m, "pid") is { } pid && _vm.Sessions.FirstOrDefault(s => s.ProcessId == (int)pid) is { } se)
                    _vm.SelectedSession = se;
                break;

            case "setLatency":
                if (Num(m, "frames") is { } frames
                    && _vm.LatencyOptions.FirstOrDefault(o => o.Frames == (int)frames) is { } latency)
                    _vm.SelectedLatency = latency;
                break;
            case "calibrate":
                if (_vm.CalibrateCommand.CanExecute(null)) _vm.CalibrateCommand.Execute(Str(m, "mic"));
                break;
            case "cancelCalibration": _vm.CancelCalibrationCommand.Execute(null); break;
            case "resetCalibration": Run(_vm.ResetCalibrationCommand); break;
            case "applyLowLatency": Run(_vm.ApplyLowLatencyCommand); break;

            case "set":
                if (Str(m, "k") is { } key && m.TryGetProperty("v", out JsonElement value)) ApplySetting(key, value);
                Mark(Sec.Settings);     // 值被夹过、被拒了也让页面拿到真实值
                break;

            case "exportDiag": Run(_vm.Diagnostics.ExportCommand); break;

            case "nav":
            {
                string to = Str(m, "to") == "settings" ? "settings" : "main";
                _pageNav = to;
                _navFromPage = true;
                try { _vm.IsSettingsOpen = to == "settings"; }
                finally { _navFromPage = false; }
                break;
            }
            case "win":
                switch (Str(m, "a"))
                {
                    case "minimize": _host.Minimize(); break;
                    case "close": _host.Close(); break;
                }
                break;
        }
    }

    private void ApplySetting(string key, JsonElement v)
    {
        SettingsViewModel s = _vm.Settings;
        switch (key)
        {
            case "runAtStartup": if (Bool(v) is { } b1) s.RunAtStartup = b1; break;
            case "startMinimized": if (Bool(v) is { } b2) s.StartMinimized = b2; break;
            case "closeExits": if (Bool(v) is { } b3) s.CloseExits = b3; break;
            case "themeIndex": if (Int(v) is int i1 and >= 0 and <= 2) s.ThemeIndex = i1; break;
            case "languageIndex": if (Int(v) is int i2 and >= 0 and <= 2) s.LanguageIndex = i2; break;
            case "notifications": if (Bool(v) is { } b4) s.BalloonNotifications = b4; break;
            case "hotkey": if (v.ValueKind == JsonValueKind.String) SetHotkey(v.GetString()!); break;
            case "autoReconnect": if (Bool(v) is { } b5) s.AutoReconnect = b5; break;
            case "reconnectAttempts": if (Int(v) is int i3) s.ReconnectAttempts = i3; break;   // setter 自己夹到 0..10
            case "autoConnectLast": if (Bool(v) is { } b6) s.AutoConnectLastDevice = b6; break;
            case "ditherIndex": if (Int(v) is int i4 and >= 0 and <= 2) s.DitherIndex = i4; break;
            case "resampleIndex": if (Int(v) is int i5 and >= 0 and <= 1) s.ResampleIndex = i5; break;
            case "localName": if (v.ValueKind == JsonValueKind.String) s.LocalDeviceName = Limit(v.GetString()!, 63); break;
            case "logLevel":
                if (v.ValueKind == JsonValueKind.String && s.LogLevels.Contains(v.GetString()!)) s.LogLevel = v.GetString()!;
                break;
            case "softwareRendering": if (Bool(v) is { } b7) s.SoftwareRendering = b7; break;
        }
    }

    /// <summary>
    /// 改全局热键：**当场**重新注册（老界面要等下次启动才生效），注册不上就把冲突提示写进
    /// <see cref="SettingsViewModel.HotkeyError"/>。空串 = 不要热键。
    /// </summary>
    private void SetHotkey(string raw)
    {
        SettingsViewModel s = _vm.Settings;
        string gesture = NormalizeGesture(raw);
        s.GlobalHotkey = gesture;

        bool ok;
        if (gesture.Length == 0) { _host.RegisterHotkey?.Invoke(""); ok = true; }
        else if (_host.RegisterHotkey is { } register) ok = register(gesture);
        else ok = GlobalHotkey.TryParse(gesture, out _, out _);

        s.HotkeyError = ok ? null : Loc.T("S.Settings.HotkeyConflict");
    }

    /// <summary>
    /// 把页面给的组合键写法收成 <see cref="GlobalHotkey.TryParse"/> 认的那一种（"Ctrl+Shift+H"，
    /// 主键是 WPF 的 <c>Key</c> 枚举名）。页面那边按下的键名是浏览器的叫法（"Control"、"ArrowUp"、"1"、","），
    /// 两边不翻译的话要么注册不上，要么更糟 —— <c>Enum.TryParse</c> 会把 "1" 当成枚举的数值 1。
    /// </summary>
    internal static string NormalizeGesture(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var parts = new List<string>(4);
        string? main = null;
        foreach (string token in raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (token.ToLowerInvariant())
            {
                case "ctrl" or "control": AddOnce(parts, "Ctrl"); break;
                case "shift": AddOnce(parts, "Shift"); break;
                case "alt" or "option": AddOnce(parts, "Alt"); break;
                case "win" or "windows" or "meta" or "os" or "super" or "cmd": AddOnce(parts, "Win"); break;
                default: main = MainKeyName(token); break;
            }
        }
        // 修饰键按固定顺序排，存下来的串才稳定
        string[] order = ["Ctrl", "Alt", "Shift", "Win"];
        var sb = new StringBuilder();
        foreach (string mod in order)
            if (parts.Contains(mod)) sb.Append(mod).Append('+');
        if (main is not null) sb.Append(main);
        else if (sb.Length > 0) sb.Length--;
        return sb.ToString();

        static void AddOnce(List<string> list, string value) { if (!list.Contains(value)) list.Add(value); }
    }

    private static string MainKeyName(string token)
    {
        if (token.Length == 1)
        {
            char ch = token[0];
            if (ch is >= '0' and <= '9') return "D" + ch;
            if (char.IsAsciiLetter(ch)) return char.ToUpperInvariant(ch).ToString();
            return ch switch
            {
                ',' => "OemComma", '.' => "OemPeriod", '/' => "OemQuestion", ';' => "OemSemicolon", '\'' => "OemQuotes",
                '[' => "OemOpenBrackets", ']' => "OemCloseBrackets", '\\' => "OemPipe", '-' => "OemMinus",
                '=' => "OemPlus", '`' => "OemTilde", ' ' => "Space",
                _ => token,
            };
        }

        string lower = token.ToLowerInvariant();
        if (lower.StartsWith("key", StringComparison.Ordinal) && token.Length == 4 && char.IsAsciiLetter(token[3]))
            return char.ToUpperInvariant(token[3]).ToString();                       // KeyH
        if (lower.StartsWith("digit", StringComparison.Ordinal) && token.Length == 6 && char.IsAsciiDigit(token[5]))
            return "D" + token[5];                                                   // Digit1
        if (lower.StartsWith("numpad", StringComparison.Ordinal) && token.Length == 7 && char.IsAsciiDigit(token[6]))
            return "NumPad" + token[6];                                              // Numpad1
        return lower switch
        {
            "arrowup" => "Up", "arrowdown" => "Down", "arrowleft" => "Left", "arrowright" => "Right",
            "esc" or "escape" => "Escape", "spacebar" or "space" => "Space", "enter" or "return" => "Return",
            "backspace" => "Back", "del" or "delete" => "Delete", "ins" or "insert" => "Insert",
            "pageup" => "PageUp", "pagedown" => "PageDown", "home" => "Home", "end" => "End", "tab" => "Tab",
            "comma" => "OemComma", "period" => "OemPeriod", "slash" => "OemQuestion", "semicolon" => "OemSemicolon",
            "quote" => "OemQuotes", "bracketleft" => "OemOpenBrackets", "bracketright" => "OemCloseBrackets",
            "backslash" => "OemPipe", "minus" => "OemMinus", "equal" => "OemPlus", "backquote" => "OemTilde",
            _ => token,     // F1…F24、已经是 WPF 叫法的，原样交给 TryParse 去认
        };
    }

    private static void Run(AsyncRelayCommand command)
    {
        // 命令自己带「执行期间禁用」的闸门，连点不会并发；异常走 AsyncRelayCommand.UnhandledCommandException。
        if (command.CanExecute(null)) command.Execute(null);
    }

    private async void Observe(Task task)
    {
        try { await task.ConfigureAwait(true); }
        catch (Exception ex)
        {
            // 控制器的约定是「失败走状态快照，不抛」；真抛了也别吞掉，让用户在界面上看得见。
            _host.Log?.Invoke($"! {ex.GetType().Name}: {ex.Message}");
            if (!_disposed) _vm.ReportError(ex.Message);
        }
    }

    // ================= 视图模型 → 桥 =================

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsSettingsOpen):
                SyncNav();
                break;

            case nameof(MainViewModel.Volume) or nameof(MainViewModel.IsMuted)
                or nameof(MainViewModel.VolumeDbText) or nameof(MainViewModel.MuteGlyph):
                Mark(Sec.Volume);
                break;

            // 推流中每秒都会变的那几条：只动 latency 一段，别把设备表、音源表也重写一遍
            case nameof(MainViewModel.CalibrationStatus) or nameof(MainViewModel.CanCalibrate)
                or nameof(MainViewModel.IsCalibrating) or nameof(MainViewModel.CanResetCalibration)
                or nameof(MainViewModel.LatencyHeadline) or nameof(MainViewModel.LatencyEstimate)
                or nameof(MainViewModel.LatencyShortText) or nameof(MainViewModel.LatencyDescription)
                or nameof(MainViewModel.ShowLatencyExperimental) or nameof(MainViewModel.SelectedLatency)
                or nameof(MainViewModel.ShowGoodNetworkHint):
                Mark(Sec.Latency);
                break;

            case nameof(MainViewModel.State):
                Mark(Sec.Session);
                UpdateLevelTimer();
                break;

            default:
                Mark(Sec.Vm);
                break;
        }
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e) => Mark(Sec.Settings);
    private void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Mark(Sec.Devices);
    private void OnThemeChanged(object? sender, EventArgs e) => Mark(Sec.App | Sec.Settings);

    // 换语言：视图模型里那些现算的字符串（状态文字、设备提示、格式行）都跟着变，整份重写。
    // 视图模型自己也订了这个事件，谁先谁后不一定，所以这里再往后排一拍。
    private void OnLanguageChanged(object? sender, EventArgs e)
        => _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => Mark(Sec.All)));

    private void OnDiagnosticsRefreshed(object? sender, EventArgs e) => PushDiag();

    private void OnDiagnosticsChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 导出完成不等下一秒的节拍，立刻让页面看到路径
        if (e.PropertyName == nameof(DiagnosticsViewModel.ExportedPath)) PushDiag();
    }

    private void Mark(Sec sections)
    {
        _dirty |= sections;
        if (_flushQueued || !CanPush) return;
        _flushQueued = true;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, _flush);
    }

    /// <summary>页面刚 ready、或窗口刚回到前台：不管上次发过什么，整份重发。</summary>
    private void Resync()
    {
        Array.Clear(_sent);
        _dirty = Sec.All;
        Flush();
        SyncNav();
        PushDiag();
        if (!_vm.IsStreaming) Post(ZeroLevel, log: false);
    }

    private void Flush()
    {
        _flushQueued = false;
        if (!CanPush) return;
        Sec todo = _dirty;
        _dirty = Sec.None;
        if (todo == Sec.None) return;

        Sec changed = Sec.None;
        for (int i = 0; i < Sections.Length; i++)
        {
            if ((todo & Sections[i].Bit) == 0) continue;
            _scratch.ResetWrittenCount();
            using (var w = new Utf8JsonWriter(_scratch, WriterOptions))
            {
                WriteSection(w, Sections[i].Bit);
            }
            ReadOnlySpan<byte> bytes = _scratch.WrittenSpan;
            if (_sent[i] is { } old && bytes.SequenceEqual(old)) continue;
            _sent[i] = bytes.ToArray();
            changed |= Sections[i].Bit;
        }
        if (changed == Sec.None) return;

        _message.ResetWrittenCount();
        using (var w = new Utf8JsonWriter(_message, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("t", "state");
            w.WriteStartObject("s");
            for (int i = 0; i < Sections.Length; i++)
            {
                if ((changed & Sections[i].Bit) == 0) continue;
                w.WritePropertyName(Sections[i].Name);
                w.WriteRawValue(_sent[i]!, skipInputValidation: true);
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        Post(Encoding.UTF8.GetString(_message.WrittenSpan));
    }

    private void SyncNav()
    {
        if (_navFromPage) return;
        string want = _vm.IsSettingsOpen ? "settings" : "main";
        if (!CanPush || want == _pageNav) return;
        _pageNav = want;
        Post(want == "settings" ? "{\"t\":\"nav\",\"to\":\"settings\"}" : "{\"t\":\"nav\",\"to\":\"main\"}");
    }

    // ================= state 各段 =================

    private void WriteSection(Utf8JsonWriter w, Sec section)
    {
        w.WriteStartObject();
        switch (section)
        {
            case Sec.App: WriteApp(w); break;
            case Sec.Session: WriteSession(w); break;
            case Sec.Devices: WriteDevices(w); break;
            case Sec.Source: WriteSource(w); break;
            case Sec.Volume: WriteVolume(w); break;
            case Sec.Latency: WriteLatency(w); break;
            case Sec.Settings: WriteSettings(w); break;
        }
        w.WriteEndObject();
    }

    private static readonly string AppVersion =
        typeof(WebBridge).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private void WriteApp(Utf8JsonWriter w)
    {
        w.WriteString("version", AppVersion);
        w.WriteString("lang", Loc.CurrentCulture);
        w.WriteBoolean("dark", _theme.IsDark);
        w.WriteBoolean("demo", _host.Demo);
        w.WriteString("machine", Environment.MachineName);
    }

    private void WriteSession(Utf8JsonWriter w)
    {
        w.WriteString("state", _vm.State.ToString());
        w.WriteString("text", _vm.StateText);
        w.WriteString("error", _vm.ErrorMessage);            // null → JSON null
        w.WriteBoolean("canToggle", _vm.CanToggleStream);
        if (_vm.HasSession && _vm.CurrentDevice is { } d)
        {
            w.WriteStartObject("device");
            w.WriteString("id", d.Id);
            w.WriteString("name", d.Name);
            w.WriteString("model", d.ModelText);
            w.WriteString("address", d.Address.ToString());
            w.WriteString("kind", KindOf(d.IconKind));
            w.WriteEndObject();
        }
        else
        {
            w.WriteNull("device");
        }
    }

    private void WriteDevices(Utf8JsonWriter w)
    {
        w.WriteBoolean("scanning", _vm.IsScanning);
        w.WriteString("selectedId", _vm.SelectedDevice?.Id);
        w.WriteStartArray("items");
        foreach (DeviceItemViewModel d in _vm.Devices)
        {
            w.WriteStartObject();
            w.WriteString("id", d.Id);
            w.WriteString("name", d.Name);
            w.WriteString("model", d.Device.ModelText);
            w.WriteString("address", d.Device.Address.ToString());
            w.WriteString("kind", KindOf(d.IconKind));
            w.WriteBoolean("ap2", d.IsAirPlay2);
            w.WriteBoolean("password", d.ShowPasswordBadge);
            w.WriteBoolean("homeOnly", d.ShowHomeOnlyBadge);
            w.WriteBoolean("selectable", d.IsSelectable);
            w.WriteString("hint", d.Hint);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private void WriteSource(Utf8JsonWriter w)
    {
        w.WriteString("kind", _vm.SelectedSource.Kind.ToString());
        w.WriteStartArray("options");
        foreach (SourceOptionViewModel o in _vm.SourceOptions)
        {
            w.WriteStartObject();
            w.WriteString("kind", o.Kind.ToString());
            w.WriteBoolean("enabled", o.IsEnabled);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteString("detail", _vm.SourceDetail);

        w.WriteStartArray("endpoints");
        foreach (AudioEndpointInfo e in _vm.Endpoints)
        {
            w.WriteStartObject();
            w.WriteString("id", e.Id);
            w.WriteString("name", e.Name);
            w.WriteBoolean("isDefault", e.IsDefault);
            w.WriteBoolean("isCapture", e.IsCapture);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        // 视图模型启动时不会把上次选的端点填回 SelectedEndpoint（老界面的下拉框因此一开始是空的），
        // 所以拿设置里存的那个兜底；都没有就是 null，由页面决定怎么显示「还没选」。
        w.WriteString("endpointId", _vm.SelectedEndpoint?.Id ?? _settings.SourceEndpointId);

        IReadOnlyList<AudioSessionInfo> sessions = _vm.Sessions;
        w.WriteStartArray("sessions");
        foreach (AudioSessionInfo s in sessions)
        {
            w.WriteStartObject();
            w.WriteNumber("pid", s.ProcessId);
            w.WriteString("name", s.ProcessName);
            w.WriteString("title", s.WindowTitle ?? "");
            w.WriteString("icon", IconBase64(s));
            w.WriteEndObject();
        }
        w.WriteEndArray();
        PruneIconCache(sessions);
        w.WriteNumber("pid", _vm.SelectedSession?.ProcessId ?? _settings.SourceProcessId);

        w.WriteBoolean("processSupported", _vm.IsProcessLoopbackSupported);
        w.WriteString("processReason", _vm.ProcessLoopbackUnavailableReason);
    }

    /// <summary>进程图标的 base64 按 pid 缓存：那张表每 3 秒重新枚举一次，图标字节通常是同一份。</summary>
    private string? IconBase64(AudioSessionInfo s)
    {
        if (s.IconPngBytes is not { Length: > 0 } png) return null;
        if (_iconCache.TryGetValue(s.ProcessId, out var hit)
            && (ReferenceEquals(hit.Png, png) || hit.Png.AsSpan().SequenceEqual(png)))
            return hit.Base64;
        string b64 = Convert.ToBase64String(png);
        _iconCache[s.ProcessId] = (png, b64);
        return b64;
    }

    private void PruneIconCache(IReadOnlyList<AudioSessionInfo> alive)
    {
        if (_iconCache.Count <= alive.Count) return;
        foreach (int pid in _iconCache.Keys.ToArray())
            if (!alive.Any(s => s.ProcessId == pid)) _iconCache.Remove(pid);
    }

    private void WriteVolume(Utf8JsonWriter w)
    {
        w.WriteNumber("value", _vm.Volume);
        w.WriteBoolean("muted", _vm.IsMuted);
        w.WriteNumber("db", Finite(Math.Round(_vm.VolumeDbfs, 1)));
    }

    private void WriteLatency(Utf8JsonWriter w)
    {
        w.WriteNumber("frames", _vm.SelectedLatency.Frames);
        var cal = _vm.Calibration;
        w.WriteNumber("fixedMs", LatencyPresets.FixedOverheadMs + cal.CaptureMs);
        w.WriteBoolean("canCalibrate", _vm.CanCalibrate);
        w.WriteBoolean("calibrating", _vm.IsCalibrating);
        w.WriteBoolean("calibrated", cal.Plan is not null);
        w.WriteString("calibrationStatus", _vm.CalibrationStatus);
        if (cal.Plan is { } plan)
        {
            w.WriteNumber("floor", plan.FloorMs);
            w.WriteBoolean("acoustic", plan.Acoustic);
            w.WriteNumber("guard", plan.ReserveMs);
            w.WriteNumber("liveGuard", cal.Guard);
        }
        w.WriteNumber("liveMs", _vm.LiveLatencyMs);
        w.WriteNumber("liveBufferMs", _vm.LiveLatencyMs > 0 ? Finite(Math.Round(_vm.LiveBufferMs, 1)) : 0);
        w.WriteBoolean("goodNetworkHint", _vm.ShowGoodNetworkHint);
        w.WriteStartArray("options");
        foreach (LatencyOptionViewModel o in _vm.LatencyOptions)
        {
            w.WriteStartObject();
            w.WriteString("key", o.Preset.Key);
            w.WriteNumber("frames", o.Frames);
            w.WriteNumber("ms", o.EstimateMs);
            w.WriteNumber("effectiveFrames", o.EffectiveFrames);
            w.WriteNumber("bufferMs", o.BufferMs);
            w.WriteBoolean("experimental", o.IsExperimental);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private void WriteSettings(Utf8JsonWriter w)
    {
        SettingsViewModel s = _vm.Settings;
        w.WriteBoolean("runAtStartup", s.RunAtStartup);
        w.WriteBoolean("startupBlocked", s.ShowStartupBlockedHint);
        w.WriteBoolean("startMinimized", s.StartMinimized);
        w.WriteBoolean("closeExits", s.CloseExits);
        w.WriteNumber("themeIndex", s.ThemeIndex);
        w.WriteNumber("languageIndex", s.LanguageIndex);
        w.WriteBoolean("notifications", s.BalloonNotifications);
        w.WriteString("hotkey", s.GlobalHotkey);
        w.WriteString("hotkeyError", s.HotkeyError);
        w.WriteBoolean("autoReconnect", s.AutoReconnect);
        w.WriteNumber("reconnectAttempts", s.ReconnectAttempts);
        w.WriteBoolean("autoConnectLast", s.AutoConnectLastDevice);
        w.WriteNumber("ditherIndex", s.DitherIndex);
        w.WriteNumber("resampleIndex", s.ResampleIndex);
        w.WriteString("localName", s.LocalDeviceName);
        w.WriteString("logLevel", s.LogLevel);
        w.WriteStartArray("logLevels");
        foreach (string level in s.LogLevels) w.WriteStringValue(level);
        w.WriteEndArray();
        w.WriteBoolean("softwareRendering", s.SoftwareRendering);
    }

    // ================= diag（1 Hz）=================

    private void PushDiag()
    {
        if (!CanPush) return;
        if (_host.Log is { } log && _levelCount > 0)
        {
            log($"> lv x{_levelCount} (last {_lv})");
            _levelCount = 0;
        }

        DiagnosticsViewModel dv = _vm.Diagnostics;
        DiagnosticsSnapshot d = dv.Latest;

        _message.ResetWrittenCount();
        using (var w = new Utf8JsonWriter(_message, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("t", "diag");
            w.WriteStartObject("d");
            w.WriteBoolean("streaming", _vm.IsStreaming);
            w.WriteNumber("elapsed", (long)Math.Max(0, d.Elapsed.TotalSeconds));
            w.WriteNumber("packets", d.PacketsSent);
            w.WriteNumber("frames", d.FramesSent);
            w.WriteNumber("rtxReq", d.RetransmitRequests);
            w.WriteNumber("rtxAns", d.RetransmitAnswered);
            w.WriteNumber("queueTarget", d.QueueTargetMs);
            w.WriteNumber("queueActual", d.QueueActualMs);
            w.WriteNumber("bufTarget", Finite(Math.Round(d.BufferTargetMs, 1)));
            w.WriteNumber("bufActual", Finite(Math.Round(d.BufferActualMs, 1)));
            w.WriteNumber("latency", d.EstimatedLatencyMs);
            w.WriteNumber("drift", Finite(Math.Round(d.ClockDriftPpm, 2)));
            w.WriteNumber("ratio", Finite(Math.Round(d.ResampleRatio, 6)));
            w.WriteNumber("rtt", d.RtspRoundTripMs);
            w.WriteBoolean("key", d.SessionKeyEstablished);
            w.WriteString("agent", d.ReceiverAgent);
            w.WriteString("model", d.ReceiverModel);
            w.WriteString("backend", d.CaptureBackend);
            w.WriteNumber("padded", d.PaddedPackets);
            w.WriteNumber("dropped", d.DroppedPackets);
            w.WriteNumber("discont", d.CaptureDiscontinuities);
            w.WriteNumber("rebuilds", d.CaptureRebuilds);
            w.WriteNumber("sendErrors", d.SendErrors);
            w.WriteNumber("timingAgeMs", d.TimingAgeMs);
            w.WriteNumber("reconnects", d.Reconnects);
            w.WriteStartArray("history");
            foreach (double h in dv.QueueHistory) w.WriteNumberValue(Finite(h));
            w.WriteEndArray();
            w.WriteStartArray("events");
            foreach (string e in dv.Events) w.WriteStringValue(e);
            w.WriteEndArray();
            w.WriteString("exportedPath", dv.ExportedPath);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        Post(Encoding.UTF8.GetString(_message.WrittenSpan));
    }

    // ================= lv（约 30 Hz，只在推流且窗口显示着时）=================

    private void UpdateLevelTimer()
    {
        bool on = CanPush && _vm.IsStreaming;
        if (on == _levelTimer.IsEnabled) return;
        if (on)
        {
            _levelTimer.Start();
        }
        else
        {
            _levelTimer.Stop();
            // 停流：补一条全 0，别让页面上的电平僵在最后一帧
            if (CanPush) Post(ZeroLevel, log: false);
        }
    }

    private void OnLevelTick(object? sender, EventArgs e)
    {
        if (!CanPush) { _levelTimer.Stop(); return; }
        LevelSample s = _vm.LevelSource.Read();
        _lv.Clear();
        _lv.Append("{\"t\":\"lv\",\"v\":[");
        AppendLevel(_lv, s.LeftPeak); _lv.Append(',');
        AppendLevel(_lv, s.LeftRms); _lv.Append(',');
        AppendLevel(_lv, s.RightPeak); _lv.Append(',');
        AppendLevel(_lv, s.RightRms);
        _lv.Append("]}");
        _levelCount++;
        Post(_lv.ToString(), log: false);
    }

    private static void AppendLevel(StringBuilder sb, float value)
    {
        float v = float.IsFinite(value) ? Math.Clamp(value, 0f, 8f) : 0f;
        sb.Append(CultureInfo.InvariantCulture, $"{v:0.####}");
    }

    // ================= 小工具 =================

    private void Post(string json, bool log = true)
    {
        try { _host.Post(json); }
        catch (Exception ex)
        {
            // 页面那头刚好在重启之类：丢一条不要紧，它回来时会再报 ready，那时整份补发
            _host.Log?.Invoke($"! post {ex.GetType().Name}: {ex.Message}");
            return;
        }
        if (log) _host.Log?.Invoke("> " + json);
    }

    /// <summary>页面只认三种图标：圆的（HomePod）、盒子（Apple TV、AirPort）、其他。</summary>
    private static string KindOf(DeviceIconKind kind) => kind switch
    {
        DeviceIconKind.HomePod or DeviceIconKind.HomePodMini => "Round",
        DeviceIconKind.AppleTv or DeviceIconKind.AirPortExpress => "Box",
        _ => "Other",
    };

    private static double Finite(double v) => double.IsFinite(v) ? v : 0;

    private static string Limit(string s, int max) => s.Length <= max ? s : s[..max];

    private static string? Str(JsonElement m, string name)
        => m.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private static double? Num(JsonElement m, string name)
    {
        if (!m.TryGetProperty(name, out JsonElement e)) return null;
        if (e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out double d) && double.IsFinite(d)) return d;
        if (e.ValueKind == JsonValueKind.String
            && double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double p)
            && double.IsFinite(p)) return p;
        return null;
    }

    private static bool? Bool(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static int? Int(JsonElement v)
        => v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d)
            ? (int)Math.Round(Math.Clamp(d, int.MinValue, int.MaxValue))
            : null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _levelTimer.Stop();
        _vm.PropertyChanged -= OnVmChanged;
        _vm.Settings.PropertyChanged -= OnSettingsChanged;
        _vm.Devices.CollectionChanged -= OnDevicesChanged;
        _vm.Diagnostics.Refreshed -= OnDiagnosticsRefreshed;
        _vm.Diagnostics.PropertyChanged -= OnDiagnosticsChanged;
        _theme.EffectiveThemeChanged -= OnThemeChanged;
        Loc.LanguageChanged -= OnLanguageChanged;
    }
}

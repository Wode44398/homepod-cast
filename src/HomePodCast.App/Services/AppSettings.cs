using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePodCast.App.Contracts;

namespace HomePodCast.App.Services;

/// <summary>
/// 落盘的全部用户设置。字段全是可读写自动属性，直接被 System.Text.Json 反射序列化。
///
/// 加字段时给一个和「老版本没有这个字段」等价的默认值 —— 反序列化旧文件时缺字段会保持默认，
/// 不会抛异常，所以默认值就是迁移策略。
/// </summary>
public sealed class AppSettings
{
    // ---- 窗口位置与尺寸（ui-spec 第 1 节：记忆上次位置与尺寸）----
    // 用 double? 而不是 double.NaN 表示「还没记过」：System.Text.Json **默认拒绝写 NaN**
    // （会抛 ArgumentException），而 SettingsStore.Save 把异常吞掉了 —— 结果是
    // 用户在移动窗口之前改的任何设置都存不下去，且没有任何报错。
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 420;
    public double WindowHeight { get; set; } = 720;

    // ---- 通用 ----
    public bool RunAtStartup { get; set; }
    public bool StartMinimized { get; set; }
    public CloseAction CloseAction { get; set; } = CloseAction.HideToTray;
    /// <summary>关闭按钮的「仍在后台推流」气泡只提示一次。</summary>
    public bool CloseToTrayHintShown { get; set; }
    public AppTheme Theme { get; set; } = AppTheme.System;
    /// <summary>null = 跟随系统区域。</summary>
    public string? UiLanguage { get; set; }
    public bool BalloonNotifications { get; set; } = true;
    public string GlobalHotkey { get; set; } = "Ctrl+Shift+H";

    // ---- 连接 ----
    public bool AutoReconnect { get; set; } = true;
    /// <summary>重试次数。退避是 1/2/4/8/16 秒。</summary>
    public int ReconnectAttempts { get; set; } = 5;
    public bool AutoConnectLastDevice { get; set; }
    public string? LastDeviceId { get; set; }
    /// <summary>
    /// 连上就开始推流。默认开：这个应用存在的意义就是推流，「已连接但没在推」对用户来说
    /// 只是「没声音」。关掉就回到老行为（连上之后要再按一次开始推流）。界面上没有这个开关。
    /// </summary>
    public bool StreamOnConnect { get; set; } = true;

    // ---- 音频 ----
    public AudioSourceKind SourceKind { get; set; } = AudioSourceKind.SystemMix;
    public string? SourceEndpointId { get; set; }
    public int SourceProcessId { get; set; }
    /// <summary>
    /// 延迟档位 = 缓冲提前量（帧，可为负），见 <see cref="LatencyPreset"/>。出厂默认 = 均衡（0）。
    /// </summary>
    public int LatencyFrames { get; set; }

    /// <summary>
    /// <see cref="LatencyFrames"/> 的口径版本。null = 老版本写的文件（那时的值是 SETUP latency 帧数，
    /// 11025…88200），读进来要换算；2 = 现在的口径（缓冲提前量）。见 <see cref="SettingsStore.Load"/>。
    /// </summary>
    public int? LatencyModel { get; set; }
    public int Volume { get; set; } = 33;
    public bool Muted { get; set; }
    public DitherMode Dither { get; set; } = DitherMode.TpdfNoiseShaped;
    public ResampleQuality ResampleQuality { get; set; } = ResampleQuality.Standard;

    // ---- 高级 ----
    /// <summary>SETUP 里声明的本机名。空 = 用计算机名。</summary>
    public string? LocalDeviceName { get; set; }
    public string LogLevel { get; set; } = "Info";

    /// <summary>
    /// 强制软件渲染。由 <see cref="RenderHealthCheck"/> 在检测到「窗口一个像素都没画出来」
    /// 时自动置位并落盘，之后每次启动直接以软件模式起，省掉那一跳。用户也可在设置里手动开关。
    ///
    /// 触发场景：系统里装了虚拟显示适配器（向日葵、GameViewer 这类远程控制/串流软件的
    /// Indirect Display Driver）时，WPF 的硬件呈现路径会失效，而
    /// <c>RenderCapability.Tier</c> 仍报全硬件、WPF 自己不会降级。
    /// </summary>
    public bool SoftwareRendering { get; set; }
}

/// <summary>
/// settings.json 的读写。
///
/// 写用「写临时文件 + File.Replace」：直接覆盖原文件时如果进程在写一半被杀
/// （用户注销、蓝屏），下次启动读到的是半截 JSON，反序列化抛异常 → 用户所有设置丢光。
/// Replace 是原子的。
/// </summary>
public sealed class SettingsStore
{
    // 原位升级沿用现有安装的设置、开机启动项及 WebView2 数据。
    internal const string ProfileName = "HomePodCast";
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        // 保险：万一以后又有人往设置里加了个可能是 NaN/Infinity 的 double。
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly string _path;
    private readonly object _gate = new();

    public SettingsStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ProfileName, "settings.json");
    }

    public string Path_ => _path;

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_path)) return new AppSettings { LatencyModel = CurrentLatencyModel };
            string json = File.ReadAllText(_path);
            AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, Options);
            if (loaded is null) return new AppSettings { LatencyModel = CurrentLatencyModel };
            Migrate(loaded);
            return loaded;
        }
        catch
        {
            // 文件坏了不是让用户没法开机的理由：退回默认值，下次保存会把它覆盖掉。
            return new AppSettings { LatencyModel = CurrentLatencyModel };
        }
    }

    /// <summary>当前的延迟档位口径版本。</summary>
    public const int CurrentLatencyModel = 2;

    /// <summary>
    /// 老文件迁移。目前只有一件事：延迟档位从「SETUP latency 帧数」换成「缓冲提前量」。
    /// 两套数值有一个撞车的（11025 在老口径里是最低档，新口径里是偏稳的一档），
    /// 所以不能靠数值猜，只能靠 <see cref="AppSettings.LatencyModel"/> 这个版本号。
    /// </summary>
    internal static void Migrate(AppSettings s)
    {
        if (s.LatencyModel is null or < CurrentLatencyModel)
        {
            s.LatencyFrames = LatencyPresets.FromLegacyFrames(s.LatencyFrames).Frames;
            s.LatencyModel = CurrentLatencyModel;
        }
        else
        {
            // 值不在档位表里（手改过文件）就回默认档，别拿一个没验过的提前量去推流
            s.LatencyFrames = LatencyPresets.FromFrames(s.LatencyFrames).Frames;
        }
    }

    public void Save(AppSettings s)
    {
        lock (_gate)
        {
            try
            {
                s.LatencyModel ??= CurrentLatencyModel;
                string dir = System.IO.Path.GetDirectoryName(_path)!;
                Directory.CreateDirectory(dir);
                string tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(s, Options));
                if (File.Exists(_path)) File.Replace(tmp, _path, null);
                else File.Move(tmp, _path);
            }
            catch
            {
                // 存不下就算了（磁盘满、被杀软锁住）。绝不能因为存设置失败把应用崩掉。
            }
        }
    }
}

using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using HomePodCast.App.Contracts;
using HomePodCast.App.Localization;
using HomePodCast.App.ViewModels;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Services;

/// <summary>
/// 外壳层的可手动运行自检。
///
/// **为什么不是 xunit**：本工程的测试工程 <c>tests/HomePodCast.Core.Tests</c> 的 TFM 是
/// <c>net10.0</c>，引不了 <c>net10.0-windows</c> 的 App 工程；而 csproj 由集成方统一维护，
/// 我不能自己加一个 <c>tests/HomePodCast.App.Tests</c>。集成方补上那个工程之后，
/// 下面每个 Check 都可以一比一搬成 <c>[Fact]</c>（见交付说明的 needs_shared_changes）。
///
/// 跑法（Git Bash 或 PowerShell 都行）：
/// <code>
///   ./dn.sh build src/HomePodCast.App/HomePodCast.App.csproj --artifacts-path .artifacts/shell
///   .artifacts/shell/bin/HomePodCast.App/debug/HomePodCast.exe --selfcheck
///   cat "$TEMP/homepodcast-selfcheck.txt"     # 结果也会写到这个文件
/// </code>
/// 进程退出码：0 = 全过，1 = 有失败。
/// </summary>
internal static partial class SelfCheck
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);
    private const int AttachParentProcess = -1;

    private static readonly StringBuilder Report = new();
    private static int _pass, _fail;

    public static int Run()
    {
        // WinExe 没有自己的控制台；挂到父进程的控制台上才能把结果打出来。
        // 挂不上（比如从资源管理器双击）也无所谓，结果同时写文件。
        AttachConsole(AttachParentProcess);

        CheckHotkeyParsing();
        CheckLatencyPresets();
        CheckSettingsRoundTrip();
        CheckLevelPublisher();
        CheckIconAssets();
        CheckLocalization();
        CheckDeviceBadgeRules();
        CheckClickCoalescer();
        CheckStreamControllerResume();
        CheckHotkeyNormalization();
        CheckClassicWindowLoads();
        CheckWebBridge();       // 放最后：它会来回切语言和主题（结束时切回中文）
        CheckEnglishOnly();

        Report.AppendLine($"---- {_pass} passed, {_fail} failed ----");
        string text = Report.ToString();
        Console.Out.Write(text);
        Console.Out.Flush();
        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "homepodcast-selfcheck.txt"), text); } catch { }
        return _fail == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) { _pass++; Report.AppendLine($"PASS  {name}"); }
        else { _fail++; Report.AppendLine($"FAIL  {name}{(detail is null ? "" : "  -- " + detail)}"); }
    }

    // ---------------------------------------------------------------- 热键
    private static void CheckHotkeyParsing()
    {
        Check("hotkey: Ctrl+Shift+H",
            GlobalHotkey.TryParse("Ctrl+Shift+H", out uint m, out uint vk)
            && m == (MOD_CONTROL | MOD_SHIFT) && vk == 0x48, $"m=0x{m:X} vk=0x{vk:X}");

        Check("hotkey: 大小写与空格无关",
            GlobalHotkey.TryParse(" ctrl + ALT + f9 ", out uint m2, out uint vk2)
            && m2 == (MOD_CONTROL | MOD_ALT) && vk2 == 0x78, $"m=0x{m2:X} vk=0x{vk2:X}");

        // 只有修饰键的组合 RegisterHotKey 会失败，必须提前拦掉。
        Check("hotkey: 只有修饰键 → 拒绝", !GlobalHotkey.TryParse("Ctrl+Shift", out _, out _));
        // 没有修饰键的单键会抢走全局的那个字母，也必须拒绝。
        Check("hotkey: 没有修饰键 → 拒绝", !GlobalHotkey.TryParse("H", out _, out _));
        Check("hotkey: 空串 → 拒绝", !GlobalHotkey.TryParse("", out _, out _));
        Check("hotkey: 乱码 → 拒绝不抛", !GlobalHotkey.TryParse("Ctrl+NotAKey", out _, out _));
    }

    // ---------------------------------------------------------------- 延迟档位
    private static void CheckLatencyPresets()
    {
        // 档位表：帧数是「缓冲提前量」（可为负），毫秒是预计端到端延迟 = 提前量 + 固定开销。
        // 抄错了用户拿去填音画偏移就全错。
        const int fixedMs = LatencyPresets.FixedOverheadMs;
        (string key, int frames, int ms)[] expect =
        [
            ("Extreme", -5513, -125 + fixedMs),
            ("Low", -3308, -75 + fixedMs),
            ("Balanced", 0, fixedMs),
            ("Stable", 11025, 250 + fixedMs),
            ("VeryStable", 33075, 750 + fixedMs),
        ];
        Check("latency: 五档齐全", LatencyPresets.All.Count == 5);
        foreach (var (key, frames, ms) in expect)
        {
            var p = LatencyPresets.All.FirstOrDefault(x => x.Key == key);
            Check($"latency: {key} = {frames} 帧 / {ms} ms",
                p is not null && p.Frames == frames && p.Milliseconds == ms,
                p is null ? "缺档" : $"{p.Frames}/{p.Milliseconds}");
        }
        Check("latency: 只有最低档标实验",
            LatencyPresets.All.Count(p => p.Experimental) == 1 && LatencyPresets.Extreme.Experimental);
        Check("latency: 出厂默认 = 均衡",
            new AppSettings().LatencyFrames == LatencyPresets.Balanced.Frames);
        Check("latency: 未知帧数回落到均衡",
            ReferenceEquals(LatencyPresets.FromFrames(12345), LatencyPresets.Balanced));
        Check("latency: 档位按延迟从低到高排",
            LatencyPresets.All.Zip(LatencyPresets.All.Skip(1), (a, b) => a.Frames < b.Frames).All(x => x));
        Check("latency: 老口径的值按第几档换算",
            ReferenceEquals(LatencyPresets.FromLegacyFrames(11025), LatencyPresets.Extreme)
            && ReferenceEquals(LatencyPresets.FromLegacyFrames(44100), LatencyPresets.Balanced)
            && ReferenceEquals(LatencyPresets.FromLegacyFrames(88200), LatencyPresets.VeryStable));
    }

    // ---------------------------------------------------------------- 设置读写
    private static void CheckSettingsRoundTrip()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "hpc-selfcheck-settings.json");
        try
        {
            File.Delete(tmp);
            var store = new SettingsStore(tmp);

            Check("settings: 文件不存在时给默认值",
                store.Load() is { } fresh && fresh.LatencyFrames == LatencyPresets.Balanced.Frames
                && fresh.LatencyModel == SettingsStore.CurrentLatencyModel);

            var s = store.Load();
            // 这一条曾经是真 bug：WindowLeft 默认是 double.NaN，System.Text.Json 拒绝写 NaN，
            // Save 又把异常吞了 —— 于是「用户还没挪过窗口就改设置」全部存不下去。
            Check("settings: 未设置窗口位置时仍能保存", s.WindowLeft is null);
            s.Volume = 71;
            s.Theme = AppTheme.Dark;
            s.LatencyFrames = LatencyPresets.Low.Frames;
            s.LocalDeviceName = "测试机";
            s.WindowLeft = 123.5;
            store.Save(s);

            var back = store.Load();
            Check("settings: 往返一致",
                back.Volume == 71 && back.Theme == AppTheme.Dark
                && back.LatencyFrames == LatencyPresets.Low.Frames && back.LocalDeviceName == "测试机"
                && back.WindowLeft is { } l && Math.Abs(l - 123.5) < 1e-9);

            // 老版本写的文件没有 LatencyModel：那时 11025 是最低档，升级后必须还是最低档，
            // 而不是被当成新口径里数值相同的「稳」档。
            File.WriteAllText(tmp, "{ \"LatencyFrames\": 11025, \"Volume\": 40 }");
            var migrated = store.Load();
            Check("settings: 老文件的最低档升级后还是最低档",
                migrated.LatencyFrames == LatencyPresets.Extreme.Frames
                && migrated.LatencyModel == SettingsStore.CurrentLatencyModel && migrated.Volume == 40);
            store.Save(migrated);
            Check("settings: 迁移只做一次",
                store.Load().LatencyFrames == LatencyPresets.Extreme.Frames);
            migrated.LatencyFrames = LatencyPresets.Stable.Frames;      // 新口径下的 11025
            store.Save(migrated);
            Check("settings: 新口径的 11025 不会被再迁移一遍",
                store.Load().LatencyFrames == LatencyPresets.Stable.Frames);

            // 半截 JSON（进程写一半被杀）不能让应用起不来。
            File.WriteAllText(tmp, "{ \"Volume\": 7");
            Check("settings: 文件损坏时退回默认值而不是抛", store.Load().Volume == 33);
        }
        catch (Exception ex) { Check("settings: 往返", false, ex.Message); }
        finally { try { File.Delete(tmp); } catch { } }
    }

    // ---------------------------------------------------------------- 电平桥
    private static void CheckLevelPublisher()
    {
        var pub = new LevelPublisher();
        Check("level: 初始为静音", pub.Read() == LevelSample.Silence);

        pub.Publish(0.9f, 0.5f, 0.8f, 0.4f);
        var s = pub.Read();
        Check("level: 四个通道各自独立",
            s.LeftPeak == 0.9f && s.LeftRms == 0.5f && s.RightPeak == 0.8f && s.RightRms == 0.4f);

        pub.Reset();
        Check("level: Reset 打回零", pub.Read() == LevelSample.Silence);

        // Read 不得分配 —— 60fps 下这是最容易把界面拖卡的地方。
        pub.Publish(0.5f, 0.3f, 0.5f, 0.3f);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++) { var _ = pub.Read(); }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check("level: Read() 一万次零分配", allocated == 0, $"allocated={allocated} bytes");
    }

    // ---------------------------------------------------------------- 图标
    private static void CheckIconAssets()
    {
        (string name, string b64)[] icons =
        [
            ("tray-idle-light", Assets.EmbeddedAssetData.TrayIdleLight),
            ("tray-idle-dark", Assets.EmbeddedAssetData.TrayIdleDark),
            ("tray-connected-light", Assets.EmbeddedAssetData.TrayConnectedLight),
            ("tray-connected-dark", Assets.EmbeddedAssetData.TrayConnectedDark),
            ("tray-streaming-light", Assets.EmbeddedAssetData.TrayStreamingLight),
            ("tray-streaming-dark", Assets.EmbeddedAssetData.TrayStreamingDark),
        ];
        foreach (var (name, b64) in icons)
        {
            try
            {
                byte[] ico = Convert.FromBase64String(b64);
                // ICONDIR: reserved=0, type=1(icon), count>0
                bool header = ico.Length > 6 && ico[0] == 0 && ico[1] == 0 && ico[2] == 1 && ico[3] == 0
                              && BitConverter.ToUInt16(ico, 4) > 0;
                IntPtr h = Interop.IconLoader.FromIcoBytes(ico, 16, 16);
                bool made = h != IntPtr.Zero;
                if (made) DestroyIcon(h);
                Check($"icon: {name} 能解析并造出 HICON", header && made);
            }
            catch (Exception ex) { Check($"icon: {name}", false, ex.Message); }
        }

        try
        {
            byte[] png = Convert.FromBase64String(Assets.EmbeddedAssetData.AppPng256);
            Check("icon: app-256.png 头部正确",
                png.Length > 8 && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47);
        }
        catch (Exception ex) { Check("icon: app-256.png", false, ex.Message); }
    }

    // ---------------------------------------------------------------- 本地化
    private static void CheckLocalization()
    {
        // 两本字典的键必须严格同集合：少一个键不会报错，只会在界面上显示键名。
        var zh = LoadStringKeys(Loc.ChineseUri);
        var en = LoadStringKeys(Loc.EnglishUri);
        Check("i18n: 中文字典非空", zh.Count > 50, $"count={zh.Count}");
        var missingEn = zh.Except(en).ToArray();
        var extraEn = en.Except(zh).ToArray();
        Check("i18n: 英文字典没有缺键", missingEn.Length == 0, string.Join(",", missingEn.Take(8)));
        Check("i18n: 英文字典没有多余键", extraEn.Length == 0, string.Join(",", extraEn.Take(8)));

        // 每个 SessionState 都要有对应的状态文案，否则界面上会冒出 "S.State.Xxx"。
        foreach (SessionState st in Enum.GetValues<SessionState>())
            Check($"i18n: S.State.{st} 存在", zh.Contains("S.State." + st));

        // 每个延迟档位要有标题和说明。
        foreach (var p in LatencyPresets.All)
        {
            Check($"i18n: S.Latency.{p.Key} 存在", zh.Contains("S.Latency." + p.Key));
            Check($"i18n: S.Latency.Desc.{p.Key} 存在", zh.Contains("S.Latency.Desc." + p.Key));
        }
    }

    private static HashSet<string> LoadStringKeys(string relativeUri)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var dict = new System.Windows.ResourceDictionary { Source = new Uri(relativeUri, UriKind.Relative) };
            foreach (var k in dict.Keys) if (k is string s) set.Add(s);
        }
        catch (Exception ex) { Check($"i18n: 加载 {relativeUri}", false, ex.Message); }
        return set;
    }

    // ---------------------------------------------------------------- 设备徽章规则
    private static void CheckDeviceBadgeRules()
    {
        var home = new DiscoveredDevice("a", "客厅", "AppleTV14,1",
            System.Net.IPAddress.Loopback, 7000, AirPlayGeneration.AirPlay2,
            RequiresPassword: false, HomeMembersOnly: true, Firmware: null);
        var pwd = new DiscoveredDevice("b", "书房", "AudioAccessory5,1",
            System.Net.IPAddress.Loopback, 7000, AirPlayGeneration.AirPlay2,
            RequiresPassword: true, HomeMembersOnly: false, Firmware: null);
        var ok = new DiscoveredDevice("c", "卧室", "AudioAccessory6,1",
            System.Net.IPAddress.Loopback, 7000, AirPlayGeneration.AirPlay2,
            RequiresPassword: false, HomeMembersOnly: false, Firmware: null);

        // ui-spec 2.1：仅限家庭 → 整行不可点；需密码 → 可点但给提示。
        Check("device: 仅限家庭不可选", !new DeviceItemViewModel(home).IsSelectable);
        Check("device: 需密码仍可选", new DeviceItemViewModel(pwd).IsSelectable);
        Check("device: 普通设备可选", new DeviceItemViewModel(ok).IsSelectable);
        Check("device: 仅限家庭要给出改设置的指路话", new DeviceItemViewModel(home).ShowHint);
        Check("device: 需密码要给出说明", new DeviceItemViewModel(pwd).ShowHint);
        Check("device: 普通设备不显示提示行", !new DeviceItemViewModel(ok).ShowHint);
        Check("device: 机型串映射成中文名", new DeviceItemViewModel(ok).Subtitle.Contains("HomePod"));
    }
}

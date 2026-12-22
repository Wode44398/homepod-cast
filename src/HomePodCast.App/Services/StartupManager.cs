using Microsoft.Win32;

namespace HomePodCast.App.Services;

/// <summary>
/// 开机自启：HKCU\Software\Microsoft\Windows\CurrentVersion\Run。
///
/// 为什么不用计划任务：要 COM（TaskService）或 schtasks.exe，而且登录时启动的任务跑在
/// shell 正常启动序列**之外**，会和 Explorer 建托盘竞争。为什么不用「启动」文件夹快捷方式：
/// 要 IShellLink COM，exe 一挪 .lnk 就烂掉。计划任务唯一多给的能力是「免 UAC 提权启动」，
/// 而本应用永远不该需要提权。
/// </summary>
public static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = SettingsStore.ProfileName;
    /// <summary>自启拉起时带的参数，用来决定「启动即最小化到托盘」。</summary>
    public const string StartArgs = "--minimized";

    /// <summary>
    /// 必须用 Environment.ProcessPath：单文件发布下 Assembly.Location 是**空串**，
    /// 而 AppContext.BaseDirectory 指向 %TEMP% 里的解压目录 —— 写进注册表就是个几天后失效的路径。
    /// </summary>
    public static string ExecutablePath =>
        Environment.ProcessPath ?? Environment.GetCommandLineArgs()[0];

    private static string CommandLine => $"\"{ExecutablePath}\" {StartArgs}";

    /// <summary>
    /// 演练开关（<c>--ui-demo</c> 用）：打开后 <see cref="Enable"/> / <see cref="Disable"/> / <see cref="IsEnabled"/>
    /// 只动内存里的一个标志，**一个字节都不读写注册表**。演示界面时点「开机启动」不该真的改用户的自启项。
    /// </summary>
    public static bool DryRun { get; set; }
    private static bool _dryRunEnabled;

    public static bool IsEnabled()
    {
        if (DryRun) return _dryRunEnabled;
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        if (run?.GetValue(ValueName) is not string cmd || cmd.Length == 0) return false;
        return IsApproved();
    }

    /// <summary>Run 项在，但用户在任务管理器/设置里把它禁用了。</summary>
    public static bool IsBlockedByUser()
    {
        if (DryRun) return false;
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        if (run?.GetValue(ValueName) is not string) return false;
        return !IsApproved();
    }

    /// <summary>
    /// **未文档化，只读不写。** 任务管理器「启动应用」里的启用/禁用状态存在
    /// StartupApproved\Run 下，是一个 12 字节 REG_BINARY：byte[0] 的 bit0 置位 = 已禁用
    /// （实测 0x02 = 启用，0x01/0x03 = 禁用），byte[4..11] 是禁用时刻的 FILETIME。
    /// 永远别写这个键（那是用户的地盘），但**必须读**，否则你的复选框会对用户说谎：
    /// Run 项还在，实际却根本不会启动。
    /// </summary>
    private static bool IsApproved()
    {
        using var k = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        if (k?.GetValue(ValueName) is not byte[] b || b.Length == 0) return true; // 没有记录 = 启用
        return (b[0] & 0x01) == 0;
    }

    public static void Enable()
    {
        if (DryRun) { _dryRunEnabled = true; return; }
        using var run = Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
                        ?? throw new InvalidOperationException(Msg.T("打不开 HKCU 的 Run 键", "Cannot open the HKCU Run key"));
        run.SetValue(ValueName, CommandLine, RegistryValueKind.String);
    }

    public static void Disable()
    {
        if (DryRun) { _dryRunEnabled = false; return; }
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        run?.DeleteValue(ValueName, throwOnMissingValue: false);
        // 留着旧的 StartupApproved 记录本身无害，但清掉可以避免下次 Enable() 被一条
        // 陈年的「用户已禁用」记录静默压住。
        using var app = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
        app?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>exe 挪过位置时把注册表里的路径刷新掉（单文件 exe 经常被用户搬来搬去）。</summary>
    public static void RefreshPathIfStale()
    {
        if (DryRun) return;
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (run?.GetValue(ValueName) is string cmd && !string.Equals(cmd, CommandLine, StringComparison.OrdinalIgnoreCase))
            run.SetValue(ValueName, CommandLine, RegistryValueKind.String);
    }

    public static bool LaunchedAtStartup(string[] args) =>
        Array.Exists(args, a => string.Equals(a, StartArgs, StringComparison.OrdinalIgnoreCase));
}

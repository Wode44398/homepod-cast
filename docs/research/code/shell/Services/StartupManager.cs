using Microsoft.Win32;

namespace HomePodCast.App.Services;

/// <summary>
/// Run-at-logon via HKCU\...\CurrentVersion\Run.
/// Chosen over Task Scheduler (needs COM/TaskService or schtasks.exe, and a
/// scheduled task started at logon runs OUTSIDE the shell's normal startup
/// sequence which can race Explorer's tray) and over a Startup-folder shortcut
/// (needs IShellLink COM, and the .lnk goes stale when the exe moves).
/// The only thing Task Scheduler buys you is "run elevated without a UAC prompt",
/// which this app must never need.
/// </summary>
public static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "HomePodCast";
    private const string StartArgs = "--minimized";

    /// <summary>
    /// Environment.ProcessPath is the apphost .exe even under PublishSingleFile
    /// (Assembly.Location returns "" there, and AppContext.BaseDirectory points at
    /// the %TEMP%\.net extraction folder when native libs are self-extracted).
    /// </summary>
    public static string ExecutablePath =>
        Environment.ProcessPath ?? Environment.GetCommandLineArgs()[0];

    private static string CommandLine => $"\"{ExecutablePath}\" {StartArgs}";

    public static bool IsEnabled()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        if (run?.GetValue(ValueName) is not string cmd || cmd.Length == 0) return false;
        return IsApproved();
    }

    /// <summary>True when the Run entry exists but the user disabled it in Task Manager / Settings.</summary>
    public static bool IsBlockedByUser()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        if (run?.GetValue(ValueName) is not string) return false;
        return !IsApproved();
    }

    /// <summary>
    /// UNDOCUMENTED, read-only. Task Manager's "Startup apps" enable/disable state
    /// lives in StartupApproved\Run as a 12-byte REG_BINARY: byte[0] bit 0 set =>
    /// disabled (observed 0x02 = enabled, 0x01/0x03 = disabled), bytes 4..11 are the
    /// FILETIME of the disable. Never write this key - let the user own it - but do
    /// read it, otherwise your checkbox lies to the user.
    /// </summary>
    private static bool IsApproved()
    {
        using var k = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        if (k?.GetValue(ValueName) is not byte[] b || b.Length == 0) return true; // no record == enabled
        return (b[0] & 0x01) == 0;
    }

    public static void Enable()
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
                        ?? throw new InvalidOperationException("cannot open HKCU Run key");
        run.SetValue(ValueName, CommandLine, RegistryValueKind.String);
    }

    public static void Disable()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        run?.DeleteValue(ValueName, throwOnMissingValue: false);
        // Leaving a stale StartupApproved record behind is harmless, but clearing it
        // means a later Enable() is not silently pre-disabled by an old user choice.
        using var app = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
        app?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>Rewrite the stored path if the exe moved (single-file apps get copied around a lot).</summary>
    public static void RefreshPathIfStale()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (run?.GetValue(ValueName) is string cmd && !string.Equals(cmd, CommandLine, StringComparison.OrdinalIgnoreCase))
            run.SetValue(ValueName, CommandLine, RegistryValueKind.String);
    }

    public static bool LaunchedAtStartup(string[] args) =>
        Array.Exists(args, a => string.Equals(a, StartArgs, StringComparison.OrdinalIgnoreCase));
}

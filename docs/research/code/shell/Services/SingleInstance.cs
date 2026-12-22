using System.Diagnostics;
using System.Threading;
using System.Windows.Interop;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Services;

/// <summary>
/// Mutex gate + broadcast wake-up.
///
/// Why a broadcast and not a named pipe: no payload is needed (we only want
/// "show yourself"), it is ~20 lines, and it works before the first instance has
/// created its main window. Downsides, both handled below:
///   * HWND_BROADCAST reaches TOP-LEVEL windows only, so the receiving window
///     must not be message-only.
///   * The receiving instance cannot call SetForegroundWindow on its own, so the
///     NEW instance (which is the foreground process, the user just launched it)
///     calls AllowSetForegroundWindow(ASFW_ANY) BEFORE broadcasting.
/// If you ever need to pass argv to the running instance, swap the broadcast for
/// a NamedPipeServerStream and keep the AllowSetForegroundWindow call.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    // Local\ scopes the mutex to the logon session -> two users on the same box
    // each get their own instance, which is what you want for a per-user app.
    private const string MutexName = @"Local\HomePodCast.SingleInstance.{6E5A2F41-9C2B-4E64-9A6E-7C2E1B4A55D1}";
    private const string WakeMessageName = "HomePodCast.WakeUp.{6E5A2F41-9C2B-4E64-9A6E-7C2E1B4A55D1}";

    private readonly Mutex _mutex;
    private bool _owned;

    public static uint WakeMessage { get; } = RegisterWindowMessageW(WakeMessageName);

    private SingleInstance(Mutex m, bool owned) { _mutex = m; _owned = owned; }

    public bool IsFirstInstance => _owned;

    public static SingleInstance Acquire()
    {
        var m = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // Handle the abandoned-mutex case: previous instance was killed.
            try
            {
                if (m.WaitOne(TimeSpan.Zero)) createdNew = true;
            }
            catch (AbandonedMutexException) { createdNew = true; }
        }
        return new SingleInstance(m, createdNew);
    }

    /// <summary>Called by the SECOND instance right before it exits.</summary>
    public static void SignalExistingInstance()
    {
        // Grant everyone the right to steal foreground; we are the foreground
        // process at this moment, so this call is allowed to succeed.
        AllowSetForegroundWindow(ASFW_ANY);
        PostMessageW(HWND_BROADCAST, WakeMessage, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Hook this into the tray host window's WndProc.</summary>
    public static bool IsWakeMessage(int msg) => (uint)msg == WakeMessage;

    public void Dispose()
    {
        if (_owned) { try { _mutex.ReleaseMutex(); } catch { } _owned = false; }
        _mutex.Dispose();
    }
}

public static class WindowActivation
{
    /// <summary>
    /// Bring a hidden/minimised WPF window back. SetForegroundWindow only works if
    /// the caller is allowed to (see SetForegroundWindow remarks); when the caller
    /// is the tray icon click or a broadcast preceded by AllowSetForegroundWindow,
    /// it is. If it still fails the taskbar button flashes, which is the OS's
    /// intended behaviour - do NOT reach for the AttachThreadInput hack.
    /// </summary>
    public static void ForceShow(System.Windows.Window w)
    {
        if (!w.IsVisible) w.Show();
        w.ShowInTaskbar = true;
        if (w.WindowState == System.Windows.WindowState.Minimized)
            w.WindowState = System.Windows.WindowState.Normal;

        IntPtr h = new WindowInteropHelper(w).Handle;
        if (h != IntPtr.Zero)
        {
            ShowWindow(h, SW_RESTORE);
            SetForegroundWindow(h);
        }
        w.Activate();
        w.Focus();
    }
}

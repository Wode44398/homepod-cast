using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace HomePodCast.App.Services;

/// <summary>
/// 进程侧的小工具：可执行文件路径与主窗口标题。
/// 单独放一层是因为这两件事都会在**普通用户 → 提权进程**方向上失败，
/// 而失败的表现全是异常而不是返回码，散在枚举循环里非常容易漏掉一层 try。
/// </summary>
internal static class AudioSourceProcesses
{
    /// <summary>
    /// 取进程映像路径。
    ///
    /// 【为什么不只用 <c>Process.MainModule.FileName</c>】它内部走的是
    /// <c>PROCESS_QUERY_INFORMATION | PROCESS_VM_READ</c>，对提权进程（以管理员跑的播放器、
    /// 系统服务）会直接 <c>Win32Exception 拒绝访问</c> —— <c>AudioSessionList</c> 里也正是因此
    /// 把 <c>ExecutablePath</c> 留成 null。<c>QueryFullProcessImageNameW</c> 只要
    /// <c>PROCESS_QUERY_LIMITED_INFORMATION</c>，同一用户下的提权进程通常也能打开，
    /// 所以它能把一部分"没有图标"的会话救回来。
    /// </summary>
    public static string? TryGetImagePath(int processId)
    {
        if (processId <= 0) return null;
        IntPtr h = IntPtr.Zero;
        try
        {
            h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (h == IntPtr.Zero) return null;
            var sb = new StringBuilder(1024);
            int cap = sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref cap) ? sb.ToString(0, cap) : null;
        }
        catch (Exception) { return null; }
        finally { if (h != IntPtr.Zero) CloseHandle(h); }
    }

    /// <summary>
    /// 取主窗口标题。空串一律折成 null（契约里 <c>WindowTitle</c> 允许为空，UI 靠 null 决定不画那一行）。
    /// 进程随时可能在两次枚举之间退出，<c>GetProcessById</c> 会抛 <c>ArgumentException</c>，
    /// 所以整块包起来。
    /// </summary>
    public static string? TryGetWindowTitle(int processId)
    {
        if (processId <= 0) return null;
        try
        {
            using Process p = Process.GetProcessById(processId);
            string t = p.MainWindowTitle;
            return string.IsNullOrWhiteSpace(t) ? null : t;
        }
        catch (Exception) { return null; }
    }

    private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int dwFlags,
                                                          StringBuilder lpExeName, ref int lpdwSize);
}

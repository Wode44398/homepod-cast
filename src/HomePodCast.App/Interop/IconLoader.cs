using System.IO;
using System.Runtime.InteropServices;

namespace HomePodCast.App.Interop;

/// <summary>
/// 把一段 .ico 字节变成任意尺寸的 HICON，不依赖 System.Drawing / WinForms，也不落盘。
///
/// **为什么不用 <c>LoadIconMetric(hinst, MAKEINTRESOURCE(id), ...)</c>**：
/// 它要求图标是某个已加载模块里的 Win32 RT_GROUP_ICON 资源，而
/// <c>Marshal.GetHINSTANCE(typeof(T).Module)</c> 给的是**托管程序集**的 HINSTANCE —— 那里面
/// 根本没有 Win32 图标资源，调用会直接失败。apphost 的 .exe 里倒是有 &lt;ApplicationIcon&gt;，
/// 但它的资源 id 是 SDK 实现细节；PublishSingleFile 下托管程序集更是连模块基址都没有。
/// 自己解析 .ico 头把这些全绕开了，三种发布形态下行为一致。
/// （出处：docs/research/desktop-shell-wpf.md §2.3、坑清单第 6 条）
/// </summary>
public static class IconLoader
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(
        byte[] presbits, uint dwResSize, [MarshalAs(UnmanagedType.Bool)] bool fIcon,
        uint dwVer, int cxDesired, int cyDesired, uint Flags);

    private const uint LR_DEFAULTCOLOR = 0x0000;
    /// <summary>CreateIconFromResourceEx 的 dwVer 固定是 0x00030000，别写成 3。</summary>
    private const uint ICON_VERSION = 0x00030000;

    // ICONDIR = WORD reserved(0) | WORD type(1=icon) | WORD count，共 6 字节
    // ICONDIRENTRY = 16 字节，从偏移 6 起连续排列：
    //   +0  BYTE  宽（0 表示 256）
    //   +1  BYTE  高（0 表示 256）
    //   +2  BYTE  调色板色数
    //   +3  BYTE  保留
    //   +4  WORD  平面数
    //   +6  WORD  位深
    //   +8  DWORD 该帧字节数
    //   +12 DWORD 该帧在文件中的偏移
    private const int IconDirSize = 6;
    private const int IconDirEntrySize = 16;

    /// <summary>从 .ico 字节里挑出最接近请求尺寸的那一帧并造出 HICON。</summary>
    public static IntPtr FromIcoBytes(ReadOnlySpan<byte> ico, int cx, int cy)
    {
        if (ico.Length < IconDirSize) throw new ArgumentException(Msg.T("不是合法的 .ico", "Not a valid .ico"), nameof(ico));
        int count = BitConverter.ToUInt16(ico[4..6]);
        if (count == 0) throw new ArgumentException(Msg.T(".ico 里没有任何帧", "The .ico contains no frames"), nameof(ico));

        int bestIdx = -1, bestScore = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int e = IconDirSize + i * IconDirEntrySize;
            if (e + IconDirEntrySize > ico.Length) break;
            int w = ico[e] == 0 ? 256 : ico[e];
            int h = ico[e + 1] == 0 ? 256 : ico[e + 1];
            // 优先精确命中；否则宁可挑比目标大的（缩小比放大好看），最后才挑更小的。
            int score = (w == cx && h == cy) ? 0
                      : (w >= cx && h >= cy) ? 1000 + (w - cx)
                      : 100000 + (cx - w);
            if (score < bestScore) { bestScore = score; bestIdx = i; }
        }
        if (bestIdx < 0) throw new ArgumentException(Msg.T(".ico 里没有可用的帧", "The .ico contains no usable frame"), nameof(ico));

        int be = IconDirSize + bestIdx * IconDirEntrySize;
        uint size = BitConverter.ToUInt32(ico[(be + 8)..(be + 12)]);
        uint off = BitConverter.ToUInt32(ico[(be + 12)..(be + 16)]);
        if (off + size > (uint)ico.Length) throw new ArgumentException(Msg.T(".ico 被截断", "The .ico is truncated"), nameof(ico));

        byte[] frame = ico.Slice((int)off, (int)size).ToArray();
        IntPtr hicon = CreateIconFromResourceEx(frame, size, fIcon: true, ICON_VERSION, cx, cy, LR_DEFAULTCOLOR);
        if (hicon == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return hicon;
    }

    /// <summary>按当前 DPI 的小图标度量取帧（通知区域用的就是这个尺寸）。</summary>
    public static IntPtr TrayIconFromIcoBytes(ReadOnlySpan<byte> ico) =>
        FromIcoBytes(ico, Win32.GetSystemMetrics(Win32.SM_CXSMICON), Win32.GetSystemMetrics(Win32.SM_CYSMICON));

    /// <summary>从托管 EmbeddedResource 读 .ico 原始字节（本工程当前没有这样的资源，留给集成方）。</summary>
    public static byte[] LoadEmbedded(string resourceName)
    {
        using var s = typeof(IconLoader).Assembly.GetManifestResourceStream(resourceName)
                      ?? throw new InvalidOperationException(Msg.T($"找不到嵌入资源 '{resourceName}'", $"Embedded resource '{resourceName}' not found"));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}

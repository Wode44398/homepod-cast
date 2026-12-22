using System.IO;
using System.Runtime.InteropServices;

namespace HomePodCast.App.Interop;

/// <summary>
/// Turns a .ico byte blob into an HICON at exactly the size the shell wants,
/// with no System.Drawing / WinForms dependency and no file on disk.
///
/// Why not LoadIconMetric(hinst, MAKEINTRESOURCE(id), ...): that needs the icon to
/// be a Win32 RT_GROUP_ICON resource in a loaded module, and
/// Marshal.GetHINSTANCE(typeof(T).Module) hands you the MANAGED assembly's
/// HINSTANCE - which has no Win32 icon resources. The apphost .exe does have the
/// &lt;ApplicationIcon&gt;, but its resource id is an SDK implementation detail, and
/// under PublishSingleFile the managed assembly has no module base at all.
/// Parsing the .ico ourselves sidesteps all of that and works identically in
/// framework-dependent, self-contained and single-file builds.
///
/// Ship the .ico as an EmbeddedResource with 16/20/24/32/48/64/256 px frames.
/// </summary>
public static class IconLoader
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(
        byte[] presbits, uint dwResSize, [MarshalAs(UnmanagedType.Bool)] bool fIcon,
        uint dwVer, int cxDesired, int cyDesired, uint Flags);

    private const uint LR_DEFAULTCOLOR = 0x0000;
    private const uint ICON_VERSION = 0x00030000;

    /// <summary>Load the frame closest to the requested size out of a .ico blob.</summary>
    public static IntPtr FromIcoBytes(ReadOnlySpan<byte> ico, int cx, int cy)
    {
        // ICONDIR: WORD reserved(0), WORD type(1=icon), WORD count
        if (ico.Length < 6) throw new ArgumentException("not an .ico", nameof(ico));
        int count = BitConverter.ToUInt16(ico[4..6]);
        if (count == 0) throw new ArgumentException("empty .ico", nameof(ico));

        int bestIdx = -1, bestScore = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            // ICONDIRENTRY is 16 bytes, starting at offset 6
            int e = 6 + i * 16;
            if (e + 16 > ico.Length) break;
            int w = ico[e] == 0 ? 256 : ico[e];
            int h = ico[e + 1] == 0 ? 256 : ico[e + 1];
            // prefer exact, then the smallest frame that is >= requested
            int score = (w == cx && h == cy) ? 0
                      : (w >= cx && h >= cy) ? 1000 + (w - cx)
                      : 100000 + (cx - w);
            if (score < bestScore) { bestScore = score; bestIdx = i; }
        }
        if (bestIdx < 0) throw new ArgumentException("no usable frame", nameof(ico));

        int be = 6 + bestIdx * 16;
        uint size = BitConverter.ToUInt32(ico[(be + 8)..(be + 12)]);
        uint off = BitConverter.ToUInt32(ico[(be + 12)..(be + 16)]);
        if (off + size > (uint)ico.Length) throw new ArgumentException("truncated .ico", nameof(ico));

        byte[] frame = ico.Slice((int)off, (int)size).ToArray();
        IntPtr hicon = CreateIconFromResourceEx(frame, size, fIcon: true, ICON_VERSION, cx, cy, LR_DEFAULTCOLOR);
        if (hicon == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return hicon;
    }

    /// <summary>Small-icon metric for the notification area on the current DPI.</summary>
    public static IntPtr TrayIconFromIcoBytes(ReadOnlySpan<byte> ico) =>
        FromIcoBytes(ico, Win32.GetSystemMetrics(Win32.SM_CXSMICON), Win32.GetSystemMetrics(Win32.SM_CYSMICON));

    public static byte[] LoadEmbedded(string resourceName)
    {
        using var s = typeof(IconLoader).Assembly.GetManifestResourceStream(resourceName)
                      ?? throw new InvalidOperationException($"embedded resource '{resourceName}' not found");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}

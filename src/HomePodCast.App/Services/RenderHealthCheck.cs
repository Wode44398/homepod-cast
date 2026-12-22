using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace HomePodCast.App.Services;

/// <summary>
/// 开机自检：确认 WPF 真的把窗口画出来了；没画出来就当场降级到软件渲染。
///
/// <b>为什么需要这个。</b>本机（Windows 11 26200）上装了两个 <b>虚拟显示适配器</b>
/// （向日葵的 <c>OrayIddDriver</c>、GameViewer 的 Virtual Display Adapter）。这类
/// Indirect Display Driver 会让 WPF 的硬件呈现路径失效：
/// <list type="bullet">
/// <item><c>RenderCapability.Tier</c> 仍然报 2（全硬件），WPF 自己**不会**降级；</item>
/// <item>布局、命中测试、UI Automation 树全都正常；</item>
/// <item>但一个像素都不呈现 —— 用户看到的是一个纯色空窗口，
///   带 Mica 时那层深色其实是 DWM 画的背景，不是我们画的。</item>
/// </list>
/// 对用户来说这就等于"软件是坏的"，所以不能只留一个环境变量开关等人来翻。
///
/// <b>怎么判定。</b><c>PrintWindow(PW_RENDERFULLCONTENT)</c> 取窗口的呈现结果，然后看
/// 采样点的**亮度极差**。判据不能用"有几种颜色"——Mica 自带噪点纹理，一个什么都没画的
/// Mica 窗口也能采到 6 种颜色（本机实测踩过这个坑）。而亮度极差分得干干净净：
/// <list type="bullet">
/// <item>没画出来：min=max=32，极差 <b>0</b>，亮像素 0 个</item>
/// <item>画出来了：min=0 max=255，极差 <b>255</b>，亮像素 27 个</item>
/// </list>
/// 任何画得出来的界面都必然同时有近白的文字和深色的底（浅色主题则反过来），
/// 极差不可能小；而没画出来时整窗就是一片同亮度的噪点。
///
/// <b>怎么救。</b><see cref="RenderOptions.ProcessRenderMode"/> 可以在运行时改，
/// 改完让可视树重画即可，不用重启。同时把结果落盘，下次直接以软件模式启动，省掉这一跳。
/// </summary>
public static class RenderHealthCheck
{
    /// <summary>
    /// 亮度极差低于这个值就判定"什么都没画出来"。
    /// 实测两端是 0 与 255，取 40 留足余量，既不会把噪点误判成内容，也不会误伤真界面。
    /// </summary>
    private const int BlankLuminanceRange = 40;

    /// <summary>采样步长（像素）。630×1080 下约 2200 个采样点，足够且开销可忽略。</summary>
    private const int SampleStep = 17;

    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int DIB_RGB_COLORS = 0;

    public enum Result
    {
        /// <summary>画出来了，一切正常。</summary>
        Healthy,

        /// <summary>没画出来，已切到软件渲染。</summary>
        RecoveredBySoftwareRendering,

        /// <summary>本来就在软件模式，或者没法判定（取图失败），不做处理。</summary>
        Skipped,
    }

    /// <summary>
    /// 检查 <paramref name="window"/> 是否真的被画出来了。必须在窗口显示且至少渲染过一帧之后调用
    /// （<c>ContentRendered</c> 之后再排一次 <c>Dispatcher</c> 就够）。
    /// </summary>
    public static Result Check(Window window, Action<string>? log = null)
    {
        if (RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly)
            return Result.Skipped;

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return Result.Skipped;

        int? range = MeasureLuminanceRange(hwnd);
        if (range is null)
        {
            log?.Invoke(Msg.T("渲染自检：取窗口图失败，跳过（不做降级，宁可漏判也不误判）", "Render check: could not capture the window, skipped"));
            return Result.Skipped;
        }

        if (range >= BlankLuminanceRange)
        {
            log?.Invoke(Msg.T($"渲染自检：正常（亮度极差 {range}）", $"Render check: OK (luminance range {range})"));
            return Result.Healthy;
        }

        log?.Invoke(Msg.T($"渲染自检：窗口亮度极差只有 {range} —— 硬件呈现没有输出，切软件渲染。", $"Render check: window luminance range is only {range}; hardware rendering produced no output, switching to software rendering. ")
                    + Msg.T("常见原因是系统里装了虚拟显示适配器（远程控制/串流软件）。", "This is usually caused by a virtual display adapter (remote control or streaming software)."));

        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        // 让整棵可视树重画一遍，否则要等下一次自然失效才会重绘。
        window.InvalidateVisual();
        if (window.Content is UIElement content)
        {
            content.InvalidateVisual();
            content.InvalidateMeasure();
            content.InvalidateArrange();
        }

        return Result.RecoveredBySoftwareRendering;
    }

    /// <summary>
    /// 用 PrintWindow 把窗口的呈现结果取到内存位图，返回采样点的亮度极差（0..255）。
    /// 取不到返回 null（调用方按"无法判定"处理，绝不据此降级）。
    /// </summary>
    private static int? MeasureLuminanceRange(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out RECT r)) return null;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) return null;

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;

        IntPtr memDc = IntPtr.Zero, bitmap = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return null;

            bitmap = CreateCompatibleBitmap(screenDc, w, h);
            if (bitmap == IntPtr.Zero) return null;

            previous = SelectObject(memDc, bitmap);
            if (!PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT)) return null;

            // GetDIBits 要求位图当前不在任何 DC 里被选中
            SelectObject(memDc, previous);
            previous = IntPtr.Zero;

            var info = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,          // 负数 = 自上而下，省得再翻一次
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,      // BI_RGB
            };

            int[] pixels = new int[w * h];
            if (GetDIBits(memDc, bitmap, 0, (uint)h, pixels, ref info, DIB_RGB_COLORS) == 0)
                return null;

            int min = 255, max = 0;
            for (int y = 0; y < h; y += SampleStep)
            {
                int row = y * w;
                for (int x = 0; x < w; x += SampleStep)
                {
                    int argb = pixels[row + x];
                    int lum = (299 * ((argb >> 16) & 0xFF)
                             + 587 * ((argb >> 8) & 0xFF)
                             + 114 * (argb & 0xFF)) / 1000;
                    if (lum < min) min = lum;
                    if (lum > max) max = lum;
                    if (max - min >= BlankLuminanceRange) return max - min;   // 够亮就不用再扫
                }
            }
            return max - min;
        }
        finally
        {
            if (previous != IntPtr.Zero) SelectObject(memDc, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines,
                                        int[] bits, ref BITMAPINFOHEADER info, int usage);
}

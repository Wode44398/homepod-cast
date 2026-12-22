using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace HomePodCast.App.Services;

/// <summary>
/// 进程图标 → PNG 字节。契约里 <c>AudioSessionInfo.IconPngBytes</c> 明确写了
/// 「UI 只在这里拿图标，不自己去 P/Invoke」，所以这一层必须把 HICON 变成与 UI 线程无关的字节。
///
/// 【为什么不用 System.Drawing】<c>UseWPF</c> 工程默认只引 <c>Microsoft.WindowsDesktop.App.WPF</c>，
/// <c>System.Drawing.Common</c> 不在里面（.NET 7 起它是独立 NuGet 包）。用 <c>Icon.ToBitmap()</c>
/// 那条路要动 csproj，而 csproj 不归我改。WPF 自带的
/// <c>Imaging.CreateBitmapSourceFromHIcon</c> + <c>PngBitmapEncoder</c> 一样够用，还顺带保住了
/// 32 位 alpha（<c>Bitmap.FromHicon</c> 反而会丢 alpha，那是个经典坑）。
///
/// 【线程】<c>BitmapSource</c> 是 <c>DispatcherObject</c>，第一次在某条线程上 new 会给那条线程
/// **创建一个 Dispatcher 并永久留着**。所以本类只允许在音源刷新那一条专属工作线程上调用，
/// 由它在退出时 <c>InvokeShutdown</c>；扔到线程池上调会给每个池线程种一个 Dispatcher。
/// </summary>
internal static class AudioSourceIcons
{
    /// <summary>提取尺寸。UI 里图标最大 24px，@2 DPI 下 48 够用；再大只是白占内存。</summary>
    private const int IconSize = 48;

    /// <summary>
    /// 取一个进程的图标 PNG。取不到返回 null —— **绝不抛**：
    /// 契约要求「取图标失败不能让整个列表挂掉」，而这条路径上能抛的东西太多了
    /// （进程已退出、exe 在网络盘上、exe 根本没有图标资源、提权进程读不到路径）。
    /// </summary>
    /// <param name="executablePath">进程主模块路径，可能为 null。</param>
    /// <param name="sessionIconPath">
    /// <c>IAudioSessionControl2::GetIconPath</c> 给的 <c>C:\path\app.exe,-101</c> 形式，可能为 null。
    /// 只在 <paramref name="executablePath"/> 拿不到时用它兜底。
    /// </param>
    public static byte[]? TryGetPng(string? executablePath, string? sessionIconPath)
    {
        byte[]? png = FromPathSpec(executablePath, 0);
        if (png is not null) return png;

        if (sessionIconPath is null) return null;
        (string file, int index) = ParseIconPath(sessionIconPath);
        return file.Length == 0 ? null : FromPathSpec(file, index);
    }

    /// <summary>
    /// 拆 <c>"@%SystemRoot%\System32\AudioSrv.Dll,-202"</c>：
    /// 前导 <c>@</c> 是间接字符串资源的标记，要去掉；<c>%VAR%</c> 要展开，
    /// 不展开的话 <c>PrivateExtractIcons</c> 只会返回 0 个图标（不报错，就是没图标）。
    /// </summary>
    private static (string File, int Index) ParseIconPath(string spec)
    {
        string s = spec.TrimStart('@');
        int comma = s.LastIndexOf(',');
        int index = 0;
        if (comma > 0 && int.TryParse(s.AsSpan(comma + 1), out int parsed))
        {
            index = parsed;
            s = s[..comma];
        }
        try { s = Environment.ExpandEnvironmentVariables(s); } catch { }
        return (s.Trim('"'), index);
    }

    private static byte[]? FromPathSpec(string? file, int index)
    {
        if (string.IsNullOrWhiteSpace(file)) return null;
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            var icons = new IntPtr[1];
            var ids = new int[1];
            // 【负号的含义】nIconIndex < 0 时 PrivateExtractIcons 按**资源 ID 的绝对值**取，
            // 而不是按序号 —— 这正是 GetIconPath 那种 "file,-101" 的约定。
            // 用 ExtractIconEx 走这条路会取错图标（它把负数当序号），而且一样不报错。
            int got = PrivateExtractIconsW(file, index, IconSize, IconSize, icons, ids, 1, 0);
            if (got <= 0 || icons[0] == IntPtr.Zero) return null;
            hIcon = icons[0];

            BitmapSource src = Imaging.CreateBitmapSourceFromHIcon(
                hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(src));
            using var ms = new MemoryStream(4096);
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch (Exception)
        {
            // 故意 catch-all：这里没有任何一种失败值得把音源列表带下水。
            return null;
        }
        finally
        {
            // HICON 是 PrivateExtractIcons 替我们建的，不销毁就是每次刷新漏一个 GDI 对象；
            // GDI 句柄默认上限 10000，一小时就能顶满，症状是整个界面开始画不出来。
            if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int PrivateExtractIconsW(string szFileName, int nIconIndex, int cxIcon, int cyIcon,
                                                   IntPtr[] phicon, int[] piconid, int nIcons, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}

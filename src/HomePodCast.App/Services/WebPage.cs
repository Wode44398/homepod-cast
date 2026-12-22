using System.IO;
using System.Reflection;

namespace HomePodCast.App.Services;

/// <summary>
/// 新界面的那一页（<c>src/HomePodCast.Web/dist/index.html</c>，单文件）从哪儿来。
///
/// 正常情况是编进 exe 的嵌入资源（csproj 里的 <c>web/index.html</c>）。开发时设环境变量
/// <c>HOMEPODCAST_WEB_DIR</c> 指向一个放着 index.html 的文件夹，就改从磁盘读，而且每次请求都重读 ——
/// 只改页面时不用重编 exe，重新加载就行。
/// </summary>
internal static class WebPage
{
    public const string ResourceName = "web/index.html";

    /// <summary>开发用的磁盘目录；没设、或者那里没有 index.html 时是 null。</summary>
    public static string? DevFile
    {
        get
        {
            string? dir = Environment.GetEnvironmentVariable("HOMEPODCAST_WEB_DIR");
            if (string.IsNullOrWhiteSpace(dir)) return null;
            try
            {
                string file = Path.Combine(Path.GetFullPath(dir), "index.html");
                return File.Exists(file) ? file : null;
            }
            catch { return null; }
        }
    }

    private static Assembly Asm => typeof(WebPage).Assembly;

    /// <summary>有没有页面可用。没有（页面没打包就编了 exe）时外壳退回经典界面。</summary>
    public static bool Exists => DevFile is not null || Asm.GetManifestResourceInfo(ResourceName) is not null;

    public static string Describe() => DevFile is { } f ? f : "embedded:" + ResourceName;

    /// <summary>打开页面内容。调用方（WebView2 的资源响应）负责读完。</summary>
    public static Stream? Open()
    {
        if (DevFile is { } file)
        {
            // 整个读进内存再给出去：响应是异步读的，别让文件句柄挂在外面挡住打包脚本覆盖它
            try { return new MemoryStream(File.ReadAllBytes(file), writable: false); }
            catch { return null; }
        }
        return Asm.GetManifestResourceStream(ResourceName);
    }
}

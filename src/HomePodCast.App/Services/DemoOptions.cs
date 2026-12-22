using System.Globalization;
using System.IO;

namespace HomePodCast.App.Services;

/// <summary>演示脚本里的一步：页面报 ready 之后第 <paramref name="AtMs"/> 毫秒做 <paramref name="Action"/>。</summary>
public sealed record DemoStep(int AtMs, string Action, string? Arg);

/// <summary>
/// <c>--ui-demo</c>：拿全套假服务把新界面跑起来看效果 —— 不连 HomePod、不碰音频设备、不读写真的
/// settings.json、不动注册表、不占单实例、不注册热键、不进托盘、不写会话日志。和正在推流的那一份互不相干。
///
/// 附加参数：
/// <list type="bullet">
/// <item><c>--theme dark|light</c>、<c>--lang zh-CN|en-US</c>：起始外观与语言（不给就跟随系统）。</item>
/// <item><c>--offscreen</c>：窗口放到所有屏幕之外，不抢焦点、不进任务栏和 Alt+Tab（自动化核对用，2 分钟后自己退出）。</item>
/// <item><c>--shot &lt;png&gt;</c> <c>--shot-delay &lt;ms&gt;</c>：页面就绪后到点截一张页面内容，然后退出。</item>
/// <item><c>--devtools-port &lt;n&gt;</c>：开 Chromium 的远程调试口（只听本机）。</item>
/// <item><c>--demo-log &lt;file&gt;</c>：把桥上来回的消息记到文件里。</item>
/// <item><c>--demo-do "&lt;ms&gt;:&lt;动作&gt;[=&lt;参数&gt;]"</c>（可重复）：页面就绪后按时间做事。动作：
///   <c>shot=&lt;png&gt;</c> 截页面，<c>winshot=&lt;png&gt;</c> 截整个窗口，<c>hide</c> / <c>show</c> / <c>min</c> / <c>restore</c>，
///   <c>settings</c> / <c>main</c>（等同托盘菜单里的「设置…」和返回），<c>theme=dark|light|system</c>，
///   <c>lang=zh-CN|en-US|system</c>，<c>size=宽x高</c>，<c>js=&lt;脚本&gt;</c> / <c>jsfile=&lt;文件&gt;</c>（在页面里执行，结果记日志），<c>quit</c>。</item>
/// </list>
/// </summary>
public sealed class DemoOptions
{
    public bool Offscreen { get; private set; }
    public bool Classic { get; private set; }
    public int DevToolsPort { get; private set; }
    public string? Theme { get; private set; }
    public string? Lang { get; private set; }
    public string? LogPath { get; private set; }
    public List<DemoStep> Steps { get; } = [];

    /// <summary>演示用的临时目录：设置文件、WebView2 的用户数据、导出的诊断都落在这里。</summary>
    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "HomePodCast-demo");

    public static bool Requested(string[] args)
        => Array.Exists(args, a => string.Equals(a, "--ui-demo", StringComparison.OrdinalIgnoreCase));

    public static DemoOptions Parse(string[] args)
    {
        var o = new DemoOptions();
        string? shot = null;
        int shotDelay = 2500;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            string? next = i + 1 < args.Length ? args[i + 1] : null;
            switch (a)
            {
                case "--offscreen": o.Offscreen = true; break;
                case "--classic-ui": o.Classic = true; break;
                case "--theme" when next is not null: o.Theme = next.ToLowerInvariant(); i++; break;
                case "--lang" when next is not null: o.Lang = next; i++; break;
                case "--demo-log" when next is not null: o.LogPath = next; i++; break;
                case "--shot" when next is not null: shot = next; i++; break;
                case "--shot-delay" when next is not null:
                    if (int.TryParse(next, NumberStyles.Integer, CultureInfo.InvariantCulture, out int d)) shotDelay = Math.Max(0, d);
                    i++;
                    break;
                case "--devtools-port" when next is not null:
                    if (int.TryParse(next, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p is > 1023 and < 65536)
                        o.DevToolsPort = p;
                    i++;
                    break;
                case "--demo-do" when next is not null:
                    if (ParseStep(next) is { } step) o.Steps.Add(step);
                    i++;
                    break;
            }
        }

        if (shot is not null)
        {
            o.Steps.Add(new DemoStep(shotDelay, "shot", shot));
            o.Steps.Add(new DemoStep(shotDelay + 400, "quit", null));
        }
        o.Steps.Sort((x, y) => x.AtMs.CompareTo(y.AtMs));
        return o;
    }

    /// <summary>"1500:shot=E:\a.png" → (1500, "shot", "E:\a.png")。只切第一个冒号和第一个等号，路径里的冒号不受影响。</summary>
    private static DemoStep? ParseStep(string text)
    {
        int colon = text.IndexOf(':');
        if (colon <= 0) return null;
        if (!int.TryParse(text.AsSpan(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out int at)) return null;
        string rest = text[(colon + 1)..];
        int eq = rest.IndexOf('=');
        string action = (eq < 0 ? rest : rest[..eq]).Trim().ToLowerInvariant();
        string? arg = eq < 0 ? null : rest[(eq + 1)..];
        return action.Length == 0 ? null : new DemoStep(Math.Max(0, at), action, arg);
    }
}

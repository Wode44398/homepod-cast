using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace HomePodCast.Core.Tests;

/// <summary>
/// 源码里每一句会给人看的中文都得配英文：含中文的字符串字面量只能出现在 <c>Msg.T(中文, 英文)</c> 里。
/// 放行的只有开发者命令行工具（自检、冒烟、延迟测试）和机型名映射表（英文名由 EnglishName 换出来，另有测试）。
/// </summary>
public class EnglishMessagesTests
{
    private static readonly string[] Exempt = ["SelfCheck", "SmokeTest.cs", "LatencyTest.cs", "AirplayModel.cs", "DesignTimeDeviceDiscovery.cs", "Loc.cs"];

    private static bool HasCjk(string s) => Regex.IsMatch(s, @"[\u3000-\u303f\u4e00-\u9fff\uff00-\uffef]");

    /// <summary>从 <paramref name="i"/>（引号或 $ @ 前缀）起的字符串字面量在哪里结束；插值里嵌套的引号算在外层里。</summary>
    private static int EndOfString(string s, int i)
    {
        bool dollar = false, verbatim = false;
        for (; s[i] is '$' or '@'; i++) { dollar |= s[i] == '$'; verbatim |= s[i] == '@'; }
        if (string.CompareOrdinal(s, i, "\"\"\"", 0, 3) == 0) return s.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal) + 3;
        for (i++; ; i++)
        {
            if (dollar && s[i] == '{')
            {
                if (s[i + 1] == '{') { i++; continue; }
                for (int depth = 1; depth > 0;)
                {
                    i++;
                    if (s[i] == '"' || (s[i] is '$' or '@' && s[i + 1] is '"' or '$' or '@')) i = EndOfString(s, i) - 1;
                    else if (s[i] == '\'') i = s.IndexOf('\'', i + 2);
                    else if (s[i] == '{') depth++;
                    else if (s[i] == '}') depth--;
                }
                continue;
            }
            if (s[i] == '\\' && !verbatim) { i++; continue; }
            if (s[i] != '"') continue;
            if (verbatim && i + 1 < s.Length && s[i + 1] == '"') { i++; continue; }
            return i + 1;
        }
    }

    private static List<(int Start, int End)> Literals(string s)
    {
        var found = new List<(int, int)>();
        for (int i = 0; i < s.Length;)
        {
            if (string.CompareOrdinal(s, i, "//", 0, 2) == 0) { int e = s.IndexOf('\n', i); i = e < 0 ? s.Length : e; }
            else if (string.CompareOrdinal(s, i, "/*", 0, 2) == 0) i = s.IndexOf("*/", i, StringComparison.Ordinal) + 2;
            else if (s[i] == '\'') i = s.IndexOf('\'', i + (s[i + 1] == '\\' ? 3 : 2)) + 1;
            else if (s[i] == '"' || (s[i] is '$' or '@' && s[i + 1] is '"' or '$' or '@')) { int e = EndOfString(s, i); found.Add((i, e)); i = e; }
            else i++;
        }
        return found;
    }

    private static List<string> Missing(string source, string file)
    {
        var bad = new List<string>();
        List<(int Start, int End)> all = Literals(source);
        for (int k = 0; k < all.Count; k++)
        {
            string text = source[all[k].Start..all[k].End];
            if (!HasCjk(text)) continue;
            bool first = source[..all[k].Start].EndsWith("Msg.T(", StringComparison.Ordinal);
            bool paired = first && k + 1 < all.Count && source[all[k].End..all[k + 1].Start].Trim() == ","
                          && !HasCjk(source[all[k + 1].Start..all[k + 1].End]);
            if (!paired) bad.Add($"{file}:{source[..all[k].Start].Count(c => c == '\n') + 1} {text}");
        }
        return bad;
    }

    private static string Src([CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src"));

    [Fact]
    public void 每一句中文都配了英文()
    {
        string[] files = [.. Directory.EnumerateFiles(Src(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !Regex.IsMatch(f, @"[\\/](bin|obj)[\\/]") && !f.EndsWith(".g.cs", StringComparison.Ordinal))
            .Where(f => !Exempt.Any(e => Path.GetFileName(f).StartsWith(e, StringComparison.Ordinal)))];
        Assert.True(files.Length > 60, $"只扫到 {files.Length} 个文件");
        Assert.Empty(files.SelectMany(f => Missing(File.ReadAllText(f), Path.GetFileName(f))));
    }

    /// <summary>AirplayStreamController.Explain 拿这两个词认设备的错误，译文里出现会认错。</summary>
    [Fact]
    public void 英文里没有会被当成设备错误的词()
    {
        var hits = Directory.EnumerateFiles(Src(), "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"Msg\.T\(.*").Select(m => m.Value))
            .Where(t => Regex.IsMatch(t, "authentication|busy", RegexOptions.IgnoreCase));
        Assert.Empty(hits);
    }

    [Fact]
    public void 英文资源里没有中文()
    {
        string xaml = File.ReadAllText(Path.Combine(Src(), "HomePodCast.App", "Localization", "Strings.en-US.xaml"));
        xaml = Regex.Replace(xaml, "<!--.*?-->", "", RegexOptions.Singleline);
        Assert.DoesNotContain(xaml.Split('\n'), l => HasCjk(l) && !l.Contains("S.Settings.LangChinese"));   // 语言选项里「中文」就写中文
    }

    [Fact]
    public void 漏配的抓得出来()
    {
        Assert.Single(Missing("log(\"失败\");", "x"));
        Assert.Single(Missing("log($\"{(a ? \"好\" : \"b\")}\");", "x"));
        Assert.NotEmpty(Missing("log(Msg.T(\"失败\", \"失败\"));", "x"));   // 英文那句也是中文
        Assert.Empty(Missing("// 失败\nlog(Msg.T(\"失败\", \"failed\"));", "x"));
    }
}

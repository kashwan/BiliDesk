using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播放器窗口"换片重置覆盖度"的契约测试。
///
/// ## 它守的是什么
/// <see cref="BiliDesk.Views.PlayerWindow"/> 是 38 个分部拼出来的, 状态字段散在各文件里。
/// 换片时**必须**把上一条视频的残留清掉(否则"换个视频还带着上一条的点赞态/播放地址"),
/// 而哪些字段该清、哪些该留只有两张手写清单说了算:
///   · <c>PerMediaStateFields</c> —— 每片必清;
///   · <c>PersistentFields</c>     —— 跨片保持。
/// 漏登记的字段不会被任何编译错误或行为测试抓到, 只会以"换个视频状态串了"的形式出现。
///
/// ## 为什么在 CI 里做, 而不是只靠运行时的自检
/// <c>PlayerWindow.VerifyResetCoverage()</c> 是 <c>[Conditional("DEBUG")]</c> ——
/// Release 构建、CI、用户机器上都不会执行。它只在开发机开 Debug 跑播放器时往
/// errors.txt 写一行。结果就是 2026-12 之前攒了 15 个字段没人发现, 护栏等于失效。
/// 这里用**源码文本**复核同一件事, 让每次 CI 编译就红。
///
/// ## 为什么不用反射读 typeof(PlayerWindow)
/// 测试工程刻意不碰 WPF 类型(见 BiliDesk.Tests.csproj 里的注释);
/// 读源码既满足这条约定, 也不受线程模型/程序集加载的影响。
/// 本项目已经有读仓库文件做契约的先例(SettingsSearchTests / VersionConsistencyTests)。
///
/// ★ 它与运行时自检必须保持**同一套审计范围**: 只要"实例、非静态、非 const"的
///   值类型/字符串/枚举字段。静态字段与定时器字段不在此列。
/// </summary>
public class PlayerWindowResetCoverageTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln, 无法定位仓库根");
    }

    private static string PlayerDir => Path.Combine(RepoRoot, "Views", "Windows", "Player");

    private static string ResetFile => Path.Combine(PlayerDir, "PlayerWindow.Reset.cs");

    /// <summary>
    /// 与运行时自检一致的基础值类型。枚举类型名在 <see cref="ProjectEnumNames"/> 里动态补上。
    /// </summary>
    private static readonly HashSet<string> PrimitiveTypeNames = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong",
        "float", "double", "decimal", "char", "string", "DateTime",
    };

    /// <summary>全仓枚举名(换片状态里确实有枚举字段, 例如排序/来源)。</summary>
    private static HashSet<string> ProjectEnumNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(RepoRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                continue;
            foreach (Match m in Regex.Matches(StripComments(File.ReadAllText(file)), @"\benum\s+(\w+)"))
                names.Add(m.Groups[1].Value);
        }
        return names;
    }

    /// <summary>
    /// 去掉注释: 注释里贴的示例代码(本仓库注释里大量出现"写成 private bool _x 就会…")
    /// 不能被当成真字段, 否则测试会自己把自己钉死。
    ///
    /// ★ 不能用 <c>//[^\n]*</c> 那种正则一把梭: 它会把字符串里的 `//`(URL、路径)也当成注释起点,
    ///   把该行的 `;` 一起吃掉 —— 于是带 URL 初始值的字段**根本匹配不到**, 测试静默少审一个字段。
    ///   这里按字符扫描, 认识普通字符串 / 逐字字符串(@"…") / 字符字面量。
    /// </summary>
    private static string StripComments(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i = Math.Min(text.Length, i + 2);
                sb.Append(' ');
                continue;
            }
            if (c == '@' && i + 1 < text.Length && text[i + 1] == '"')
            {
                var start = i;
                i += 2;
                while (i < text.Length)
                {
                    if (text[i] != '"') { i++; continue; }
                    if (i + 1 < text.Length && text[i + 1] == '"') { i += 2; continue; }
                    i++;
                    break;
                }
                sb.Append(text, start, i - start);
                continue;
            }
            if (c is '"' or '\'')
            {
                var quote = c;
                var start = i;
                i++;
                while (i < text.Length)
                {
                    if (text[i] == '\\') { i += 2; continue; }
                    if (text[i] == quote) { i++; break; }
                    i++;
                }
                sb.Append(text, start, Math.Min(i, text.Length) - start);
                continue;
            }

            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    /// <summary>
    /// 扫出播放器分部里"实例、非静态、非 const"的值类型字段。
    /// ★ 正则**不匹配** static / const 声明(类型位置会被它们占掉, 名字取不到), 与
    ///   <c>BindingFlags.Instance</c> 的效果一致。
    /// ★ 必须覆盖真实会出现的写法: `string?`(可空)、`volatile`、一行多个声明符。
    ///   旧正则只认 `private T _x;` —— 这几类字段会被**静默跳过**, 守卫也就形同虚设
    ///   (仓库里现存的 `_lastPlayUrl` / `_closing` 就是这种写法)。
    /// </summary>
    private static List<(string Name, string File)> DeclaredStateFields()
    {
        var types = new HashSet<string>(PrimitiveTypeNames, StringComparer.Ordinal);
        types.UnionWith(ProjectEnumNames());

        var found = new List<(string, string)>();
        foreach (var file in Directory.GetFiles(PlayerDir, "PlayerWindow*.cs"))
        {
            var text = StripComments(File.ReadAllText(file));
            foreach (Match m in Regex.Matches(
                         text,
                         @"^[ \t]*private\s+(?:(?:readonly|volatile)\s+)*([A-Za-z_][\w\.]*)\s*(\?|\[\])?\s+([^;\r\n]+);",
                         RegexOptions.Multiline))
            {
                if (!types.Contains(m.Groups[1].Value)) continue;
                if (m.Groups[2].Value == "[]") continue;   // 数组不是"换片状态标量"

                // 一行可能声明多个字段(private int _a, _b;), 逐个拆出来
                foreach (Match decl in Regex.Matches(m.Groups[3].Value, @"(?:^|,)\s*(_\w+)\s*(?:=[^,;]*)?"))
                    found.Add((decl.Groups[1].Value, Path.GetFileName(file)));
            }
        }
        return found;
    }

    private static string ResetSource() => StripComments(File.ReadAllText(ResetFile));

    /// <summary>按清单的起始/结束标记切出名单正文。</summary>
    private static string ListBody(string startMarker, string endMarker)
    {
        var text = ResetSource();
        var i = text.IndexOf(startMarker, StringComparison.Ordinal);
        var j = text.IndexOf(endMarker, StringComparison.Ordinal);
        Assert.True(i >= 0 && j > i, $"没能定位清单 {startMarker}");
        return text[i..j];
    }

    private static string PerMediaList() =>
        ListBody("private static readonly string[] PerMediaStateFields",
                 "private static readonly string[] PersistentFields");

    private static string PersistentList() =>
        ListBody("private static readonly string[] PersistentFields",
                 "private static readonly HashSet<string> XamlGeneratedFieldNames");

    private static HashSet<string> NamesIn(string body) =>
        Regex.Matches(body, @"nameof\((_\w+)\)")
             .Select(m => m.Groups[1].Value)
             .ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void 每个私有实例状态字段都登记在两张清单之一()
    {
        var registered = NamesIn(ResetSource());
        var missing = DeclaredStateFields()
            .Select(f => f.Name)
            .Distinct(StringComparer.Ordinal)
            .Where(n => !registered.Contains(n))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        Assert.True(missing.Count == 0,
            "以下 PlayerWindow 字段既没登记为 PerMediaStateFields(每片需清), 也没登记为 " +
            "PersistentFields(跨片保持)。漏登记 = 换片时它的值会不会残留全靠运气, " +
            "而运行时自检只在 DEBUG 下跑、CI 抓不到:\n  " + string.Join(", ", missing));
    }

    [Fact]
    public void 同一字段不能同时属于两张清单()
    {
        var perMedia = NamesIn(PerMediaList());
        var persistent = NamesIn(PersistentList());
        var both = perMedia.Intersect(persistent, StringComparer.Ordinal)
                            .OrderBy(n => n, StringComparer.Ordinal).ToList();

        Assert.True(both.Count == 0,
            "以下字段同时登记为「每片清」与「跨片保持」, 互相矛盾:\n  " + string.Join(", ", both));
    }

    [Fact]
    public void 两张清单内部都不允许重复登记()
    {
        foreach (var (label, body) in new[]
                 {
                     ("PerMediaStateFields", PerMediaList()),
                     ("PersistentFields", PersistentList()),
                 })
        {
            var names = Regex.Matches(body, @"nameof\((_\w+)\)")
                             .Select(m => m.Groups[1].Value).ToList();
            var dup = names.GroupBy(n => n, StringComparer.Ordinal)
                           .Where(g => g.Count() > 1)
                           .Select(g => g.Key)
                           .OrderBy(n => n, StringComparer.Ordinal)
                           .ToList();
            Assert.True(dup.Count == 0, $"{label} 里重复登记: {string.Join(", ", dup)}");
        }
    }
}

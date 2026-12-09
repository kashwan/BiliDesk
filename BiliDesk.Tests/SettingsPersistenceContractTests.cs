using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 设置持久化的三方契约: <see cref="AppSettings"/> 的字段清单 =
/// <c>SettingsStore.Snapshot()</c> 写出去的键 = <c>ApplySanitized</c> 读回来的赋值。
///
/// ## 它守的是什么
/// 新增一个设置项要动四处(`AGENTS.md`「改设置的固定动作」), 其中
///   ① `SettingsStore.Player.cs` 的字段/属性、③ `SettingsViewModel` + XAML、④ 搜索索引
/// 都已有护栏(④ 由 <see cref="SettingsSearchTests"/> 钉住), 只有
/// **② 持久化读写**这一环是手维护的 79 个字段清单:
/// 漏写 `Snapshot()` = 改了存不下去; 漏写 `ApplySanitized` = 存下来读不回来。
/// 两种都是"重启后设置变回默认", 而不会有任何编译错误。
///
/// ## 为什么读源码而不是跑一遍
/// `SettingsStore` 的读写方法都是 private, 且构造/加载会碰 `AppPaths` 的静态状态;
/// 本仓库已有读源码做契约的先例(`SettingsSearchTests` / `PlayerWindowResetCoverageTests`
/// / `VersionConsistencyTests`)。这里只比对**字段名集合**, 不碰值, 也不会因重排格式而红。
/// </summary>
public class SettingsPersistenceContractTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln, 无法定位仓库根");
    }

    /// <summary>
    /// 这几个字段**故意**不在 `ApplySanitized` 里直接赋值, 所以显式放行:
    ///   · <c>AcrylicBackground</c> —— 老配置的旧开关, 只作为 <c>AcrylicMaterial</c> 的推导输入;
    ///   · <c>DisclaimerVersion</c> —— 存"确认过的声明版本", 读回时落到 <c>AcceptedDisclaimerVersion</c>;
    ///   · <c>DisclaimerAccepted</c> —— 读回时由版本比较推导, 不直接回灌;
    ///   · <c>LastSearchKind</c> —— 读回时经枚举校验后落到 `SearchKind`。
    /// 放行名单只允许**有明确推导路径**的项: 加一个没有推导的项等于把护栏拆掉。
    /// </summary>
    private static readonly HashSet<string> DerivedOnLoad = new(StringComparer.Ordinal)
    {
        "AcrylicBackground",
        "DisclaimerAccepted",
        "DisclaimerVersion",
        "LastSearchKind",
    };

    /// <summary>磁盘上那份 JSON 的字段清单(模型类的公开可读写属性)。</summary>
    private static HashSet<string> AppSettingsProperties() =>
        new(typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite)
            .Select(p => p.Name), StringComparer.Ordinal);

    /// <summary>
    /// 去掉注释: 契约只看**真实赋值**。`ApplySanitized` 的注释里就出现过
    /// `AcrylicBackground=true` 这种示例文本, 不剥注释会被当成"已经处理过了"。
    /// ★ 这两个方法体内没有含 `//` 的字符串字面量(只有路径/默认值), 所以朴素剥离安全;
    ///   将来若往里加 URL 之类, 记得改成按词法剥离。
    /// </summary>
    private static string StripComments(string source)
    {
        var t = Regex.Replace(source, @"/\*.*?\*/", "", RegexOptions.Singleline);
        return Regex.Replace(t, @"//[^\n]*", "");
    }

    /// <summary>取出某个方法体(按大括号配对)。调用方应传入已剥注释的源码。</summary>
    private static string ExtractMethodBody(string source, string signature)
    {
        var at = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(at >= 0, $"源码里找不到方法签名: {signature}");
        var open = source.IndexOf('{', at);
        Assert.True(open > 0, $"方法 {signature} 没有方法体");
        // 表达式体只支持 `=> new() { … }` 这种对象初始化器; 若哪天改成 `=> Build(…)`,
        // 首个 `{` 会落到后面的方法上。这里说清楚, 别让报错指向错误方向。
        var between = source.Substring(at, open - at);
        if (between.Contains("=>")) Assert.Contains("new(", between);

        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source.Substring(open, i - open + 1);
            }
        }
        throw new InvalidOperationException($"方法 {signature} 的大括号不配对");
    }

    /// <summary>把"Name = …"形式的赋值名收集起来(表达式体/初始化器/普通赋值都适用)。</summary>
    private static HashSet<string> AssignedNames(string body)
    {
        // 局部变量 `var x = …` 也会被 `Name =` 匹配到; 它们不是设置项, 先整体剔掉 ——
        // 否则将来某个局部变量与设置项同名就会假绿(ApplySanitized 里现就有 hasMainWindowPos 之类)。
        var stripped = Regex.Replace(body, @"\b(?:out\s+)?var\s+\w+\s*=(?![=>])", string.Empty);
        return new(Regex.Matches(stripped, @"\b(\w+)\s*=(?![=>])").Select(m => m.Groups[1].Value),
            StringComparer.Ordinal);
    }

    private static string PersistenceSource() =>
        StripComments(File.ReadAllText(Path.Combine(RepoRoot, "Services", "SettingsStore.Persistence.cs")));

    private static HashSet<string> SnapshotKeys() =>
        AssignedNames(ExtractMethodBody(PersistenceSource(), "private AppSettings Snapshot()"));

    private static string AppliedBody() =>
        ExtractMethodBody(PersistenceSource(), "private void ApplySanitized(AppSettings s)");

    [Fact]
    public void 写出去的键与AppSettings字段完全一致()
    {
        var props = AppSettingsProperties();
        var written = SnapshotKeys();
        written.IntersectWith(props);

        Assert.Equal(props.OrderBy(x => x, StringComparer.Ordinal),
            written.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void 每个字段都有读回来的赋值()
    {
        var props = AppSettingsProperties();
        var body = AppliedBody();
        var applied = AssignedNames(body);
        var missing = props.Where(p => !DerivedOnLoad.Contains(p) && !applied.Contains(p))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        Assert.True(missing.Count == 0,
            "这些设置项没有从磁盘读回来(ApplySanitized 漏了, 或漏登记到 DerivedOnLoad): " +
            string.Join(", ", missing));

        // ★ 放行名单本身也要有依据: 名单里的每一项都必须在 ApplySanitized 里以 s.<name> 出现过,
        //   否则等于凭注释空放行(以后往里塞一个根本没有推导路径的字段就没人拦)。
        foreach (var name in DerivedOnLoad.OrderBy(x => x, StringComparer.Ordinal))
        {
            Assert.True(Regex.IsMatch(body, @"\bs\." + Regex.Escape(name) + @"\b"),
                $"DerivedOnLoad 里的 {name} 在 ApplySanitized 里没被用到(s.{name}) —— 没有推导路径就不能放行");
        }
    }

    [Fact]
    public void Snapshot不会写出模型上不存在的键()
    {
        // 反向: 写出去一个 AppSettings 里没有的键 = 永远读不回来的死字段(拼错名字就是这样)。
        var props = AppSettingsProperties();
        var orphans = SnapshotKeys().Where(k => !props.Contains(k))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        Assert.True(orphans.Count == 0,
            "这些键写进了 settings.json, 但 AppSettings 上没有对应字段: " + string.Join(", ", orphans));
    }
}

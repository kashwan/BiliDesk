using System;
using System.Collections.Generic;

namespace BiliDesk.Models;

/// <summary>
/// 一条社区众筹的"空降"片段标注(B 站社区维护的空降助手数据)。
///
/// ★ 字段名对齐服务端返回(见 <c>Services/SponsorSegmentService</c> 的解析)。
/// </summary>
public sealed class SponsorSegment
{
    /// <summary>
    /// 该片段所属**分 P** 的 cid。
    /// ★ 必须和当前正在播的 cid 相同才允许使用 —— 多 P 视频的片段是按分 P 标注的,
    ///   拿错分 P 的片段会把用户跳到完全不相干的位置。
    /// ★ 服务端给的是**字符串**型("564881041"), 解析时自己转。
    /// </summary>
    public long Cid { get; set; }

    /// <summary>类别 id(服务端原值, 如 "sponsor"; 中文名见 <see cref="SponsorCategories"/>)</summary>
    public string Category { get; set; } = "";

    /// <summary>
    /// 动作类型: <c>skip</c>=跳过 / <c>mute</c>=静音 / <c>full</c>=整条视频都是该类内容。
    /// ★ 只有 skip 能当"区间"处理: full 的 segment 是 [0,0](整条视频都是该类内容),
    ///   当成区间跳会直接把用户送回开头; mute 也不该当成"跳过"。
    /// </summary>
    public string ActionType { get; set; } = "";

    public double StartSec { get; set; }
    public double EndSec { get; set; }

    /// <summary>标注 id。用于"这条已经处理过(跳过/撤回)"的去重</summary>
    public string Uuid { get; set; } = "";

    /// <summary>社区净投票。负数 = 被投下去的存疑标注, 不跳</summary>
    public int Votes { get; set; }

    public long StartMs => (long)Math.Round(StartSec * 1000);

    public long EndMs => (long)Math.Round(EndSec * 1000);

    /// <summary>给界面看的中文名</summary>
    public string Label => SponsorCategories.LabelOf(Category);
}

/// <summary>
/// 设置页「测试连接」的结果: 能不能连上 + 给用户看的一句话。
/// ★ 只承载展示, 不进设置/缓存 —— 上一次测通不代表下次还通。
/// </summary>
public sealed record SponsorServerCheckResult(bool Reachable, string Message);

/// <summary>
/// 空降助手的类别表。
///
/// id 是**服务端原值, 不能改**(改一个字母就查不到数据); 中文名只用于界面。
///
/// ★ 为什么只列这几个:
///   · <c>poi_highlight</c> 的 actionType 是 <c>poi</c>(高能时刻标记), 不是"跳过",
///     放进"跳过的类别"里等于给用户一个永远不会生效的勾选项 —— 不收;
///   · <c>interaction</c>(三连提醒)2026-09-27 用户拍板"用不到", 承诺不变;
///   · <c>aigc_voiceover</c> 等四个 AIGC 类别只支持 <c>full</c> 动作(整片标记"这是 AI 生成"),
///     没有可跳的区间(见服务端 doc/Category-Configuration.md), 跳不了所以也不收。
///   想加一个类别就是往 <see cref="All"/> 里加一行 + 在 <see cref="MarkColorHex"/> 里给个颜色。
/// </summary>
public static class SponsorCategories
{
    public const string Sponsor = "sponsor";
    public const string SelfPromo = "selfpromo";
    public const string Intro = "intro";
    public const string Outro = "outro";
    public const string Preview = "preview";
    public const string Filler = "filler";

    /// <summary>默认勾选的类别 —— 与"这个功能到底想解决什么"(恰饭广告)一致</summary>
    public const string Default = Sponsor;

    /// <summary>(id, 界面名) —— 数组顺序 = 设置页里的显示顺序</summary>
    public static readonly (string Id, string Label)[] All =
    {
        (Sponsor, "赞助广告"),
        (SelfPromo, "自我推广"),
        (Intro, "开场动画"),
        (Outro, "结尾动画"),
        (Preview, "预告 / 回顾"),
        (Filler, "离题闲聊"),
    };

    /// <summary>id → 中文名; 不认识的 id 原样返回(界面上也不会因此变成空白)</summary>
    public static string LabelOf(string? id)
    {
        foreach (var (i, label) in All)
            if (i == id) return label;
        return id ?? "";
    }

    /// <summary>这个 id 是不是本应用支持的类别</summary>
    public static bool IsKnown(string? id)
    {
        foreach (var (i, _) in All)
            if (i == id) return true;
        return false;
    }

    /// <summary>
    /// 进度条上该类别色块的颜色。
    ///
    /// 和类别表放在一起是有意的: 以后加类别时会被迫在这里选一个颜色,
    /// 不会出现"新类别在进度条上没颜色"的漏网。
    /// 选的都是在深色控制栏上够扎眼的颜色(进度条压在视频上, 底色永远是暗的)。
    /// </summary>
    public static string MarkColorHex(string? id) => id switch
    {
        Sponsor => "#FB7299",        // 恰饭: 直接用 B 站品牌粉, 最醒目
        SelfPromo => "#FFB74D",      // 自我推广: 橙
        Intro => "#4FC3F7",          // 开场: 蓝
        Outro => "#9575CD",          // 结尾: 紫
        Preview => "#4DB6AC",        // 预告回顾: 青
        Filler => "#9CCC65",         // 离题闲聊: 草绿
        _ => "#BDBDBD"               // 不认识的类别: 中性灰(照旧能看见, 不会消失)
    };

    /// <summary>
    /// 归一化一份"类别串": 只保留本应用认识的 id, 去重、去空白。
    ///
    /// ★ 全部不认识 / 空串 ⇒ 返回**空串**, 不退回默认值。这是有意的:
    ///   “一个类别都不勾”是一个合法的用户选择(等同不跳过), 不该被静默改回 sponsor ——
    ///   否则界面上一个勾都没打, 后台却还在按 sponsor 跳。
    /// ★ 那"老配置没这个字段"怎么办? 那是 <see cref="AppSettings.SponsorBlockCategories"/> 的
    ///   初始化值(默认 sponsor)该负责的事, 与"明确存了空串"是两回事。
    /// ★ 读设置时必须过一遍 —— 用户的配置里可能留着已下线的 poi_highlight / interaction,
    ///   也可能被手改坏; 不归一化的结果就是拿一堆服务端不存在的类别去匹配。
    /// </summary>
    public static string Normalize(string? csv)
    {
        var kept = new List<string>();
        if (!string.IsNullOrWhiteSpace(csv))
        {
            foreach (var raw in csv.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var id = raw.Trim();
                if (id.Length == 0 || kept.Contains(id)) continue;
                if (!IsKnown(id)) continue;
                kept.Add(id);
            }
        }
        return string.Join(",", kept);
    }

    /// <summary>把归一化后的串拆成集合(运行时判定用)</summary>
    public static HashSet<string> Split(string? csv)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(csv)) return set;
        foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var t = part.Trim();
            if (t.Length > 0) set.Add(t);
        }
        return set;
    }
}

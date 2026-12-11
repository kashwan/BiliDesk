using System;
using System.Collections.Generic;
using BiliDesk.Models;

namespace BiliDesk.Playback;

/// <summary>
/// 「当前这条视频该跳哪些片段、现在是不是该跳了」的判定规则。
///
/// ★ 为什么单独提成一个纯逻辑类(不读设置、不碰 UI、不发请求):
///   过滤与"该不该跳"是这个功能唯一容易出错的地方(跳错位置的用户感知是灾难性的),
///   而它们又完全由数据决定 —— 做成纯函数才能被单测反复钉住
///   (见 <c>BiliDesk.Tests/SponsorSkipPolicyTests</c>)。
///   与 <c>DecodeErrorPolicy</c> / <c>StallRecoveryPolicy</c> 同一套约定。
/// </summary>
public static class SponsorSkipPolicy
{
    /// <summary>
    /// 距离片段结束不到这么多时**不跳**。
    ///
    /// ★ 用户可能是在播放中途才打开开关、或者刚拖动进度条正好落在片段尾巴上:
    ///   这时跳到片段末尾只前进零点几秒, 观感是"画面莫名其妙抽了一下",
    ///   收益却是零。1200ms 是"跳过去至少能省一秒多的广告"的门槛。
    /// </summary>
    public const long MinRemainMs = 1200;

    /// <summary>
    /// 从服务端原始数据里挑出"这个分 P 现在该跳的那些片段"。
    ///
    /// 服务端返回的是**未按设置过滤**的原始数据(隐私哈希端点是"整个 4 位前缀下所有视频"
    /// 的集合, 明文端点也带全类别), 所以这里必须自己筛。四条规则:
    ///   1. **cid 必须相同** —— 多 P 视频的片段按分 P 标注, 用错分 P 会跳到不相干的位置;
    ///      cid 缺失(&lt;=0)的片段一律丢弃: 无法确认属于哪个分 P 就不该跳;
    ///   2. **只认 actionType == "skip"** —— full 是整片标记(segment 为 [0,0]), mute 是静音;
    ///   3. **votes &gt;= 0** —— 实测存在 votes = -1 的存疑标注, 跳了是帮倒忙;
    ///   4. **按用户勾选的类别过滤** + 丢弃 end &lt;= start 的畸形区间。
    /// 最后按起点排序, 方便心跳顺着找"当前落在哪一条里"。
    /// </summary>
    public static IReadOnlyList<SponsorSegment> Select(
        IReadOnlyList<SponsorSegment>? raw, long cid, bool enabled, string? categoriesCsv)
    {
        if (!enabled || raw == null || raw.Count == 0 || cid <= 0)
            return Array.Empty<SponsorSegment>();

        var wanted = SponsorCategories.Split(categoriesCsv);
        if (wanted.Count == 0) return Array.Empty<SponsorSegment>();

        var list = new List<SponsorSegment>();
        foreach (var s in raw)
        {
            if (s.Cid != cid) continue;
            if (!string.Equals(s.ActionType, "skip", StringComparison.OrdinalIgnoreCase)) continue;
            if (s.Votes < 0) continue;
            if (!wanted.Contains(s.Category)) continue;
            if (s.EndMs <= s.StartMs || s.StartMs < 0) continue;
            list.Add(s);
        }
        list.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        return list;
    }

    /// <summary>
    /// 当前位置是否落在某条"还没处理过"的片段里, 且值得跳。
    /// 返回 null = 这一拍什么也不用做(绝大多数心跳都走这里)。
    /// </summary>
    /// <param name="handled">已经跳过 / 被用户撤回的片段 key(见 <see cref="KeyOf"/>)</param>
    public static SponsorSegment? FindDue(
        IReadOnlyList<SponsorSegment>? segments, long timeMs, ICollection<string>? handled)
    {
        if (segments == null || segments.Count == 0) return null;

        foreach (var seg in segments)
        {
            if (seg.StartMs > timeMs) break;          // 已按起点排序: 后面的更靠后
            if (timeMs >= seg.EndMs) continue;        // 已经播过去了
            if (seg.EndMs - timeMs < MinRemainMs) return null;   // 只剩个头, 不值当
            var key = KeyOf(seg);
            if (handled != null && handled.Contains(key)) return null;  // 已经处理过(跳/撤回)
            return seg;
        }
        return null;
    }

    /// <summary>
    /// 一条片段的去重 key。
    /// ★ 优先用服务端的 UUID; 但标注数据是众筹的, 个别记录 UUID 为空,
    ///   直接拿空串做 key 会让"处理过一次"变成"所有无 id 片段都算处理过"——
    ///   退化成类别+时间区间这个天然唯一的三元组。
    /// </summary>
    public static string KeyOf(SponsorSegment seg) =>
        !string.IsNullOrEmpty(seg.Uuid)
            ? seg.Uuid
            : seg.Category + "|" + seg.StartMs + "|" + seg.EndMs;
}

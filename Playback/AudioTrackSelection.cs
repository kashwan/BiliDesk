using System;
using System.Collections.Generic;

namespace BiliDesk.Playback;

/// <summary>
/// 音频音轨的选择逻辑(纯函数, 便于单测)。避免"自动重选音轨"把声音彻底关掉。
///
/// ★ 为什么需要它: 播放中途音轨可能被丢回"未选中"(<c>aid</c> 读回 <c>no</c> 或空),
///   表现是画面/时间/音量都正常、就是没声音, 直到下一次拖动进度条才恢复。
///   自愈动作是"用真实轨道 id 重选一次", 但**不能**盲选:
///   · mpv 的 <c>aid</c> 是轨道 id(不是下标); 真实音轨 id 从 1 开始,
///     0 不是合法音轨 —— 写 0 会被拒, 音轨就永久停在未选中 = 彻底无声;
///   · 负值(禁用哨兵)永远不能当候选: 选它等于主动静音。
///
/// 本类只回答"该把哪条音轨 id 选回去", 不碰 mpv/WPF。
/// </summary>
public static class AudioTrackSelection
{
    /// <summary>「禁用音轨」的哨兵值(<c>aid=no</c>)。</summary>
    public const int DisableTrackId = -1;

    /// <summary>
    /// 从可用音轨 id 里挑一条可以真正 set 回去的真实音轨 id。
    /// 规则: 优先 <paramref name="preferredId"/>(之前正在播的那条, 必须在列表里);
    /// 否则取第一条真实的(>= 0)音轨; 没有任何真实音轨时返回 -1。
    /// </summary>
    /// <param name="availableIds">可用音轨 id 列表(可能含负值哨兵)</param>
    /// <param name="preferredId">希望恢复的音轨 id; -1 = 没有偏好</param>
    public static int Pick(IEnumerable<int>? availableIds, int preferredId = DisableTrackId)
    {
        if (availableIds == null) return DisableTrackId;

        var firstReal = DisableTrackId;
        var preferredAvailable = false;
        foreach (var id in availableIds)
        {
            if (id < 0) continue;
            if (firstReal < 0) firstReal = id;
            if (id == preferredId) preferredAvailable = true;
        }

        return preferredAvailable ? preferredId : firstReal;
    }

    /// <summary>
    /// 把 mpv 的 <c>aid</c> 属性字符串解析成轨道 id。
    /// <c>no</c> / 空 / 非法 = -1(未选中); 非负整数 = 轨道 id。
    /// </summary>
    public static int ParseAid(string? aid)
    {
        if (string.IsNullOrWhiteSpace(aid)) return DisableTrackId;
        var v = aid.Trim();
        if (string.Equals(v, "no", StringComparison.OrdinalIgnoreCase)) return DisableTrackId;
        return int.TryParse(v, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var id) && id >= 0
            ? id
            : DisableTrackId;
    }
}

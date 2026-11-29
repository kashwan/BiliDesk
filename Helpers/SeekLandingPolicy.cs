namespace BiliDesk.Helpers;

/// <summary>
/// mpv 长视频 seek 的"已到目标刻度、但画面还没恢复"判定。
///
/// 位置已经贴近目标时, 反复发送 absolute+exact seek 会重新触发解复用/Range 抓取,
/// 反而让画面更晚恢复。先给一段耐心窗口; 只有不可靠的远端双流在耐心耗尽后才允许重建一次。
/// </summary>
public static class SeekLandingPolicy
{
    /// <summary>位置贴近目标后最多等待 30 秒让 mpv 完成出帧。</summary>
    public const long PatienceMs = 30_000;

    public static bool IsPinnedNearTarget(long observedMs, long targetMs, long toleranceMs)
        => targetMs >= 0 && observedMs >= 0 && toleranceMs >= 0
            && Math.Abs(observedMs - targetMs) <= toleranceMs;

    public static bool ShouldWaitForLanding(bool pinnedNearTarget, long seekAgeMs, long patienceMs = PatienceMs)
        => pinnedNearTarget && seekAgeMs >= 0 && seekAgeMs < patienceMs;

    public static bool ShouldRebuildAfterPatience(
        bool pinnedNearTarget,
        long seekAgeMs,
        bool alreadyRebuilt,
        bool reliableSource,
        bool isLive,
        bool isLocal,
        bool hasSource,
        long patienceMs = PatienceMs)
        => pinnedNearTarget && seekAgeMs >= patienceMs
            && !alreadyRebuilt && !reliableSource && !isLive && !isLocal && hasSource;
}

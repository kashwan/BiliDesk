using System;

namespace BiliDesk.Playback;

/// <summary>mpv 日志判定的结论。</summary>
public enum StallVerdict
{
    /// <summary>不是自愈信号, 或已被现有机制覆盖。</summary>
    None,

    /// <summary>外挂音轨时间戳错乱已经伤到视频解码: 先原地重 seek, 别急着重建 input。</summary>
    AudioPtsResetDamaged,

    /// <summary>视频流确实坏了(解码连续报错 / 音画失步): 重建 input。</summary>
    StreamBroken,
}

/// <summary>
/// 播放自愈的日志信号判定(2026-12, mpv 实机日志)。
///
/// ★ 为什么需要:
///   CDN 断流/重连后音频那条连接往往还活着, 于是音频继续走、画面冻住。
///   此时 mpv 的 <c>time-pos</c> 跟着音频时钟走, 播放器那套“位置冻结”卡顿检测完全看不到,
///   只能靠 mpv / ffmpeg 自己打出来的 warn 兜底。
///
/// ★ 三类信号(都来自 2026-12-06 的实机日志, 不是推测):
///   ① **外挂音轨时间戳重置**: <c>Reset playback due to audio timestamp reset.</c>
///      mpv 的 audio.c 在 |Δpts| ≥ 5s 时直接 <c>reset_playback_state()</c> —— 它把
///      **视频解码器也一起重置了**却没有重新定位解复用器, 于是 HEVC 从 GOP 中间开始解码,
///      紧跟着刷几十条 ②。实机两次(02:05:37、15:04:12)都发生在连续大跨度 seek 之后,
///      Δpts 分别是 70.19→95.25s / 5.01→260.69s —— 陈旧音轨包跨过了 seek 点。
///   ② **解码失败**(窗口内连续 3 条才判): ffmpeg 报
///      <c>Could not find ref with POC 108</c> / <c>Error constructing the frame RPS.</c> /
///      <c>Skipping invalid undecodable NALU: 1</c>
///      —— 三条循环、同一毫秒内各 40 次。旧代码的匹配名单里**一条都没有**,
///      所以这条自愈路径从未触发过。
///   ③ **音画失步警告**(立刻判): 画面跟不上音频时 mpv 自己会打
///      <c>Audio/Video desynchronisation detected!</c>(源码阈值 |avsync| &gt; 0.5s,
///      每条 input 只打一次)。实机日志 02:32:39 正是这一条 —— 比我们任何轮询都准。
///
/// ★ ① 的处理是**看证据再动手**, 不是一看到重置就重 seek:
///   重置本身可能是无害的(片源自带时间戳跳变, mpv 自己就恢复了), 这时候白跳一下
///   反而是一次可见的卡顿。所以重置只打开 <see cref="ResetGraceMs"/> 宽限窗;
///   窗内出现 ②③ 才判定“重置已经伤到视频”, 返回 <see cref="StallVerdict.AudioPtsResetDamaged"/>
///   让上层原地重 seek(mpv 的 seek 会同时 seek 主 demuxer 和外挂音轨, 陈旧包随之丢掉)。
///   实机两条重置后面都紧跟解码报错, 所以这条路对真实故障是**零延迟**的。
///   只认这一条, **不认** <c>Invalid audio PTS</c>: 后者 |Δpts| &gt; 0.1s 就打,
///   是正常的重新锚定, 每次 seek 都可能出现, 拿它触发会过度反应。
///
/// ★ 重 seek 有预算(<see cref="MaxReseekPerWindow"/>): 压不住就升级成重建,
///   不允许“重置 → 重 seek → 又重置”的无限循环。
///
/// ★ 文案是“错了就静默失效”的东西, 必须能被单测钉住。
/// </summary>
public sealed class DecodeErrorPolicy
{
    /// <summary>判定为“解码失败”的日志片段(mpv/ffmpeg 原样输出)。</summary>
    private static readonly string[] DecodeMarkers =
    {
        // 通用/旧版
        "Error while decoding",
        "Invalid NAL",
        "Error splitting",
        // 2026-12-06 实机日志实测(HEVC + 外挂音轨时间戳重置后的连坐)
        "Could not find ref with POC",
        "Error constructing the frame RPS",
        "Skipping invalid undecodable NALU",
    };

    /// <summary>mpv 自己判定的音画失步警告(每条 input 只出现一次, 出现即说明画面已经跟不上)。</summary>
    private const string DesyncMarker = "Audio/Video desynchronisation detected";

    /// <summary>mpv 判定音频时间戳跳变(≥5s)并重置播放状态。见类注释 ①。</summary>
    private const string AudioPtsResetMarker = "Reset playback due to audio timestamp reset";

    /// <summary>这条日志是不是解码失败。</summary>
    public static bool IsDecodeError(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var marker in DecodeMarkers)
            if (text.Contains(marker, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>这条日志是不是 mpv 自己的音画失步警告。</summary>
    public static bool IsDesyncWarning(string text)
        => !string.IsNullOrEmpty(text) && text.Contains(DesyncMarker, StringComparison.Ordinal);

    /// <summary>这条日志是不是 mpv 判定的音频时间戳重置。</summary>
    public static bool IsAudioPtsReset(string text)
        => !string.IsNullOrEmpty(text) && text.Contains(AudioPtsResetMarker, StringComparison.Ordinal);

    /// <summary>这条日志是不是“该自愈”的信号(任意一类)。</summary>
    public static bool IsStallSignal(string text)
        => IsDecodeError(text) || IsDesyncWarning(text) || IsAudioPtsReset(text);

    /// <summary>统计窗口: 解码报错是“连续爆发”, 窗口外重新计数。</summary>
    public const long WindowMs = 10_000;

    /// <summary>窗口内累计几条解码错误才判定流已损坏。</summary>
    public const int ErrorsToTrigger = 3;

    /// <summary>两次自愈之间的最小间隔 —— 重建后流仍坏时不要每 10 秒拆一次播放器。</summary>
    public const long CooldownMs = 30_000;

    /// <summary>
    /// 音频时间戳重置之后的宽限窗。窗内的解码报错算“重置的连坐”(走重 seek),
    /// 窗外的才按正常计数升级成重建。1.5s 足够覆盖 mpv 重置解码器 + 重 seek 落地
    /// (实机重建落地是 397ms), 也足够短到不会把后续真正的坏流吞掉。
    /// </summary>
    public const long ResetGraceMs = 1_500;

    /// <summary>重 seek 的时间窗与次数上限: 压不住就升级成重建, 不能无限重 seek。</summary>
    public const long ReseekWindowMs = 30_000;

    /// <summary>同一窗口内最多重 seek 几次; 再触发就是压不住, 直接重建 input。</summary>
    public const int MaxReseekPerWindow = 2;

    private long _windowAt = -1;
    private int _errors;
    private long _lastTriggerAt = -1;

    // —— 外挂音轨时间戳重置 ——
    private long _lastResetAt = -1;
    private long _reseekIssuedAt = -1;
    private long _reseekWindowAt = -1;
    private int _reseekCount;

    /// <summary>
    /// 送一条日志。返回该做什么(见 <see cref="StallVerdict"/>)。
    /// </summary>
    /// <param name="text">mpv 原生日志正文</param>
    /// <param name="nowMs">当前时刻(Environment.TickCount64)</param>
    public StallVerdict Tick(string text, long nowMs)
    {
        if (string.IsNullOrEmpty(text)) return StallVerdict.None;

        if (IsAudioPtsReset(text))
        {
            // ★ 故意不写 _lastTriggerAt: 重置本身不是“流坏了”, 不能把随后真正的
            //   重建挡在 30s 冷却外面(重 seek 压不住时必须还能升级)。
            _lastResetAt = nowMs;
            _windowAt = -1;
            _errors = 0;
            // 先只开宽限窗, 等“已经伤到视频”的证据(见下面的解码报错分支)。
            return StallVerdict.None;
        }

        if (!IsDecodeError(text) && !IsDesyncWarning(text)) return StallVerdict.None;

        // 重置刚发生: 这批报错是 reset_playback_state 的连坐。第一次见到就重 seek,
        // 之后同一批继续刷不再重复动手(否则一次爆发能发出几十条 seek)。
        if (_lastResetAt >= 0 && nowMs - _lastResetAt < ResetGraceMs)
        {
            if (_reseekIssuedAt >= _lastResetAt) return StallVerdict.None;

            if (_reseekWindowAt < 0 || nowMs - _reseekWindowAt > ReseekWindowMs)
            {
                _reseekWindowAt = nowMs;
                _reseekCount = 0;
            }

            // 同一窗口内已经重 seek 过 N 次还是再来 = 不是“一次性陈旧包”, 别再跳了。
            // ★ 必须记下“本批已升级”: 否则同一批剩余几十条解码报错会反复进这个分支,
            //   每条都返回 StreamBroken(1.9.8 实机 F3: 20 秒内触发 120 次重建自愈)。
            if (_reseekCount >= MaxReseekPerWindow)
            {
                _reseekIssuedAt = nowMs;   // 本批已处理过, 同批剩余报错见上面的短路
                if (_lastTriggerAt >= 0 && nowMs - _lastTriggerAt < CooldownMs)
                    return StallVerdict.None;
                _lastTriggerAt = nowMs;
                return StallVerdict.StreamBroken;
            }

            _reseekCount++;
            _reseekIssuedAt = nowMs;
            return StallVerdict.AudioPtsResetDamaged;
        }

        if (_lastTriggerAt >= 0 && nowMs - _lastTriggerAt < CooldownMs) return StallVerdict.None;

        // 音画失步警告是 mpv 已经判定过的结论, 不必等凑满三条。
        if (IsDesyncWarning(text))
        {
            _lastTriggerAt = nowMs;
            _errors = 0;
            return StallVerdict.StreamBroken;
        }

        if (_windowAt < 0 || nowMs - _windowAt > WindowMs)
        {
            _windowAt = nowMs;
            _errors = 0;
        }

        _errors++;
        if (_errors < ErrorsToTrigger) return StallVerdict.None;

        _lastTriggerAt = nowMs;
        _errors = 0;
        return StallVerdict.StreamBroken;
    }

    /// <summary>换片/重播时归零。</summary>
    public void Reset()
    {
        _windowAt = -1;
        _errors = 0;
        _lastTriggerAt = -1;
        _lastResetAt = -1;
        _reseekIssuedAt = -1;
        _reseekWindowAt = -1;
        _reseekCount = 0;
    }
}

using System;

namespace BiliDesk.Playback;

/// <summary>
/// “视频流已经坏了, 该重建 input”的日志信号判定(2026-12, mpv 实机日志)。
///
/// ★ 为什么需要:
///   CDN 断流/重连后音频那条连接往往还活着, 于是音频继续走、画面冻住。
///   此时 mpv 的 <c>time-pos</c> 跟着音频时钟走, 播放器那套“位置冻结”卡顿检测完全看不到,
///   只能靠 mpv / ffmpeg 自己打出来的 warn 兜底。
///
/// ★ 两类信号(都来自 2026-12-06 的实机日志, 不是推测):
///   ① **解码失败**(连续 3 条才判): HEVC 流被搞坏时 ffmpeg 报
///      <c>Could not find ref with POC 108</c> / <c>Error constructing the frame RPS.</c> /
///      <c>Skipping invalid undecodable NALU: 1</c>
///      —— 三条循环、同一毫秒内各 40 次。旧代码的匹配名单里**一条都没有**,
///      所以这条自愈路径从未触发过。
///   ② **音画失步警告**(立刻判): 画面跟不上音频时 mpv 自己会打
///      <c>Audio/Video desynchronisation detected!</c>(源码阈值 |avsync| &gt; 0.5s,
///      每条 input 只打一次)。实机日志 02:32:39 正是这一条 —— 比我们任何轮询都准。
///
/// ★ 文案是“错了就静默失效”的东西, 必须能被单测钉住。
/// </summary>
public static class DecodeErrorPolicy
{
    /// <summary>判定为“解码失败”的日志片段(mpv/ffmpeg 原样输出)。</summary>
    private static readonly string[] DecodeMarkers =
    {
        // 通用/旧版
        "Error while decoding",
        "Invalid NAL",
        "Error splitting",
        // 2026-12-06 实机日志实测(HEVC + CDN 断流)
        "Could not find ref with POC",
        "Error constructing the frame RPS",
        "Skipping invalid undecodable NALU",
    };

    /// <summary>mpv 自己判定的音画失步警告(每条 input 只出现一次, 出现即说明画面已经跟不上)。</summary>
    private const string DesyncMarker = "Audio/Video desynchronisation detected";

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

    /// <summary>这条日志是不是“该重建 input”的信号(任意一类)。</summary>
    public static bool IsStallSignal(string text)
        => IsDecodeError(text) || IsDesyncWarning(text);

    /// <summary>统计窗口: 解码报错是“连续爆发”, 窗口外重新计数。</summary>
    public const long WindowMs = 10_000;

    /// <summary>窗口内累计几条解码错误才判定流已损坏。</summary>
    public const int ErrorsToTrigger = 3;

    /// <summary>两次自愈之间的最小间隔 —— 重建后流仍坏时不要每 10 秒拆一次播放器。</summary>
    public const long CooldownMs = 30_000;

    private long _windowAt = -1;
    private int _errors;
    private long _lastTriggerAt = -1;

    /// <summary>
    /// 送一条日志。返回 true 表示“判定视频流损坏, 该自愈了”。
    /// </summary>
    /// <param name="text">mpv 原生日志正文</param>
    /// <param name="nowMs">当前时刻(Environment.TickCount64)</param>
    public bool Tick(string text, long nowMs)
    {
        if (!IsStallSignal(text)) return false;
        if (_lastTriggerAt >= 0 && nowMs - _lastTriggerAt < CooldownMs) return false;

        // 音画失步警告是 mpv 已经判定过的结论, 不必等凑满三条。
        if (IsDesyncWarning(text))
        {
            _lastTriggerAt = nowMs;
            _errors = 0;
            return true;
        }

        if (_windowAt < 0 || nowMs - _windowAt > WindowMs)
        {
            _windowAt = nowMs;
            _errors = 0;
        }

        _errors++;
        if (_errors < ErrorsToTrigger) return false;

        _lastTriggerAt = nowMs;
        _errors = 0;
        return true;
    }

    /// <summary>换片/重播时归零。</summary>
    public void Reset()
    {
        _windowAt = -1;
        _errors = 0;
        _lastTriggerAt = -1;
    }
}

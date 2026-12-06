using System;
using System.Collections.Generic;

namespace BiliDesk.Mpv;

/// <summary>
/// mpv 原生日志的刷屏折叠(2026-12, 实机日志)。
///
/// ★ 为什么需要:
///   HEVC 视频流被 CDN 断流搞坏时, ffmpeg 会在**同一毫秒**里连报上百条, 而且不是同一条重复,
///   而是三条在循环:
///     `Could not find ref with POC 108`
///     `Error constructing the frame RPS.`
///     `Skipping invalid undecodable NALU: 1`
///   实机一份日志里这三条各出现 40 次, 把真正有用的上下文(哪条流、哪个时间点)全稀释掉了。
///   只折叠“连续相同”的写法在这里**完全无效** —— 它们从来不相邻。
///
/// ★ 规则(按消息 + 时间窗计数, 不全局去重):
///   · 同一条消息在 <see cref="WindowMs"/> 内第 1 次出现 → 原样输出;
///   · 之后每 <see cref="ReportEvery"/> 次补一条带累计次数的汇总 —— “它还在刷”仍然可见;
///   · 超过时间窗重新计数(隔了很久的同一句错误是新的问题, 不能吞掉)。
///
/// ★ 为什么是纯类: 折叠规则错了会**藏掉**本该看到的错误, 这是排查时最难受的一类问题,
///   所以必须能被单测钉住(见 BiliDesk.Tests/MpvStallAndLogTests)。
/// </summary>
public sealed class MpvLogDeduper
{
    /// <summary>连续重复时, 每隔多少条补一条带计数的汇总。</summary>
    public const int ReportEvery = 20;

    /// <summary>计数窗口(毫秒)。超过就重新计数。</summary>
    public const long WindowMs = 5_000;

    /// <summary>同时跟踪的不同消息上限 —— 防止畸形流把字典撑大。</summary>
    public const int MaxTracked = 64;

    private sealed class Entry
    {
        public long WindowStart;
        public int Count;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// ★ 必须加锁: <see cref="Push"/> 在 mpv 事件线程上, <see cref="Reset"/> 在 UI 线程(换片)上。
    ///   Dictionary 并发读写会直接抛/弄坏内部结构。临界区只有一次字典查找, 开销可忽。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 送进一条日志, 返回**应该真正写出去的行**(null = 这条被折叠掉了)。
    /// </summary>
    /// <param name="message">已拼好前缀的完整消息</param>
    /// <param name="nowMs">当前时刻(Environment.TickCount64)</param>
    public string? Push(string message, long nowMs)
    {
        message ??= "";
        lock (_gate)
        {
            if (!_entries.TryGetValue(message, out var entry) || nowMs - entry.WindowStart > WindowMs)
            {
                if (_entries.Count >= MaxTracked && !_entries.ContainsKey(message)) Prune(nowMs);
                _entries[message] = new Entry { WindowStart = nowMs, Count = 1 };
                return message;
            }

            entry.Count++;
            return entry.Count % ReportEvery == 0
                ? $"[mpv] 同一消息在 {WindowMs / 1000}s 内重复 {entry.Count} 次: {Trim(message)}\n"
                : null;
        }
    }

    /// <summary>清空计数(换片/关窗)。</summary>
    public void Reset()
    {
        lock (_gate) _entries.Clear();
    }

    private void Prune(long nowMs)
    {
        var expired = new List<string>();
        foreach (var kv in _entries)
            if (nowMs - kv.Value.WindowStart > WindowMs) expired.Add(kv.Key);
        foreach (var key in expired) _entries.Remove(key);

        // 全是新的(极端情况): 丢掉一半最老的, 保证还能继续工作。
        if (_entries.Count < MaxTracked) return;
        expired.Clear();
        foreach (var kv in _entries) expired.Add(kv.Key);
        for (var i = 0; i < expired.Count / 2; i++) _entries.Remove(expired[i]);
    }

    /// <summary>汇总行里不要把整条 URL/长文本再贴一遍。</summary>
    private static string Trim(string message) =>
        message.Length <= 120 ? message : message.Substring(0, 120) + "…";
}

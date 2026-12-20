using System;

namespace BiliDesk.Playback;

/// <summary>
/// 软件解码时给 FFmpeg 的帧级解码线程封顶（对应 mpv <c>--vd-lavc-threads</c>）。
///
/// 为什么必须封顶：mpv/FFmpeg 默认按 CPU 核数自动开帧级 worker（16 逻辑核实测开 10 个），
/// 软解高码率 HEVC/4K 时多线程竞争反而拉高延迟与卡顿；旧版 LibVLC 时代 16 核开满还会把
/// 固定容量的 picture_pool 占满导致「画面不再推进且退不掉」。mpv 侧同样没必要让软解开满，
/// 2~4 条线程是 1080P 能稳吃、又不至于抖动的区间。
///
/// 抽成纯静态类：只算两个整数，与 WPF/原生库无关，可直接单测。
/// </summary>
public static class SoftwareDecodePolicy
{
    /// <summary>帧级解码线程下限(再少的机器也得留两条, 否则软解跟不上)。</summary>
    public const int MinThreads = 2;

    /// <summary>帧级解码线程上限。</summary>
    public const int MaxThreads = 4;

    /// <summary>
    /// 给定逻辑核数，算出该给 FFmpeg 几条帧级解码线程。
    /// 取 `核数 / 4` 并夹在 [MinThreads, MaxThreads]: 16 核 → 4, 8 核 → 2, 4 核及以下 → 2。
    /// </summary>
    public static int ThreadCount(int processorCount)
    {
        if (processorCount <= 0) return MinThreads;
        var quarter = processorCount / 4;
        if (quarter < MinThreads) return MinThreads;
        if (quarter > MaxThreads) return MaxThreads;
        return quarter;
    }
}

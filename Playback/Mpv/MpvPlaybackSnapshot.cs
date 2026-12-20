using System;

namespace BiliDesk.Mpv;

/// <summary>
/// libmpv 观察属性的**只读快照**(唯一状态真源)。
///
/// 为什么需要它:
///   · <c>mpv_get_property</c> 要拿 mpv 核心锁 —— 加载/seek/缓冲期间会阻塞调用线程。
///     本项目的进度心跳、播放键刷新、卡顿判定全在 **UI 线程**上, 逐次现读就是把界面
///     卡在核心锁上(实测表现: 起播/拖进度条时界面一顿)。
///   · 属性已经在 <see cref="MpvPlayer"/> 的初始化阶段全部 <c>mpv_observe_property</c>,
///     mpv 会主动推送变更。把它们缓存下来, 上层读到的永远是**纯内存副本**。
///
/// 因此: UI 线程只允许读本快照(经 <see cref="Playback.MpvEngine"/> 的派生属性),
///   只有诊断/低频路径才允许现读原生属性(见 MpvPlayer.GetString 的注释)。
///
/// 字段含义与 mpv 属性一一对应, 缺失(属性当前不可用)= 记录类型的默认值。
/// </summary>
public sealed record MpvPlaybackSnapshot
{
    public double TimePos { get; init; } = double.NaN;
    public double Duration { get; init; } = double.NaN;
    public bool Paused { get; init; }
    public bool PausedForCache { get; init; }
    public bool EofReached { get; init; }
    public bool CoreIdle { get; init; } = true;
    public double Speed { get; init; } = 1;
    public double Volume { get; init; } = 100;
    public bool Mute { get; init; }
    public int CacheBufferingState { get; init; } = -1;
    public long TrackCount { get; init; } = -1;
    /// <summary>真实音轨 id 列表(不含禁用哨兵); 由事件线程在 track-list 变化时读取。</summary>
    public int[] AudioTrackIds { get; init; } = Array.Empty<int>();
    /// <summary>当前选中的音轨 id 字符串("no" = 未选/被禁用, null = 未知)。</summary>
    public string? AudioTrackId { get; init; }
    public string? CurrentAo { get; init; }
    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    public string? HwdecCurrent { get; init; }

    /// <summary>当前这条 input 是否已 FILE_LOADED(文件读完, 不代表画面已出)。</summary>
    public bool FileLoaded { get; init; }
    /// <summary>是否已收到当前 input 的 END_FILE。</summary>
    public bool FileEnded { get; init; }
    /// <summary>仅 FileEnded 时有意义: mpv_end_file_reason(-1 = 尚未结束)。</summary>
    public int EndReason { get; init; } = -1;

    /// <summary>
    /// 「真的在出帧/出声」的判据(与 mpv 内部 playback_active 同源):
    /// 文件已加载、未结束、未暂停、核心不空闲、未到 EOF。
    /// mpv 的 <c>core-idle</c> 在暂停/缓冲等待/seek 重配/空闲时都为 true。
    /// </summary>
    public bool IsPlaying => FileLoaded && !FileEnded && !Paused && !CoreIdle && !EofReached;
}

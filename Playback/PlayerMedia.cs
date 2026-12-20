using System;

namespace BiliDesk.Playback;

/// <summary>播放器状态(与 LibVLC 的 VLCState 语义对齐, 但不依赖它)。</summary>
public enum PlayerState
{
    Idle = 0,
    Opening = 1,
    Buffering = 2,
    Playing = 3,
    Paused = 4,
    Ended = 5,
    Error = 6,
}

/// <summary>
/// 一次播放请求的缓冲方案(2026-12 起从“毫秒”升级为 mpv 真正认识的三个旋钮)。
/// ★ 仍放在 Playback 而不是 Mpv: 上层只需要知道“要多少前向缓冲、允许占多少内存、保留多少回退”;
///   VLC/mpv 的选项名由各自的引擎层翻译。
/// </summary>
public sealed record PlaybackBufferPlan(
    double ForwardCacheSeconds,
    int DemuxerMaxBytesMb,
    int DemuxerMaxBackBytesMb)
{
    /// <summary>设置页/日志用的毫秒投影(仅展示，不参与引擎决策)。</summary>
    public int NetworkCachingMs => (int)Math.Round(ForwardCacheSeconds * 1000.0);

    public static PlaybackBufferPlan Default { get; } = new(1.0, 64, 64);
}

/// <summary>媒体源形态。</summary>
public enum PlayerMediaKind
{
    /// <summary>单流(合流的单个 MP4/FLV, 或只有视频轨的流)。</summary>
    VodSingle,

    /// <summary>点播 DASH: 视频流 + 独立音轨。</summary>
    VodDash,

    /// <summary>直播流(FLV/HLS; EOF 不等于播完)。</summary>
    Live,

    /// <summary>本地文件(短视频合流缓存、离线缓存、分轨本地文件)。</summary>
    LocalFile,
}

/// <summary>
/// 一次播放请求(引擎无关)。
///
/// 这是上层(PlayerWindow)唯一需要知道的东西: 放什么、带什么头、是不是直播。
/// VLC 的 `input-slave` / `:demux=avformat` / `:start-time` 这类实现细节不允许出现在这里。
/// ★ 续播位置**不在**这里: 播放器要先知道真实流长才能夹取/校验续播目标, 而那时文件还没加载。
///   统一走 `PlayerWindow` 的 `_resumeAfterSwitchMs`(起播确认后精确 seek), 见架构文档 §4。
///
/// ★ <see cref="Kind"/> 是显式形态: 不再用 "有没有音轨" / "是不是 http" 推断语义。
///   进入引擎前必须 <see cref="Validate"/> —— 媒体源是信任边界, 不一致的形态(如 DASH 没音轨)
///   要在边界就报错, 而不是让 mpv 静默放成无声。
/// </summary>
public sealed record PlayerMedia
{
    public required PlayerMediaKind Kind { get; init; }

    public required string Url { get; init; }

    /// <summary>DASH 的音轨地址(与 Url 同时起播); 单流/直播/合流本地文件传 null。</summary>
    public string? AudioUrl { get; init; }

    public string Referer { get; init; } = "https://www.bilibili.com/";

    public string UserAgent { get; init; } = "";

    /// <summary>直播形态(EOF 不意味着播完, 由上层走重连)。</summary>
    public bool IsLive => Kind == PlayerMediaKind.Live;

    /// <summary>是否带独立音轨(DASH 双流 / 分轨本地文件)。</summary>
    public bool HasSeparateAudio => !string.IsNullOrWhiteSpace(AudioUrl);

    /// <summary>
    /// 缓冲方案(前向缓存秒数 / 前向最大字节 / 回退最大字节)。
    /// ★ 由 BufferPolicy 按媒体类型和用户设置算好; 引擎只负责翻译成自己的选项。
    /// </summary>
    public PlaybackBufferPlan Buffer { get; init; } = PlaybackBufferPlan.Default;

    /// <summary>
    /// 在信任边界校验媒体源。失败抛 <see cref="ArgumentException"/>(不静默降级)。
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Url))
            throw new ArgumentException("媒体地址不能为空。", nameof(Url));
        if (Kind == PlayerMediaKind.VodDash && !HasSeparateAudio)
            throw new ArgumentException("VodDash 需要独立的音轨地址; 没有音轨请用 VodSingle。", nameof(AudioUrl));
        if (Kind == PlayerMediaKind.Live && HasSeparateAudio)
            throw new ArgumentException("直播是单流, 不接受独立音轨地址。", nameof(AudioUrl));
    }
}

/// <summary>引擎构造参数(渲染宿主、无头模式、诊断日志)。</summary>
public sealed record PlayerEngineOptions
{
    /// <summary>视频要嵌进去的宿主窗口句柄(0 = 引擎自己开窗/无头)。</summary>
    public long WindowHandle { get; init; }

    /// <summary>无视频/无音频输出(离线压测、探针)。</summary>
    public bool Headless { get; init; }

    /// <summary>硬件解码模式(mpv --hwdec), 空 = 引擎默认 auto。</summary>
    public string Hwdec { get; init; } = "auto";

    /// <summary>暂停时保持音频流(mpv --audio-stream-silence)。</summary>
    public bool AudioStreamSilence { get; init; }

    /// <summary>平滑播放(video-sync=display-resample + interpolation)。</summary>
    public bool SmoothMotion { get; init; }

    /// <summary>引擎自己的详细诊断日志(对应 mpv 的 msg-level=all=v)。</summary>
    public bool VerboseLog { get; init; }

    /// <summary>引擎自己的诊断日志(转给 PlayerLog.Write 落盘)。</summary>
    public Action<string>? Log { get; init; }
}

public sealed class PlayerTimeChangedEventArgs : EventArgs
{
    public PlayerTimeChangedEventArgs(long timeMs) => TimeMs = timeMs;
    public long TimeMs { get; }
}

public sealed class PlayerLengthChangedEventArgs : EventArgs
{
    public PlayerLengthChangedEventArgs(long lengthMs) => LengthMs = lengthMs;
    public long LengthMs { get; }
}

public sealed class PlayerErrorEventArgs : EventArgs
{
    public PlayerErrorEventArgs(string message) => Message = message;
    public string Message { get; }
}

/// <summary>mpv 的缓存缓冲状态(paused-for-cache + cache-buffering-state)。</summary>
public sealed class PlayerBufferingEventArgs : EventArgs
{
    public PlayerBufferingEventArgs(bool active, int percent)
    {
        Active = active;
        Percent = percent;
    }

    public bool Active { get; }
    public int Percent { get; }
}

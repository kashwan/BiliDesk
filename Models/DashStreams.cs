namespace BiliDesk.Models;

/// <summary>
/// 一路 DASH 音视频流(短视频"本地合流"用)。
///
/// 为什么需要它: 短视频想同时拿到"1080P + 拖进度条不卡 + 结尾不丢", 实测只有
/// "单一输入"(单个本地文件)能做到 —— 见 Helpers/DashRemuxer 的实测对照表。
/// 于是短视频的策略是: 先用 DASH 立即开播(零等待), 同时在后台把这两路下到本地、
/// 合成一个 mp4, 好了再切过去; 下次直接播本地文件。
/// </summary>
public class DashStreams
{
    public string VideoUrl { get; set; } = "";
    public string AudioUrl { get; set; } = "";

    /// <summary>接口给的时长(毫秒), 用于两个判断: 大小估算(决定值不值得下)与 MPD/容器时长</summary>
    public long DurationMs { get; set; }

    public long VideoBandwidth { get; set; }
    public string VideoCodecs { get; set; } = "";
    public int VideoWidth { get; set; }
    public int VideoHeight { get; set; }

    public long AudioBandwidth { get; set; }
    public string AudioCodecs { get; set; } = "";

    /// <summary>按码率估算的文件总大小(字节)。用来决定"这么大的片子不值得为它占本地缓存"</summary>
    public long EstimatedBytes =>
        DurationMs <= 0 ? 0 : (long)((VideoBandwidth + AudioBandwidth) / 8.0 * (DurationMs / 1000.0));
}

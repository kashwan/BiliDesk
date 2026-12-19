using System;

namespace BiliDesk.Models;

/// <summary>
/// 离线缓存里的一条本地视频文件。
/// 它对应下载目录里的一个真实文件, 不是从接口拿到的数据。
/// </summary>
public class CacheEntry
{
    public string FilePath { get; set; } = "";
    public string Name { get; set; } = "";
    public string SizeText { get; set; } = "";
    public string TimeText { get; set; } = "";

    /// <summary>原始字节数(算总占用用, 不显示)</summary>
    public long Bytes { get; set; }

    /// <summary>
    /// 封面地址(2026-12-04 新增)。来自 <see cref="Services.DownloadedVideoStore"/> ——
    /// 下载完成那一刻记下的接口封面。空串 = 旧文件没记录过, 界面显示占位图。
    /// </summary>
    public string Cover { get; set; } = "";

    /// <summary>清晰度标签(如 "1080P HEVC"), 空串时界面不显示那一枚小标签。</summary>
    public string QualityText { get; set; } = "";

    /// <summary>时长角标(如 "12:34"), 0 时为空串。</summary>
    public string DurationText { get; set; } = "";

    /// <summary>标题(记录里的原始标题; 缺记录时等于 <see cref="Name"/>)</summary>
    public string Title { get; set; } = "";

    /// <summary>音质标签(如 "192K"), 空串时界面不显示。</summary>
    public string AudioText { get; set; } = "";

    /// <summary>是否带随包弹幕/字幕(界面显示一枚"含弹幕/字幕"小标签)。</summary>
    public bool HasExtras { get; set; }

    /// <summary>对应的下载任务 id(空 = 旧文件, 没有队列记录)。</summary>
    public string TaskId { get; set; } = "";

    /// <summary>这条任务是否处于"已暂停/失败", 卡片上给「继续」入口。</summary>
    public bool CanResume { get; set; }
}

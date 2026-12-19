using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>设置页 ViewModel: 下载附属文件与保存格式(迁移自上游统一 SettingsViewModel 的下载段)。</summary>
public partial class SettingsViewModel
{
    // ----------------- 下载附属文件与格式(2026-12-13) -----------------

    /// <summary>下载时随包保存弹幕(默认开)。与下载窗的勾选读写同一个配置。</summary>
    public bool DownloadSaveDanmaku
    {
        get => Svc.Settings.DownloadSaveDanmaku;
        set
        {
            if (value == Svc.Settings.DownloadSaveDanmaku) return;
            Svc.Settings.DownloadSaveDanmaku = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>下载时随包保存字幕(默认开)。</summary>
    public bool DownloadSaveSubtitles
    {
        get => Svc.Settings.DownloadSaveSubtitles;
        set
        {
            if (value == Svc.Settings.DownloadSaveSubtitles) return;
            Svc.Settings.DownloadSaveSubtitles = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>下载保存格式的显示项(顺序即下拉框顺序)。</summary>
    public string[] DownloadOutputOptions { get; } = { "合并 MP4", "音视频分轨" };

    /// <summary>
    /// 当前保存格式(字符串投影, 理由同 QualitySelected)。
    /// 与下载窗的「保存格式」读写同一个配置。
    /// </summary>
    public string DownloadOutputLabel
    {
        get => Svc.Settings.DownloadOutput == DownloadOutput.Separate ? "音视频分轨" : "合并 MP4";
        set
        {
            var output = value == "音视频分轨" ? DownloadOutput.Separate : DownloadOutput.MuxedMp4;
            if (output == Svc.Settings.DownloadOutput) return;
            Svc.Settings.DownloadOutput = output;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }
}

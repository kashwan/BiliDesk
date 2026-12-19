using System;
using System.IO;

namespace BiliDesk.Helpers;

/// <summary>
/// 分轨下载的视频/音轨路径换算。
/// 分轨任务的视频名是 <c>标题.video.m4s</c>，音轨是同 stem 的 <c>标题.audio.m4s</c>；
/// 老版本把音轨记成 <c>标题.audio.m4s</c>，这里统一按"视频文件名"反推，避免重新登记后找不到音轨。
/// </summary>
public static class VideoTrackPaths
{
    private const string VideoSuffix = ".video.m4s";

    public static string? SplitAudioPath(string videoPath) =>
        videoPath.EndsWith(VideoSuffix, StringComparison.OrdinalIgnoreCase)
            ? videoPath[..^VideoSuffix.Length] + ".audio.m4s"
            : null;

    public static string? FindSiblingAudio(string videoPath)
    {
        var split = SplitAudioPath(videoPath);
        if (File.Exists(split)) return split;

        var stem = videoPath[..(videoPath.Length - Path.GetExtension(videoPath).Length)];
        var audio = stem + ".audio.m4s";
        if (File.Exists(audio) && !File.Exists(stem + VideoSuffix)) return audio;
        var m4a = stem + ".m4a";
        return File.Exists(m4a) ? m4a : null;
    }
}

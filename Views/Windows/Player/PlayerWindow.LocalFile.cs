using System;
using BiliDesk.Playback;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Views;



/// <summary>
/// ★ 2026-12-06 由 <c>PlayerWindow.Loading.cs</c> 拆出（纯移动、零逻辑改动）。本文件：本地文件播放与章节。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    /// <summary>
    /// 播放本地文件(离线缓存页用)。
    /// 与在线播放的区别: 不查视频信息/播放地址、不加载弹幕、不上报历史、不查点赞收藏状态 ——
    /// 本地文件没有这些上下文。所以这里直接构造一个 FromPath 的 Media 丢给播放器。
    /// </summary>
    public void PlayLocalFile(string path)
    {
        if (_closing || string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try { _engine.Stop(); } catch { }
        _currentBvid = "";
        _isLocalPlayback = true;
        _isLive = false;
        SetBangumiPlaylist(null);  // 本地文件没有选集/连播
        // 本地文件同样不属于「播放全部」会话: 作废会话并收起播放顺序面板(2026-12-06)。
        ResetAutoPlaySession();
        EndPlayOrderSessionUi();
        ResetForNewMedia();
        // 本地文件没有 bvid, 自然也没有相关视频
        ClearRelatedPanel();
        LoadLocalFile(path);
        // 上/下一个视频(2026-11-25): 本地文件同样算"一条"(标题与 LoadLocalFile 保持一致)。
        NoteHistoryOpened(PlayerHistoryEntry.ForLocal(path, Path.GetFileNameWithoutExtension(path)));
    }

    /// <summary>
    /// 离线缓存页的「播放」入口: 与 <see cref="PlayLocalFile"/> 相同, 但会带上下载记录里的
    /// 弹幕/字幕/分轨音轨(2026-12-13)。没有记录时等价于普通本地文件播放。
    /// </summary>
    public void PlayDownloadedFile(string path)
    {
        var entry = Svc.DownloadedVideos.TryGet(path);
        if (entry == null)
        {
            PlayLocalFile(path);
            return;
        }

        if (_closing || string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try { _engine.Stop(); } catch { }
        _currentBvid = "";
        _isLocalPlayback = true;
        _isLive = false;
        SetBangumiPlaylist(null);
        ResetAutoPlaySession();
        EndPlayOrderSessionUi();
        ResetForNewMedia();
        ClearRelatedPanel();
        LoadLocalFile(path, entry);
        NoteHistoryOpened(PlayerHistoryEntry.ForLocal(path, Path.GetFileNameWithoutExtension(path)));
    }

    /// <summary>
    /// 把"本片源要请求的清晰度"快照成设置里的「默认画质」。
    ///
    /// ★ 为什么单独一个方法: 有**三**条起播路径需要它, 各写一遍必然漏一条 ——
    ///   构造函数(带 bvid 直接开)、ResetForNewMedia(复用窗口换片)、以及将来新增的入口。
    ///   实际漏过一次的原形就摆在眼前: 只放 ResetForNewMedia 时, "带 bvid 开新窗口"这条
    ///   路径拿到的是字段初值而不是用户设置。
    ///
    /// ★ 为什么不沿用上一个视频手动切到的档位: 那个选项叫**默认**画质 —— 手动切清晰度只对
    ///   当前这一条有效, 下一条仍然从用户选定的默认档起播(B 站客户端同款语义)。
    ///
    /// ★ 为什么走 <see cref="QualityPreference.RequestQn"/> 而不是直接赋值:
    ///   设置页把「自动(最高可用)」存成哨兵值 0, 而发给接口的必须是"最高可用档"(120/4K,
    ///   见 QualityPreference.HighestQn —— 封顶在能正常渲染的档, 不含杜比视界/HDR/8K)。
    ///   同时 RequestQn 内部会 Normalize —— 配置被手改坏 / 存着已下线的档位时,
    ///   不会把一个谁也不认识的 qn 发进取流请求。
    /// </summary>
    private void ApplyPreferredQuality()
    {
        _currentQn = QualityPreference.RequestQn(Svc.Settings.PreferredQualityQn);
        // ★ 顺手把控件栏那个清晰度按钮的文案摆成"**本次要请求的**档位"(2026-10-04)。
        //
        // 为什么必须在这里写一次: XAML 里 `QualityText` 的初值是写死的 "1080P"。
        // 用户把默认画质设成 720P / 4K 之后, 从"点开视频"到"取流成功调用 FillQualityMenu"
        // 之间——以及**取流直接失败**那条路(ShowFail 后 return, 根本不会调 FillQualityMenu)
        // ——按钮上都会挂着一个 "1080P", 而那既不是用户选的档、也不是正在播的档。
        // 之前写死 qn=80 时它与请求一致所以看不出来, 有了这个设置项就变成实打实的错报。
        // 本地文件/直播那两条路随后会各自用 "本地"/"直播" 覆盖掉它, 不受这里影响。
        if (QualityText != null)
            QualityText.Text = QualityPreference.ShortLabelOf(Svc.Settings.PreferredQualityQn);
    }


    /// <summary>
    /// 打开本地缓存文件并起播。
    ///
    /// 全程同步 —— 以前它是 <c>async Task</c> 却没有任何 await, 靠一句
    /// <c>await Task.CompletedTask;</c> 收尾。那种写法有两个坏处: ① 让"这里其实不异步"这件事
    /// 看不出来; ② 异常会进 Task 里, 而调用方是 <c>_ = LoadLocalAsync(...)</c>(丢弃返回值),
    /// 等于无人观察。方法内已有 try/catch 兜底, 所以这里直接做成同步方法最诚实。
    /// </summary>
    private void LoadLocalFile(string path, DownloadedVideoEntry? entry = null)
    {
        ShowLoading("正在打开本地文件…");
        FailOverlay.Visibility = Visibility.Collapsed;
        try
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var title = string.IsNullOrWhiteSpace(entry?.Title) ? name : entry!.Title;
            TitleText.Text = title;
            Title = title + " - BiliDesk";
            VideoTitleText.Text = title;
            ViewCountText.Text = "--";
            DanmakuCountText.Text = "--";
            PubDateText.Text = "--";
            UpNameText.Text = "本地文件";
            UpDescText.Text = "离线缓存";
            DescText.Segments = null;
            DescText.Text = "这是离线缓存里的本地文件, 没有在线视频的简介与评论。";
            ClearVideoTags();
            _descHasContent = false;
            _descExpanded = false;
            UpdateDescFold();
            UpAvatarBox.Background = (Brush)FindResource("AccentSoftFillBrush");
            UpAvatarFallback.Visibility = Visibility.Visible;
            UpdateButtonState();

            // 本地文件没有清晰度可选, 清空菜单避免显示上一条视频的清晰度
            _qualities.Clear();
            FillQualityMenu(0);
            if (QualityText != null) QualityText.Text = "本地";

            // ★ 分轨任务: 视频与音频是两个文件, 走引擎的 AudioUrl 一起起播(与在线 DASH 双流同一条路)
            var audioPath = !string.IsNullOrEmpty(entry?.AudioPath) && File.Exists(entry!.AudioPath)
                ? entry.AudioPath
                : VideoTrackPaths.FindSiblingAudio(path);
            _isReliableSeekSource = string.IsNullOrEmpty(audioPath);

            // 2026-11-22(mpv): 本地文件直接作为 Url 交给引擎, 不需要 Media/Uri 包装
            _lastPlayUrl = path;
            // 本地缓存可能由下载器写入了 chpl 章节: 直接读文件, 不请求接口。
            // 老缓存没有章节时返回 false, _chapters 保持空, 行为与以前一致。
            // ★ 读盘放后台线程: moov 上限 64MB, 在 UI 线程同步读会卡住界面并推迟起播。
            //   读完再回 UI 线程落地, 用 _localChapterGen 作废"用户已经换片"的结果。
            var chapterGen = ++_localChapterGen;
            _ = LoadLocalChaptersAsync(path, chapterGen);
            PlayMedia(BuildMedia(path, audioPath));

            // 随包弹幕/字幕: 下载时保存的 sidecar, 直接读文件, 不请求接口。
            LoadLocalSidecars(entry, path);
        }
        catch (Exception ex)
        {
            if (!_closing) ShowFail("打开本地文件失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 读下载时保存的弹幕 XML 与字幕 SRT。没有 sidecar 时保持"本地文件没有弹幕/字幕"的旧行为。
    /// ★ 解析失败只记诊断日志 —— 附属文件坏了不该让离线播放失败。
    /// </summary>
    private void LoadLocalSidecars(DownloadedVideoEntry? entry, string videoPath)
    {
        if (_closing) return;

        var danmakuPath = !string.IsNullOrEmpty(entry?.DanmakuPath) && File.Exists(entry!.DanmakuPath)
            ? entry.DanmakuPath
            : videoPath.Substring(0, videoPath.Length - Path.GetExtension(videoPath).Length) +
              DownloadSidecars.DanmakuSuffix;

        if (File.Exists(danmakuPath))
        {
            var gen = _mediaEpoch;
            _ = Task.Run(() =>
            {
                try { return DanmakuXml.Parse(File.ReadAllText(danmakuPath)); }
                catch { return new List<RawDanmaku>(); }
            }).ContinueWith(task =>
            {
                if (_closing || gen != _mediaEpoch || !_isLocalPlayback) return;
                var list = task.Result;
                if (list.Count == 0) return;
                _danmakuRaw.Clear();
                _danmakuRaw.AddRange(list.OrderBy(d => d.Time));
                _danmaku.Clear();
                _danmaku.AddRange(ApplyDanmakuFilter(_danmakuRaw));
                _indexInLib = 0;
                ResetLanes();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        var stem = Path.GetFileNameWithoutExtension(videoPath);
        var subtitles = entry?.SubtitlePaths
            .Where(file => DownloadSidecars.IsSubtitleFor(stem, file) && File.Exists(file))
            .ToList() ?? new List<string>();
        if (subtitles.Count == 0)
        {
            // 旧记录没存路径: 按同名规则扫一遍, 有就用
            try
            {
                var directory = Path.GetDirectoryName(videoPath) ?? "";
                if (Directory.Exists(directory))
                    subtitles = Directory.EnumerateFiles(directory, stem + ".*" + DownloadSidecars.SubtitleSuffix)
                        .Where(file => DownloadSidecars.IsSubtitleFor(stem, file))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .ToList();
            }
            catch
            {
                subtitles = new List<string>();
            }
        }

        foreach (var file in subtitles)
        {
            try
            {
                if (!File.Exists(file)) continue;
                var cues = SubtitleParser.ParseSrt(File.ReadAllText(file));
                if (cues.Count == 0) continue;
                var lan = Path.GetFileNameWithoutExtension(file);
                var dot = lan.LastIndexOf('.');
                if (dot >= 0) lan = lan.Substring(dot + 1);

                _subtitleTracks.Add(new SubtitleTrack
                {
                    Id = lan,
                    Lan = lan,
                    LanDoc = lan,
                    Url = file
                });
                if (_subtitleCues.Count == 0)
                {
                    _subtitleCues.Clear();
                    _subtitleCues.AddRange(cues);
                    _subtitleLan = lan;
                    _subtitleOn = Svc.Settings.SubtitleEnabled;
                    if (_subtitleOn)
                    {
                        _subtitleLastText = "\0";
                        StartSubtitleTimer();
                        RefreshSubtitleNow();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[Player] 读取本地字幕失败: " + ex.Message + "\n");
            }
        }
        UpdateSubtitleButton();
        UpdateSubtitleHint();
    }

    /// <summary>
    /// 后台读本地文件的 chpl 章节, 读完回 UI 线程落地。
    ///
    /// ★ 为什么不在 <see cref="LoadLocalFile"/> 里同步读: 那是 UI 线程, moov 上限 64MB,
    ///   同步读既卡界面又推迟起播(本地文件是"打开就能看"的场景)。
    /// ★ 为什么用代次而不是"文件还在不在": 用户在这几十毫秒里可能已经换了片或关了窗口 ——
    ///   老章节盖到新片上就是串台(与字幕/在线章节同款防串闸)。
    /// </summary>
    private async Task LoadLocalChaptersAsync(string path, int gen)
    {
        try
        {
            // Task.Run 里读盘; await 之后回到 UI 线程(捕获了 UI 同步上下文)。
            var read = await Task.Run(() =>
            {
                var ok = Mp4ChapterReader.TryRead(path, out var list, out _);
                return (ok, list);
            });
            if (!read.ok || read.list.Count == 0) return;

            if (_closing || gen != _localChapterGen || !_isLocalPlayback) return;
            ApplyChapters(read.list);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[Player] 读取本地章节失败: " + ex.Message + "\n");
        }
    }

}

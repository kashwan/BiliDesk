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
/// ★ 2026-12-06 由 <c>PlayerWindow.Loading.cs</c> 拆出（纯移动、零逻辑改动）。本文件：直播播放与直播间信息。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    /// <summary>
    /// 打开一个直播间。
    /// 与点播的区别: 直播没有总时长/进度、没有弹幕回放、也没有三连与历史进度上报,
    /// 所以互动按钮全部禁用(复用 _isLocalPlayback 那套判断), 进度条置灰。
    /// </summary>
    public void PlayLive(long roomId, string? roomTitle = null)
    {
        if (_closing || roomId <= 0) return;
        if (_isLive && roomId == _liveRoomId && _engine.IsPlaying) return;
        try { _engine.Stop(); } catch { }
        _currentBvid = "";
        _isLocalPlayback = true;   // 没有在线上下文: 不打接口、不互动、不上报
        _isLive = true;
        _liveRoomId = roomId;
        SetBangumiPlaylist(null);  // 直播间没有"番剧选集"这回事
        // 直播不属于任何「播放全部」会话: 一并作废并收起播放顺序面板(2026-12-06)。
        ResetAutoPlaySession();
        EndPlayOrderSessionUi();
        ResetForNewMedia();
        if (!string.IsNullOrEmpty(roomTitle)) VideoTitleText.Text = roomTitle;
        // 上/下一个视频(2026-11-25): 直播间和点播视频一样算"一条"。
        // ★ 房名拿不到时用"直播间 {roomId}"兜底 —— 箭头 ToolTip 不能是一片空白。
        NoteHistoryOpened(PlayerHistoryEntry.ForLive(roomId,
            string.IsNullOrWhiteSpace(roomTitle) ? $"直播间 {roomId}" : roomTitle));
        _ = LoadLiveAsync(roomId);
    }

    /// <summary>连接直播间: 取直播流地址 → 起播</summary>
    private async Task LoadLiveAsync(long roomId)
    {
        ShowLoading("正在连接直播间…");
        FailOverlay.Visibility = Visibility.Collapsed;

        // ★ issue #146: 这是一次新的直播连接会话 —— 作废还挂在 await 里的旧重连任务,
        //   并把断流重连预算清零(用户重试/换房间不该继承上一轮的次数)。
        //   ★ 这里不能只依赖 ResetForNewMedia: 失败遮罩上的「重试」直接调本方法,
        //     那条路不经过换片重置。
        ResetLiveReconnectState();
        // 本次连接的代次: 取流期间用户换房间/切点播/再点一次重试都会让它变化, 旧响应据此作废。
        var liveGen = _liveConnectionGen;

        try
        {
            if (!string.IsNullOrEmpty(VideoTitleText.Text))
            {
                Title = VideoTitleText.Text + " - BiliDesk";
                TitleText.Text = VideoTitleText.Text;
            }
            ViewCountText.Text = "--";
            DanmakuCountText.Text = "--";
            PubDateText.Text = "直播中";
            UpNameText.Text = "直播间 " + roomId;
            UpDescText.Text = "B 站直播";
            DescText.Segments = null;
            DescText.Text = "这是一个直播间。弹幕实时来自直播间, 没有进度条与历史记录, 互动按钮在直播中不可用。";
            // 直播没有"相关视频"(接口只认视频稿件 bvid), 直接把整块藏掉,
            // 否则会停在上一片残留的推荐列表上 —— 那是**别的视频**的推荐。
            ClearRelatedPanel();
            // 直播也没有标签: 别让上一个视频的 tag 留在信息栏里
            ClearVideoTags();
            // 直播的说明文字不作为可展开简介(没有相关视频/标签, 不占首屏)。
            _descHasContent = false;
            _descExpanded = false;
            UpdateDescFold();
            UpAvatarBox.Background = (Brush)FindResource("AccentSoftFillBrush");
            UpAvatarFallback.Visibility = Visibility.Visible;

            // 直播没有总时长: 进度条禁用 + 时间位写"直播中"。
            // 注意 UpdateProgressUi 里有 `Length > 0` 的判断, 直播的 Length 一直是 0,
            // 所以它本来就不会去覆盖这里显示的文案。
            ProgressSlider.IsEnabled = false;
            // 直播没有进度: 控制栏收起时的底部进度线也必须立即收掉。
            RefreshMiniProgressVisibility(animate: false);
            TimeText.Text = "直播中";
            // 直播清晰度: 档位要等取流接口返回才知道(g_qn_desc), 先清空,
            // 否则按钮/弹层里还挂着上一条点播视频的档位。
            _qualities.Clear();
            FillQualityMenu(0);
            // 取流成功后会按 g_qn_desc 填入真实档位; 这一句只是"还没拿到时"的占位。
            if (QualityText != null) QualityText.Text = "直播";
            if (CommentHint != null) CommentHint.Text = "直播没有评论区";
            UpdateButtonState();

            // ★★ 直播弹幕(2026-11-13, 2026-11-17 提到取流**之前**):
            //   WS 握手是一条很长的串行链 —— room_init → getDanmuInfo(首次还要 nav 取 WBI 密钥)
            //   → 连 wss(最多 8s 超时, 多 host 依次试) → 鉴权。原来它排在 await 取流之后,
            //   于是"取流完成 → 才开始连弹幕", 两段耗时直接相加, 用户看到的就是
            //   "进直播间要等一会才出现弹幕"。
            //   ⇒ 现在就发起, 与取流**并行**跑; 首条弹幕的上屏时间基本只剩 WS 握手本身。
            //   ★ 失败/未开播那两条分支里已有 StopLiveDanmaku, 不需要额外处理。
            ResetLiveDanmakuLayer();
            StartLiveDanmaku(roomId);
            // 主播信息面板同样并行, 晚一点回填不影响播放
            _ = LoadLiveRoomInfoAsync(roomId);

            var (ok, err, url, actualQn, qualities, urls) = await Svc.Api.GetLivePlayUrlAsync(roomId, _liveQn);
            // ★ 取流可能等几秒: 期间用户换了房间/切了点播/又点了一次重试(都会递增连接代次
            //   并重置弹幕)。旧响应绝不能拿旧 roomId 起播, 也不能覆盖新房间的档位/地址。
            if (_closing || !_isLive || roomId != _liveRoomId || liveGen != _liveConnectionGen) return;
            if (!ok || string.IsNullOrEmpty(url))
            {
                StopLiveDanmaku();
                ShowFail(err ?? "无法获取直播流地址");
                return;
            }
            _lastPlayUrl = url;
            _lastAudioUrl = null;   // 直播是单流, 没有独立的音轨
            // ★ 2026-12-06(issue #146): 记下这条档位下的全部候选线路, 断流重连时轮换 host。
            _liveUrlCandidates = urls;
            _liveUrlIndex = 0;

            // 直播清晰度菜单: 以接口给的 g_qn_desc 为准(直播 qn 与点播不是同一套)
            _qualities.Clear();
            _qualities.AddRange(qualities);
            if (actualQn > 0) { _currentQn = actualQn; _liveQn = actualQn; }
            FillQualityMenu(actualQn);

            if (!PlayLiveStream(url, roomId))
            {
                StopLiveDanmaku();
                ShowFail("直播流播放失败, 可能已经下播");
            }
        }
        catch (Exception ex)
        {
            ShowFail("打开直播间失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 用直播流地址起播(初次连接与"切换清晰度"共用)。
    ///
    /// ★ 直播流地址必须带 Referer / UA —— 直播 CDN 比点播校验得更严:
    ///   不带 Referer 时常见表现就是"能拿到地址但播不出来"(403/直接 EOF)。
    /// ★ 缓冲值走 BufferPolicy 统一决策(自动档 3s, 手动档保底 2s; 同线路反复断流会加深,
    ///   见 <see cref="BufferPolicy.ResolveLiveCaching"/>)。
    /// </summary>
    private bool PlayLiveStream(string url, long roomId)
    {
        var liveBuffer = BufferPolicy.Resolve(BufferMediaKind.Live, url, shortVideo: false,
            Svc.Settings.NetworkCachingMs, Svc.Settings.AutoBufferPolicy);

        // 2026-11-22(mpv): 直播的请求头/缓存直接进 PlayerMedia, 不再有 libvlc 的 :network-caching 选项。
        var media = new PlayerMedia
        {
            Kind = PlayerMediaKind.Live,
            Url = url,
            Referer = "https://live.bilibili.com/" + roomId,
            UserAgent = PlayerUserAgent,
            Buffer = liveBuffer,
        };
        // 直播是持续流, 没有可 seek 的时间轴; 标成"可靠源"让看门狗别去重建它
        _isReliableSeekSource = true;
        // 新 input 的"稳定播放起点"重新落锚: 上一轮的 30s 不该算到这一轮头上。
        _livePlayingSince = 0;
        return PlayMedia(media);
    }

    /// <summary>
    /// 清空并隐藏「相关视频」整块。
    ///
    /// ★ 必须在每条**没有在线上下文的**播放路径上调用(直播 / 本地文件 / 换片起点):
    ///   否则上一批推荐会一直挂在界面上, 而那批是**别的视频**的推荐 ——
    ///   点下去跳到不相干的视频, 却没有任何迹象说明它过期了。
    /// ★ 顺带把代次 +1: 让还在飞的请求回来时立刻作废, 不会把旧结果又灌进来。
    /// </summary>
    private void ClearRelatedPanel()
    {
        _relatedGen++;
        // 换片/切直播: 缓存也一起丢。不清的话 OnInfoScrollChanged 里的闸门
        // (_relatedShown >= _relatedAll.Count) 会看到上一片还有"没展示完"的条数,
        // 于是把上一片的推荐补进新片的列表 —— 那是"点下去跳到不相干视频"的老 bug。
        _relatedAll = new List<VideoItem>();
        _relatedShown = 0;
        ClearRelatedItems();
        if (RelatedPanel != null) RelatedPanel.Visibility = Visibility.Collapsed;
        if (RelatedLoadingRing != null) RelatedLoadingRing.Visibility = Visibility.Collapsed;
        // ★ 骨架也要收: 这条路径是"换片/切直播"的清场, 漏了会让上一片的骨架一直呼吸到新数据到达
        if (RelatedSkeleton != null) RelatedSkeleton.IsActive = false;
        if (RelatedHint != null) RelatedHint.Text = "";
    }

}

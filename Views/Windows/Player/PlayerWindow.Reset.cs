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
/// ★ 2026-12-06 由 <c>PlayerWindow.Loading.cs</c> 拆出（纯移动、零逻辑改动）。本文件：换片重置 + 每片状态字段自检。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    /// <summary>
    /// 换片源前把"上一条视频的痕迹"清干净。
    /// 尤其是 _commentsLoaded / CommentList.ItemsSource —— 原来没清, 于是同一个播放器窗口
    /// 换视频之后评论 tab 里一直挂着上一条视频的评论(而且不会再重新加载)。
    /// </summary>
    private void ResetForNewMedia()
    {
        // 底部进度线的"目标显隐"与图层的瞬时状态属于上一条视频: 先归零并收掉,
        // 再按当前控制栏状态重算(若换片时控制栏恰好收着, 底部进度会在新片里接着出现)。
        ResetMiniProgressForNewMedia();
        RefreshMiniProgressVisibility(animate: false);
        ResetVoutFreezeForNewMedia();

        // 历史换片已在调用前写好新 bvid 并 BeginInfoScrollRestore，快照要保留；
        // 其它换片入口(推荐卡/连播/合集/直播/本地)则必须作废旧快照并撤掉占位。
        if (_infoScrollRestore is { } restore && restore.Bvid != _currentBvid)
            CancelInfoScrollRestore();

        // 换到另一条片源时把信息栏滚回顶部(历史前进/后退仍交给恢复逻辑)。
        if (_infoScrollRestore == null) InfoScroll?.ScrollToTop();
        // 换片后简介/评论各自的滚动记忆归零(上面已把真实 ScrollViewer 滚回顶部)。
        ResetInfoTabScrollState();

        // 「N 人正在看」属于"这一条视频": 换片/进直播/开本地文件一律先停表并隐藏,
        // 否则旧数字会挂在新片上, 或在直播/本地文件上残留一个无意义的人数。
        StopOnlineViewers();

        // ★ 自动连播: 换片就收掉倒计时。本条换片可能是连播自己发起的(已经停表, 幂等),
        //   更可能是用户手动换的 —— 后者若还留着倒计时, 它会在新片播到一半时突然换走。
        //   注意: 会话状态(队列/起点)**这里不清**, 由 EnsureAutoPlaySession 显式决定。
        CancelAutoPlayCountdown();

        // ★ 2026-11-19(issue #88): 换片立刻让旧 input 的事件作废。
        //   旧 input 的 EndReached/TimeChanged 可能在派发队列里排在新片加载之后才执行 ——
        //   不换代次的话, 它会用"上一条视频播完了"把刚起来的新片盖成「已播完」。
        _mediaEpoch++;

        _indexInLib = 0;
        // 换片: 音频链路诊断重新记一次(每个片源一条, 见 LogAudioStateOnce)
        _audioStateLogged = false;
        // 「听视频」的音轨地址属于上一条视频 —— 不清的话换成新片时会拿旧音轨去播。
        // ★ _isListenMode 本身**不清**(登记在 PersistentFields): 用户切到纯音频连听几集是常态;
        //   新片的音轨地址在 LoadVideoAsync 里重新快照(见 ApplyListenAudioUrl)。
        _listenAudioUrl = null;
        _listenResumeMs = 0;
        _listenWaveTick = 0;
        _listenUsable = false;      // 新片源类型尚未确定, UpdateListenButtonState 会重算
        _coverUrl = "";
        // ★ 每个片源开始时都把"要请求的清晰度"快照成设置里的「默认画质」(2026-10-04)。
        //   放在这里而不是只放构造函数里, 是为了让"设置页改完 → 点开下一个视频"立刻生效,
        //   不必重启。
        ApplyPreferredQuality();
        // 清晰度菜单属于"这一片": 换片先清空, 否则加载期间(或取流失败)点开菜单
        // 看到的还是上一条视频的档位。按钮文案已由上面 ApplyPreferredQuality 用
        // ShortLabelOf 写好, 这里不能改调 FillQualityMenu(0) —— 它用的是完整
        // LabelOf("自动 (最高可用)"), 会把控制栏那个小按钮撑宽。
        _qualities.Clear();
        QualityList?.Items.Clear();
        _danmaku.Clear();
        _danmakuRaw.Clear();
        // 本机发出去的弹幕属于"上一条视频": 不清的话, 新片的同一时间点会冒出上一片的"我"弹幕
        // (它们还会在重新加载弹幕时被 MergeMyDanmaku 并回来)。
        _myDanmaku.Clear();
        CloseDanmakuSendPanel();
        DanmakuDraft?.Clear();
        // 简介默认回到收起态, 且不把上一条视频的简介/标签算进"可展开内容"里。
        ClearVideoTags();
        _descExpanded = false;
        _descHasContent = false;
        UpdateDescFold();
        // 相关视频同属"上一条视频"的界面内容: 换片瞬间就必须清掉, 不能等新片的
        // 异步请求回来 —— 那中间几百毫秒里, 界面上挂着的还是**上一条**的推荐,
        // 用户一点就跳到一个跟当前标题完全对不上的视频。
        ClearRelatedPanel();
        _totalMs = 0;
        // 新的直播/视频都从服务端默认清晰度开始; 同一直播的重连/重播不经过这里, 会沿用上次选的档。
        _liveQn = 0;
        _currentCid = 0;
        _aid = 0;
        // 收藏夹列表是按 aid 查的: 换片后上一条的缓存必须作废。
        InvalidateFavFolderCache();
        // 换片源: 上一片的合流任务立刻作废(否则会白下几十兆, 也可能把结果写进新片的键)
        CancelRemuxPrefetch();
        _ownerMid = 0;
        _commentsLoaded = false;
        // 消息页的"定位评论"目标属于上一片: 换片默认清掉。
        // ★ PlayVideoAndFocusComment 会在本方法**之后**重新写入, 不会被这里误清。
        _pendingFocusRpid = 0;
        _pendingFocusRootRpid = 0;
        // 链接里 ?p=N 指定的分P 同属"这一片": PlayVideoCore 会在本方法之后重新写入。
        _pendingPage = 0;
        // 评论翻页状态属于"上一条视频": 游标必须清, 否则新片会拿旧游标去要第二页,
        // 拿回来的是别人家评论。失败标记/防重入闸也一起复位。
        // ★ 代次 +1: 上一条视频在途的首屏/翻页请求回来时必须被丢弃。
        _commentListVersion++;
        // 首屏分帧追加的待办也要作废: 否则上一片的剩余评论会继续补进新列表
        _commentAppendPending = null;
        _commentAppendNext = 0;
        _commentNext = 0;
        _commentHasMore = false;
        _commentLoadingMore = false;
        _commentLoadMoreFailed = false;
        // 评论离屏释放的节流状态(2026-12-11): 时间戳与“推迟释放”标记都属于"这一片" ——
        // 不清的话新片首屏会把上一片的停手时间当成本片的, 或把一个永远不会兑现的推迟带过去。
        _lastCommentScrollAt = 0;
        _commentReleaseDeferred = false;
        _commentReleasesSinceTrim = 0;
        ResetCommentCardParts();
        // 工具列的"滚动自动收起"状态(issue #89)同属"这一片"的评论区: 换片先把它放回来。
        // ★ 这里必须**先**复位字段再交给 SetCommentFabBarHidden: 该方法在 CommentFabBar
        //   还没就绪(构造期/尚未应用模板)时会直接返回, 字段若留在 true, 新片的评论区
        //   会一进去就是隐藏态, 而且要等到第一次反向滚动才恢复。
        _commentFabBarHidden = false;
        SetCommentFabBarHidden(false, animate: false);
        _commentItems.Clear();
        _commentContentWindowTimer?.Stop();
        _commentContentWindowTimer = null;
        // 下载状态属于"上一条视频"(见 UpdateActionCounts 里那个绿色终态)
        _cacheDownloaded = false;
        // 评论总数属于"上一条视频" —— 不清的话换了片子那句"共 N 条评论"还挂着旧数字,
        // 而排序入口的可见性正是跟着它走的。排序**方式**(_commentSort)不清: 那是用户习惯。
        _commentTotal = 0;
        // tab 上那个评论数小标签同理: 本地文件/直播根本不会再有新数字, 上一条的必须摘掉
        UpdateCommentCountBadge(0);
        // 本次实际排序回到用户偏好(_commentSort); 新视频重新试热门, 热门空再回退成时间
        _effectiveCommentSort = _commentSort;
        // 被当成"在推进", 把刚弹出的加载遮罩误收掉。
        _lastLoadingRevealMs = -1;
        UpdateCommentSortUi(visible: false);
        UpdateCommentMoreUi();
        // 换片时把评论详情也收掉(tab 文案与返回链接一并还原),
        // 否则新片子一进来右侧就挂着上一条视频的评论详情页
        if (CommentDetailPanel != null) CloseCommentDetail();
        // 弹出式评论卡片同样属于"上一条视频": 换片先把这张卡藏起来(不销毁, 下次秒开)
        HideCommentCardForReuse();
        if (CommentList != null) CommentList.ItemsSource = null;
        if (CommentHint != null) CommentHint.Text = "加载评论中…";
        // 上一条视频没写完的评论草稿不能带到下一条去(用户点开新视频发现输入框里
        // 还留着给上一个视频写了一半的话, 会以为是自己点错了)
        CommentDraft?.Clear();
        // 表情墙也是"上一条视频"的状态: 换片后还挂着表情面板会让人以为输入框里已经有内容
        CommentEmoteWall?.Close();
        _postingComment = false;
        // 直播弹幕草稿与发送闸同属"上一条片源"(2026-11-28): 换片/换直播间不能把
        // 上一间没发出去的话带过去, 也不能让新房间继承一个永远不释放的"发送中"状态。
        _sendingLiveDanmaku = false;
        LiveDanmakuDraft?.Clear();
        // 点播弹幕发送闸同理
        _sendingVideoDanmaku = false;
        // 进度上报的节流状态也要重置, 让新视频的第一条云端历史能立刻落地
        Svc.HistorySync.Reset();
        // 直播弹幕连接属于"上一条片源": 换片/换直播间必须立即停。
        // ★ 渲染层虽然会按 _isLive 判断, 但不主动断开就会白占一条 WS 连接,
        //   切走之后还在持续收别人的弹幕。
        StopLiveDanmaku();
        // 字幕同属"上一条视频": 轨道/时间轴/开关态/延迟全部清掉, 在飞的请求立刻掐。
        // (自动显示偏好是跨片的设置值, 不在这里动 —— 新片加载后按它重新起显。)
        ResetSubtitleForNewMedia();
        // 章节同理(2026-11-21): 列表/刻度/胶囊/弹层全部清掉。★ 必须在这里清而不是等
        // 新片的响应: 从换片到 player/v2 回来有几百毫秒, 那期间挂在控制栏上的还是上一条
        // 视频的章名, 点开也是上一个视频的章节列表。
        ResetChaptersForNewMedia();
        // 清掉屏幕上残留的弹幕(防泄漏)并重置泳道占用
        DanmakuCanvas.Children.Clear();
        ResetLanes();
        TimeText.Text = "00:00 / 00:00";
        ProgressSlider.Value = 0;
        // 新片子当然还没播完: 清掉结尾状态与"重播"遮罩, 否则切下一条视频时会挂着上一段的遮罩
        _ended = false;
        // "播完后的跳转"那个闸同样要清: 它描述的是**上一条**视频末尾那次操作。
        _seekAfterEndedGuard = false;
        if (VideoAreaRoot != null) VideoAreaRoot.Background = VideoAreaBackBrush;
        _seekGraceUntil = 0;
        // 清掉跳转看门狗与"提前结束自救"的上一片痕迹
        _pendingSeekMs = -1;
        _seekObservedMs = -1;
        _seekFromMs = -1;
        _seekElsewhereSeenMs = -1;
        _seekBounceSeenMs = -1;
        _seekBounceAt = -1;
        _seekIssuedAt = -1;
        _lastSeekTargetMs = -1;
        // ★★★ 2026-11-19(issue #93): 这条字段登记在 PerMediaStateFields 里, 但以前**从来没清过**。
        //   上一条视频残留的续播目标会被新片的 Playing 事件消费 —— 轻则跳错位置("播放记录对不上"),
        //   重则目标超过新视频长度, seek 直接落到流尾触发假 EOF("一打开就提示已播完")。
        _resumeAfterSwitchMs = 0;
        _resumeIsSeekTarget = false;
        _eofSeekRebuildTried = false;
        _eofFallbackToStartTried = false;
        _progressDragStartValue = 0;
        // 拖动气泡也要收: 换片时若正好在拖进度条, 气泡会带着上一条视频的时间留在屏幕上。
        _progressDragMoved = false;
        HideProgressDragHint();
        // 进度条画面预览属于"这一片"(2026-11-29): 快照信息/帧坐标/在途令牌全部清掉,
        // 并把图框收起来 —— 否则换片瞬间气泡上还挂着上一条视频的缩略图。
        _thumbPreview.Reset();
        // ★ 2026-12-06: 走 SetThumbFrameVisible 而不是直接收起图框 —— 它同时把时间胶囊
        //   切回"图框下方"那个宿主, 否则换片后第一次悬停会是一个没有时间的空壳气泡。
        SetThumbFrameVisible(false);
        if (ProgressHintImage != null) ProgressHintImage.Source = null;
        HideVolumePctHint();
        // ★ 2026-12-07: 片源级的两个"上一片残留"复位(登记见 PerMediaStateFields)。
        //   ① mpv 缓冲态: playback-restart / EOF 也会清, 但换片到出帧之间有一段空窗,
        //      上一次若正卡在缓冲, 进度区会先按旧值显示"缓冲中"。
        //   ② 弹幕重绘的媒体时钟锚点: 新片时钟从 0 起, 若恰好 seek 回同一个时间点,
        //      同值判断会少画一帧。恢复成初始哨兵, 与新开一个窗口时一致。
        _mpvBuffering = false;
        _mpvCachePercent = -1;
        _mpvCachePercentAt = 0;
        _dmLastRenderClock = double.NaN;
        // ★ 换片时若正按着进度条: 除了清标志, 还必须**放掉鼠标捕获并复位 _isSeeking**
        //   (2026-11-20 拖动改由代码接管后新增)。否则捕获会一直留在进度条上, 新片的
        //   每一次点击都被重定向过去; 而 _isSeeking 为真会让进度条永不回写、控制栏永不隐藏。
        //   ★ 顺序: 先复位 _isSeeking 再 ReleaseMouseCapture —— 释放会触发
        //     LostMouseCapture → FinishProgressScrub, 那时它看到"已经不在拖动"就直接返回,
        //     不会拿着新片的 _engine 发一条莫名其妙的 seek。
        _isSeeking = false;
        if (ProgressSlider != null && ProgressSlider.IsMouseCaptured)
            ProgressSlider.ReleaseMouseCapture();
        // ★ 长按快进也要收: 若停在长按态换片, MediaPlayer 上的速率会**跟着留到新片子**
        //   (速率是 MediaPlayer 的属性, 不随 Media 重置 —— 实测)。所以这里必须先恢复。
        //   顺带把 _longPressFired 清掉 —— 否则新片的第一次 Up 会走进"结束快进"分支。
        //   ★ 2026-11-21: 走 CancelFastForward 一并收掉倍速浮层 —— 换片时若正按着,
        //     浮层的「已恢复」收场不会来, 只 StopFastForward 会把它留在新片上。
        CancelFastForward();
        _longPressFired = false;
        // ★★★ 2026-11-21: 换片时这一次"按住手势"整体作废 —— 松手事件属于**上一条视频**,
        //   落到新片上就是误操作:
        //     · → 还按着: 松手会走 KeyUp 的"短按"分支, 在新片里莫名前进 5 秒(用户复现);
        //     · 鼠标还按着: Up 会被当成配对成功的单击, 把新片切换成暂停/播放。
        //   两个标记都设成"丢弃配对的松手"; 下一次按下(KeyDown / MouseDown)会自动复位。
        _videoGestureActive = false;
        _suppressSingleClick = false;
        // 键盘长按快进的倍速与计时器同属"这一次手势": 换片必须停掉并复位
        _forwardKeyTimer?.Stop();
        _forwardKeyFast = false;
        _forwardKeyArmed = false;
        // 长按点赞三连的"抑制窗口"与在途闸属于上一片: 不清的话换片后 1.5 秒内的第一次
        // 点赞会被 OnLikeClick 当成"长按三连松手那次 Click"吞掉(见 OnLikeClick)。
        _tripleComboAt = 0;
        _tripleComboBusy = false;
        // "长按取消"的时间戳同理: 留着会让新片 1 秒内的第一次点赞被当成取消后的余波吞掉。
        _likePressCancelAt = 0;
        // 进度条立即归零(不走淡出): 新片子的第一次长按必须从 0 开始画(含确认阶段复位)。
        ResetLikePressProgress();
        // 激活点击补偿同理: 轮询计时器与按压起点都属于"这一次点击", 换片一律收掉。
        StopActivationClickCompensation();
        _activationClickStartTick = 0;
        // 复位"该恢复到几倍速"的记录: 它只描述**本片**那次长按, 不该带到下一片
        // (下一片起播速率由 _engine.Rate 自己决定, 这里只是清掉上一个手势的账)。
        _rateBeforeFastForward = 1.0f;
        RestoreVolumeAfterSeek();   // 上一片若停在 seek 静音中, 别把静音带进新片
        // 心跳间隔也要还原: 上一片可能停在了"跳转等待期"的 100ms 上没来得及还原
        if (_progressTimer != null) _progressTimer.Interval = ProgressTickIdle;
        _lastKnownMs = 0;
        _eofResumeCount = 0;
        _lastEofResumeMs = 0;
        // 卡顿检测状态同样要清: 换片后上一片"时间停在哪"的参照已经没意义, 留着会立刻误判成卡顿
        _stallLastMs = -1;
        _stallTicks = 0;
        // 卡顿自愈的预算与地址保鲜信息同属"这一片": 重建次数、签名到期时间、候选线路全部重来。
        // ★ _stallRecoveryInFlight 也要清: 上一片的自愈任务可能还挂在 await 上, 它自己会用
        //   _loadGen 作废旧结果; 但闸门留着会让新片的第一次卡顿永远等不到重建。
        _stallPolicy.Reset();
        // 卡顿自愈的 30s 节流属于"每一次尝试": 登记在 PerMediaStateFields 里就要真的清,
        // 否则换片后 30 秒内新片的解码自愈会被上一片的节流直接吞掉。
        _videoStallRecoverAt = -1;
        _stallRecoveryInFlight = false;
        _backups.Clear();
        _playUrlDeadline = 0;
        _playUrlFetchedAt = 0;
        _urlRefreshAttemptAt = 0;
        _urlRefreshInFlight = false;
        // 空降助手(2026-12-11): 片段属于"这一片" —— 在途查询必须提早作废,
        //   否则 A 视频的标注会落到 B 视频的时间轴上(表现是"新片莫名其妙往后跳")。
        //   ★ 真正的重新查询由 LoadVideoAsync 里的 StartSponsorQuery 发起,
        //     这里只负责把上一条的全抹干净。
        CancelSponsorFetch();
        _sponsorKey = "";
        _sponsorRaw = System.Array.Empty<SponsorSegment>();
        _sponsorActive = System.Array.Empty<SponsorSegment>();
        _sponsorHandled.Clear();
        _lastSkipSegment = null;
        _sponsorMarksDrawnFor = default;
        HideSkipNotice();
        RenderSponsorMarks();
        // 合集订阅按钮属于"这一片"的合集: 换片必须收起, 等新片确认有合集再查。
        ResetSeasonSubscribeForNewMedia();
        _playUrlRefreshedAt = 0;
        _errorRecoveryTried = false;
        // 直播断流自动重连(issue #146): 预算/在途闸/候选线路/会话代次都属于"这一片",
        // 换片必须复位 —— 否则上一间直播的重连任务会拿旧房间号去重连。
        ResetLiveReconnectState();
        // 进度显示的两个基线一并清: 不清的话"尾部只进不退"钳制会把新片钉在上一片的旧进度上
        _anchorMs = -1;
        _displayedMs = -1;
        // 播完页同属"上一条视频"的界面内容: 换片瞬间收起(并放开背景位图引用)。
        // ★ 走统一入口 HideEndPage, 不再裸赋值 EndOverlay.Visibility —— 那会漏掉
        //   背景图引用、倒计时胶囊与 _endPageVisible 三个状态。
        // ★ restoreControls 保持默认 true: ShowEndPage 收掉了控制栏, 换片后必须还回来,
        //   否则新片起播时控件栏一直是隐形的(要等鼠标动一下才出现)。
        HideEndPage();
        // 进度条默认可用; 直播那条路会再把它置灰
        if (ProgressSlider != null) ProgressSlider.IsEnabled = true;
        // 弹幕按钮的可用性取决于 _isLive / _isLocalPlayback, 调用方都已在这之前设好这两个标志
        UpdateDanmakuButton();
        // 直播看聊天列表, 点播看信息面板 —— 切换点就是换片源(调用方已设好 _isLive)
        UpdateLiveLayout();
        // 发弹幕入口跟着片源类型走(直播/本地文件隐藏)
        UpdateDanmakuSendComposer();
        // 直播 / 本地文件没有"打开视频时显示评论"这回事: 清掉已应用标记,
        // 并把标签拉回简介, 否则从评论区切进直播会留一个空的评论页。
        if (_isLive || _isLocalPlayback)
        {
            _infoTabBvid = "";
            if (TabIntro != null) TabIntro.IsChecked = true;
        }
        // 「听视频」的可用性同样取决于那两个标志(直播/本地文件没有独立音轨)。
        // ★ 必须在 _isListenMode 已经确定之后调: 它内部会在"不支持聆听"时顺手退出聆听态,
        //   否则聆听遮罩会盖在一个根本没有音轨的本地文件上。
        UpdateListenButtonState();
        // 「稍后再看」的点亮态属于"上一条视频", 一起清掉。放这里而不是 UpdateUiFromDetail:
        // 直播 / 本地离线缓存那两条路不走详情流程, 不清的话会挂着上一条视频的强调色。
        SetInWatchLater(false);
        // 合集: 换片就要把"上一个合集的列表"整个丢掉, 否则普通视频那一瞬间会挂着旧合集的条目
        // (点开面板那一帧还看得见)。★ 面板的**展开态**(_seasonOpen)不在这里清 —— 它登记在
        // PersistentFields 里: 用户连着看几集是常态, 每换一集都把面板收起来很烦。
        _currentSeasonEpisode = null;
        _season = null;
        _hasSeason = false;
        // ★ 这里**不**清 _switchingSeasonEpisode: 它的复位点是 SwitchToSeasonEpisodeAsync 的
        //   finally(与 _switchingQuality 同款)。本方法正是被那次换片调用的 —— 在这里清掉它,
        //   整个 await LoadVideoAsync() 期间闸门就是开的, 连点两集照样能叠起来跑。
        ClearSeasonUi(collapsePanel: false);
        // 换片时**不关**面板(collapsePanel: false): 用户开着面板点下一集是常态, 关掉会在
        // 整个加载过程里闪一下。列表内容已清空, 这里就地显示"加载中", 等 ApplySeason 灌数据。
        // 真到了没有合集的新片, ApplySeason 会把面板整个收起来。
        if (_seasonOpen)
        {
            if (SeasonHint != null) SeasonHint.Text = "正在获取合集…";
            if (SeasonLoadingRing != null) SeasonLoadingRing.Visibility = Visibility.Visible;
            // 骨架: 上面刚 ClearSeasonUi 过, 列表必为空, 直接铺。
            if (SeasonSkeleton != null) SeasonSkeleton.IsActive = true;
        }
        UpdateSeasonButtonState();

        // 分P: 与合集同款处理 —— 换片先把上一片的分P 列表整个丢掉, 入口按钮也收起来,
        // 等新详情到了由 ApplyPages 重新决定要不要露出来。
        // 弹层强制关掉: 分P 弹层是 Popup(独立 HWND), 不关的话它会**浮在下一条视频上面**,
        // 里面还是上一条的分P 列表 —— 而合集面板是窗口内的 Grid, 收起就跟着一起没了。
        _pages = new List<VideoPage>();
        _hasPages = false;
        ClosePagesPopup();
    }

    /// <summary>
    /// 把合集列表的内容清干净(入口按钮、标题、副标题、提示、加载圈、选中项、**条目本身**)。
    ///
    /// 单独抽出来是因为它有多个调用点 —— 换片时、详情加载完发现没有合集时。
    /// 两处各写一遍必然漏(尤其"底部加载圈没停"这种, 表现是加载完了圈还在转)。
    /// </summary>
    /// <param name="collapsePanel">
    /// 是否**顺便把面板收起来**。换片时必须传 false: 用户开着面板点下一集是常态,
    /// 换片期间把面板收掉会在整个加载过程里闪一下, 体验上像是"点一下面板没了"。
    /// 只有在"确定这个视频没有合集"时才收面板。
    /// </param>
    private void ClearSeasonUi(bool collapsePanel)
    {
        if (collapsePanel && SeasonPanel != null) SeasonPanel.Visibility = Visibility.Collapsed;
        if (SeasonTitleText != null) SeasonTitleText.Text = "";
        if (SeasonMetaText != null) SeasonMetaText.Text = "";
        if (SeasonHint != null) SeasonHint.Text = "";
        if (SeasonLoadingRing != null) SeasonLoadingRing.Visibility = Visibility.Collapsed;
        if (SeasonSkeleton != null) SeasonSkeleton.IsActive = false;
        // ★★ 必须把 ItemsSource 也清掉, 不能只清 SelectedIndex(2026-10-02 探针实测出来的):
        //   换片时不关面板(见上面 collapsePanel 的说明), 于是从"点了下一集"到
        //   LoadVideoAsync 真正灌回新数据之间有几秒的窗口期 —— 那段时间面板是**开着**的。
        //   只清选中项的话, 列表里挂着的是**上一个合集**的条目, 而底部还写着"正在获取合集…",
        //   自相矛盾。更糟的是此时点一条旧条目会走到 OnSeasonEpisodeSelected:
        //   它的判据是 ep.Bvid != _currentBvid, 而 _currentBvid 已经是新视频了 ⇒ 恒真
        //   ⇒ 会拿旧合集的条目去换片, 播出一个跟用户点的东西无关的视频。
        //   (ApplySeason 保证重新灌数据, 所以这里清成 null 是安全的。)
        if (SeasonList != null)
        {
            SeasonList.ItemsSource = null;
            SeasonList.SelectedIndex = -1;
        }
    }

    // ------------------------------------------------------------ 换片重置的自检

    /// <summary>
    /// 「每片状态」字段清单 = **描述"当前这一条媒体"** 的字段。
    ///
    /// ★★★ 先纠正一个最容易误读的点(2026-12-07 复盘时我自己就误读了一次):
    ///   登记进这张清单 **不等于** "它必须写在 <see cref="ResetForNewMedia"/> 里"。
    ///   清零时机其实有**两条**, 取决于这条路径拿不拿得到"详情响应":
    ///     · 在线视频: 由 `UpdateUiFromDetail` 整体覆盖(点赞/关注/投币/计数/标题/清晰度…)。
    ///       详情请求回来了就一定被改写, 所以不必在这里再清一遍。
    ///     · 直播 / 本地文件 / 加载失败重试: 那几条路**根本走不到** UpdateUiFromDetail,
    ///       残留会一直挂着, 所以必须由 <see cref="ResetForNewMedia"/> 显式清掉。
    ///   (例: `_isInWatchLater` 的注释就写明了"统一在 ResetForNewMedia 里清, 因为直播/本地
    ///     文件那两条路不会走到上传 UI"。)
    ///   因此本清单的作用是**声明归属**(这一片的状态), 而"在哪清"由上述判据决定。
    ///   清单里的 153 条大约一半在 ResetForNewMedia 里清, 另一半在 UpdateUiFromDetail 里清。
    ///
    /// 为什么需要这份清单 + 自检: 换片重置那 200 多行是**手工维护**的, 而播放器是"换片就清"
    /// 的结构 —— 漏清一个字段不报错、不告警, 只会让新片悄悄继承上一片的残留(三连状态、
    /// 清晰度、seek 看门狗的锚点……), 表现为"换个视频还带着上一个的状态", 极难定位。
    ///
    /// 与 <see cref="StopAllTimers"/> 的区别: 定时器可以**自动**停(全停即可), 但重置**不能自动** ——
    /// 每个字段该清成什么值不一样, 有的还要连带清集合/退订/刷 UI, 反射猜不出来。
    /// 所以这里退一步: 清单仍然手写, 但用自检保证"新增字段时不会忘了登记"。
    /// </summary>
    private static readonly string[] PerMediaStateFields =
    {
        // 三连 / 关注 / 稍后再看等"上一条视频"的态
        nameof(_isLiked), nameof(_isFollowed), nameof(_isFavorited), nameof(_favBusy),
        nameof(_isInWatchLater), nameof(_watchLaterBusy), nameof(_isCoined),
        nameof(_likeCount), nameof(_coinCount), nameof(_favCount), nameof(_cacheDownloaded),
        // 播放源标识
        nameof(_isLocalPlayback), nameof(_isLive), nameof(_liveRoomId), nameof(_liveQn), nameof(_currentCid),
        nameof(_sponsorKey),     // 空降片段的"这份数据属于哪个视频", 换片必须换 key(见 PlayerWindow.Sponsor.cs)
        nameof(_listenUsable),       // 当前片源是否支持「听视频」, 换片时由 UpdateListenButtonState 重算
        nameof(_aid), nameof(_ownerMid), nameof(_ownerName), nameof(_ownerFace),
        nameof(_hasCommentCount),
        nameof(_videoTitle), nameof(_currentQn), nameof(_currentBvid),
        nameof(_coverUrl),           // 封面属于"这一片"(聆听态的画面锚点)
        // 「听视频」的音轨地址与恢复进度: 换片后要重新取, 留着上一条的会播错东西
        nameof(_listenAudioUrl), nameof(_listenResumeMs), nameof(_listenWaveTick),
        nameof(_lastPlayUrl), nameof(_lastAudioUrl),   // 出错诊断日志要打"当时正在播的地址"
        // 字幕(2026-11-15): 轨道/时间轴/开关态/延迟/加载标志全部属于"这一片" ——
        //   换片后必须重取, 留着上一条的时间轴会把 A 视频的字幕打在 B 视频画面上。
        //   ★ _subtitleLan 与 _subtitleDelayMs 也在清单里: 前者的持久偏好存在
        //     SettingsStore.SubtitleLan(跨片), 这里这个实例值换片时由
        //     SelectSubtitleTrackAsync 重新落定; 延迟几乎总是"这一片"的特性(不持久化)。
        nameof(_subtitleOn), nameof(_subtitleLoadingTracks), nameof(_subtitleLoadingCues),
        nameof(_subtitleNeedsLogin), nameof(_fillingSubtitleMenu), nameof(_subtitleError),
        nameof(_subtitleLan), nameof(_subtitleDelayMs), nameof(_subtitleLastText),
        nameof(_subtitleFontSliderSyncing),
        // 进度 / 时长 / EOF 自救
        nameof(_totalMs), nameof(_lastKnownMs), nameof(_eofResumeCount), nameof(_lastEofResumeMs),
        nameof(_resumeAfterSwitchMs), nameof(_ended), nameof(_anchorMs), nameof(_anchorWall),
        nameof(_resumeIsSeekTarget),
        nameof(_displayedMs),
        // 播完页(2026-12-05): 它的可见性属于"这一片" —— 换片必须收起(由 HideEndPage 统一做)。
        //   登记在每片清单里, 否则 DEBUG 自检会点名"未登记字段"。
        nameof(_endPageVisible),
        // "播完后的跳转"那两个闸(见 SeekTo 里 _ended 的分支): 描述的是本片末尾那次操作
        nameof(_seekAfterEndedGuard),
        // 跳转看门狗
        nameof(_pendingSeekMs), nameof(_seekDeadline), nameof(_seekRetries),
        nameof(_seekObservedMs), nameof(_seekElsewhereSeenMs), nameof(_seekFromMs),
        nameof(_seekGraceUntil), nameof(_seekMuteSavedVolume), nameof(_isSeeking),
        nameof(_seekRebuildTried), nameof(_seekBounceSeenMs), nameof(_seekBounceAt),
        nameof(_seekIssuedAt), nameof(_lastSeekTargetMs), nameof(_seekCommandSeen),
        nameof(_eofSeekRebuildTried), nameof(_progressDragStartValue),
        nameof(_eofFallbackToStartTried),
        nameof(_progressDragMoved),
        nameof(_volumeRestoreDeadline), nameof(_volumeRestoreTries),
        nameof(_lastLoadingRevealMs),
        // 卡顿检测
        nameof(_stallLastMs), nameof(_stallTicks),
        // 卡顿自愈与播放地址保鲜(2026-11-14, issue #81): 都属于"这一片" ——
        // 换片后重建预算、地址到期时间、在途闸全部要重来。
        nameof(_stallRecoveryInFlight),
        nameof(_playUrlDeadline), nameof(_playUrlFetchedAt),
        nameof(_urlRefreshAttemptAt), nameof(_urlRefreshInFlight),
        nameof(_playUrlRefreshedAt), nameof(_errorRecoveryTried),
        // 直播断流自动重连(2026-12-06, issue #146): 预算/在途闸/候选线路/轮换游标都属于
        // "这一路直播" —— 换片/换直播间必须复位(见 ResetLiveReconnectState)。
        // ★ _liveConnectionGen 是**单调**代次, 登记在 PersistentFields 里(与 _loadGen 同理)。
        nameof(_liveReconnectAttempts), nameof(_liveReconnectInFlight),
        nameof(_livePlayingSince), nameof(_liveUrlIndex),
        // 弹幕
        nameof(_indexInLib), nameof(_audioStateLogged), nameof(_lastLaneCalcWidth),
        nameof(_lastLaneCalcHeight),
        // 直播聊天列表的"跟随底部"开关: 每次换片源/换直播间都重新开始跟随
        nameof(_liveChatAutoScroll),
        // 直播弹幕发送的在途闸(2026-11-28): 换片必须放开, 否则新直播间会一直"发送中"。
        nameof(_sendingLiveDanmaku),
        // 点播弹幕发送的在途闸: 换片必须放开。
        nameof(_sendingVideoDanmaku),
        // 直播弹幕的时钟模式与聊天批次计数(2026-11-17): 都属于"这一路片源"——
        //   _dmClockLive 不清的话切回点播后弹幕时钟不再校准(见 StopLiveDanmaku);
        //   _liveChatTickCounter 不清会让新直播间从一个随机的批次相位开始。
        nameof(_dmClockLive), nameof(_liveChatTickCounter),
        // 异步代次(旧请求回来时必须已作废)
        nameof(_remuxGen), nameof(_loadingGen), nameof(_kaomojiIndex),
        // 界面交互态
        nameof(_switchingQuality), nameof(_fillingQualityMenu), nameof(_updatingSlider),
        nameof(_commentsLoaded), nameof(_postingComment), nameof(_longPressFired),
        // 消息页「定位评论」的目标(2026-12-04): 属于"这一条视频", 换片必须清;
        //   PlayVideoAndFocusComment 在 ResetForNewMedia **之后**重新写入。
        nameof(_pendingFocusRpid), nameof(_pendingFocusRootRpid),
        // 链接 ?p=N 指定的分P 序号(2026-12-13): 属于"这一片", 换片必须清 ——
        // 留着会把下一条视频莫名播到第 N 个 P。
        nameof(_pendingPage),
        // 长按快进的状态与 _longPressFired 同类(都是"这一次手势"的瞬时态): 换片必须复位。
        // ★ _rateBeforeFastForward 也登记在这里 —— 它决定"松手恢复到几倍速",
        //   不跟着换片复位的话, 新片子的第一次长按会恢复到上一片记下的速率。
        nameof(_isFastForwarding), nameof(_rateBeforeFastForward),
        // 长按快进的目标倍速(2026-11-03): 属于"这一次长按"的瞬时态。
        // ★ 2026-11-28(issue #131): 它现在**已经不是**唯一的档位来源 —— 用户选的档位落盘在
        //   SettingsStore.FastForwardRate, 每次长按开始时由 StartFastForward 现读。
        //   所以这里清不清都不会丢用户的记忆; 保留登记是因为它仍然只描述"本次手势"。
        nameof(_fastForwardTarget),
        // 键盘长按"快进"键的倍速标记(2026-11-12; 2026-11-28 快捷键可配置后改名):
        // 属于"这一次按键", 换片必须复位。
        nameof(_forwardKeyFast),
        // "这一次按下仍归快进管"的标记: 同属这一次按键的瞬时态, 换片必须清 ——
        // 否则新片的第一次快进键松手会被误判成短按(或反过来吞掉应有的跳转)。
        nameof(_forwardKeyArmed),
        nameof(_commentTotal),
        // 评论翻页(2026-11-08, issue #55): 游标/是否还有下一页/在途闸/失败标记都属于"这一片"
        nameof(_commentNext), nameof(_commentHasMore),
        nameof(_commentLoadingMore), nameof(_commentLoadMoreFailed),
        // 评论离屏释放的停手节流(2026-12-11): 时间戳与推迟标记同属"这一片"
        nameof(_lastCommentScrollAt), nameof(_commentReleaseDeferred),
        nameof(_commentReleasesSinceTrim),
        nameof(_effectiveCommentSort),
        nameof(_suppressSingleClick), nameof(_controlsHidden), nameof(_isFullscreen),
        // 底部进度线的目标显隐: 与 _controlsHidden 绑定, 换片时由 ResetMiniProgressForNewMedia 复位。
        nameof(_miniProgressShown),
        // ---- 2026-10-31 补登记(此前 errors.txt 里一直被自检点名) ----
        nameof(_descExpanded),          // 简介折叠态: UpdateUiFromDetail / ResetForNewMedia 每片复位
        nameof(_descHasContent),        // 当前视频是否有真实简介正文: 换片清零, 等新详情回填
        nameof(_lastInfoTab),           // 当前信息栏 tab(简介/评论): 换片时与滚动记忆一起归零
        // 画面输出冻结自愈与软解恢复累计: 采样时刻/在途闸/放弃提示/稳定时长都属于"这一片"。
        nameof(_lastVoutSampleAt), nameof(_voutRecoveryInFlight),
        nameof(_voutGiveUpToasted), nameof(_voutStatsUnavailableLogged),
        nameof(_vodStableMs), nameof(_vodStableLastTick),
        nameof(_relatedGen),            // 相关视频加载代次: LoadRelatedAsync 自增
        nameof(_relatedShown),          // 相关视频已展示条数: LoadRelatedAsync/ClearRelatedPanel 复位
        nameof(_relatedRevealScheduled),// 相关视频"逐条补上"的调度闸(2026-11-21): 换片必须放开
        nameof(_isReliableSeekSource),  // seek 可靠性标志: BuildMedia 按片源设置
        nameof(_dmClockRate),           // 弹幕时钟倍率: 换片后由 CalibrateDanmakuClock 重新校准
        nameof(_commentReturnRpid),     // 评论详情返回锚: 属于"上一条评论详情", 换片必须归零
        // 画面冻住自愈的节流(2026-11-22, mpv): 按**一次播放尝试**计 —— 同一次播放内 30s 只重建一次
        // (否则同一片会反复重建); 换片/重播/重试都会清零(见 ResetForNewMedia / EnterReplayState /
        // ResetRecoveryBudgetForRetry)。不清零会让新片前 30s 的解码自愈被上一片吞掉。
        nameof(_videoStallRecoverAt),
        // 合集: 「这个视频有没有合集」属于"这一片"的属性, 换片必须重算。
        // 不清的话换了普通视频入口还挂着, 点开是个空面板。
        // (_currentSeasonEpisode / _season 是引用类型, 自检只审值类型与 string, 不在清单里;
        //  但它们在 ResetForNewMedia 里同样被清了 —— 清单只负责"别漏", 不负责穷举。)
        nameof(_hasSeason), nameof(_switchingSeasonEpisode),
        // 分P 与合集是一对: 同样是"每片重算 + 换片闸门"。别只加一个漏一个。
        nameof(_hasPages), nameof(_switchingPage),
        // ---- 2026-11-12 补登记 ----
        // 评论区四个 UI/代次状态(此前一直漏登记, errors.txt 每开一个播放器就点一次名):
        // 回到顶部按钮显隐、分批展示调度闸、列表代次、内容窗口扫描闸, 全部是"这一片"的。
        nameof(_commentBackToTopShown), nameof(_commentRevealScheduled),
        nameof(_commentListVersion), nameof(_commentWindowUpdating),
        // 首屏评论分帧追加(2026-12-09): 描述"这一份列表"的填充进度, 换片时显式作废。
        nameof(_commentAppendPending), nameof(_commentAppendNext), nameof(_commentAppendVersion),
        // 评论工具列的滚动收起态(2026-11-20, issue #89): 换片时已显式复位(见 ResetForNewMedia)。
        nameof(_commentFabBarHidden),
        // 评论预取的滚动方向与"截断续排"闸(2026-11-20): 由 ResetCommentCardParts 归零 ——
        // 它们描述的是"这一份列表"的滚动历史, 换列表后必须重新判断方向。
        nameof(_commentScrollDirection), nameof(_commentPrefetchContinueScheduled),
        // 长按点赞三连: "最近一次长按触发时刻"与在途闸都属于这一片 ——
        // 换片后必须复位, 否则上一片留下的 1.5 秒抑制窗口会吞掉新片的第一次点赞。
        nameof(_tripleComboAt), nameof(_tripleComboBusy),
        // 长按进度条的两个量(2026-11-12): 按压起点与"已提交给三连"标记都是这一次点击的瞬时态。
        nameof(_likePressStartTick), nameof(_likePressCommitted),
        // 点击/长按取消判定: 按下时刻、"最近一次长按取消"时间戳、是否通过 0.5 秒确认,
        // 同属"这一次点击"的瞬时态(时间戳必须清掉, 否则新片的第一次点击会被旧时刻吞掉)。
        nameof(_likeDownTick), nameof(_likePressCancelAt), nameof(_likeConfirmed),
        // 激活点击补偿(覆盖层第一次点击被吞, 见 PlayerWindow.VideoArea.cs): 三个量都是
        // "这一次点击"的瞬时态, 换片时鼠标多半早已抬起, 复位成初值即可。
        nameof(_activationClickPending), nameof(_activationLongPress), nameof(_activationClickStartTick),
        // 章节(2026-11-21): 章节列表本身是引用类型(自检不审), 由 ResetChaptersForNewMedia 清。
        // 这里没有需要登记的值类型字段 —— 当前章是每帧按播放位置现算的, 不落状态。

        // ---- 2026-12-07 补登记: 这 4 项是**片源状态**, 对应的清零语句在 ResetForNewMedia 里 ----
        //
        // mpv 的缓冲态是"这一条 input"的属性。新文件 playback-restart / EOF 也会清,
        // 但换片到出帧之间有一段时间, 上一次若正卡在缓冲, 进度区会先按旧值显示"缓冲中"。
        nameof(_mpvBuffering), nameof(_mpvCachePercent), nameof(_mpvCachePercentAt),
        // 弹幕重绘记录的是"上一片媒体时钟渲染到哪一帧"; 新片时钟从 0 起,
        // 若恰好 seek 回同一个时间点, 同值判断会少画一帧。恢复初始哨兵最稳。
        nameof(_dmLastRenderClock),
    };

    /// <summary>
    /// 明确**跨片保持**的值类型字段 —— 不该进每片清单, 也不该被自检点名。
    /// 分类错了自检会报出来, 改这里即可, 别去动 <see cref="PerMediaStateFields"/> 消警告。
    ///
    /// ★ 这张表装两种东西, 别混淆:
    ///   ① **用户偏好/设置**(音量、弹幕开关、排序方式…)—— 换片必须保持, 清了是 bug;
    ///   ② **窗口级的瞬态与订阅标记**(关闭标记、黑幕闸、Rendering 订阅…)—
    ///      它们活不到换片那一刻, 或者由事件自动收敛, 所以"不需要清"。
    ///   两种都不该被自检点名, 但只有 ① 是"必须保持"的语义。
    /// </summary>
    private static readonly string[] PersistentFields =
    {
        // 切 tab 恢复滚动位置的在途标记与代次(窗口级瞬态, 由 ResetInfoTabScrollState 兜底复位)。
        nameof(_tabScrollSwitchInProgress), nameof(_tabScrollGen),
        // 播放缓存会话「每窗口只尝试建一次」的在途闸: 与窗口级的 _playCacheSession 配对, 换片不清。
        nameof(_playCacheSessionTried),
        nameof(_volumeCache),        // 音量是用户偏好, 换片不该重置
        nameof(_wheelAccum),         // 滚轮音量累计, 瞬时量
        nameof(_danmakuOn),          // 弹幕总开关是设置项
        nameof(_danmakuColorful),    // 彩色弹幕是设置项
        nameof(_danmakuAreaRatio),   // 弹幕显示区域是设置项
        nameof(_laneHeight),         // 泳道高随字号走, 跟着设置走
        // ★ 外观三项(2026-10-12)同理是**用户偏好**: 换片时必须保持, 清了就等于"换个视频
        //   弹幕又变回默认大小/速度"—— 那是用户马上会报上来的 bug。
        //   与 _danmakuAreaRatio 同一类, 三项+泳道高都是设置驱动的派生量。
        nameof(_danmakuFontSize), nameof(_danmakuOpacity), nameof(_danmakuSpeedLevel),
        // 弹幕文字效果(重墨/描边/45°投影/关)同理是**用户偏好**: 换片必须保持,
        // 清了就等于"换个视频弹幕又变回默认的描边"。
        nameof(_danmakuTextEffect),
        nameof(_danmakuScrollSeconds), nameof(_danmakuFixedSeconds),
        // 弹幕字体(2026-11-14)同理是设置驱动的派生量(跟随全局界面字体): 换片必须保持。
        // 引用类型自检本来不审, 登记在这里是把"跨片保持"的语义固化下来。
        nameof(_danmakuFont),
        // 胶囊底衬开关(2026-11-05)同理是**用户偏好**: 换片必须保持,
        // 清了就等于"换个视频弹幕又变回纯文字" —— 那是用户马上会报上来的 bug。
        nameof(_danmakuPill),
        nameof(_teardownDone),       // 拆解只做一次
        // 倍速弹层/窗口几何记忆(2026-11-03 未提交改动, 位置 2026-11-07)的窗口级状态
        nameof(_fillingSpeedMenu),   // 填充倍速列表时抑制 SelectionChanged, 纯 UI 瞬时闸
        nameof(_hasNormalPlacement), nameof(_placementSettling), nameof(_hasPlacementSettleSample), // 常规几何快照与稳定期(2026-11-14 重做)
        nameof(_windowPlacementSaved), // 本次窗口是否已落盘几何
        nameof(_seasonOpen),         // 合集面板的展开态: 用户开着面板连看几集是常态, 换片收起它很烦
        // 播完页互动按钮组的实测宽度(纯 UI 测量缓存, 与"哪条视频"无关): 换片时保留,
        // 由 ApplyEndHeaderResponsive 在重新布局时覆盖 —— 清成 0 只会让第一次判定用估算值。
        nameof(_endInteractionActionsWidth),
        // 播放期内存回收的检查节拍(纯计时戳, 与"哪条视频"无关): 换片保留,
        // 免得换一集就立刻再检查一次(闸门本身有 5 分钟冷却, 这里只是省一次判断)。
        nameof(_lastPlaybackTrimCheck),
        // ---- 2026-11-19 自动连播(见 PlayerWindow.Autoplay.cs) ----
        // ★ 一次连播会话本来就跨好几条视频, 所以这些字段**必须跨片保持**:
        //   ResetForNewMedia 里清了队列, 连播第二集就断在半路了。
        //   会话什么时候作废由 EnsureAutoPlaySession(每次 LoadVideoAsync 开头)显式判定。
        nameof(_autoPlaySessionActive), nameof(_autoPlayOriginBvid), nameof(_autoPlayExpectedBvid),
        nameof(_autoPlayVideoChainBvid), nameof(_autoPlayVideoCursor), nameof(_autoPlayCountdown),
        // 下面三个是引用类型(自检本来不审), 登记在这里是把"跨片保持"的语义固化下来:
        //   _autoPlayPending 只在倒计时中存在(换片时由 CancelAutoPlayCountdown 收掉);
        //   两个链则要活整场会话。
        nameof(_autoPlayPending), nameof(_autoPlaySeasonChain), nameof(_autoPlayVideoChain),
        // 「播放全部」(2026-12-06): 外部指定队列的会话标记与待装配队列, 同样要活整场会话。
        nameof(_autoPlayForcedQueue), nameof(_pendingExternalQueue),
        // 「播放顺序」面板(2026-12-06): 清单与展开态同样属于整场播放全部会话, 换片必须保持
        // (清它的唯一入口是 EndPlayOrderSessionUi, 不在 ResetAutoPlaySession 里清 ——
        //  后者在装配待队列时也会被调用, 那时不能抹掉刚建好的清单)。
        nameof(_playOrderItems), nameof(_playAllOpen),
        // 番剧选集表(2026-11-19): 同一季连播几集都用它, 换片绝不能清 ——
        //   清了第二集就变成"普通视频", 选集面板与连播链一起消失。
        nameof(_bangumi),
        nameof(_isFillWindow),       // 「铺满窗口」是窗口级的显示模式(同 _isFullscreen), 换片不该把它弹回去
        nameof(_isInfoAutoCollapsed), // 窄窗自动收栏同样是窗口级布局状态, 换片保持
        nameof(_isInfoExpand),       // 「详情栏展开」同理: 窗口级显示模式, 连看几集时用户就是只想看评论/简介
        nameof(_infoExpandApplied),  // ApplyInfoPanelState 上一次套用的展开态(纯 UI 比对缓存, 换片会重算)
        nameof(_isMiniWindow),       // 「小窗」同理: 窗口级的显示模式, 换片/连播下一集仍留在小窗里
        // 小窗拖动期间持有 timeBeginPeriod(1): 窗口级瞬时态,**必须跨片保持** ——
        //   换片时清成 false 会让 timeEndPeriod(1) 永远不被调用(精度被钉在 1ms)。
        //   真正还回去的地点是 StopMiniWindowDrag 与 OnClosed。
        nameof(_miniDragPeriodHeld),
        // 「窗口置顶」(2026-12-05): 窗口级显示模式(同 _isFillWindow) —— 用户点了置顶连看几集,
        //   换片不该把它弹回去。★ 不落盘, 只活在本次窗口里(用户明确要求)。
        nameof(_alwaysOnTop),
        nameof(_commentSort),        // 评论排序是用户看评论的习惯(同 _seasonOpen): 选过一次就一直是那个顺序
        nameof(_isListenMode),       // 「听视频」是窗口级的播放模式(同 _isFullscreen): 换片不该把它弹回视频
        // hover 预览锁是"上一次操作的瞬时反馈"(750ms 自己过期, 与片源无关), 不属于任何一片
        nameof(_actionHoverLockUntil),
        // ---- 2026-10-12 补登记: 以下 8 个都是**窗口级**的瞬态/订阅标记, 换片不该清 ----
        //
        // ★★ 为什么它们不属于"每片状态": 自检只问"这个字段换片时该不该清", 而答案可以是
        //   "不该"—— 登记在这里就是把这个答案固化下来, 免得后人看到 errors.txt 又去
        //   ResetForNewMedia 里补一堆实际不需要的重置代码(那反而会引入新 bug)。
        //
        // 关闭流程标记(见字段声明处的说明): 窗口生命周期, 与片源无关
        nameof(_closing),
        // 睡眠定时(2026-12-19): 窗口级计时器/在途闸, 跨片/跨听视频保持。
        nameof(_sleepTimer), nameof(_sleepUiTimer), nameof(_sleepPausing),
        // 评论恢复请求的合并闸(+ 合并进来的 forceLayout): 描述的是"已排进 Dispatcher 的
        //   一次回调", 与片源无关 —— 回调自己会复位, 换片时清它反而会把正在排的那次丢掉。
        nameof(_restoreScheduled), nameof(_restoreForceLayout), nameof(_restoreRetryScheduled),
        // 手势"这一下是否由 Down 起步"的标记(左键/右键各一份): 它们描述的是**当前这一次点击**,
        //   窗口关闭/换片时鼠标多半早已抬起, 留着初值 false 即可;
        //   真按住不放时换片本来就是不可能的操作, 清了也没有可观察差异。
        nameof(_videoGestureActive), nameof(_rightGestureActive),
        nameof(_danmakuClockAttached),
        // 弹幕时钟的三个量: 靠 _engine.TimeChanged(约 4Hz)自动校准 —— 换片后新片一开播,
        //   下一次 TimeChanged 就把 _dmClockMedia 推到新片时间, 260ms 内自然收敛。
        //   ★ 特意**不**在 ResetForNewMedia 里清: 那会与 CalibrateDanmakuClock 抢写,
        //     而后者才是权威来源(2026-11-11 为修"暂停回跳"刚把权威收敛到它)。
        nameof(_dmClockMedia), nameof(_dmClockStamp), nameof(_dmClockRunning),
        // ---- 2026-10-30 补登记: 起播优化新增的三个窗口级瞬态 ----
        // 加载链代次与闸门: 换片时**故意不清** —— 新一次加载会自己 ++_loadGen 让旧的作废;
        //   清成 0 反而可能让旧任务的代次与新任务撞上。闸门由 LoadVideoAsync 的 finally 收敛。
        nameof(_loadGen), nameof(_loadRunning),
        // 本地文件章节的读取代次(2026-11-28): 同 _loadGen —— 窗口级单调计数, 换片不清;
        //   每次打开本地文件自己 ++, 后台读盘回来时用它判断"用户是不是已经换片了"。
        nameof(_localChapterGen),
        // 已应用默认标签的稿件(2026-12-06): 同一稿件切分P也走 ResetForNewMedia,
        //   保留这个标记才不会再次套上默认标签把用户手选的标签顶掉。
        nameof(_infoTabBvid),
        // 信息栏滚动保持的代次(2026-12-06): 同 _loadGen —— 窗口级单调计数, 换片不清;
        //   每次开始新的恢复自己 ++, 让还挂在 Dispatcher 队列里的旧恢复回调作废。
        nameof(_infoScrollRestoreGeneration),
        // Media input 代次(2026-11-19): 窗口级**单调**计数, 换片不清 —— 它的语义正是
        // "换片要作废旧事件", 清回同一个值反而会让旧事件重新撞上。
        nameof(_mediaEpoch),
        // 首帧计时器(引用类型, 自检本来也不审, 这里登记只是表明它是窗口级瞬态)
        nameof(_playWatch),
        // 弹幕滑杆的回灌闸门(2026-10-30): 构造期间必须保持 true 挡住 XAML 初始 Value 的写回;
        //   换片不该碰它 —— 它是窗口级初始化状态, 不是"这一片"的弹幕设置。
        nameof(_syncingDanmakuLook),
        // 评论输入面板的展开态(2026-11-01): 窗口级 UI 瞬态 ——
        //   用户开着面板换片是常态(草稿都不清, 面板更不能收), 保持原样即可。
        nameof(_composerOpen),
        // 输入框的"展开高度"态(2026-11-01): 同样是窗口级 UI 偏好 ——
        //   用户展开了写长文, 换片/收面板再回来不该被打回 66px。发成功才归位(见 PostCommentAsync)。
        nameof(_composerExpanded),
        // ---- 2026-11-12 补登记 ----
        // 评论限流冷却是 **IP 级**的(见 Comments.cs 的说明): 换一个视频照样被拦,
        // 所以必须跨片保持 —— 清了会让用户"换个视频又立刻撞一轮限流"。
        nameof(_commentCooldownUntilUtc), nameof(_commentCooldownSeconds),
        // ---- 2026-11-20 补登记: 以下 6 个都是**窗口级**的瞬态/闸门/代次, 换片不该清 ----
        //
        // 「听视频」的切换闸: 它是 async 停流期间的防重入标记, 由自己的 finally 收尾。
        //   换片时若清成 false, 那条在途链回来仍会按 loadGen 自行作废; 清了反而多一个
        //   "闸门被外力打开"的窗口, 让第二次点击另起一条链。
        nameof(_listenSwitching),
        // 上/下一个视频(2026-11-25)的换片闸: 与 _listenSwitching 同类 —— async 停流期间的
        //   防重入标记, 由自己的 finally 收尾。★ 特别注意**不能清**: ResetForNewMedia 正是在
        //   这个闸门里面调用的, 清成 false 等于把闸门打开, 第二次点箭头会另起一条加载链。
        nameof(_switchingHistory),
        // 「播放页」按钮的状态广播缓存: 它记的是"上一次通知出去的值", 换片时新片一开播
        //   就会由 UpdatePlayButton 重新收敛(暂停/停止 → 播放必有一次变化), 不需要清。
        nameof(_reportedIsPlaying),
        // 字幕导出已有当前轨快照, 可能跨片保存。防重入闸由导出自己的 finally 收尾。
        nameof(_subtitleExporting),
        // 点弹幕空降时间点的时刻(TickCount64): 只用于"600ms 内别让激活点击补偿
        //   再补一次播放/暂停"。跨片保留无害 —— 它自带 600ms 时间窗, 换片时早就过期了。
        nameof(_danmakuSeekHandledAt),
        // 合集订阅: 查询代次与在途闸都属于"这一片"的合集。
        // (_seasonSubscribed 是可空布尔, 自检只审非空值类型与 string; 已由 ResetSeasonSubscribeForNewMedia 清。)
        nameof(_seasonSubscribeGen), nameof(_seasonSubscribeBusy),
        // ★ _seasonSubscribed 是可空布尔, 但本仓的自检正则把 bool? 也算进值类型字段,
        //   所以同样要登记; 它的实际清理由 ResetSeasonSubscribeForNewMedia 做(置回 null)。
        nameof(_seasonSubscribed),
        // 背景材质的三个 resize 闸(见 VideoArea.cs): 全部挂在**窗口尺寸**上, 与片源无关。
        //   _backdropSuspendQueued 是"已排一次延迟停材质"的合并标记(回调自己复位);
        //   _backdropResizeArmed 是"首次定位已结束"的一次性闸门(只在 OnLoaded 后置 true);
        //   _modalResizeInProgress 跟踪 WM_ENTERSIZEMOVE/EXITSIZEMOVE 的模态循环 ——
        //   换片时若正好在拖窗口, 清掉它会让 SuspendBackdropForResize 改走"尺寸静止恢复"分支。
        nameof(_backdropSuspendQueued), nameof(_backdropResizeArmed), nameof(_modalResizeInProgress),
        // 直播连接代次(单调递增, 用来作废还挂在 await 里的旧重连任务 —— 与 _mediaEpoch/_loadGen 同理, 不能清)。
        nameof(_liveConnectionGen),
        // ---- 2026-11-21 章节 ----
        // 控制栏的窄窗形态: 挂在**视频区宽度**上, 与片源无关, 换片不该把它弹回宽窗形态
        //   (否则换一条视频的瞬间胶囊会先撑开再收起, 闪一下)。
        nameof(_chaptersCompact),
        // 填充章节弹层时抑制 SelectionChanged: 与 _fillingSpeedMenu 同款纯 UI 瞬时闸,
        //   由 FillChapterMenu 的 finally 收尾, 与片源无关。
        nameof(_fillingChapterMenu),

        // ---- 2026-12-07 补登记(15 个: 11 跨片 / 4 每片) ----
        //
        // 这一批是历史上"新增字段没归类"攒下来的。逐个核过实现后分成两类, 归类理由写在这里,
        // 以后看到别的字段时照这几条判即可。
        //
        // ① 窗口/手势/闸门态 —— 与片源无关, 清了反而打开闸门或让布局弹一下。
        //    信息栏重入闸: ApplyInfoPanelState 内部置 true / finally 复位, 调用外恒为 false。
        nameof(_applyingInfoPanel),
        //    拖边缘临时放宽窗口下限: 只在 WM_ENTERSIZEMOVE 的模态循环里为 true,
        //    松手由 OnModalMoveResizeEnded 复位; 换片不可能发生在这个模态循环中途。
        nameof(_edgeResizeMinWidthRelaxed),
        //    收藏夹缓存的 aid 键: 缓存本身就是"按 aid 索引"的(见 RefreshFavStateAsync),
        //    换了视频 aid 不同就自动重查, 不需要清; 账号切换由 InvalidateFavFolderCache 清。
        nameof(_favFoldersAid),
        //    窄窗自适应的排队闸与排队参数: 与 _chaptersCompact / _isInfoAutoCollapsed 同一类,
        //    全部挂在窗口宽度上; 闸门由自己的 Loaded 回调复位, 宽度参数每次排队都覆写。
        nameof(_responsiveQueued), nameof(_queuedWidth), nameof(_queuedWidthShrinking),
        //    控制栏上一档形态: 同上, 宽度派生。清成 false 会让换片后首次布局**重播一次**
        //    收起动画(宽度值本身已经正确, 纯闪一下), 所以保持。
        nameof(_controlBarWasCompact), nameof(_controlBarWasMicro),
        //    弹幕重绘的墙钟节流锚点: 用的是整窗唯一那只 _dmWatch(不随片重置),
        //    与片源无关; 清了只会让下一次 Rendering 无条件多画一帧。
        nameof(_dmLastRenderWallMs),
        //    拆机闸: Interlocked.Exchange 一次性置位, **清它就是允许二次 Dispose**。
        nameof(_teardownStarted),
        //    窗口最大化记忆: 关窗时落盘为用户偏好, 与片源无关。
        nameof(_windowWasMaximized),
        //    进全屏前是否常规最大化(2026-12-15): 窗口级显示态, 全屏里连播下一集也要保持 ——
        //    退出全屏靠它决定回最大化还是回普通窗口(见 ApplyFullscreenLayout)。
        nameof(_fullscreenReturnMaximized),
        //    "上次是最大化"的待兑现标记(2026-12-15): 构造期置位、SourceInitialized 里兑现,
        //    窗口生命周期内只会有一次, 与片源无关。
        nameof(_restoreMaximizedPending),
    };

    /// <summary>
    /// 换片重置覆盖度自检: 找出既没登记为"每片状态"、也没登记为"跨片保持"的字段。
    ///
    /// 新增 <c>private bool/int/long/double/string</c> 字段却忘了在上面两张表里登记时,
    /// 它会出现在 errors.txt 里 —— 这是"漏清字段"唯一能被自动发现的入口。
    ///
    /// 只在 DEBUG 下编译进调用点(<see cref="ConditionalAttribute"/>), Release 零开销。
    /// 定时器字段不在审计范围内(它们由 <see cref="StopAllTimers"/> 自动处理)。
    /// </summary>
    [Conditional("DEBUG")]
    private static void VerifyResetCoverage()
    {
        var known = new HashSet<string>(
            PerMediaStateFields.Concat(PersistentFields), StringComparer.Ordinal);

        var unlisted = StateFieldNames()
            .Where(n => !known.Contains(n))
            .ToList();

        if (unlisted.Count == 0) return;

        App.ReportError(new InvalidOperationException(
            "[PlayerWindow] 以下字段未登记到 PerMediaStateFields(每片需清)或 PersistentFields(跨片保持): "
            + string.Join(", ", unlisted)
            + " —— 换片时它会保留上一条视频的残留。请归类后补进对应清单。"));
    }

    /// <summary>
    /// XAML 编译器自动生成、但**不带任何特性标记**的字段名 —— 必须显式排除。
    ///
    /// ★★ 为什么不能靠特性过滤(2026-10-12 实测):
    ///   `PlayerWindow.g.cs` 生成的 `private bool _contentLoaded;` 是 `InitializeComponent()`
    ///   的防重入标记。它与手写字段同属一个部分类, 所以 `DeclaredOnly` 拦不住;
    ///   类型正好是 bool, 于是被自检当成"漏登记的状态字段"—— errors.txt 里因此刷了 **397 条**
    ///   (同一句话每打开一个视频报一次, 日志涨到 797KB)。
    ///   而它**既没有 `CompilerGeneratedAttribute` 也没有 `GeneratedCodeAttribute`**
    ///   (只有相邻的 `InitializeComponent` 方法带 GeneratedCode, 字段本身光秃秃),
    ///   类上同样没有标记 ⇒ 反射层面没有任何判据能区分它与手写字段。
    ///   (试过按 CompilerGenerated 过滤, 探针实测生成字段数为 0, 那条路走不通。)
    /// ⇒ 只能按名字排除。这个名字由 XAML 编译器固定生成, 全项目唯一, 不会与业务字段撞。
    /// </summary>
    private static readonly HashSet<string> XamlGeneratedFieldNames = new(StringComparer.Ordinal)
    {
        "_contentLoaded",
    };

    /// <summary>取本类里所有"简单状态"字段名(值类型 + string, 不含 UI 元素/集合/定时器/服务引用)</summary>
    private static IEnumerable<string> StateFieldNames()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        return typeof(PlayerWindow).GetFields(flags)
            // ★★ XAML 编译器生成的字段必须排除(2026-10-12, errors.txt 里刷了 381 次的那条),
            //   原因与为什么只能按名字排除, 见 XamlGeneratedFieldNames 的注释。
            .Where(f => !XamlGeneratedFieldNames.Contains(f.Name))
            .Where(f => !typeof(DispatcherTimer).IsAssignableFrom(f.FieldType))
            .Where(f => f.FieldType.IsPrimitive || f.FieldType == typeof(string)
                        || f.FieldType.IsEnum
                        || f.FieldType == typeof(decimal) || f.FieldType == typeof(DateTime))
            .Select(f => f.Name);
    }

}

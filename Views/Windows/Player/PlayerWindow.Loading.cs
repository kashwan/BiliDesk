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
/// 播放页的加载编排：PlayVideo / PlayMedia / LoadVideoAsync / 短视频本地合流 / 加载遮罩。
///
/// ★ 2026-12-06: 原先 2264 行，混着简介折叠、视频标签、相关视频、直播、本地文件、
///   换片重置、加载流程、遮罩八件事。现已拆出 Detail / Live / LocalFile / Reset 四个分部，
///   本文件只保留"从入口到出画面"这条主链路。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    /// <summary>
    /// 是否正在关闭(窗口已隐藏, 但原生资源拆解尚未完成)。
    /// PlayerService 必须据此判断"不能复用" —— 否则复用到的窗口会在拆解结束时被 Close(),
    /// 表现为"点了视频又立刻自动退出"。
    /// </summary>
    public bool IsClosing => _closing;

    /// <summary>
    /// 当前是否真的在出声/走画面。
    /// ★ 只给"播放页入口"那类**低频** UI 用(30fps 的声波定时器本来就在读它),
    ///   不要塞进逐帧路径 —— 每次读都会碰一次 LibVLC 原生对象。
    /// </summary>
    public bool IsPlaying
    {
        get
        {
            if (_closing) return false;
            try { return _engine?.IsPlaying == true; }
            catch { return false; }   // 拆解途中原生对象可能已失效
        }
    }

    /// <summary>
    /// 播放/暂停/播完状态变化。由 <see cref="UpdatePlayButton"/> 统一触发(那里本来就负责读 IsPlaying),
    /// 关闭时再补一次, 让主窗口的「播放页」按钮立刻收起。
    /// </summary>
    public event Action? PlaybackStateChanged;

    private bool _reportedIsPlaying;

    /// <summary>
    /// 待定位的评论(消息页「点击回复 → 在播放器里定位到这条评论」用, 2026-12-04)。
    /// 0 = 没有待定位目标。换片时由 <see cref="ResetForNewMedia"/> 之后显式设置。
    /// </summary>
    private long _pendingFocusRpid;
    private long _pendingFocusRootRpid;

    /// <summary>
    /// 待定位的分P 序号(链接带 <c>?p=N</c> 时由 <see cref="PlayVideo"/> 写入, 2026-12-13)。
    /// 0 = 没有指定。分P 的 cid 要等详情回来才知道, 所以这里只存序号,
    /// 由 <see cref="LoadVideoAsync"/> 在拿到 pages 之后换算成 cid。
    /// ★ 属于"这一片": <see cref="ResetForNewMedia"/> 清零, PlayVideoCore 在它之后重新写入。
    /// </summary>
    private int _pendingPage;

    /// <summary>
    /// 已应用默认标签的稿件(2026-12-06)。切分P或重试仍在同一稿件, 保留用户手选的标签。
    /// 空串 = 还没有应用过任何默认标签(直播/本地文件也会清回空串)。
    /// </summary>
    private string _infoTabBvid = "";

    /// <summary>
    /// 把"当前是否在播放"通知出去, 值没变就什么都不做。
    /// ★ 必须在 UI 线程调用 —— 所有调用点(Playing/Paused/EndReached 的派发体、OnClosing)
    ///   都已经在 UI 线程, 订阅方(PlayerFab)可以直接更新控件。
    /// </summary>
    private void NotifyPlaybackStateChanged()
    {
        var playing = IsPlaying;
        if (playing == _reportedIsPlaying) return;
        _reportedIsPlaying = playing;
        PlaybackStateChanged?.Invoke();
    }

    /// <summary>
    /// 切换视频(用于 PlayerService 复用窗口场景): 停止当前播放, 加载新 bvid。
    ///
    /// ★ <paramref name="bangumi"/>: 番剧选集页带进来的整季分集表(2026-11-19)。
    ///   传 null = 普通视频 ⇒ 清掉上一个番剧的选集上下文(点相关视频/卡片时都走这里)。
    /// ★ 上下文必须在 ResetForNewMedia **之前**写好: 那个方法负责清每片状态,
    ///   而这份选集表是**跨片保持**的(同一季连播几集都用它)。
    /// </summary>
    /// <param name="page">
    /// 要播的分P 序号(1 起; 0 = 第一个 P)。链接带 <c>?p=N</c> 时由
    /// <see cref="Services.BiliMediaRouter"/> 传进来 —— 具体 cid 要等详情回来才知道,
    /// 所以这里只记下序号, 由 <see cref="LoadVideoAsync"/> 解析。
    /// </param>
    public void PlayVideo(string bvid, BangumiPlaylist? bangumi = null, int page = 0)
        => PlayVideoCore(bvid, bangumi, 0, 0, page);

    /// <summary>
    /// 播放视频并定位到某条评论(消息页卡片点「回复」时调用)。
    /// 复用窗口时也生效: 若本来就是这条视频在播, 不重新加载, 直接跳到评论区定位。
    /// </summary>
    public void PlayVideoAndFocusComment(string bvid, long commentRpid, long rootRpid)
    {
        if (_closing || string.IsNullOrEmpty(bvid)) return;
        // 同一条视频正在播: 不必重载, 直接定位(否则会把正在看的位置冲掉)
        if (bvid == _currentBvid && _engine.IsPlaying)
        {
            _pendingFocusRpid = commentRpid;
            _pendingFocusRootRpid = rootRpid;
            // 确保评论页在、且评论已加载(不然根评论定位没有列表可用)
            if (TabComments != null && TabComments.IsChecked != true)
                TabComments.IsChecked = true;
            else if (!_commentsLoaded)
                _ = LoadCommentsAsync();
            _ = FocusPendingCommentAfterVideoReadyAsync();
            return;
        }
        PlayVideoCore(bvid, null, commentRpid, rootRpid);
    }

    /// <summary>
    /// <see cref="PlayVideo"/> / <see cref="PlayVideoAndFocusComment"/> 的共同实现。
    /// ★ 聚焦目标必须在 <see cref="ResetForNewMedia"/> **之后**写: 那个方法会把每片状态清空。
    /// </summary>
    private void PlayVideoCore(string bvid, BangumiPlaylist? bangumi,
        long focusRpid, long focusRootRpid, int page = 0)
    {
        if (_closing || string.IsNullOrEmpty(bvid)) return;
        if (bvid == _currentBvid && _engine.IsPlaying)
        {
            // 同一条视频已经在播: 带 ?p=N 且目标 P 与当前不同才换段, 否则什么都不用做
            // (重载会把正在看的位置冲掉)。
            if (page > 0)
            {
                foreach (var p in _pages)
                {
                    if (p.Page != page) continue;
                    if (p.Cid != _currentCid) _ = SwitchToPageAsync(p);
                    return;
                }
                // 分P 列表还没加载出来: 退回重载, 由 LoadVideoAsync 按 _pendingPage 解析
            }
            else
            {
                return;
            }
        }
        // 普通换片: 丢弃可能残留的「播放全部」待装配队列, 并结束上一次播放全部会话(2026-12-06)。
        ResetAutoPlaySession();
        EndPlayOrderSessionUi();
        try { _engine.Stop(); } catch { }
        _currentBvid = bvid;
        _isLocalPlayback = false;
        _isLive = false;
        // ★ 诊断: 记下"正在放哪一路" —— 冻结现场的快照里要有它
        //   (见 Services/DiagnosticsState)。
        DiagnosticsState.Set("播放中视频", bvid);
        DiagnosticsState.Note($"开始播放 {bvid}");
        SetBangumiPlaylist(bangumi);
        ResetForNewMedia();
        _pendingFocusRpid = focusRpid;
        _pendingFocusRootRpid = focusRootRpid;
        _pendingPage = page > 0 ? page : 0;
        _ = LoadVideoAsync();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // ★ 软件缩放(issue #161): 倍率一变, 信息栏列宽与窗口下限都要跟着重算。
        //   订阅放在这里(而不是构造函数)才能保证**晚于**基类的订阅: 基类 FluentWindow 在
        //   SourceInitialized 里订阅同一事件、只负责重施 LayoutTransform; 先变换、后列宽,
        //   中间那一拍不会用"新列宽 + 旧变换"排出错误布局。
        //   ★ 先 -= 再 +=: 防御性写法, 窗口若被复用再次触发 Loaded 也不会重复订阅。
        Svc.Settings.LayoutChanged -= OnLayoutChangedForInfoPanel;
        Svc.Settings.LayoutChanged += OnLayoutChangedForInfoPanel;
        // ★ 2026-12-06: 别无条件抢回「简介」—— 打开视频时按设置默认选中评论的路径
        //   会在 LoadVideoAsync 里把 TabComments 选中, 这里再点一下简介就等于把设置废了。
        if (TabIntro != null && TabComments?.IsChecked != true) TabIntro.IsChecked = true;
        UpdateButtonState();
        // 窗口是复用的: 按当前状态(铺满/常规)同步一次信息栏与窗口最小尺寸
        ApplyInfoPanelState();
        // 窗口大小/位置记忆: 按记忆位置做一次"实体化后的二次定位", 再采一份常规几何。
        // ★ 旧实现这里直接读 Left/Top 记下 —— 而 Show() 之前的定位在 PerMonitorV2/高缩放下
        //   可能是偏的(第二次打开跑到左上角), 记下来就等于把错误位置固化成"记忆"。
        //   现在的顺序: 二次定位(可能含一次 SetWindowPos 校正) → 采快照 → 进稳定期补采。
        ReapplyRememberedPlacementAfterRealized();
        CaptureNormalPlacement();
        BeginPlacementTransition();
        // ★ 2026-11-16: 首次布局/二次定位都跑完后, 才把 SizeChanged 当成"用户改窗口大小"。
        //   在这之前停材质会让打开播放器时材质闪一下(见 _backdropResizeArmed 的说明)。
        //   ★ 放在 await LoadVideoAsync() **之前**: 加载慢的时候用户也可能拖窗口。
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background,
            new Action(() => _backdropResizeArmed = true));
        // 「铺满窗口」按钮的字形初值: XAML 里写的是"进入前"那个字形(E9A6), 这里按实际状态
        // 再同步一次 —— 窗口是复用的, 复用到一个"上次已铺满"的窗口时不能显示成未铺满。
        UpdateFillWindowButton();
        // 「详情栏展开」把手同理(2026-11-28): 复用到"上次已展开"的窗口时箭头要朝右。
        UpdateInfoExpandButton();
        // 「窗口置顶」图钉同理(2026-12-05): 复用到"上次已置顶"的窗口时要把图钉点亮,
        // 并把实际 Topmost 再套一次(状态是窗口级的, 换片不清)。
        UpdateAlwaysOnTopButton();
        ApplyTopmost();
        // 顶栏「播放器主题」太阳/月亮: 复用到"上次是深色播放器主题"的窗口时, XAML 初值要换成月亮。
        UpdatePlayerThemeButton();
        // ★ 这条路径(带 bvid 直接 new 出窗口)**不走 ResetForNewMedia**(与 ApplyPreferredQuality
        //   当年踩的是同一个坑), 所以「听视频」按钮的可用性也要在这里同步一次。
        //   位置在 LoadVideoAsync **之前**: UpdateListenButtonState 依赖 _isLive/_isLocalPlayback,
        //   而这两个标志由调用方在构造后、Show 前就已设好。
        UpdateListenButtonState();
        // 聆听态是跨窗口复用的窗口级模式: 复用一个"上次停在聆听态"的窗口时,
        // 顶栏按钮与遮罩都要还原成聆听态(否则按钮说"听视频"、实际播的是音轨)
        if (_isListenMode) ApplyListenMode(true);
        // 上/下一个视频(2026-11-25): 历史是进程级的, 新窗口一打开就按现有的栈摆好箭头状态
        // (随后的 LoadVideoAsync 会再记一次账并刷新)。
        UpdateHistoryButtons();
        // 覆盖层窗口(VideoView 的 OverlayWindow)这时才建出来 —— 把键盘处理也挂上去,
        // 否则点过一次视频/控制栏之后快捷键就全哑了(见 HookOverlayKeyboard 的说明)
        HookOverlayKeyboard();
        // mpv 覆盖层建好后按 OverlaySuppressed 补同步(详情栏展开时保持隐藏)。
        VideoView.RefreshOverlayBounds();
        // 最小原生钩子: 拖边缘进入 WindowChrome 缩放循环前放宽窗口下限。
        HookNonClientResize();
        // ★ 不重复启动: 新窗口第一次打开时 PlayerService 已经先调过 PlayVideo(→LoadVideoAsync),
        //   Loaded 事件随后才到。没有这个闸门就会跑两遍详情/取流/测速, 甚至
        //   "先远端起播、下完再切本地"二次重启(2026-10-30 起播慢的隐藏原因之一)。
        if (!_loadRunning && !string.IsNullOrEmpty(_currentBvid)) await LoadVideoAsync();
    }

    // ------------------------------------------------------------ 加载流程

    /// <summary>
    /// 拉详情 → 取流 → 播放。
    ///
    /// ★ <paramref name="cid"/>: 指定要播的**分P**。0 = 走默认(pages[0])。
    ///   分P 是同一个 bvid 切成几段, 换段只换 cid(见 SwitchToPageAsync),
    ///   所以这里用参数传, 不去改 _currentBvid —— 改了会把弹幕/历史/三连的归属整个搞错。
    /// </summary>
    private async Task LoadVideoAsync(long cid = 0)
    {
        if (string.IsNullOrEmpty(_currentBvid)) return;

        // ★ 自动连播(2026-11-19): 先判"这次换片是连播自己接上的, 还是用户手动换的"。
        //   手动换 ⇒ 旧队列作废重开。必须放在这里(加载最开头): 后面 ApplySeason 要据此建连播链。
        EnsureAutoPlaySession();

        // ★ 每次进入都取一个新代次: 上一次在飞的加载(点了另一条视频/另一个分P)立刻作废。
        //   没有这一道时, 连点两张卡片会跑两条完整的加载链, 后回来的那条会把画面/标题盖掉。
        var gen = ++_loadGen;
        _loadRunning = true;
        // ★ 默认标签(2026-12-06): 只在"换了稿件"时套一次 —— 同一稿件切分P / 重试
        //   都走这条加载链, 每次都重套会把用户手选的标签顶掉。
        if (_infoTabBvid != _currentBvid)
        {
            _infoTabBvid = _currentBvid;
            var tab = Svc.Settings.OpenVideoOnComments ? TabComments : TabIntro;
            if (tab != null) tab.IsChecked = true;
        }
        var sw = Stopwatch.StartNew();
        long tDetail = 0, tPlayUrl = 0, tRemux = 0;

        ShowLoading("正在获取视频信息…");
        FailOverlay.Visibility = Visibility.Collapsed;
        // 换片先把标签收掉: 新视频的 tag 要等接口回来, 不能停在上一片上面
        ClearVideoTags();
        try
        {
            var (detailOk, detailErr, detail) = await Svc.Api.GetVideoAsync(_currentBvid);
            tDetail = sw.ElapsedMilliseconds;
            // 加载期间用户可能已经关掉窗口/换了片, 此时不能再碰任何 UI/原生对象
            if (_closing || gen != _loadGen) return;
            if (detail == null)
            {
                // 现在 err 会带真实原因(接口码/异常), 不用再写死一句猜测的话
                ShowFail(detailErr ?? "获取视频信息失败, 可能视频已删除或不可用");
                if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore(allowMoreRelated: false);
                return;
            }
            // ★ cid 优先级: 调用方指定的分P > pages[0]。
            //   合集换片那条路不传 cid(它是"换 bvid", 落回 pages[0] 与原行为完全一致),
            //   分P 换段那条路传具体 cid。
            //   2026-12-13: 链接带 ?p=N 时调用方只给得出序号, cid 在这里按 pages 换算。
            var resolvedCid = cid;
            if (resolvedCid <= 0 && _pendingPage > 0)
            {
                foreach (var page in detail.Pages)
                {
                    if (page.Page != _pendingPage) continue;
                    resolvedCid = page.Cid;
                    break;
                }
                // ★ 用完即清: 它只描述"这次打开要落在哪个 P"。留着的话, 用户之后手动
                //   切到别的 P 再触发一次重试(重试传 cid=0), 会被它拉回原来的 P。
                _pendingPage = 0;
            }
            _currentCid = resolvedCid > 0 ? resolvedCid : detail.Cid;
            _aid = detail.Aid;
            // 进度条悬停预览(2026-11-29): 与后面的取流**并行**去拉快照, 不 await、不挡起播;
            // 失败静默(没有预览而已)。用当前代次 gen, 换片后旧响应自动作废。
            _ = LoadVideoShotAsync(gen, ResolveShotAid(), _currentCid);
            _ownerMid = detail.OwnerMid;
            _ownerName = detail.Owner;
            UpdateUiFromDetail(detail);
            // 上/下一个视频(2026-11-25): 详情到手、cid 已确定 ⇒ 这一条**真的打开了**, 记进历史。
            // ★ 放在这里而不是方法开头: 详情取不到 / 视频已删这些失败分支不该进历史。
            NoteHistoryOpened(PlayerHistoryEntry.ForVideo(
                _currentBvid, _currentCid, detail.Title, _bangumi));
            // 标签: 与字幕/相关视频同款, 后台取, 不挡起播(失败静默, 见 LoadVideoTagsAsync)
            _ = LoadVideoTagsAsync(gen, _currentBvid);
            // 合集数据在详情里就已经解析好了(见 ApiClient.GetVideoAsync), 这里零额外请求。
            // 放在 UpdateUiFromDetail 之后: 它要用刚设好的 _currentCid/_aid 来定位"当前是第几集"。
            // ★ 番剧(PGC)的分集表不在 view 接口里, 由选集页带进来(见 BuildBangumiSeason);
            //   这里统一成"先问番剧、没有再吃 ugc_season"。
            ApplySeason(ResolveSeasonForCurrentVideo(detail.Season));
            // 分P 同理, 零额外请求。放在 ApplySeason 之后: 两者抢的是同一块信息栏, 后写的赢。
            ApplyPages(detail.Pages);
            // 「播放顺序」(2026-12-06): 刷新播放全部面板的高亮/文案与入口显隐。
            // 放在 ApplySeason/ApplyPages 之后: 它们会按"是否播放全部会话"决定合集/分P 入口的显隐。
            ApplyPlayOrderUi();

            if (_currentCid <= 0)
            {
                ShowFail("无法获取视频 cid, 播放中止");
                if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore(allowMoreRelated: false);
                return;
            }

            // 空降助手(2026-12-11): cid 已确定 ⇒ 并行去要社区片段。**不 await**、不挡起播 ——
            // 结果晚到也无所谓, 心跳会在播到片段时按正常时机跳(见 PlayerWindow.Sponsor.cs)。
            StartSponsorQuery();

            // ★ 评论标签可能在打开视频时按默认设置选中, 或从同稿件的上一分 P 保留下来。
            //   它已经处于选中态时 Checked 事件不会再触发, 新视频的评论就永远不加载 ——
            //   用户看到的就是"停在评论区、一片空白, 必须先点简介再点回来"(2026-10-30)。
            //   这里补一次(与取流并行, 不占起播时间)。
            PlayerLog.Write($"\n[Load] 详情就绪 aid={_aid} cid={_currentCid} tabComments={TabComments?.IsChecked}\n");
            if (_pendingFocusRpid > 0)
            {
                // 消息页「打开出处」带的定位目标: 确保切到评论页并做定位(评论列表/楼中楼)。
                // ★ 已经在评论 tab 时 Checked 不会再触发, 必须显式再拉一次 —— 否则新视频
                //   的评论根本没加载, 定位必然落空(用户看到的就是"没有高亮、要自己翻")。
                if (TabComments != null && TabComments.IsChecked != true)
                    TabComments.IsChecked = true;   // 触发 TabComments_Checked → LoadCommentsAsync
                else
                    _ = LoadCommentsAsync();
                _ = FocusPendingCommentAfterVideoReadyAsync();
            }
            else if (TabComments?.IsChecked == true)
            {
                _ = LoadCommentsAsync();
            }

            // ★ 播放器信息(字幕轨 + 章节)**同样并行发起**(2026-11-15 / 2026-11-21):
            //   用的是刚定下来的 cid, 且**不 await** —— 轨道列表/章节晚几秒到完全没关系
            //   (本来就该等画面出来), 绝不能挡在起播前面。
            //   传本代次 gen: 用户连点两个视频时, 慢的那个响应不能盖到新视频上。
            _ = LoadPlayerInfoAsync(gen);

            SetLoadingText("正在获取播放地址…");
            // 默认请求 1080P(qn=80), B 站会按登录态/大会员返回实际可用的清晰度
            var (playOk, playErr, main, backups, durMs, qualities, actualQn, audioUrl, remux,
                 lastPlayMs, lastPlayCid, _, _) =
                await Svc.Api.GetPlayUrlAsync(_currentBvid, _currentCid, _currentQn,
                    Svc.Settings.PreferredAudioTier, needFullQualityMenu: true);
            tPlayUrl = sw.ElapsedMilliseconds;
            if (_closing || gen != _loadGen) return;
            // 以前这里不判成败, 直接拿 main 往下走 —— 取不到地址时 main 是 null, 一路走到
            // BuildMedia(null) 才炸, 用户看到的是一句语焉不详的"打开失败"。
            // 现在把 API 层给的原因直接透出去(见 ApiClient.GetPlayUrlAsync 的说明)。
            if (!playOk && string.IsNullOrEmpty(main))
            {
                ShowFail(playErr ?? "获取播放地址失败, 请稍后重试");
                return;
            }
            _totalMs = durMs;
            UpdateTotalDurationText();
            // 章节通常比 playurl 先回来(它与字幕一起发, 不挡起播), 那时还不知道总时长,
            // 刻度画不出来。这里拿到 durMs 后补画一次(2026-11-21)。
            RenderChapterMarks();
            // ★ 菜单只增不减(2026-11-20): 与切档同一条规则 —— 本视频已经见过的档位
            //   不能被一次"只回了低档"的取流结果抹掉。换片时 ResetForNewMedia 已清空,
            //   所以这里不会把上一条视频的档位带过来。
            var mergedQualities = QualityMenuPolicy.Merge(_qualities, qualities);
            _qualities.Clear();
            _qualities.AddRange(mergedQualities);
            FillQualityMenu(actualQn);
            // 音质: 播放器不再提供切换入口(2026-11-14), 音轨偏好只在设置页选;
            // 取流时仍然把偏好带过去(见 GetPlayUrlAsync 的 PreferredAudioTier 参数)。

            // ---- 续播: 本机记录优先, 没有本机记录时用 playurl 返回的 B 站云端进度 ----
            // ★ 进度选择放在"取流成功"之后、起播之前: 这时 durMs 已知道, 可以过滤掉
            //   "太靠前"和"已经播到片尾"的无效进度。
            var resumePlan = Svc.PlaybackProgress.ChooseResume(
                _currentBvid, _currentCid, durMs, lastPlayMs, lastPlayCid, Svc.Settings.AutoResume);
            var resumeMs = resumePlan?.PosMs ?? 0;

            // ---- 极短片(≤60s / ≤8MB): 先合流成本地文件再播; 其余一律远端双流直接起播 ----
            // 顺序: 已缓存 -> 直接播本地; 没缓存 -> 2.5 秒内下完就播本地; 下不动 -> 回落远端 DASH。
            // ★ 2026-10-30: 阈值从"3 分钟 / 150MB"收到"1 分钟 / 8MB"。旧阈值下大多数
            //   短视频都要先整片下载, 起播被拖成 10~45 秒(用户报"加载慢/卡住")。
            //   实测 15.3MB 就要 3.6 秒, 所以 8MB 才是"等得起"的体量上限。
            //
            // ★ 只在播**第一个 P** 时才碰本地缓存(2026-10-11 加分P时补的):
            //   ShortVideoCache 的键只有 bvid, 不含 cid。多P 的短视频(每段都小于体积上限,
            //   比如一个视频切成几段 vlog)切到 P2 时会命中 P1 落盘的文件 —— 表现为
            //   "换了集还是上一段的内容"。长视频本来就超预算走不到这里,
            //   所以这个坑平时碰不到, 但短视频多P 一做分P 就会踩。
            //   与其给缓存 API 加 cid 参数(要动文件命名/清理/落盘三处), 不如认准"只缓存首 P"。
            //   ★ 2026-12-13: 改用解析后的 _currentCid 判定 —— 链接 ?p=2 时 cid 形参是 0,
            //     旧判据 `cid <= 0` 会把第 2 个 P 误当成首 P 去命中缓存。
            var isFirstPage = _currentCid == detail.Cid;
            var local = isFirstPage ? ShortVideoCache.TryGet(_currentBvid, actualQn) : null;
            if (local == null && isFirstPage && ShortVideoCache.WorthCaching(remux))
                local = await PrepareShortVideoAsync(remux!, actualQn);
            tRemux = sw.ElapsedMilliseconds;
            if (_closing || gen != _loadGen) return;

            string? url;
            string? playAudio;
            if (local != null)
            {
                url = local;
                playAudio = null;      // 本地合流是单文件源, 带 input-slave 等于给同一文件再挂一条音轨
            }
            else
            {
                url = main;
                if (string.IsNullOrEmpty(url) && backups.Count > 0) url = backups[0];
                playAudio = audioUrl;
            }
            if (string.IsNullOrEmpty(url))
            {
                ShowFail("无法获取播放地址(可能为大会员/付费视频), 请登录后重试");
                return;
            }

            SetLoadingText("正在缓冲视频…");

            // 记录要播放的 URL(诊断 + 重播时重建 Media 用)
            _lastPlayUrl = url;
            _lastAudioUrl = playAudio;
            // ★★★ 「听视频」存的必须是 **DASH 音轨地址(audioUrl)**, 不能存 playAudio。
            //   两者的区别正是"三分钟以下视频点听视频说没有音轨"的根因:
            //     短视频走**本地合流文件**那条路时 playAudio 是 null(单文件源不能挂 input-slave),
            //     但接口给的 DASH 音轨地址依然是好的、依然能单独播。
            //     以前这里写成 `= playAudio` ⇒ 短视频的 _listenAudioUrl 恒为 null ⇒
            //     点「听视频」直接报"这条视频没有可用的音轨"(2026-10-06 用户实测)。
            //   存 audioUrl 之后: 聆听态播纯音轨(省流量), 退出时用 _lastPlayUrl(本地文件)
            //   原样拼回 —— 两条路各用各的地址, 互不干扰。
            _listenAudioUrl = audioUrl;

            // ---- 播放地址保鲜(2026-11-14, issue #81) ----
            // B 站 playurl 签名实测只有约 2 小时有效期(URL 里的 deadline, Unix 秒),
            // 而"挂着听几个小时"必然跨过它。记下有效期与候选线路, 由进度心跳在到期前
            // 后台换一条新地址 —— 只换"将来重建用"的那一份, 当前在播的 input 一个字节不动。
            RememberPlayUrlFreshness(url, backups);
            _urlRefreshAttemptAt = 0;
            _playUrlRefreshedAt = 0;
            _errorRecoveryTried = false;
            _stallPolicy.Reset();
            PlayerLog.Write(
                $"\n[LoadVideo] bvid={_currentBvid} cid={_currentCid} qn={actualQn} url={url} audio={playAudio}\n");

            if (_closing || gen != _loadGen) return;

            // 起播耗时诊断: 每段都是**本段耗时**(不是累计), 与 [Playing] 的 first-frame 对齐看
            PlayerLog.Write(
                $"\n[Timing] bvid={_currentBvid} detail={tDetail}ms " +
                $"playurl={tPlayUrl - tDetail}ms remux={tRemux - tPlayUrl}ms " +
                $"toPlay={sw.ElapsedMilliseconds}ms " +
                $"source={(local != null ? "local" : "remote")} qn={actualQn} " +
                $"cdnWait=0\n");

            // B站 CDN 对 Referer 和 User-Agent 有校验, 通过 PlayerMedia 交给 mpv;
            // DASH 流音视频分离, 外部音轨由 FILE_LOADED 后的 audio-add 挂上。
            // ★ 「听视频」开着时(user 开着聆听态点了下一条视频)要直接起播**音轨单流** ——
            //   否则会先起视频流再被 EnterListenMode 切一次, 白拉一段视频数据、还多闪一次画面。
            //
            // ★★ 续播统一走 `_resumeAfterSwitchMs`(Playing 事件里设 Time + 看门狗);
            //   不再使用 Media 的 start 定位, 远端/本地两条路都适用。
            // ★★★ 2026-11-19(issue #93): 这里必须**无条件赋值**(而不是 `if (resumeMs > 0)`)。
            //   换片时若新片没有续播计划, 旧值会留在字段里, 被新片的 Playing 事件当成续播目标 ——
            //   轻则"播放记录对不上", 重则 seek 到新片长度之外 → 假 EOF → 「已播完」。
            // ★ 用接口时长先判一次"这个位置还值不值得续": 不然 Toast 会说"已从 xx 继续播放",
            //   实际 Playing 里又因为片尾/越界被跳过 —— 用户看到的位置与提示对不上。
            var resumeValid = resumePlan != null && resumeMs > 0 &&
                              ResumePolicy.IsResumable(resumeMs, durMs);
            _resumeAfterSwitchMs = resumeValid ? resumeMs : 0;
            _resumeIsSeekTarget = false;
            if (resumePlan != null)
                PlayerLog.Write(
                    $"[Resume] plan pos={resumeMs}ms source={resumePlan.Source} dur={durMs}ms " +
                    $"valid={resumeValid}\n");
            var started = false;
            if (_isListenMode && !string.IsNullOrEmpty(_listenAudioUrl))
            {
                _listenResumeMs = 0;
                ShowLoading("正在切换到听视频…");
                started = PlayMedia(BuildMedia(_listenAudioUrl!, null));
            }
            else
            {
                // ★ 聆听态开着但这一片**取不到独立音轨**(本地合流是单文件源): 退回整路播放,
                //   并把聆听态收掉 —— 否则遮罩会说"正在聆听"而实际在播视频, 自相矛盾。
                if (_isListenMode)
                {
                    _isListenMode = false;
                    ApplyListenMode(false);
                }
                started = PlayMedia(BuildMedia(url, playAudio));
            }
            if (started && resumeValid)
            {
                var prefix = resumePlan!.Source == ResumeSource.Cloud ? "已从 B 站进度 " : "已从上次进度 ";
                Svc.Toast.Show(prefix + FormatClock(TimeSpan.FromMilliseconds(resumeMs)) + " 继续播放");
            }
            UpdateListenButtonState();
            // 加载弹幕 + 查询点赞/关注/收藏状态(用于按钮状态切换)
            _ = LoadDanmakuAsync(_currentCid);
            _ = RefreshLikeStateAsync();
            _ = RefreshFollowStateAsync();
            _ = RefreshFavStateAsync();
            _ = RefreshWatchLaterStateAsync();
        }
        catch (Exception ex)
        {
            if (!_closing && gen == _loadGen)
            {
                ShowFail("加载失败: " + ex.Message);
                if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore(allowMoreRelated: false);
            }
        }
        finally
        {
            // ★ 只有"还是当前这一代"才有资格清闸门: 被新加载顶掉的旧任务清掉的话,
            //   闸门会在新任务还在飞的时候谎报空闲, OnLoaded 又会叠一条进来。
            if (gen == _loadGen) _loadRunning = false;
        }
    }

    /// <summary>
    /// 播一个 Media, 并**立刻释放我们自己那一份引用**。
    ///
    /// ★ 为什么必须释放: `MediaPlayer.Play(media)` 内部会 `set_media` —— 播放器**自己**已经
    ///   retain 了一份, 所以 Play 之后我们这份就可以放掉, 播放不受任何影响
    ///   (LibVLCSharp 官方示例就是 `using (var media = ...) mp.Play(media)`)。
    ///
    /// 反过来, 如果我们不释放, 这个 `libvlc_media_t` 就**永远**留着 —— 它握着解复用解析出来的
    /// 东西(本地 MP4 的样本表、网络流的 track / metadata), 而且全是**原生内存**,
    /// .NET 的 GC 一点都管不到。表现就是: 每看一个视频涨一块、关掉也不回落
    /// (2026-09-27 用户报的内存问题里就有这一份)。
    ///
    /// 之前 6 个播放点全都是 `_engine.Play(new Media(...))` 直接把 Media 丢掉, 一个都没释放。
    /// </summary>
    private bool PlayMedia(PlayerMedia media)
    {
        // ★ 冻结看门狗靠这个标记判断"卡在哪": 起播是用户点得最频繁的入口, 不能永远是"(未标记)"
        using var _op = DiagnosticsState.BeginUiOperation("起播");
        try
        {
            // ★ 2026-11-19(issue #88): 每次起一条新 input 都换代次。
            //   旧 input 排队中的 Playing/EndReached/TimeChanged 会因为这个比对失败被丢弃,
            //   不会再把"上一条播完了/上一条的时间"写到新片身上。
            _mediaEpoch++;
            // 新 input 的缓冲状态以它自己的 paused-for-cache 为准; 旧 input 的 true 不能沿用。
            _mpvBuffering = false;
            _mpvCachePercent = -1;
            _mpvCachePercentAt = 0;
            _seekCommandSeen = false;
            // 首帧计时只用于诊断日志: 每次起播(含切清晰度/重播/直播)都会重置。
            _playWatch = Stopwatch.StartNew();
            var ok = _engine.Play(media);
            if (!ok) _playWatch = null;   // 没播起来就别留一个永远等不到 Playing 的计时器
            return ok;
        }
        catch (Exception ex)
        {
            PlayerLog.Write($"[mpv] Play failed: {ex}\n");
            _playWatch = null;
            return false;
        }
    }

    /// <summary>
    /// 喂给 LibVLC 的 UA。B 站 CDN 会校验, 用浏览器 UA 最稳;
    /// 点播/直播/重播都必须带上同一份, 所以提出来共用。
    /// </summary>
    private const string PlayerUserAgent = HttpDefaults.UserAgent;

    /// <summary>
    /// 构造一次播放请求(引擎无关, 2026-11-22 mpv 迁移)。
    ///
    /// 与旧的 VLC 版本相比, 这里只保留**跨引擎有意义**的信息: 视频地址、DASH 音轨、
    /// 请求头、缓冲方案。VLC 专用的 input-slave / :demux=avformat / :start-time /
    /// :network-caching / :http-reconnect 全部删除 —— mpv 自己处理这些, 也没有对应的缺陷。
    /// ★ 起播位置**不在**这里: 续播目标要先用真实流长夹取/校验, 统一走 Playing 里的
    ///   `_resumeAfterSwitchMs` → 精确 seek(与切清晰度/重建同一条路)。
    ///
    /// ★ 本地路径直接作为 Url 传下去: mpv 的 loadfile 接受 Windows 路径, 不需要 Uri 包装
    ///   (旧代码用 FromPath 绕 UriFormatException, 这里连 Uri 都不建)。
    /// </summary>
    private PlayerMedia BuildMedia(string url, string? audioUrl)
    {
        // issue #67: 远端流的 URL 换成「本地回放缓存代理」（本地文件/直播不经过这里）。
        var mediaUrl = url;
        var mediaAudio = audioUrl;
        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !_isLive)
        {
            mediaUrl = TryRegisterPlayCacheUrl(url) ?? url;
            if (!string.IsNullOrEmpty(audioUrl) &&
                audioUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                mediaAudio = TryRegisterPlayCacheUrl(audioUrl) ?? audioUrl;
        }

        // 单文件源(本地 / durl 合流)没有外部音轨; 看门狗仍用这个判据决定要不要重建兜底
        var isListenAudio = _isListenMode &&
                            string.Equals(url, _listenAudioUrl, StringComparison.Ordinal);
        _isReliableSeekSource = string.IsNullOrEmpty(audioUrl) && !isListenAudio;

        var isShortVideo = _totalMs > 0 && _totalMs <= 60_000;
        var kind = isListenAudio ? BufferMediaKind.ListenAudio
                 : string.IsNullOrEmpty(audioUrl) ? BufferMediaKind.VodSingle
                 : BufferMediaKind.VodDash;
        var buffer = BufferPolicy.Resolve(kind, url, isShortVideo,
            Svc.Settings.NetworkCachingMs, Svc.Settings.AutoBufferPolicy);
        PlayerLog.Write($"[BufferPolicy] kind={kind} short={isShortVideo} " +
                         $"nc={buffer.NetworkCachingMs}ms forward={buffer.ForwardCacheSeconds:0.###}s " +
                         $"max={buffer.DemuxerMaxBytesMb}MiB back={buffer.DemuxerMaxBackBytesMb}MiB " +
                         $"auto={Svc.Settings.AutoBufferPolicy}\n");

        var mediaKind = _isLive ? PlayerMediaKind.Live
            : _isLocalPlayback ? PlayerMediaKind.LocalFile
            : string.IsNullOrEmpty(mediaAudio) ? PlayerMediaKind.VodSingle
            : PlayerMediaKind.VodDash;

        return new PlayerMedia
        {
            Kind = mediaKind,
            Url = mediaUrl,
            AudioUrl = mediaAudio,
            Referer = _isLive ? "https://live.bilibili.com/" + _liveRoomId : "https://www.bilibili.com/",
            UserAgent = PlayerUserAgent,
            Buffer = buffer,
        };
    }
    // ------------------------------------------------------------ 短视频本地合流(边播边下)

    /// <summary>后台合流任务。换片/切清晰度/关窗都要取消它 —— 否则会白下几十兆, 还可能把旧片写进新键</summary>
    private CancellationTokenSource? _remuxCts;

    /// <summary>
    /// 本会话里"下载超时过"的 bvid —— 不再为它尝试本地合流。
    ///
    /// ★ 为什么需要: 2.5 秒预算到点后回落到远端起播, 但**下一次再点开同一个视频**又会
    ///   从头等 2.5 秒。记下来之后, 本会话内直接流式起播, 用户不会再看到第二次转圈。
    ///   不持久化: 换网络/重启后值得重新试一次。
    /// </summary>
    private readonly HashSet<string> _remuxSlow = new(StringComparer.Ordinal);

    /// <summary>
    /// 合流任务的"代次"。换片/切清晰度都要作废上一次的在飞任务 ——
    /// 直接比字段(比如"cid 还一样吗")容易漏(切清晰度时 cid 是不变的), 用单调递增的代次最省心。
    /// </summary>
    private int _remuxGen;

    /// <summary>
    /// 加载代次。换片 / 换分P 只要再次进入 <see cref="LoadVideoAsync"/>, 代次就 +1 ——
    /// 上一次还在飞的加载回来时必须立刻作废, 否则会把旧视频的详情/地址/本地文件灌进新视频
    /// (表现是"换片后标题对了、画面还是上一条")。
    /// ★ 与 _remuxGen 同款, 但管的是**整条加载链**, 不只是合流任务。
    /// </summary>
    private int _loadGen;

    /// <summary>
    /// 是否有一次 LoadVideoAsync 正在飞。
    /// ★ 用来挡住 OnLoaded 的重复启动: 新窗口第一次打开时 PlayerService 先调 PlayVideo,
    ///   Loaded 事件随后才到 —— 没有这个闸门就会跑两遍详情/取流/测速, 甚至
    ///   "先远端起播、下完再切本地"二次重启(2026-10-30 起播慢的隐藏原因之一)。
    /// </summary>
    private bool _loadRunning;

    /// <summary>
    /// 本次 <see cref="PlayMedia"/> 到首帧(Playing)的计时器, 只用于 [Timing] 诊断日志。
    /// 打完即置空, 避免 seek 后重复的 Playing 事件把首帧耗时刷成无意义的数。
    /// </summary>
    private Stopwatch? _playWatch;

    /// <summary>
    /// 短视频: 下载两路并合流成本地文件, 期间在加载遮罩上显示进度。
    /// 返回合流好的本地路径; 失败 / 超时 / 被取消返回 null(调用方回落到远端 DASH)。
    ///
    /// 为什么是"下完再播"(用户 2026-09-25 选定):
    ///   前一版是"边播边下、就绪后换源"。换源那一下真机上暴露了两个问题 —— 跳转后画面花屏、
    ///   音轨不同步(根因见 DashRemuxer 里 mfhd 序列号那条)。下完再播从头到尾都是**同一个输入**,
    ///   没有换源这一步, 问题面小得多。
    ///
    /// ★ 2026-10-30 收窄: 只有"≤60 秒 且 ≤8MB"的极短片会走到这里, 且总预算 2.5 秒。
    ///   旧版对所有 ≤3 分钟的视频都先整片下载(45 秒上限), 起播被拖成 10~45 秒。
    ///
    /// 进度是"两路已下字节 / 按码率估算的总字节": 估算值来自接口的 bandwidth, 与实际有偏差,
    /// 所以到 100% 之后还可能要等一下合流(那步是纯内存拷贝, 很快)。
    /// </summary>
    private async Task<string?> PrepareShortVideoAsync(DashStreams spec, int qn)
    {
        // 本会话已经为它白等过 2.5 秒 ⇒ 直接流式起播, 不再重试。
        // ★ 必须放在创建 CTS / 清遮罩文案之前: 早退不该留下一个没人用的 CTS。
        var bvid = _currentBvid;  // 别在后台线程上读字段: 先取到本地变量
        if (_remuxSlow.Contains(bvid)) return null;

        CancelRemuxPrefetch();
        var cts = new CancellationTokenSource();
        _remuxCts = cts;
        var gen = _remuxGen;      // CancelRemuxPrefetch 里已经自增过, 这就是"本次任务"的代次

        SetLoadingText("正在准备高清播放…");
        try
        {
            // Progress<T> 在创建它的线程(UI 线程)上回调, 所以这里可以直接碰控件
            var progress = new Progress<double>(p =>
            {
                if (_closing || gen != _remuxGen) return;
                SetLoadingText(p > 0
                    ? $"正在下载高清视频 {p * 100:0}%"
                    : "正在准备高清播放…");
            });

            var result = await ShortVideoCache.PrepareAsync(bvid, qn, spec, cts.Token, progress);
            // 期间用户可能已经换片/切清晰度/关窗: 代次变了就丢掉这次结果
            if (_closing || gen != _remuxGen) return null;
            if (result.TimedOut) _remuxSlow.Add(bvid);
            if (result.Path == null) SetLoadingText("正在缓冲视频…");   // 合流没成 -> 走远端, 文案还原
            return result.Path;
        }
        finally
        {
            if (ReferenceEquals(_remuxCts, cts))
            {
                _remuxCts = null;
                cts.Dispose();
            }
        }
    }

    /// <summary>
    /// 取消正在进行的合流任务(换片 / 切清晰度 / 关窗都调它)。
    /// 用单调递增的代次作废在飞任务: 只比"cid 还是不是同一个"会漏 —— 切清晰度时 cid 不变。
    /// </summary>
    private void CancelRemuxPrefetch()
    {
        _remuxGen++;
        try { _remuxCts?.Cancel(); } catch { /* 已经结束 */ }
        _remuxCts?.Dispose();
        _remuxCts = null;
    }

    /// <summary>
    /// 当前分P 挂在标题后面的后缀, 如 <c>" - P12 S05E08 收获"</c>。
    /// 不是多P 视频、或当前 cid 在 pages 里定位不上, 都返回空串(标题一个字不动)。
    /// </summary>
    private string CurrentPageSuffix(VideoDetail detail)
    {
        if (detail.Pages.Count <= 1 || _currentCid <= 0) return "";
        foreach (var p in detail.Pages)
            if (p.Cid == _currentCid)
                return $" - P{p.Page} {p.DisplayTitle}";
        return "";
    }

    private void UpdateUiFromDetail(VideoDetail detail)
    {
        // ★ 多P 时标题后面挂上"当前这一段"(2026-10-11):
        //   40 段的纪录片每段标题都一样("克拉克son's农场 1-5季"), 不标出来用户根本分不清
        //   自己在第几段, 切窗口(Alt-Tab)回来也是一脸茫然。官方网页版同样在标题里带 part。
        //   单P 视频一个字符都不多写。
        var pageSuffix = CurrentPageSuffix(detail);
        var displayTitle = detail.Title + pageSuffix;

        TitleText.Text = displayTitle;
        Title = displayTitle + " - BiliDesk";
        // ★ _videoTitle 保持**不含分P**: 它是要往历史/上报里写的视频名, 那是稿件的标题,
        //   不是"我现在看到第几段"。混进去会让同一稿件在历史里出现几十条重名记录。
        _videoTitle = detail.Title;
        VideoTitleText.Text = displayTitle;
        ViewCountText.Text = VideoItem.FormatCount(detail.ViewCount);
        DanmakuCountText.Text = VideoItem.FormatCount(detail.DanmakuCount);
        // 「评论」tab 的小标签: 数字来自 view 接口的 stat.reply, 与详情同一次请求
        UpdateCommentCountBadge(detail.ReplyCount);
        PubDateText.Text = detail.Pubdate > 0
            ? DateTimeOffset.FromUnixTimeSeconds(detail.Pubdate).LocalDateTime.ToString("yyyy-MM-dd")
            : "";
        // 「N 人正在看」(2026-12-06): 发布日期右侧的实时在线人数 —— 起表并立即首拉一次。
        // 放在这里(_currentCid/_aid 已就绪)而不是 LoadVideoAsync 开头: 首拉要用真实 cid。
        RestartOnlineViewers();
        UpNameText.Text = string.IsNullOrEmpty(detail.Owner) ? "UP 主" : detail.Owner;
        UpDescText.Text = "UP 主 mid: " + detail.OwnerMid;
        // 简介富文本(2026-12-19): 有 desc_v2 分段就带上(替 @提及染强调色、点进主页),
        // 没有或正文为空就清空分段退回纯文本, 免得串到上一条视频的提及。
        if (string.IsNullOrEmpty(detail.Desc))
        {
            DescText.Segments = null;
            DescText.Text = "这个 UP 主很懒, 什么都没写~";
        }
        else
        {
            DescText.Segments = detail.DescSegments.Count > 0 ? detail.DescSegments : null;
            DescText.Text = detail.Desc;
        }
        // ★ 换片 ⇒ 回到收起态: 新视频的简介默认不占首屏, 需要时点标题旁的「展开简介」。
        _descExpanded = false;
        _descHasContent = !string.IsNullOrEmpty(detail.Desc);
        UpdateDescFold();

        // 相关视频: 与详情一起取, 走后台, 不挡起播(见 LoadRelatedAsync 的代次闸门)
        _ = LoadRelatedAsync(detail.Bvid);

        UpdateButtonState();
        // 切换视频时重置各操作按钮状态(随后的异步查询会刷新为真实值)
        _isLiked = false;
        _isFollowed = false;
        // ★ 投币态**不能**取自详情(那个字段根本不存在, 见 GetCoinCountAsync 的说明),
        //   这里先复位, 真实值由随后的 RefreshCoinStateAsync 异步补上。
        _isCoined = false;
        // 计数直接来自详情(view 接口的 stat), 比旧的"点赞/投币/收藏"三个字信息量大
        _likeCount = detail.LikeCount;
        _coinCount = detail.CoinCount;
        _favCount = detail.FavoriteCount;
        UpdateActionCounts();
        SetFavorited(false);
        // 与点赞同款: 详情带不来"本人是否投过币", 换片后单独查一次, 否则投币键恒灰
        _ = RefreshCoinStateAsync();
        // 「稍后再看」的点亮态不在这里复位 —— 它统一在 ResetForNewMedia 里清,
        // 因为直播/本地文件那两条路根本不会走到这里。
        UpdateFollowButton();
        // UP 主头像优先用 owner.face(之前误用了视频封面)
        _ownerFace = detail.OwnerFace ?? "";
        _ = LoadUpAvatarAsync(_ownerFace);
        // 视频封面: 「听视频」聆听态要拿它当视觉锚点(一眼知道在听什么)。
        // 顺手记下来, 不必等用户点了聆听再去请求详情接口。
        _coverUrl = detail.Pic ?? "";
        if (_isListenMode)
        {
            if (ListenOverlayTitle != null) ListenOverlayTitle.Text = detail.Title;
            LoadListenCover(_coverUrl);
        }

        // 本机观看历史已移除, 这里不再写本地记录。
        // 观看记录仍然会上报到云端 —— 见下方的 Svc.HistorySync。ReportAsync。
    }

    private async Task LoadUpAvatarAsync(string url)
    {
        // ★ 先清掉上一条视频的头像位图: 新片没有头像(url 为空)或加载失败时,
        //   播完页会继续贴上一张 —— 那是**别人**的脸(与"换片残留"同一类 bug)。
        _upAvatarBitmap = null;
        if (string.IsNullOrEmpty(url))
        {
            // ★ 新片没有头像时回到默认占位, 不能留着上一张(与 LocalFile/Live 两处同款)。
            UpAvatarBox.Background = (Brush)FindResource("AccentSoftFillBrush");
            UpAvatarFallback.Visibility = Visibility.Visible;
            return;
        }
        // ★ 归属闸: 换片后上一条的头像可能才刚解码完回来, 它会盖掉新片的(甚至把
        //   _upAvatarBitmap 写回旧图)。
        //   ★ 判据必须是 bvid 而不是 _mediaEpoch: 本方法在 PlayMedia(= 换代次)之前调用,
        //     用 epoch 会把**本片**的头像自己也当成过期结果丢掉(只有缓存命中才偶然正常)。
        var ownerBvid = _currentBvid;
        // 头像只有 40px 显示, 按小尺寸解码省内存
        var img = await CoverLoader.LoadAsync(url, 80);
        if (img == null) return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (_closing || ownerBvid != _currentBvid) return;
            var brush = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            UpAvatarBox.Background = brush;
            UpAvatarFallback.Visibility = Visibility.Collapsed;
            // 播完页那枚 44px 圆框复用同一份位图, 不重复下载/解码(见 PlayerWindow.EndPage.cs)
            _upAvatarBitmap = img;
            if (_endPageVisible) ApplyEndUpAvatar(img);
        });
    }

    private void ShowFail(string msg)
    {
        HideLoading();
        FailOverlay.Visibility = Visibility.Visible;
        FailText.Text = msg;
    }

    // ------------------------------------------------------------ 加载遮罩(含颜文字彩蛋)

    // 颜文字轮换的间隔。700ms 一换: 比一次典型的网络请求慢半拍, 像是"陪伴"而不是"闪烁"。
    private const int KaomojiIntervalMs = 700;
    private static readonly string[] KaomojiList =
    {
        "(´･ω･`)", "(･ω･)つ", "ヾ(≧▽≦*)o", "(๑•̀ㅂ•́)و✧", "(っ•̀ω•́)っ", "┌(・。・)┘♪"
    };
    private DispatcherTimer? _kaomojiTimer;
    private int _kaomojiIndex;

    /// <summary>
    /// 遮罩的淡入/淡出代次。
    /// 用途: 淡出动画跑完时, 如果这期间又被 ShowLoading 重新叫起(seek 卡顿反复触发就会),
    /// 不能再把遮罩藏掉 —— 用代次比对即可判断"我这一层还是不是当前的"。
    /// </summary>
    private int _loadingGen;

    /// <summary>遮罩淡入时长</summary>
    private const int LoadingFadeInMs = 130;

    /// <summary>遮罩淡出时长。比淡入稍长: 收起时慢一点, 画面过渡更自然。</summary>
    private const int LoadingFadeOutMs = 170;

    /// <summary>显示加载遮罩(顺带启动颜文字轮换)。加载遮罩统一从这里走, 不要直接碰 Visibility</summary>
    private void ShowLoading(string message)
    {
        if (_closing || LoadingOverlay == null) return;
        _loadingGen++;
        LoadingText.Text = message;

        if (LoadingOverlay.Visibility != Visibility.Visible)
        {
            // 首次显示: 基准值设 0, 再淡到 1 —— 别"啪"地糊一层黑上来
            LoadingOverlay.Opacity = 0;
            LoadingOverlay.Visibility = Visibility.Visible;
        }

        // 取"当前透明度"(挂了动画时拿到的是动画值)。已经在 1 上就不重播,
        // 否则每次换文案("获取视频信息"→"获取播放地址")都会闪一下。
        var from = LoadingOverlay.Opacity;
        if (from < 1)
        {
            LoadingOverlay.BeginAnimation(OpacityProperty,
                new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(LoadingFadeInMs))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }

        StartKaomoji();
    }

    /// <summary>遮罩已经可见、只是换个文案(比如"获取视频信息"→"获取播放地址")</summary>
    private void SetLoadingText(string message)
    {
        if (_closing) return;
        LoadingText.Text = message;
        StartKaomoji();
    }

    /// <summary>收起加载遮罩(淡出)。所有收起路径都必须走这里</summary>
    private void HideLoading()
    {
        _kaomojiTimer?.Stop();
        _kaomojiTimer = null;

        if (_closing || LoadingOverlay == null) return;
        if (LoadingOverlay.Visibility != Visibility.Visible) return;

        var gen = ++_loadingGen;
        var from = LoadingOverlay.Opacity;
        if (from <= 0.001)
        {
            FinishHideLoading();
            return;
        }

        var fade = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(LoadingFadeOutMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) =>
        {
            // 淡出期间又被 ShowLoading 接管(卡顿反复触发时会遇到) -> 不能藏
            if (_closing || gen != _loadingGen) return;
            FinishHideLoading();
        };
        LoadingOverlay.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>真正把遮罩藏起来(同时把基准透明度归零, 下次显示才能从 0 淡入)</summary>
    private void FinishHideLoading()
    {
        LoadingOverlay.BeginAnimation(OpacityProperty, null);
        LoadingOverlay.Opacity = 0;
        LoadingOverlay.Visibility = Visibility.Collapsed;
    }

    /// <summary>颜文字轮播。定时器常驻到遮罩收起为止, 避免每次 ShowLoading 都新建</summary>
    private void StartKaomoji()
    {
        if (_kaomojiTimer != null) return;
        LoadingKaomoji.Text = KaomojiList[_kaomojiIndex % KaomojiList.Length];
        _kaomojiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(KaomojiIntervalMs) };
        _kaomojiTimer.Tick += (_, _) =>
        {
            if (_closing || LoadingOverlay.Visibility != Visibility.Visible)
            {
                HideLoading();
                return;
            }
            _kaomojiIndex++;
            LoadingKaomoji.Text = KaomojiList[_kaomojiIndex % KaomojiList.Length];
        };
        _kaomojiTimer.Start();
    }

    // ------------------------------------------------------------ 播放控制

}

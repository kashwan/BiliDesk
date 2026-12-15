using System;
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
using BiliDesk.Views.Controls;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{

    // ------------------------------------------------------------ 评论区的空降时间点

    /// <summary>
    /// 挂上"点了评论正文里的空降时间点 → 跳到对应位置"。
    ///
    /// ★ 路由事件在**窗口级**挂一次就覆盖了右栏列表 / 评论详情 / 楼中楼 / 卡片模板里的
    ///   全部 <see cref="CommentText"/> —— 逐处给 XAML 挂事件共七处, 必漏。
    /// ★ 由构造函数调用(见 PlayerWindow.Ctor.cs), 与其它 AddHandler 同一时机。
    /// </summary>
    private void HookCommentTimestampJump()
    {
        AddHandler(CommentText.TimestampJumpEvent,
            new EventHandler<TimestampJumpEventArgs>(OnCommentTimestampJump));
    }

    private void OnCommentTimestampJump(object? sender, TimestampJumpEventArgs e)
    {
        if (e.Handled || _closing) return;
        e.Handled = true;
        SeekToTimestamp(e.Milliseconds);
    }

    // ===== 评论翻页: 补页 / 分批上屏 / 排序回退 =====

    // ------------------------------------------------------------ 评论翻页(2026-11-08, issue #55)
    //
    // ★ 为什么不再直接把接口返回的 List 挂到 ItemsSource:
    //   `CommentList` 在**外层 InfoScroll 的 StackPanel** 里, 没有虚拟化; 翻页时若整份
    //   ItemsSource 重新赋值, WPF 会重建全部容器, 滚动位置会跳回顶部 —— 用户刚滑到底
    //   点了"加载更多"结果被弹回第一页, 体验比"没有加载更多"更差。
    //   改用 ObservableCollection 后只对新增条目生成容器, 已有内容与滚动位置都保留。
    //
    // ★★ 2026-11-09 用户反馈"往下滑会一次性刷新很多条评论":
    //   以前每拉回一页(30 条)就整页塞进列表, 30 棵评论视觉树在同一拍实例化/排版,
    //   表现就是"突然涌出一大批"。现在拉回的页先放进缓冲, 按
    //   CommentWindow.RevealBatch(6 条)分批往列表里放; 只有用户继续往下滑、
    //   底部重新进入触发带时才放下一批, 不做无意义的离屏实例化。

    /// <summary>已展示的根评论集合(翻页时只追加, 不重建)</summary>
    private readonly ObservableCollection<CommentItem> _commentItems = new();

    /// <summary>已拉回、还没放进列表的评论(分批展示用, 见上方说明)</summary>
    private readonly Queue<CommentItem> _commentPending = new();

    /// <summary>已经见过/展示过的 rpid, 用来跨页去重(置顶评论也常同时出现在 replies 里)</summary>
    private readonly HashSet<long> _commentSeenRpids = new();

    /// <summary>已排过一次"继续分批展示"的调度, 避免滚动时排几十个回调</summary>
    private bool _commentRevealScheduled;

    /// <summary>
    /// 评论列表的"代次": 每次首屏/刷新请求开始时 +1。
    /// 旧请求(尤其是翻页请求)回来时如果代次已经变了, 说明列表早被换掉, 必须丢弃 ——
    /// 否则切换排序/换视频后, 上一份列表的第二页会混进新列表。
    /// </summary>
    private int _commentListVersion;

    // ------------------------------------------------------------ 评论翻页(2026-11-08, issue #55)

    /// <summary>
    /// 补下一页根评论(滚动到列表底部附近时自动调, 失败后点底部提示也会调)。
    ///
    /// ★ 排序必须用 <see cref="_effectiveCommentSort"/> 而不是 _commentSort:
    ///   热门返回空、本次按时间回退时, 用户眼前看到的是时间序, 后续翻页也要按时间继续 ——
    ///   否则第二页会突然按热门序混进来, 列表顺序直接乱掉。
    /// ★ 不能只看 is_end: 热门模式在深层页码偶尔会重复返回同一页, 若每页都去重后新增 0 条,
    ///   继续翻只会无限打接口 —— added == 0 时直接收口。
    /// ★ 拉回来的整页先进 _commentPending, 由 <see cref="RevealPendingComments"/> 分批展示:
    ///   一次创建 30 棵评论视觉树就是用户说的"一次性刷新很多条评论"。
    /// </summary>
    private async Task LoadMoreCommentsAsync()
    {
        if (_closing || _commentLoadingMore || !_commentsLoaded || !_commentHasMore) return;
        // ★ 首屏还在分帧追加: 此刻列表只有前 8~16 条, "底部不到一屏"必然成立 ——
        //   如果这时拉第二页, 它的 finally(RevealPendingComments)会和 chunk 回调交替
        //   往 _commentItems 里追加, **第二页插到第一页剩余评论之前**, 顺序错乱。
        //   追加完成后由 ScheduleCommentAppendChunk 补调一次自动补页。
        if (_commentAppendPending != null) return;
        // 上一页还没展示完: 不急着打接口, 先把本地缓冲放出去
        if (_commentPending.Count > 0) { RevealPendingComments(); return; }
        if (CommentsPanel == null || CommentsPanel.Visibility != Visibility.Visible || IsCommentDetailOpen) return;
        if (_aid <= 0 || _commentNext <= 0) return;
        // 限流冷却中: 连"点击重试"也不发请求, 等倒计时走完
        if (CommentCooldownActive(out _)) { ShowCommentCooldown(); return; }

        var aidAtStart = _aid;
        var versionAtStart = _commentListVersion;
        var next = _commentNext;
        _commentLoadingMore = true;
        _commentLoadMoreFailed = false;
        UpdateCommentMoreUi();
        try
        {
            var (ok, err, more, total, nextCursor, isEnd) =
                await Svc.Api.GetCommentsAsync(aidAtStart, 30, _effectiveCommentSort, next, upperMid: _ownerMid);
            if (_closing || _aid != aidAtStart || _commentListVersion != versionAtStart) return;
            if (!ok)
            {
                // 失败不当作"到底了": 网络抖一下就把「已经到底了」亮出来, 用户会以为评论只有这些。
                // 限流则进入冷却, 避免用户连点重试把窗口拖得更长。
                if (IsCommentRateLimitError(err)) EnterCommentRateLimitCooldown();
                _commentLoadMoreFailed = true;
                return;
            }
            ClearCommentCooldown();

            var added = 0;
            foreach (var c in more)
            {
                // 跨页去重: 热门模式偶尔会重复返回上一页的条目
                if (c.Rpid > 0 && !_commentSeenRpids.Add(c.Rpid)) continue;
                _commentPending.Enqueue(c);
                added++;
            }

            if (total > 0)
            {
                _commentTotal = total;
                CommentHint.Text = $"共 {VideoItem.FormatCount(total)} 条评论";
            }
            _commentNext = nextCursor;
            if (isEnd || nextCursor <= 0 || added == 0) _commentHasMore = false;
        }
        catch (Exception ex)
        {
            if (_closing || _aid != aidAtStart || _commentListVersion != versionAtStart) return;
            App.ReportError(ex);
            _commentLoadMoreFailed = true;
        }
        finally
        {
            // ★ 换片/刷新列表后这些状态已经属于"新的一份列表": 旧请求的收尾不能去清新请求的闸门
            if (!_closing && _aid == aidAtStart && _commentListVersion == versionAtStart)
            {
                _commentLoadingMore = false;
                // 只放一小批, 剩下的等用户继续往下滑 —— 这就是"刷新机制"的改动
                RevealPendingComments();
                UpdateCommentMoreUi();
                // 新追加的一批在视口下方, 已滚过的旧评论此刻在视口上方 —— 排一轮离屏释放
                QueueCommentContentWindow();
            }
        }
    }

    /// <summary>
    /// 从缓冲里往列表放一小批评论。
    ///
    /// ★ 为什么要分批: 每放一条, WPF 就要实例化一整棵评论卡片(RichTextBox/头像/图片)。
    ///   30 条一起放会在同一帧里做 30 次排版, 用户看到的就是"哗一下涌出很多条"。
    /// ★ 放完一批如果缓冲还有, 且用户仍在底部附近, 下一帧再放; 不在底部就停手,
    ///   避免用户已经翻回上面看旧评论时, 下面还在白创建视觉树。
    /// </summary>
    private int RevealPendingComments(int max = CommentWindow.RevealBatch)
    {
        if (_closing || _commentPending.Count == 0) return 0;
        // 已经切到别的 tab / 进了详情页: 先不往隐藏的列表里创建视觉树
        if (CommentsPanel == null || CommentsPanel.Visibility != Visibility.Visible || IsCommentDetailOpen)
            return 0;

        // ★ 诊断标记(2026-12-05): 这一小批会真的实例化整棵评论卡片(含 RichTextBox/头像),
        //   是"评论区滚动/翻页卡一下"的主要来源。只包这一批(而不是整个翻页链)——
        //   粒度对了, 冻结报告里才能看出"卡在建卡片"而不是笼统的"评论加载"。
        using var _diagScope = DiagnosticsState.BeginUiOperation("评论卡片批量填充");

        var added = 0;
        while (added < max && _commentPending.Count > 0)
        {
            _commentItems.Add(_commentPending.Dequeue());
            added++;
        }
        if (added == 0) return 0;

        UpdateCommentMoreUi();
        QueueCommentContentWindow();
        if (_commentPending.Count > 0) ScheduleCommentAutoLoad();
        return added;
    }

    private void OnCommentMoreRetryClick(object sender, RoutedEventArgs e) => _ = LoadMoreCommentsAsync();

    /// <summary>
    /// 同步评论列表底部的翻页状态。
    ///
    /// 三种状态互斥: 正在补页(转圈) / 补页失败(点击重试) / 已经到底了。
    /// 没有评论、详情页打开、不在评论 tab 时整块收起。
    /// ★ "本地缓冲还没放完"也算忙碌: 否则右下角会短暂显示"已经到底了", 下一帧又冒出评论。
    /// </summary>
    private void UpdateCommentMoreUi()
    {
        if (CommentMorePanel == null || CommentMoreLoading == null ||
            CommentMoreEnd == null || CommentMoreRetry == null)
            return;

        var onCommentsTab = CommentsPanel != null && CommentsPanel.Visibility == Visibility.Visible;
        var show = onCommentsTab && !IsCommentDetailOpen && _commentsLoaded && _commentItems.Count > 0;
        CommentMorePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        // 首屏分帧追加同样算忙碌: 否则单页视频会在只有 8 条时闪一下"已经到底了"
        var busy = _commentLoadingMore || _commentPending.Count > 0 || _commentAppendPending != null;
        CommentMoreLoading.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CommentMoreRetry.Visibility = !busy && _commentLoadMoreFailed
            ? Visibility.Visible : Visibility.Collapsed;
        CommentMoreEnd.Visibility = !busy && !_commentLoadMoreFailed && !_commentHasMore
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 排到 Loaded 优先级再检查一次"要不要补下一页 / 放下一批"。
    ///
    /// 为什么需要: 首屏只有 30 条、而窗口很高(或评论都很短)时, 内容可能还没填满一屏,
    /// 此时 ScrollChanged 根本不会触发 —— 用户看到的就是"只有这一页, 也滑不动"。
    /// ★ 用 _commentRevealScheduled 合并: 连续滚动会反复调到这里, 没必要排几十个回调。
    /// </summary>
    /// <summary>首屏评论分帧追加: 每帧补多少条(见 apply 处的说明)。</summary>
    private const int CommentAppendChunk = 8;
    /// <summary>首屏先同步放多少条(要够撑出一屏, 否则滚动条/自动补页判断都会失真)。</summary>
    private const int CommentAppendFirstChunk = 8;

    /// <summary>还没追加完的首屏评论(null = 没有待追加)。</summary>
    private System.Collections.Generic.List<CommentItem>? _commentAppendPending;
    private int _commentAppendNext;
    private int _commentAppendVersion;

    private void BeginCommentAppend(System.Collections.Generic.List<CommentItem> all, int from)
    {
        _commentAppendPending = all;
        _commentAppendNext = from;
        _commentAppendVersion = _commentListVersion;
        ScheduleCommentAppendChunk();
    }

    private void ScheduleCommentAppendChunk()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing) return;
            var pending = _commentAppendPending;
            if (pending == null) return;
            // 期间又换了一次列表/换片: 这一批作废, 别把上一条视频的评论补进来
            if (_commentAppendVersion != _commentListVersion)
            {
                _commentAppendPending = null;
                return;
            }
            var end = Math.Min(_commentAppendNext + CommentAppendChunk, pending.Count);
            for (; _commentAppendNext < end; _commentAppendNext++) _commentItems.Add(pending[_commentAppendNext]);
            if (_commentAppendNext >= pending.Count)
            {
                _commentAppendPending = null;
                QueueCommentContentWindow();
                ScheduleCommentAutoLoad();
                // 消息页定位评论: 等整页补完再滚, 否则会停在半截列表的坐标上
                if (_pendingFocusRpid > 0) SchedulePendingCommentFocus();
            }
            else
            {
                ScheduleCommentAppendChunk();
            }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void ScheduleCommentAutoLoad()
    {
        if (_closing || _commentRevealScheduled) return;
        // 首屏还在分帧追加: 此刻列表高度不代表最终高度, 现在判"到底"会多拉一页
        if (_commentAppendPending != null) return;
        _commentRevealScheduled = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _commentRevealScheduled = false;
            if (_closing) return;
            MaybeLoadMoreComments(InfoScroll);
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 评论列表底部进入(或接近)视口时补下一页 / 放下一批。
    /// 判据: 列表底边距离视口底部不足一屏就开始补, 避免用户真滑到底才看到空白。
    /// ★ 这里修掉了一个老错误: TransformToVisual 已经把滚动偏移算进去了(得到的是视口坐标),
    ///   旧代码又减了一次 VerticalOffset, 导致实际触发时机比设计晚得多 —— 用户确实会滑到底。
    /// </summary>
    private void MaybeLoadMoreComments(ScrollViewer? sv)
    {
        if (_closing || sv == null || !_commentsLoaded || _commentLoadingMore) return;
        if (CommentsPanel == null || CommentsPanel.Visibility != Visibility.Visible || IsCommentDetailOpen) return;
        if (CommentList == null || CommentList.Visibility != Visibility.Visible) return;

        double bottom;
        try
        {
            bottom = CommentList.TransformToVisual(sv)
                .Transform(new Point(0, CommentList.ActualHeight)).Y;
        }
        catch
        {
            // 列表还没进可视树/正在切换 tab: 下一帧的 ScrollChanged 会再来
            return;
        }

        var viewport = sv.ViewportHeight;
        if (viewport <= 0) return;
        // 列表底部已经离视口底部超过一屏: 还不用补
        if (bottom - viewport >= viewport) return;

        // 本地还有缓冲: 先分批放, 不放完不请求下一页
        if (_commentPending.Count > 0) { RevealPendingComments(); return; }

        // 自动加载失败后不再随每次滚动重试: 交给底部的「点击重试」,
        // 否则网络差时滚一下打一次接口, 只会更糟。
        if (_commentLoadMoreFailed || !_commentHasMore || _commentNext <= 0) return;
        _ = LoadMoreCommentsAsync();
    }

    /// <summary>
    /// 把"更新评论内容窗口"排到 120ms 后。
    /// 滚动时 ScrollChanged 每帧都发, 每次都全量扫描会把 UI 线程占满; 这里合并成一次。
    /// ★ 视口内那几屏不靠这个定时器 —— 见 <see cref="RestoreVisibleCommentCardsNow"/>,
    ///   否则按住滚动条拖到远处时会先看到一帧空白。
    /// </summary>
    private void QueueCommentContentWindow()
    {
        if (_closing) return;
        if (_commentContentWindowTimer == null)
        {
            _commentContentWindowTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _commentContentWindowTimer.Tick += (_, _) =>
            {
                _commentContentWindowTimer?.Stop();
                // 截断(预算用尽还有活): 排下一帧继续, 不等下一次滚动事件 ——
                // 用户可能刚好停滚, 剩余预取不补完, 再起步时又要视口内同步重建。
                if (UpdateCommentContentWindow()) ScheduleCommentPrefetchContinue();
                RestartCommentWindowIfDeferred();
            };
        }
        // ★ 节流而不是防抖: 持续滚动时也要每 120ms 过一轮窗口 —— 但 2026-12-11 起
        //   滚动中只释放一个小配额(见 CommentReleaseScrollMaxCards), 大额释放与内存回收
        //   留到停手后, 否则滚动期反复重建 FlowDocument 会让 PTS 一直重排段落。
        if (_commentContentWindowTimer.IsEnabled) return;
        _commentContentWindowTimer.Start();
    }

    /// <summary>
    /// 释放被"滚动中"推迟、且当前没有定时器在跑时, 自己续一拍(120ms)继续排空。
    /// ★ 停手之后不再有 ScrollChanged, 预取续排那条链也不会启动定时器 —— 两个入口
    ///   (Tick 与 ScheduleCommentPrefetchContinue 的回调)都要调这里, 否则积压排不空。
    /// </summary>
    private void RestartCommentWindowIfDeferred()
    {
        if (_closing || _commentContentWindowTimer == null) return;
        if (!_commentReleaseDeferred || _commentContentWindowTimer.IsEnabled) return;
        _commentContentWindowTimer.Start();
    }

    /// <summary>
    /// 上一轮预取没干完(时间预算用尽): 排到下一个 Background 帧继续, 不等 120ms 定时器。
    /// ★ 用 Background 而不是 Loaded: 让输入/布局/渲染先行, 预取只捡空闲时间片。
    /// </summary>
    private void ScheduleCommentPrefetchContinue()
    {
        if (_closing || _commentPrefetchContinueScheduled) return;
        _commentPrefetchContinueScheduled = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _commentPrefetchContinueScheduled = false;
            if (_closing) return;
            // ★ 防自旋: 重建会引发布局 → ScrollChanged → QueueCommentContentWindow,
            //   120ms 定时器可能恰好在这一拍触发、把同一张卡先恢复掉 —— 本轮就成空转。
            //   空转时不再续排, 后续活交给定时器/下一次滚动事件, 否则 Background 队列
            //   会被"续排 → 空转 → 续排"占满。
            if (UpdateCommentContentWindow()) ScheduleCommentPrefetchContinue();
            // ★ 预取被预算截断时上面不会重启定时器, 而"释放被推迟"同样需要续排 ——
            //   停手后不再有 ScrollChanged, 漏了这一步积压就永远排不空(两处入口都要调)。
            RestartCommentWindowIfDeferred();
        }), DispatcherPriority.Background);
    }

    /// <summary>
    /// **同步**恢复当前视口内的评论内容(ScrollChanged 里直接调)。
    ///
    /// ★★ 这是"按住滚动条往上拖, 先空白后刷新"的正面修复:
    ///   旧实现只把恢复挂在 120ms 的 Background 定时器上, 而且向上滚动时
    ///   OnInfoScrollChanged 提前 return, 连定时器都不排。拖回上面时可见的卡片
    ///   还是空模板, 用户就会先看到一片空白, 过一会儿才刷出来。
    ///   现在只要视口里出现被释放的卡片, 就在**这一帧的布局/渲染之前**把它恢复。
    ///
    /// ★ forceLayout: 大跨度跳滚/拖动滚动条时 TransformToAncestor 可能拿着上一屏的
    ///   渲染位置。★★ 2026-11-17 起调用方(OnInfoScrollChanged)不再"每帧大跳就
    ///   UpdateLayout"(那会把整个外层滚动区的脏布局每帧同步结清, 拖拽发涩) ——
    ///   先直接量坐标, 只有恢复带里**一张都没恢复出来**时才结清布局重扫一次:
    ///   正常滚动走不到兜底; 真跳滚时多花一次布局, 换来不空白。
    ///   显式传 forceLayout=true 的调用方(切 tab/返回列表)语义不变。
    /// </summary>
    /// <summary>把"恢复视口内评论卡"排到 DataBind(合并一次)。</summary>
    /// <remarks>
    /// ★★★ 2026-12-09(第二次 FailFast, 用户报"反复开关几十个视频后卡死"):
    ///   ScrollChanged 会在**布局过程中**被 WPF 触发。原实现直接在 ScrollChanged 里
    ///   同步恢复 —— 换回 ContentTemplate(销毁/重建整棵卡片树)或 Rebuild 文档(清 Blocks 重排),
    ///   都会让已经量好的段落行与随后的 Arrange 对不上, 崩在
    ///   <c>TextParaClient.UpdateViewportSimpleLines</c> 的 Invariant.FailFast(进程直接消失)。
    ///   ⇒ 统一排到 DataBind: 它在 WPF 的 Render/布局之前执行, 用户看不到"先空白后刷新",
    ///     但绝不再在布局回调里改文本树/模板。
    /// </remarks>
    private void RequestRestoreVisibleCommentCards(bool forceLayout = false)
    {
        _restoreForceLayout |= forceLayout;
        if (_restoreScheduled) return;
        _restoreScheduled = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, new Action(() =>
        {
            _restoreScheduled = false;
            var force = _restoreForceLayout;
            _restoreForceLayout = false;
            RestoreVisibleCommentCardsNow(force);
        }));
    }

    private bool _restoreScheduled;
    private bool _restoreForceLayout;
    /// <summary>"跳滚后一张都没恢复"时的一次性补扫闸(见 RestoreVisibleCommentCardsNow)。</summary>
    private bool _restoreRetryScheduled;

    private void RestoreVisibleCommentCardsNow(bool forceLayout = false)
    {
        if (_closing || _commentWindowUpdating || CommentList == null || !_commentsLoaded) return;
        if (CommentsPanel == null || CommentsPanel.Visibility != Visibility.Visible || IsCommentDetailOpen) return;
        var sv = InfoScroll;
        if (sv == null || sv.ViewportHeight <= 0 || CommentList.Items.Count == 0) return;

        _commentWindowUpdating = true;
        try
        {
            if (forceLayout)
            {
                try { sv.UpdateLayout(); }
                catch { /* 布局异常: 按现有位置继续, 总比不恢复好 */ }
            }

            var viewport = sv.ViewportHeight;
            var restored = RestoreCommentBand(CommentWindow.RestoreNowTop(viewport),
                CommentWindow.RestoreNowBottom(viewport), int.MaxValue);

            // ★ 一张都没恢复出来, 但恢复带里确实压着已释放的卡片 ⇒ 坐标多半是陈旧的
            //   (跳滚/拖滚动条: ScrollChanged 在布局结清之前就发出, 这一轮拿到的还是旧坐标)。
            //   ★★ 2026-12-09: 这里原来会 `sv.UpdateLayout()` **同步**结清布局再扫 ——
            //   那会在滚动回调里跑一整轮布局, 级联触发 ScrollChanged 与整页重排
            //   (实测 p95 1.2s)。现在改成: 排到 Loaded(布局/渲染之后)再扫**一次**,
            //   既不在这里同步结算布局, 也不会让"End 键跳到底"留下约 120ms 的空占位。
            //   ★ 只补一次: 递归进入时走 forceLayout 分支, 不会无限重排。
            if (!forceLayout && restored == 0 && HasReleasedCardInRestoreBand(sv, viewport)
                && !_restoreRetryScheduled)
            {
                _restoreRetryScheduled = true;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                {
                    _restoreRetryScheduled = false;
                    if (_closing) return;
                    RestoreVisibleCommentCardsNow(forceLayout: true);
                }));
            }
        }
        finally
        {
            _commentWindowUpdating = false;
        }
    }

    /// <summary>
    /// 恢复带里是否压着"已释放"的卡片(二分定位 + 只查缓存字典, 每帧调也不贵)。
    /// 用于判定"量出来的坐标是不是陈旧到把该恢复的卡片全漏掉了"。
    /// </summary>
    private bool HasReleasedCardInRestoreBand(ScrollViewer sv, double viewport)
    {
        // ★ 先按容器索引找到视口附近的候选(二分, O(log n)), 再查字典 ——
        //   不能遍历整个 _commentCardParts: 滚了几百条后它本身就是 O(n), 每帧调等于白改。
        if (CommentList == null) return false;
        var count = CommentList.Items.Count;
        if (count == 0) return false;
        var top = CommentWindow.RestoreNowTop(viewport);
        var bottom = CommentWindow.RestoreNowBottom(viewport);
        var first = FindFirstCommentIndexAt(sv, top);
        // 往回多查一张: first 前面那张可能压着带上沿
        for (var i = Math.Max(0, Math.Min(first, count) - 1); i < count; i++)
        {
            if (CommentList.ItemContainerGenerator.ContainerFromIndex(i) is not ContentPresenter card) break;
            if (!TryGetCommentCardBounds(card, sv, out var cardTop, out var cardBottom)) break;
            if (cardTop > bottom) break;
            if (cardBottom >= top &&
                _commentCardParts.TryGetValue(card, out var parts) && parts.Released)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 按滚动位置释放/恢复评论卡片的正文与图片; 返回"预取因时间预算被截断, 还有活没干完"。
    /// 定时器/续排路径据此决定要不要再排下一帧。
    ///
    /// 规则(区间见 <see cref="CommentWindow"/>):
    ///   · 视口 + 一小截余量: 同步恢复(见 <see cref="RestoreVisibleCommentCardsNow"/>);
    ///   · 视口外预取: 按滚动方向偏置(前方 1.25 屏 / 后方 0.25 屏), 每轮按时间预算切片;
    ///   · 超出 ±2 屏: 释放(二分定位边界, 只扫边界外侧; 滚动中限量、停手后放宽)。
    /// ★ 只释放**内容**, 容器保留并把高度冻结 —— 如果把容器删掉, 列表会重排、
    ///   用户正在看的位置会跳; 只清 Document 则版式和滚动条都不动。
    /// ★★★ 2026-12-11 起**不再“持续滚动也每 120ms 收一批”**: 滚动中只给小配额(4 张)并把
    ///   内存回收推迟到停手后, 停手 ≥600ms 才把积压排完。原因见 ③ 的注释(滚动期重建
    ///   造成的 PTS 重排, 与实机崩溃/发虚同族)。
    /// </summary>
    private bool UpdateCommentContentWindow()
    {
        if (_closing || _commentWindowUpdating || CommentList == null || !_commentsLoaded) return false;
        if (CommentsPanel == null || CommentsPanel.Visibility != Visibility.Visible || IsCommentDetailOpen)
        {
            // ★ 早退时必须清 deferred: 否则定时器会每 120ms 重启一次空转(切 tab/进详情/最小化),
            //   直到下一次滚动重新置位。丢掉这一轮释放是安全代价。
            _commentReleaseDeferred = false;
            return false;
        }
        var sv = InfoScroll;
        if (sv == null || sv.ViewportHeight <= 0)
        {
            _commentReleaseDeferred = false;
            return false;
        }

        _commentWindowUpdating = true;
        // ★ 5s 冻结归因用: 之前这里没有标记, 冻结报告只能写“未标记”。
        using var uiOp = DiagnosticsState.BeginUiOperation("评论内容窗口");
        try
        {
            var viewport = sv.ViewportHeight;
            var now = Environment.TickCount64;

            // ① 视口内: 定时器兜底(例如切回评论 tab 时没有滚动事件, 但内容被释放过)
            RestoreCommentBand(CommentWindow.RestoreNowTop(viewport),
                CommentWindow.RestoreNowBottom(viewport), int.MaxValue);

            // ② 视口外预取: **时间预算切片**(2026-11-17), 不再固定张数。
            //   带按滚动方向偏置: 前进方向缓冲更大, 卡片在进视野前就建好,
            //   减少"进视野才同步重建"那一帧的顿挫。预算用尽就排下一帧继续。
            var truncated = PrefetchCommentBand(
                CommentWindow.DirectionalPrefetchTop(viewport, _commentScrollDirection),
                CommentWindow.DirectionalPrefetchBottom(viewport, _commentScrollDirection));

            // ③ 释放离视口足够远的卡片。
            //   ★★ 2026-11-17: 不再从第 0 条扫到最后一条(几百上千条时每 120ms 全量
            //   走一遍 ContainerFromIndex 是实打实的卡顿源) —— 卡片纵向单调排列,
            //   二分定位 ±ReleaseScreens 边界, 只扫边界外侧。
            //   ★★★ 2026-12-11(实机崩溃 + 滚动发虚同批): 默认**只在停手后**释放。
            //     滚动中每 120ms 换一批 ContentTemplate / 重建 FlowDocument, 会让 PTS
            //     反复重排段落 —— 既是“滚动时字发虚、停手才清楚”的节拍, 也是
            //     TextParaClient “Line length is out of sync” FailFast 的温床。
            //     滚动中仍保留一个**小配额**的释放(防长评论区一路滚下去时内存不收敛),
            //     并用与预取同一套时间预算切片; 大额释放与内存回收推迟到停手后。
            var idleMs = now - _lastCommentScrollAt;
            // ★ A/B 开关: BILIDESK_COMMENT_RELEASE_SCROLLING=1 时认定“一直空闲” ⇒ 恢复旧行为
            //   (滚动中也按 idle 档释放 + 允许内存回收)。
            var idle = ReleaseCommentWhileScrolling || idleMs >= CommentReleaseIdleMs;

            var releasedAny = false;
            var releaseTruncated = false;
            if (NoCommentRelease)
            {
                _commentReleaseDeferred = false;
            }
            else
            {
                // ★ 两个区间**共享**同一个张数配额与时间预算(否则每拍实际是 2 倍, 且
                //   后一个区间会被前一个吃光预算后立刻返回 truncated, 白白多跑一拍)。
                var remaining = idle
                    ? CommentReleaseIdleMaxCards       // 停手后放开: 把积压按预算切片排空
                    : CommentReleaseScrollMaxCards;    // 滚动中限量: 压低滚动期的重建/重排
                var budget = Stopwatch.StartNew();
                var firstKept = FindFirstCommentIndexAt(sv, CommentWindow.ReleaseTop(viewport));
                var firstBelow = FindFirstCommentIndexAt(sv, CommentWindow.ReleaseBottom(viewport));
                var r1 = ReleaseCommentRange(0, firstKept, sv, viewport, budget, ref remaining);
                var r2 = ReleaseCommentRange(firstBelow, CommentList.Items.Count, sv, viewport, budget, ref remaining);
                releasedAny = r1.releasedAny || r2.releasedAny;
                releaseTruncated = r1.truncated || r2.truncated;
                _commentReleaseDeferred = releaseTruncated;

                // 内存回收: 优先停手后做(滚动期后台 GC 会与 UI 抢 CPU/带宽, 也干扰“停手后很快变清晰”);
                // 但一直滚个不停时也要有个兜底, 否则 Task Manager 里的内存只涨不落。
                if (releasedAny)
                {
                    _commentReleasesSinceTrim +=
                        (r1.releasedAny ? 1 : 0) + (r2.releasedAny ? 1 : 0);
                    if (idle || _commentReleasesSinceTrim >= CommentReleasesPerTrim)
                    {
                        MemoryTrim.RequestTrim();
                        _commentReleasesSinceTrim = 0;
                    }
                }
            }

            if (CommentWindowDebugLog)
            {
                PlayerLog.Write(
                    $"[CommentWindow] items={CommentList.Items.Count} vp={viewport:0.#} " +
                    $"dir={_commentScrollDirection} idle={idleMs}ms idleRelease={idle} " +
                    $"released={releasedAny} truncated={releaseTruncated} deferred={_commentReleaseDeferred}\n");
            }

            // 预取被预算截断: 不等 120ms 定时器, 下一帧接着补
            return truncated;
        }
        finally
        {
            _commentWindowUpdating = false;
        }
    }

    /// <summary>
    /// 在预取带内按**时间预算**重建离屏卡片; 返回是否因预算用尽被截断(还有活没干完)。
    ///
    /// ★ 每重建一张就检查耗时(Stopwatch): 一张热门评论卡是 1+3 个 RichTextBox 的
    ///   实例化与排版, 单张 5~15ms —— 固定"一轮 4 张"会把 20~60ms 叠进一个回调。
    ///   预算(≈6ms)保证每轮至多略微超出一张的成本, 剩余工作由调用方排到下一帧。
    /// ★ PrefetchBurst 仍作硬上限: 命中缓存的卡片重建极便宜时, 也别一口气建太多。
    /// </summary>
    private bool PrefetchCommentBand(double bandTop, double bandBottom)
    {
        if (CommentList == null || CommentList.Items.Count == 0) return false;
        var sv = InfoScroll;
        if (sv == null) return false;

        var sw = Stopwatch.StartNew();
        var count = CommentList.Items.Count;
        var first = FindFirstCommentIndexAt(sv, bandTop);
        var restored = 0;
        // ★ 滚动中把预取上限降到 2: 每张卡 = 1 条正文 + 最多 3 条楼中楼预览(全是 FlowDocument),
        //   运动中多建一张就是多一次几毫秒的排版; 停手后仍按 4 张/6ms 补齐。
        var burst = Environment.TickCount64 - _lastCommentScrollAt < ScrollingPrefetchWindowMs
            ? PrefetchBurstScrolling
            : CommentWindow.PrefetchBurst;

        // 先往回扫: first 前面那几张可能已经压到带上沿
        for (var i = Math.Min(first, count) - 1; i >= 0; i--)
        {
            if (!TryGetCommentCardBounds(i, sv, out var card, out _, out var bottom)) break;
            if (bottom < bandTop) break;
            if (TryRestoreCommentCard(card)) restored++;
            if (restored >= burst ||
                sw.Elapsed.TotalMilliseconds >= CommentWindow.PrefetchBudgetMs)
                return BandMayHaveReleasedCards(bandTop, bandBottom);
        }

        for (var i = Math.Max(first, 0); i < count; i++)
        {
            if (!TryGetCommentCardBounds(i, sv, out var card, out var top, out _)) break;
            if (top > bandBottom) break;
            if (TryRestoreCommentCard(card)) restored++;
            if (restored >= burst ||
                sw.Elapsed.TotalMilliseconds >= CommentWindow.PrefetchBudgetMs)
                return BandMayHaveReleasedCards(bandTop, bandBottom);
        }

        return false;
    }

    /// <summary>
    /// 预取带里是否还有"已释放"的卡片(截断后决定要不要排下一帧)。
    /// 二分定位 + 只查缓存字典, 不做重建, 便宜。
    /// </summary>
    private bool BandMayHaveReleasedCards(double bandTop, double bandBottom)
    {
        var sv = InfoScroll;
        if (sv == null || CommentList == null) return false;
        var count = CommentList.Items.Count;
        if (count == 0) return false;
        var first = FindFirstCommentIndexAt(sv, bandTop);
        for (var i = Math.Max(0, Math.Min(first, count) - 1); i < count; i++)
        {
            if (CommentList.ItemContainerGenerator.ContainerFromIndex(i) is not ContentPresenter card) break;
            if (!TryGetCommentCardBounds(card, sv, out var top, out var bottom)) break;
            if (top > bandBottom) break;
            if (bottom >= bandTop &&
                _commentCardParts.TryGetValue(card, out var parts) && parts.Released)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 释放 [from, to) 里离视口足够远的卡片; 返回是否真的放掉了至少一张。
    /// ★ 二分给出的边界是"按旧坐标"的近似 —— 每张仍用 ShouldRelease 按当前坐标核实,
    ///   坐标量不到/还在带内的跳过, 不会误放视口附近的卡。
    /// </summary>
    /// <summary>
    /// 释放 [from, to) 区间里符合条件的评论卡; 返回“释放了没有”与“是否因预算/上限被截断”。
    /// ★ <paramref name="remaining"/> 是两个区间**共享**的张数配额。
    ///
    /// ★★ 2026-12-11: 加了**张数上限 + 时间预算**。此前这里是无预算的整段 for —— 把释放
    ///   改成“停手后做”之后, 一次要排的积压可能是几百张(每张换模板/建文档), 不切片就是
    ///   “用户刚停手反而卡一下”。截断时调用方保留 `_commentReleaseDeferred`, 下一拍继续。
    /// </summary>
    private (bool releasedAny, bool truncated) ReleaseCommentRange(
        int from, int to, ScrollViewer sv, double viewport, Stopwatch budget, ref int remaining)
    {
        using var uiOp = DiagnosticsState.BeginUiOperation("评论离屏释放");
        if (CommentList == null) return (false, false);
        var now = Environment.TickCount64;
        var releasedAny = false;
        // 有卡片在等"带外计时"跑完: 也算"还有活没干完", 让 120ms 定时器继续复检 ——
        // 否则停手后最后一拍正好落在迟滞窗口里, 就再也没有下一拍去放它了。
        var debouncePending = false;
        for (var i = Math.Max(0, from); i < Math.Min(to, CommentList.Items.Count); i++)
        {
            if (remaining <= 0 || budget.Elapsed.TotalMilliseconds >= CommentWindow.PrefetchBudgetMs)
                return (releasedAny, true);

            if (CommentList.ItemContainerGenerator.ContainerFromIndex(i) is not ContentPresenter card) continue;
            if (!_commentCardParts.TryGetValue(card, out var parts))
            {
                parts = GetCommentCardParts(card);
                // 模板还没应用: 下一轮再收
                if (parts.Texts.Length == 0 && parts.Covers.Length == 0) continue;
            }
            if (parts.Released) continue;
            if (!TryGetCommentCardBounds(card, sv, out var top, out var bottom)) continue;
            if (!CommentWindow.ShouldRelease(top, bottom, viewport))
            {
                // 回到释放带内: 取消“带外计时”, 下次出去重新计。
                parts.OutsideSince = 0;
                continue;
            }
            // ★ 迟滞: 必须在带外连续待够 CommentReleaseDebounceMs 才释放。
            if (parts.OutsideSince == 0) parts.OutsideSince = now;
            if (now - parts.OutsideSince < CommentReleaseDebounceMs)
            {
                debouncePending = true;
                continue;
            }
            parts.OutsideSince = 0;
            ReleaseCommentCard(card, parts);
            if (parts.Released)
            {
                releasedAny = true;
                remaining--;
            }
        }
        return (releasedAny, debouncePending);
    }

    /// <summary>
    /// 恢复 [bandTop, bandBottom] 区间内**已被释放**的评论卡片。
    ///
    /// ★ 用二分查找定位第一张与带上沿相交的卡片, 再向两侧扫到带边界:
    ///   不再每次滚动都从第 0 条扫到最后一条(几千条评论时那是实打实的卡顿源)。
    /// ★ 返回实际恢复的张数。现在只服务**视口同步恢复**带(maxRestores=int.MaxValue);
    ///   视口外预取走 PrefetchCommentBand 的时间预算切片(2026-11-17)。
    /// </summary>
    private int RestoreCommentBand(double bandTop, double bandBottom, int maxRestores)
    {
        if (maxRestores <= 0) return 0;
        var count = CommentList!.Items.Count;
        if (count == 0) return 0;
        var sv = InfoScroll;
        if (sv == null) return 0;

        var first = FindFirstCommentIndexAt(sv, bandTop);
        var restored = 0;

        // 先往回扫: first 前面那几张可能已经压到带上沿
        for (var i = Math.Min(first, count) - 1; i >= 0 && restored < maxRestores; i--)
        {
            if (!TryGetCommentCardBounds(i, sv, out var card, out _, out var bottom)) break;
            if (bottom < bandTop) break;
            if (TryRestoreCommentCard(card)) restored++;
        }

        for (var i = Math.Max(first, 0); i < count && restored < maxRestores; i++)
        {
            if (!TryGetCommentCardBounds(i, sv, out var card, out var top, out _))
            {
                // 容器还没生成: 下一轮再来(继续循环也拿不到)
                break;
            }
            if (top > bandBottom) break;
            if (TryRestoreCommentCard(card)) restored++;
        }

        return restored;
    }

    /// <summary>二分查找第一张"下边缘 ≥ y"的评论卡片(视口坐标, y 单调递增)。</summary>
    private int FindFirstCommentIndexAt(ScrollViewer sv, double y)
    {
        var count = CommentList!.Items.Count;
        var lo = 0;
        var hi = count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (!TryGetCommentCardBounds(mid, sv, out _, out _, out var bottom))
                return FindFirstCommentIndexAtLinear(sv, y);
            if (bottom >= y) hi = mid - 1;
            else lo = mid + 1;
        }
        return lo;
    }

    /// <summary>容器还没全部生成时的兜底扫描(正常路径不会走到)。</summary>
    private int FindFirstCommentIndexAtLinear(ScrollViewer sv, double y)
    {
        var count = CommentList!.Items.Count;
        for (var i = 0; i < count; i++)
        {
            if (TryGetCommentCardBounds(i, sv, out _, out _, out var bottom) && bottom >= y)
                return i;
        }
        return count;
    }

    private bool TryGetCommentCardBounds(int index, ScrollViewer sv,
        out ContentPresenter card, out double top, out double bottom)
    {
        card = null!;
        top = bottom = 0;
        if (CommentList == null || index < 0 || index >= CommentList.Items.Count) return false;
        if (CommentList.ItemContainerGenerator.ContainerFromIndex(index) is not ContentPresenter c) return false;
        card = c;
        return TryGetCommentCardBounds(c, sv, out top, out bottom);
    }

    private static bool TryGetCommentCardBounds(ContentPresenter card, ScrollViewer sv,
        out double top, out double bottom)
    {
        top = bottom = 0;
        var h = card.ActualHeight;
        if (h <= 0) return false;
        try { top = card.TransformToAncestor(sv).Transform(new Point(0, 0)).Y; }
        catch { return false; }
        if (double.IsNaN(top) || double.IsInfinity(top)) return false;
        bottom = top + h;
        return true;
    }

    /// <summary>这张卡如果正处于"已释放"状态, 把内容重建回来; 返回是否真的恢复了一张。</summary>
    private bool TryRestoreCommentCard(ContentPresenter card)
    {
        if (!_commentCardParts.TryGetValue(card, out var parts) || !parts.Released) return false;
        RestoreCommentCard(card, parts);
        return true;
    }

    /// <summary>
    /// 释放**所有**评论卡片的正文/图片(切走评论 tab 或进入详情页时用)。
    ///
    /// ★ 为什么值得做: 这两个时刻根评论列表整块被隐藏, 但它的 RichTextBox/FlowDocument
    ///   仍然常驻 —— 热门视频几十条评论能占十几 MB。切走时放掉, 回来再按视口重建。
    /// ★ 高度拿不到的卡片(还没排版)跳过, 它本来也没有可放的内容。
    /// </summary>
    private void ReleaseAllCommentContent()
    {
        if (_closing || _commentCardParts.Count == 0) return;

        var released = 0;
        foreach (var kv in _commentCardParts)
        {
            if (kv.Value.Released) continue;
            if (kv.Key.ActualHeight <= 0) continue;
            ReleaseCommentCard(kv.Key, kv.Value);
            if (kv.Value.Released) released++;
        }
        if (released > 0) MemoryTrim.RequestTrim();
    }

    /// <summary>
    /// 清空/重建评论列表前调用: 把离屏时冻结的高度与占位模板**就地解除**, 再丢掉缓存。
    ///
    /// ★ 这里**不要**把原模板设回去: temp 列表马上要被清空, 设回原模板会一次性重建
    ///   所有离屏评论的视觉树(RichTextBox/图片), 造成一次巨大的内存与 CPU 尖峰。
    ///   容器随后会被 ItemsControl 清掉/复用, 生成器会用 ItemTemplate 重新准备新容器。
    /// ★ 但冻结高度与本地占位模板必须清掉: 它们挂在容器上是本地值, 容器若被复用会带过去。
    /// ★ 分批展示的缓冲与去重表也一起清: 它们属于"这一份列表", 换列表后必须作废。
    /// </summary>
    private void ResetCommentCardParts()
    {
        foreach (var kv in _commentCardParts)
        {
            var card = kv.Key;
            var parts = kv.Value;
            if (parts.Released) card.ClearValue(FrameworkElement.HeightProperty);
            if (parts.TemplateSwapped) card.ClearValue(ContentPresenter.ContentTemplateProperty);
        }
        _commentCardParts.Clear();
        _commentPending.Clear();
        _commentSeenRpids.Clear();
        _commentRevealScheduled = false;
        _commentWindowUpdating = false;
        // 新列表从头看起: 预取方向偏置归零(对称), 截断续排作废
        _commentScrollDirection = 0;
        _commentPrefetchContinueScheduled = false;
    }

    /// <summary>缓存一张卡片里的正文控件与封面图(每张只 BFS 一次)。</summary>
    private CommentCardParts GetCommentCardParts(ContentPresenter card)
    {
        if (_commentCardParts.TryGetValue(card, out var parts)) return parts;

        parts = new CommentCardParts();
        var texts = new List<CommentText>();
        CollectCommentTexts(card, texts);
        parts.Texts = texts.ToArray();
        parts.Covers = Cover.FindCoverBorders(card);
        // ★ 模板还没应用时不要缓存"空结果": 否则这张卡会永远被当成"没有可释放部件",
        //   之后即使模板长出来也不会再收集(与卡墙 CoverBorders 的缓存教训同款)。
        if (parts.Texts.Length == 0 && parts.Covers.Length == 0) return parts;
        _commentCardParts[card] = parts;
        return parts;
    }

    private static void CollectCommentTexts(DependencyObject root, List<CommentText> list)
    {
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is CommentText ct) list.Add(ct);
            CollectCommentTexts(child, list);
        }
    }

    /// <summary>
    /// 释放一张离屏评论卡片。
    ///
    /// ★ 优先**换模板**: 把 ContentTemplate 临时换成空模板, 销毁整棵评论卡片视觉树
    ///   (RichTextBox/FlowDocument/头像/图片), 只保留容器和冻结的高度。
    ///   这是"无虚拟化列表"里最接近虚拟化的做法, 内存降得比只清文档彻底得多。
    /// ★ 模板不可用时退化为"只清正文文档 + 释放封面图", 仍然有效。
    /// </summary>
    private void ReleaseCommentCard(ContentPresenter card, CommentCardParts parts)
    {
        if (parts.Released) return;
        // ★ A/B 开关: 完全禁用离屏内容释放(用来判定崩溃/发虚是否来自这条链)。
        if (NoCommentRelease) return;
        var h = card.ActualHeight;
        if (h <= 0) return;

        if (CommentWindowDebugLog)
        {
            var rpid = (card.DataContext as CommentItem)?.Rpid ?? 0;
            PlayerLog.Write(
                $"[CommentRelease] rpid={rpid} h={h:0.#} templateSwap={CommentPlaceholderTemplate != null}\n");
        }

        var placeholder = CommentPlaceholderTemplate;
        var original = card.ContentTemplate;
        if (placeholder != null && original != null)
        {
            card.Height = h;
            parts.OriginalTemplate = original;
            parts.TemplateSwapped = true;
            // 先把引用清掉再换模板: 旧视觉树马上会被销毁, 留着这些引用没有意义
            parts.Texts = Array.Empty<CommentText>();
            parts.Covers = Array.Empty<Border>();
            card.ContentTemplate = placeholder;
            parts.Released = true;
            return;
        }

        // 退化路径: 模板拿不到时只释放正文与图片
        if (parts.Texts.Length == 0) return;
        card.Height = h;
        foreach (var t in parts.Texts) t.ReleaseContent();
        foreach (var b in parts.Covers) Cover.Release(b);
        parts.Released = true;
    }

    /// <summary>把回到视野附近的评论卡片内容重建回来。</summary>
    private void RestoreCommentCard(ContentPresenter card, CommentCardParts parts)
    {
        if (!parts.Released) return;
        // 恢复后重新开始"带外计时": 下一次要在带外连续待够 300ms 才会再被放掉。
        parts.OutsideSince = 0;

        if (parts.TemplateSwapped)
        {
            card.ClearValue(FrameworkElement.HeightProperty);
            card.ContentTemplate = parts.OriginalTemplate;
            // 模板换回来后视觉树会重新生成; 从缓存里移除, 下一轮重新收集新的控件引用。
            _commentCardParts.Remove(card);
            return;
        }

        card.ClearValue(FrameworkElement.HeightProperty);
        foreach (var t in parts.Texts) t.RestoreContent();
        foreach (var b in parts.Covers) Cover.Restore(b, force: true);
        parts.Released = false;
    }

    /// <summary>
    /// 切换评论排序。已经**实际展示**的就是这个顺序就直接返回 —— 否则点一下会白刷一次接口,
    /// 而重拉期间入口是收起的, 用户看到的是"点了闪一下什么都没有"。
    /// ★ 比较的是 <see cref="_effectiveCommentSort"/>, 不是 _commentSort:
    ///   热门回退成时间后两者不同, 用户点「热门」应该真的重拉一次, 不能被短路。
    /// </summary>
    private void SetCommentSort(int mode)
    {
        if (_closing || _effectiveCommentSort == mode) return;
        _commentSort = mode;
        _effectiveCommentSort = mode;
        UpdateCommentSortUi(visible: true, sortOverride: mode);
        // ★★ 2026-11-05: 详情页开着时先把**眼前的楼中楼**按新顺序排一遍。
        //   根评论列表在详情页背后, 重拉它用户看不见 —— 不排这边的回复,
        //   点了「热门 / 时间」就是"按钮亮了, 内容一动不动"。
        if (IsCommentDetailOpen) SortDetailReplies();
        _ = LoadCommentsAsync(force: true);
    }

    /// <summary>
    /// 按当前排序重排详情页里**已加载**的楼中楼回复。
    ///
    /// ★ 为什么必须本地排: 根评论列表有接口的 mode(热门=3 / 时间=2),
    ///   但楼中楼接口 /x/v2/reply/reply **没有排序参数**, 永远按时间正序返回。
    ///   详情页里点排序时若不重排, 眼前的顺序不会有任何变化。
    /// ★ 热门 = 点赞数降序(再按时间新→旧); 时间 = 发布时间降序,
    ///   与接口 mode=2 的"最新在前"保持一致。
    /// ★ 用 Move 而不是 Clear+Add: 后者会重建所有回复容器, 长楼中楼会闪一下并丢滚动位置。
    /// </summary>
    private void SortDetailReplies()
    {
        if (_detailThreadRoot != null) SortRepliesInPlace(_detailThreadRoot);
    }

    private void SortRepliesInPlace(CommentItem root)
    {
        if (root == null || root.Replies.Count < 2) return;

        var ordered = _effectiveCommentSort == 2
            ? root.Replies.OrderByDescending(r => r.Ctime)
                .ThenByDescending(r => r.Rpid)
                .ToList()
            : root.Replies.OrderByDescending(r => r.LikeCount)
                .ThenByDescending(r => r.Ctime)
                .ThenByDescending(r => r.Rpid)
                .ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            var idx = root.Replies.IndexOf(ordered[i]);
            if (idx != i) root.Replies.Move(idx, i);
        }
        root.SyncPreviewReplies();
    }

    /// <summary>
    /// 展开某条评论下的全部回复(楼中楼)。
    /// 首页接口只内联前 3 条, 这里按需把剩下的补齐 —— 补完 HasMoreReplies 会变 false,
    /// 按钮自己就消失了, 不需要额外的状态管理。
    /// </summary>
}

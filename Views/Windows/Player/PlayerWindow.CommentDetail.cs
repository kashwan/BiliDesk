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

    // ===== 评论详情(点楼中楼方框进入) / 消息页「点回复」定位评论 =====

    // ------------------------------------------------------------ 评论详情(点楼中楼方框进入)

    private CommentItem? _detailThreadRoot;   // 楼中楼的线程根(拉取回复时当 root 参数)
    private CommentItem? _detailFocus;        // 详情卡片上展示的那一条
    private CommentItem? _replyTarget;        // 详情页输入框当前要回复谁; null = 发表普通评论

    /// <summary>
    /// 点评论卡片里的**楼中楼方框** → 进详情页看这条评论的全部回复。
    /// 方框长在顶层评论下面, 所以线程根就是这条评论自己。
    /// (上一版是"查看详情"文字链接 + 楼中楼条目各自可点, 都已并入方框这一个入口。)
    /// </summary>
    private void OnReplyBoxClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_closing || (sender as FrameworkElement)?.DataContext is not CommentItem item) return;
        // ★ 点在预览里的链接上: 那是"打开链接", 不是"看这条评论的全部回复"。
        //   Hyperlink 已经自己处理了 Click, 这里必须让路, 否则一次点击会开两个东西。
        if (VisualTreeUtil.FindAncestor<System.Windows.Documents.Hyperlink>(
                e.OriginalSource as DependencyObject) != null)
            return;
        // ★ 点在楼中楼预览的**空降时间点**上: 那是"跳转", 同理让路。
        //   时间点是普通 Run(不是 Hyperlink), 只能按标记认。
        if (CommentText.IsTimestampElement(e.OriginalSource as DependencyObject)) return;
        // ★ 拖选正文后松手不算"点框"(预览里的 CommentText 是可拖选的 RichTextBox)。
        if (_replyBoxPressPoint is { } down && e.GetPosition(this) is var up
            && (Math.Abs(up.X - down.X) > ReplyBoxClickTolerance
                || Math.Abs(up.Y - down.Y) > ReplyBoxClickTolerance))
            return;
        // 设置「点楼中楼直接打开详情卡」开启时: 直接弹卡片(整层楼), 不在右栏展开详情
        if (Svc.Settings.ThreadClickOpensCard)
        {
            OpenCommentCard(item);
            return;
        }
        ShowCommentDetail(threadRoot: item, focus: item);
    }

    /// <summary>楼中楼预览框里"按下 → 松开"位移超过它就算拖选, 不当点击。</summary>
    private const double ReplyBoxClickTolerance = 4;

    /// <summary>预览框按下的位置。用于区分"点一下"与"拖选一段文字"。</summary>
    private Point? _replyBoxPressPoint;

    private void OnReplyBoxPress(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _replyBoxPressPoint = e.GetPosition(this);
    }

    private void ShowCommentDetail(CommentItem threadRoot, CommentItem focus, bool autoExpand = true)
    {
        _detailThreadRoot = threadRoot;
        _detailFocus = focus;
        // Host 的 DataContext = 线程根: "相关回复共 N 条"/回复列表/加载更多都从它取
        CommentDetailHost.DataContext = threadRoot;
        CommentDetailCard.Content = focus;
        // 进详情时按当前排序先排一次: 楼中楼接口固定按时间正序返回,
        // 而排序入口上亮着的可能是「热门」—— 不排的话两者对不上。
        SortRepliesInPlace(threadRoot);
        // tab 文案随状态走: 进详情后"评论"变"评论详情";
        // 「返回评论列表」在**右下角悬浮工具列**(2026-11-05 从 tab 行搬走:
        // 它压在「热门 / 时间」排序按钮上, 排序点不到), 这里把它亮出来。
        TabCommentsText.Text = "评论详情";
        // 详情态只显示「评论详情」四个字: 数量整块收起(不只是透明), 让 tab 实际宽度缩回文字宽,
        // 底部横条才能严丝合缝地贴在文字下面; 返回列表时再按 _hasCommentCount 恢复。
        if (CommentCountBadge != null) CommentCountBadge.Visibility = Visibility.Collapsed;
        // tab 变长了: 底部横条跟着变宽(见 UpdateContentTabIndicator)
        QueueContentTabIndicatorUpdate(animate: true);
        BtnBackToComments.Visibility = Visibility.Visible;
        // 评论区只有一个输入框(悬浮面板), 进详情页它自动切成"回复 @这层楼"
        // (用户规则: 在详情页评论 = 给这层楼评论); 点提示条上的"取消"才改回发新楼层。
        // **不动用户已经写了一半的草稿** —— 只是想看看回复, 不该把评论内容清掉。
        // focus: false —— 一进门就抢焦点容易误触输入法。
        // ★ openPanel: false(2026-11-01 修"每次进详情页都弹输入框"): 进详情页只切语义,
        //   不弹面板 —— 想回复时点某条的"回复"按钮或右下角 FAB, 面板自然会展开,
        //   且语义已经是对的(回复这层楼)。
        SetReplyTarget(threadRoot, focus: false);
        // 根评论列表马上要被详情页挡住: 先把它的富文本/图片放掉(内存优化)。
        // 返回列表时 CloseCommentDetail 会按当前视口把它们重建回来。
        ReleaseAllCommentContent();
        CommentList.Visibility = Visibility.Collapsed;
        CommentDetailPanel.Visibility = Visibility.Visible;
        // 详情页打开: 底部的"加载更多评论"属于根评论列表, 先收起
        UpdateCommentMoreUi();
        // 「回到顶部」只属于评论列表: 详情页这一格让给「返回评论列表」
        UpdateCommentBackToTop(InfoScroll);
        // "楼中楼自动展开所有评论": 进来就把这条线程剩下的回复补全, 不再要用户点"展开更多"
        if (autoExpand && threadRoot.HasMoreReplies) _ = AutoCompleteThreadRepliesAsync(threadRoot);
        // 滚动交给外层右面板的 ScrollViewer: 让详情面板滚进视野
        CommentDetailPanel.BringIntoView();
    }

    /// <summary>
    /// 把一条线程的回复**自动补全**(用户要求"楼中楼自动展开所有评论")。
    ///
    /// ★ 2026-11-04 上限从 5 页降到 3 页(约 60 条): 每条回复都是一个 RichTextBox,
    ///   100 条一口气实例化 + 排版实测要 6 秒上下, 用户看到的就是"详情页卡死"。
    ///   60 条仍在 1 秒级, 剩下的用底部"展开更多"按钮按需拉。
    /// ★ 每页之间 Dispatcher.Yield 一次, 让窗口有机会处理输入/重绘 —— 否则 3 页连拉
    ///   仍然是一次长阻塞。
    /// 死循环保护: 服务端若重复返回同一页(去重后一条没新增)立即收手。
    /// </summary>
    private async Task AutoCompleteThreadRepliesAsync(CommentItem root)
    {
        try
        {
            // ★ 记住发起时的 aid: 自动补全可能跨几秒, 期间用户可能换片。
            //   不记的话会用**新视频的 aid** 去拉**旧评论的 rpid**, 拿到一堆无关回复。
            var aidAtStart = _aid;
            var guard = 0;
            while (!_closing && root.HasMoreReplies && guard++ < 3)
            {
                var (_, _, more) = await Svc.Api.GetReplyRepliesAsync(aidAtStart, root.Rpid, pn: root.RepliesNextPage, ps: 20, upperMid: _ownerMid);
                if (_closing || _aid != aidAtStart) return;
                // 用户已经关掉详情页(或换到别的线程): 不能再往 root 里塞回复 ——
                // 关闭时已经把 Replies 收回到预览量(见 CommentItem.TrimRepliesToPreview),
                // 这里继续加会把刚释放的内存又堆回来。
                if (!IsCommentDetailOpen || !ReferenceEquals(_detailThreadRoot, root)) return;
                if (more.Count == 0)
                {
                    // 服务端取不全: 用实际条数收口, 否则按钮会一直挂着
                    root.ReplyCount = root.Replies.Count;
                    break;
                }
                root.RepliesNextPage++;
                var seen = new HashSet<long>(root.Replies.Select(x => x.Rpid));
                var added = 0;
                // ★ 诊断标记(2026-11-28): 这条路径已知很慢(实测 100 条楼中楼排版要 6 秒,
                //   用户看到的就是"详情页卡死")。冻结看门狗靠这个标记判断卡在哪。
                //   ★★ 标记必须只包住**这一段同步的 Add**: 上面那句 await 拉接口时
                //     UI 线程其实是空闲的, 把整段方法包进标记会让"当时在做"在等待网络
                //     的那几秒里一直报这个, 把真正的原因盖掉。
                using (DiagnosticsState.BeginUiOperation("楼中楼回复入列表"))
                {
                    foreach (var r in more)
                        if (r.Rpid > 0 && seen.Add(r.Rpid)) { root.Replies.Add(r); added++; }
                }
                if (added == 0) break;
                // 让出一帧: 20 条富文本模板的实例化/排版会占满 UI 线程
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            // 自动补全的几页是按时间正序回来的: 补完再按"当前排序"归位,
            // 否则「热门」模式下新补进来的旧回复会全堆在列表末尾。
            SortRepliesInPlace(root);
            root.NotifyRepliesChanged();
        }
        catch (Exception ex)
        {
            // 自动补全是"锦上添花": 失败不能影响已经渲染出来的回复
            App.ReportError(ex);
        }
    }

    private void OnCommentDetailBack(object sender, RoutedEventArgs e) => CloseCommentDetail();

    /// <summary>评论详情页当前是否开着(排序刷新失败时据此决定要不要留下排序入口)</summary>
    private bool IsCommentDetailOpen =>
        CommentDetailPanel != null && CommentDetailPanel.Visibility == Visibility.Visible;

    /// <summary>关掉详情视图(返回列表 / 切 tab / 换视频时都要调, 防止残留旧内容)</summary>
    private void CloseCommentDetail()
    {
        if (CommentDetailPanel.Visibility != Visibility.Visible) return;
        // ★ 记下"刚才在看哪一条", 供返回后滚回去用(见 _commentReturnRpid)。
        //   必须在清空 _detailThreadRoot **之前**取, 否则信息就没了。
        var closingRoot = _detailThreadRoot;
        _commentReturnRpid = closingRoot?.Rpid ?? 0;
        CommentDetailPanel.Visibility = Visibility.Collapsed;
        CommentDetailCard.Content = null;
        CommentDetailHost.DataContext = null;
        // 详情页里自动补全的楼中楼收回到列表预览的量(内存优化, 见 CommentItem.TrimRepliesToPreview)。
        // ★ 必须在 _detailThreadRoot 清空之前做; 也必须在根列表恢复显示之前做,
        //   免得用户看到预览方框先变一下又变回来。
        closingRoot?.TrimRepliesToPreview();
        _detailThreadRoot = _detailFocus = null;
        ClearReplyTarget();
        // tab 文案与右下角悬浮工具列里的返回按钮一起还原
        TabCommentsText.Text = "评论";
        if (CommentCountBadge != null && _hasCommentCount) CommentCountBadge.Visibility = Visibility.Visible;
        // 文案缩回「评论」: 横条同步收窄
        QueueContentTabIndicatorUpdate(animate: true);
        BtnBackToComments.Visibility = Visibility.Collapsed;
        CommentList.Visibility = Visibility.Visible;
        // 进详情页时根评论列表的内容被整块释放了(见 ShowCommentDetail), 现在按当前视口补回来。
        // ★ 同步恢复: 让用户返回列表的同一帧就能看到评论, 而不是先看到一屏空占位。
        RequestRestoreVisibleCommentCards(forceLayout: true);
        // 从详情页回到列表: 底部的翻页状态重新按当前根评论列表显示
        UpdateCommentMoreUi();
        // 详情页打开期间缓冲的"下一批"没有展示(见 RevealPendingComments 的闸门):
        // 回到列表后按当前位置继续放。
        ScheduleCommentAutoLoad();
        // 返回列表后「回到顶部」重新按当前滚动位置决定亮不亮
        UpdateCommentBackToTop(InfoScroll);
        QueueCommentContentWindow();
        // ★ 用户报"从某条评论的回复返回后, 列表回到顶部, 得重新下拉找那条评论"
        //   (2026-10-13): 默认回到**刚才那条评论**所在的位置。
        //   ★ 走 Dispatcher 排队: 上面刚把 CommentList 从 Collapsed 恢复成 Visible,
        //     此刻容器还没生成(ContainerFromItem 会返回 null), 直接找必然落空。
        if (_commentReturnRpid > 0)
            Dispatcher.BeginInvoke(new Action(ScrollCommentIntoView),
                System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 从评论详情返回列表后要滚回去的那条评论(rpid); 0 = 不需要滚动。
    ///
    /// ★ 为什么单独存 rpid 而不是留着 CommentItem 引用: 重新拉列表(换排序/发表后刷新)时
    ///   会换成一批**新的** CommentItem 实例, 引用会失效; rpid 是服务端主键, 跨刷新仍然对得上。
    /// </summary>
    private long _commentReturnRpid;

    /// <summary>
    /// 把 <see cref="_commentReturnRpid"/> 对应的那条评论滚进视野并闪一下。
    ///
    /// ★ 找不到就**静默放弃**: 排序换过、或那条已被删除时它确实不在列表里,
    ///   这时弹提示反而打扰用户 —— 回到顶部是合理退路。
    /// ★ 闪一下是必要的: 光滚过去, 用户仍不知道"是哪一条"(与"查看对话"同一个理由)。
    /// </summary>
    private void ScrollCommentIntoView()
    {
        var rpid = _commentReturnRpid;
        _commentReturnRpid = 0;      // 一次性: 用完即清, 免得下次切 tab 又滚一次
        if (rpid <= 0 || _closing || CommentList == null) return;

        var target = (CommentList.ItemsSource as IEnumerable<CommentItem>)
            ?.FirstOrDefault(c => c.Rpid == rpid);
        if (target == null) return;

        if (CommentList.ItemContainerGenerator.ContainerFromItem(target) is not FrameworkElement fe) return;
        fe.BringIntoView();
        // 滚过去之后视口换了一屏: 被释放过的卡片要立刻补回来(否则又会空白一拍)
        RequestRestoreVisibleCommentCards(forceLayout: true);
        // 闪两下: 告诉用户"就是这一条"
        // ★ FillBehavior=Stop 是必须的: 默认 Hold 会让动画把 Opacity 停在末值(0.35),
        //   用户看到的就是"这条评论变透明了, 而且再也回不来"—— 因为它从此被动画接管,
        //   连可见性切换都拉不回 1.0。Stop 表示动画结束后属性**回到本地值**(1)。
        var flash = new DoubleAnimation(1, 0.35, TimeSpan.FromMilliseconds(140))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(2),
            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
        };
        fe.BeginAnimation(OpacityProperty, flash);
    }

    // ------------------------------------------------------------ 消息页「点回复」定位评论(2026-12-04)

    /// <summary>评论首屏该向接口要的 seek_rpid(根评论); 0 = 普通首屏。</summary>
    private long ResolvePendingSeekRpid()
        => _pendingFocusRpid > 0
            ? (_pendingFocusRootRpid > 0 ? _pendingFocusRootRpid : _pendingFocusRpid)
            : 0;

    private void SchedulePendingCommentFocus()
    {
        if (_closing || _pendingFocusRpid <= 0) return;
        // ★ 首屏还在分帧追加: 目标可能只是"还没加进来", 这时去找会误判"首屏没命中"
        //   而去翻页(PageUntilPendingFoundAsync)。等追加完由 ScheduleCommentAppendChunk 再调一次。
        if (_commentAppendPending != null) return;
        // 楼中楼目标由 FocusNestedCommentAsync 单独处理, 不走"根评论列表"这条路
        if (_pendingFocusRootRpid > 0 && _pendingFocusRootRpid != _pendingFocusRpid) return;
        Dispatcher.BeginInvoke(new Action(TryApplyPendingCommentFocus),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 视频详情就绪后执行定位:
    ///  · 目标是楼中楼里的一条 → 直接按 root 拉取整条线程(不依赖首屏是否包含它);
    ///  · 目标就是根评论 → 等评论首屏(带 seek_rpid)加载后, 由
    ///    <see cref="TryApplyPendingCommentFocus"/> 定位。
    /// </summary>
    private async Task FocusPendingCommentAfterVideoReadyAsync()
    {
        var anchor = _pendingFocusRpid;
        var rootId = _pendingFocusRootRpid;
        if (anchor <= 0 || _closing || _aid <= 0) return;

        // 全屏 / 小窗 / 铺满状态下右侧信息栏是收起的: 先退掉这些模式, 否则评论根本看不见
        EnsureInfoPanelVisibleForFocus();

        // 确保停在评论页(复用同一条正在播的视频时, 可能还停在简介页)
        if (TabComments != null && TabComments.IsChecked != true) TabComments.IsChecked = true;

        if (rootId > 0 && rootId != anchor)
        {
            await FocusNestedCommentAsync(rootId, anchor);
            return;
        }
        // 根评论: 评论首屏会用 seek_rpid 定位; 加载完成的回调里会再调 TryApplyPendingCommentFocus
        if (_commentsLoaded) TryApplyPendingCommentFocus();
    }

    /// <summary>定位评论前确保右侧信息栏可见(全屏/小窗/铺满会把 InfoPanel 收起来)。</summary>
    private void EnsureInfoPanelVisibleForFocus()
    {
        if (_closing) return;
        if (!_isFullscreen && !_isMiniWindow && !_isFillWindow) return;

        if (_isFullscreen)
        {
            BeginPlacementTransition();
            _isFullscreen = false;
            ApplyFullscreen(false);
        }
        if (_isMiniWindow) ExitMiniWindow();
        if (_isFillWindow)
        {
            _isFillWindow = false;
            UpdateFillWindowButton();
        }
        ApplyInfoPanelState();
    }

    /// <summary>
    /// 定位一条楼中楼回复: 按 root_id 拉取该线程的回复(分页直到找到 anchor),
    /// 然后进「评论详情」把 anchor 滚进视野并弹出回复框。
    /// ★ 不依赖根评论是否出现在首屏 —— 通知里已经给了 root_id, 直接拉线程即可。
    /// </summary>
    private async Task FocusNestedCommentAsync(long rootId, long anchor)
    {
        var aidAtStart = _aid;
        var root = new CommentItem { Rpid = rootId };
        CommentItem? target = null;

        // 用户之前点开过这条线程: 先复用已加载的回复
        if (_commentItems.FirstOrDefault(c => c.Rpid == rootId) is { } existingRoot)
        {
            target = existingRoot.Replies.FirstOrDefault(r => r.Rpid == anchor);
            if (target != null) root = existingRoot;
        }

        var page = 1;
        var guard = 0;
        while (target == null && guard++ < 20)
        {
            var (ok, _, more) = await Svc.Api.GetReplyRepliesAsync(
                aidAtStart, rootId, pn: page, ps: 20, upperMid: _ownerMid);
            if (_closing || _aid != aidAtStart) return;
            if (!ok || more.Count == 0) break;

            foreach (var r in more)
                if (r.Rpid > 0 && root.Replies.All(x => x.Rpid != r.Rpid))
                    root.Replies.Add(r);
            page++;
            target = root.Replies.FirstOrDefault(r => r.Rpid == anchor);
            if (more.Count < 20) break;   // 最后一页
        }

        if (target == null)
        {
            _pendingFocusRpid = 0;
            _pendingFocusRootRpid = 0;
            Svc.Toast.Show("没能定位到这条评论, 可能已被删除");
            return;
        }

        _pendingFocusRpid = 0;
        _pendingFocusRootRpid = 0;
        root.ReplyCount = Math.Max(root.ReplyCount, root.Replies.Count);
        // 打开详情(不自动补全: 回复已经按需拉到目标所在页)
        ShowCommentDetail(threadRoot: root, focus: target, autoExpand: false);
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        ScrollDetailReplyToAndFlash(root, target);
    }

    /// <summary>
    /// 根评论定位: 首屏(带 seek_rpid)加载完成后, 在根评论列表里找到这条,
    /// 滚进视野 + 闪两下 + 弹出回复框。
    /// </summary>
    private void TryApplyPendingCommentFocus()
    {
        var anchor = _pendingFocusRpid;
        if (anchor <= 0 || _closing || !_commentsLoaded) return;
        // 楼中楼目标由 FocusNestedCommentAsync 单独处理, 这里只管根评论
        if (_pendingFocusRootRpid > 0 && _pendingFocusRootRpid != anchor) return;

        var target = _commentItems.FirstOrDefault(c => c.Rpid == anchor);
        if (target == null)
        {
            // 首屏没命中(seek_rpid 被忽略/评论在更深页): 继续翻页找
            _ = PageUntilPendingFoundAsync();
            return;
        }

        _pendingFocusRpid = 0;
        _pendingFocusRootRpid = 0;

        var fe = CommentList?.ItemContainerGenerator.ContainerFromItem(target) as FrameworkElement;
        if (fe == null && CommentList != null)
        {
            CommentList.UpdateLayout();
            fe = CommentList.ItemContainerGenerator.ContainerFromItem(target) as FrameworkElement;
        }
        if (fe != null)
        {
            fe.BringIntoView();
            RequestRestoreVisibleCommentCards(forceLayout: true);
            FlashCommentCard(fe);
        }
    }

    /// <summary>首屏没命中时继续翻页查找(有上限, 避免深坑无限请求)。</summary>
    private async Task PageUntilPendingFoundAsync()
    {
        var anchor = _pendingFocusRpid;
        if (anchor <= 0) return;
        var guard = 0;
        while (_pendingFocusRpid == anchor && _commentHasMore && guard++ < 8 && !_closing)
        {
            await LoadMoreCommentsAsync();
            RevealPendingComments(int.MaxValue);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
            if (_commentItems.Any(c => c.Rpid == anchor))
            {
                TryApplyPendingCommentFocus();
                return;
            }
        }
        if (_pendingFocusRpid == anchor)
        {
            _pendingFocusRpid = 0;
            _pendingFocusRootRpid = 0;
            Svc.Toast.Show("没能定位到这条评论, 可能已被删除");
        }
    }

    /// <summary>详情页里把某条回复滚进视野并高亮。</summary>
    private void ScrollDetailReplyToAndFlash(CommentItem root, CommentItem target)
    {
        if (_closing || !IsCommentDetailOpen || !ReferenceEquals(_detailThreadRoot, root)) return;
        var fe = DetailRepliesList?.ItemContainerGenerator.ContainerFromItem(target) as FrameworkElement;
        if (fe == null && DetailRepliesList != null)
        {
            DetailRepliesList.UpdateLayout();
            fe = DetailRepliesList.ItemContainerGenerator.ContainerFromItem(target) as FrameworkElement;
        }
        if (fe != null)
        {
            fe.BringIntoView();
            FlashCommentCard(fe);
        }
    }

    /// <summary>
    /// 让一张评论卡片闪两下 + **铺一层强调色底**（2026-12-04 用户报"跳过去没有高亮标记"）。
    /// 底色比单纯闪透明度更容易一眼看到"就是这一条"。
    /// </summary>
    private static void FlashCommentCard(FrameworkElement fe)
    {
        if (fe == null) return;

        var border = FindCommentCardBorder(fe);
        if (border != null)
        {
            try
            {
                // B 站粉 40% 透明, 深浅主题下都够醒目、又不遮住正文
                var brush = new SolidColorBrush(Color.FromArgb(0x66, 0xFB, 0x72, 0x99)) { Opacity = 0 };
                border.Background = brush;
                var glow = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200))
                {
                    AutoReverse = true,
                    RepeatBehavior = new RepeatBehavior(2),
                    FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
                };
                glow.Completed += (_, _) =>
                {
                    try { border.ClearValue(Border.BackgroundProperty); } catch { /* 卡片已回收 */ }
                };
                brush.BeginAnimation(Brush.OpacityProperty, glow,
                    HandoffBehavior.SnapshotAndReplace);
            }
            catch { /* 高亮失败不影响定位 */ }
        }

        // 再叠一个透明度脉冲, 滚动到位时观感更明确
        var flash = new DoubleAnimation(1, 0.35, TimeSpan.FromMilliseconds(160))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(3),
            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
        };
        fe.BeginAnimation(OpacityProperty, flash);
    }

    /// <summary>找到评论卡片模板根那颗带底部分隔线的 Border(用于高亮背景)。</summary>
    private static Border? FindCommentCardBorder(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Border b && b.BorderThickness.Bottom > 0) return b;
            var found = FindCommentCardBorder(child);
            if (found != null) return found;
        }
        return null;
    }

}

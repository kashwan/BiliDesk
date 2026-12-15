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

    // ===== 评论内容窗口: 离屏卡片的 FlowDocument/图片释放与恢复(手动虚拟化) =====

    // ------------------------------------------------------------ 评论内容窗口(2026-11-08, 2026-11-09 重做)
    //
    // ★ 无限加载 + 无虚拟化(容器不销毁)会让每条评论的 RichTextBox/FlowDocument
    //   永久常驻内存, 滚几十页后能涨到 100~200MB。这里按**滚动位置**释放离屏卡片的
    //   正文文档与图片, 回到视野附近再重建 —— 效果相当于手动虚拟化内容层。
    //   容器本身保留(只冻结高度), 所以滚动位置与列表版式都不变。
    //
    // ★★ 2026-11-09 三处修正(区间纯计算见 Helpers/Ui/CommentWindow.cs):
    //   ① 同步恢复视口内的卡片 —— 用户按住滚动条往上拖时, 不能等 120ms 定时器;
    //   ② 预取/释放区间从 ±4 屏收到 ±0.75 / ±2 屏, 不再一次重建几十条;
    //   ③ 向上滚动也要执行窗口扫描 —— 旧实现 `VerticalChange < 0` 直接 return,
    //      拖回上面时被释放的评论根本没人补, 才会"先空白随后刷新"。
    //
    // ★★★ 2026-11-17 修"热门评论区滑动卡顿"(四件事):
    //   ① CommentText 的 DPD 监听泄漏已修(见 CommentText.cs) —— 旧文档不再随轮次堆积;
    //   ② 预取从"每轮固定 4 张"改成**时间预算切片**(PrefetchBudgetMs), 剩余排下一帧;
    //   ③ 预取带按滚动方向偏置(前进方向缓冲更大, 卡片在进视野前就建好);
    //   ④ 释放扫描不再 O(n) 全列表 —— 用二分定位 ±2 屏边界, 只扫边界外侧。

    private readonly Dictionary<ContentPresenter, CommentCardParts> _commentCardParts = new();
    private DispatcherTimer? _commentContentWindowTimer;

    /// <summary>正在做窗口扫描(UpdateLayout 可能触发 ScrollChanged, 必须防重入)</summary>
    private bool _commentWindowUpdating;

    /// <summary>
    /// 最近的滚动方向(+1 下 / -1 上 / 0 未知), 预取带据此偏置。
    /// 由 OnInfoScrollChanged 按 VerticalChange 更新; 换列表/回顶时归零。
    /// </summary>
    private int _commentScrollDirection;

    /// <summary>
    /// 最近一次评论区滚动的时间戳。
    /// ★ 2026-12-11: 离屏释放默认只在滚动停手之后才做 —— 滚动中反复换模板/重建 FlowDocument
    ///   会让 PTS 每 120ms 重排一批段落, 既是“滚动时字一直发虚、停手才清楚”的节拍来源,
    ///   也是 TextParaClient “Line length is out of sync” FailFast 的成因。
    /// </summary>
    private long _lastCommentScrollAt;

    /// <summary>
    /// 本滚动会话里被推迟的“释放+内存回收”: 等停手后再做(见 <see cref="CommentReleaseIdleMs"/>)。
    /// </summary>
    private bool _commentReleaseDeferred;

    /// <summary>自上次内存回收以来“有释放”的轮数(连续滚动时的兜底, 见 CommentReleasesPerTrim)。</summary>
    private int _commentReleasesSinceTrim;

    /// <summary>停手多久后允许“放开手”释放离屏评论内容(毫秒)。</summary>
    private const int CommentReleaseIdleMs = 600;

    /// <summary>
    /// 卡片必须在释放带外**连续**待这么久才真的换模板/重建(毫秒) —— 迟滞。
    /// ★ 来回滚动时卡片会在 ±2 屏边界反复穿越, 每穿一次就是一次模板换装 + FlowDocument 重建
    ///   (实测单条正文在 50 秒内被重建 10 次)。加 2~3 拍确认后, 边界抖动不再换装;
    ///   停手后一直在带外的卡片照样会被放掉。
    /// </summary>
    private const int CommentReleaseDebounceMs = 300;

    /// <summary>仍在滚动(距上次滚动小于这个毫秒数)时, 预取每轮的张数上限降到 <see cref="PrefetchBurstScrolling"/>。</summary>
    private const int ScrollingPrefetchWindowMs = 200;

    /// <summary>滚动中预取每轮的硬上限(空闲档是 <see cref="CommentWindow.PrefetchBurst"/>=4)。</summary>
    private const int PrefetchBurstScrolling = 2;

    /// <summary>连续滚动期间累计多少轮“有释放”就强制回收一次内存(后台 GC, 不停 UI)。</summary>
    private const int CommentReleasesPerTrim = 60;

    /// <summary>滚动中每轮释放的硬上限(张)。给长评论区一个下限收敛速度, 同时把滚动期重建量压住。</summary>
    private const int CommentReleaseScrollMaxCards = 4;

    /// <summary>停手后每轮释放的硬上限(张)。仍受 <see cref="CommentWindow.PrefetchBudgetMs"/> 预算切片, 超出排下一拍。</summary>
    private const int CommentReleaseIdleMaxCards = 24;

    /// <summary>
    /// 是否允许**滚动中**就释放离屏内容。默认关(旧行为), 环境变量
    /// <c>BILIDESK_COMMENT_RELEASE_SCROLLING=1</c> 可恢复 —— 给实机 A/B 用。
    /// </summary>
    private static readonly bool ReleaseCommentWhileScrolling =
        Environment.GetEnvironmentVariable("BILIDESK_COMMENT_RELEASE_SCROLLING") == "1";

    /// <summary>
    /// 诊断开关(默认关): <c>BILIDESK_COMMENT_DEBUG=1</c> 时把每轮内容窗口的
    /// 恢复/预取/释放结果写进 player-debug, 排查“卡住/崩溃前它在干什么”。
    /// </summary>
    private static readonly bool CommentWindowDebugLog =
        Environment.GetEnvironmentVariable("BILIDESK_COMMENT_DEBUG") == "1";

    /// <summary>
    /// A/B 开关(默认关): <c>BILIDESK_NO_COMMENT_RELEASE=1</c> 完全不做离屏内容释放。
    /// 用来判定崩溃/发虚是否来自释放-恢复这条链。
    /// </summary>
    private static readonly bool NoCommentRelease =
        Environment.GetEnvironmentVariable("BILIDESK_NO_COMMENT_RELEASE") == "1";

    /// <summary>
    /// 上一轮预取因时间预算用尽被截断: 不等 120ms 定时器, 立刻排下一帧继续补。
    /// ★ 用独立标志合并调度, 连续截断也只排一个回调。
    /// </summary>
    private bool _commentPrefetchContinueScheduled;

    /// <summary>一张评论卡片的可释放部件(正文/图片)</summary>
    private sealed class CommentCardParts
    {
        public CommentText[] Texts = Array.Empty<CommentText>();
        public Border[] Covers = Array.Empty<Border>();
        public bool Released;

        /// <summary>第一次被判定“在释放带外”的时间戳(0 = 当前不在带外)。见 CommentReleaseDebounceMs。</summary>
        public long OutsideSince;

        /// <summary>离屏时被换下来的原模板(换模板 = 销毁整棵卡片视觉树, 比只清文档更省内存)</summary>
        public DataTemplate? OriginalTemplate;
        public bool TemplateSwapped;
    }

    private DataTemplate? _commentPlaceholderTemplate;

    /// <summary>离屏评论用的空模板(见 PlayerWindow.xaml 的 CommentPlaceholderTemplate)</summary>
    private DataTemplate? CommentPlaceholderTemplate
        => _commentPlaceholderTemplate ??=
            TryFindResource("CommentPlaceholderTemplate") as DataTemplate;

    private async Task LoadCommentsAsync(bool force = false)
    {
        if (_closing) return;
        // ★ 记住发起时的 aid: 网络回来时用户可能已经换片了。没有这道的话,
        //   上一条视频的评论会灌进新视频(列表/条数/排序入口全是旧的)。
        var aidAtStart = _aid;
        // 消息页定位评论: 首屏让接口直接回"包含这条评论的那一页"(没有定位目标时为 0)
        var seekRpid = ResolvePendingSeekRpid();
        PlayerLog.Write($"\n[Comments] start aid={aidAtStart} loaded={_commentsLoaded} force={force} seek={seekRpid}\n");
        // force: 刚发表完评论要重新拉一次(rpid/楼层/审核状态本地编不出来)。
        // 但"看过就不再拉"这个短路必须保留 —— 切 Tab 会反复调到这里, 不短路就是白刷接口。
        // ★ 切换排序必须走 force=true: 它要的就是"同一份数据换个顺序重拉"。
        // ★★ 2026-11-05 修"评论详情页点 热门/时间 被退回评论区":
        //    这里原来无条件 CloseCommentDetail() —— 用户明明是在详情页里点的排序,
        //    结果刚点亮按钮就被弹回顶层列表, 看起来像"点一下退出了详情"。
        //    force 的两个来源要区别对待:
        //      · 切换排序: 详情页必须留在原地(详情页的 DataContext 是 _detailThreadRoot
        //        这个**对象**本身, 重拉只替换 CommentList.ItemsSource, 不碰它);
        //      · 发表评论后刷新: 在详情页里发表走的是"回复"分支(ReloadThreadRepliesAsync),
        //        走不到这里; 真走到这里时详情页本来就没开, 所以保留现场也不会留旧内容。
        //    换视频/切 tab/主动返回这些需要关详情的地方, 由各自调用方显式 CloseCommentDetail()。
        if (_commentsLoaded && !force) { CommentHint.Text = "已加载"; return; }
        if (aidAtStart <= 0)
        {
            CommentHint.Text = _isLocalPlayback ? "本地文件没有评论" : "未获取到视频 aid";
            UpdateCommentSortUi(visible: false);
            return;
        }
        // 冷却中: 不再发请求(见字段区的说明)。提示里带倒计时, 到点自动重试。
        if (CommentCooldownActive(out _))
        {
            ShowCommentCooldown();
            return;
        }
        // 这一代列表开始: 在途的翻页请求从此作废(见 _commentListVersion)
        var versionAtStart = ++_commentListVersion;
        // 首屏/刷新期间禁止翻页: 否则用户滚动时可能拿旧的游标去请求第二页
        _commentLoadingMore = true;
        _commentPending.Clear();
        _commentLoadMoreFailed = false;
        CommentLoadingRing.Visibility = Visibility.Visible;
        // 骨架: 只在"列表里一条都没有"时铺 —— 刷新(force)时旧评论还在,
        // 把一屏评论遮成灰块比转圈更糟。判据与 SkeletonPolicy.ShouldShow 一致。
        CommentSkeleton.IsActive = _commentItems.Count == 0;
        CommentHint.Text = force ? "正在刷新评论…" : "加载评论中…";
        // 重拉期间先把两个词收起来: 否则"正在刷新评论…"右边还挂着可点的排序词, 会出现
        // "点一下又刷新一次"的连点窗口期。
        UpdateCommentSortUi(visible: false);
        // 本次排序先按用户偏好; 若后面回退成时间, 在回调里改 _effectiveCommentSort
        _effectiveCommentSort = _commentSort;
        try
        {
            var (cmtOk, cmtErr, list, total, nextCursor, isEnd) =
                await Svc.Api.GetCommentsAsync(aidAtStart, 30, _commentSort, upperMid: _ownerMid,
                    seekRpid: seekRpid);
            // 实际拿到的列表按哪个顺序排(热门的"空列表回退"会把它改成 2)。
            // ★ 不回写 _commentSort: 那是用户跨视频记住的偏好, 不能因为一个视频热门为空
            //   就永久改成时间; 排序入口只按本次实际顺序点亮。
            var displaySort = _commentSort;
            // ★★ 2026-11-04 修"评论区只显示置顶一条"(BV1Nxxr6oES2 实测):
            //   该视频 mode=3(热门) 的 data.replies 是**空数组**, 只剩 data.top 里的置顶;
            //   同一时刻 mode=2(时间) 能正常返回 14 条。接口不给热门列表, 不是我们解析错。
            //   这里在"热门 + 只剩置顶"时按时间重拉一次, 排序入口切到「时间」——
            //   否则热门一直亮着、列表却只有置顶, 用户会以为评论区坏了。
            //
            // ★★ 2026-11-09 修 BV1irxX6LE9R "评论显示不全":
            //   该视频 mode=3 返回的是 **置顶 + 1 条回复**(共 2 条), 而 all_count=3668。
            //   旧判据 `list.Count <= 1` 只覆盖"只剩置顶", 碰到"置顶 + 少量回复"就不回退,
            //   用户在热门排序下只能看到两条评论。
            //   ⇒ 只要热门页的**非置顶根评论**少得明显不正常(不到半页 / 少于总条数),
            //     就按时间重拉一页做对比; 时间页更多才替换。这样既修好"2 条"的极端情况,
            //     也不会在热门正常返回一整页时误切排序。
            var hotRootCount = list.Count(c => !c.IsPinned);
            if (cmtOk && _commentSort == 3 && CommentWindow.ShouldFallbackHot(hotRootCount, total))
            {
                var (fbOk, _, fbList, fbTotal, fbNext, fbEnd) =
                    await Svc.Api.GetCommentsAsync(aidAtStart, 30, 2, upperMid: _ownerMid,
                        seekRpid: seekRpid);
                if (fbOk && fbList.Count > list.Count && _commentSort == 3)
                {
                    PlayerLog.Write(
                        $"[Comments] hot fallback aid={aidAtStart} hotRoots={hotRootCount} " +
                        $"total={total} -> timeRoots={fbList.Count}\n");
                    list = fbList;
                    if (fbTotal > 0) total = fbTotal;
                    // 回退成时间后, 翻页游标也必须跟着这一份列表走
                    nextCursor = fbNext;
                    isEnd = fbEnd;
                    cmtOk = true;
                    cmtErr = null;
                    displaySort = 2;
                }
            }
            await Dispatcher.InvokeAsync(() =>
            {
                if (_closing || _aid != aidAtStart || _commentListVersion != versionAtStart) return;
                // 首屏/刷新: 整份集合换掉(翻页走 LoadMoreCommentsAsync, 只追加)
                // 容器会被重新生成/复用: 先把离屏时换掉的模板与冻结高度还原,
                // 否则新评论会沿用占位模板, 整页变空白。
                ResetCommentCardParts();
                _commentItems.Clear();
                _commentAppendPending = null;
                var fresh = new System.Collections.Generic.List<CommentItem>(list.Count);
                foreach (var c in list)
                {
                    // 置顶评论经常同时出现在 replies 里, 按 rpid 去重, 免得同一层楼挂两遍
                    if (c.Rpid > 0 && !_commentSeenRpids.Add(c.Rpid)) continue;
                    fresh.Add(c);
                }
                // ★★★ 2026-12-09(性能): 一次塞 30 条重卡片(每项一个 RichTextBox + FlowDocument)
                //   会让整页排版卡住 1 秒以上(实测 p95≈1.25s, 最坏累计 5s)。先同步放一屏的头几条
                //   把高度/滚动撑起来, 其余排到 Background 每帧 8 条 —— 用户看到的是一两帧内
                //   陆续补齐, 而不是整窗停一下。分帧期间底部"自动补页"要等追加完再判断,
                //   否则会按"半截列表"算到底而多拉一页。
                var head = Math.Min(CommentAppendFirstChunk, fresh.Count);
                for (var i = 0; i < head; i++) _commentItems.Add(fresh[i]);
                if (!ReferenceEquals(CommentList.ItemsSource, _commentItems))
                    CommentList.ItemsSource = _commentItems;
                if (fresh.Count > head) BeginCommentAppend(fresh, head);
                // ★ 事件流水(2026-11-28): 整份评论集合换掉会触发整列表重新排版,
                //   评论多的时候是已知最慢的 UI 路径之一。
                //   ★ 这里**只记流水, 不打 BeginUiOperation 标记**: 赋值只是把布局标脏,
                //     真正的排版发生在随后 WPF 自己那一轮布局里 —— 用 using 包住这行
                //     根本包不到它, 只会给人"这条路径已经覆盖了"的错觉。
                DiagnosticsState.Note($"评论列表已更新({_commentItems.Count} 条)");
                _commentNext = nextCursor;
                _commentHasMore = !isEnd && nextCursor > 0;
                _commentLoadMoreFailed = false;
                _commentLoadingMore = false;
                // ★ 失败时不要标记"已加载": 否则下次切回评论 tab 会被
                //   `_commentsLoaded && !force` 短路, 网络抖动一次就再也刷不出来。
                _commentsLoaded = cmtOk;
                _commentTotal = total;
                // tab 小标签的兜底: view 接口没给 stat.reply(个别稿件/风控降级)时,
                // 用评论区返回的根评论总数顶上 —— 只在标签还是空的时候填, 不覆盖更准的那个数
                if (cmtOk && total > 0 && !HasCommentCountBadge) UpdateCommentCountBadge(total);
                _effectiveCommentSort = displaySort;
                // 热门没数据回退成时间时, 详情页里的楼中楼也要跟着换回"时间"顺序:
                // 否则按钮亮的是「时间」, 眼前回复还是「热门」序。
                if (IsCommentDetailOpen) SortDetailReplies();
                CommentLoadingRing.Visibility = Visibility.Collapsed;
                // 骨架收掉: 数据(或"暂无评论"/失败提示)已经上屏, 灰块该退场了。
                // ★ 不判 list.Count: 空评论也要收, 否则一屏假评论会盖在"暂无评论"上面。
                CommentSkeleton.IsActive = false;
                // ★ 命中 IP 限流: 不要再把裸错误文案丢给用户, 进入冷却并显示倒计时。
                //   冷却结束后由 OnCommentCooldownTick 自动重试(见字段区说明)。
                if (!cmtOk && IsCommentRateLimitError(cmtErr))
                {
                    EnterCommentRateLimitCooldown();
                }
                else
                {
                    ClearCommentCooldown();
                    // ★ 原来"接口失败"和"这视频真的一条评论都没有"都显示"暂无评论" ——
                    //   网络失败被伪装成了正常状态。现在失败时说清原因。
                    // ★ 条数用接口给的**总数**(_commentTotal), 不再拿 list.Count —— 一页只拉 30 条,
                    //   拿它当总数的话几千条评论的视频会显示成"共 30 条评论"。总数缺失(0)时才回落到本页条数。
                    CommentHint.Text = !cmtOk ? (cmtErr ?? "评论加载失败")
                        : list.Count == 0 ? "暂无评论"
                        : $"共 {VideoItem.FormatCount(total > 0 ? total : list.Count)} 条评论";
                }
                // 只有真的加载成功且有评论, 排序入口才出现
                // ★ 详情页开着时不受"列表为空/失败"影响: 用户还在详情页里,
                //   此时把排序入口收起来等于把"切回另一个排序"的退路也一起藏了。
                // ★ 传 displaySort: 热门回退成时间时, 让「时间」亮起来与列表实际顺序一致
                UpdateCommentSortUi(visible: cmtOk && (list.Count > 0 || IsCommentDetailOpen), sortOverride: displaySort);
                UpdateCommentMoreUi();
                // 内容不足一屏(窗口很高 / 评论很短)时 ScrollChanged 不会触发,
                // 主动检查一次, 否则用户看到的就是"只有这一页, 也滑不动"。
                ScheduleCommentAutoLoad();
                QueueCommentContentWindow();
                // 消息页定位评论: 首屏刚填充完, 排到布局之后再滚动/高亮/弹回复
                if (_pendingFocusRpid > 0) SchedulePendingCommentFocus();
            });
        }
        catch
        {
            if (_closing || _aid != aidAtStart || _commentListVersion != versionAtStart) return;
            CommentLoadingRing.Visibility = Visibility.Collapsed;
            CommentSkeleton.IsActive = false;
            CommentHint.Text = "评论加载失败";
            _commentLoadingMore = false;
            // 详情页里切换排序失败时保留两个排序词: 否则用户被卡在详情页,
            // 连"再点一次重试/切回原排序"的入口都没有了。
            UpdateCommentSortUi(visible: IsCommentDetailOpen);
            UpdateCommentMoreUi();
        }
    }

}

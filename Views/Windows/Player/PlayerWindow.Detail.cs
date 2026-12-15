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
/// ★ 2026-12-06 由 <c>PlayerWindow.Loading.cs</c> 拆出（纯移动、零逻辑改动）。本文件：简介折叠 / 视频标签 / 相关视频。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    // ------------------------------------------------------------ 简介折叠 + 相关视频(2026-10-12)

    /// <summary>点相关视频卡片: 换成那个视频</summary>
    public RelayCommand PlayRelatedCommand { get; }

    /// <summary>简介是否处于"展开"态。默认 false = 折叠(短简介看不出来, 长简介默认收起)。</summary>
    private bool _descExpanded;

    /// <summary>相关视频的加载代次: 换片后作废上一片的在飞请求</summary>
    private int _relatedGen;

    /// <summary>
    /// 「展开简介」按钮。
    ///
    /// ★ 折叠判据抽在 <see cref="DescFoldPolicy"/>: "要不要折 / 按钮出不出现 / MaxHeight 给多大"
    ///   是**一组**结论, 拆开写必然自相矛盾(比如按钮藏了但 MaxHeight 还夹着 108)。
    ///
    /// ★★ 测量部分必须遵守两条顺序约束:
    ///   ① 判据是"文本**不限高**时需要多高", 所以 Measure 之前**必须先把 MaxHeight 摘掉**:
    ///      WPF 的 Measure 会遵守 MaxHeight —— 折叠态下 MaxHeight 就是 108,
    ///      于是 DesiredSize.Height 拿回来恒等于 108, 与阈值比较永远不成立
    ///      ⇒ 按钮**永远不出现**(实测: 40 行简介 + 展开按钮 Collapsed + DesiredHeight=108)。
    ///   ② try/finally 不能省: Measure 抛异常时若没装回去, 简介就会永远失去高度上限(撑满整屏)。
    /// ★ 另一个容易写错的替代品是读 ActualHeight: 折叠态下它也被 MaxHeight 夹住,
    ///   同样永远判不出"超没超"。必须用无上限的那次测量。
    /// ★ 宽度未知(窗口还没布局)时直接隐藏按钮: 那时的 0 宽度会算出 0 高度,
    ///   判成"不溢出"就对了, 但纯属巧合, 所以这里显式处理而不是让它自然走完。
    /// ★★ 关掉「显示相关视频」时**在宽度判据之前**就展开: 此时简介不再需要为下方的
    ///   推荐列表让位置(用户 2026-11-16 报的"关了相关视频, 简介还是折着")。
    ///   提前处理也保证"在评论 tab 上改设置"时同样生效 —— 那一刻宽度是 0, 走宽度早退
    ///   会把旧的 MaxHeight 留在那里, 切回简介 tab 先看到一个仍然折着的简介。
    /// </summary>
    private void UpdateDescFold()
    {
        if (DescText == null || BtnDescFold == null) return;

        if (!Svc.Settings.ShowRelatedVideos)
        {
            // 不测量(needed 传 0 即可): 结果与简介多长无关, 永远是"整段展开 + 无按钮"。
            ApplyDescFoldResult(DescFoldPolicy.Decide(relatedVisible: false, _descExpanded, 0));
            return;
        }

        var width = DescText.ActualWidth;
        if (width <= 1)
        {
            // 还没量到宽度: 先不显示。等布局跑完由 SizeChanged 再调一次。
            BtnDescFold.Visibility = Visibility.Collapsed;
            return;
        }

        // ★ 临时摘掉 MaxHeight 再量 —— 见方法说明。try/finally 不能省。
        var needed = 0d;
        try
        {
            DescText.MaxHeight = double.PositiveInfinity;
            DescText.Measure(new Size(width, double.PositiveInfinity));
            needed = DescText.DesiredSize.Height;
        }
        finally
        {
            // 先装回折叠态的上限; 真正的值由下面 ApplyDescFoldResult 统一写。
            // 不装回的话, 一旦下面抛异常, 简介就永远没有高度上限了。
            DescText.MaxHeight = DescFoldPolicy.CollapsedHeight;
        }

        ApplyDescFoldResult(DescFoldPolicy.Decide(relatedVisible: true, _descExpanded, needed));
    }

    /// <summary>
    /// 应用 <see cref="DescFoldPolicy"/> 的结论(状态 + MaxHeight + 按钮可见性 + 文案)。
    /// ★ 三个值一起写: 只改其中一个就会出现"按钮藏了简介还折着"这类半截状态。
    /// </summary>
    private void ApplyDescFoldResult(DescFoldPolicy.Result result)
    {
        _descExpanded = result.Expanded;
        DescText.MaxHeight = result.MaxHeight;
        BtnDescFold.Visibility = result.ShowButton ? Visibility.Visible : Visibility.Collapsed;
        ApplyDescFoldText();
    }

    /// <summary>
    /// 「展开/收起」那行文字的**唯一**写法点(文案 + 箭头一起换方向)。
    ///
    /// ★ 为什么单独抽出来: 文案与箭头(Path 的 Tag)必须在**同一次**调用里同步更新,
    ///   而它们分属两个不同的对象(TextBlock 与 Path)。留在 UpdateDescFold 里就地写没问题,
    ///   但一旦以后新增第二个入口(比如键盘快捷键/右键菜单)忘了改箭头方向,
    ///   就会出现"点了展开, 文字说收起、箭头还朝下"这种自相矛盾的按钮。
    /// ★ 箭头是 Themes/Styles.xaml 里的 FoldChevronStyle: 一个**向下的 chevron**,
    ///   展开时靠 Tag=True 触发 180° 翻转 —— 不是换成另一个字符, 所以两个状态的
    ///   墨迹尺寸与基线完全一致(旧版 ⌄/⌃ 会上下跳)。
    /// </summary>
    private void ApplyDescFoldText()
    {
        if (BtnDescFoldLabel != null) BtnDescFoldLabel.Text = _descExpanded ? "收起简介" : "展开简介";
        // Tag=True 时 FoldChevronStyle 把箭头翻 180°(朝上 = 收起)
        if (BtnDescFoldGlyph != null) BtnDescFoldGlyph.Tag = _descExpanded;
        if (BtnDescFold != null) BtnDescFold.ToolTip = _descExpanded ? "收起简介" : "展开完整简介";
    }

    /// <summary>展开/收起简介</summary>
    private void OnDescFoldClick(object sender, RoutedEventArgs e)
    {
        _descExpanded = !_descExpanded;
        UpdateDescFold();
        // 展开后要把焦点挪开: 按钮在浅色主题下有焦点框, 停在上挺难看;
        // 而且按空格(播放/暂停)会打在按钮上而不是视频。
        DescText.Focus();
    }

    // ------------------------------------------------------------ 视频标签(issue #98)

    /// <summary>
    /// 异步取当前视频的标签并挂到信息栏(2026-11-20, issue #98)。
    /// ★ 与相关视频/字幕同款: 不 await 在起播链里; 失败静默 —— 标签只是补充信息,
    ///   不能因为它没拿到就让标题/简介/播放出问题。
    /// ★ 代次闸门: 用户连点两个视频时, 慢的那份标签不能盖到新视频上。
    /// </summary>
    private async Task LoadVideoTagsAsync(int gen, string bvid)
    {
        if (_closing || string.IsNullOrEmpty(bvid)) return;

        var (ok, _, tags) = await Svc.Api.GetVideoTagsAsync(bvid);
        if (_closing || gen != _loadGen) return;
        if (TagList == null) return;

        if (!ok || tags.Count == 0)
        {
            TagList.ItemsSource = null;
            TagList.Visibility = Visibility.Collapsed;
            return;
        }
        TagList.ItemsSource = tags;
        TagList.Visibility = Visibility.Visible;
    }

    /// <summary>换片 / 直播 / 本地文件时先把标签收掉, 免得停在上一片视频的 tag 上。</summary>
    private void ClearVideoTags()
    {
        if (TagList == null) return;
        TagList.ItemsSource = null;
        TagList.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 点标签 = 用 BiliDesk 自己的搜索页搜这个标签(2026-11-20, issue #98)。
    ///
    /// ★ 不走内置浏览器: 标签点开就是要看这个标签下的视频, 在应用内搜出来的就是原生卡片,
    ///   点开直接进原生播放器; 跳 WebView2 反而要重新加载网页、还得再点一次才能播。
    /// ★ 主窗口正常存在时走 <see cref="MainWindow.NavigateToSearch"/>: 切到搜索页、不新开窗口,
    ///   并把最小化的主窗口还原到前台。极端情况(启动早期/主窗口未登记)退回独立搜索窗口 ——
    ///   那条路同样是原生 SearchPage, 仍然不碰 WebView。
    /// </summary>
    private void OnTagClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || tag.Length == 0) return;

        if (SvcWindow.Main is { } main)
        {
            main.NavigateToSearch(tag);
            return;
        }

        Svc.Navigate?.OpenSearch(tag);
    }

    /// <summary>
    /// 载入当前视频的相关视频。
    ///
    /// ★★ 2026-10-13 用户报"相关视频只有 8 个, 添加更多视频, 往下滑刷新":
    ///   接口一次就返 40 条且翻页无效(实测 ps/pn 都不影响, 见 GetRelatedAsync 的说明),
    ///   所以这里把**全量 40 条**存在 <see cref="_relatedAll"/>, 界面只挂前
    ///   <see cref="RelatedPageSize"/> 条; 滚到附近时由 <see cref="ShowMoreRelated"/>
    ///   再补一批。列表用 <see cref="_relatedItems"/> 这个 ObservableCollection, 追加即刷新,
    ///   不重排已有卡片(详见该字段的说明)。
    /// </summary>
    private async Task LoadRelatedAsync(string bvid)
    {
        if (_closing || string.IsNullOrEmpty(bvid)) return;

        // ★ 两个用途, 两个开关, 互不替代(2026-11-19):
        //   ① 「显示相关视频」—— 决定信息栏里**看不看得到**这一块;
        //   ② 「自动连播」     —— 把同一份列表固定成**播放队列**(见 PlayerWindow.Autoplay)。
        //   所以关掉显示时**仍然要请求**, 只是不往界面上挂。两个都关才一个请求都不发。
        var showPanel = Svc.Settings.ShowRelatedVideos;
        var needQueue = Svc.Settings.AutoPlayNext;
        if (!showPanel && !needQueue)
        {
            // ClearRelatedPanel 还会让在途请求的 gen 作废, 双保险。
            ClearRelatedPanel();
            return;
        }

        // 直播/本地文件没有"相关视频"这回事(见 LoadLiveAsync 里对 DescText 的处理)
        if (RelatedPanel == null || RelatedList == null) return;

        var gen = ++_relatedGen;

        // 先清空再转圈: 不清的话上一次的卡片会一直挂在界面上, 而那批推荐与当前视频无关。
        _relatedAll = new List<VideoItem>();
        _relatedShown = 0;
        ClearRelatedItems();
        if (showPanel)
        {
            if (!ReferenceEquals(RelatedList.ItemsSource, _relatedItems))
                RelatedList.ItemsSource = _relatedItems;
            RelatedPanel.Visibility = Visibility.Visible;
            RelatedLoadingRing.Visibility = Visibility.Visible;
            // 骨架: 面板刚被清空过, 这里必为空, 直接置 true; 与右上角小转圈并存
            // (转圈占标题行, 骨架占列表区, 不冲突)。
            RelatedSkeleton.IsActive = true;
            RelatedHint.Text = "正在加载…";
        }

        var (ok, err, items) = await Svc.Api.GetRelatedAsync(bvid);
        // 代次比对: 换片后这批结果就不属于当前视频了, 丢掉(与 ClearDanmaku 那套同款闸门)
        if (_closing || gen != _relatedGen) return;

        if (showPanel)
        {
            RelatedLoadingRing.Visibility = Visibility.Collapsed;
            RelatedSkeleton.IsActive = false;
            RelatedHint.Text = "";
        }

        if (!ok || items == null || items.Count == 0)
        {
            // ★ 失败/为空时把整块藏起来, 而不是留一个空标题 + 一句报错:
            //   "相关视频"下面是空的比不显示更糟(看着像功能坏了)。
            //   真的想给用户一个交代, 那该走 Toast, 而这属于后台补充信息, 不该打扰。
            if (showPanel) RelatedPanel.Visibility = Visibility.Collapsed;
            // 保持位置的换片拿不到新推荐时，收起占位并按新内容夹取一次。
            if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore(allowMoreRelated: false);
            // 只写 errors.txt 不弹窗: 相关视频是后台补充信息, 失败不该打断看片。
            // 包一层 Exception 是因为 App.ReportError 只收 Exception(它的唯一用途就是落盘),
            // 这里不去动那个公共签名 —— 加一个 string 重载会让人以为"失败可以不记录"。
            App.ReportError(new InvalidOperationException($"相关视频加载失败({bvid}): {err ?? "未知错误"}"));
            return;
        }

        _relatedAll = items;

        // 自动连播: 这份列表就是"固定播放队列"(只有会话起点那一份会被采纳, 见实现说明)
        ApplyAutoPlayVideoChain(bvid, items);

        // 播完页可能正显示着(用户在播完页上改了设置/换了片又重新播完): 推荐网格同步刷新。
        if (_endPageVisible) RefreshEndRelated();

        if (showPanel)
        {
            // 先挂第一批(与旧行为一致: 打开播放器先看到 8 条, 不一下铺满 40 条)
            _relatedShown = Math.Min(RelatedPageSize, items.Count);
            AppendRelatedRange(0, _relatedShown);
            if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore();

            // 相关接口(archive/related)与热门同构, 字段表里没有 is_followed:
            // 卡片先出来, 再异步补「已关注」标签(与搜索页同一套做法)。
            // ★ 面板不显示时这一步纯属白打一次接口, 跳过。
            MarkRelatedFollowedAsync(items, gen).Forget();
        }
    }

    /// <summary>
    /// 相关视频展示后, 异步给卡片补「已关注」标签(2026-11-14)。
    ///
    /// 相关接口不下发 is_followed, 只能拿本批作者的 mid 去
    /// <see cref="ApiClient.GetFollowedMidsAsync"/> 批量问一次(一次最多 40 个,
    /// 而接口正好一次返 40 条)。三条约束与搜索页完全一致:
    ///   · **不挡列表**: 卡片先出来, 关注状态回来后再改 IsAuthorFollowed ——
    ///     VideoItem 带 INPC, 标签会自己出现, 不需要重挂 ItemsSource;
    ///   · **按代次丢弃**: 换片后在飞的这批 mid 已经不属于当前视频, 直接跳过;
    ///   · **失败静默**: 未登录时这个接口本来就是 -101, 标签只是装饰。
    ///
    /// ★ 给**整批 40 条**打标而不是只给首屏 8 条: ShowMoreRelated 后续补的是同一批
    ///   条目对象, 标签已经在数据上, 滚到第 9 条时不会又变回没有。
    /// </summary>
    private async Task MarkRelatedFollowedAsync(IReadOnlyList<VideoItem> items, int gen)
    {
        if (_closing || !Svc.Session.HasLogin || items.Count == 0) return;

        var mids = items.Where(i => i.OwnerMid > 0)
                        .Select(i => i.OwnerMid)
                        .Distinct()
                        .ToList();
        if (mids.Count == 0) return;

        var (ok, _, followed) = await Svc.Api.GetFollowedMidsAsync(mids);
        if (!ok || followed.Count == 0) return;

        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (_closing || gen != _relatedGen) return;
            foreach (var item in items)
            {
                // 只置 true: 条目初始都是 false, 没有"取消关注"需要同步回去的场景。
                if (followed.Contains(item.OwnerMid)) item.IsAuthorFollowed = true;
            }
        });
    }

    /// <summary>
    /// 设置页「显示相关视频」开关变化。
    ///
    /// ★ 关闭: 立即清空并隐藏整块 —— 不等换片, 否则用户改完设置看不到任何反应。
    /// ★ 打开: 当前是在线视频就重新加载; 直播/本地文件没有 bvid(或已标记本地播放),
    ///   本来就没有相关视频, 直接跳过。
    /// ★ 重新加载走 LoadRelatedAsync 的代次闸门: 快速开关两次也只保留最后一次结果。
    /// ★★ 简介折叠与相关视频是**联动**的(2026-11-16): 关掉后简介不再需要让位置,
    ///   要立刻整段展开; 重新打开后恢复折叠。所以这里必须先重算一次折叠 ——
    ///   否则改了设置, 推荐列表没了、简介却还折着, 信息栏里平白多出一个「展开简介」。
    /// </summary>
    private void OnRelatedVideosSettingChanged()
    {
        if (_closing) return;
        // ★ 放在分支之前: 两个方向都要重算(关掉 → 展开, 打开 → 重新按 6 行折叠)。
        UpdateDescFold();
        if (!Svc.Settings.ShowRelatedVideos)
        {
            ClearRelatedPanel();
            // 播完页同样要跟着收起推荐区(用户明确说过不想看推荐)。
            if (_endPageVisible) RefreshEndRelated();
            if (IsRestoringInfoScrollForCurrentVideo) FinishInfoScrollRestore(restoreOffset: false);
            return;
        }
        if (_isLive || _isLocalPlayback || string.IsNullOrEmpty(_currentBvid)) return;
        _ = LoadRelatedAsync(_currentBvid);
    }

    /// <summary>
    /// 信息栏滚动: 滚到相关视频附近时把下一批补上(用户要求"往下滑刷新出更多相关视频")。
    ///
    /// ★ 判据是"相关视频列表的**底部**离视口底部还有不到一屏", 不是"滚到底":
    ///   等用户真的滚到最底才补, 会先出现"列表空了半屏"的空白期, 看着像没有了。
    /// ★ 只在往下滚的方向补: 往上滚回来时不该再 append(已经补过的就在那儿)。
    ///   <see cref="ShowMoreRelated"/> 本身幂等, 这里加方向判断是省掉无谓的 ItemsSource 重挂 ——
    ///   每次重挂都会让 ItemsControl 重新生成全部容器, 一屏卡片会闪一下。
    /// </summary>
    private void OnInfoScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_closing) return;
        if (sender is not ScrollViewer sv) return;
        if (e.VerticalChange != 0 && PagesPopup != null && PagesPopup.IsOpen)
            PagesPopup.IsOpen = false;
        // 历史换片保持位置期间，占位高度与新列表的 extent 变化都是程序性的。
        // 这时不能顺手补页/加载评论，否则会在恢复前继续改变新列表高度。
        if (IsRestoringInfoScrollForCurrentVideo)
        {
            UpdateCommentBackToTop(sv);
            return;
        }
        // 回到顶部要先于"往上滚就返回"判定: 往上滚回阈值以内时它也要熄灭
        UpdateCommentBackToTop(sv);
        // issue #89: 向下滚时把右下角工具列淡出, 别让它一直压着评论最右侧几列字
        UpdateCommentFabAutoHide(e);

        // ★★ 评论内容窗口必须**两个方向都处理**(2026-11-09):
        //   旧实现 `VerticalChange < 0` 直接 return, 向上滚动时既不恢复也不释放 ——
        //   用户按住滚动条拖回已经看过的内容, 看到的先是空模板, 要等别的时机才刷出来。
        //   视口内的卡片必须在**下一帧渲染之前**补回来(现在由 RequestRestoreVisibleCommentCards
        //   排到 DataBind 完成: 优先级高于 Render, 观感仍是"这一屏就有内容", 但不在布局回调里改树)。
        // ★★★ 2026-11-17 修滑动卡顿: 不再"单帧位移大就 forceLayout" ——
        //   平滑滚轮(WheelScroll)一格 ≈120px, 拖滚动条更是每帧大跳, 旧判定几乎逐帧
        //   命中, 把整个外层滚动区的脏布局每帧同步结清, 拖拽发涩。
        // ★★★ 2026-12-09(漏网的一处): 这里原本仍然**同步**调 RestoreVisibleCommentCardsNow ——
        //   ScrollChanged 由 WPF 在 Arrange 期间触发, 恢复会换回 ContentTemplate 并重建
        //   FlowDocument, 正是 TextParaClient.UpdateViewportSimpleLines 的 FailFast 成因。
        //   必须走 RequestRestoreVisibleCommentCards(排到 DataBind, 且带合并闸)。
        if (e.VerticalChange > 0) _commentScrollDirection = 1;
        else if (e.VerticalChange < 0) _commentScrollDirection = -1;
        // ★ 带时间戳: 离屏释放默认只在停手之后做(见 CommentReleaseIdleMs 的说明)。
        //   只在评论面板可见时记 —— 滚简介/相关视频不应把评论区的释放一直往后推。
        //   ★ 必须是**真实纵向位移**: 评论分帧追加会让 extent 变、VerticalChange 仍为 0,
        //     那种 ScrollChanged 不该刷新停手时间(否则停在无限加载底部时永远判不出“停手”)。
        if (e.VerticalChange != 0 &&
            CommentsPanel != null && CommentsPanel.Visibility == Visibility.Visible)
            _lastCommentScrollAt = Environment.TickCount64;
        RequestRestoreVisibleCommentCards();
        QueueCommentContentWindow();

        // 往上滚不补**新内容**(相关视频与评论都是"向下无限加载")
        if (e.VerticalChange < 0) return;

        MaybeShowMoreRelated(sv);
        // 评论翻页(issue #55, 2026-11-08): 不在评论 tab / 详情页打开时由内部闸门挡住
        MaybeLoadMoreComments(sv);
    }

    /// <summary>
    /// 相关视频补页(逻辑与原 OnInfoScrollChanged 完全一致, 只是拆出来给两条加载路径共用入口)。
    /// ★ 判据是"相关视频列表的**底部**离视口底部还有不到一屏", 不是"滚到底":
    ///   等用户真的滚到最底才补, 会先出现"列表空了半屏"的空白期, 看着像没有了。
    /// </summary>
    private void MaybeShowMoreRelated(ScrollViewer sv)
    {
        if (_closing || _relatedShown >= _relatedAll.Count) return;
        // 评论 tab 下相关视频整块是隐藏的(IntroPanel 被折叠, 但 RelatedPanel 自身的
        // Visibility 仍是 Visible) —— 这里要显式挡一下, 否则滚评论也会一直给相关视频补页。
        if (CommentsPanel != null && CommentsPanel.Visibility == Visibility.Visible) return;
        // 换片后 _relatedAll 是空的, 上面的闸门已经挡住; 这里再确认面板是显示的,
        // 免得在"评论 tab"下也补(相关视频属于简介 tab, 评论 tab 下整块是隐藏的)。
        if (RelatedPanel == null || RelatedPanel.Visibility != Visibility.Visible) return;

        var targetBottom = RelatedList.TransformToVisual(sv)
            .Transform(new Point(0, RelatedList.ActualHeight)).Y;
        if (targetBottom - (sv.VerticalOffset + sv.ViewportHeight) < sv.ViewportHeight)
            ShowMoreRelated();
    }

    /// <summary>相关视频每批抬高多少目标条数(滚到附近时按这个量往后推)</summary>
    private const int RelatedPageSize = 8;

    /// <summary>当前视频的相关视频**全量**(接口一次给 40 条; 界面最终挂到 <see cref="_relatedShown"/> 条)</summary>
    private List<VideoItem> _relatedAll = new();

    /// <summary>
    /// 界面**目标**展示条数(不是"已挂上的条数", 已挂上的是 <see cref="_relatedItems"/>.Count)。
    /// 换片时归零。
    ///
    /// ★★ 2026-11-21: 为什么要有"目标"这一层 —— 见 <see cref="_relatedItems"/> 的 ②。
    /// </summary>
    private int _relatedShown;

    /// <summary>已经排过一次"逐条补上"的调度; 滚动时避免排几十个回调(与评论的 RevealScheduled 同款)</summary>
    private bool _relatedRevealScheduled;

    /// <summary>
    /// 已经挂到界面上的相关视频(绑定到 <see cref="RelatedList"/> 的唯一一份 ItemsSource)。
    ///
    /// ★★★ 2026-11-21 修"相关视频往下滑卡顿、加载完后就不再卡"(两件事, 缺一不可):
    ///
    ///   ① **不能重挂 ItemsSource**。旧实现每补一批都
    ///      `RelatedList.ItemsSource = _relatedAll.GetRange(...)` —— 换 ItemsSource
    ///      等于把已生成的卡片全部丢弃重建(容器、DataTemplate、绑定、封面的 Cover.Source
    ///      附加属性全部重跑)。探针实测(Debug, 真 PlayerWindow): 五批 8/16/24/32/40 条
    ///      分别 **89 / 117 / 173 / 253 / 272ms**, 每次都把首条容器换掉; 改成只追加后
    ///      已有容器一个都不重建。
    ///   ② **一次只建一张卡**(见 <see cref="_relatedRevealScheduled"/>)。只做 ① 仍然一批
    ///      40~57ms 卡一下 —— 探针实测单张相关视频卡(建树 + 测量)4~9ms, 8 张一起建就是
    ///      44ms, 远超一帧预算。改成一帧一张后实测每帧 4.1~8.5ms(平均 5.6ms), 落在
    ///      16.7ms 的帧预算内。
    ///
    /// ★ 为什么补页会自己连起来(与"加载完全后就不卡"直接相关): 补页让列表变高, 高度变化
    ///   本身就会发一次 ScrollChanged, 于是 `MaybeShowMoreRelated` 又被判为"快到底了"。
    ///   探针里**不用任何用户滚动**, 8 条挂上后立刻变 16 条 —— 一次手势内直接补到 40 条。
    ///   这正是旧写法"一次滑动里连续重建三四遍整表"的来源。
    ///
    /// ★ 这里**不做去重**: 接口一次返的 40 条本身不重复, 追加的又是同一份 <see cref="_relatedAll"/>
    ///   的切片, 不存在"同一条进两次"的可能。
    /// </summary>
    private readonly ObservableCollection<VideoItem> _relatedItems = new();

    /// <summary>
    /// 把 <see cref="_relatedAll"/> 的 [from, to) 段**一次性**追加到界面集合。
    ///
    /// ★ 只给首屏用(打开播放器时先看到 8 条, 与旧行为一致): 那一下发生在起播链里,
    ///   用户本来就在等, 40ms 不刺眼。**后续补页走 <see cref="ScheduleRelatedReveal"/>
    ///   逐条加**, 别在这里一次塞一批(理由见 <see cref="_relatedItems"/> 的 ②)。
    /// </summary>
    private void AppendRelatedRange(int from, int to)
    {
        for (var i = Math.Max(0, from); i < to && i < _relatedAll.Count; i++)
            _relatedItems.Add(_relatedAll[i]);
    }

    /// <summary>
    /// 清空界面上的相关视频, 但**保留** ItemsSource 绑定。
    ///
    /// ★ 保留绑定是为了下一次 LoadRelatedAsync 不必再换一次 ItemsSource: 集合清空时
    ///   ItemsControl 收到 Reset, 容器照样全部拆掉(换片本来也该拆)。
    /// </summary>
    private void ClearRelatedItems()
    {
        if (_relatedItems.Count > 0) _relatedItems.Clear();
    }

    /// <summary>
    /// 把界面展示目标往后推一批(信息栏滚到相关视频附近时调)。
    ///
    /// ★ 幂等 + 到顶即停: 已经全展示完时什么都不做。
    /// ★ 换片后 <see cref="_relatedAll"/> 是空的, 这里直接返回 —— 不会把上一片的
    ///   推荐补进新片的列表(那是"点下去跳到不相干视频"的老 bug)。
    /// ★★★ 这里**只改目标, 不建卡片**: 真正的挂载交给 <see cref="ScheduleRelatedReveal"/>
    ///   逐帧做。探针实测每张卡建树+测量 4~9ms(Debug), 一批 8 张一起建就是 40~70ms 的冻结,
    ///   而滚轮/拖动滚动条时的卡顿就是这么来的 —— 补页本身不该占满一整帧。
    /// </summary>
    private void ShowMoreRelated()
    {
        if (_closing || _relatedShown >= _relatedAll.Count) return;
        _relatedShown = Math.Min(_relatedShown + RelatedPageSize, _relatedAll.Count);
        ScheduleRelatedReveal();
    }

    /// <summary>
    /// 排一次"逐条补上"(一次回调只加一条, 加到目标为止)。
    ///
    /// ★ 用 Background 优先级: 输入、布局、渲染都排在它前面, 所以它只在**帧间空隙**里跑。
    ///   这正是要的效果 —— 滑动时每帧只多花一张卡的钱, 而不是一口气 44ms。
    /// ★ 防重入: 连续滚动会不停抬目标, 但回调只该有一条在队里(与评论的
    ///   <c>_commentRevealScheduled</c> 同样做法)。
    /// </summary>
    private void ScheduleRelatedReveal()
    {
        if (_closing || _relatedRevealScheduled) return;
        _relatedRevealScheduled = true;
        Dispatcher.BeginInvoke(new Action(RevealRelatedOne), DispatcherPriority.Background);
    }

    /// <summary>
    /// 逐条补上的单步: 加一条, 没到目标就再排一次。
    ///
    /// ★ 索引直接用 `_relatedItems.Count`: 挂上的永远是从 <see cref="_relatedAll"/> 开头起
    ///   连续的一段, 所以"已挂条数"就是下一条的下标, 不需要额外游标。
    /// ★ 换片后两个集合都清空(`_relatedShown` 也归零), 这里的第一道闸门直接把这次回调
    ///   变成空转 —— 不会把新片的条目按旧下标记进去。
    /// </summary>
    private void RevealRelatedOne()
    {
        _relatedRevealScheduled = false;
        if (_closing) return;
        if (_relatedItems.Count >= _relatedShown) return;
        if (_relatedItems.Count >= _relatedAll.Count) return;
        _relatedItems.Add(_relatedAll[_relatedItems.Count]);
        if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore();
        if (_relatedItems.Count < _relatedShown) ScheduleRelatedReveal();
    }

    /// <summary>相关视频卡片的点击: 切到那个 bvid</summary>
    private void PlayRelated(object? param)
    {
        // ★ 必须真的转成 string 再用: CommandParameter 从 XAML 过来是 object,
        //   直接拿它和 _currentBvid 比是**引用比较** —— 编译器会警告 CS0252,
        //   而运行时几乎永远不相等, 表现为"点了相关视频没反应"。
        var bvid = param as string;
        if (_closing || string.IsNullOrEmpty(bvid)) return;
        // 点自己没意义(接口那边已经滤掉了, 这里再挡一道是防"同一片快速点两次")
        if (bvid == _currentBvid) return;
        PlayVideo(bvid);
    }

}

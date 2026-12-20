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

    // ===== 评论区顶栏: Tab 切换 / 下划线横条 / 回到顶部 / 工具列自动收起 =====

    // ------------------------------------------------------------ Tab

    /// <summary>简介/评论各自的滚动位置(2026-12-19 固定标签栏): [0]=简介, [1]=评论。</summary>
    private readonly double[] _infoTabScrollOffsets = new double[2];
    /// <summary>当前显示的 tab: -1=尚未同步, 0=简介, 1=评论。</summary>
    private int _lastInfoTab = -1;
    /// <summary>切 tab 到位置恢复完成之间为 true: 压住 ScrollChanged 的自动补页/位置捕获。</summary>
    private bool _tabScrollSwitchInProgress;
    /// <summary>切 tab 恢复滚动位置的代次, 连续点两个 tab 时旧的 Loaded 回调作废。</summary>
    private int _tabScrollGen;

    /// <summary>
    /// 切换「简介 / 评论」时保存旧 tab 的滚动位置、安排新 tab 恢复(2026-12-19)。
    /// ★ 必须在改 IntroPanel/CommentsPanel 的 Visibility **之前**调用。
    /// ★ 恢复排到 Loaded: 两个面板切换后新内容的 extent 要先算出来。
    /// </summary>
    private void BeginTabScrollSwitch(int newTab)
    {
        if (InfoScroll == null) return;
        var oldTab = _lastInfoTab;
        if (oldTab >= 0 && oldTab <= 1 && oldTab != newTab)
            _infoTabScrollOffsets[oldTab] = InfoScroll.VerticalOffset;

        _lastInfoTab = newTab;
        _tabScrollSwitchInProgress = true;
        ClosePagesPopup();

        var target = _infoTabScrollOffsets[newTab];
        var gen = ++_tabScrollGen;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closing || gen != _tabScrollGen) return;
            _tabScrollSwitchInProgress = false;
            if (InfoScroll != null)
            {
                InfoScroll.UpdateLayout();
                var max = Math.Max(0, InfoScroll.ExtentHeight - InfoScroll.ViewportHeight);
                InfoScroll.ScrollToVerticalOffset(Math.Min(target, max));
            }
            if (newTab == 1) UpdateCommentBackToTop(InfoScroll);
        }));
    }

    /// <summary>换片时清掉两个 tab 的滚动记忆与在途恢复(由 ResetForNewMedia 调用)。</summary>
    private void ResetInfoTabScrollState()
    {
        _infoTabScrollOffsets[0] = 0;
        _infoTabScrollOffsets[1] = 0;
        _tabScrollSwitchInProgress = false;
        _tabScrollGen++;
        _lastInfoTab = TabComments?.IsChecked == true ? 1 : 0;
    }

    private void TabIntro_Checked(object sender, RoutedEventArgs e)
    {
        BeginTabScrollSwitch(0);
        IntroPanel.Visibility = Visibility.Visible;
        PlayContentTabEnter(IntroPanel);
        // 切走评论 tab: 根评论列表整块隐藏, 它的 RichTextBox/FlowDocument 没必要常驻。
        // 放在 Visibility 变化之前, 这样卡片还有最后一次布局高度可用(释放要把高度冻结住)。
        ReleaseAllCommentContent();
        CommentsPanel.Visibility = Visibility.Collapsed;
        CloseCommentDetail();
        // 切走评论 tab: 弹出式评论卡片也只属于评论区, 一并收起
        CloseCommentCard();
        // 切走评论 tab: FAB 与展开的输入面板一起收掉(它们只属于评论区)
        UpdateCommentComposer();
        // 「回到顶部」只属于评论列表, 切走时一并熄灭
        UpdateCommentBackToTop(null);
        // 工具列的"滚动自动收起"状态也复位: 下次进评论区先让它可见
        SetCommentFabBarHidden(false, animate: false);
        // 底部横条滑到「简介」下面
        QueueContentTabIndicatorUpdate(animate: true);
    }

    private async void TabComments_Checked(object sender, RoutedEventArgs e)
    {
        BeginTabScrollSwitch(1);
        IntroPanel.Visibility = Visibility.Collapsed;
        CommentsPanel.Visibility = Visibility.Visible;
        PlayContentTabEnter(CommentsPanel);
        // 底部横条滑到「评论」下面
        QueueContentTabIndicatorUpdate(animate: true);
        // 切到评论页时顺手校准一次输入框状态(FAB 显隐跟着 tab 走):
        // 用户可能是先登录/换号再回来发的
        UpdateCommentComposer();
        // 从简介切过来时外层 ScrollViewer 可能停在下滑位置: 按当前偏移重新判定一次,
        // 避免"已经滚过阈值、回到顶部却不亮"。
        UpdateCommentBackToTop(InfoScroll);
        // 刚进评论区(或从简介切回来)先把工具列放出来; 之后的滚动再按方向收起/放回
        SetCommentFabBarHidden(false, animate: false);
        // 默认评论可以在详情到达前选中。等 LoadVideoAsync 拿到 aid 再拉首屏。
        if (_loadRunning && _aid <= 0) return;
        await LoadCommentsAsync();
        // 上一轮离开评论 tab / 进入详情时可能把内容释放了(见 ReleaseAllCommentContent):
        // 切回来立刻按当前视口补回来, 否则用户看到的是整页空占位。
        RequestRestoreVisibleCommentCards(forceLayout: true);
        QueueCommentContentWindow();
        ScheduleCommentAutoLoad();
    }

    // ------------------------------------------------------------ Tab 点击/切换动画(2026-12-19)

    /// <summary>切换内容面板的入场时长(ms): 比底部横条 220ms 略快, 文字先落位、横条随后到位。</summary>
    private const int ContentTabEnterMs = 170;

    /// <summary>切换内容面板的入场位移(DIP): 与全局切页同一套"淡入 + 轻微上浮"语言, 面板内幅度收轻。</summary>
    private const double ContentTabEnterOffsetY = 6;

    /// <summary>
    /// 点中「简介 / 评论」tab 时的按压回弹(1 → 0.9 → 1)。
    ///
    /// ★ 只缩模板里的 ContentPresenter(Cp), **不碰 RadioButton 本体**:
    ///   底部共享横条靠 tab 的布局坐标/ActualWidth 定位(见 UpdateContentTabIndicator),
    ///   缩 tab 会让 TranslatePoint 在动画中途量到偏移的 X, 横条会落歪或留在错位。
    /// </summary>
    private void OnContentTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton tab || !tab.IsLoaded) return;
        TabPressFeedback.Play(tab.Template?.FindName("Cp", tab) as FrameworkElement);
    }

    /// <summary>
    /// 切到「简介 / 评论」时让新出现的面板淡入 + 上浮。
    ///
    /// ★ 用 FillBehavior.Stop 并把基础值先写回终态(1 / 0): 动画结束后依赖属性自然落回终态,
    ///   不会像 HoldEnd 那样把动画值"凝固"在属性上; 连点切换时也先把上一轮动画摘掉。
    /// ★ 只在面板已加载后播放: 窗口初始化阶段 Checked 先于 Loaded 触发, 那时播了也看不见。
    /// </summary>
    private void PlayContentTabEnter(FrameworkElement panel)
    {
        if (panel == null) return;
        var translate = panel.RenderTransform as TranslateTransform;
        if (!panel.IsLoaded || _closing)
        {
            panel.BeginAnimation(OpacityProperty, null);
            panel.Opacity = 1;
            if (translate != null)
            {
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = 0;
            }
            return;
        }

        if (translate == null)
        {
            translate = new TranslateTransform();
            panel.RenderTransform = translate;
        }
        panel.BeginAnimation(OpacityProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        panel.Opacity = 1;
        translate.Y = 0;

        var duration = new Duration(TimeSpan.FromMilliseconds(ContentTabEnterMs));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        panel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        translate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(ContentTabEnterOffsetY, 0, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            });
    }

    // ------------------------------------------------------------ Tab 底部滑动横条(2026-11-21)

    /// <summary>
    /// 把「简介 / 评论」下面那条共享的强调色横条挪到当前选中的 tab 正下方。
    ///
    /// ★ 横条**只有一条**(XAML 里的 ContentTabIndicator), 不再是每个 tab 模板里各带一条:
    ///   自带下划线是 IsChecked 驱动、瞬间换位的, 点过去的同一帧目的地就亮了,
    ///   再叠一条正滑过去的横条会同时看到两条。所以这两个 tab 用 PlayerContentTabStyle
    ///   (观感完全一致, 只是不带下划线), 下划线统一交给这条横条画。
    /// ★ 起点取横条**当前**的 X/宽度而不是"旧 tab"的几何: 动画没跑完就连点另一下时,
    ///   从半路接着滑, 不会先跳回旧位置。
    /// ★ 宽度也跟着动: 「评论」进详情后会变成「评论详情」(以及选中态 SemiBold 的
    ///   字宽变化), 只挪 X 不变宽的话横条会和文字左右对不齐。
    /// </summary>
    private void UpdateContentTabIndicator(bool animate)
    {
        if (ContentTabRow == null || ContentTabIndicator == null || ContentTabIndicatorShift == null) return;

        var target = TabComments?.IsChecked == true ? TabComments : TabIntro;
        if (target == null || target.ActualWidth <= 0) return;

        var to = target.TranslatePoint(new Point(0, 0), ContentTabRow).X;
        var width = target.ActualWidth;

        if (!animate)
        {
            // 先清动画再写基础值: 留着 HoldEnd 的动画时直接赋 Width/X 是不生效的
            ContentTabIndicatorShift.BeginAnimation(TranslateTransform.XProperty, null);
            ContentTabIndicator.BeginAnimation(WidthProperty, null);
            ContentTabIndicatorShift.X = to;
            ContentTabIndicator.Width = width;
            return;
        }

        // 220ms / EaseOut: 手感取值 —— 再快就像瞬移, 再慢用户会盯着它滑完才敢点第二次。
        // (连点时新动画直接从横条当前值起滑, 不会因为这里有固定时长而卡住。)
        var duration = new Duration(TimeSpan.FromMilliseconds(220));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ContentTabIndicatorShift.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(ContentTabIndicatorShift.X, to, duration) { EasingFunction = ease });
        ContentTabIndicator.BeginAnimation(WidthProperty,
            new DoubleAnimation(ContentTabIndicator.ActualWidth, width, duration) { EasingFunction = ease });
    }

    /// <summary>
    /// 把横条的更新推迟到这一轮布局/渲染**之后**。
    ///
    /// ★ 不能当场读 ActualWidth: 切 tab 会改 FontWeight(SemiBold)、进评论详情会改
    ///   Content("评论" → "评论详情"), 事件触发时布局还没按新状态跑过, 量到的仍是旧宽度。
    ///   DispatcherPriority.Loaded 排在 Render 之后, 那时 ActualWidth 才是最终的。
    /// ★ 连点时会有多条排队, 后一条自己会从横条**当前**位置起滑, 结果总是收敛到最后选中的 tab。
    /// </summary>
    private void QueueContentTabIndicatorUpdate(bool animate)
    {
        if (ContentTabRow == null) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
            new Action(() => UpdateContentTabIndicator(animate)));
    }

    /// <summary>
    /// 刷新「评论」tab 右上角那个评论总数小标签(2026-11-22)。
    ///
    /// 数字有两个来源, 先后关系不能反:
    ///   ① view 接口的 <c>stat.reply</c>(详情就绪时就能拿到, 一次请求都不多花);
    ///   ② 评论区首屏接口的 <c>cursor.all_count</c> —— 它只数**根评论**, 与 ① 不是同一口径,
    ///      所以仅在 ① 缺失(0)时兜底, 不能拿它覆盖 ①。
    /// ★ 0 / 未知一律收起标签: 挂个"0"既没信息量, 又容易让人以为评论没加载出来。
    /// ★ 标签出现/消失会改 tab 的实测宽度, 底部横条要跟着重新对一次(无动画)。
    /// </summary>
    /// <summary>tab 上是否已经有评论总数(供评论接口"缺失才兜底"的判断用; 与详情态显隐无关)。</summary>
    private bool _hasCommentCount;

    private void UpdateCommentCountBadge(long count)
    {
        if (CommentCountBadge == null || CommentCountBadgeText == null) return;
        _hasCommentCount = count > 0;
        if (!_hasCommentCount)
        {
            CommentCountBadge.Visibility = Visibility.Collapsed;
            QueueContentTabIndicatorUpdate(animate: false);
            return;
        }
        CommentCountBadgeText.Text = VideoItem.FormatCount(count);
        // 详情态只显示「评论详情」: 数量必须真正 Collapsed, 不能只把 Opacity 压到 0 ——
        // 否则它仍占着布局宽度, 底部横条按 ActualWidth 量出来会往右多出一截。
        CommentCountBadge.Visibility = IsCommentDetailOpen ? Visibility.Collapsed : Visibility.Visible;
        QueueContentTabIndicatorUpdate(animate: false);
    }

    /// <summary>标签当前是否已经有数字(供评论接口"缺失才兜底"的判断用)。</summary>
    private bool HasCommentCountBadge => _hasCommentCount;

    /// <summary>tab 行首次布局完成: 无动画地把横条摆到初始选中项下面(窗口复用时不会重入)。</summary>
    private void OnContentTabRowLoaded(object sender, RoutedEventArgs e)
        => QueueContentTabIndicatorUpdate(animate: false);

    /// <summary>
    /// 信息栏从隐藏(全屏 / 铺满窗口, 见 ApplyInfoPanelState)恢复时补摆一次。
    ///
    /// ★ 那种状态下 tab 行的 ActualWidth 是 0, 首次布局时 UpdateContentTabIndicator 会
    ///   直接返回; 不补这一下, 退出全屏后横条会停在"宽 0"上, 看起来就是下划线消失了,
    ///   直到用户点一次 tab 才回来。
    /// </summary>
    private void OnContentTabRowIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) QueueContentTabIndicatorUpdate(animate: false);
    }

    // ------------------------------------------------------------ 回到顶部(2026-11-09)

    /// <summary>
    /// 评论列表向下滚过这个距离才把「回到顶部」亮出来(与首页同值)。
    /// ★ 阈值别太小: 轻轻滚一下按钮就闪出来、回滚一点又消失, 看着像故障。
    /// </summary>
    private const double CommentBackToTopThreshold = 400;

    /// <summary>「回到顶部」当前是否亮着(避免每次滚动都重复起动画)</summary>
    private bool _commentBackToTopShown;

    /// <summary>
    /// 按当前滚动位置点亮/熄灭评论区右下角的「回到顶部」。
    ///
    /// ★ 只动 <c>Opacity</c> 与命中测试, **不用 Visibility**:
    ///   它和「返回评论列表」共用 FAB 上方 54px 那一格, 用 Collapsed 会让另一颗按钮
    ///   在显隐切换时上下跳(用户正要点就点空)。常驻占位、淡入淡出最稳。
    /// ★ 判据里的 <see cref="IsCommentDetailOpen"/>: 详情页有自己的一整页内容与
    ///   「返回评论列表」, 两颗按钮不能同时压在同一格上。
    /// </summary>
    private void UpdateCommentBackToTop(ScrollViewer? sv)
    {
        if (_closing || BtnCommentBackToTop == null) return;

        var onCommentsTab = CommentsPanel != null &&
                            CommentsPanel.Visibility == Visibility.Visible;
        // 直播/本地文件没有评论区, 即使外层 ScrollViewer 停在下滑位置也不该亮
        var usable = onCommentsTab && !IsCommentDetailOpen && !_isLive && !_isLocalPlayback;
        var show = usable && sv is { VerticalOffset: > CommentBackToTopThreshold };
        if (show == _commentBackToTopShown) return;
        _commentBackToTopShown = show;

        BtnCommentBackToTop.IsHitTestVisible = show;
        BtnCommentBackToTop.BeginAnimation(OpacityProperty,
            new DoubleAnimation(BtnCommentBackToTop.Opacity, show ? 1 : 0,
                TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    /// <summary>点击「回到顶部」: 把右侧信息栏(评论列表所在的那一层)滚回顶部。</summary>
    private void OnCommentBackToTopClick(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        InfoScroll?.ScrollToTop();
    }

    // ------------------------------------------------------------ 工具列滚动自动收起(issue #89)

    /// <summary>右下角工具列当前是否已被滚动手势收起。</summary>
    private bool _commentFabBarHidden;

    /// <summary>
    /// 按滚动方向收起/放回右下角工具列(写评论 FAB + 回到顶部 / 返回)。
    /// ★ 起因(issue #89): 三颗 46px 的悬浮按钮贴在信息栏右下角, 评论文字滚到那里时
    ///   最右侧两三列字会被压住。向下滚时把整列按钮淡出(同时撤掉命中测试),
    ///   往上滚 / 回到顶部附近再淡回来 —— 按钮只在"要排版/要找按钮"时出现。
    /// ★ 具体规则见 <see cref="CommentFabAutoHide.Decide"/>: 输入面板展开时不收,
    ///   内容被追加撑高不算"往下翻"。
    /// </summary>
    private void UpdateCommentFabAutoHide(ScrollChangedEventArgs e)
    {
        if (_closing || CommentFabBar == null) return;
        if (CommentsPanel == null || CommentsPanel.Visibility != Visibility.Visible) return;

        var hidden = CommentFabAutoHide.Decide(
            _commentFabBarHidden, e.VerticalOffset, e.VerticalChange, e.ExtentHeightChange, _composerOpen);
        SetCommentFabBarHidden(hidden, animate: true);
    }

    /// <summary>收起/放回右下角工具列。只动 Opacity 与命中测试, 不改 Visibility。</summary>
    private void SetCommentFabBarHidden(bool hidden, bool animate)
    {
        if (_closing || CommentFabBar == null) return;
        if (hidden == _commentFabBarHidden) return;
        _commentFabBarHidden = hidden;
        // 收起的按钮虽然透明, 但仍会挡住下面的评论文字(拖选/点链接), 必须一并撤掉命中测试
        CommentFabBar.IsHitTestVisible = !hidden;

        var target = hidden ? 0d : 1d;
        if (!animate)
        {
            CommentFabBar.BeginAnimation(OpacityProperty, null);
            CommentFabBar.Opacity = target;
            return;
        }
        CommentFabBar.BeginAnimation(OpacityProperty,
            new DoubleAnimation(CommentFabBar.Opacity, target, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private bool _commentsLoaded;

    /// <summary>
    /// 评论区排序: 3 = 热门, 2 = 时间(与 B 站接口的 mode 同值)。
    /// ★ 初值 3 与接口默认一致 —— 用户第一次进评论区看到的顺序不能因为这次改动而变。
    /// </summary>
    private int _commentSort = 3;

    /// <summary>
    /// **本次实际展示**的评论排序(3 热门 / 2 时间)。平时等于 <see cref="_commentSort"/>,
    /// 只有"热门接口返回空、本次按时间回退"时会临时变成 2。
    /// ★ 单独记一份是为了让排序按钮的点击判断跟着**眼前看到的列表**走:
    ///   热门回退成时间后 _commentSort 仍是 3, 若直接拿它判断, 用户点「热门」会被
    ///   "已经是热门"短路掉, 按钮看起来是死的。
    /// </summary>
    private int _effectiveCommentSort = 3;

    /// <summary>当前视频的根评论总数(来自接口 cursor.all_count, 不是本页条数)</summary>
    private long _commentTotal;

}

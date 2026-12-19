using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

public partial class HomePage : UserControl, IRefreshable
{
    private HomeViewModel? Vm => DataContext as HomeViewModel;
    /// <summary>
    /// 自动加载的预取阈值下限(DIP)。实际阈值按视口高度动态放大, 见 <see cref="AutoLoadThresholdFor"/>。
    ///
    /// ★★ 2026-11-14 从固定 240 改成"约 2 屏"(用户报"滑到未加载内容会顿 1 秒, 滑已加载的不顿"):
    ///   240px ≈ 一行卡片, 几乎滑到最底才发请求 —— AutoLoadThrottle 的稳定期/冷却 + 接口
    ///   200~500ms(撞上 -412 限流退避还有 1.5s)全部叠在"用户已经滚到底、滚不动"的那段等待上。
    ///   提前两屏预取, 网络等待与用户继续滚动的时间重叠, 到底时新内容已就位。
    ///   (FollowPage 的动态流早已用 800px 固定预取, 这里按视口算, 大小窗口都合适。)
    /// </summary>
    private const double AutoLoadThresholdMin = 480;

    /// <summary>预取阈值 = max(下限, 2 × 视口高)。视口量不出来时退回下限。</summary>
    private static double AutoLoadThresholdFor(ScrollViewer sv)
        => Math.Max(AutoLoadThresholdMin, sv.ViewportHeight * 2.0);

    /// <summary>
    /// 连续自动补页的闸门(见 <see cref="AutoFillGuard"/>)。
    ///
    /// ★★★ 2026-11-28: 原来这里是 `_autoFillCount++ / finally { _autoFillCount--; }` ——
    ///   await 一结束就减回去, 计数器只等于"在飞请求数", **永远到不了上限 5**, 连续补页
    ///   没有刹车。改成只增不减, 由用户滚动 / 切 tab 来重置(与搜索页同一套)。
    /// </summary>
    private readonly AutoFillGuard _autoFillGuard = new();

    /// <summary>自动加载的公共闸门: 缩放/布局变化时不立即翻页(见 <see cref="AutoLoadThrottle"/>)。</summary>
    private readonly AutoLoadThrottle _autoLoadThrottle = new();

    /// <summary>
    /// 点深浅色按钮时的鼠标位置(相对本页坐标系)。
    /// 圆形扩散动画需要它当圆心; Click 事件本身不带坐标, 所以在这里提前记下来。
    /// </summary>
    private Point? _themeClickPoint;

    /// <summary>
    /// 筛选弹层最近一次"被筛选按钮点击收起"的时刻(Environment.TickCount64)。
    /// 判定逻辑复用 <see cref="PopupToggle"/>: StaysOpen=False 的弹层会在 MouseDown
    /// 阶段先自行收起, 只判 IsOpen 取反会变成"永远打开"。
    /// </summary>
    private long? _filterPopupClosedAt;

    public HomePage()
    {
        InitializeComponent();
        PopularTab.Checked += OnPopularChecked;
        RecommendTab.Checked += OnRecommendChecked;
        MovieTab.Checked += OnMovieChecked;
        LiveTab.Checked += OnLiveChecked;
        BangumiTab.Checked += OnBangumiChecked;
        // 点击按压回弹(1 → 0.9 → 1): 与播放器「简介 / 评论」tab 同一套手感
        RecommendTab.Click += OnHomeTabClick;
        PopularTab.Click += OnHomeTabClick;
        LiveTab.Click += OnHomeTabClick;
        MovieTab.Click += OnHomeTabClick;
        BangumiTab.Click += OnHomeTabClick;
        // 页面被重新挂载到可视树时刷新问候语(应用长时间挂在后台再切回来, 文案要跟着时段变)
        // ★ 页面常驻 PageLayer 后, 切页只改 Visibility —— 用 IsVisibleChanged 收"进入页面"信号;
        //   Loaded 仍然保留: 它负责**首次**挂载(那一次布局相关的初始化必须做)。
        Loaded += OnPageFirstLoaded;
        IsVisibleChanged += (_, e) =>
        {
            if (!(bool)e.NewValue)
            {
                // 离开首页(切页 / 被内嵌页盖住): 停掉消息未读轮询, 不在后台空转
                Vm?.StopMessageUnreadPolling();
                return;
            }

            // 回到首页: 消息未读可能已经变了(刚看完消息), 立刻拉一次并接着轮询
            Vm?.StartMessageUnreadPolling();
            Vm?.RefreshGreeting();
            RefreshThemeIcon();
            RefreshFilterButton();
            AttachFilterViews();
            // 从内嵌页(番剧详情)退回来时, 期间追过的番要立刻出现在「我的追番」里
            // (内嵌页关掉不会触发 tab 的 Checked, 见 HomeViewModel.RefreshBangumiIfFollowChanged)
            Vm?.RefreshBangumiIfFollowChanged();
            // 本页可能停在下滑位置被切走再切回来: 「刷新 / 回到顶部」的当前状态要按偏移重算一次
            UpdateTopRefresh(ScrollOf(CurrentTabFromVm() ?? HomeTabKind.Recommend));
        };
        // 主题可能被设置页改掉, 这里跟着更新图标。
        // 只在构造函数里订阅一次、不解绑: 本页实例被 MainWindow 长期缓存, 生命周期等同于应用,
        // 不存在泄漏; 反过来写成 Loaded/Unloaded 成对订阅反而会在"切走一次"之后永久失效。
        Svc.Theme.ThemeChanged += RefreshThemeIcon;
        // 筛选条件变化时让筛选按钮自己显示"已启用"状态
        FilterService.Instance.PropertyChanged += OnFilterChanged;
        // 屏蔽把一屏内容筛空后要补下一页, 否则底部会留一大片空白(刷新不会触发滚动事件)
        FilterService.Instance.Changed += OnFilterApplied;
        // 窗口缩放时若搜索卡正开着, 要让它重新对中(RenderTransform 是绝对位移, 不跟布局走)
        SizeChanged += (_, _) =>
        {
            RelayoutSearchCard();
            // ★ 窗口尺寸变了 ⇒ 标签位置变了 ⇒ 下划线要重新摆一次(它靠实测坐标定位)。
            //   不重摆的话, 窗口一缩放线就停在旧位置上了。
            if (_tabIndicatorPlaced) MoveTabIndicator(CurrentTabFromVm() ?? HomeTabKind.Recommend, animate: false);
        };
        // 输入任何文字时占位提示要立刻渐隐(聚焦淡出在 GotFocus 里, 这里管"打了字又删光")
        SearchKeywordBox.TextChanged += (_, _) => RefreshSearchPlaceholder();
        // 联想词到货 / 加载态与错误态变化会改变搜索卡内容高度。
        // 服务与页面都是应用级单例, 订阅一次即可, 不需要退订。
        Svc.SearchSuggestions.Changed += ScheduleOpenHeightSync;
        // 屏蔽面板改到工具列左边后(Placement=Left), 垂直方向要自己底对齐: 面板(≈340px)比
        // 工具列(≈214px)高, 默认顶对齐会顺着往窗口下缘外长出去。Opened 时面板的高度才可信
        // (先量 Child, 兜底; ActualHeight 在布局后也可用), 按"面板底缘 ≈ 工具列底缘 - 2px"算。
        FilterPopup.Opened += (_, _) => Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                var h = FilterPopup.ActualHeight;
                if (h <= 0 && FilterPopup.Child is FrameworkElement fe)
                {
                    fe.Measure(new Size(fe.Width > 0 ? fe.Width : 300, double.PositiveInfinity));
                    h = fe.DesiredSize.Height;
                }
                if (h > 0) FilterPopup.VerticalOffset = ToolBar.ActualHeight - h - 2;
            }));
        // 筛选弹层: 点一下展开, 再点一下收起(见 HookFilterPopupToggle 的说明)
        HookFilterPopupToggle();
        // 默认选中「推荐」(个性化内容优先), 触发一次初始加载
        RecommendTab.IsChecked = true;
        RefreshThemeIcon();
    }

    // ------------------------------------------------------------ 加大的窗口拖动区

    /// <summary>
    /// 首次挂载的初始化(只跑一次): 分帧填充器、搜索卡订阅、tab 下划线的首次摆放。
    /// 之后的"切页回来"由 IsVisibleChanged 处理(见构造函数), 不会重复跑这些。
    /// </summary>
    private void OnPageFirstLoaded(object sender, RoutedEventArgs e)
    {
        using var _op = DiagnosticsState.BeginUiOperation("首页首次挂载");
        Loaded -= OnPageFirstLoaded;
        // 构造函数里 RecommendTab.IsChecked=true 触发 ShowTab 时 DataContext 还没赋, EnsureFill
        // 早退了 —— 这里(DataContext 已就绪)补上当前 tab 的分帧填充器, 让首次推荐流也走分帧。
        if (CurrentTabFromVm() is { } cur) EnsureFill(cur);
        // DataContext 是外面赋进来的, 构造函数里还拿不到 VM, 所以订阅放在这里
        HookSearchCard();
        // 分段标签的下划线要等布局出来才摆得对(首次布局前 ActualWidth 都是 0);
        // 派到 Loaded 优先级 = 排在本次布局之后, 且首次摆放不带动画
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            // 首次摆放(不带动画)。布局前 ActualWidth 还是 0, 所以必须等布局跑完。
            MoveTabIndicator(CurrentTabFromVm() ?? HomeTabKind.Recommend, animate: false);
        }));
    }

    /// <summary>
    /// 双击的第二下已经按下, 等抬起后再切窗口状态(见 <see cref="OnDragAreaMouseLeftButtonUp"/>)。
    /// </summary>
    private bool _maximizeOnUp;

    /// <summary>记下双击第二下按下的时刻, 防止 Up 丢失后标记一直挂着(见 Up 处理器里的兜底)。</summary>
    private int _maximizeArmedAt;

    /// <summary>
    /// 首页顶部那层"空闲拖动区"的按下处理: 长按左键拖动窗口、双击最大化/还原。
    ///
    /// ★ 为什么自己实现而不用 WindowChrome 的 CaptionHeight:
    ///   那是**窗口级**设置, 调大以后每个页面顶部都会变成标题栏 —— 而搜索页/历史页顶部
    ///   正好是输入框, 被吃掉上沿就点不动了(项目笔记里记着这条)。首页顶部是真空的,
    ///   所以只在首页补这一层。
    ///
    /// ★ 为什么 DragMove 要 try/catch: `Window.DragMove()` 内部走的是 Win32 的模态拖动循环,
    ///   它在"鼠标已经松开"或"拖动被系统打断(比如别的窗口抢了捕获)"时会抛
    ///   InvalidOperationException。这不是异常路径, 是正常竞态 —— 双击的第二下、
    ///   快速点一下就松开, 都很容易踩到。吞掉即可, 用户感知不到。
    ///
    /// ★ 双击判定: WPF 的 MouseButtonEventArgs.ClickCount 由系统按
    ///   `GetDoubleClickTime()` 与双击距离阈值算好, 直接用, 不要自己数时间戳。
    ///
    /// ★★★ 双击的窗口状态切换**必须放到 MouseUp 里**(2026-11-06 修 issue #50):
    ///   以前是在第二次 Down 里直接改 WindowState, 而窗口最大化会让整页在**第二次 Up 之前**
    ///   重排完 —— Up 是按抬起时的坐标重新命中测试的, 最大化前还在"标题空白区"的同一个屏幕坐标,
    ///   最大化后已经落到第一行视频卡片的封面上, 卡片就把这一下当成正常点击开始播放。
    ///   Down 里现在只置标记; Up 到达时窗口还没动, 命中测试仍落在本层, 状态切换在处理器内部
    ///   才发生, 后面不会再有鼠标消息漏给卡片。
    /// </summary>
    private void OnDragAreaMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var win = Window.GetWindow(this);
        if (win == null) return;

        if (e.ClickCount == 2)
        {
            // 只记下"待最大化", 真正的状态切换留给 Up —— 见上面 issue #50 的说明。
            // ★ 用 == 而不是 >=: 三连击的第三下(ClickCount=3)不该再把窗口切回去。
            _maximizeOnUp = true;
            _maximizeArmedAt = Environment.TickCount;
            e.Handled = true;
            return;   // ★ 这里不能再 DragMove, 否则第二次点击会先把窗口拖走
        }

        _maximizeOnUp = false;

        // 单击拖动。★ 必须判左键按下状态: 双击的第一下也会走到这里,
        //   若不判就会先 DragMove 把窗口拖走一小段, 双击的位置跟着漂。
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try { win.DragMove(); }
        catch (InvalidOperationException) { /* 鼠标已松开/拖动被打断, 正常竞态 */ }
    }

    /// <summary>
    /// 双击的第二下抬起: 在这里才切最大化/还原。
    ///
    /// ★ 只要 Up 还在拖动区上, 命中测试拿到的就是本层(窗口此刻还没改状态), 这一下被吞掉,
    ///   视频卡片收不到任何鼠标事件 —— 这正是 issue #50 的修法。
    /// </summary>
    private void OnDragAreaMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_maximizeOnUp) return;
        _maximizeOnUp = false;

        // 兜底: 第二下按下后若把鼠标移出拖动区再松开, Up 会落到别处, 标记就永远挂着。
        // 超过 3s 的 Up 不认, 避免下一次别处漏进来的 Up 突然把窗口最大化。
        if (unchecked(Environment.TickCount - _maximizeArmedAt) > 3000) return;

        var win = Window.GetWindow(this);
        if (win == null) return;

        win.WindowState = win.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
        e.Handled = true;
    }

    // ------------------------------------------------------------ 屏蔽


    // ------------------------------------------------------------ 其它入口

    // 首页右上角的"离线缓存"入口已删(2026-09-26 用户要求): 收进「我的」页了。


    /// <summary>
    /// 用**视口底部**落在哪一段来判定"用户当前在看哪一段"。
    ///
    /// ★ 2026-11-12 合并国创之后这里只剩两段(「我的追番」/「番剧推荐」), 判段因此大幅简化 ——
    ///   原先那个 GuochuangRecommendList 的探测和"向上回看"的三段循环都删掉了。
    /// ★ 为什么取底部而不是中线: 自动加载发生在"滚到底"这一刻, 底部所在的那一段正是用户
    ///   马上要继续看的。取中线的话, 一屏里同时露出两段时会判到靠上的那一段。
    /// ★ 集合空时对应 ItemsControl 是 Collapsed(ActualHeight=0), span 返回空区间自动跳过,
    ///   不会误判成"看的是这一段"。
    /// </summary>
    private void SyncBangumiActiveSection(ScrollViewer sv, HomeViewModel vm)
    {
        if (sv.ActualHeight <= 0) return;
        var probeY = sv.ViewportHeight - 1;

        // 段的可见区间(相对视口): [top, bottom)。
        // ★ 元组字段名必须在 lambda 的返回类型上显式声明, 否则编译器推成普通 (double,double),
        //   下面访问 .top/.bottom 直接编译不过。
        var span = (FrameworkElement? el) =>
        {
            if (el == null || el.ActualHeight <= 0) return (top: double.MinValue, bottom: double.MinValue);
            var top = el.TranslatePoint(new Point(0, 0), sv).Y;
            return (top: top, bottom: top + el.ActualHeight);
        };
        var containsBottom = ((double top, double bottom) s) =>
            s.top <= probeY && probeY < s.bottom;

        var my = span(MyBangumiList);
        var rec = span(BangumiRecommendList);

        HomeViewModel.BangumiSection section;
        if (containsBottom(my)) section = HomeViewModel.BangumiSection.My;
        else if (containsBottom(rec)) section = HomeViewModel.BangumiSection.Recommend;
        else
        {
            // 底部落在两段之间的空隙 / 已越过最后一个列表的末尾:
            // 向上回看 —— 底部之上、离得最近的那段就是用户正在看末尾的段。
            var best = HomeViewModel.BangumiSection.None;
            var bestTop = double.MinValue;
            foreach (var (s, sec) in new[] { (my, HomeViewModel.BangumiSection.My),
                                             (rec, HomeViewModel.BangumiSection.Recommend) })
            {
                if (s.top > bestTop && s.top <= probeY) { bestTop = s.top; best = sec; }
            }
            if (best == HomeViewModel.BangumiSection.None)
                return;   // 两段一个都不可见(内容不足一屏/正在布局): 保持上一次的判定, 别来回抖
            section = best;
        }

        vm.ActiveBangumiSection = section;
    }

    // ------------------------------------------------------------ 回到顶部 / 刷新

    /// <summary>
    /// 把当前 tab 的滚动偏移交给共用的 TopRefreshButton:
    /// 顶部显示刷新, 下滑超过阈值显示回到顶部(阈值/回差在控件内部)。
    /// </summary>
    private void UpdateTopRefresh(ScrollViewer? sv) => BtnTopRefresh.UpdateForOffset(sv);

    /// <summary>
    /// 二合一按钮的点击:
    ///   · 处于"回到顶部"状态 → 把**当前 tab 的**列表滚回顶部;
    ///   · 处于"刷新"状态 → 走原来的刷新路径(含刷完滚回顶部)。
    /// 必须按 tab 取, 不能拿 sender 之外的那个 —— 五个 ScrollViewer 常驻同一棵树, 切走的只是被折叠。
    /// </summary>
    private void OnTopRefreshClick(object sender, RoutedEventArgs e)
    {
        if (BtnTopRefresh.ShowsBackToTop)
        {
            var tab = CurrentTabFromVm() ?? HomeTabKind.Recommend;
            ScrollOf(tab)?.ScrollToTop();
            return;
        }

        _ = RefreshCurrentTabAsync();
    }

    // ------------------------------------------------------------ 顶部居中搜索卡
    //
    // 2026-10-03 用户要求"搜索框固定在首页正上方的中间位置, 保留展开动画":
    //   · 收起态 = 页面水平正中那条灰的搜索框(XAML 里 Center 对齐 + 顶部 16);
    //   · 展开 = 原地往下长(宽度 440→520、高度 48→卡片高), 露出 搜索历史 / 热搜。
    //   居中对齐下宽度变化是"两边对称地长", **中心天然不动** —— 旧版"右对齐 + 平移补偿"
    //   那套(PanXFor / SearchCardTrans.X 关键帧)整体废弃, SearchCardTrans 恒为 0。
    //
    // 为什么展开仍用关键帧而不是"跑完一步再 BeginAnimation 下一步": 同一个属性上第二次
    // BeginAnimation 会**立刻**把值顶到新动画的 From(BeginTime 只推迟开始, 不推迟生效),
    // 前一段会被截断 —— 这条在滚动弹幕上踩过, 见 PlayerWindow 里弹幕的注释。

    private const double SearchBoxW = 440;
    private const double SearchBoxH = 48;
    private const double SearchCardW = 520;
    /// <summary>内容四周的余量: 免得"刚好放满"因为 1px 取整就冒出滚动条</summary>
    private const double SearchCardSlack = 8;

    /// <summary>搜索框与内容框之间的间隙(2026-09-26 起两个框是分开的, XAML 里内容框的 Margin 上边距同值)</summary>
    private const double SearchContentGap = 10;

    /// <summary>搜索框聚焦时描边淡入的最终不透明度(2026-09-26 起是描边、不再是光晕)</summary>
    private const double SearchRingOpacity = 1.0;

    /// <summary>展开段时长(紧接平移之后)</summary>
    private const int SearchExpandMs = 340;
    /// <summary>收起时先让内容淡出, 这段之后尺寸才开始缩 —— 反过来能看见内容被挤扁</summary>
    private const int SearchFadeOutMs = 90;
    private const int SearchCollapseMs = 300;
    /// <summary>内容量变化后, 已展开卡片改高度的时长</summary>
    private const int SearchResizeMs = 220;

    /// <summary>卡片处于"打开"状态(含正在展开的那一段)</summary>
    private bool _searchOpen;
    /// <summary>正在收起: 这时不接受"再打开", 免得从半路折返出怪动作</summary>
    private bool _searchClosing;
    /// <summary>展开动画已结束、输入框可以正常点了(动画期间点它只当"打开")</summary>
    private bool _searchInputReady;
    /// <summary>已订阅 SearchRequested 的那个 VM(DataContext 可能被换, 所以记对象本身)</summary>
    private HomeViewModel? _searchHookedVm;
    /// <summary>展开动画途中内容量变了: 记下来, 等动画收尾再重新量一次高度</summary>
    private bool _searchNeedRemeasure;


    // ---------------- 动画小工具 ----------------

}

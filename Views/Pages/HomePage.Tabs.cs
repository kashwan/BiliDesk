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
    private void OnMessagesClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(PageKey.Messages);

    // ------------------------------------------------------------ 深浅色切换

    private void OnThemeButtonMouseDown(object sender, MouseButtonEventArgs e)
        => _themeClickPoint = e.GetPosition(this);

    /// <summary>
    /// 切换深浅色, 并以点击位置为圆心播放"圆形扩散"过渡。
    ///
    /// 圆心要从本页坐标系换算到**主窗口内容区**的坐标系 —— 快照和覆盖层是按窗口根面板
    /// 建立的, 直接用页面内坐标会让扩散中心偏移(偏移量正好是左侧导航栏宽度)。
    /// </summary>
    private void OnThemeToggleClick(object sender, RoutedEventArgs e)
    {
        var win = Window.GetWindow(this);
        Point? origin = null;
        if (_themeClickPoint is { } p && win?.Content is FrameworkElement root)
        {
            try { origin = TranslatePoint(p, root); }
            catch { origin = null; /* 不在同一可视树里时退回窗口中心 */ }
        }
        _themeClickPoint = null;

        ThemeTransition.ToggleLightDark(win, origin);
    }

    /// <summary>
    /// 图标显示"点了会切到哪种": 当前是深色就显示太阳(切浅色), 反之显示月亮。
    /// 同时把提示文案一起更新, 免得图标语义含糊时用户猜。
    /// </summary>
    private void RefreshThemeIcon()
    {
        if (ThemeIcon == null || BtnTheme == null) return;
        var dark = Svc.Theme.IsDark;
        // 图标显示"点了会切到哪种": 深色时给太阳, 浅色时给月亮。
        ThemeIcon.Data = (Geometry)FindResource(dark ? "SunIconGeometry" : "MoonIconGeometry");
        BtnTheme.ToolTip = dark ? "切换到浅色主题" : "切换到深色主题";
    }

    /// <summary>由主窗口在首次显示时调用</summary>
    public async Task Init()
    {
        if (Vm != null) await Vm.InitAsync();
    }

    private void OnPopularChecked(object sender, RoutedEventArgs e)
    {
        ShowTab(HomeTabKind.Popular);
        if (DataContext is HomeViewModel vm) _ = vm.SwitchToPopularAsync();
    }

    private void OnRecommendChecked(object sender, RoutedEventArgs e)
    {
        ShowTab(HomeTabKind.Recommend);
        if (DataContext is HomeViewModel vm) _ = vm.SwitchToRecommendAsync();
    }

    private void OnMovieChecked(object sender, RoutedEventArgs e)
    {
        ShowTab(HomeTabKind.Movie);
        if (DataContext is HomeViewModel vm) _ = vm.SwitchToMovieAsync();
    }

    private void OnLiveChecked(object sender, RoutedEventArgs e)
    {
        ShowTab(HomeTabKind.Live);
        if (DataContext is HomeViewModel vm) _ = vm.SwitchToLiveAsync();
    }

    private void OnBangumiChecked(object sender, RoutedEventArgs e)
    {
        ShowTab(HomeTabKind.Bangumi);
        if (DataContext is HomeViewModel vm) _ = vm.SwitchToBangumiAsync();
    }

    /// <summary>
    /// 点首页分段标签时的按压回弹(1 → 0.9 → 1)。
    /// 只缩模板里的 ContentPresenter(Cp), 不缩 RadioButton 本体:
    /// 下划线的位置按标签的布局坐标与宽度算, 缩标签本体可能让动画中途测量偏移。
    /// </summary>
    private void OnHomeTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton tab || !tab.IsLoaded) return;
        TabPressFeedback.Play(tab.Template?.FindName("Cp", tab) as FrameworkElement);
    }

    // ------------------------------------------------------------ 五个 tab 的列表(常驻, 不再摘挂)

    private enum HomeTabKind { Recommend, Popular, Movie, Live, Bangumi }

    /// <summary>
    /// 每个 tab 一个 DeferredFill, **建一次、永驻**。
    ///
    /// ★★★ 这是 2026-10-02 针对"切 tab 卡顿 / 从侧栏切回首页卡顿 / 切 tab 闪几下"的重构:
    ///   旧实现是"同一时刻只有一个 tab 挂着列表, 切 tab = 摘掉旧的 + 分帧重建新的"。
    ///   但四个列表都是**零虚拟化**的 ItemsControl + CardWallPanel —— 摘挂一次就等于
    ///   把几十上百张 VideoCard 容器整个销毁再重建, 每张卡还要重新触发 Cover 绑定 / 入场动画。
    ///   这套"省内存"的摘挂在三次用户反馈(卡顿/闪)面前是**负资产**: 它省下的内存(几十 MB 封面位图)
    ///   远不如它造成的每次切换都要重建整墙的观感代价。
    ///
    ///   新做法: 四个列表**常驻**, 切 tab 只靠 XAML 里 `Visibility="{Binding IsXxxTab}"` 切换显隐,
    ///   `ShowTab` 不再碰 ItemsSource。DeferredFill 只负责"数据第一次到位时分帧填充"(避免同步生成
    ///   95 张卡), 填完就停在原地, 切走切回来都不会再重建。
    ///   ★ 内存代价: 四个 tab 的卡片墙都活着, 封面位图常驻。CoverLoader 的 32MB LRU 缓存兜住一部分,
    ///     但四墙全点一遍后的常驻内存会比"摘挂版"高。这是**刻意**取舍 —— 用户三次报卡顿, 流畅优先。
    ///     若以后内存吃紧, 再考虑"离开首页页时才释放非当前 tab"这种页面级治理, 别在 tab 切换里做。
    /// </summary>
    private readonly Dictionary<HomeTabKind, DeferredFill> _fills = new();

    private ItemsControl? ListOf(HomeTabKind t) => t switch
    {
        HomeTabKind.Recommend => RecommendList,
        HomeTabKind.Popular => PopularList,
        HomeTabKind.Live => LiveList,
        // 影视页是**多段栏目**(我的追剧 + 正在热播 + 四个热播榜), 没有"一个列表"可填;
        // 追番页同样有两段分区(我的追番 / 番剧推荐)。返回 null 让 EnsureFill 直接返回 ——
        // 不给哪一段挂填充器, 各段就都按普通 ItemsControl 生成。代价是切到该页时一次
        // 生成较多海报卡; 可以接受, 因为海报卡标题走 TextTrimming(不换行), 没有
        // VideoCard 那种"换行排版"的昂贵测量 —— 那才是 CardWallPanel 要把全墙重测摊开的主因。
        _ => null,
    };

    private ScrollViewer? ScrollOf(HomeTabKind t) => t switch
    {
        HomeTabKind.Recommend => RecommendScroll,
        HomeTabKind.Popular => PopularScroll,
        HomeTabKind.Movie => MovieScroll,
        HomeTabKind.Live => LiveScroll,
        HomeTabKind.Bangumi => BangumiScroll,
        _ => null,
    };

    private System.Collections.IEnumerable? ItemsOf(HomeTabKind t, HomeViewModel vm) => t switch
    {
        HomeTabKind.Recommend => vm.RecommendItems,
        HomeTabKind.Popular => vm.PopularItems,
        HomeTabKind.Live => vm.LiveItems,
        _ => null,
    };

    /// <summary>每批补多少张卡片: 首屏一批(约 4~5 列 × 5 行), 之后每帧一批。</summary>
    private const int FillChunkSize = 24;

    /// <summary>
    /// 切换 tab: **只切显隐 + 摆下划线**, 不重建列表(见 _fills 的说明)。
    /// 列表的显隐由 `Visibility="{Binding IsXxxTab}"` 在 VM 的 SetTab 里驱动, 这里不需要也不该碰。
    /// </summary>
    private void ShowTab(HomeTabKind tab)
    {
        EnsureFill(tab);
        // ★ 换 tab = 换了一整批内容: 连续补页额度重开, 否则在 A tab 上补满 5 次后,
        //   切到 B tab 就再也补不动了(两个 tab 的滚动事件共用一个闸门)。
        _autoFillGuard.Reset();
        // 切 tab 后「刷新 / 回到顶部」要跟着新列表的滚动位置走(那个 tab 可能本来就停在顶部)
        UpdateTopRefresh(ScrollOf(tab));
        // 分段标签的下划线跟着选中项走
        MoveTabIndicator(tab);
        // 这个 tab 在别的页面显示期间可能被新的屏蔽规则标成了"待刷"(见 FilterService 的 isActive):
        // 排到 Background 补刷 —— VM 的 tab 标志在这之后由 SwitchToXxxAsync 同步写好。
        FilterService.Instance.RequestPendingRefresh();
        // ★ 2026-10-12 用户要求"彻底移除浮动动画" —— 切 tab 现在**没有任何转场动画**,
        //   只切显隐与下划线。早先的"闪白幕布"与"卡片上浮"都已删除。
    }
    /// <summary>
    /// 保证某个 tab 的列表已经挂上分帧填充器。**每个 tab 只建一次**, 之后永远复用 ——
    /// 这就是"切 tab 不重建"的关键(旧版在 ShowTab 里每次都 Attach/Detach)。
    /// </summary>
    private void EnsureFill(HomeTabKind tab)
    {
        if (_fills.ContainsKey(tab)) return;
        if (DataContext is not HomeViewModel vm) return;
        var list = ListOf(tab);
        if (list == null) return;
        var src = ItemsOf(tab, vm);
        if (src == null) return;

        // 分帧挂载: 首批在下一帧(Background 优先级, 点击的布局/渲染先走), 其余按帧补。
        // 为什么必须这样: 三个列表都是 ItemsControl + WrapPanel(外层还有自己的 ScrollViewer),
        // **没有任何虚拟化** —— ItemsSource 一挂, 几十上百张 VideoCard 容器在一次布局里同步生成,
        // 表现就是"点热门/直播入口卡一下"。把生成时机接管成分帧。
        // 注意 XAML 里三份 ItemsSource 是初始绑定好的: 折叠状态的 ItemsControl 没被测量过,
        // 容器其实还没生成, 所以这里把绑定替换成代理视图没有浪费。
        var fill = new DeferredFill(list, src, FillChunkSize);
        _fills[tab] = fill;
        fill.Start();
    }

    // ------------------------------------------------------------ 分段标签的选中下划线
    //
    // 参考图: 选中的标签字变粉, 它下面有一根短横线; 换标签时那根线要**滑过去**。
    // 只动画一个属性就够 —— 线的宽度是固定的(见 HomePage.xaml 里的 TabIndicator), 所以只要把 X
    // 从旧位置挪到新位置; 不动画宽度也就不会"中途忽胖忽瘦"。
    // 位置必须实测(TransformToAncestor): 标签文字长短不同(推荐/热门 vs 影视), 宽度不一样,
    // 靠固定间距是推不出来的。

    /// <summary>下划线滑过去的时长。比搜索卡那两段短 —— 它只是个小指示器, 不该抢戏。</summary>
    private const int TabIndicatorMs = 220;

    /// <summary>下划线还没摆过位。首次布局之前 ActualWidth 都是 0, 那时摆了也是错的。</summary>
    private bool _tabIndicatorPlaced;

    private RadioButton? TabButtonOf(HomeTabKind tab) => tab switch
    {
        HomeTabKind.Recommend => RecommendTab,
        HomeTabKind.Popular => PopularTab,
        HomeTabKind.Movie => MovieTab,
        HomeTabKind.Live => LiveTab,
        HomeTabKind.Bangumi => BangumiTab,
        _ => null
    };

    /// <summary>
    /// 把选中下划线挪到某个标签下面。animate=false 用于首次摆放(不该有"滑进来"的动画)。
    ///
    /// ★ 下划线的宽度是**固定的 20px**(见 HomePage.xaml), 所以这里只需要动 X 一个属性 ——
    ///   这正是"改回下划线"最大的好处: 药丸版本要同时动"位置 + 宽度", 而那是 WPF 里
    ///   最容易出错的组合(宽度动画的起点会读到被动画接管的旧值, 表现为"方块从最左边飞来";
    ///   改用 ScaleX 又有缩放锚点偏移的坑, 5 个标签里只有宽度变化的那两档会偏)。
    ///   宽度固定 ⇒ 不存在"位置与宽度不同步"这件事, 一条 DoubleAnimation 就够了。
    ///
    /// ★ 位置必须**实测**(TransformToAncestor): 五个标签文字长短不同(推荐/热门/影视/直播/追番),
    ///   宽度不一样, 靠固定间距推不出来。
    /// ★ 线要**在文字下面居中**: 所以 X 要在标签左边距上再加 (标签宽 − 线宽)/2。
    ///   少加这一项, 线会贴到标签左边缘, 看起来像"没对齐"。
    /// </summary>
    private void MoveTabIndicator(HomeTabKind tab, bool animate = true)
    {
        var target = TabButtonOf(tab);
        if (target == null || HomeTabs.ActualWidth <= 0 || target.ActualWidth <= 0)
        {
            // 布局还没就绪: 记下来, Loaded 里会再摆一次
            _tabIndicatorPlaced = false;
            return;
        }

        // 标签左边距(相对标签行) + 居中偏移。下划线是 TabsRow 的子元素、标签行的兄弟,
        // 两者都没有 Margin, 所以坐标原点一致, 直接可用。
        var left = target.TransformToAncestor(HomeTabs).Transform(new Point(0, 0)).X
                   + (target.ActualWidth - TabIndicator.Width) / 2;

        if (!animate || !_tabIndicatorPlaced)
        {
            ClearIndicatorAnimations();
            TabIndicatorTrans.X = left;
            _tabIndicatorPlaced = true;
            return;
        }

        // ★★ 顺序很关键: **先读当前 X, 再清动画**。
        //   反过来先清动画, X 会立刻回落到"上次动画开始前的本地值"(0),
        //   于是新动画从 0 起步 —— 表现就是"线先跳到最左边再滑回来"(实测从
        //   影视切到别的档时会看到线从左上角飞过来, 因为 0 就是最左)。
        //   先读则拿到的是"上一次动画的当前值", 正是我们要的连续起点。
        var from = TabIndicatorTrans.X;
        ClearIndicatorAnimations();
        TabIndicatorTrans.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(from, left, TimeSpan.FromMilliseconds(TabIndicatorMs))
            {
                // ★ EaseOut: 起步快、收尾缓。位移动画用缓出比线性"更有质感" ——
                //   线性看起来像生硬地平移, 缓出像是滑过去停在目标上。
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    /// <summary>清掉下划线上残留的位移动画</summary>
    private void ClearIndicatorAnimations()
        => TabIndicatorTrans.BeginAnimation(TranslateTransform.XProperty, null);

    /// <summary>当前 VM 认为选中的 tab(显隐由它驱动, 这里只做"读"用途)</summary>
    private HomeTabKind? CurrentTabFromVm()
    {
        if (DataContext is not HomeViewModel vm) return null;
        if (vm.IsPopularTab) return HomeTabKind.Popular;
        if (vm.IsMovieTab) return HomeTabKind.Movie;
        if (vm.IsLiveTab) return HomeTabKind.Live;
        if (vm.IsBangumiTab) return HomeTabKind.Bangumi;
        if (vm.IsRecommendTab) return HomeTabKind.Recommend;
        return null;
    }

    /// <summary>
    /// 手动刷新(当前 tab)。
    ///
    /// ★ 刷新完把当前 tab 滚回顶部(2026-10-01)。刷新换的是**整份列表**: 新的一批可能比旧的短
    ///   (推荐接口一次只给 10~30 条, 而旧列表可能已经滚了几页), 此时 ScrollViewer 会把越界的
    ///   偏移夹回来, 夹多少取决于新内容有多高 —— 用户看到的就是"点完刷新页面自己滑了一段"。
    ///   回到顶部是刷新语义下唯一确定的落点(和下拉刷新一致), 也就没有"滑"这回事了。
    /// </summary>
    private async Task RefreshCurrentTabAsync()
    {
        if (Vm == null) return;
        await Vm.RefreshAsync();
        var tab = CurrentTabFromVm() ?? HomeTabKind.Recommend;
        ScrollOf(tab)?.ScrollToTop();
    }

    /// <summary>错误条里的「重试」和 F5 都走这一条(与右下角「刷新 / 回到顶部」的刷新分支相同)。</summary>
    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = RefreshCurrentTabAsync();

    /// <summary>F5: 刷新当前 Tab(与右下角「刷新 / 回到顶部」按钮同一条路径, 刷完滚回顶部)。</summary>
    public void Refresh() => _ = RefreshCurrentTabAsync();

    /// <summary>
    /// 「分区」入口(2026-10-12 用户要求"放左下角", 入口与展开位置一致)。
    ///
    /// ★ 按钮在 **MainWindow 的左侧导航栏底部**(XAML 里), 这里只负责接收点击:
    ///   它属于**窗口级**功能(分区面板盖住整个窗口、含导航栏), 而不是首页的内容,
    ///   所以按钮不该放在 HomePage 的右下角工具栏里。
    /// ★ 用 <see cref="SvcWindow.Main"/> 而不是"往上找父窗口":
    ///   MainWindow 把页面挂在 PageLayer 里时, 父级链上未必有 MainWindow 那个类型;
    ///   SvcWindow 是 App 启动时登记的全局引用, 哪儿都能拿到。
    /// ★ 主窗口不可用时(启动早期/探针环境)静默跳过: 分区面板是导航增强, 缺了不该抛。
    /// </summary>
    public void OpenPartitionFromNav() => SvcWindow.Main?.OpenPartition();

    /// <summary>通用: 滚动到底部 / 内容不够一屏时, 自动加载更多</summary>
    private async Task TriggerAutoLoad(ScrollViewer sv, HomeViewModel vm)
    {
        // ★ 连续补页上限(见 AutoFillGuard): 补了还是不满一屏时不能无限自补。
        if (!_autoFillGuard.CanFill) return;
        if (vm.LoadingMore || vm.Loading) return;

        // ★ 防"延迟检查跑到别的 tab 上"(2026-11-09): AutoLoadThrottle 会把布局变化的判断
        //   推迟 300ms, 这期间用户可能已经切了 tab。那种情况下不能用**旧 tab 的滚动位置**
        //   去决定要不要给**新 tab** 加载。
        if (CurrentTabFromVm() is { } activeTab && !ReferenceEquals(ScrollOf(activeTab), sv)) return;

        // 分帧填充进行中: 每补一批 ScrollableHeight 都在长, 这时判"内容不够一屏"是错的,
        // 会带着空列表去拉下一页; 等填充完(补帧引发的 ScrollChanged 会再来)再判。
        // ★ 四个 tab 各有各的 fill, 这里要判"当前 tab 那个"还在不在补帧(不是某个全局的)。
        if (CurrentTabFromVm() is { } tab && _fills.TryGetValue(tab, out var f) && f.IsActive) return;

        var distanceToBottom = sv.ScrollableHeight - sv.VerticalOffset;
        var contentShort = sv.ScrollableHeight < sv.ActualHeight * 0.8;
        if (distanceToBottom > AutoLoadThresholdFor(sv) && !contentShort) return;

        // ★ 冷却闸门: 缩放/布局变化会连着发很多 ScrollChanged, 稳定后也可能连续判中。
        //   没有它的话一次拖窗口能触发好几页(见 AutoLoadThrottle)。
        if (!_autoLoadThrottle.TryEnter()) return;

        // ★ 只累加、不在 finally 里回退 —— 回退就等于没有上限(见 AutoFillGuard)。
        _autoFillGuard.OnFilled();
        await vm.LoadMoreAsync();
    }

    private void PopularScroll_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdateTopRefresh((ScrollViewer)sender);
        if (DataContext is not HomeViewModel vm) return;
        var sv = (ScrollViewer)sender;
        // ★ 必须先把布局变化那一类挡掉: 卡片墙补锚点自己调的 ScrollToVerticalOffset 也带
        //   VerticalChange, 那是程序化滚动, 不能拿它给连续补页"充值"(见 AutoFillGuard)。
        if (_autoLoadThrottle.ShouldSkipLayoutChange(e, () => _ = TriggerAutoLoad(sv, vm))) return;
        if (Math.Abs(e.VerticalChange) > 0.5) _autoFillGuard.Reset();
        _ = TriggerAutoLoad(sv, vm);
    }

    private void RecommendScroll_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdateTopRefresh((ScrollViewer)sender);
        if (DataContext is not HomeViewModel vm) return;
        var sv = (ScrollViewer)sender;
        if (_autoLoadThrottle.ShouldSkipLayoutChange(e, () => _ = TriggerAutoLoad(sv, vm))) return;
        if (Math.Abs(e.VerticalChange) > 0.5) _autoFillGuard.Reset();
        _ = TriggerAutoLoad(sv, vm);
    }

    private void LiveScroll_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdateTopRefresh((ScrollViewer)sender);
        if (DataContext is not HomeViewModel vm) return;
        var sv = (ScrollViewer)sender;
        if (_autoLoadThrottle.ShouldSkipLayoutChange(e, () => _ = TriggerAutoLoad(sv, vm))) return;
        if (Math.Abs(e.VerticalChange) > 0.5) _autoFillGuard.Reset();
        _ = TriggerAutoLoad(sv, vm);
    }

    /// <summary>点「我关注的主播」头像 → 直接进直播间(与直播卡片同一个入口)</summary>
    private void OnFollowingLiveClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not VideoItem v) return;
        if (v.RoomId <= 0) return;
        Svc.Player.PlayLive(v.RoomId, v.Title);
        e.Handled = true;
    }

    /// <summary>影视页不自动翻页(栏目一次给完), 但仍然要让「刷新 / 回到顶部」跟着滚动位置切换</summary>
    private void MovieScroll_OnScrollChanged(object sender, ScrollChangedEventArgs e)
        => UpdateTopRefresh((ScrollViewer)sender);
    /// <summary>
    /// 追番页与其它滚动列表同款: 滚到底自动翻下一批推荐。
    /// TriggerAutoLoad 内部会判当前 tab 是不是追番; 不是的话 LoadMoreAsync 也什么都不做
    /// (它自己按 IsBangumiTab 分流), 所以这里不需要额外判。
    ///
    /// ★ 这里**额外**要告诉 VM "用户当前看得见哪一段"(仍在用): 「我的追番」是固定内容,
    ///   不翻页; 停在它上面时加载目标要顺延到「番剧推荐」(见 LoadMoreAsync 的追番分支)。
    /// ★ 2026-11-12 合并国创后, 原先那套"只往看得见的那栏追加"的规则已不需要 ——
    ///   现在只有一栏会翻页, 追加位置天然在视口下方。
    /// </summary>
    private void BangumiScroll_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdateTopRefresh((ScrollViewer)sender);
        if (DataContext is not HomeViewModel vm) return;
        var sv = (ScrollViewer)sender;
        SyncBangumiActiveSection(sv, vm);
        if (_autoLoadThrottle.ShouldSkipLayoutChange(e, () => _ = TriggerAutoLoad(sv, vm))) return;
        if (Math.Abs(e.VerticalChange) > 0.5) _autoFillGuard.Reset();
        _ = TriggerAutoLoad(sv, vm);
    }
}

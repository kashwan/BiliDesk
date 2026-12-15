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
using static BiliDesk.Helpers.Anim;

namespace BiliDesk.Views.Pages;

public partial class HomePage : UserControl, IRefreshable
{
    private HomeViewModel? SearchVm => DataContext as HomeViewModel;

    /// <summary>
    /// 展开态应有的高度 = 输入行 + 内容自然高度。
    ///
    /// 为什么不写死一个数: 搜索历史可能只有两条、也可能展开成 20 条, 热搜还会多出"取不到"
    /// 的一行说明 —— 写死高度不是底部空一大块, 就是内容被裁掉。
    /// 好在 ScrollViewer 即使在 0 高的行里也会拿无限高度去量内容, ExtentHeight 随时可读。
    ///
    /// ★ 量之前必须把宽度摆到展开值: 收起态宽 440、展开态 520, 标签的换行结果不一样
    ///   (实测同一批词条能差整整一行), 按收起态量出来的高度会偏大一截。
    /// </summary>
    private double ComputeOpenHeight()
    {
        // 用局部变量判"要不要临时改宽", 而不是拿 SearchCard.Width 直接比 —— 动画档位下它未必等于
        // 本地值, 但这里只在"没在动"的时候被调用(展开前 / 展开完后 / 内容变化后)。
        var needRemeasure = Math.Abs(SearchCard.Width - SearchCardW) > 0.5;
        if (needRemeasure)
        {
            SearchCard.Width = SearchCardW;
            SearchCard.UpdateLayout();
        }

        var content = SearchCardScroll.ExtentHeight;

        if (needRemeasure)
        {
            SearchCard.Width = SearchBoxW;
            SearchCard.UpdateLayout();
        }

        // 兜底: 正常情况下布局早就跑过了, 这个分支不会走到
        if (content <= 0) return SearchBoxH + 320;

        // 上限留出上下各 48 的呼吸空间; 真超了就靠内容区自己的滚动条兜住
        var max = Math.Max(SearchBoxH + 120, ActualHeight - 96);
        // 展开高度 = 输入行 + 两框之间的间隙 + 内容框内部高度 + 余量。
        // 内容框自己那 1px 上下边框会吃掉 2px, 由 SearchCardSlack 兜住(它本来就是留给取整误差的)。
        return Math.Min(max, SearchBoxH + SearchContentGap + content + SearchCardSlack);
    }

    /// <summary>
    /// 内容量变了(热搜到货 / 历史展开收起 / 历史被清空 / 加载占位行出现消失) → 卡片高度要重算。
    /// </summary>
    private void OnSearchVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not ("HasHot" or "HistoryExpanded" or "HasSearchHistory" or "HotError" or "HotLoading"
            or "SearchKeyword" or "ShowSearchSuggestions" or "ShowSearchDiscovery"))
            return;
        if (!_searchOpen) return;
        ScheduleOpenHeightSync();
    }

    /// <summary>
    /// 安排一次"重新量高度并调卡片"。**必须延后**, 而且有两个独立的理由, 都是实测踩出来的:
    ///   1. 属性通知发在"数据刚变、容器还没重建"那一刻, 当场量到的 ExtentHeight 还是旧值
    ///      (表现: 点「展开更多」后卡片没长够, 底部溢出 62px);
    ///   2. 展开动画的 Completed 也跑在布局之前, 在那里量同样是旧值
    ///      (表现: 展开高度一直停在"带‘正在获取热搜…’占位行"的那个偏大值, 底部白 42px)。
    /// 于是统一派到 Loaded 优先级(排在本次布局之后), 再补一次 UpdateLayout 兜底。
    /// 展开动画还没结束就先记账, 由 OnSearchOpened 收尾补一次 —— 动画中间插一脚会把动画截断。
    /// </summary>
    private void ScheduleOpenHeightSync()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_searchOpen) return;
            if (!_searchInputReady) { _searchNeedRemeasure = true; return; }
            UpdateLayout();
            SearchCardResize.Animate(SearchCard, ComputeOpenHeight(), SearchResizeMs);
        }));
    }

    /// <summary>
    /// 订阅 VM 的"用户选定了要搜的词", 顺带把上次离开本页时的卡片状态收干净。
    /// 导航切页只是把本页从可视树里摘掉, 状态会留着 —— 不在这里收, 切回来卡片还开着。
    /// </summary>
    private void HookSearchCard()
    {
        var vm = SearchVm;
        if (!ReferenceEquals(_searchHookedVm, vm))
        {
            if (_searchHookedVm != null)
            {
                _searchHookedVm.SearchRequested -= OnSearchRequested;
                _searchHookedVm.PropertyChanged -= OnSearchVmPropertyChanged;
            }
            _searchHookedVm = vm;
            if (_searchHookedVm != null)
            {
                _searchHookedVm.SearchRequested += OnSearchRequested;
                _searchHookedVm.PropertyChanged += OnSearchVmPropertyChanged;
            }
        }

        if (_searchOpen || _searchClosing) ResetSearchCard();

        // 顺手把热搜拉起来(有 10 分钟缓存, 每次回首页再调也只是读缓存):
        // 这样首次点开搜索卡时榜单已经就位, 不会先冒出一行"正在获取热搜…"、等数据到了再把卡片撑高一下。
        if (vm != null) _ = vm.EnsureHotSearchAsync();
    }

    private void OnSearchRequested(string keyword)
    {
        // 先收卡片再跳: 跳过去之后本页就被摘出可视树, 动画留在半路很难看
        ResetSearchCard();
        SvcWindow.Main?.NavigateToSearch(keyword);
    }

    // ---------------- 打开 / 收起 ----------------

    /// <summary>点右上角搜索框: 先平移到页面正中, 再原地展开成卡片</summary>
    private void OpenSearchOverlay()
    {
        if (_searchOpen || _searchClosing) return;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        _searchOpen = true;
        // 遮罩先出来: 展开这一段里点页面任何地方都算"点外面"
        SearchScrim.Visibility = Visibility.Visible;
        // 展开即视为"选中了搜索框": 占位提示渐隐
        RefreshSearchPlaceholder();
        // 热搜是懒加载的: 现在就去拉, 等卡片展开完基本已经就位
        _ = SearchVm?.EnsureHotSearchAsync();
        // 关键词可能还在(上次搜过), 但联想列表在跳页时已经清空了 —— 按当前词补一次。
        SearchVm?.RefreshSuggestions();
        // 高度在变, 这段别让 Auto 闪出滚动条(动画结束再切回 Auto)
        SearchCardScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var w1 = SearchCardW;
        var h1 = ComputeOpenHeight();
        var expand = SearchExpandMs;

        // 居中对齐: 中心天然不动, 只有宽度/高度在长(顶部固定, 卡片往下长高)。
        // SearchCardTrans 恒为 0, 不再有 X 平移段。
        SearchCard.BeginAnimation(FrameworkElement.WidthProperty, Keys(
            K(0, SearchBoxW), K(expand, w1, ease)));

        var height = Keys(K(0, SearchBoxH), K(expand, h1, ease));
        height.Completed += (_, _) => OnSearchOpened();
        SearchCard.BeginAnimation(FrameworkElement.HeightProperty, height);

        // 内容框随展开淡入 —— 底色硬切在动画里很跳。搜索框自己不用淡入: 它一直都在,
        // 展开只是"旁边多长出一个框"。
        FadeIn(SearchContentBox, 0, expand);
        // 框里的内容等长开一点再露, 看着像"被框一点点让出来"
        FadeIn(SearchCardScroll, (int)(expand * 0.35), (int)(expand * 0.65));
    }

    private void OnSearchOpened()
    {
        _searchInputReady = true;
        SearchCardScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        // 展开途中热搜到货之类让内容变多了: 这时才补一次高度(动画期间插一脚会把动画截断)
        if (_searchNeedRemeasure)
        {
            _searchNeedRemeasure = false;
            ScheduleOpenHeightSync();
        }
        // 点搜索框的意图就是要打字, 展开完直接把焦点交过去
        SearchKeywordBox.Focus();
    }

    /// <summary>收起: 内容先淡出 → 缩回灰条 → 滑回右上角。任何时刻都能调(半路也收得回去)</summary>
    private void CloseSearchOverlay()
    {
        if (!_searchOpen) return;
        _searchOpen = false;
        _searchInputReady = false;
        _searchClosing = true;

        // 拿当前值当起点: 动画被打断时就从这一刻的尺寸收回去, 不跳
        var w0 = SearchCard.Width > 0 ? SearchCard.Width : SearchBoxW;
        var h0 = SearchCard.Height > 0 ? SearchCard.Height : SearchBoxH;

        var fade = TimeSpan.FromMilliseconds(SearchFadeOutMs);
        // From **必须显式给当前值**: 不写 From 时动画从属性**基值**起步, 而基值仍是收起态的 0,
        // 内容会先"啪"地跳成全不透明再淡出。
        SearchCardScroll.BeginAnimation(OpacityProperty,
            new DoubleAnimation(SearchCardScroll.Opacity, 0, fade));

        var hold = SearchFadeOutMs;
        var end = SearchFadeOutMs + SearchCollapseMs;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fadeBack = new TimeSpan(0, 0, 0, 0, SearchCollapseMs);

        SearchContentBox.BeginAnimation(OpacityProperty,
            new DoubleAnimation(SearchContentBox.Opacity, 0, fadeBack) { BeginTime = fade });

        // 居中对齐: 收起只有尺寸在缩, 没有位移
        SearchCard.BeginAnimation(FrameworkElement.WidthProperty, Keys(
            K(0, w0), K(hold, w0), K(end, SearchBoxW, ease)));

        var height = Keys(K(0, h0), K(hold, h0), K(end, SearchBoxH, ease));
        height.Completed += (_, _) => ResetSearchCard();
        SearchCard.BeginAnimation(FrameworkElement.HeightProperty, height);
    }

    /// <summary>
    /// 恢复成收起态并清掉全部动画。
    ///
    /// 必须清动画: 关键帧动画是 HoldEnd 的, 不清的话属性被动画值一直占着 —— 下次打开时
    /// 关键帧的起点就不再是收起值, 窗口缩放后卡片也回不到收起尺寸。
    /// </summary>
    private void ResetSearchCard()
    {
        _searchOpen = false;
        _searchClosing = false;
        _searchInputReady = false;
        _searchNeedRemeasure = false;

        SearchCard.BeginAnimation(FrameworkElement.WidthProperty, null);
        SearchCard.BeginAnimation(FrameworkElement.HeightProperty, null);
        SearchCardTrans.BeginAnimation(TranslateTransform.XProperty, null);
        SearchContentBox.BeginAnimation(OpacityProperty, null);
        SearchCardScroll.BeginAnimation(OpacityProperty, null);
        SearchCardBgHover.BeginAnimation(OpacityProperty, null);
        SearchInputRing.BeginAnimation(OpacityProperty, null);

        // 先清动画再落本地值, 否则会被残留的动画值顶掉
        SearchCard.Width = SearchBoxW;
        SearchCard.Height = SearchBoxH;
        SearchCardTrans.X = 0;   // 居中对齐后恒为 0(保留元素本身, 动画代码仍会碰它)
        SearchContentBox.Opacity = 0;
        SearchCardScroll.Opacity = 0;
        SearchCardBgHover.Opacity = 0;
        SearchInputRing.Opacity = 0;
        SearchCardScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        SearchScrim.Visibility = Visibility.Collapsed;
        // 卡片收起后占位提示要回来(淡入)
        RefreshSearchPlaceholder();
    }

    /// <summary>
    /// 窗口尺寸变了: 卡片开着也不需要补偿 —— 居中对齐跟着布局走,
    /// 中心永远在页面正中(保留空实现是给 SizeChanged 的订阅留个语义清晰的落点)。
    /// </summary>
    private void RelayoutSearchCard()
    {
    }

    // ---------------- 输入框 / 遮罩的交互 ----------------

    /// <summary>
    /// 收起态: 点卡片(连输入框一起)只当"打开", 不把光标落进输入框 —— 点这个条的意图是要
    /// 搜索面板, 而不是在这里盲打。展开动画结束时才由 OnSearchOpened 把焦点交过去。
    /// 展开态不拦: 那时点输入框就该正常定位光标、选中文字。
    /// </summary>
    private void OnSearchCardPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_searchInputReady) return;
        e.Handled = true;
        OpenSearchOverlay();
    }

    /// <summary>
    /// 聚焦 / 失焦: 搜索框那圈**粉色描边**淡入淡出。
    /// (2026-09-26 需求一路在变: 先"描边做成光晕", 又"光晕不明显"加强, 最终定回"去除光晕、增加粉色描边" ——
    ///  现在就是最简单的一圈 2px 描边。)
    ///
    /// 为什么用动画而不是样式触发器: 直接切会"啪"地亮起来, 淡入才和卡片其它淡入淡出一套语言。
    /// From 取当前值, 所以淡出途中再聚焦也不会跳。
    /// </summary>
    private void OnSearchKeywordGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        FadeSearchRing(true);
        RefreshSearchPlaceholder();
    }

    private void OnSearchKeywordLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        FadeSearchRing(false);
        RefreshSearchPlaceholder();
    }

    private void FadeSearchRing(bool on)
        => SearchInputRing.BeginAnimation(OpacityProperty,
            new DoubleAnimation(SearchInputRing.Opacity, on ? SearchRingOpacity : 0,
                TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

    // ---------------- 占位提示("搜索你感兴趣的视频") ----------------
    // 2026-10-03 用户要求: 搜索框里有这句提示, 选中(聚焦)时渐隐消失。
    // 显隐三条件: 有文字 / 聚焦中 / 卡片展开中 —— 任一成立就藏。
    // ★ 淡出而不是瞬间消失: 与搜索卡其它淡入淡出是同一套语言。

    /// <summary>占位提示渐隐/渐显的目标透明度。0 = 藏, 1 = 显。</summary>
    private const double PlaceholderVisibleOpacity = 1.0;
    private const int PlaceholderFadeMs = 160;

    private void RefreshSearchPlaceholder()
    {
        var visible = string.IsNullOrEmpty(SearchKeywordBox.Text)
                      && !SearchKeywordBox.IsKeyboardFocusWithin
                      && !_searchOpen;
        SearchPlaceholder.BeginAnimation(OpacityProperty,
            new DoubleAnimation(SearchPlaceholder.Opacity, visible ? PlaceholderVisibleOpacity : 0,
                TimeSpan.FromMilliseconds(PlaceholderFadeMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    /// <summary>悬停加深。2026-09-26 起这层只盖住搜索框自己(事件挂在输入行上), 所以两种状态都要亮。</summary>
    private void OnSearchCardMouseEnter(object sender, MouseEventArgs e)
        => SearchCardBgHover.BeginAnimation(OpacityProperty,
            new DoubleAnimation(SearchCardBgHover.Opacity, 1, TimeSpan.FromMilliseconds(120)));

    private void OnSearchCardMouseLeave(object sender, MouseEventArgs e)
    {
        SearchCardBgHover.BeginAnimation(OpacityProperty,
            new DoubleAnimation(SearchCardBgHover.Opacity, 0, TimeSpan.FromMilliseconds(140)));
    }

    private void OnSearchScrimClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseSearchOverlay();
    }

    /// <summary>Esc 关掉卡片。挂在卡片上: PreviewKeyDown 是从根往焦点元素隧道的, 焦点在不在输入框都能收到。</summary>
    private void OnSearchCardPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseSearchOverlay();
    }

    private void OnSearchKeywordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        SearchVm?.RunSearchCommand.Execute(null);
    }

    private void OnSearchGoClick(object sender, RoutedEventArgs e)
    {
        // 收起态点放大镜 = 打开面板(正常流程里这次点击已被卡片自己拦下, 这里只是兜底);
        // 展开态 = 用当前词搜一次。
        if (!_searchInputReady) OpenSearchOverlay();
        else SearchVm?.RunSearchCommand.Execute(null);
    }

    private void OnHotSearchRowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: HotSearchItem item }) return;
        e.Handled = true;
        SearchVm?.UseHotSearchCommand.Execute(item);
    }
}

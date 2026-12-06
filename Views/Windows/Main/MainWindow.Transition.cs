using System;
using System.Collections.Generic;
using System.Linq;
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
using BiliDesk.ViewModels;
using BiliDesk.Views;
using BiliDesk.Views.Controls;
using BiliDesk.Views.Pages;

namespace BiliDesk;

public partial class MainWindow : FluentWindow
{
    /// <summary>
    /// 切到某个分区页并加载数据。入口: 左上角 logo 的分区面板。
    /// 与 NavigateToSearch 同一套路 —— 不新开窗口, 走导航栏那套切页。
    /// 返回 Task 而不是 async void: 调用方(分区面板点击)不关心结果, 但异常必须能顺着
    /// Task 走, 而不是变成进程级未处理异常。
    ///
    /// ★★ 顺序必须是"**先切页, 再拉数据**"(2026-10-02 修, 用户报"第一次进分区页卡一秒才加载"):
    ///   原来的写法是 `await page.OpenAsync(...)` 之后才 `_vm.Navigate(PageKey.Region)` ——
    ///   于是整个网络请求(首次进某分区实测 ~1s)期间, 界面**还停在首页**、分区页压根没上屏,
    ///   用户看到的就是"点了没反应 / 卡了一秒", 然后页面突然跳出来。而分区页上那个
    ///   「正在加载…」转圈绑的是 `RegionViewModel.Loading`, 页面不上屏它永远没机会显示。
    ///   切开之后: 切页是同步的(立即上屏, 转圈开始转), 数据在后台填。
    ///   ★ 注意别把 await 挪回来"顺手"等待 —— 那样等于把上面这个 bug 再写一遍。
    /// </summary>
    public async Task NavigateToRegion(string name, int tid)
    {
        // 先去分区页(同步上屏) —— 转圈立刻可见, 不再有"点了卡一秒"的空白期
        _vm.Navigate(PageKey.Region);
        if (PageOf(PageKey.Region) is RegionPage page) await page.OpenAsync(name, tid);

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    // ------------------------------------------------------------ 切页过渡

    /// <summary>切页过渡。导航页与内嵌页统一使用 Claude 风格, 见 <see cref="PageTransition"/>。</summary>
    private PageTransition? _navTransition;

    private PageTransition NavTransition => _navTransition ??= new PageTransition();

    /// <summary>当前可见页面。页面对象常驻 <see cref="PageLayer"/>，切页只切 Visibility。</summary>
    private FrameworkElement? _currentPage;

    /// <summary>
    /// 切换页面。
    ///
    /// ★★★ 2026-11-07 重做: 页面**不再摘出可视树**，全部常驻 PageLayer。
    ///   旧实现每次切页都把 ContentControl.Content 换掉，旧页一离开可视树就丢了布局状态；
    ///   首页是零虚拟化卡片墙，重新挂回时要重新测量/排布整棵树 —— 本机探针实测
    ///   430 张卡 89ms、830 张 176ms、1530 张 278ms，慢机器上就是用户报的"白屏一秒"。
    ///   现在旧页只是 Visibility.Collapsed（不渲染、不参与布局，但**布局状态保留**），
    ///   探针实测 830 张卡 Collapsed→Visible 的 UpdateLayout 只要 11ms。
    ///
    /// ★ 新页一定先在**旧页仍然完整可见**的时候完成布局，然后再播过渡；
    ///   所以无论页面多重建、第一次建页要多久，用户看到的都是旧页，不会出现白底。
    ///
    /// ★ 2026-12-05: 默认改为 Claude 网页式入场 —— 旧页保持完整, 新页在旧页遮挡下布局;
    ///   起播同一拍换页并显示新页底色, 内容在 170ms 内快速淡入 + 上浮 8px。
    ///   整段只有一层内容参与动画, 不叠化新旧页面, 也不做缩放/位图缓存。
    ///   内嵌页同样复用 <see cref="PageTransition.Enter"/>, 全应用只保留这一套切页动画。
    /// </summary>
    private void ShowPage(PageKey key, bool animate)
    {
        // 切页时详情遮罩必须收掉, 否则会盖在新页面上
        if (_dynamicDetailOpen) CloseDynamicDetail(immediate: true);

        // 在途过渡先立即落定, 再建页/换页: 否则"建一个很重的页面"会卡住正在跑的动画
        // (首次建页要解析整棵 XAML, 首页实测 ~360ms)。
        if (NavTransition.InFlight) NavTransition.FinishNow();

        // ★ 诊断标记(2026-11-28): 建页 + 整页布局是已知最慢的 UI 路径之一
        //   (首次建首页实测 ~360ms, 之后还有目标页的 UpdateLayout)。
        //   冻结看门狗靠这个标记判断 UI 线程卡在哪(见 DiagnosticsState.BeginUiOperation)。
        //   ★ 标记必须包住 **PageOf(真正建页)** —— 只包 ShowAnimated 的话,
        //     最慢的那一段(解析整棵 XAML)反而落在标记外面, 等于没测到。
        using var _pageScope = DiagnosticsState.BeginUiOperation("切换页面到 " + key);

        var target = PageOf(key);

        // 首次显示(窗口刚出来)不播过渡: 那时还没有"上一个页面"可淡出。
        if (!animate)
        {
            NavTransition.Cancel();
            ShowImmediately(target);
            return;
        }

        // 目标就是当前页: 直接返回, 免得"点当前导航项"白播一段动画。
        if (ReferenceEquals(_currentPage, target)) return;

        // ★ 软件渲染下不做切页淡入淡出(2026-12-02): 大卡片墙在 CPU 合成时,
        //   290ms 的透明度动画本身就是额外负担, 观感也更像"卡住"。直接无缝换页。
        if (App.IsSoftwareRendering)
        {
            NavTransition.Cancel();
            ShowImmediately(target);
            return;
        }

        ShowAnimated(target);
    }

    /// <summary>不播过渡、立即显示某一页(首次显示 / 软件渲染切页 / 过渡被打断时的兜底)。</summary>
    private void ShowImmediately(FrameworkElement page)
    {
        AttachPage(page);

        // ★ 新页先在旧页仍完整可见时完成布局, 再收起旧页(2026-12-02):
        //   软件渲染路径直接走这里, 如果不先布局, 旧页一收起、新页还没排好,
        //   会闪一帧页面底色。旧页在上层遮挡时付掉布局, 用户看不到任何空白。
        var previous = _currentPage;
        if (previous != null && !ReferenceEquals(previous, page))
        {
            Panel.SetZIndex(page, 1);
            Panel.SetZIndex(previous, 2);
            NavTransition.ResetVisual(page);
            page.Visibility = Visibility.Visible;
            page.IsHitTestVisible = false;
            FilterService.Instance.RefreshPendingVisible();
            page.UpdateLayout();
        }

        foreach (var child in PageLayer.Children.OfType<FrameworkElement>())
        {
            if (!ReferenceEquals(child, page) && child.Visibility != Visibility.Collapsed)
                child.Visibility = Visibility.Collapsed;
        }

        // 页面本身与它的内容都复位成不透明 —— 上一次过渡被打断时内容可能停在 0。
        NavTransition.ResetVisual(page);
        page.Visibility = Visibility.Visible;
        page.IsHitTestVisible = true;
        Panel.SetZIndex(page, 1);
        _currentPage = page;
        // 这页离开期间屏蔽条件可能变过: 先把挂起的视图补刷掉, 再交还给渲染(同一拍, 不会闪旧内容)
        FilterService.Instance.RefreshPendingVisible();
        MemoryTrim.RequestTrim();
    }

    /// <summary>带 Claude 风格入场地切到某一页。见 <see cref="ShowPage"/> 的说明。</summary>
    private void ShowAnimated(FrameworkElement target)
    {
        AttachPage(target);

        var outgoing = _currentPage;
        if (outgoing == null || ReferenceEquals(outgoing, target))
        {
            ShowImmediately(target);
            return;
        }

        // ★ z 序必须在目标页 Visible **之前**摆好: 页面是按创建顺序加进 Children 的,
        //   新页面天然排在后面(更靠上)。若先 Visible 再设 ZIndex, 它会在 UpdateLayout 那一拍
        //   直接盖住旧页 —— 用户会看到一眼"还没排好的新页面"。
        Panel.SetZIndex(target, 1);
        Panel.SetZIndex(outgoing, 2);

        // 目标页先完成布局: 此刻旧页仍然完整地盖在上面, 这里花多少时间用户都看不到白底。
        // (之前显示过的页面是 Collapsed 回来的, 布局状态还在, 这一句通常只要十几毫秒。)
        // ★ 必须在 Visible **之前**把它整页置为不可见: 页面底色是半透明的, 以不透明状态
        //   上屏哪怕一帧, 也会和旧页底色叠成更深的一档(见 NavTransition.PrepareIncoming)。
        //   起播时策略会在同一拍点亮新页底色, 内容此时仍为 0, 不会与旧页内容重叠。
        NavTransition.PrepareIncoming(target);
        target.Visibility = Visibility.Visible;
        target.IsHitTestVisible = false;
        // 旧页还完整盖在上面, 这里补刷挂起的屏蔽视图 —— 花的时间藏在过渡里, 用户看不到
        FilterService.Instance.RefreshPendingVisible();
        target.UpdateLayout();

        // 旧页保持完整且锁定点击; 策略起播时换页, 新页内容再快速淡入。
        outgoing.Visibility = Visibility.Visible;
        outgoing.IsHitTestVisible = false;

        NavTransition.Run(outgoing, target,
            swap: () =>
            {
                // Claude 策略在起播同一拍调用: 旧页内容仍完整, 新页内容为 0;
                // 收起旧页后新页只有底色, 随后内容淡入, 不存在两页内容同屏的帧。
                outgoing.Visibility = Visibility.Collapsed;
                Panel.SetZIndex(target, 2);
                Panel.SetZIndex(outgoing, 0);
                _currentPage = target;
            },
            done: () =>
            {
                target.IsHitTestVisible = true;
                MemoryTrim.RequestTrim();
            });
    }

    /// <summary>
    /// 把页面挂进 PageLayer(只挂一次)。页面常驻, 切页只改 Visibility —— 布局状态必须留住。
    /// 初始为 Collapsed + Opacity 0: 既不会在切页动画里抢先露出来, 也不参与布局。
    /// </summary>
    private void AttachPage(FrameworkElement page)
    {
        if (ReferenceEquals(page.Parent, PageLayer)) return;
        page.Visibility = Visibility.Collapsed;
        page.Opacity = 0;
        page.IsHitTestVisible = false;
        Panel.SetZIndex(page, 0);
        PageLayer.Children.Add(page);
    }
}

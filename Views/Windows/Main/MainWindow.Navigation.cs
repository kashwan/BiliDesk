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
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        using var _op = DiagnosticsState.BeginUiOperation("主窗口首次加载");
        // 主界面窗口记忆: 构造期的定位在 PerMonitorV2 高缩放下可能是偏的(与播放器同因),
        // 实体化后再套一次, 再按真实显示器做一次"副屏被拔"的可见性兜底。
        ReapplyRememberedMainPlacement();
        // 首次显示不播入场动画: 窗口刚出来, 再叠一层淡入会很怪。
        ShowPage(_vm.Current, animate: false);
        _ = (PageOf(PageKey.Home) as HomePage)?.Init();
        PrewarmLazyPages();
    }

    // ------------------------------------------------------------ 懒建页面预热

    /// <summary>
    /// 空闲预热左侧导航页「关注 / 我的 / 设置」, 以及「历史 / 收藏 / 稍后再看」三个懒建页(2026-12-01)。
    ///
    /// ★ 为什么: 页面对象常驻 PageLayer、切页只切 Visibility, 于是"第一次进入"要付一次
    ///   `new XxxPage()` 的整页 XAML 解析(在点击线程上同步执行, 界面会卡一下), 之后命中
    ///   <see cref="_pages"/> 缓存就流畅了 —— 正是"首次卡、再进不卡"的根。
    ///   这里把页面构造提前到**应用空闲**时做(每次空闲只建一个, 错开峰值),
    ///   用户真正点击时直接命中缓存, 点击帧只剩"挂载 + 空墙布局"。
    ///
    /// ★ 左侧导航最容易来回点, 所以先排 Follow/Mine/Settings(Home 启动时已建)。
    /// ★ 只**构造**、不 `AttachPage`、不进可视树 ⇒ 不触发 Loaded、不发起任何网络请求。
    /// ★ 用户若在预热前就点了某页, 走原懒建路径, 结果一致。
    /// </summary>
    private void PrewarmLazyPages()
    {
        var queue = new Queue<PageKey>();
        queue.Enqueue(PageKey.Follow);
        queue.Enqueue(PageKey.Mine);
        queue.Enqueue(PageKey.Settings);
        queue.Enqueue(PageKey.History);
        queue.Enqueue(PageKey.Favorites);
        queue.Enqueue(PageKey.WatchLater);
        PumpPrewarm(queue);
    }

    private void PumpPrewarm(Queue<PageKey> queue)
    {
        if (queue.Count == 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            if (queue.Count == 0) return;
            var key = queue.Dequeue();
            // 已建过(用户先点过)就跳过; 构造失败也绝不影响导航
            if (!_pages.ContainsKey(key))
            {
                try
                {
                    using (DiagnosticsState.BeginUiOperation("页面预热 " + key))
                    {
                        PageOf(key);
                    }
                }
                catch (Exception ex)
                {
                    App.ReportError(ex);
                }
            }
            // 剩余页面在下一个空闲帧继续, 避免一次性吃掉一整帧
            PumpPrewarm(queue);
        }));
    }

    /// <summary>
    /// 关闭键的行为。
    ///
    /// 默认(**关闭时最小化到托盘** 打开): 取消这次关闭, 把窗口藏进托盘, 进程继续跑 ——
    /// 双击托盘图标恢复, 退出走托盘右键菜单。设置里关掉这个开关就恢复成"关掉即退出"。
    ///
    /// 两种情况必须放行, 否则会卡死退出流程:
    ///   1. App.IsExiting(托盘菜单点「退出」/ 系统关机注销) —— 那是明确要退, 不能再拦;
    ///   2. 免责声明等流程里的显式 Shutdown。
    ///
    /// ShutdownMode 保持 OnMainWindowClose 不变: 关闭键的语义由这里决定,
    /// 而"真的退出"那条路走 Application.Shutdown(), 两条线互不干扰。
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // ★ 必须放在"关闭到托盘"分支之前: 那条路会 Cancel 这次关闭,
        //   用户的心智仍然是"我关了一次窗口", 位置应该被记住。
        SaveMainWindowPlacement();
        if (!App.IsExiting && Svc.Settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            // ★ 收进托盘 = 用户明确不看了: 立刻做一次"GC + 交还工作集"。
            //   窗口已经隐藏, 阻塞几十毫秒不会被看到; 否则托盘里的进程会一直占着
            //   一屏封面/卡片的工作集, 任务管理器里显得"关不掉"。
            //   正在播放视频时跳过 —— 阻塞式 GC 会让画面/声音抖一下。
            // ★ 2026-12-05: 走到这里时窗口**已经 Hide()** 了(不可见), 所以显式传 false
            //   才是本意 —— 完整的阻塞式释放 + 交还工作集: 用户看不见, 数字也立刻回落。
            if (!Svc.Player.IsPlaying) MemoryTrim.RequestIdleRelease(windowVisible: false);
            return;
        }
        base.OnClosing(e);
    }

    private void OnPageChanged()
    {
        // 任何一次导航都意味着"离开内嵌页" —— 点导航栏里的任意一项(包括当前项)都会回到导航页,
        // 所以这里先无条件关掉它, 不要去猜用户想不想要那个覆盖层留着。
        HideEmbedded();
        HidePartition();
        ShowPage(_vm.Current, animate: true);
    }

    /// <summary>
    /// 左侧导航栏的点击。
    /// 用 Click + Tag 而不是直接绑 Command: RadioButton 点自己时不会再触发 Checked(已经是选中态),
    /// 而"点当前项"是有意义的 —— 它要负责把内嵌的 UP 主主页收起来。Click 每次都会来。
    /// </summary>
    private void OnNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PageKey key }) _vm.Navigate(key);
    }

    // ------------------------------------------------------------ 内嵌页(UP 主主页等)

    /// <summary>
    /// 在主窗口内容区里打开一个页面: 盖在导航页之上, 自带一条"返回"头。
    ///
    /// 用于 UP 主主页这类"从当前页面点进去、又要能退回来"的页面。
    /// 以前这里是 new 一个独立 Window —— 观感像换了另一个程序, 关掉时还容易连主界面一起关,
    /// 而且那个窗口不在导航体系里, 点哪都回不到刚才的位置。
    /// </summary>
    public void ShowEmbeddedPage(FrameworkElement page, string title)
    {
        if (page == null) return;

        // ★ 清掉正文链接可能留下的鼠标捕获: 只读 RichTextBox 点击 @提及后,
        //   捕获常常还留在原评论的文本框上; 打开内嵌页等于换了"当前操作对象",
        //   不清掉的话之后点主窗口任何位置都会被重定向回那个链接 ——
        //   表现为"点哪又跳一次主页"、返回按钮也点不动。
        MouseCaptureGuard.ReleaseFromRichTextLinks();

        // ★ 先把当前内嵌页压栈(2026-11-21): 从 UP 主页点进合集详情后, 返回要回到 UP 主页,
        //   而不是一路退到导航页。只有"从导航页第一次打开"时才清空历史。
        if (EmbeddedHost.Visibility == Visibility.Visible &&
            EmbeddedContent.Content is FrameworkElement current)
        {
            _embeddedHistory.Add((current, EmbeddedTitle.Text));
            if (_embeddedHistory.Count > MaxEmbeddedHistory)
                _embeddedHistory.RemoveAt(0);   // 丢最旧的一层, 防止页面对象无限累积
        }
        else if (EmbeddedHost.Visibility != Visibility.Visible)
        {
            _embeddedHistory.Clear();
        }

        DisplayEmbeddedPage(page, title, animate: true);
    }

    /// <summary>
    /// 内嵌层当前显示的**就是**这个 UP 的主页。
    ///
    /// ★ 防"同一个主页被重复压栈": 点击 @提及/头像时若目标主页已经开着,
    ///   再 new 一个同样的 UserSpacePage 塞进内嵌层, 用户点一次「返回」只是回到
    ///   另一份一模一样的主页, 看起来像"返回没反应, 连点几下才退出去"。
    ///   调用方(NavigationDispatcher)据此直接复用现有页。
    /// </summary>
    public bool IsShowingUserSpace(long mid)
        => mid > 0
           && EmbeddedHost.Visibility == Visibility.Visible
           && EmbeddedContent.Content is Views.Pages.UserSpacePage page
           && page.CurrentMid == mid;

    /// <summary>
    /// 内嵌页的「返回」: 有历史就弹回上一层, 没有才收起内嵌层露出导航页。
    /// 返回按钮与鼠标侧键都走这里(见 OnEmbeddedBackClick / OnPreviewMouseDown)。
    /// </summary>
    public void GoBackEmbedded()
    {
        if (_embeddedHistory.Count == 0)
        {
            HideEmbedded();
            return;
        }

        var last = _embeddedHistory[^1];
        _embeddedHistory.RemoveAt(_embeddedHistory.Count - 1);
        // 返回时不播入场动画: 上一页本来就"还在那里", 再淡入会显得像重新打开了一遍。
        DisplayEmbeddedPage(last.Page, last.Title, animate: false);
    }

    /// <summary>把指定页面放进内嵌层(不碰返回栈, 栈的入/出由调用方管理)。</summary>
    private void DisplayEmbeddedPage(FrameworkElement page, string title, bool animate)
    {
        // 先落定导航页/上一段内嵌页的 Claude 入场, 再准备新页。
        // 内嵌页会藏起整个 PageLayer, 不能让原页面停在内容半透明的中途。
        if (NavTransition.InFlight) NavTransition.FinishNow();
        NavTransition.PrepareIncoming(page);

        EmbeddedTitle.Text = title;
        EmbeddedContent.Content = page;

        // UP 主主页 / 番剧详情 / 合集详情 / 我的空间页的返回按钮放右上角
        // (2026-11-27、2026-11-28 用户要求): 标题仍在左, 返回贴右。
        // 按页面类型判断而不是按"谁调用了 ShowEmbeddedPage": 返回栈回弹的上一页也要还原同样的位置。
        var backOnRight = page is UserSpacePage or BangumiPage or SpaceCollectionPage or UserCenterPage
            or ArticlePage or ArticleCollectionPage;
        DockPanel.SetDock(EmbeddedBackButton, backOnRight ? Dock.Right : Dock.Left);
        EmbeddedTitle.Margin = backOnRight ? new Thickness(0) : new Thickness(14, 0, 0, 0);

        // 页面层整体藏起来(显示中的那一页保持原状, 收起内嵌页后立刻还原, 不必重新布局)
        PageLayer.Visibility = Visibility.Collapsed;
        EmbeddedHost.BeginAnimation(OpacityProperty, null);
        EmbeddedHost.Opacity = 1;
        EmbeddedHost.Visibility = Visibility.Visible;
        page.UpdateLayout();

        if (animate)
        {
            // 与导航页完全相同的 Claude 入场: 170ms 淡入 + 8px 上浮, 不再单独维护一套参数。
            NavTransition.Enter(page);
        }
        else
        {
            // 返回栈弹回时上一页仍保留原状, 不重播入场。
            NavTransition.Cancel();
            NavTransition.ResetVisual(page);
        }

        // 触发源可能在别的窗口上(例如在播放器里点了 UP 主头像)。
        // 那样页面虽然已经内嵌到主窗口, 用户却看不到 —— 所以这里主动把主窗口提到前面。
        // 只在"没最小化"的前提下 Activate, 不去动别人的窗口状态。
        if (!IsActive)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }
    }

    /// <summary>关掉内嵌层, 露出之前的导航页。导航切换走这里, 返回走 <see cref="GoBackEmbedded"/>。</summary>
    public void HideEmbedded()
    {
        // 收起内嵌层 = 整段内嵌浏览结束, 历史一并清掉(下个入口重新开始)
        _embeddedHistory.Clear();
        // 收起时先取消内嵌页入场, 避免旧 Completed 回调在页面释放后继续改视觉状态。
        if (NavTransition.InFlight) NavTransition.FinishNow();
        if (EmbeddedHost.Visibility != Visibility.Visible) return;
        // 先清掉淡入动画: 不然下次显示时 Opacity 的动画值还挂着, 会跳过入场动画直接跳满
        EmbeddedHost.BeginAnimation(OpacityProperty, null);
        EmbeddedHost.Opacity = 0;
        EmbeddedHost.Visibility = Visibility.Collapsed;
        // 释放页面对象: 下次点进来重新 new 一个, 顺带重新拉一次数据(而不是显示上次的旧资料)
        EmbeddedContent.Content = null;
        PageLayer.Visibility = Visibility.Visible;
        // 回来时把"离开期间变过的屏蔽条件"补刷掉(内嵌的 UP 主主页也一样)
        FilterService.Instance.RefreshPendingVisible();
    }

    private void OnEmbeddedBackClick(object sender, RoutedEventArgs e) => GoBackEmbedded();

    /// <summary>
    /// 切到「消息」页并直接打开与指定 UP 的私信会话(UP 主主页「私信」入口)。
    ///
    /// 与 <see cref="NavigateToSearch"/> 同一套路 —— 不新开窗口, 走导航栏那套切页。
    /// 先切页(同步上屏), 再把"要打开哪个会话"交给消息页的 VM:
    /// 会话列表还没加载过时由 VM 记下目标, LoadAsync 拉完会话后选中它。
    /// </summary>
    public void NavigateToMessageUser(long mid, string name = "", string face = "")
    {
        if (mid <= 0) return;

        _vm.Navigate(PageKey.Messages);
        if (PageOf(PageKey.Messages) is MessagesPage page &&
            page.DataContext is MessagesViewModel vm)
        {
            _ = vm.OpenConversationAsync(mid, name, face);
        }

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>
    /// 切到「搜索」页并立刻用给定关键词搜一次(首页右上角搜索卡用)。
    ///
    /// 刻意不新开窗口: 搜索页本来就在左侧导航栏里, 走同一套切页逻辑 ——
    /// 用户之后从搜索页点别的导航项时, 位置关系仍然是熟悉的那一套。
    /// </summary>
    public void NavigateToSearch(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return;

        if (PageOf(PageKey.Search) is SearchPage page && page.DataContext is SearchViewModel vm)
        {
            // setter 会把"搜索历史条"收起来, 并顺带问一次联想词;
            // 但这次是"带着关键词跳过来", 卡片还没展开, 那次请求没有意义 —— 立刻清掉。
            // 用户之后聚焦搜索框时会按当前关键词重新请求。
            vm.Keyword = keyword.Trim();
            Svc.SearchSuggestions.Clear();
            _ = vm.SearchAsync();
        }

        _vm.Navigate(PageKey.Search);

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
}

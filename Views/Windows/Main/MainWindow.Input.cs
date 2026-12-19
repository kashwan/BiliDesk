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
    private void OnUserActivity(object sender, InputEventArgs e)
        => _lastInputTick = Environment.TickCount64;

    // ------------------------------------------------------------ F5 刷新

    /// <summary>
    /// F5 = 刷新当前页面(2026-11-12 用户要求"所有的刷新绑定到 F5")。
    /// 优先走页面自己的 <see cref="IRefreshable"/>: 首页/关注/分区/我的页的刷新带
    /// "滚回顶部、短内容补页"等视图动作, 必须复用它们原来那条路径;
    /// 只绑了命令的页面(历史/收藏/稍后再看/缓存/消息/UP 主页)退化为执行刷新命令。
    /// 内嵌页(UP 主主页等)盖在 PageLayer 上时, 先刷它。
    ///
    /// ★ 2026-11-28: 快捷键可配置后, 这里不再写死 Key.F5, 而是查 ShortcutService 的映射。
    /// </summary>
    private void OnRefreshKey(object sender, KeyEventArgs e)
    {
        // 设置页正在录制新快捷键时, 不能把这次按键当成"刷新"用掉 ——
        // 用户完全可能把某个播放器动作改成 F5(主窗口的处理器比捕获框先收到隧道事件)。
        if (ShortcutBox.IsAnyCapturing) return;

        if (Svc.Shortcuts.Match(e) != ShortcutAction.Refresh) return;

        // 用户把刷新改成字母键后, 输入框里的正常打字不能被抢走。
        // 默认的 F5 是功能键, 保持"任何焦点下都能刷新"的原有手感。
        if (ShortcutService.RealKey(e) != Key.F5 && IsEditingText()) return;

        e.Handled = true;

        if (EmbeddedHost.Visibility == Visibility.Visible)
        {
            if (EmbeddedContent.Content is IRefreshable embeddedPage)
            {
                embeddedPage.Refresh();
                return;
            }
            TryRefreshByCommand(EmbeddedContent.Content as FrameworkElement);
            return;
        }

        if (_currentPage is IRefreshable page)
        {
            page.Refresh();
            return;
        }
        TryRefreshByCommand(_currentPage);
    }

    /// <summary>焦点是否在可编辑文本里(把刷新改成字母键后, 不能抢走正常打字)</summary>
    private static bool IsEditingText()
        => Keyboard.FocusedElement is TextBoxBase or PasswordBox;

    /// <summary>页面没有实现 <see cref="IRefreshable"/> 时: 直接执行 ViewModel 上的刷新命令。</summary>
    private static void TryRefreshByCommand(FrameworkElement? page)
    {
        var vm = page?.DataContext;
        if (vm == null) return;
        foreach (var name in new[] { "RefreshCommand", "ReloadCommand" })
        {
            if (vm.GetType().GetProperty(name)?.GetValue(vm) is not ICommand cmd) continue;
            if (cmd.CanExecute(null)) cmd.Execute(null);
            return;
        }
    }

    private void StartForegroundIdleTimer()
    {
        if (_foregroundIdleTimer != null) return;
        _foregroundIdleTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(15),
        };
        _foregroundIdleTimer.Tick += (_, _) =>
        {
            // 后台/最小化由 Deactivated 那条路负责, 这里只处理"窗口在前台但没人动"
            if (!IsActive || !IsVisible || WindowState != WindowState.Normal) return;
            if (Environment.TickCount64 - _lastInputTick < ForegroundIdleMs) return;
            // ★ 正在播放时不能做阻塞式 GC/交还工作集(会打断播放/渲染), 但也不能**完全不收** ——
            //   长时播放里封面位图/弹幕列表/评论树全靠终结器, 内存只涨不落(2026-12-06)。
            //   播放期走温和路径: 后台并发回收 + 256MB/5 分钟闸门, UI 线程不参与。
            if (Svc.Player.IsPlaying) { MemoryTrim.RequestPlaybackTrim(); return; }
            // ★ 这条路径跑在"窗口**还可见**、只是没人操作"的时刻 ——
            //   传 IsVisible 让 MemoryTrim 改走温和路径, 不在用户眼前做阻塞式 GC + 交还工作集
            //   (见 MemoryTrim.RequestIdleRelease 的 windowVisible 说明)。
            MemoryTrim.RequestIdleRelease(windowVisible: IsVisible);
        };
        _foregroundIdleTimer.Start();
    }

    /// <summary>失焦多久之后回收。见构造函数里的说明。</summary>
    private const int IdleTrimDelayMs = 5000;

    private DispatcherTimer? _idleTrimTimer;

    private void OnDeactivatedTrim(object? sender, EventArgs e)
    {
        _idleTrimTimer ??= CreateIdleTrimTimer();
        _idleTrimTimer.Stop();
        _idleTrimTimer.Start();
    }

    private void OnActivatedCancelTrim(object? sender, EventArgs e) => _idleTrimTimer?.Stop();

    private DispatcherTimer CreateIdleTrimTimer()
    {
        var t = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(IdleTrimDelayMs),
        };
        t.Tick += (_, _) =>
        {
            t.Stop();
            // 期间可能又激活了(Alt-Tab 回来), 那就不要动
            if (IsActive) return;
            // 收进托盘(Hide(), 非最小化)时由 OnClosing 那条路负责; 最小化要继续往下面走 ——
            // 最小化窗口的 IsVisible 是 false, 不能把它当成"隐藏到托盘"跳过。
            if (!IsVisible && WindowState != WindowState.Minimized) return;
            // 正在看视频时不要做阻塞式 GC/交还工作集 —— 会打断播放/渲染。
            // ★ 但长时播放也不能完全不收: 走播放期的温和路径(见 RequestPlaybackTrim)。
            if (Svc.Player.IsPlaying) { MemoryTrim.RequestPlaybackTrim(); return; }
            // ★ 失焦但窗口仍**在屏幕上**(用户只是切到别的窗口并排看)时,
            //   阻塞式回收仍然可能被看到 —— 交给 MemoryTrim 按可见性分流。
            //   真正的"完全看不见"(最小化 / 收进托盘)才走完整的阻塞式释放。
            MemoryTrim.RequestIdleRelease(windowVisible: IsVisible);
        };
        return t;
    }

    /// <summary>
    /// 取某个页面的实例, 没有就现建一个并缓存(见 _pages 的说明)。
    ///
    /// 页面的 DataContext 必须跟着实例一起建: 各页 VM 的构造里会订阅服务(搜索历史变更、
    /// 推荐算法变更…), 那些是"页面活着就一直听着"的, 分开建会让订阅时机变得难以推理。
    /// </summary>
    private FrameworkElement PageOf(PageKey key)
    {
        if (_pages.TryGetValue(key, out var cached)) return cached;

        FrameworkElement page = key switch
        {
            PageKey.Home => new HomePage { DataContext = new HomeViewModel() },
            PageKey.Follow => new FollowPage { DataContext = new FollowViewModel() },
            PageKey.Search => new SearchPage { DataContext = new SearchViewModel() },
            PageKey.History => new HistoryPage { DataContext = new HistoryViewModel() },
            PageKey.Favorites => new FavoritesPage { DataContext = new FavoritesViewModel() },
            PageKey.Settings => new SettingsPage { DataContext = new SettingsViewModel() },
            // 我的页(2026-09-26 新增): 个人资料 + 快捷入口 + 收藏夹卡片
            PageKey.Mine => new MinePage { DataContext = new MineViewModel() },
            // 这两个页面不在左侧导航栏上: 消息入口在首页右上角工具列, 离线缓存入口在「我的」页
            PageKey.Cache => new CachePage { DataContext = new CacheViewModel() },
            PageKey.Messages => new MessagesPage { DataContext = new MessagesViewModel() },
            // 分区页(也不在导航栏上): 入口是左上角 logo 的分区面板
            PageKey.Region => new RegionPage { DataContext = new RegionViewModel() },
            // 稍后再看(也不在导航栏上): 入口是「我的」页的快捷入口
            PageKey.WatchLater => new WatchLaterPage { DataContext = new WatchLaterViewModel() },
            // 我的订阅(也不在导航栏上): 入口是「我的」页的「我的订阅」/「查看更多」
            PageKey.Subscription => new SubscriptionPage { DataContext = new SubscriptionViewModel() },
            PageKey.CommentRecords => new CommentRecordsPage { DataContext = new CommentRecordsViewModel() },
            // 新增 PageKey 必须在这里显式接上; 别用兜底静默落到某一页
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, "未知页面")
        };

        _pages[key] = page;
        return page;
    }

    /// <summary>
    /// 鼠标侧键 = 页面「返回 / 前进」(2026-11-29 用户要求: 侧键包含前进 + 返回页面)。
    ///
    /// 默认按键映射(用户确认的标准映射):
    ///   · 后侧键 XButton1 = 返回上一页;
    ///   · 前侧键 XButton2 = 前进到下一页。
    /// ★ 2026-12-15 起这两颗键可在设置里关闭或改成别的鼠标键(见 Helpers.SideKeyNavigationPolicy),
    ///   下面用 binding.IsBack / IsForward 判定, 不再写死 XButton1 / XButton2。
    /// 语义是**浏览器式页面历史**(见 MainViewModel / PageHistory): 主窗口里任何切页都会被记住,
    /// 返回能回到上一页(包括首页 / 设置等导航页), 前进能重做刚返回掉的那一页。
    ///
    /// 内层优先: 动态详情 / 分区面板 / 内嵌页(UP 主主页等)仍先由返回逐层收起 ——
    /// 前进**不进入**内层, 只在内层都收起后沿页面历史前进。
    ///
    /// 为什么用 PreviewMouseDown: 底部的按钮 / 滑块会吃掉普通 MouseDown, 隧道事件从根往下走,
    /// 挂 Preview 就一定先经过我们这里。
    /// </summary>
    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 侧键映射自 2026-12-15 起可在设置里关闭或改成别的鼠标键(见 Helpers.SideKeyNavigationPolicy)。
        // ★ 每次鼠标按下都现读配置: 用户改完设置立刻生效, 不需要重启/事件广播。
        var binding = SideKeyNavigationPolicy.Resolve(
            Svc.Settings.SideKeyNavigationEnabled,
            Svc.Settings.SideKeyBackButton,
            Svc.Settings.SideKeyForwardButton);
        if (!binding.Enabled) return;

        var button = ToSideKeyButton(e.ChangedButton);
        if (binding.IsBack(button))
        {
            if (TrySideBack()) e.Handled = true;
            return;
        }
        if (binding.IsForward(button))
        {
            if (TrySideForward()) e.Handled = true;
        }
    }

    /// <summary>WPF 鼠标键 → 侧键策略枚举(与 WPF 的换算只在这里做, 策略本身可单测)。</summary>
    private static SideKeyButton ToSideKeyButton(MouseButton button) => button switch
    {
        MouseButton.XButton1 => SideKeyButton.XButton1,
        MouseButton.XButton2 => SideKeyButton.XButton2,
        MouseButton.Middle => SideKeyButton.Middle,
        _ => SideKeyButton.None,
    };

    /// <summary>侧键「返回」: 先逐层收内层(动态详情 / 分区面板 / 内嵌页), 再退页面历史。</summary>
    private bool TrySideBack()
    {
        if (TryGoBackInnerLayers()) return true;
        var current = _vm.Current;
        return PageBackPolicy.IsChildPage(current)
            ? _vm.GoBackFromChild(current)
            : _vm.TryGoBack();
    }

    /// <summary>侧键「前进」: 内层可见时不吃(前进不进入内层), 否则沿页面历史前进。</summary>
    private bool TrySideForward()
    {
        if (_dynamicDetailOpen ||
            PartitionPanel.Visibility == Visibility.Visible ||
            EmbeddedHost.Visibility == Visibility.Visible)
            return false;
        return _vm.TryGoForward();
    }

    /// <summary>
    /// 收内层(由内到外): ①动态详情(评论输入面板先收面板) ②分区面板 ③内嵌页。
    /// 返回 true = 确实收掉了一层。Esc 与侧键返回共用。
    /// </summary>
    private bool TryGoBackInnerLayers()
    {
        if (_dynamicDetailOpen)
        {
            // 与 Esc 原本的处理一致: 评论输入面板开着时先收面板, 再按一次才关详情。
            if (DynamicDetailHost.IsComposerOpen) DynamicDetailHost.CloseComposer();
            else CloseDynamicDetail();
            return true;
        }

        // 分区面板压在内嵌页上面, 优先级更高(点开 logo 后它盖住整个内容区)。
        if (PartitionPanel.Visibility == Visibility.Visible)
        {
            HidePartition();
            return true;
        }

        if (EmbeddedHost.Visibility == Visibility.Visible)
        {
            GoBackEmbedded();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Esc = 返回上一级(2026-11-28, 语义保持不变): 内层 → 子页面来源页; 导航页不动作。
    ///
    /// ★ 与鼠标侧键**不再完全相同**(2026-11-29): 侧键还额外沿页面历史前进/后退,
    ///   Esc 仍只做"返回上一级" —— 用户没要求把 Esc 也变成浏览器后退, 保持原手感。
    /// </summary>
    /// <returns>true = 确实退了一层, 调用方据此决定吞不吞这次输入。</returns>
    private bool TryGoBackOneLevel()
    {
        if (TryGoBackInnerLayers()) return true;

        // ④ 子页面: 回到进入本页时的来源页(见 MainViewModel._origins 的说明)。
        var current = _vm.Current;
        if (!PageBackPolicy.IsChildPage(current)) return false;
        return _vm.GoBackFromChild(current);
    }

    /// <summary>
    /// Esc = 返回上一级(2026-11-28 用户要求, 走 <see cref="TryGoBackOneLevel"/>;
    /// 与鼠标侧键不同, Esc 不做浏览器式页面后退)。
    ///
    /// ★★ 必须挂**冒泡**的 KeyDown, 不能挂 PreviewKeyDown:
    ///   页面里的搜索框(TabSearchBox / SearchBox)自己就在 KeyDown 里处理 Esc(先清关键词、
    ///   空了才收圆)。隧道事件从窗口根往下走, 比搜索框先到 —— 用 Preview 会把那一层抢掉,
    ///   表现就是"在搜索框里按 Esc 直接被弹回上一页"。
    ///   挂冒泡后, 搜索框处理完把事件标记成已处理, 这里根本收不到; 正是想要的顺序。
    /// ★ 动态详情那层由 OnDynamicDetailKeyDown(Preview)接管(它更靠内), 这里再兜一次
    ///   防重复处理; 焦点在可编辑输入框里时 Esc 属于输入框自己(例如私信草稿), 一律放行。
    /// </summary>
    private void OnBackKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled) return;
        if (_dynamicDetailOpen) return;
        if (Keyboard.FocusedElement is TextBox { IsReadOnly: false }) return;
        if (TryGoBackOneLevel()) e.Handled = true;
    }
}

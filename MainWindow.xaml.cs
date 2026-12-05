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
    private readonly MainViewModel _vm = App.MainVm;

    /// <summary>
    /// 已建好的页面实例(切换时保留状态)。
    ///
    /// ★ **用到才建**(2026-10-01): 以前构造窗口时把 11 个页面全 `new` 一遍, 实测这一笔要
    ///   **三百多毫秒**(首页单独就占 276ms —— 它 XAML 最重), 全部压在启动那一下、而用户
    ///   首屏只会看到首页。改成 `PageOf(key)` 惰性建: 启动只付首页那一笔, 其余摊到"用户真的
    ///   点进那个页面"的时刻。
    ///
    /// 安全前提(都成立才敢这么改):
    ///   · 每个页面都在自己的 `Loaded` 里拉数据, 构造时**不**发请求 ⇒ 晚建不会漏加载;
    ///   · 每个页面本来就是"实例长期缓存、状态保留" ⇒ 晚建不改变语义, 只是把"什么时候建"推后;
    ///   · `_pages` 只在本类里读写(见 PageOf), 没有别处遍历它。
    /// </summary>
    private readonly Dictionary<PageKey, FrameworkElement> _pages = new();

    /// <summary>
    /// 内嵌页的返回栈(2026-11-21)。
    ///
    /// ★ 原来内嵌层只有**一层**: UP 主页 → 合集详情 是直接替换 Content,
    ///   点返回就一路退到导航页 —— 用户的心智却是"回到刚才的 UP 主页"。
    ///   ⇒ 打开新内嵌页时把当前页压栈, 返回时先弹栈;
    ///   栈空了才真正收起内嵌层(露出导航页)。
    /// </summary>
    private readonly List<(FrameworkElement Page, string Title)> _embeddedHistory = new();

    /// <summary>返回栈上限: 防止"主页→详情→主页→…"无限点下去把页面对象全留在内存里。</summary>
    private const int MaxEmbeddedHistory = 10;

    private DispatcherTimer? _toastTimer;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        // 窗口几何记忆(2026-11-20, issue #98): 必须在 Show 之前套用 ——
        // 位置配合 WindowStartupLocation=Manual 才不会被 CenterScreen 覆盖。
        ApplyRememberedMainWindowPlacement();
        // 拖动/缩放停下来后再落盘(600ms 尾部防抖), 不在每个 LocationChanged 上写文件。
        SizeChanged += (_, _) => QueueMainWindowPlacementSave();
        LocationChanged += (_, _) => QueueMainWindowPlacementSave();

        // DataContext 在构造时就赋好了, 导航栏的 RadioButton 绑的就是 Current,
        // 所以高亮会停在启动项上(启动固定进首页)。

        _vm.PageChanged += OnPageChanged;
        Svc.Toast.Shown += ShowToast;
        // 鼠标侧键(拇指键) = 页面「返回 / 前进」。挂在窗口的隧道路由上, 不会被页面里的控件吃掉。
        PreviewMouseDown += OnPreviewMouseDown;

        // 分区面板: 3 列数据, 每列 10 个分区(来源与生成说明见 PartitionCatalog)
        PartitionCol0.ItemsSource = PartitionCatalog.Columns[0];
        PartitionCol1.ItemsSource = PartitionCatalog.Columns[1];
        PartitionCol2.ItemsSource = PartitionCatalog.Columns[2];

        Loaded += OnLoaded;

        // ★★ 失焦后的空闲回收(2026-11-09 内存优化): 用户切到别的窗口/最小化后,
        //   等 5 秒确认不是"快速 Alt-Tab 回来", 再做一次阻塞式 GC + 交还工作集。
        //   为什么需要: 任务管理器里的"内存"是工作集, .NET 回收对象后不会主动把空闲页
        //   还给系统 —— 不显式 EmptyWorkingSet, 数字会一直停在峰值附近, 这就是用户看到的
        //   "不看视频也 200~300MB、滑几下 400MB 不回落"。
        //   为什么是失焦而不是前台空闲: 前台时阻塞 GC 会让界面卡一下, 不值当; 后台时
        //   用户看不见, 代价为零。
        Deactivated += OnDeactivatedTrim;
        Activated += OnActivatedCancelTrim;

        // ★★ 前台长时间无输入也回收一次(2026-11-09): 用户开着窗口但不操作(看标题/离开座位),
        //   工作集同样会停在 200~300MB。这里按"最后一次鼠标/滚轮/键盘输入"计时, 45 秒没动
        //   就做一次与失焦相同的空闲回收。
        //   · 有输入就重置 ⇒ 正常浏览时永远不会触发;
        //   · 播放器开着时 RequestIdleRelease 内部会避让(见 Svc.Player.IsPlaying);
        //   · 回收只是把空闲页交还系统, 不丢数据 —— 下次操作最多多一次软缺页。
        PreviewMouseDown += OnUserActivity;
        PreviewMouseWheel += OnUserActivity;
        PreviewKeyDown += OnUserActivity;
        // F5 = 刷新当前页面(2026-11-12 用户要求"所有的刷新绑定到 F5")
        PreviewKeyDown += OnRefreshKey;
        // Esc 关闭动态详情 / 评论输入面板(更靠内, 走隧道先处理)
        PreviewKeyDown += OnDynamicDetailKeyDown;
        // Esc = 返回上一级(2026-11-28)。必须用冒泡: 搜索框自己要处理 Esc, 见 OnBackKeyDown。
        KeyDown += OnBackKeyDown;
        Loaded += (_, _) => StartForegroundIdleTimer();
        Closed += (_, _) => _foregroundIdleTimer?.Stop();
    }

    // ------------------------------------------------------------ 前台空闲回收

    /// <summary>最后一次用户输入的时刻(<see cref="Environment.TickCount64"/>)。</summary>
    private long _lastInputTick = Environment.TickCount64;

    /// <summary>前台无输入多久之后回收。见构造函数里的说明。</summary>
    private const int ForegroundIdleMs = 45_000;

    private DispatcherTimer? _foregroundIdleTimer;




    // ------------------------------------------------------------ 账户区

    /// <summary>
    /// 左下角的头像账户区已撤(2026-09-26 用户要求): 登录入口收进「我的」页。
    /// 未登录时的登录窗口改由 MinePage 的"去登录"按钮调 OpenLoginWindow()。
    /// </summary>


    // ------------------------------------------------------------ 动态详情(应用级遮罩)

    private bool _dynamicDetailOpen;
    private int _dynamicDetailAnimGen;
    private Point _dynamicDetailOrigin = new(0.5, 0.5);


    // ------------------------------------------------------------ Toast


    // ------------------------------------------------------------ 窗口几何记忆(2026-11-20, issue #98)
    //
    // 播放器从 2026-11-03 起就有"记住窗口大小和位置", 主界面一直没有 —— 每次启动都要重新拖。
    // 这里复用播放器那套纯逻辑(Helpers/PlayerWindowPlacement): 夹取、可见性兜底、
    // DPI 二次定位都与播放器保持同一套规则, 不另写一份容易漂移的几何代码。
    //
    // ★ 只在**常规态**采几何: 最大化/最小化时 ActualWidth/Height 是屏幕尺寸,
    //   记下来下次启动就会"一打开就铺满"(用户没这么要求过)。
    // ★ 采几何走 600ms 尾部防抖: 拖动时 LocationChanged 每帧都来, 直接写盘会同步 I/O 卡住拖动。

    /// <summary>主界面窗口几何的落盘延迟(ms)。</summary>
    private const int MainPlacementSaveDelayMs = 600;

    /// <summary>记忆位置不可用时, 至少留多少可见面积(与播放器同一套救援标准)。</summary>
    private const double MainPlacementVisibleMinWidth = 160;
    private const double MainPlacementVisibleMinHeight = 120;

    private DispatcherTimer? _mainPlacementTimer;

    /// <summary>构造期套用的记忆位置(供 Loaded 时二次套用, 见 ReapplyRememberedMainPlacement)。</summary>
    private PlayerWindowPlacement.PlacementRect? _rememberedMainPlacement;

    /// <summary>首次布局 + 二次定位结束前不采几何 —— 那时读到的是默认居中/半成品布局。</summary>
    private bool _mainPlacementArmed;

}

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Services;
using BiliDesk.ViewModels;
using BiliDesk.Views;

namespace BiliDesk;

public partial class App : Application
{
    /// <summary>
    /// 程序版本号 —— **单一来源**, 改版本只动这一处。
    /// 同步点(漏一个就会出现"关于页写 1.2.3、安装包文件名还是 1.2.2"这种不一致):
    ///   BiliDesk.csproj 的 &lt;Version&gt;、installer.iss 的 MyAppVersion、发布.ps1 的默认 $Version,
    ///   以及 release tag(去掉 v 前缀)必须完全一致; CI 会校验。
    /// </summary>
    public const string AppVersion = "1.9.8";

    /// <summary>
    /// 本进程是否已降级为 WPF 软件渲染。页面切换等软件渲染下代价高的动画会走无动画路径
    /// (见 MainWindow.ShowPage), 避免大卡片墙在 CPU 合成时还要付淡入淡出。
    /// </summary>
    public static bool IsSoftwareRendering { get; private set; }

    /// <summary>
    /// 静态构造: 在任何实例/资源加载之前就初始化数据目录与后台线程异常兜底。
    /// App.xaml 的 InitializeComponent / 静态字段初始化都发生在 OnStartup 之前,
    /// 那段一旦抛异常, 处理器没注册、AppPaths 没初始化, errors.txt 会写成相对路径而丢失。
    /// </summary>
    static App()
    {
        try { AppPaths.Init(); } catch { /* 目录不可写时后续写日志会各自吞错 */ }
        // ★ 虚拟显示/远程桌面适配器上 WPF 的 D3D 合成会偶发丢帧/整窗闪烁, 也可能
        //   放大 .NET 10 的 CoreCLR ExecutionEngineException(0x80131506)。连接桌面时
        //   降级软件渲染只是缓解, 不能单独保证消除 0x80131506; 该运行时崩溃的显式规避
        //   是 csproj 里的 CetCompat=false。mpv 视频走独立原生窗口, 仍保留硬件解码。
        //   进程内 VEH 保持默认关闭。
        //   2026-12-01 曾只按主显示器判断, 结果“物理主屏 + 虚拟副屏”的机器重新出现闪退;
        //   随后回退为保守策略, 并在软件渲染下跳过切页淡入淡出补偿速度。
        //   可用环境变量 BILIDESK_FORCE_SOFTWARE_RENDER=1 强制软件渲染作兜底。
        var useSoftwareRendering = false;
        try
        {
            var forced = string.Equals(
                Environment.GetEnvironmentVariable("BILIDESK_FORCE_SOFTWARE_RENDER"),
                "1", StringComparison.Ordinal);
            useSoftwareRendering = forced || DisplayAdapterInfo.ShouldUseSoftwareRendering();
            if (useSoftwareRendering)
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }
        catch { /* 探测/设置失败不影响启动 */ }
        IsSoftwareRendering = useSoftwareRendering;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) ReportError(ex);
        };
        try
        {
            lock (LogGate)
            {
                // ★ 2026-12: 启动写日志也走轮转 —— 老版本可能已经留下十几 MB 的 errors.txt，
                //   新版本第一次启动就应该把它裁到 1MB 以内，而不是等下一次异常。
                AppendWithRotation(
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [诊断] 进程启动, 版本 {AppVersion}\n");
                AppendWithRotation(
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [诊断] WPF 渲染模式: " +
                    $"{(useSoftwareRendering ? "软件" : "默认/硬件")}, 主适配器: " +
                    $"{DisplayAdapterInfo.GetPrimaryAdapterName() ?? "未知"}\n");
                AppendWithRotation(
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [诊断] 显示适配器: " +
                    $"{DisplayAdapterInfo.GetAdapterSummary()}\n");
            }
        }
        catch { /* 心跳写失败不阻塞启动 */ }
    }

    public static MainViewModel MainVm => _mainVm.Value;
    private static readonly Lazy<MainViewModel> _mainVm = new(() => new MainViewModel());

    /// <summary>
    /// "程序真的要退出了"。
    ///
    /// 为什么需要它: 关闭键默认是"最小化到托盘"(见 MainWindow.OnClosing), 那条路径会
    /// Cancel 掉关闭事件 —— 而托盘菜单的「退出」和系统关机走的是同一个应用退出流程,
    /// 必须能绕过它。所有"确实要退出"的入口先把这个置 true 再 Shutdown。
    /// </summary>
    public static bool IsExiting { get; set; }

    /// <summary>
    /// 当前进程是否由 BiliDesk 自己启动(而不是探针/测试工程在进程内引用)。
    ///
    /// 探针会在自己的 EXE 里 `new App()` 复用 App.xaml 资源; 此时入口程序集是探针,
    /// WPF 会把 pack URI(包括相对路径的主题字典)按入口程序集解析, 找不到 BiliDesk 里的资源。
    /// 这类宿主也不该跑完整启动流程 —— 否则会抢单实例、建主窗口/托盘、起后台轮询。
    /// </summary>
    private static bool IsRealAppHost
    {
        get
        {
            var entry = Assembly.GetEntryAssembly();
            // entry 为 null 的宿主(极少数非托管宿主)按正常启动处理, 不要误判成探针
            return entry is null || ReferenceEquals(entry, typeof(App).Assembly);
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ReportNote("OnStartup begin");

        // ★★★ 全局异常兜底必须放在**最前面**。
        //   2026-11-07 修: 原来它注册在 Svc.Settings.Load()/Session.Load()/播放内核预热之后 ——
        //   初始化阶段的任何异常(配置文件被手改坏、原生库加载失败、数据目录不可写)会直接闪退,
        //   且 errors.txt 里一个字都不会有, 用户与作者都拿不到线索。
        //   处理器自身只引用 AppPaths/App.ReportError, 不依赖任何服务, 前移无副作用。
        DispatcherUnhandledException += (_, args) =>
        {
            ReportError(args.Exception);
            // 致命异常(OOM/栈溢出/非法结构)继续"处理"只会让进程停在更坏的状态:
            // 记完日志就放行, 让进程按它自己的方式结束。
            var fatal = args.Exception is OutOfMemoryException
                or StackOverflowException
                or AccessViolationException;
            if (fatal) return;
            // 弹框节流: 初始化竞态或坏接口可能让这个处理器几秒内被触发十几次,
            // 连环弹框会把用户锁死在"点掉-又弹"里, 看不到任何可操作的东西。
            // ★ 2026-11-17: 探针/测试宿主只写日志, 不弹模态框 —— 否则 agent 每跑一次
            //   任务都会被这个框卡住(探针的异常栈已经完整落在 errors.txt 里)。
            if (IsRealAppHost && CanShowErrorDialog())
                MessageBox.Show(
                    "程序遇到一个错误, 已记录到\n" + AppPaths.LogFile + "\n\n" + args.Exception.Message,
                    "BiliDesk 出错了", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };

        // 悬停提示默认要等 1000ms(系统 MouseHoverTime), 用户要求"出现得快一点"(2026-11-27)。
        // 放在建窗口之前: 全局默认值一改, 之后创建的每一个 ToolTip 都按新延时走。
        ToolTipTiming.Apply();

        // ★★★ 探针/测试宿主: 只提供 App.xaml 资源, 不跑真实启动流程。
        //   2026-11-17 修"agent 一执行任务就弹『找不到资源 assets/app.png』":
        //   探针在自己的 EXE 里 new App(), 入口程序集不是 BiliDesk —— 上面的兜底只记日志,
        //   这里直接返回, 避免创建 MainWindow/托盘、抢单实例、起后台轮询。
        //   需要的服务由探针自己初始化(见 .probes/*/Program.cs)。
        if (!IsRealAppHost)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            return;
        }

        // ★★★ 单实例闸门必须放在**最前面**, 在初始化任何服务之前。
        //   为什么: 第二个实例一旦跑起来, 它会 Load 同一份 session.json/settings.json,
        //   再 Save 回去就会覆盖第一个进程刚写的状态(登录态/设置互相打架), 还会多占一份
        //   LibVLC 原生库。所以"不是第一个"时要把整个启动流程掐掉。
        //   把已在跑的实例叫到前台这件事由 SingleInstance 自己通过管道转达(见该文件)。
        // Debug 下允许并行开第二个实例(验证用); 发布版始终单实例。
        var devMultiInstance = false;
#if DEBUG
        devMultiInstance = Environment.GetEnvironmentVariable("BILIDESK_DEV_MULTI") == "1";
#endif
        if (!SingleInstance.Acquire() && !devMultiInstance)
        {
            // 不建任何窗口, 直接退出。用 Shutdown() 而不是 Environment.Exit():
            // 这时还没有窗口/托盘资源, 但走 WPF 的正规退出路径更稳。
            Shutdown();
            return;
        }

        // 系统关机/注销: 必须真的退出, 不能因为"关闭到托盘"把注销流程卡住
        SessionEnding += (_, _) => IsExiting = true;

        // 初始化数据目录与各项服务
        AppPaths.Init();
        Svc.Settings.Load();
        ReportNote("settings loaded");
        // 快捷键覆盖项存在 settings.json 里, 读盘后要立刻建好生效映射 ——
        // 漏了这一步的表现是"设置里明明改过键, 重启后又全变回默认"。
        Svc.Shortcuts.Reload();
        // 列表屏蔽条件存在 settings.json 里, 必须在 Load 之后同步一次。
        // (FilterService 构造时也读, 这行是兜住"更早被 XAML 的 x:Static 提前实例化"的顺序意外)
        FilterService.Instance.Reload();
        // ★ 崩溃转储: 按设置登记/移除 LocalDumps 与转储目录。
        //   createdump 只在**进程启动前**认环境变量(见 CrashDumpService), 所以如果设置开着、
        //   而本进程不是带 DOTNET_Dbg* 启动的, 这里带环境变量重启自己一次 ——
        //   否则 WPF Invariant.FailFast / 原生崩溃一个转储都不会留下。
        //   放在单实例闸门之后、建窗口之前: 只有第一个实例重启, 用户看不到窗口闪动。
        Svc.Settings.ApplyCrashDumpSetting();
        if (Svc.Settings.CrashDumpEnabled
            && CrashDumpService.TryRelaunchForCrashDump(CrashDumpService.DefaultDumpDirectory))
        {
            SingleInstance.ReleaseForRelaunch();
            Shutdown(0);
            return;
        }
        Svc.Theme.Initialize();
        Svc.Session.Load();
        // 本机观看历史(history.json)已整体移除: 历史统一看 B 站账号的云端记录。
        // 旧文件不读取也不删除 —— 万一用户日后需要, 数据还在原处。
        Svc.SearchHistory.Load();
        Svc.CommentRecords.Load();
        Svc.Incognito.RestoreFromSettings();

        // 本机收藏夹(favorites.json)已整体移除: 收藏统一走 B 站账号的云端收藏夹。
        // 旧文件不再读取, 也不主动删除 —— 万一用户日后需要, 数据还在原处。

        // 播放内核不在启动时预热(2026-11-09): 避免"只看列表"的用户白付常驻内存,
        // 首次打开播放器时再初始化。历史上曾用悬停卡片预热过渡, 该预热点已随内核迁移移除。

        // 全局中键自动滚动(浏览器同款): 注册 ScrollViewer 类处理器, 一次装好全应用生效
        MiddleClickAutoscroll.Install();

        // 全局滚轮: "按设置的距离 + 弹簧物理滑过去" —— 引擎原生是逐格瞬移,
        // 观感一顿一顿的(2026-11-07 用户要求改成有滑动的曲线)。
        WheelScroll.Install();

        // ★★★ UI 线程冻结看门狗(2026-11-28 新增)。
        //   用户报"窗口冻住 → 进程消失", 而冻结中的 UI 线程跑不了任何异常处理器,
        //   .NET 的兜底也在那个线程上 ⇒ errors.txt 里一个字都没有。
        //   这个看门狗从**后台线程**去问 UI 线程"在吗", 累计等不到回复就认定冻结,
        //   并当场把"当时卡在哪"(靠 DiagnosticsState 的操作标记)写进日志。
        //   ★ 必须放在 Dispatcher 已就绪之后(构造时要用 Dispatcher), 也必须在
        //   单实例闸门之后 —— 第二个实例不该再起一个看门狗。
        Svc.FreezeWatchdog = new UiFreezeWatchdog(Dispatcher);
        Svc.FreezeWatchdog.Start();

        // ★ UI 延迟常驻监控(2026-12-05): 与看门狗互补 —— 看门狗抓"灾难级冻结"(>5s,
        //   带现场快照), 这个抓"日常手感"(几十毫秒的持续卡顿, 每分钟出 p50/p95/max)。
        //   没有它, 用户报"卡"时手里没有任何基线, 也验证不了某次优化到底有没有用。
        Svc.UiLatency = new UiLatencyMonitor(Dispatcher);
        Svc.UiLatency.Start();

        DiagnosticsState.Note("程序启动, 版本 " + AppVersion);

        // 顺带清理短视频的本地合流缓存(vcache)。
        // 平时每次合流完都会清一次, 这里再补一道: 用户如果从此不再看短视频,
        // 那批文件就再也没机会被清理了。放线程池里跑, 不占启动时间。
        _ = System.Threading.Tasks.Task.Run(ShortVideoCache.Prune);
        // 播放缓存(pcache, 会话级临时缓存)的残留清理: 正常关窗会删, 这里兜底上次崩溃/强杀留下的目录。
        _ = System.Threading.Tasks.Task.Run(PlaybackCacheService.Instance.PruneStale);

        // 下载队列(2026-12-13): 上次退出时还在"下载中"的任务降级为"暂停", 等用户显式继续。
        // ★ 必须在任何下载入口可用之前跑完(它是同步的且很快), 否则界面会先看到
        //   一个"正在下载"但其实早已中断的条目。丢线程池会让缓存页闪一下旧状态。
        DownloadQueueStore.Instance.ResetInterrupted();
        // 封面图磁盘缓存(imgcache)的自动清理。
        // ★ 必须放在启动时做一次: 用户关了程序之后, 上一次会话里攒下的冷门封面
        //   没有机会再被"按下载量触发"的清理碰到 —— 而实测重度使用两天就能堆到 759MB。
        //   放线程池、不 await: 几千个文件的枚举不能挡启动。
        // ★ 运行期间还有一道"攒够 200 次新下载 + 间隔 30 分钟"的清理, 见 CoverLoader.NotifyCacheWritten。
        _ = System.Threading.Tasks.Task.Run(CoverLoader.PruneDiskCache);

        // 首次启动: 先过免责声明这道门。
        // 放在建主窗口**之前** —— 不同意就直接 Shutdown, 用户不该看到主界面一闪而过。
        // 老版本升级上来的用户也会被问一次: 声明里有"账号风控/数据丢失风险自担"这类实质内容,
        // 让所有人在同一份文本上确认一次更稳妥。
        if (!Svc.Settings.DisclaimerAccepted)
        {
            // ★ 这一句是"点了同意却退出了程序"的修复。
            //
            // App.xaml 里 ShutdownMode = OnMainWindowClose, 而 WPF 会把**第一个创建的窗口**
            // 认成 Application.MainWindow —— 在这里就是免责声明窗口。于是用户点「同意并继续」、
            // 窗口一关, WPF 认为"主窗口关闭了", 直接在 OnStartup 里把整个进程 Shutdown 掉,
            // 后面那两行创建主窗口的代码根本来不及执行。对外表现就是: 同意完程序自己没了。
            //
            // 改法: 过声明这道门期间先切到"只有显式 Shutdown 才退出", 拿到真正的主窗口后再改回去。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var disclaimer = new Views.Windows.DisclaimerWindow();
            disclaimer.ShowDialog();
            if (!disclaimer.Agreed)
            {
                Shutdown();
                return;
            }
            Svc.Settings.AcceptDisclaimer();
        }

        using var operation = DiagnosticsState.BeginUiOperation("主窗口创建");
        var main = new MainWindow();
        ReportNote("MainWindow constructed");
        SvcWindow.Main = main;
        Svc.Navigate = new NavigationDispatcher(main);
        // 显式指定主窗口, 并把关窗即退出这条规则挂到它身上
        // (声明窗口已经占过一次 MainWindow 的位置, 这里不重新指认的话关掉主窗口不会退出程序)
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        using (DiagnosticsState.BeginUiOperation("主窗口首次显示")) main.Show();
        ReportNote("MainWindow shown");

#if DEBUG
        // 开发/验证用(mpv 迁移): BILIDESK_DEV_LOCAL=<本地视频路径> 时直接打开播放器。
        // 只在 Debug 构建里编译, 不影响发布版与正常交互。
        // 开发/验证用: BILIDESK_DEV_LIVE=<roomId> 直接打开直播间
        var devLive = Environment.GetEnvironmentVariable("BILIDESK_DEV_LIVE");
        if (long.TryParse(devLive, out var devRoom) && devRoom > 0)
        {
            Dispatcher.BeginInvoke(
                new Action(() => Svc.Player.PlayLive(devRoom)),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        // 开发/验证用: BILIDESK_DEV_BVID=<bvid> 直接打开在线视频(走完整 DASH 路径)
        var devBvid = Environment.GetEnvironmentVariable("BILIDESK_DEV_BVID");
        if (!string.IsNullOrEmpty(devBvid))
        {
            Dispatcher.BeginInvoke(
                new Action(() => Svc.Player.PlayVideo(devBvid)),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        var devLocal = Environment.GetEnvironmentVariable("BILIDESK_DEV_LOCAL");
        if (!string.IsNullOrEmpty(devLocal))
        {
            Dispatcher.BeginInvoke(
                new Action(() => Svc.Player.PlayLocalFile(devLocal)),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
#endif

        // 系统托盘: 双击回主界面, 右键可退出(失败只记日志, 不影响启动)
        TrayService.Instance.Initialize();

        // ★★★ 首次启动 / 版本更新的设置向导(2026-12-13)。
        //   ★ 必须在 main.Show() **之后**: App.xaml 是 ShutdownMode=OnMainWindowClose,
        //     WPF 会把"第一个创建的窗口"认成 Application.MainWindow —— 向导若先于主窗口弹出,
        //     用户一关它进程就直接退出(当年免责声明窗口踩过这个坑, 当时的绕行是改
        //     ShutdownMode=OnExplicitShutdown, 那段代码已随免责声明一起删除)。
        //   ★ 用 Show() 而不是 ShowDialog(): 向导是可跳过的引导, 不该把主界面锁死;
        //     模态会挡住托盘/更新检查等已有流程。非模态期间主窗口照常可用(改完的设置立刻反映过去)。
        //   ★ Owner = main 不能省: 少了它向导会跑到屏幕中央、主窗口最小化时它不跟着收,
        //     关闭主窗口后它还挂在屏幕上(托盘里点退出时, 这个窗口会阻止进程退出)。
        if (Svc.Settings.NeedsOnboarding)
        {
            new Views.Windows.OnboardingWindow()
            {
                Owner = main,
            }.Show();
        }

        // UP 主动态新消息: 应用级轮询, 不依赖动态页是否打开。
        // 启动后立刻拉一次, 之后每 60 秒一次; 导航栏红点与动态页左栏共用这份状态。
        DynamicNotifyService.Instance.Start();
        ReportNote("startup services started");

        // ★ 补齐写操作风控 Cookie(2026-11-12 修"换了扫码登录之后点赞报风控"):
        //   用户的 session.json 是上一版登录流程写的, 里面没有 b_nut/sid 这几项,
        //   而它们在 WebView2 的 Profile 里本来就躺着。启动后读一次即可, 用户无感 ——
        //   否则就得让用户"退出登录再登一次"才能用上点赞, 对这个修复来说太贵。
        //   后台做、不 await: WebView2 初始化要几百毫秒, 不能挡启动。
        // ★ 写操作风控预热(2026-10-12 用户报"冷门视频点赞报 -352 风控依然存在"):
        //   把设备指纹激活(buvid ExClimbWuzhi)提前到启动时做, 而不是等用户第一次点赞。
        //   否则用户点下点赞的那一刻要多等一次网络往返, 体感就是"点了没反应"。
        //   只读的静默请求, 失败无副作用。
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(1500);
            try { await Svc.Api.WarmUpWriteAsync(); } catch { /* 预热失败不阻塞启动 */ }
        });

        BackfillRiskCookiesAsync();

        // ★ 用户**又双击了一次 exe**: 已经在跑的这个实例收到管道通知, 把主窗口叫到前台。
        //   只挡"不双开"而不做这件事, 用户看到的是"双击图标毫无反应", 会以为程序坏了。
        //   ShowRequested 在后台线程触发, 这里派发回 UI 线程再碰窗口。
        SingleInstance.ShowRequested += () =>
            Dispatcher.BeginInvoke(new Action(() =>
            {
                // 复用托盘那套"显示主窗口"的逻辑(它已经处理了最小化还原 + Show + Activate)
                TrayService.Instance.ShowMainWindow();
                // 顺带把主窗口置顶闪一下: 只 Activate 有时会被其它前台窗口压住
                if (SvcWindow.Main is { } w)
                {
                    if (w.WindowState == WindowState.Minimized)
                        w.WindowState = WindowState.Normal;
                    w.Show();
                    w.Activate();
                    w.Topmost = true;
                    w.Topmost = false;   // 立刻取消: 只是借它把窗口顶到最前, 不做常驻置顶
                    w.Focus();
                }
            }));

        // 自动检查更新: 主界面起来后等 6 秒再查(避开启动高峰, 也别让"检查"和首屏加载抢网络)。
        // 查询本身是匿名请求; 失败会按原因弹出节流提示(24h 最多一次, 完全断网静默),
        // 细节见 UpdateChecker.AutoCheckAsync / NotifyFailureAsync。
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(6000);
            await UpdateChecker.AutoCheckAsync();
        });
    }

    /// <summary>
    /// 从 WebView2 的 Profile 补齐写操作风控 Cookie(见 <see cref="SessionManager.BackfillRiskCookies"/> 的说明)。
    ///
    /// ★ 用**临时**隐藏的 WebView2(2026-11-07 P4), 不碰用户正在看的那个 —— 初始化一个 WebView2
    ///   要几百毫秒, 不能在启动路径上同步等它, 更不能抢正在显示的控件。
    /// ★ 全程静默: 这只是"锦上添花"的补齐, 失败/取不到都只是维持原状(旧行为), 不该打扰用户。
    /// </summary>
    private static async void BackfillRiskCookiesAsync()
    {
        try
        {
            if (!Svc.Session.HasLogin) return;

            // ★★ 设备指纹(buvid3/buvid4)优先补齐, 且**不依赖 WebView2**(2026-10-12 16:33 实测):
            //   用户重新扫码登录后 session.json 里 buvid3/buvid4/b_nut 全是空的, 点赞照旧报风控。
            //   这三个值 SPI 接口就能领到, 没必要等 WebView2 起不来就整体放弃。
            //   (登录窗口里也补了一次, 但那里是 fire-and-forget 被 Close() 掐断过 —— 双保险。)
            if (string.IsNullOrEmpty(Svc.Session.Current.Buvid3) ||
                string.IsNullOrEmpty(Svc.Session.Current.Buvid4))
            {
                await Svc.Api.EnsureBuvidAsync();
            }

            if (Svc.Session.HasRiskCookies) return;

            // ★ 用**临时**隐藏 WebView2(2026-11-07 P4): 以前是主窗口里常驻一个 1×1 的控件,
            //   初始化过之后那组 Chromium 进程会一直挂到进程退出 —— 登录用户即便从不打开
            //   内嵌网页, 也要常年付这 80~150MB。现在只在补齐这一下用一次, 用完立刻 Dispose。
            //   (详见 WebView2Service.CreateHiddenAsync 的说明。)
            var ok = false;
            try
            {
                await Svc.WebView2.WithHiddenAsync(async wv =>
                {
                    var cookies = await WebView2Service.ReadBiliCookiesAsync(wv);
                    Svc.Session.BackfillRiskCookies(cookies);
                    ok = true;
                });
            }
            catch
            {
                // 临时控件建不起来(WebView2 运行时装不上/被策略禁用): 下面还有兜底
            }

            // ★ WebView2 拿不到也要把 b_nut 补上: 它是登录时刻时间戳, 不依赖浏览器
            //   (2026-10-12: 原来这条路上是 return, 于是"WebView2 起不来"就等于"永远不补 b_nut")
            if (!ok) Svc.Session.BackfillRiskCookies(new Dictionary<string, string>());
        }
        catch
        {
            // 静默: 补不齐就退回改动前的行为(带 6 个 Cookie), 不会更坏
        }
    }

    /// <summary>记录异常到日志文件</summary>
    public static void ReportError(Exception ex)
    {
        try
        {
            lock (LogGate)
            {
                // ★ 带调用栈: SessionManager 这类"守卫主动上报"的合成异常没有原始堆栈,
                //   不补栈的话日志里只有一句话, 定位不到是哪条调用路径触发的。
                // ★ ex 本身有堆栈时原样输出(ToString 已含), 只给"干净"的合成异常补。
                var hasStack = !string.IsNullOrEmpty(ex.StackTrace);
                var body = hasStack ? ex.ToString() : ex + Environment.NewLine + Environment.NewLine +
                    new System.Diagnostics.StackTrace(1);
                AppendWithRotation($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {body}\n\n");
            }
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>日志写入闸门: 多线程同时 AppendAllText 会抛 IOException("正由另一进程使用"), 串行化之。</summary>
    private static readonly object LogGate = new();

    /// <summary>
    /// 带超时的诊断写入(给 UI 冻结看门狗用)。拿不到 LogGate 就放弃, 绝不阻塞看门狗线程:
    /// 若 UI 线程恰好卡在写日志上、正持有 LogGate, 普通 ReportNote 会一起卡死, 连冻结报告都写不出来。
    /// </summary>
    public static bool TryReportNote(string note, int timeoutMs = 500)
    {
        if (!Monitor.TryEnter(LogGate, timeoutMs)) return false;
        try
        {
            AppendWithRotation(
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [诊断] {note}\n\n");
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Monitor.Exit(LogGate);
        }
    }

    /// <summary>
    /// 记一条**非异常**的诊断信息(2026-11-20, issue #98: 视频输出模块 / NVIDIA overlay 是否注入)。
    /// ★ 只在排查开关(如 BILIDESK_MPV_DEBUG=1)下调用, 普通运行不写;
    ///   与错误日志共用 errors.txt 与轮转策略(见 <see cref="AppendWithRotation"/>)。
    /// </summary>
    public static void ReportNote(string note)
    {
        try
        {
            lock (LogGate)
                AppendWithRotation(
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [诊断] {note}\n\n");
        }
        catch
        {
            // 诊断写入失败不影响任何功能
        }
    }

    /// <summary>
    /// errors.txt 的统一追加入口(调用方已持有 LogGate)。
    ///
    /// ★★★ 2026-12: 以前轮转只写在 <see cref="ReportError"/> 里, 而冻结看门狗走的是
    ///   <see cref="TryReportNote"/>/<see cref="ReportNote"/> —— 一次冻结可能带上整份
    ///   DiagnosticsState 快照, 长期运行后 errors.txt 会涨到十几 MB(实机 16MB)。
    ///   现在所有错误/诊断写入都走这里, 超过 1MB 就轮转到 errors.txt.old,
    ///   errors.txt 永远只保留最近两份、总量约 2MB。
    /// </summary>
    private static void AppendWithRotation(string text)
    {
        var path = AppPaths.LogFile;
        var f = new FileInfo(path);
        if (f.Exists && f.Length > LogRotateBytes)
        {
            try
            {
                var old = AppPaths.RotatedLogFile;
                if (f.Length > LogRotateBytes * 4)
                {
                    // 老版本可能已经堆出十几 MB 的 errors.txt: 只把最后 1MB 留成 .old,
                    // 不让轮转把整份巨型文件原样保留下来。
                    using var src = f.OpenRead();
                    src.Seek(-LogRotateBytes, SeekOrigin.End);
                    using var dst = File.Create(old);
                    src.CopyTo(dst);
                    src.Close();
                    File.Delete(path);
                }
                else
                {
                    f.MoveTo(old, overwrite: true);
                }
            }
            catch
            {
                try { File.Delete(path); } catch { /* 挪不掉也删不掉, 追加继续 */ }
            }
        }
        File.AppendAllText(path, text);
    }

    private const long LogRotateBytes = 1024 * 1024;

    /// <summary>错误弹框节流: 同一分钟内最多弹两次, 其余只记日志(见 DispatcherUnhandledException 里的说明)。</summary>
    private static DateTime _lastErrorDialogUtc;
    private static int _errorDialogCountThisMinute;

    private static bool CanShowErrorDialog()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastErrorDialogUtc).TotalMinutes >= 1)
        {
            _lastErrorDialogUtc = now;
            _errorDialogCountThisMinute = 0;
        }
        if (++_errorDialogCountThisMinute > 2) return false;
        return true;
    }

    /// <summary>进程退出: 停止界面看门狗等后台服务</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        IsExiting = true;
        ReportNote("正常退出");
        DynamicNotifyService.Instance.Stop();
        // ★ 2026-12-05: 这两份落盘已改成"后台合并写"(见 AsyncFileWriter), 退出前必须
        //   同步排空在途写 —— 否则"最后一次写完就退出"会丢掉那一笔。
        //   顺序放在 Stop 之后: Stop 不会再产生新的写入。
        DynamicNotifyService.FlushPendingSaves();
        // 播放进度: 退出前把内存里的最后一次位置落盘(播放器关窗时通常已经写过, 这里是兜底)。
        Svc.PlaybackProgress.Flush();
        // 下载元数据: Record 之后的写盘是后台任务, 刚下完就退出会丢最后一条(封面显示占位)。
        Svc.DownloadedVideos.Flush();
        BiliDesk.Services.PlayerLog.Flush();
        // 设置是"异步合并写"的(见 SettingsStore.Save), 退出前把还在队列里的最后一次写入落盘,
        // 否则刚改完设置就退出会丢(表现是"改了的选项下次启动又变回去了")
        Svc.Settings.Flush();
        // 托盘图标先摘: 不摘的话 Explorer 会缓存一个"幽灵图标"直到鼠标划过
        TrayService.Instance.Dispose();
        // 看门狗的探测线程是后台线程(不会拦退出), 但显式停掉更干净:
        // 退出时 Dispatcher 已经在停, 探测线程会一直等一个永远不会来的派发。
        Svc.FreezeWatchdog?.Stop();
        Svc.UiLatency?.Stop();
        // 播放缓存: 停掉回环监听、销毁残留会话。
        PlaybackCacheService.Instance.Shutdown();
        // 悬停预览有一个独立的无窗 mpv 实例: 退出前先拆渲染上下文与引擎, 别让原生资源漏在进程里。
        VideoPreviewService.Instance.Shutdown();
        base.OnExit(e);
    }
}

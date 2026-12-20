using System;
using System.Collections.Generic;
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

public partial class PlayerWindow : FluentWindow
{
    private void ToggleFullscreen()
    {
        if (_closing) return;

        // ★ 小窗与全屏互斥(2026-11-25, issue #127): 小窗里按 F/双击/控制栏全屏 ⇒ 先还原成常规窗口。
        //   ExitMiniWindow 会还原常规几何并把稳定期续上; 紧接着 CaptureNormalPlacement 因
        //   "稳定期内不采"直接返回, 落盘用的仍是进入小窗前存下的那份快照(两端口径一致)。
        if (!_isFullscreen && _isMiniWindow) ExitMiniWindow();

        // 进全屏前把常规几何落盘: 进全屏后 Width/Height 会变成全屏尺寸, 读不到可信值了。
        if (!_isFullscreen)
        {
            // ★★ 同时记下"退出全屏要回到哪一种窗口状态"(2026-12-15, 上游 a3712b7):
            //   必须在改任何状态之前采 —— 全屏本身就是"最大化 + 收顶栏",
            //   等进了全屏再问 WindowState 分不清"用户本来就最大化"和"全屏造成的最大化"。
            //   小窗在上面已经退掉, 所以这里读到的就是用户真正想要的常规窗口状态。
            _fullscreenReturnMaximized = WindowState == WindowState.Maximized;
            CaptureNormalPlacement();
            PersistNormalPlacement();
        }

        // ★★★ 必须在改状态**之前**进稳定期(2026-11-14 实测):
        //   退全屏时 WPF 会先发 SizeChanged/LocationChanged(此时 WindowState 已是 Normal、
        //   `_isFullscreen` 也已置 false), 之后才发 StateChanged。若等 OnStateChanged 里才置位,
        //   中间那次事件会把"位置已还原、尺寸还是全屏"的中间态采成常规几何。
        BeginPlacementTransition();

        _isFullscreen = !_isFullscreen;
        ApplyFullscreen(_isFullscreen);
        WritePlacementLog("toggle-fullscreen", $"isFullscreen={_isFullscreen} state={WindowState}");
    }

    /// <summary>全屏的开关(布局细节与顺序见 ApplyFullscreenLayout)</summary>
    private void ApplyFullscreen(bool on)
    {
        if (_closing) return;
        ApplyFullscreenLayout(on);
    }

    /// <summary>
    /// 改布局与窗口状态。**全屏唯一改动布局的地方**。
    ///
    /// 顺序仍然有讲究: 进全屏时**先把窗口底色改成黑**, 再收顶栏/信息栏、最后最大化 ——
    /// 底色先就位, 后面几步暴露出来的任何区域才是黑的。退出时反过来: 先把底色还给主题,
    /// 再改几何, 这样窗口缩回去的过程中露出来的边角是对的主题色而不是一块全屏黑。
    /// </summary>
    private void ApplyFullscreenLayout(bool on)
    {
        // ★ 2026-11-16: 进出全屏也是一次尺寸剧变(而且会重建 vout)。材质开启时先把它
        //   临时收掉, 窗口回到普通不透明路径; 状态/布局全部改完后由定时器恢复。
        //   (见 PlayerWindow.VideoArea.cs 的"resize 期间临时停用材质")
        SuspendBackdropForResize();

        if (on)
        {
            // ★ 全屏期间**禁止**"失焦换窗口底色"那套处理接管(2026-10-06):
            //   全屏要求所有缝隙纯黑(紧接着那两处赋 Black), 而全屏途中一旦点到别的窗口,
            //   失焦逻辑会把 Background 改成主题实色 ⇒ 视频周围露出浅色缝。
            //   ★ 必须放在**赋 Black 之前**: 放在后面的话, 这中间的失焦回调仍有可能插进来。
            //   退出全屏时在下面把它放开。
            SuppressAcrylicActivationSwap = true;

            // ★ 第一步必须是它: 底色先黑, 后面收缩/放大暴露出来的区域才不会是主题色。
            //   ★★ 要切的是**两层**—— 窗口 Background 只是最底下那层, 上面还压着根网格
            //   RootGrid 的 AppBackgroundBrush(浅色主题 = 白), 它不被一起切掉,
            //   全屏期间露出来的任何缝隙就是一块白(2026-10-01 用户报"浅色全屏全白")。
            Background = Brushes.Black;
            RootGrid.Background = Brushes.Black;
            // ★★★ 上面那两层**都盖不住视频区**:
            //   VideoView 是 HwndHost(airspace), 画在所有 WPF 元素之上, 而"视频区那层
            //   黑底 Grid"是它的**父容器** —— 父容器画不到子 HWND 上面。
            //   mpv 用 HwndHost/wid 直接渲染视频区, 不再往视频区父容器上压黑布。
            //   不再往 VideoAreaRoot 上压黑布。

            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            TopBar.Visibility = Visibility.Collapsed;
            TopRow.Height = new GridLength(0);
            // ★ 信息栏的收起**必须走这一个入口**(收起原因见 ApplyInfoPanelState 的说明):
            //   全屏与"铺满窗口"两个开关共用它, 谁都不许自己改 InfoPanel/RightColumn。
            ApplyInfoPanelState();

            // ★ 全屏必须**盖住任务栏**。
            // 无边框窗口的最大化尺寸由 WM_GETMINMAXINFO 决定, 而 FluentWindow 里那条钩子
            // 是给主窗口的"普通最大化"定的规矩: 只占工作区(任务栏照常露在外面)。
            // 播放器全屏要的是整块显示器, 所以这里把开关翻过来 —— 见 MaximizeCoversTaskbar。
            MaximizeCoversTaskbar = true;
            // ★★★ 尺寸铺满还不够: Windows 外壳只对"无标题栏样式 + 铺满显示器"的窗口做
            //   全屏判定(自动藏任务栏)。SourceInitialized 里为了系统动画补回的 WS_CAPTION
            //   必须在这里摘掉, 否则任务栏照样浮在全屏画面上(2026-10-03 用户报的 bug)。
            //   退全屏时由下面的对称分支补回来, 系统动画不受影响。
            DwmInterop.SuppressCaptionForFullscreen(this);
            // ★ 开关改完必须逼窗口**重新走一次最大化**: WM_GETMINMAXINFO 只在窗口开始
            //   最大化/移动/缩放时发一次, 已经处于 Maximized 的窗口再改开关不会有任何效果
            //   (表现就是"全屏进去了, 任务栏还在")。先退成 Normal 再最大化即可。
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;

            // ★★ 进全屏同样会按新尺寸重建 vout ⇒ 新的 `Static` 子窗口又没被刷成近黑,
            //   全屏时画面两侧/上下会露白边。与退全屏对称, 这里也刷一次。

        }
        else
        {
            // 先改外观再改几何: 窗口在缩回去的过程中露出来的边角就是正确的主题色,
            // 而不是刚才那块"全屏黑"。(FluentWindow 按深浅主题挑 WindowSolid*)
            MaximizeCoversTaskbar = false;
            // 放开"失焦换底色"的闸门: ApplyChrome 紧接着会按当前激活态重新给出正确的窗口底色
            // (全屏期间它被上面那行拦住了, 现在要还给这套机制)。
            SuppressAcrylicActivationSwap = false;
            ApplyChrome();
            // ★★ 不要在这里补 WS_CAPTION: 它由下面对"窗口状态还原之后"那次
            //   SyncCaptionForAcrylic 统一补(那时 WindowState 已回到 Normal, 才补得回来) ——
            //   在这里补会因为窗口还是 Maximized 而被跳过, 退全屏后就没动画了。
            //   (重复按钮的克制现在靠去掉 WS_SYSMENU, 不再靠摘 WS_CAPTION。)

            // ★★ 退出全屏后视频输出会按新尺寸重建, 那里面的 `Static` 子窗口是新的,
            //   之前设的近黑类背景刷跟着旧窗口一起没了 ⇒ 视频区边缘又露出白(用户报的
            //   "先全屏再退全屏, 播放器页面部分出现白色区域")。
            //   所以这里必须重刷一次。

            // 根网格底色还给主题(与 ApplyChrome 同理: 缩回过程露出的边角要主题色)
            RootGrid.SetResourceReference(BackgroundProperty, "AppBackgroundBrush");

            TopBar.Visibility = Visibility.Visible;
            TopRow.Height = new GridLength(44);
            // 退出全屏后按还原宽度预判自动收栏, 否则系统会先把窗口夹回 840,
            // 之后 SizeChanged 再看到 840 已经来不及继续缩小。
            if (!_isFillWindow && RestoreBounds.Width > 0)
                RefreshInfoPanelAutoCollapse(RestoreBounds.Width, widthShrinking: false);
            // 与进全屏同一个入口: 退出全屏后信息栏是否回来, 还要看"铺满窗口"是不是还开着
            // (两个开关可以叠加: 先铺满窗口再按 F 进全屏, 退出全屏时应该回到"仍铺满"状态)。
            ApplyInfoPanelState();
            // 退全屏要把窗口从最大化还原 —— 全屏就是靠"最大化 + 收顶栏"实现的。
            // ★ 这一句与 ApplyInfoPanelState 的顺序无关, 但**不能删**: 少了它退全屏后窗口
            //   会一直贴在整块显示器上(铺满窗口那个模式本身不改窗口状态)。
            // ★★★ 还原到**哪一档**取决于进全屏之前(2026-12-15, 上游 a3712b7): 进全屏前是
            //   常规最大化 ⇒ 这里必须最大化回去, 只有进全屏前本来就是常规窗口时才停在 Normal。
            //   旧代码无条件落回 Normal, 用户的最大化就被这次全屏吞掉了。
            // ★ 顺序仍是"先 Normal 再 Maximized": 上面刚把 MaximizeCoversTaskbar 翻回 false,
            //   而 WM_GETMINMAXINFO 只在窗口开始最大化/缩放时发一次 —— 对已经最大化的窗口
            //   直接重设 Maximized 不会重算(与进全屏那次同一个坑), 必须先退成 Normal。
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            if (_fullscreenReturnMaximized)
            {
                // ★ 先记状态再改窗口状态: 下面 Maximized 触发的 OnStateChanged 会顺手把
                //   "是否最大化"与几何一起落盘, 顺序反了会把 maximized=false 写进设置。
                _windowWasMaximized = true;
                WindowState = WindowState.Maximized;
                // ★ 最大化态下 SyncCaptionForAcrylic 不补 WS_CAPTION(它只在 Normal 补),
                //   而全屏期间这个样式位是摘掉的(见 SuppressCaptionForFullscreen):
                //   不在这里补回来, 这个"仍是最大化"的窗口会一直缺它 —— DWM 的还原/最小化
                //   过渡动画消失, 还会被外壳当成全屏窗口(任务栏贴边弹出失效, 见 issue #65)。
                DwmInterop.RestoreCaption(this);
            }
            // ★ 窗口状态**还原之后**要再同步一次 WS_CAPTION(2026-10-05): 上面那次 ApplyChrome 跑在
            //   "还是 Maximized"的时刻, 而"没开亚克力时补回 WS_CAPTION"只在 Normal 下做 ——
            //   不在还原后补这一下, 退全屏会永久丢掉系统最小化/最大化过渡动画。
            //   (开亚克力时这一句是空操作: 那条路要的是"保持摘掉"。)
            DwmInterop.SyncCaptionForAcrylic(this);

            // 信息栏直接到位, 不再淡入 —— 全屏切换整体没有任何过渡动画了。
            // 顺手把可能的残留动画摘掉并归位, 免得哪天有人给它加动画时被这里顶掉。
            if (InfoPanel != null)
            {
                InfoPanel.BeginAnimation(OpacityProperty, null);
                InfoPanel.Opacity = 1;
            }
        }

        // 控制栏那颗全屏按钮的箭头跟着状态翻: 全屏时朝里(退出), 常规时朝外(进入)。
        // ★ 放在 if/else 之后统一调用: 进/出两条分支、以及 Esc/侧键退全屏都汇到这里。
        UpdateFullscreenButton();

        // 几何/状态都改完了: 尺寸稳定后把材质挂回去(期间 SizeChanged 会不断续期)。
        ResumeBackdropAfterResize();
    }

    // ------------------------------------------------------------ 尺寸变化的白闪
    //
    // ★★ 2026-11-03: 原先这里有一整套"改窗口大小时把手势层压黑"的遮罩
    //   (ArmFullscreenCover / ArmResizeCover / ArmMaximizeCover + _resizeHold 闸)。
    //   它确实能挡住视频输出重协商时的白底, 但代价是拖动/最大化/全屏期间
    //   整个视频区变成一块黑布。
    //   ⇒ 现在改为在原生宿主窗口上根治: 给 Static 加 WS_CLIPCHILDREN + 子类化填近黑,
    //     由 mpv 的 HwndHost/wid 渲染路径直接处理。
    //   ★ 不要再把这里的黑布加回来 —— 它挡的只是表象, 而且会让"改大小"看起来像黑屏。
    //   ★ 2026-12: keep-open 后 EOF 停在最后一帧, 也不再额外压黑。

    /// <summary>当前是否处于全屏(顶栏已收起、右侧信息栏已收成 0 宽)</summary>
    private bool _isFullscreen;

    /// <summary>
    /// 进全屏之前窗口是不是"常规最大化" —— 退出全屏时据此还原窗口状态(2026-12-15)。
    ///
    /// ★★★ 为什么必须显式记一个字段(用户报"窗口最大化后, 点视频全屏观看、再退出全屏,
    ///   窗口会被还原/最小化"):
    ///   全屏的实现是"最大化 + 收起顶栏 + 盖任务栏", 所以退出那一刻 WindowState
    ///   一定是 Maximized, 只读它**分不清**"用户进全屏前就最大化"与"全屏把窗口设成了最大化"。
    ///   旧代码正是无条件 WindowState = Normal, 于是每看一次全屏都会把用户的最大化吞掉。
    /// ★ 只在进全屏时采一次(ToggleFullscreen), 退全屏(含 Esc / 鼠标侧键 / 详情栏展开
    ///   这几条直接调 ApplyFullscreen(bool) 的路径)统一读这份记录。
    /// ★ 窗口级状态、跨片保持(登记在 PersistentFields): 全屏里连播下一集, 退出时仍要回到最大化。
    /// </summary>
    private bool _fullscreenReturnMaximized;

    /// <summary>
    /// "铺满窗口"是否开着(2026-10-04 新增, 顶栏右上角那个按钮)。
    ///
    /// 与 <see cref="_isFullscreen"/> 是**两个独立的开关**, 要叠加使用:
    ///   · 它只做一件事 —— 把右侧信息栏整个收掉, 让视频铺满窗口宽度; **窗口尺寸/状态一概不动**;
    ///   · 真全屏是"收顶栏 + 最大化到整块显示器 + 盖任务栏", 它不碰。
    /// 两者都收信息栏, 所以"信息栏收没收"由 <see cref="ApplyInfoPanelState"/> 取**或**之后统一决定 ——
    /// 那正是两个开关能叠加的原因(先铺满窗口再按 F 进全屏、退出全屏仍保持铺满)。
    /// </summary>
    private bool _isFillWindow;

    // ------------------------------------------------------------ 窗口置顶(2026-12-05)

    /// <summary>
    /// 「窗口置顶」是否开着: 播放器浮在其它窗口之上, 与「小窗」的强制置顶是两回事。
    ///
    /// ★ 它是**窗口级显示模式**(同 <see cref="_isFillWindow"/>): 换片 / 自动连播下一集都保持,
    ///   登记在 <see cref="PersistentFields"/> 里。
    /// ★ **不落盘**(用户 2026-12-05 明确选择"仅本次窗口"): 关闭播放器后下次打开回到不置顶。
    /// ★ 与小窗的关系见 <see cref="ApplyTopmost"/>: 小窗期间窗口无论如何都置顶,
    ///   退出小窗后恢复这里的值 —— 绝不能写死 <c>Topmost = false</c>, 否则
    ///   "置顶 → 进小窗 → 退出"会莫名丢掉用户刚点上的置顶。
    /// </summary>
    private bool _alwaysOnTop;

    /// <summary>
    /// 窗口是否置顶的**唯一落点**。
    ///
    /// ★ 为什么不让各模式直接写 <c>Topmost</c>: 小窗与置顶是两个来源, 谁后写谁生效的话,
    ///   退出小窗就会把用户自己开的置顶一起抹掉(旧代码正是 <c>Topmost = false</c>)。
    ///   收敛到这一个表达式之后, 任何模式切换只要调它, 结果永远自洽。
    /// </summary>
    private void ApplyTopmost() => Topmost = _isMiniWindow || _alwaysOnTop;

    /// <summary>顶栏「窗口置顶」按钮: 再点一次取消。</summary>
    private void OnAlwaysOnTopClick(object sender, RoutedEventArgs e) => ToggleAlwaysOnTop();

    private void ToggleAlwaysOnTop()
    {
        if (_closing) return;
        // ★ 小窗期间窗口本来就置顶(ApplyTopmost), 这里**不动状态**:
        //   否则用户在小窗里按 T 会静默改掉 _alwaysOnTop, 退出小窗后才莫名其妙地
        //   "还置顶/不置顶"。而小窗里顶栏是收起的, 这颗按钮也点不到 —— 只有 T 键会走到这里。
        //   给一条提示, 免得用户以为按键坏了。
        if (_isMiniWindow)
        {
            Svc.Toast.Show("小窗播放中始终置顶");
            return;
        }
        _alwaysOnTop = !_alwaysOnTop;
        ApplyTopmost();
        UpdateAlwaysOnTopButton();
        // 提示走全局 Toast(与弹幕开关同一套): 顶栏图钉自己会变色, 但那颗按钮很小,
        // 一条短提示能让用户确认"确实生效了"。
        // ★ 全屏时信息栏是收起的(LocalToastBorder 在 InfoPanel 内), 那时看不到提示 ——
        //   可接受: 全屏本来就是整屏置顶, 再点一次 T 没有可观察的变化。
        Svc.Toast.Show(_alwaysOnTop ? "窗口已置顶" : "已取消窗口置顶");
    }

    /// <summary>
    /// 同步「窗口置顶」按钮的两态外观与提示。
    ///
    /// ★★★ 颜色必须写在**字形 TextBlock** 上 —— 写 <c>Button.Foreground</c> **完全无效**
    ///   (2026-12-05 探针实测: 改了前景色, 图标仍是黑的)。
    ///   根因: 全局隐式 <c>TextBlock</c> 样式带 <c>Foreground</c> setter(Styles.xaml:17),
    ///   而 WPF 的优先级是 局部值 &gt; 样式 setter &gt; 继承 —— 样式 setter 压过
    ///   <c>ContentPresenter</c> 那句 <c>TextElement.Foreground</c> 继承。
    ///   这就是"点了图钉没有任何反馈"的真正原因。
    ///
    /// ★ 两态**不换字形**: E842(实心图钉)在 Segoe 里是**没有针的实心块**, 换过去就看不出是图钉
    ///   (用户截图报"图钉选中存在问题")。所以形状恒为 E718, 区别只在:
    ///     未选 = 常规文字色 + 透明底;
    ///     已选 = 主题强调色字形 + 淡强调底(AccentSoftFillBrush)。
    ///
    /// ★ 开态一律用 <c>SetResourceReference</c>、关态 <c>ClearValue</c>:
    ///   关态必须清掉局部值回落到隐式样式的 <c>TextPrimaryBrush</c> / 样式的透明底,
    ///   写死颜色的话深浅主题一切换这颗图钉就不跟了; 用引用式绑定则用户换主题色也自动跟随。
    /// </summary>
    private void UpdateAlwaysOnTopButton()
    {
        if (BtnAlwaysOnTop == null) return;

        if (AlwaysOnTopGlyph != null)
        {
            if (_alwaysOnTop)
                AlwaysOnTopGlyph.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            else
                AlwaysOnTopGlyph.ClearValue(TextBlock.ForegroundProperty);
        }

        if (_alwaysOnTop)
            BtnAlwaysOnTop.SetResourceReference(BackgroundProperty, "AccentSoftFillBrush");
        else
            BtnAlwaysOnTop.ClearValue(BackgroundProperty);

        BtnAlwaysOnTop.ToolTip = _alwaysOnTop ? "取消窗口置顶 (T)" : "窗口置顶 (T)";
    }

    // ------------------------------------------------------------ 详情栏展开(2026-11-28)

    /// <summary>
    /// 「详情栏展开」是否开着: 右侧详情栏(标题/UP 主/操作栏/简介或评论)铺满整个窗口,
    /// 把视频画面整个盖住。
    ///
    /// ★ 与「铺满窗口」(_isFillWindow)是**相反方向**的同一个位置: 那个把详情栏收成 0 让视频
    ///   铺满, 这个把视频收成 0 让详情栏铺满。两者互斥(同时成立窗口里什么都没有), 所以
    ///   打开一个必须关掉另一个 —— 见 <see cref="ToggleInfoExpand"/>。
    /// ★ 与全屏/小窗也互斥: 那两种状态下详情栏本来就被整个 Collapsed 掉了
    ///   (见 ApplyInfoPanelState), 没有"展开"可言。
    /// ★ 登记在 <see cref="PersistentFields"/>: 它是**窗口级显示模式**(同 _isFillWindow),
    ///   连看几集时用户就是不想看画面只听/只看评论, 换片不该把它弹回去。
    /// </summary>
    private bool _isInfoExpand;

    /// <summary>
    /// 详情栏展开时视频列的宽度。
    ///
    /// ★ 为什么不用 0: 详情栏展开来自 VLC 版的经验(0 宽)，但 mpv 的 --wid 宿主 HWND 被缩到
    ///   0 宽时 mpv 会忽略 0 尺寸的 WM_SIZE、VO 尺寸与 HWND 失配，D3D11/Vulkan 在还原/重建时
    ///   做 ResizeBuffers 属于已知的 0-size swapchain 崩溃类。这里取 1px：交换链尺寸合法，
    ///   同时用 <see cref="VideoView"/>.Visibility=Collapsed 把 HwndHost 隐藏，视觉上不可见。
    /// </summary>
    private const double InfoExpandVideoColumnWidth = 1;

    /// <summary>
    /// 详情栏展开时窗口的最小尺寸(此时窗口里只剩详情栏, 840×600 的下限没有意义)。
    /// 宽度随软件缩放变宽(见 PlayerInfoPanelWidth.InfoExpandMinWindowWidth):
    /// 展开态信息栏铺满整窗, 写死 480 会在 125%/150% 缩放下把面板压回
    /// 384/320 逻辑宽, 回到 issue #161 的裁切。
    /// </summary>
    private static double InfoExpandMinWindowWidth => Helpers.PlayerInfoPanelWidth.InfoExpandMinWindowWidth(UiScale.Percent);
    private const double InfoExpandMinWindowHeight = 400;

    /// <summary>
    /// 上一次 <see cref="ApplyInfoPanelState"/> 实际套用的"详情栏展开"状态。
    /// 用来判断这次调用是不是真的改变了布局(见该方法末尾的刷新条件)。
    /// </summary>
    private bool _infoExpandApplied;
    private bool _applyingInfoPanel;

    /// <summary>
    /// 展开态下把手距离窗口左边缘的内缩量(DIP)。
    ///
    /// ★ 不再贴边 + WM_NCHITTEST 钩子(那会在原生命中测试回调里重入 WPF 布局, 属原生崩溃风险)。
    ///   内缩 6 DIP 让开窗口左缘的缩放带, 命中仍稳定, 代价只是左缘一条 6px 的视觉空隙。
    /// </summary>
    private const double InfoExpandGripEdgeInset = 6;

    private void OnInfoExpandClick(object sender, RoutedEventArgs e) => ToggleInfoExpand();

    /// <summary>
    /// 展开 / 还原详情栏。
    ///
    /// ★ 顺序: 先退掉互斥的模式, 再翻开关, 最后统一交给 <see cref="ApplyInfoPanelState"/> 落布局。
    ///   与「铺满窗口」那套完全同构, 好处是"哪个开关该收栏/该铺满"永远只有一处判断。
    /// ★ 展开前**必须**退掉全屏/小窗/铺满: 前两者会把 InfoPanel 整个 Collapsed 掉,
    ///   后者会把 RightColumn 设成 0 —— 带着它们进展开态, 用户点了看不到任何变化。
    /// </summary>
    private void ToggleInfoExpand()
    {
        if (_closing) return;
        if (!_isInfoExpand)
        {
            if (_isFullscreen)
            {
                BeginPlacementTransition();
                _isFullscreen = false;
                ApplyFullscreen(false);
            }
            if (_isMiniWindow) ExitMiniWindow();
            if (_isFillWindow)
            {
                _isFillWindow = false;
                UpdateFillWindowButton();
            }
        }

        // 与全屏/铺满同理: 展开态的几何也不该记进设置(见 IsNormalStateForPlacement),
        // 切之前先把常规几何存好。
        if (!_isInfoExpand)
        {
            _isInfoAutoCollapsed = false;
            CaptureNormalPlacement();
            PersistNormalPlacement();
        }
        BeginPlacementTransition();
        _isInfoExpand = !_isInfoExpand;
        ApplyInfoPanelState();
        UpdateInfoExpandButton();
    }

    /// <summary>
    /// 同步把手的方向、位置与提示。
    /// ★ 箭头指"点下去会往哪边动": 折叠态(详情栏 400)箭头朝左 = 面板将向左铺开;
    ///   展开态箭头朝右 = 面板将缩回右侧。用 ScaleX=-1 翻转同一个几何, 不换 Data ——
    ///   两个字形分别画的话粗细/位置很容易对不上。
    /// ★ 折叠/展开两种状态都内缩 6 DIP, 不再依赖 WM_NCHITTEST 钩子把左缘判回 HTCLIENT。
    /// </summary>
    private void UpdateInfoExpandButton()
    {
        if (BtnInfoExpand == null) return;
        if (InfoExpandGlyph?.RenderTransform is ScaleTransform st) st.ScaleX = _isInfoExpand ? -1 : 1;
        BtnInfoExpand.ToolTip = _isInfoExpand ? "还原详情栏（回到视频）" : "展开详情栏（铺满窗口）";
        // 贴边: 折叠态压信息栏的分隔线, 展开态压窗口左缘 —— 两者都是 -1。
        BtnInfoExpand.Margin = new Thickness(InfoExpandGripEdgeInset, 0, 0, 0);
        // 显隐跟着设置开关走(见 UpdateInfoExpandGripVisibility)。
        UpdateInfoExpandGripVisibility();
    }

    /// <summary>
    /// 设置页动了「详情栏展开把手」开关(见 SettingsStore.InfoExpandGripChanged)。
    ///
    /// ★ 只重算把手显隐, 不动布局: 开关不影响"展开态"本身 ——
    ///   关掉开关时如果用户正处在展开态, 窗口保持铺满(靠 Esc 收回),
    ///   否则会出现"面板铺满整窗、把手又消失、用户找不到回视频的入口"。
    /// </summary>
    private void OnInfoExpandGripSettingChanged()
    {
        if (_closing) return;
        UpdateInfoExpandGripVisibility();
    }

    /// <summary>
    /// 按设置项与当前布局同步把手的显隐。
    ///
    /// ★ 三条判据缺一不可:
    ///   ① 设置里开着(ShowInfoExpandGrip), **或者**当前正处在展开态;
    ///   ② 不是全屏/铺满/小窗(那三种状态详情栏整个 Collapsed, 把手自然不该出现)。
    /// ★ 展开态**必须保留**把手: 它是除了 Esc 之外唯一的还原入口。用户把设置关掉时
    ///   若正处于展开态, 我们仍然显示它, 直到用户还原 —— 否则就是"铺满整窗又找不到出口"。
    /// </summary>
    private void UpdateInfoExpandGripVisibility()
    {
        if (BtnInfoExpand == null) return;
        var hide = _isFullscreen || _isFillWindow || _isMiniWindow || _isInfoAutoCollapsed;
        var show = Svc.Settings.ShowInfoExpandGrip || _isInfoExpand;
        BtnInfoExpand.Visibility = hide || !show ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// 右上角「铺满窗口」按钮的点击入口。
    /// Esc 的处理见 <see cref="HandleBackRequest"/> —— 它按"由内到外"退: 全屏 → 铺满窗口 → 关窗。
    /// </summary>
    private void OnFillWindowClick(object sender, RoutedEventArgs e) => ToggleFillWindow();

    private void ToggleFillWindow()
    {
        if (_closing) return;
        // ★ 与「详情栏展开」互斥(2026-11-28): 两者是同一个位置的两个方向 ——
        //   一个把详情栏收成 0, 一个把视频收成 0。同时开着窗口里就只剩两条 0 宽的列。
        //   点「铺满窗口」的意图是"我要看画面", 所以直接关掉详情栏展开。
        if (!_isFillWindow && _isInfoExpand)
        {
            _isInfoExpand = false;
            UpdateInfoExpandButton();
        }
        // 与全屏同理: 铺满模式下的几何不记(见 IsNormalStateForPlacement), 切之前先把常规几何存好。
        if (!_isFillWindow)
        {
            CaptureNormalPlacement();
            PersistNormalPlacement();
        }
        // 状态切换前先进稳定期(与 ToggleFullscreen 同一个理由)。
        BeginPlacementTransition();
        _isFillWindow = !_isFillWindow;
        RefreshInfoPanelAutoCollapse(ActualWidth, widthShrinking: false);
        ApplyInfoPanelState();
        UpdateFillWindowButton();
    }

    /// <summary>
    /// 信息栏的**列宽**(DIP) = 400 × 软件缩放倍率。
    ///
    /// ★★★ 为什么不能写死 400(issue #161): InfoPanel 套着 LayoutTransform 做软件缩放,
    ///   LayoutTransform 参与测量 —— 列宽固定 400 时, 125% 缩放下面板只有
    ///   400/1.25 = 320 逻辑宽, 150% 只剩 266.7; 而字号缩放放大的是**逻辑字号**,
    ///   于是文字相对面板越来越宽, 最宽的「稍后再看」和「N人正在看」被横向裁掉。
    ///   让列宽跟着倍率一起长, 面板逻辑宽就恒为 400, 内部版式与 100% 时逐像素一致。
    ///   ★ 代价: 缩放 >100% 时视频区相应变窄 —— 这是"右侧信息栏参与缩放"的既有设计
    ///     (见 PlayerWindow.Fields.cs 的 ScaleRoot 说明), 视频画面本身不缩放。
    /// </summary>
    private static double InfoPanelColumnWidth => Helpers.PlayerInfoPanelWidth.ForScale(UiScale.Percent);

    /// <summary>
    /// 常规模式(信息栏可见)的窗口最小宽度 —— 随信息栏列宽一起长。
    /// ★ 缩放 ≤125% 时仍是 840(320+500=820 < 840); 150% 这类档位才抬到 920。
    ///   下限的基线 840 与 XAML 里的 MinWidth 一致, 详见 PlayerInfoPanelWidth 的说明。
    /// </summary>
    private static double NormalWindowMinWidth => Helpers.PlayerInfoPanelWidth.NormalMinWindowWidth(UiScale.Percent);

    /// <summary>常规模式(信息栏展开)的窗口最小高度 —— 与 XAML 里的 MinHeight 保持一致</summary>
    private const double NormalWindowMinHeight = 600;

    /// <summary>
    /// 视频列在常规模式下的最小宽度(与 XAML 的 MinWidth 一致); 信息栏收起后放开到 0。
    /// ★ 480 → 320(2026-11-03, issue #31): 竖屏副屏 864 DIP 要能同时放下"视频 + 信息栏"。
    ///   与 PlayerInfoPanelWidth.VideoColumnMinWidth 是同一个值(那边算窗口下限要用)。
    /// </summary>
    private const double VideoColumnNormalMinWidth = Helpers.PlayerInfoPanelWidth.VideoColumnMinWidth;

    /// <summary>
    /// 铺满窗口/全屏(信息栏收起)时允许缩到的最小尺寸 —— 此时窗口里只剩视频,
    /// 没有"布局放不下"的问题, 可以缩到很小。
    /// </summary>
    private const double FillWindowMinWidth = 320;
    private const double FillWindowMinHeight = 200;

    /// <summary>
    /// 按全屏 / 铺满窗口 / 小窗 / 详情栏展开四个开关把右侧信息栏与视频列设成"该收"或"该展"。
    /// **唯一改 InfoPanel / RightColumn / VideoColumn 的地方。**
    ///
    /// ★ 为什么信息栏必须**整个 Collapsed**, 不能只把列宽设成 0:
    ///   宽度为 0 的面板仍然参与 measure/arrange/render —— 里面挂着几百张评论卡
    ///   (无对象池, 见 notes-player-internals), 每切一次都要把这棵评论树重新量一遍,
    ///   这就是用户说的"卡顿一下"(退出时还要再付一次)。
    ///
    /// ★ 为什么必须收敛到一个入口: 收信息栏的现在有三个开关(全屏 / 铺满窗口 / 小窗), 各自改一遍
    ///   会立刻出现"退出全屏把铺满窗口的状态也顶掉"这种互相打架 ——
    ///   两个开关叠加时, 谁先谁后都不能让信息栏闪一下或者卡在错误状态。
    ///   ★ 2026-11-28 又加了第四个开关「详情栏展开」, 但它方向相反(收视频、展信息栏),
    ///     所以只在这里参与"该给谁宽度"的判断, 不与 hide 合并。
    /// </summary>
    private void ApplyInfoPanelState()
    {
        if (_closing || _applyingInfoPanel) return;
        _applyingInfoPanel = true;
        try
        {
        // 自动收栏与全屏/铺满/小窗同向(收信息栏); 详情栏展开反方向(收视频、展信息栏)。
        var hide = _isFullscreen || _isFillWindow || _isMiniWindow || _isInfoAutoCollapsed;
        var expand = _isInfoExpand && !hide;
        if (InfoPanel != null)
            InfoPanel.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        // mpv 版: 展开态把覆盖层与 HwndHost 隐藏, 但保持视频 HWND 非 0 尺寸、不重建播放链路。
        // OverlaySuppressed 只影响覆盖层; 真正的 HwndHost 用 Visibility 隐藏(SW_HIDE, 不销毁)。
        VideoView.OverlaySuppressed = expand;
        VideoView.Visibility = expand ? Visibility.Collapsed : Visibility.Visible;
        // ★ 把手在两种布局里都留着: 展开态它就贴在**整窗最左边**(面板铺满了整窗),
        //   箭头翻成朝右表示"点一下缩回右侧"。收起它的话用户就只能靠 Esc 退出,
        //   而这条把手正是这次需求给的入口。
        //   ★ 显隐统一交给 UpdateInfoExpandGripVisibility(它还看设置开关);
        //     全屏/铺满/小窗时 InfoPanel 整个 Collapsed, 那里也会一并收起。
        UpdateInfoExpandGripVisibility();
        // ★ 列宽必须跟着一起给回去: 只把 Visibility 改回 Visible 而列宽还停在 0,
        //   面板会量成 0 宽(用户看到的是"信息栏没回来")。
        if (RightColumn != null)
            RightColumn.Width = expand ? new GridLength(1, GridUnitType.Star)
                            : new GridLength(hide ? 0 : InfoPanelColumnWidth);
        // ★★ 展开态视频列给 1px(不能 0: mpv 对 0 宽 WM_SIZE 直接忽略, 0-size swapchain 会崩),
        //   HwndHost 由上面 VideoView.Visibility=Collapsed 隐藏, 因此 1px 视觉上不可见。
        if (VideoColumn != null)
        {
            VideoColumn.Width = new GridLength(expand ? InfoExpandVideoColumnWidth : 1,
                expand ? GridUnitType.Pixel : GridUnitType.Star);
            VideoColumn.MinWidth = hide ? 0
                : expand ? InfoExpandVideoColumnWidth
                : VideoColumnNormalMinWidth;
        }

        // ★ 最小尺寸必须跟着状态走(2026-10-05 修"铺满窗口后缩到某个程度就被卡住"):
        //   常规的 840×600 是按"视频列 320 + 信息栏 400"的布局定的下限(2026-11-03 从
        //   1100/480 降下来, 为了竖屏副屏能放下); 信息栏收起后整个窗口只剩视频,
        //   再拿它当底线没有道理。视频列的 MinWidth 同理 —— 不跟着放开,
        //   窗口缩到 320 以下时列宽比窗口还宽, 画面会被裁偏。
        //   (FluentWindow 的 WM_GETMINMAXINFO 在每次拖动时重读 MinWidth/MinHeight, 改属性即可。)
        //   小窗(2026-11-25)把下限再收到 320×180: 它本来就是一颗"缩到角落"的窗口。
        //   ★ 详情栏展开(2026-11-28): 窗口里只剩详情栏, 840×600 也没有意义 ——
        //     放到 480×400, 窄屏上仍能把它缩成一块"只看评论"的窄条。
        MinWidth = _isMiniWindow ? MiniWindowMinWidth
               : hide ? FillWindowMinWidth
               : expand ? InfoExpandMinWindowWidth
               : NormalWindowMinWidth;
        MinHeight = _isMiniWindow ? MiniWindowMinHeight
                : hide ? FillWindowMinHeight
                : expand ? InfoExpandMinWindowHeight
                : NormalWindowMinHeight;

        // ★ 展开/还原之后详情栏的宽度整个变了: 简介折叠阈值、tab 下划线位置、
        //   评论内容窗口(按视口高度算的)都依赖新宽度/高度, 必须重新算一次,
        //   否则会出现"简介明明没超却冒出展开按钮""下划线停在旧位置""评论区一片空白"。
        //   ★ 只在"展开态真的变了"时做: ApplyInfoPanelState 每次换片/起播都会被调用,
        //     每次都跑一遍 UpdateDescFold + 恢复评论卡片是白费功夫(那些动作本身不便宜)。
        if (expand != _infoExpandApplied)
        {
            _infoExpandApplied = expand;
            if (!hide) QueueInfoPanelLayoutRefresh();
        }
        // FAB 对齐依赖 InfoPanel 的最终宽度(展开态居中内容列), 布局后也要补一次。
        if (!hide)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateInfoChromeAlignment));
        }
        finally
        {
            _applyingInfoPanel = false;
        }
    }

    /// <summary>
    /// 详情栏宽度/高度变化之后重算那些"按尺寸算一次就存着"的 UI 状态。
    ///
    /// ★ 必须排到布局之后(DispatcherPriority.Loaded): 列宽刚改完时 ActualWidth 还是旧值,
    ///   当场算会把新结论写进旧尺寸里(与 QueueContentTabIndicatorUpdate 同一个理由)。
    /// ★ 只做**幂等**的同步动作, 不碰滚动位置/选中项 —— 用户展开详情栏是想接着看当前这页,
    ///   不能把他滚到一半的评论列表弹回顶部。
    /// </summary>
    private void QueueInfoPanelLayoutRefresh()
    {
        if (_closing) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closing) return;
            UpdateDescFold();
            UpdateInfoChromeAlignment();
            QueueContentTabIndicatorUpdate(animate: false);
            // 评论卡片的"内容窗口"是按 InfoScroll 的视口算的: 面板变宽变高后
            // 视口里能装下的卡片数变了, 已释放的卡片要按新视口补回来。
            // ★ 走合并闸(DataBind), 与滚动路径同一套时序约定。
            RequestRestoreVisibleCommentCards(forceLayout: true);
            QueueCommentContentWindow();
        }));
    }

    /// <summary>展开铺满窗口时右栏内容列的宽度上限(与 XAML 里 InfoContent / 标签行 MaxWidth 688 + 两侧边距一致)。</summary>
    private const double InfoExpandedContentColumnWidth = 720;

    /// <summary>
    /// 右下悬浮工具列(FAB)与评论输入面板在「展开铺满窗口」时对齐到居中的内容列右边,
    /// 不再贴着整个窗口的最右边(那样和 720 宽的正文列相隔几百像素)。
    /// 常规 400 宽右栏下仍是原来的 Margin(0,0,16,16)。
    /// </summary>
    private void UpdateInfoChromeAlignment()
    {
        if (_closing || CommentFabBar == null || InfoPanel == null) return;
        var right = 16.0;
        if (_isInfoExpand && InfoPanel.Visibility == Visibility.Visible &&
            InfoPanel.ActualWidth > InfoExpandedContentColumnWidth)
            right += (InfoPanel.ActualWidth - InfoExpandedContentColumnWidth) / 2.0;

        CommentFabBar.Margin = new Thickness(0, 0, right, 16);
        if (CommentComposerPanel != null)
            CommentComposerPanel.Margin = new Thickness(Math.Max(12, right - 4), 0, right + 54, 12);
    }

    /// <summary>
    /// 全局「软件缩放」变化时, 重新给信息栏一列正确的宽度(issue #161)。
    ///
    /// ★ 为什么播放器要单独处理: FluentWindow 只负责把 LayoutTransform
    ///   重新施加到 InfoPanel(= 缩放内容), 而**列宽**是 PlayerWindow 自己算的
    ///   (见 InfoPanelColumnWidth)。列宽不跟着倍率重算, 面板逻辑宽度就会被压缩,
    ///   字号缩放一叠加就把「稍后再看」「N人正在看」挤出面板(裁切)。
    ///
    /// ★ 顺序(进入本方法时 FluentWindow 的 OnLayoutChanged 已经跑过, 变换已就位):
    ///   ① 先把窗口下限/自动收栏阈值按新倍率重算 —— 窗口若已窄于新下限, 先收栏比
    ///      "被 MinWidth 顶回 920 再夹一次"平稳得多;
    ///   ② 再走 ApplyInfoPanelState 落地列宽与 MinWidth;
    ///   ③ 常规态下窗口确实比新下限还窄时, 把它撑到下限(缩放调大 = 面板变宽,
    ///      窗口不跟着长就会把视频列压到 320 以下)。
    /// ★ 最后排一次布局刷新: 面板宽度真变了, 简介折叠阈值 / tab 下划线 / 评论内容窗口
    ///   都要按新宽度重算(与 ApplyInfoPanelState 里那段同一个理由)。
    /// </summary>
    private void OnLayoutChangedForInfoPanel()
    {
        if (_closing || !IsLoaded) return;
        RefreshInfoPanelAutoCollapse(ActualWidth, widthShrinking: false);
        ApplyInfoPanelState();
        if (!_isFullscreen && !_isFillWindow && !_isMiniWindow
            && !_isInfoExpand && !_isInfoAutoCollapsed
            && WindowState == WindowState.Normal
            && ActualWidth < MinWidth)
        {
            Width = MinWidth;
        }
        QueueInfoPanelLayoutRefresh();
    }

    // ------------------------------------------------------------ 播放器窗口大小/位置记忆
    //
    // 2026-11-03 加入尺寸, 2026-11-07 加入位置, 2026-11-14 重做为"快照 + 稳定期"。
    //
    // ★★★ 这次重做修的是什么(用户报: 双击全屏后退出视频, 第二次打开窗口跑到左上角):
    //   旧实现里 `LocationChanged/SizeChanged` 只要 WindowState==Normal 就直接记, 而
    //   "退出全屏/还原最大化"是一个**有系统动画的过程** —— `_isFullscreen` 在窗口状态
    //   真正还原之前就被置 false 了, 动画途中的中间坐标会被当成常规几何记下来; 关闭时
    //   再落盘, 下一次打开就被钉在动画半路(屏幕左上角)。同时 `Window.Width/Height` 在
    //   最大化时会变成**全屏尺寸**(实测 800×600 → 1536×864), 旧代码用它们做兜底,
    //   一旦快照没采到就把全屏尺寸存进设置。
    //
    //   现在: 只在"常规态 + 过了稳定期"采一份完整快照, 切换前后再各兜一次;
    //   落盘只认快照, 兜底用 RestoreBounds(它保留最大化前的常规几何), **绝不再读当前
    //   Width/Height**。

    /// <summary>
    /// 最后一次"常规态"的完整几何(DIP)。全屏/最大化/铺满/切换动画期间不更新。
    /// 关闭与切换时都从这里落盘 —— 不再直接读窗口当前值(原因见本节开头)。
    /// </summary>
    private PlayerWindowPlacement.PlacementRect _normalPlacement;

    /// <summary>快照是否有效(0 尺寸 / NaN 都视为没有)。</summary>
    private bool _hasNormalPlacement;

    /// <summary>
    /// 是否处于"几何不可信"的稳定期。全屏/最大化/铺满切换、二次定位之后置位;
    /// 期间任何 SizeChanged/LocationChanged 都只**续期**、不采几何 —— 那是在系统还原动画里。
    ///
    /// ★ 为什么不能用"一个固定的截止时间"(第一版就是这么写的, 实测不够):
    ///   DWM 的还原动画在慢机器上能拖到 400ms 以上, 而且位置先到位、尺寸后到位。
    ///   固定 300ms 的窗口一过就采, 会把"位置已是常规值、尺寸还是全屏尺寸"的中间态
    ///   存进设置(实测: 退全屏后 440ms 关闭 → 下次打开窗口铺满屏幕)。
    ///   现在是"尾部防抖 + 连续两次采样一致": 只要还在动就续期, 两次读到同一几何才提交;
    ///   关闭时若仍在稳定期, 直接沿用上一份快照 —— 两端口径一致。
    /// </summary>
    private bool _placementSettling;

    /// <summary>稳定期里上一次采到的几何样本: 连续两次一致才认为动画结束(见 OnPlacementSettleTick)。</summary>
    private PlayerWindowPlacement.PlacementRect _placementSettleSample;

    /// <summary>是否已经有上一轮的稳定期样本。</summary>
    private bool _hasPlacementSettleSample;

    /// <summary>稳定期结束后补采一次(不依赖"最后一个事件一定会到")。</summary>
    private DispatcherTimer? _placementSettleTimer;

    /// <summary>本次窗口是否已经保存过几何(OnClosing 可能被调用两次: 先取消、拆解完再真关)。</summary>
    private bool _windowPlacementSaved;

    /// <summary>
    /// 从设置里读到、等待套用的常规几何(DIP)。构造时先按它定位一次(避免居中闪一下),
    /// 窗口实体化之后再套一次 —— 见 <see cref="ReapplyRememberedPlacementAfterRealized"/>。
    /// </summary>
    private PlayerWindowPlacement.PlacementRect? _rememberedPlacement;

    /// <summary>
    /// 窗口当前是否处于"常规最大化"(2026-12-01)。
    ///
    /// ★ 与 <see cref="_isFullscreen"/> 等播放模式区分: 只有用户按标题栏最大化按钮/双击标题栏
    ///   得到的常规最大化才算; 全屏(F)/铺满窗口/小窗/详情栏展开期间**不改**这个值 ——
    ///   它们各自会把 WindowState 也设成 Maximized, 但那是观看模式, 不该被记成"窗口最大化"。
    /// ★ 落盘时写进设置(见 PersistNormalPlacement), 下次打开按它恢复最大化。
    /// </summary>
    private bool _windowWasMaximized;

    /// <summary>
    /// 稳定期采样间隔。注意: 真正的"稳定"判据是**连续两次采样一致**(见 OnPlacementSettleTick),
    /// 不是"过了这么久就算稳定" —— 慢机器/RDP 上 DWM 的还原动画能拖到 500ms 以上,
    /// 只等一次会把"位置已还原、尺寸还是全屏"的中间态采下来(2026-11-14 实测)。
    /// </summary>
    private const int PlacementSettleMs = 250;

    // 记忆位置不可用时, 保证窗口至少露出的可见区域(标题栏 + 一块可点面积),
    // 参考 Chrome/资源管理器对"屏幕外窗口"的救援标准。
    private const double PlacementVisibleMinWidth = 160;
    private const double PlacementVisibleMinHeight = 120;

    /// <summary>
    /// 套用设置里记住的窗口宽高与位置(设置项关闭时什么都不做, 保持 XAML 默认 1280×760 + CenterScreen)。
    ///
    /// ★ 夹取规则(尺寸): 不能小于窗口最小尺寸(常规态要放得下右侧详情栏), 也不能超过当前
    ///   主屏工作区 —— 用户换到更小的显示器/改过缩放后, 旧的大尺寸会让窗口伸出屏幕外。
    /// ★ 夹取规则(位置, 2026-11-07 / 2026-11-14 抽到 PlayerWindowPlacement):
    ///   按**虚拟桌面**夹, 而不是主屏工作区 —— 多屏布局里负坐标完全合法(副屏在主屏左侧/上方),
    ///   按"必须是正数"夹会误杀; 真正要防的是"上次用的副屏被拔掉"之后整窗落进无人区。
    ///   做法是保证左上角(标题栏)始终留在虚拟桌面内, 且至少 160×120 的窗口面积可见。
    /// ★ 位置必须配合 WindowStartupLocation=Manual: XAML 里是 CenterScreen, 不改成 Manual
    ///   的话 WPF 会用居中结果覆盖手写的 Left/Top。
    /// ★★ 这里只是**初值**: `Show()` 之前写 Left/Top, PerMonitorV2 下 WPF 会按"猜的显示器
    ///   DPI"换算, 125%/150% 缩放下可能把窗口放到偏左上。真正的定位由
    ///   <see cref="ReapplyRememberedPlacementAfterRealized"/> 在窗口实体化后再做一次。
    /// </summary>
    private void ApplyRememberedPlayerWindowPlacement()
    {
        if (!Svc.Settings.RememberPlayerWindowSize) return;
        var w = Svc.Settings.PlayerWindowWidth;
        var h = Svc.Settings.PlayerWindowHeight;
        if (w <= 0 || h <= 0) return;

        var maxW = Math.Max(MinWidth, SystemParameters.WorkArea.Width - 32);
        var maxH = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);

        // ★★★ 治好"被污染"的记忆(2026-12-15, 上游 b7d0f5e):
        //   以前"上次最大化"是在构造期就设 WindowState=Maximized 的, 那时 HWND 还没建,
        //   WPF 的 RestoreBounds 会被算成"整块工作区尺寸"; 关闭时这份尺寸又被当成常规几何落盘。
        //   后果不是"打不开", 而是**还原没效果**: 判据取"两维都铺满工作区", 换回默认尺寸。
        if (w >= SystemParameters.WorkArea.Width - 8 && h >= SystemParameters.WorkArea.Height - 8)
        {
            WritePlacementLog("restore(heal)",
                $"saved=({w},{h}) 铺满工作区({SystemParameters.WorkArea.Width:0.#}x{SystemParameters.WorkArea.Height:0.#}) ⇒ 回到默认 {DefaultWindowWidth}x{DefaultWindowHeight}");
            w = (int)Math.Round(DefaultWindowWidth);
            h = (int)Math.Round(DefaultWindowHeight);
        }

        Width = Math.Clamp((double)w, MinWidth, maxW);
        Height = Math.Clamp((double)h, MinHeight, maxH);

        // 没记过位置(老配置/只在旧版用过) ⇒ 保持 XAML 的 CenterScreen 居中, 只还原大小。
        var left = Svc.Settings.PlayerWindowLeft;
        var top = Svc.Settings.PlayerWindowTop;
        if (!left.HasValue || !top.HasValue) return;

        var virtualScreen = new PlayerWindowPlacement.PlacementRect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        var clamped = PlayerWindowPlacement.ClampToBounds(
            new PlayerWindowPlacement.PlacementRect(left.Value, top.Value, Width, Height),
            virtualScreen,
            PlacementVisibleMinWidth, PlacementVisibleMinHeight);

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = clamped.Left;
        Top = clamped.Top;
        _rememberedPlacement = clamped;
        WritePlacementLog("restore(ctor)",
            $"saved=({left.Value},{top.Value},{w},{h}) applied=({clamped.Left},{clamped.Top},{clamped.Width},{clamped.Height})");

        // 上次是常规最大化 ⇒ 这次也直接最大化(2026-12-01)。
        // ★ 必须在写完 Left/Top/Width/Height **之后**再设 WindowState: WPF 用它算 RestoreBounds,
        //   顺序反了会把"最大化前尺寸"记成最大化尺寸(退最大化时窗口回不到原来的大小)。
        if (PlayerWindowPlacement.ShouldRestoreMaximized(
                Svc.Settings.RememberPlayerWindowSize, Svc.Settings.PlayerWindowMaximized,
                clamped, MinWidth, MinHeight))
        {
            ApplyRememberedMaximizedState(clamped);
        }
    }

    /// <summary>
    /// 按"上次是常规最大化"恢复窗口: 记好常规几何快照(供关闭/退最大化时落盘),
    /// 再把 WindowState 设成 Maximized。
    ///
    /// ★ 必须同时写好 <see cref="_normalPlacement"/> / <see cref="_hasNormalPlacement"/>:
    ///   构造期设最大化时 OnStateChanged 可能发生在 IsLoaded 之前(会被跳过), OnLoaded 里
    ///   CaptureNormalPlacement 又因"非 Normal"不采 —— 两条路都不采的话, 用户"打开就关"
    ///   会把常规几何丢掉, 下次只能退化成默认尺寸。
    /// </summary>
    private void ApplyRememberedMaximizedState(PlayerWindowPlacement.PlacementRect normal)
    {
        _windowWasMaximized = true;
        _normalPlacement = normal;
        _hasNormalPlacement = PlayerWindowPlacement.IsUsable(
            normal, SettingsStore.PlayerWindowMinWidth, SettingsStore.PlayerWindowMinHeight);
        // ★★★ 不能直接 WindowState = Maximized(2026-12-15, 上游 b7d0f5e; 用户报"最大化后重开,
        //   双击标题栏空白处没办法还原"): 构造期 HWND 还没建出来, 这时设最大化会让 WPF 用
        //   **整块工作区尺寸**当 RestoreBounds(探针实测: 记下的 1000×640 被换成 1536×816),
        //   于是"还原"只是从最大化变成同样铺满屏幕的常规窗口 —— 看起来就是双击没反应。
        //   真正的最大化由 OnPlayerSourceInitialized 在 HWND 建好、几何落上去之后兑现。
        _restoreMaximizedPending = true;
        WritePlacementLog("restore(maximized-pending)",
            $"normal=({normal.Left},{normal.Top},{normal.Width},{normal.Height})");
    }

    /// <summary>
    /// "上次是常规最大化"这件事实体化后再兑现(见 <see cref="ApplyRememberedMaximizedState"/>)。
    ///
    /// ★ 时机必须是 SourceInitialized: HWND 已建、构造期写好的 Left/Top/Width/Height
    ///   已经落到窗口上, 此时设 Maximized 得到的 RestoreBounds 才是那份常规几何。
    ///   提前到构造期(WPF 还没建窗口)就会变成整块工作区尺寸 —— 那正是"双击标题栏还原没反应"。
    /// ★ 必须排在基类 FluentWindow 的 SourceInitialized 之后(基类在它的构造函数里订阅,
    ///   我们在 PlayerWindow 构造函数里订阅 ⇒ 天然更晚): 基类那一步会做
    ///   ClampInitialSizeToWorkArea 与补 WS_CAPTION, 都该在"真正的窗口状态"定下来之前跑。
    /// </summary>
    private void OnPlayerSourceInitialized(object? sender, EventArgs e)
    {
        if (!_restoreMaximizedPending) return;
        _restoreMaximizedPending = false;
        WindowState = WindowState.Maximized;
        WritePlacementLog("restore(maximized-realized)",
            $"state={WindowState} restore=({RestoreBounds.Left:0.#},{RestoreBounds.Top:0.#},{RestoreBounds.Width:0.#},{RestoreBounds.Height:0.#})");
    }

    /// <summary>"上次是最大化"待兑现标记(见 <see cref="ApplyRememberedMaximizedState"/>)。</summary>
    private bool _restoreMaximizedPending;

    /// <summary>
    /// 窗口实体化(HWND 已建、DPI 已确定)之后，把记住的位置**再套一次**并核对。
    ///
    /// ★ 为什么必须在 Loaded 再做一次(dotnet/wpf#4127): WPF 的 Left/Top 在窗口创建**之前**
    ///   是按"猜的显示器 DPI"换算的; PerMonitorV2 + 125%/150% 缩放下会换算错, 表现就是
    ///   "第一次打开(居中)正常, 第二次打开(按记忆定位)跑到左上角"。窗口实体化后 Left/Top
    ///   走的是真实显示器 DPI, 同一个值就落得准。
    /// ★ 先写回同一目标值, 再用 Win32 `GetWindowRect` 核对物理像素; 偏得明显才 `SetWindowPos`
    ///   校正。2~4px 的差异是 WindowChrome 的边框/圆角换算噪声, 不去抖。
    /// </summary>
    private void ReapplyRememberedPlacementAfterRealized()
    {
        if (!Svc.Settings.RememberPlayerWindowSize) return;
        if (_rememberedPlacement is not { } target) return;

        // 只重写位置: 尺寸已在构造时按屏幕夹过, 这里再写会把小屏上的夹取结果顶回去。
        Left = target.Left;
        Top = target.Top;
        WritePlacementLog("restore(reapply)", $"target=({target.Left},{target.Top}) actual=({Left},{Top})");

        // 物理像素核对放到 Loaded 优先级: 等 WPF 处理完可能的 WM_DPICHANGED。
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(VerifyAppliedPlacement));
    }

    /// <summary>核对"套用后的物理位置"是否就是目标位置; 偏差过大时校正一次。</summary>
    private void VerifyAppliedPlacement()
    {
        if (_closing || !IsLoaded) return;
        if (_isFullscreen || _isFillWindow || _isMiniWindow || _isInfoExpand || _isInfoAutoCollapsed
            || WindowState != WindowState.Normal) return;

        if (_rememberedPlacement is { } target)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rect))
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                var expectedLeft = (int)Math.Round(target.Left * dpi.DpiScaleX);
                var expectedTop = (int)Math.Round(target.Top * dpi.DpiScaleY);
                if (Math.Abs(rect.Left - expectedLeft) > 8 || Math.Abs(rect.Top - expectedTop) > 8)
                {
                    SetWindowPos(hwnd, IntPtr.Zero, expectedLeft, expectedTop, 0, 0,
                        SwpNoSize | SwpNoZOrder | SwpNoActivate);
                    WritePlacementLog("nudge",
                        $"actual=({rect.Left},{rect.Top}) expected=({expectedLeft},{expectedTop}) dpi={dpi.DpiScaleX:0.##}");
                }
            }
        }

        // 副屏被拔掉 / 显示器重新排列后, 记忆点可能落在虚拟桌面的"洞"里:
        // 虚拟桌面矩形包含屏幕之间的空隙, 夹完仍可能不可见。实体化后按真实显示器再兜一次。
        EnsureVisibleOnScreen();
        BeginPlacementTransition();
    }

    /// <summary>
    /// 保证窗口在"离它最近的显示器"上有足够可见面积(至少 160×120 DIP);
    /// 不够就把窗口居中到那块显示器的工作区 —— 这是"副屏被拔掉"的救援路径。
    /// </summary>
    private void EnsureVisibleOnScreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var screen = System.Windows.Forms.Screen.FromHandle(hwnd);
        if (screen == null) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var work = new PlayerWindowPlacement.PlacementRect(
            screen.WorkingArea.Left / dpi.DpiScaleX,
            screen.WorkingArea.Top / dpi.DpiScaleY,
            screen.WorkingArea.Width / dpi.DpiScaleX,
            screen.WorkingArea.Height / dpi.DpiScaleY);
        var actual = new PlayerWindowPlacement.PlacementRect(Left, Top, ActualWidth, ActualHeight);
        if (PlayerWindowPlacement.IntersectionArea(actual, work)
            >= PlacementVisibleMinWidth * PlacementVisibleMinHeight) return;

        var w = Math.Min(actual.Width, work.Width);
        var h = Math.Min(actual.Height, work.Height);
        Width = w;
        Height = h;
        Left = work.Left + (work.Width - w) / 2;
        Top = work.Top + (work.Height - h) / 2;
        WritePlacementLog("ensure-visible", $"centered=({Left},{Top},{w},{h}) work=({work.Left},{work.Top},{work.Width},{work.Height})");
    }

    /// <summary>
    /// 记录最后一次常规几何的唯一入口。最大化/全屏/铺满时 SizeChanged 也会发, 但那时
    /// 记录的是屏幕尺寸, 带进下一次启动就会"一打开就铺满" —— 所以按窗口状态过滤。
    /// ★ 铺满模式(_isFillWindow)也不记: 那个布局里窗口下限是 320×200, 用户拖出来的小窗
    ///   下次按**常规布局**打开时会被 840×600 的最小尺寸顶回去, 记了等于没记。
    /// ★ 详情栏展开(_isInfoExpand)同理不记(2026-11-28): 那个布局的下限是 480×400,
    ///   而且窗口里根本没有视频 —— 记下来会让下次打开停在"只看详情栏"的尺寸上。
    /// ★ 位置(LocationChanged)与尺寸(SizeChanged)走同一套过滤, 两个事件都汇到这里,
    ///   保证拖尺寸和拖位置总是成对更新(拖边缘时 WPF 两个事件都会发)。
    /// ★ 稳定期内一律不采: 那是在系统的还原动画里(见本节开头)。
    /// </summary>
    private bool IsNormalStateForPlacement()
    {
        return IsLoaded && !_closing && !_isFullscreen && !_isFillWindow && !_isMiniWindow
            && !_isInfoExpand && !_isInfoAutoCollapsed
            && !_placementSettling
            && WindowState == WindowState.Normal
            && ActualWidth >= 100 && ActualHeight >= 100;
    }

    /// <summary>从当前窗口值采一份常规态快照(只有稳定期结束、状态也正常时才采)。</summary>
    private void CaptureNormalPlacement()
    {
        // ★ 稳定期内一律不采: 这时读到的是系统还原动画的中间值(可能"位置已还原、尺寸还是全屏")。
        if (_placementSettling) return;
        if (!IsNormalStateForPlacement()) return;
        var rect = new PlayerWindowPlacement.PlacementRect(Left, Top, ActualWidth, ActualHeight);
        if (!PlayerWindowPlacement.IsUsable(rect, 100, 100)) return;
        _normalPlacement = rect;
        _hasNormalPlacement = true;
    }

    /// <summary>尺寸/位置仍在变化 ⇒ 说明动画没结束, 把稳定期往后推(尾部防抖)。</summary>
    private void OnPlayerSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // ★ 2026-11-16: 材质开启时 resize 期间临时收掉 backdrop(见 VideoArea.cs 的
        //   "resize 期间临时停用材质"一节)。必须在 placement 逻辑之前 —— 那个分支会提前 return。
        OnPlayerResizedForBackdrop();
        QueueResponsiveRefresh(e.NewSize.Width, e.WidthChanged);
        if (_placementSettling) { ArmPlacementSettleTimer(); return; }
        CaptureNormalPlacement();
    }

    private void OnPlayerLocationChanged(object? sender, EventArgs e)
    {
        if (_placementSettling) { ArmPlacementSettleTimer(); return; }
        CaptureNormalPlacement();
    }

    /// <summary>
    /// 进入"几何不可信"的稳定期: 全屏/最大化/铺满切换、二次定位之后调用。
    /// 期间每个几何事件都会把定时器往后推; 直到几何真正静止 PlacementSettleMs 后才补采一次。
    /// </summary>
    private void BeginPlacementTransition()
    {
        if (_closing) return;
        _placementSettling = true;
        _hasPlacementSettleSample = false;
        ArmPlacementSettleTimer();
    }

    /// <summary>(重新)启动稳定期定时器 —— 从**现在**算起; 期间每个几何事件都会再续期。</summary>
    private void ArmPlacementSettleTimer()
    {
        if (_placementSettleTimer == null)
        {
            _placementSettleTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(PlacementSettleMs)
            };
            _placementSettleTimer.Tick += OnPlacementSettleTick;
        }
        _placementSettleTimer.Stop();
        _placementSettleTimer.Start();
    }

    /// <summary>
    /// 稳定期到点: 读一次当前几何, 与上一轮样本比较。
    ///   · 两次一致 ⇒ 动画真的结束了, 提交快照并落盘;
    ///   · 还不一致 ⇒ 动画仍在跑(或刚被二次定位挪过), 存下新样本再等一轮。
    /// 这样无论 DWM 动画多长, 都不会把中间态当成常规几何。
    /// </summary>
    private void OnPlacementSettleTick(object? sender, EventArgs e)
    {
        _placementSettleTimer?.Stop();
        if (_closing) return;

        // 全屏/最大化/铺满/小窗/详情栏展开/自动收栏态没有"常规几何"可采。
        if (WindowState != WindowState.Normal || _isFullscreen || _isFillWindow || _isMiniWindow
            || _isInfoExpand || _isInfoAutoCollapsed)
        {
            _placementSettling = false;
            _hasPlacementSettleSample = false;
            return;
        }

        var rect = new PlayerWindowPlacement.PlacementRect(Left, Top, ActualWidth, ActualHeight);
        if (!PlayerWindowPlacement.IsUsable(rect, 100, 100))
        {
            _placementSettling = false;
            _hasPlacementSettleSample = false;
            return;
        }

        if (_hasPlacementSettleSample && NearlyEqual(_placementSettleSample, rect))
        {
            _placementSettling = false;
            _hasPlacementSettleSample = false;
            _normalPlacement = rect;
            _hasNormalPlacement = true;
            PersistNormalPlacement();
            WritePlacementLog("settled",
                $"=({rect.Left:0.##},{rect.Top:0.##},{rect.Width:0.##},{rect.Height:0.##})");
            return;
        }

        _placementSettleSample = rect;
        _hasPlacementSettleSample = true;
        ArmPlacementSettleTimer();
    }

    /// <summary>两次稳定期采样是否可视为同一个几何(小于 0.5 DIP 的抖动算噪声)。</summary>
    private static bool NearlyEqual(PlayerWindowPlacement.PlacementRect a, PlayerWindowPlacement.PlacementRect b)
    {
        const double tolerance = 0.5;
        return Math.Abs(a.Left - b.Left) < tolerance
            && Math.Abs(a.Top - b.Top) < tolerance
            && Math.Abs(a.Width - b.Width) < tolerance
            && Math.Abs(a.Height - b.Height) < tolerance;
    }

    /// <summary>
    /// 把快照写进设置(不改变"本次窗口是否已保存"的状态, 供切换/拖动结束时复用)。
    /// ★ 同时落盘"是否常规最大化"(2026-12-01): 两件事必须在同一时刻写, 否则会出现
    ///   "几何是 A 的、状态是 B 的"——例如最大化后关窗只写了状态没写几何, 下次开出来
    ///   最大化却还原到旧尺寸。
    /// </summary>
    private void PersistNormalPlacement()
    {
        if (!_hasNormalPlacement || !Svc.Settings.RememberPlayerWindowSize) return;
        Svc.Settings.SetPlayerWindowPlacement(
            _normalPlacement.Width, _normalPlacement.Height,
            _normalPlacement.Left, _normalPlacement.Top);
        Svc.Settings.SetPlayerWindowMaximized(_windowWasMaximized);
    }

    /// <summary>
    /// 关闭时保存窗口几何(设置项关掉时直接跳过, 也不清掉旧值 —— 重新打开还能沿用)。
    /// ★ 在 OnClosing **最前面**调用: 后面会把全屏态还原成 Normal, 那时再采几何就不准了。
    /// ★ 只认快照: 从全屏/最大化直接关闭时, 当前 Width/Height 是**全屏尺寸**, 绝不能存。
    /// </summary>
    private void SavePlayerWindowPlacement()
    {
        if (_windowPlacementSaved) return;
        _windowPlacementSaved = true;
        // 小窗里直接关窗: 小窗自己的几何先记进进程内缓存(下次进小窗复用), 再走常规几何的落盘
        if (_isMiniWindow) RememberMiniWindowRect();
        if (!Svc.Settings.RememberPlayerWindowSize) return;

        // 常规态关闭: 先按当前值补采一次(覆盖"程序改了几何但没发事件"的边角情况)。
        CaptureNormalPlacement();

        // 快照无效(整场都在全屏/最大化里, 或首帧还没采到) ⇒ 用 RestoreBounds:
        // 它保留最大化/全屏之前的常规矩形; 仍不可用就放弃本次保存, 沿用旧值。
        if (!_hasNormalPlacement)
        {
            var rb = RestoreBounds;
            var fallback = new PlayerWindowPlacement.PlacementRect(rb.Left, rb.Top, rb.Width, rb.Height);
            if (PlayerWindowPlacement.IsUsable(fallback,
                    SettingsStore.PlayerWindowMinWidth, SettingsStore.PlayerWindowMinHeight))
            {
                _normalPlacement = fallback;
                _hasNormalPlacement = true;
            }
        }

        if (!_hasNormalPlacement)
        {
            WritePlacementLog("save(skip)", $"state={WindowState} fullscreen={_isFullscreen} fill={_isFillWindow}");
            return;
        }

        PersistNormalPlacement();
        WritePlacementLog("save",
            $"=({_normalPlacement.Left},{_normalPlacement.Top},{_normalPlacement.Width},{_normalPlacement.Height}) state={WindowState} fullscreen={_isFullscreen} settling={_placementSettling}");
    }

    /// <summary>几何记忆的诊断日志(只在 DEBUG 构建输出, 发布版零开销)。</summary>
    [Conditional("DEBUG")]
    private void WritePlacementLog(string tag, string detail)
    {
        PlayerLog.Write($"[Placement] {tag} {detail}\n");
    }

    // ------------------------------------------------------------ 几何记忆的 Win32 兜底

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after,
        int x, int y, int cx, int cy, uint flags);

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    /// <summary>
    /// 窗口状态变化(正常 ↔ 最大化 ↔ 最小化)。
    ///
    /// ★ 标题栏双击/窗口按钮最大化**不经过** ToggleFullscreen, 所以快照要在这里补:
    ///   最大化时 `RestoreBounds` 仍是最大化前的常规矩形, 是这条路径下最可靠的来源。
    /// ★ 全屏(`_isFullscreen`)不在这里采: 进全屏前已经在 ToggleFullscreen 里存过常规几何,
    ///   而全屏本身也是"最大化", 再采会把全屏尺寸记进去。
    /// ★ 任何状态变化之后都进稳定期 —— 系统还原动画期间的坐标不能采。
    /// </summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (!IsLoaded || _closing) return;

        WritePlacementLog("state", $"={WindowState} fullscreen={_isFullscreen} fill={_isFillWindow}");

        // 常规最大化状态跟着窗口状态更新。
        // 全屏/铺满/小窗/详情栏展开期间不动它。
        if (!_isFullscreen && !_isFillWindow && !_isMiniWindow && !_isInfoExpand)
        {
            if (WindowState == WindowState.Maximized) _windowWasMaximized = true;
            else if (WindowState == WindowState.Normal) _windowWasMaximized = false;
        }

        // 自动收起态不采: 那时窗口是 320~840 的窄宽, 采下来下次按常规布局打开会被 840 顶回去。
        if (WindowState == WindowState.Maximized && !_isFullscreen
            && !_isInfoExpand && !_isInfoAutoCollapsed)
        {
            var rb = RestoreBounds;
            var rect = new PlayerWindowPlacement.PlacementRect(rb.Left, rb.Top, rb.Width, rb.Height);
            if (PlayerWindowPlacement.IsUsable(rect,
                    SettingsStore.PlayerWindowMinWidth, SettingsStore.PlayerWindowMinHeight))
            {
                _normalPlacement = rect;
                _hasNormalPlacement = true;
                PersistNormalPlacement();
                WritePlacementLog("maximize-snapshot",
                    $"=({rect.Left},{rect.Top},{rect.Width},{rect.Height})");
            }
        }

        BeginPlacementTransition();
    }

    /// <summary>
    /// 标题栏双击/窗口按钮/系统菜单即将最大化或还原。
    /// ★ 只是**提前**进入稳定期(赶在 WPF 的 SizeChanged 之前), 不改任何状态。
    /// </summary>
    protected override void OnWindowStateTransitionStarting()
    {
        if (_closing || !IsLoaded) return;
        // 最大化/还原/最小化也是尺寸剧变: 先停材质, 等尺寸稳定后再挂回去。
        SuspendBackdropForResize();
        ResumeBackdropAfterResize();
        BeginPlacementTransition();
    }

    /// <summary>
    /// 用户刚结束一次"拖窗口 / 拖边缘"(WM_EXITSIZEMOVE)。
    ///
    /// ★ 这是常规几何最可靠的时刻: 模态循环结束, 窗口已经停在最终位置。
    ///   在这里立刻采一次并落盘, 进程就算随后被杀也不会丢记忆。
    /// ★ 若刚好还在稳定期(例如刚退全屏就马上拖), 交给稳定期结束后的补采。
    /// </summary>
    protected override void OnModalMoveResizeEnded()
    {
        base.OnModalMoveResizeEnded();
        // 拖动结束: 尺寸已经定了, 延迟把材质挂回去(期间 SizeChanged 还会续期)。
        _modalResizeInProgress = false;
        ResumeBackdropAfterResize();
        if (_closing || !IsLoaded) return;

        // ★ 拖边缘前把窗口下限临时放宽到了 320(见 RelaxMinWidthForEdgeResize): 松手后按当前状态
        //   把真实下限还回去。若不还原, 拖宽后的常规布局会一直停在 320, 窗口能被拖得比信息栏还窄。
        if (_edgeResizeMinWidthRelaxed)
        {
            _edgeResizeMinWidthRelaxed = false;
            ApplyInfoPanelState();
        }

        if (IsNormalStateForPlacement())
        {
            CaptureNormalPlacement();
            PersistNormalPlacement();
        }
        else
        {
            BeginPlacementTransition();
        }
    }

    // ------------------------------------------------------------ 窄视频区控制栏
    // 实现已集中到 PlayerWindow.Responsive.cs（信息栏自动收起 / 顶栏降级 / 控制栏分档）。

    /// <summary>
    /// 同步「铺满窗口」按钮的字形与提示(进入前 = E9A6 四角括号的框, 已铺满 = E73F 向内的双箭头)。
    ///
    /// 为什么图标要跟着状态变: 同一个位置点两下是"进入/退出", 字形不变的话用户不知道
    /// 现在是不是已经铺满了, 也不知道再点一下会发生什么。
    ///
    /// ★ 视频区**右键**也切同一个开关(见 OnVideoAreaMouseRightUp): 那个手势不需要文案
    ///   —— 右键按下去画面当场就变了, 状态是"看得见"的, 不用靠字形容器。
    /// </summary>
    private void UpdateFillWindowButton()
    {
        if (BtnFillWindow == null) return;
        // E9A6 = 四角括号的框(填充这块区域) / E73F = 向内的双箭头(还原)。两者在本字体里形状差异明显。
        if (FillWindowGlyph != null) FillWindowGlyph.Text = _isFillWindow ? "\uE73F" : "\uE9A6";
        BtnFillWindow.ToolTip = _isFillWindow ? "还原 (退出铺满窗口)" : "铺满窗口";
    }

    /// <summary>
    /// 同步控制栏「全屏」按钮的字形与提示(2026-11-28 用户要求: 全屏时箭头朝里)。
    ///
    /// E740 = 向外的双箭头("进入全屏") / E73F = 向内的双箭头("退出全屏")。
    /// 与顶栏「铺满窗口」的 UpdateFillWindowButton 同一套思路: 同一个位置点两下是进出,
    /// 字形不变的话用户看不出再点一下会发生什么。
    /// ★ 唯一调用点是 ApplyFullscreenLayout —— F 键 / 双击视频 / 控制栏 / Esc / 鼠标侧键
    ///   退全屏最终都经过那里, 不需要在别处补。
    /// </summary>
    private void UpdateFullscreenButton()
    {
        if (FullscreenGlyph != null) FullscreenGlyph.Text = _isFullscreen ? "\uE73F" : "\uE740";
        if (BtnFullscreen2 != null) BtnFullscreen2.ToolTip = _isFullscreen ? "退出全屏 (F)" : "全屏 (F)";
    }

    /// <summary>
    /// 只拦 WM_NCLBUTTONDOWN 的最小原生钩子: 在 WindowChrome 进入缩放循环之前放宽窗口下限。
    /// 不处理 WM_NCHITTEST / 不做 PointToScreen, 避免重入 WPF 布局(旧的贴边把手钩子已因此移除)。
    /// </summary>
    private void HookNonClientResize()
    {
        if (_closing || _nonClientResizeHookSource != null) return;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var src = HwndSource.FromHwnd(hwnd);
            if (src == null) return;
            src.AddHook(NonClientResizeHook);
            _nonClientResizeHookSource = src;
        }
        catch { /* 挂不上只影响同一次拖动的下限, 不影响功能 */ }
    }

    private IntPtr NonClientResizeHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmNcLButtonDown && !_closing)
            RelaxMinWidthForEdgeResize(wParam.ToInt32() & 0xFFFF);
        return IntPtr.Zero;
    }

    private HwndSource? _nonClientResizeHookSource;

}

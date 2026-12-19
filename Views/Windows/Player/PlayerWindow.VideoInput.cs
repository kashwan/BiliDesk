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

/// <summary>
/// ★ 2026-12-06 由 <c>PlayerWindow.Danmaku.cs</c> 拆出（纯移动、零逻辑改动）。本文件：视频区鼠标交互：边缘缩放、右键菜单、控制条自动隐藏。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    // ------------------------------------------------------------ 视频区边缘缩放

    /// <summary>缩放带宽度(DIP), 与 XAML 里 WindowChrome 的 ResizeBorderThickness=6 一致</summary>
    private const double ResizeEdgeDip = 6;

    private const int WmNcLButtonDown = 0x00A1;

    // Win32 的 HT*(10~17), 给 DefWindowProc 判定缩放方向
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;

    /// <summary>
    /// 视频区按下左键时先走这里: 指针在缩放带里就发起系统缩放并返回 true,
    /// 调用方要吞掉这次按下 —— 它是"拖边缘", 不能顺带当成视频区手势(播放/暂停等)。
    ///
    /// 视频区把窗口的左/右/下边缘盖住了, WindowChrome 的缩放边框够不着, 这里手动补上"拖边缘改大小"。
    ///
    /// ★ 根因(2026-10-05 修"铺满窗口时窗口边缘无法拖动缩放"):
    ///   窗口是 WindowStyle=None + WindowChrome(ResizeBorderThickness=6), 那 6px 缩放带的
    ///   命中测试发生在 **PlayerWindow** 的窗口过程上。而视频区被 LibVLC 的两层 HWND 盖着:
    ///   ① VideoView 的原生视频子窗口; ② VideoView 的 ForegroundWindow(弹幕/控制栏所在的
    ///   透明浮动顶层窗口, 见 DetachVideoOverlay 的说明)。鼠标压在这两层上时消息根本到不了
    ///   PlayerWindow, 缩放带形同虚设 —— 平时只有右侧信息栏那一边是纯 WPF 还能拖, 「铺满窗口」
    ///   把信息栏收掉后右边缘也被视频区盖住, 于是"整个窗口边缘都拖不动"。
    ///
    /// ★ 修法: 视频区左键按下时, 指针落在哪条缩放带就替系统发起哪个方向的缩放 ——
    ///   ReleaseCapture() 之后**直接调 DefWindowProc**(WM_NCLBUTTONDOWN + 对应 HT*)。
    ///   ★★ 必须"直接调 DefWindowProc", 不要改成 SendMessage 把消息发回主窗口:
    ///   实测(真窗口探针 .probes/bd-probe-edgeresize, 2026-10-05)合成的 WM_NCLBUTTONDOWN
    ///   会被 WPF/WindowChrome 的消息链吃掉, 根本走不到 DefWindowProc, 表现是"点了毫无反应";
    ///   直接调则与原生拖边缘完全同一条路(ENTER → SIZING… → EXITSIZE, FluentWindow 里
    ///   CardWall.NotifyModalResize 照常收到)。实测拖 120px: 窗口宽 1000 → 1120。
    /// </summary>
    private bool TryBeginEdgeResize()
    {
        if (_closing) return false;
        // 全屏/最大化时没有"改窗口大小"这回事, 交给原有手势
        if (_isFullscreen || WindowState != WindowState.Normal) return false;

        var ht = HitTestResizeEdge();
        if (ht == 0) return false;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return false;

        // ★★ 必须在进入原生缩放循环**之前**放宽窗口下限: 循环会在第一次 WM_GETMINMAXINFO 时
        //   把 min track 缓存住(见 RelaxMinWidthForEdgeResize 的真机实测), 事后再改 MinWidth 无效。
        RelaxMinWidthForEdgeResize(ht);

        // 手势状态全部作废: 缩放循环会把松开事件吃掉, 挂起的长按/单击不能再触发
        _singleClickTimer?.Stop();
        _longPressTimer?.Stop();
        _suppressSingleClick = true;

        // 先放掉 WPF 持有的鼠标捕获, 否则模态缩放循环拿不到鼠标
        ReleaseCapture();
        // ★ 2026-11-03: 拖边缘不再由 WPF 压黑遮罩 —— 白闪改由原生宿主窗口治理
        //   (VideoBackdropInterop.EnsureLetterboxVideoHost)。这里直接把"按在缩放带上"
        //   交给 DefWindowProc 进入系统模态缩放循环即可, 不再需要 ENTER/EXIT 的消息钩子。
        // 直接把"按在缩放带上"交给 DefWindowProc: 它进入系统模态缩放循环, 松开鼠标才返回
        DefWindowProc(hwnd, WmNcLButtonDown, (IntPtr)ht, IntPtr.Zero);
        return true;
    }

    /// <summary>
    /// 指针现在落在窗口四边/四角的哪条缩放带上, 返回 HT*(0 = 不在缩放带)。
    /// 用 Win32 的屏幕物理像素(GetCursorPos + GetWindowRect)而不是 WPF 坐标:
    /// 要判定的是**窗口**的边缘, 而事件来自另一层浮动窗口, 坐标原点/DPI 换算都不好拿。
    /// </summary>
    private int HitTestResizeEdge()
    {
        if (!GetCursorPos(out var pt)) return 0;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return 0;

        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var border = Math.Max(2, (int)Math.Ceiling(ResizeEdgeDip * scale));

        // ★ 必须先确认光标**落在窗口里**。下面的判据全是"离某条边多远 < border",
        //   而"远在窗口外"的坐标同样满足它(比如窗口在 y=100, 光标在 y=0 ⇒ top=true)
        //   ⇒ 不先框住范围的话, 光标移到窗口外也会被判成"在缩放带上"。
        //   实测踩到: 光标停在屏幕最顶端(y=0)时, 这个函数返回了非 0,
        //   于是视频区右键被当成"点在缩放带"而整个吞掉。
        if (pt.X < r.Left || pt.X > r.Right || pt.Y < r.Top || pt.Y > r.Bottom) return 0;

        var left = pt.X - r.Left < border;
        var right = r.Right - pt.X <= border;
        var top = pt.Y - r.Top < border;
        var bottom = r.Bottom - pt.Y <= border;

        if (top && left) return HtTopLeft;
        if (top && right) return HtTopRight;
        if (bottom && left) return HtBottomLeft;
        if (bottom && right) return HtBottomRight;
        if (left) return HtLeft;
        if (right) return HtRight;
        if (top) return HtTop;
        if (bottom) return HtBottom;
        return 0;
    }

    /// <summary>
    /// 鼠标在视频区移动时, 落在缩放带上就把指针换成对应的方向箭头 ——
    /// 原生缩放带会自动换指针, 但这里事件在浮动窗口里, 不给反馈就没人知道边缘能拖。
    /// (不在缩放带要换回普通箭头: 从边缘移回来时得变回去。)
    /// </summary>
    private void UpdateVideoAreaResizeCursor()
    {
        if (_closing || VideoAreaRoot == null) return;
        if (_isFullscreen || WindowState != WindowState.Normal) return;

        var ht = HitTestResizeEdge();

        // 小窗上边缘拖动带: 左右边缘与左右上角仍属于缩放带, 指针要显示对应的缩放箭头;
        // 其余上边缘区域是"按住移动窗口", 显示移动十字(见 OnVideoAreaMouseLeftDown)。
        if (_isMiniWindow && MiniWindowDragEdge != null)
        {
            MiniWindowDragEdge.Cursor = ht switch
            {
                HtLeft or HtRight => Cursors.SizeWE,
                HtTopLeft or HtBottomRight => Cursors.SizeNWSE,
                HtTopRight or HtBottomLeft => Cursors.SizeNESW,
                _ => Cursors.SizeAll,
            };
        }

        VideoAreaRoot.Cursor = ht switch
        {
            HtLeft or HtRight => Cursors.SizeWE,
            HtTop or HtBottom => Cursors.SizeNS,
            HtTopLeft or HtBottomRight => Cursors.SizeNWSE,
            HtTopRight or HtBottomLeft => Cursors.SizeNESW,
            _ => Cursors.Arrow,
        };
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint pt);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    // ------------------------------------------------------------ 视频区手势

    /// <summary>
    /// 视频区左键按下。
    /// 手势优先级: 双击(全屏) > 长按(2x 快进) > 单击(播放/暂停)。
    ///
    /// WPF 的 ClickCount 在 Down 阶段就已经是 2, 但 Up 阶段同样是 2,
    /// 所以"双击"必须在 Down 里判定并置抑制标记, 让后面两次 Up 都不再排队单击动作。
    /// </summary>
    private void OnVideoAreaMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        // 小窗的上边缘是它的"标题栏"(2026-11-28): 按住即拖动窗口。
        // ★ 必须排在 TryBeginEdgeResize 之前 —— 否则最上面 6px 会先被判成"拖上边缘改大小"。
        // ★ 左上/右上角与左右边缘仍让给缩放(用户反馈角上拖不动大小): 只有上边缘中部才是拖动区,
        //   压在缩放带上的按下会落到下面 TryBeginEdgeResize 去。
        if (IsPointerOnMiniDragEdge)
        {
            var ht = HitTestResizeEdge();
            if (ht is not (HtLeft or HtRight or HtTopLeft or HtTopRight))
            {
                e.Handled = true;
                // 上一次单击的延迟播放/暂停与长按计时都要作废: 否则在 220ms 内接着按上边缘拖动,
                // 那颗单击定时器会在拖动途中把视频暂停掉(与 TryBeginEdgeResize 的收尾同理)。
                _singleClickTimer?.Stop();
                _longPressTimer?.Stop();
                StopActivationClickCompensation();
                BeginMiniWindowDrag();
                return;
            }
        }
        // 落在窗口边缘缩放带里的按下是"拖边缘改大小", 不算视频区手势(见 TryBeginEdgeResize)
        if (TryBeginEdgeResize()) { e.Handled = true; return; }
        if (_engine == null) return;
        // 点视频区会把焦点交给那层浮动覆盖窗口/原生视频窗口, 顺手把键盘焦点收回 WPF 树
        RestoreKeyboardFocus();
        // 点击控制栏(播放/清晰度/弹幕区域等)不作为视频区手势, 否则会误触发"单击暂停"
        if (ControlBar != null && ControlBar.IsMouseOver) return;
        // 小窗的窗口控件上的按下同理(上边缘拖动带 / 还原 / 关闭各有各的处理,
        // 见 PlayerWindow.MiniWindow.cs)
        if (IsPointerOnMiniChrome) return;
        // 空降提示条上的按下属于它自己的按钮(「撤回」), 不是视频区手势。
        // ★ 不能 e.Handled = true: Button 的 Click 要靠这次 Down/Up 配对触发。
        // ★ 不起步(_videoGestureActive = false)后, 冒上来的那个 Up 会被当成“没有配对 Down”
        //   的弹层余波丢掉 —— 用户点「撤回」就不会顺带把视频暂停掉。
        if (SkipNoticeBorder != null && SkipNoticeBorder.IsMouseOver)
        {
            _videoGestureActive = false;
            return;
        }
        // ★ 弹层开着 ⇒ 这次按下属于浮层, 视频区手势**不起步**。
        //   这是整套防护的地基(见 _videoGestureActive 的说明): 不起步, 随后漏进来的
        //   那个孤立 Up 才会因为"没有配对 Down"而被丢掉。
        if (AnyPlayerPopupOpen) { _videoGestureActive = false; return; }
        // ★★ 播完页可见时, 这一下默认属于页面内容(推荐卡 / 动作按钮 / 滚动条), 不是视频区手势。
        //   必须不起步 ⇒ Up 时被当成"没有配对 Down"丢掉, 不会顺带触发
        //   "单击 = 重播"(用户点一张推荐卡却原地重播, 是这个页面最容易踩的坑)。
        //   ★ 不能 e.Handled = true: 按钮的 Click 要靠这次 Down/Up 配对, 吞掉就点不动了。
        //   ★★★ 2026-12-06 用户反馈「播完页双击无法进出全屏」: 播完页也要保留"双击 = 全屏切换"。
        //     只消费双击本身(不启动单击/长按), 并且只在**页面空白处**生效 —— 落在推荐卡/按钮上的
        //     双击仍原样交给按钮(第一下点击多半已经把用户带到新视频了, 不该再顺手切一次全屏)。
        if (_endPageVisible)
        {
            _videoGestureActive = false;
            _suppressSingleClick = false;
            if (e.ClickCount >= 2 && !IsEndPageInteractiveHit(e.OriginalSource as DependencyObject))
            {
                _suppressSingleClick = true;
                _singleClickTimer?.Stop();
                _longPressTimer?.Stop();
                _longPressFired = false;
                ToggleFullscreen();
                e.Handled = true;
            }
            return;
        }
        // ★★ 点在带「空降时间点」的弹幕上 ⇒ 直接跳到那个位置。
        //   必须排在正常手势起步之前 —— 否则这一次按下还会启动单击(暂停)/ 长按(快进),
        //   松手时视频先暂停再被 seek, 用户会看到"卡一下"。
        //   ★ 不起步(_videoGestureActive=false) ⇒ 随后的 Up 会被当成"弹层余波"丢掉,
        //     不会再多排一次播放/暂停。
        if (!_isLive && HitDanmakuTimestamp(e.GetPosition(VideoAreaRoot)) is { } jumpMs)
        {
            _videoGestureActive = false;
            _singleClickTimer?.Stop();
            _longPressTimer?.Stop();
            // ★★ 必须撕掉"激活点击补偿"(见 PlayerWindow.VideoArea.cs 的 OnOverlayActivated):
            //   从别的程序切回来时, 这一下点击会先激活覆盖层窗口 —— 补偿计时器已经起跑,
            //   40ms 后看到"左键已松开"就会补一次播放/暂停。
            //   激活也可能发生在我们这一句**之后**, 所以还要记时刻, 让补偿的两个入口都放行。
            _danmakuSeekHandledAt = Environment.TickCount64;
            StopActivationClickCompensation();
            e.Handled = true;
            SeekToTimestamp(jumpMs);
            return;
        }
        // 正常手势起步 ⇒ 撤掉"激活点击补偿"(见 PlayerWindow.VideoArea.cs 的 OnOverlayActivated)
        StopActivationClickCompensation();
        // 记下"这一下是我起的" —— Up 里靠它识别弹层余波
        _videoGestureActive = true;

        // 双击: 立即全屏, 取消所有挂起的单击/长按动作, 并抑制后续 Up 的单击排队
        if (e.ClickCount >= 2)
        {
            _suppressSingleClick = true;
            _videoGestureActive = false;   // 这一下已被双击消费, 不再等 Up 配对
            _singleClickTimer?.Stop();
            _longPressTimer?.Stop();
            _longPressFired = false;
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        // 单击: 启动长按计时器, 单击的"播放/暂停"在 MouseUp 时延迟触发
        _suppressSingleClick = false;
        _longPressFired = false;
        _longPressTimer?.Stop();
        // ★ 直播没有"快进"这回事(StartFastForward 内部也有 _isLive 闸门) —— 不要起这个计时器。
        //   否则按住 500ms 会弹一句"倍速播放中", 而直播画面纹丝不动, 纯误导
        //   (2026-11-20, issue #98: 直播间里只允许控制栏按钮暂停, 手势一律不对直播起作用)。
        if (!_isLive)
        {
            _longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _longPressTimer.Tick += (_, _) =>
            {
                _longPressTimer!.Stop();
                _longPressFired = true;
                // ★ 长按快进: 改倍速(SetRate)。为什么不用 seek 式、以及松手那点静音为何
                //   不值得用花招去治 —— 见 FastForwardRate 那段(含三个实测更糟的方案)。
                StartFastForward();
                // ★ 浮出提示(2026-10-13 用户要求): 长按快进是**无入口手势**,
                //   不提示的话用户只看到画面变快, 不知道发生了什么、也不知道松手会恢复。
                //   hold=true: 整个长按期间一直挂着, 松手时由 Up 那边换成"已恢复"并淡出。
                ShowSpeedHint("倍速播放中", hold: true);
                // 长按触发了, 不再触发单击
                _singleClickTimer?.Stop();
            };
            _longPressTimer.Start();
        }
    }

    /// <summary>视频区左键松开: 若是长按 → 恢复 1x; 否则延迟触发播放/暂停(给双击留窗口)</summary>
    private void OnVideoAreaMouseLeftUp(object sender, MouseButtonEventArgs e)
    {
        // ★★ 进度条拖动中(2026-11-20): 这次 Up 属于进度条, 必须原样放行。
        //   进度条捕获了鼠标, 而这里是**隧道**阶段的祖先 —— 比 Slider 自己的
        //   PreviewMouseLeftButtonUp 先跑。用户把指针拖出控制栏再松手时,
        //   ControlBar.IsMouseOver 已经是 false, 下面那句"没有配对 Down 的 Up"会把这次
        //   Up 当成弹层余波吞掉(Handled=true) ⇒ 进度条收不到松手 ⇒ _isSeeking 永远为真
        //   (进度条不再回写、控制栏不再自动隐藏)。所以这里必须先让路。
        if (_isSeeking) return;
        // ★★ 播完页可见时, 这次 Up 属于页面内容(按钮的 Click 靠 Down/Up 配对触发)。
        //   必须**不设 Handled** 直接放行: 下面那句"没有配对 Down 的 Up 一律吞掉"会把
        //   Handled 置 true, 而这是隧道阶段 —— 冒泡的 MouseLeftButtonUp 被抑制后,
        //   推荐卡/重播/点赞全部点不动(整页变成死的)。Down 那边已经不起步, 这里不必再管。
        if (_endPageVisible) return;
        // 与 Down 对称: 控制栏上的点击不触发单击暂停
        if (ControlBar != null && ControlBar.IsMouseOver) return;
        // ★ 与 Down 对称: 小窗控件上的松开要原样放给它的按钮(Button 的 Click 靠这一次 Up 触发),
        //   在这里被当成"弹层余波"吞掉的话, 「还原」「关闭」就成了按不动的摆设。
        if (IsPointerOnMiniChrome) return;
        // ★ 与 Down 对称: 空降提示条上的松开也要原样放行(否则按钮收不到 Up = 点不动)。
        //   必须排在下面那句“没有配对 Down 的 Up 一律吞掉”**之前**。
        if (SkipNoticeBorder != null && SkipNoticeBorder.IsMouseOver) return;
        // ★★ 弹层余波(2026-10-13 第三轮修正, 前两轮都没修对):
        //   关闭清晰度/弹幕弹层那一次点击, Down 被弹层 HWND 吃掉, 只有 Up 漏进视频区。
        //   实测它到达时 IsOpen 已 false、Mouse.LeftButton 已 Released、Closed 还没来
        //   —— 三个"当前状态"信号全不可用(完整时间戳见 _videoGestureActive 的说明)。
        //   唯一可靠判据: **没有配对 Down 的 Up**。视频区手势由 Down 起步,
        //   没起步就来的 Up 必然是浮层漏过来的, 直接丢。
        //   不丢的后果有两个: 排一个"单击暂停"(收起列表视频自己暂停了);
        //   万一 Down 也漏进来, 长按计时器 500ms 后 SetRate(2.0) 无故快进。
        if (!_videoGestureActive) { e.Handled = true; return; }
        _videoGestureActive = false;

        _longPressTimer?.Stop();

        // 双击已被 Down 处理过(全屏), 这里直接吞掉, 绝不能再排一次播放/暂停
        if (_suppressSingleClick)
        {
            _suppressSingleClick = false;
            e.Handled = true;
            return;
        }

        // 长按结束: 恢复按下前的速率
        if (_longPressFired)
        {
            _longPressFired = false;
            // 恢复速率。★ 恢复到**按下前那个速率**(见 _rateBeforeFastForward), 不是写死 1x ——
            //   用户可能先用倍速按钮设了 1.5x。
            //   控制栏那颗倍速指示由 StopFastForward 一并改回原值(2026-11-21), 这里不要重复写。
            StopFastForward();
            // ★ 提示收场: 亮一下再淡出 —— 手势有始有终,
            //   用户才知道刚才那阵快进是自己按出来的、现在结束了。
            ShowSpeedHint(RestoredSpeedText(), hold: false);
            e.Handled = true;
            return;
        }

        // 单击延迟触发: 等一个双击判定窗口再执行播放/暂停。
        // 若这期间来了第二次点击, Down 里的 ClickCount>=2 分支会置 _suppressSingleClick
        // 并停掉本定时器, 因此双击不会同时触发暂停。
        _singleClickTimer?.Stop();
        _singleClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _singleClickTimer.Tick += (_, _) =>
        {
            _singleClickTimer!.Stop();
            if (_suppressSingleClick) return;
            // 直播: 点画面不切播放/暂停(只认控制栏按钮), 见 Keyboard.cs 里空格那条说明。
            if (_isLive) return;
            OnPlayPauseClick(this, new RoutedEventArgs());
        };
        _singleClickTimer.Start();
    }

    /// <summary>
    /// 视频区右键按下: 只记下"这一下是我起的", 真正的动作在 Up(切换铺满窗口)。
    ///
    /// ★★ 2026-11-03 修复"右键收起视频详情页会错误触发 2 倍速":
    ///   之前这里挂过一条 500ms 长按计时器, 右键按住稍久就会 StartFastForward。
    ///   但右键的既定语义是"铺满窗口 / 收起右侧详情栏", 用户点它时按住的时间并不固定 ——
    ///   于是一次正常的收起动作只要稍慢就会莫名变成 2 倍速。
    ///   ⇒ 右键**不再参与**长按快进; 长按快进只保留在左键上(见 OnVideoAreaMouseLeftDown)。
    ///   两条手势的状态与计时器也因此彻底分开, 不再互相复位/抢用。
    /// ★ 与左键 Down 同款的成对判定(弹层余波防护)在这里照抄:
    ///   没有配对 Down 的 Up 一律丢弃, 这是唯一可靠的判据(见 AnyPlayerPopupOpen)。
    /// </summary>
    private void OnVideoAreaMouseRightDown(object sender, MouseButtonEventArgs e)
    {
        // ★ 落在窗口边缘缩放带里就**不要**当成视频区手势, 但**也不能**调 TryBeginEdgeResize():
        //   它内部发的是 `WM_NCLBUTTONDOWN`(**左键**消息), 用右键去调等于"假装用户按了左键拖边框",
        //   会让系统进入模态缩放循环 —— 而那个循环等的是左键松开, 右键根本不会给它。
        //   ⇒ 这里只判断"在不在缩放带", 在就放行(交给窗口默认行为), 不启动任何东西。
        if (IsOnResizeEdge()) return;
        if (_engine == null) return;
        RestoreKeyboardFocus();
        // 控制栏上的右键不算视频区手势(与左键同款理由)
        if (ControlBar != null && ControlBar.IsMouseOver) return;
        if (IsPointerOnMiniChrome) return;
        // 播完页可见: 右键不该切"铺满窗口"(页面内容占满整个视频区, 那个开关在此时无意义)。
        // ★ 必须显式清 _rightGestureActive 并**不设 Handled**: 与 Down 侧其它早退分支一致,
        //   这次按下不算视频区手势, 后续那个 Up 会因为"没有配对 Down"被丢掉(不会误切铺满)。
        if (_endPageVisible) { _rightGestureActive = false; return; }
        // 弹层开着 ⇒ 这一下属于浮层, 不起步(地基, 见方法说明)
        if (AnyPlayerPopupOpen) { _rightGestureActive = false; return; }
        _rightGestureActive = true;
        e.Handled = true;   // 别让它冒泡成系统菜单
    }

    /// <summary>指针是否落在窗口边缘的缩放带上(只判断, 不启动缩放 —— 见 OnVideoAreaMouseRightDown)。</summary>
    private bool IsOnResizeEdge()
    {
        if (_isFullscreen || WindowState != WindowState.Normal) return false;
        return HitTestResizeEdge() != 0;
    }

    /// <summary>
    /// 视频区右键抬起: 切「铺满窗口 / 还原」(收起或展开右侧详情栏)。
    /// 没有配对 Down 的 Up 一律丢弃(那是弹层余波, 见 Down 的说明)。
    ///
    /// ★ 右键**不参与**长按快进(2026-11-03), 见 <see cref="OnVideoAreaMouseRightDown"/>。
    ///   所以这里不再检查 _longPressFired, 也不会误碰左键那条快进链。
    /// </summary>
    private void OnVideoAreaMouseRightUp(object sender, MouseButtonEventArgs e)
    {
        if (!_rightGestureActive) { e.Handled = true; return; }
        _rightGestureActive = false;
        if (_closing) return;
        // 播完页可见: 右键不切"铺满窗口"(与 Down 对称; 见 OnVideoAreaMouseRightDown)。
        if (_endPageVisible) return;
        // 走**同一个开关**(与顶栏按钮共享 _isFillWindow, 不复制逻辑)
        ToggleFillWindow();
        e.Handled = true;
    }

    /// <summary>鼠标离开视频区: 兜底, 防止按住时鼠标移出导致状态卡住</summary>
    private void OnVideoAreaMouseLeave(object sender, MouseEventArgs e)
    {
        _longPressTimer?.Stop();
        _singleClickTimer?.Stop();
        _suppressSingleClick = false;
        // ★ 手势状态一并复位: 鼠标移出去了, 这一次按下就不再属于视频区,
        //   之后即使漏一个 Up 进来也会因为"没有配对 Down"被正确丢掉。
        _videoGestureActive = false;
        // 激活点击补偿也一并撤掉: 指针已经离开视频区, 这一下不再属于它
        StopActivationClickCompensation();
        // 右键那一路同样复位: 按下后拖到视频区外再松手, Up 不会再来 ——
        // 不复位的话下一次孤立的 Up 会被误当成"配对成功"而切一次铺满。
        _rightGestureActive = false;
        if (_longPressFired)
        {
            _longPressFired = false;
            // 同 Up 那条路: 恢复按下前的速率(见 _rateBeforeFastForward)
            StopFastForward();
            // ★ 兜底路径也要收掉提示: 鼠标移出时 Up 不会再来了,
            //   不在这里收的话提示会一直挂在屏幕上(用户报过同类"提示不消失")。
            ShowSpeedHint(RestoredSpeedText(), hold: false);
        }
        // 兜底: 万一手势态已经乱了(比如 _longPressFired 被别处清掉), 快进态也不能留着。
        // ★ 用 CancelFastForward 时先判 _isFastForwarding: 上面那条分支刚播过「已恢复」,
        //   无条件收浮层会把那条收场提示立刻掐掉。
        if (_isFastForwarding) CancelFastForward();
        // 离开视频区: 播放中直接藏(倒计时都不用等), 暂停时保持常显
        if (ShouldHideControls()) HideControls();
    }

    // ------------------------------------------------------------ 控制栏自动隐藏

    /// <summary>控制栏从有鼠标活动到自动隐藏的等待时长</summary>
    private static readonly TimeSpan ControlsHideDelay = TimeSpan.FromMilliseconds(2400);
    private DispatcherTimer? _controlsHideTimer;
    private bool _controlsHidden;

    /// <summary>
    /// 视频区有鼠标移动 → 立即显示控制栏并重置倒计时。
    /// ControlBar 就挂在这个视频区 Grid 里(同一个 ForegroundWindow 浮层), 所以鼠标压在
    /// 控制栏上时 MouseMove 也会一路冒泡到这里 —— 不会被自己藏掉。
    /// </summary>
    private void OnVideoAreaMouseMove(object sender, MouseEventArgs e)
    {
        if (_controlsHidden) ShowControls();
        if (ShouldHideControls()) StartControlsHideCountdown();
        else _controlsHideTimer?.Stop();
        // 靠近窗口边缘时把指针换成缩放箭头(见 UpdateVideoAreaResizeCursor)
        UpdateVideoAreaResizeCursor();
        // 悬停在带空降时间点的弹幕上时换成手型(见 UpdateDanmakuTimestampCursor)
        UpdateDanmakuTimestampCursor(e.GetPosition(VideoAreaRoot));
    }

    /// <summary>
    /// 播完页上这次点击是否落在可交互控件上(推荐卡 / 动作按钮 / 滚动条)。
    /// ★ 只给「双击切全屏」做判据: 落在按钮上的双击属于按钮自己 —— 否则用户双击一张推荐卡
    ///   会在"跳到新视频"的同时切一次全屏(第一下点击多半已经触发跳转了)。
    /// </summary>
    private static bool IsEndPageInteractiveHit(DependencyObject? source)
    {
        if (source == null) return false;
        if (VisualTreeUtil.FindAncestor<ButtonBase>(source) != null) return true;
        if (VisualTreeUtil.FindAncestor<ScrollBar>(source) != null) return true;
        return false;
    }

    /// <summary>现在是否处于"应该隐藏控制栏"的状态: 播放中 / 播完页静止后自动隐藏。</summary>
    private bool ShouldHideControls()
    {
        if (_closing || _engine == null) return false;
        // ★ 播完页不在播放, 但控制栏是用户自己唤出来的, 必须能在鼠标静止后自动收起 ——
        //   否则它会一直压在页面底部(这正是以前在这里加"播完页禁止唤出"的原因, 治标不治本)。
        //   其它非播放态(暂停 / 未起播)保持常显: 用户多半正要操作。
        if (!_engine.IsPlaying && !_endPageVisible) return false;
        if (QualityPopup != null && QualityPopup.IsOpen) return false;
        if (DanmakuAreaPopup != null && DanmakuAreaPopup.IsOpen) return false;
        if (SpeedPopup != null && SpeedPopup.IsOpen) return false;
        if (SubtitlePopup != null && SubtitlePopup.IsOpen) return false;   // 字幕弹层开着别藏(2026-11-15)
        if (IsDanmakuSendPanelOpen) return false; // 正在发弹幕别把入口/面板藏了
        if (ChapterPopup != null && ChapterPopup.IsOpen) return false;     // 章节弹层同理(2026-11-21)
        if (_isSeeking) return false;                       // 拖进度条时别藏
        if (ControlBar.IsMouseOver) return false;           // 鼠标停在控制栏上(即使不动)也别藏
        if (LoadingOverlay != null && LoadingOverlay.Visibility == Visibility.Visible) return false;
        return true;
    }

    private void StartControlsHideCountdown()
    {
        if (!ShouldHideControls()) { _controlsHideTimer?.Stop(); return; }
        if (_controlsHideTimer == null)
        {
            _controlsHideTimer = new DispatcherTimer { Interval = ControlsHideDelay };
            _controlsHideTimer.Tick += (_, _) =>
            {
                _controlsHideTimer.Stop();
                // Tick 时状态可能已变(暂停/弹层开了): 不满足就再等下一轮鼠标活动
                if (ShouldHideControls()) HideControls();
            };
        }
        _controlsHideTimer.Stop();
        _controlsHideTimer.Start();
    }

    private void HideControls()
    {
        if (_controlsHidden || _closing) return;
        _controlsHidden = true;
        _controlsHideTimer?.Stop();
        ControlBar.IsHitTestVisible = false;   // 隐形时不能再吃视频区的点击/滚轮
        // ★ 播完页上必须保留箭头: 整页都是可点内容, 把指针设成 None 等于"摸黑点卡片"。
        //   (ShowEndPage 也是把光标设成 Arrow; 这里不特判会在自动收起那一刻把指针藏掉。)
        VideoAreaRoot.Cursor = _endPageVisible
            ? System.Windows.Input.Cursors.Arrow
            : System.Windows.Input.Cursors.None;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0,
            TimeSpan.FromMilliseconds(180))
        { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop };
        ControlBar.BeginAnimation(OpacityProperty, fade);
        ControlBar.Opacity = 0;

        // 2026-11-14(重绘): 淡出的同时向下沉 8px —— 像"滑走"而不是原地变透明, 观感更连贯。
        // ★ FillBehavior.Stop: 动画一结束 Y 就回到基准值 0 —— 此刻已经全透明, 看不出跳回。
        if (ControlBarShift != null)
        {
            var down = new System.Windows.Media.Animation.DoubleAnimation(0, 8,
                TimeSpan.FromMilliseconds(180))
            { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop };
            ControlBarShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, down);
        }

        // 底部进度线: 控制栏淡出下沉的同时淡入。播完页/聆听态由状态判据挡住。
        RefreshMiniProgressVisibility(animate: true);
    }

    private void ShowControls()
    {
        _controlsHideTimer?.Stop();
        if (!_controlsHidden)
        {
            // 没藏着也要确保可见(动画/其它路径可能把透明度留成中间值)
            if (ControlBar.Opacity < 1) { ControlBar.BeginAnimation(OpacityProperty, null); ControlBar.Opacity = 1; }
            ControlBar.IsHitTestVisible = true;
            VideoAreaRoot.Cursor = System.Windows.Input.Cursors.Arrow;
            // 没在隐藏态也收一下底部进度(例如刚退出聆听).
            RefreshMiniProgressVisibility(animate: true);
            return;
        }
        _controlsHidden = false;
        VideoAreaRoot.Cursor = System.Windows.Input.Cursors.Arrow;
        ControlBar.BeginAnimation(OpacityProperty, null);
        ControlBar.Opacity = 1;
        ControlBar.IsHitTestVisible = true;

        // 从下方 8px 处滑回原位(与 HideControls 的下沉对称)
        if (ControlBarShift != null)
        {
            ControlBarShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
            ControlBarShift.Y = 0;
            var up = new System.Windows.Media.Animation.DoubleAnimation(8, 0,
                TimeSpan.FromMilliseconds(180))
            {
                FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            ControlBarShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, up);
        }

        // 控制栏回来, 底部进度线让位: 淡出后 Collapsed。
        RefreshMiniProgressVisibility(animate: true);
    }

}

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace BiliDesk.Views;

/// <summary>
/// 窄窗自适应(从上游 LibVLC 版移植到 mpv HWND 架构):
///   ① 信息栏自动收起: 拖边缘缩到常规下限(840)时收掉右侧信息栏, 窗口才可继续缩到 320;
///      宽度回到 920 时自动恢复(80 DIP 迟滞)。
///   ② 顶栏降级: 窗口宽度 <480 收「听视频」, <400 再收「上/下一条 + 铺满窗口」。
///   ③ 控制栏分级: 按视频区宽度 <520 / <450 / <350 逐级收起次要项。
///
/// 只改 Visibility / MinWidth / 窗口最小尺寸, 不碰 mpv 播放链路, 也不操作 LibVLC 覆盖层。
/// mpv 的 HwndHost 与覆盖层位置由 PlayerVideoView 随 Owner.SizeChanged 自行同步。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    // ------------------------------------------------------------ ① 信息栏自动收起

    /// <summary>
    /// 信息栏是否因窗口太窄而自动收起。它是窗口宽度的结果, 不是用户开关;
    /// 换片必须保持, 因此登记在 PersistentFields。
    /// </summary>
    private bool _isInfoAutoCollapsed;

    private bool _responsiveQueued;
    private double _queuedWidth;
    private bool _queuedWidthShrinking;

    /// <summary>
    /// 把窄窗自适应合到布局之后执行。SizeChanged 阶段同步改 MinWidth/列宽/可见性会
    /// 触发窗口 SetWindowPos → 再次 SizeChanged, 在拖拽/退出小窗/全屏的组合下形成重排循环。
    /// </summary>
    private void QueueResponsiveRefresh(double width, bool widthShrinking)
    {
        _queuedWidth = width;
        _queuedWidthShrinking |= widthShrinking;
        if (_responsiveQueued) return;
        _responsiveQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _responsiveQueued = false;
            if (_closing) return;
            var w = _queuedWidth;
            var shrink = _queuedWidthShrinking;
            _queuedWidthShrinking = false;
            RefreshInfoPanelAutoCollapse(w, shrink);
            ApplyTopBarCompaction(w);
        }));
    }

    /// <summary>拖窄到常规下限即收栏。+4 是给 WM_GETMINMAXINFO 的物理像素取整留的余量。</summary>
    private static double InfoAutoCollapseDragWidth => NormalWindowMinWidth + 4;

    /// <summary>宽度回到这里才恢复信息栏(80 DIP 迟滞, 避免在触发点附近反复收放)。</summary>
    private static double InfoAutoCollapseRestoreWidth => NormalWindowMinWidth + 80;

    /// <summary>非拖拽路径的收栏阈值: 严格低于常规下限, 不含下限本身。</summary>
    private static double InfoAutoCollapseIdleWidth => NormalWindowMinWidth - 4;

    // ------------------------------------------------------------ 拖边缘时临时放低窗口下限

    private bool _edgeResizeMinWidthRelaxed;

    /// <summary>
    /// 拖边缘缩放启动之前把窗口下限临时放宽到 320, 让"拖到 840 自动收起信息栏"之后
    /// 能在同一次拖动里继续缩小。Windows 的 modal sizing 循环会在第一次 WM_GETMINMAXINFO
    /// 缓存 min track, 之后再改 MinWidth 无效。
    /// </summary>
    private void RelaxMinWidthForEdgeResize(int hitTest)
    {
        if (_closing || !IsLoaded) return;
        if (hitTest is not (HtLeft or HtRight or HtTopLeft or HtTopRight or HtBottomLeft or HtBottomRight))
            return;
        if (_isFullscreen || _isFillWindow || _isMiniWindow || _isInfoExpand) return;
        if (WindowState != WindowState.Normal) return;
        if (MinWidth <= FillWindowMinWidth + 0.5) return;
        MinWidth = FillWindowMinWidth;
        _edgeResizeMinWidthRelaxed = true;
    }

    /// <summary>
    /// 按窗口宽度重算信息栏自动收起状态。
    /// <paramref name="widthShrinking"/> 必须来自 SizeChangedEventArgs.WidthChanged:
    /// 只拖高度不能被当成想缩窄。
    /// </summary>
    private void RefreshInfoPanelAutoCollapse(double width, bool widthShrinking)
    {
        if (_closing) return;
        if (_isFullscreen || _isFillWindow || _isMiniWindow || _isInfoExpand) return;
        if (width <= 0) return;

        // 只有"宽度确实变小 + 正在拖系统边缘 + 已贴到常规下限"三个条件同时成立,
        // 才把 840 宽的窗口继续放开到 320。启动时被 MinWidth 夹回 840、只拉高度都不该收栏。
        var userShrinking = widthShrinking && _modalResizeInProgress;
        var collapse = _isInfoAutoCollapsed
            ? width < InfoAutoCollapseRestoreWidth
            : (userShrinking && width <= InfoAutoCollapseDragWidth) || width < InfoAutoCollapseIdleWidth;
        if (collapse == _isInfoAutoCollapsed) return;

        _isInfoAutoCollapsed = collapse;
        ApplyInfoPanelState();
    }

    // ------------------------------------------------------------ ② 顶栏降级

    /// <summary>
    /// 顶栏右列在窄窗里按宽度收起次要按钮。
    ///
    /// ★ 实测(2026-11-29): 右列常驻宽度 ≈397 DIP ——
    ///   听视频胶囊(内边距 18×2 + 图标 20 + 文案 ≈42 + 间距 9)约 107、四颗 34 图标按钮 136、
    ///   窗口按钮 3×46 + 左间距 8 = 146; 加上左右各 16 的窗口边距, 窄于约 430 就开始顶出右缘。
    /// ★ 2026-12-05 加了「窗口置顶」图钉(34), 右列变成 ≈431 —— 两个阈值同步 +34,
    ///   保持原来留给标题的那 ≈50 DIP(否则 480 宽时标题只剩十几像素、几乎只剩省略号)。
    /// ★ 让位顺序就是"从最不重要开始": 听视频 → 上/下一条(Alt+←/→ 仍然可用) →
    ///   铺满窗口(窗口窄到这个程度时信息栏必然已自动收起, 这颗按钮已是空操作)。
    ///   窗口按钮(最小化/最大化/关闭)与标题永不让位 —— 标题只会被省略号截断。
    ///   ★ 「小窗」「窗口置顶」也不让位: 它们是窗口级控件, 收起了就只剩快捷键一条路。
    /// </summary>
    private const double TopBarCompactWidth = 514;
    private const double TopBarTinyWidth = 434;

    private void ApplyTopBarCompaction(double width)
    {
        if (BtnListen == null || BtnPrevVideo == null || BtnNextVideo == null
            || BtnFillWindow == null) return;
        var compact = width > 0 && width < TopBarCompactWidth;
        var tiny = width > 0 && width < TopBarTinyWidth;
        // 「听视频」同时受窄窗和片源可用性影响, 统一在这里写 Visibility。
        BtnListen.Visibility = !compact && _listenUsable ? Visibility.Visible : Visibility.Collapsed;
        BtnPrevVideo.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        BtnNextVideo.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        BtnFillWindow.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------ ③ 窄视频区控制栏

    /// <summary>视频区窄于 520 时收起「弹幕区域 + 音量滑杆」。</summary>
    private const double CompactControlBarWidth = 520;

    /// <summary>视频区窄于 450 时再收起「倍速 + 清晰度 + 两条分隔线」。</summary>
    private const double TinyControlBarWidth = 450;

    /// <summary>视频区窄于 350 时收起整块音量热区; 音量仍可用键盘/系统音量。</summary>
    private const double MicroControlBarWidth = 350;

    private const double VolumeHoverAreaCompactMinWidth = 40;
    private const double VolumeHoverAreaNormalMinWidth = 72;

    private bool _controlBarWasMicro;
    private bool _controlBarWasCompact;

    private void OnVideoAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (BtnDanmakuArea == null || VolumeSlider == null) return;
        var width = e.NewSize.Width;
        ApplyControlBarTiers(width);
        // 播完页推荐网格按视频区宽度分档(4/3/2 列), 尺寸一变要重算(见 PlayerWindow.EndPage.cs)。
        QueueEndPageRelayout();
        // 字幕的字号/最大宽跟着视频区尺寸走(全屏/铺满/窄窗都要重算)(2026-11-15)
        ApplySubtitleStyle();
        SetChapterCompact(width > 0 && width < ChapterCompactWidth);
    }

    /// <summary>按视频区宽度把控制栏切到对应档位(窄窗逐级收起次要项)。</summary>
    private void ApplyControlBarTiers(double width)
    {
        if (BtnDanmakuArea == null || VolumeSlider == null) return;
        var compact = width > 0 && width < CompactControlBarWidth;
        var tiny = width > 0 && width < TinyControlBarWidth;
        var micro = width > 0 && width < MicroControlBarWidth;

        BtnDanmakuArea.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        VolumeSlider.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        if (compact && VolumeSliderHost != null && !_controlBarWasCompact)
        {
            VolumeSliderHost.BeginAnimation(FrameworkElement.WidthProperty, null);
            VolumeSliderHost.Width = 0;
            HideVolumePctHint();
        }
        if (VolumeHoverArea != null)
        {
            VolumeHoverArea.MinWidth = compact ? VolumeHoverAreaCompactMinWidth : VolumeHoverAreaNormalMinWidth;
            VolumeHoverArea.Visibility = micro ? Visibility.Collapsed : Visibility.Visible;
            if (micro && !_controlBarWasMicro)
            {
                AnimateVolumeHost(0);
                HideVolumePctHint();
            }
        }
        if (SpeedBtn != null) SpeedBtn.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        if (BtnQuality != null) BtnQuality.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        if (ControlBarSep1 != null) ControlBarSep1.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        if (ControlBarSep2 != null) ControlBarSep2.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        _controlBarWasCompact = compact;
        _controlBarWasMicro = micro;
    }
}

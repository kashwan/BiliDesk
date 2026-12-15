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
    /// 打开动态详情。
    /// ★ 遮罩挂在 MainWindow 根 Grid 上(而不是 FollowPage 里), 所以左侧导航栏也会一起变暗;
    ///   面板居中、底色恒不透明(亚克力下也读得清)。
    /// ★ source = 触发它的动态卡: 打开时把缩放原点放到卡片中心, 动画看起来就是"从卡片长出来";
    ///   关闭时从同一个原点缩回去。source 为 null(或卡片已被虚拟化回收)时退化为居中缩放。
    /// </summary>
    public void ShowDynamicDetail(DynamicItem item, bool focusComments, FrameworkElement? source = null)
    {
        if (item == null) return;

        _dynamicDetailOpen = true;
        var gen = ++_dynamicDetailAnimGen;

        DynamicDetailHost.SetItem(item, focusComments);

        // 先取消上一轮关闭动画, 并把视觉状态复位到"隐藏但可见"的起点
        StopDynamicDetailAnimations();
        DynamicDetailOverlay.Visibility = Visibility.Visible;
        DynamicDetailOverlay.Opacity = 0;
        DynamicDetailPanel.Opacity = 0;
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        DynamicDetailScale.ScaleX = 1;
        DynamicDetailScale.ScaleY = 1;

        // 等布局完成后才知道面板真实位置/尺寸, 才能把缩放原点算成卡片在面板里的相对坐标
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_dynamicDetailOpen || gen != _dynamicDetailAnimGen) return;

            _dynamicDetailOrigin = ComputeDynamicDetailOrigin(source);
            DynamicDetailPanel.RenderTransformOrigin = _dynamicDetailOrigin;
            DynamicDetailScale.ScaleX = 0.16;
            DynamicDetailScale.ScaleY = 0.16;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            DynamicDetailOverlay.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            DynamicDetailPanel.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
            var scale = new DoubleAnimation(0.16, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease };
            DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
            DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        }));
    }

    /// <summary>关闭动态详情。immediate=true 用于切页等打断场景(不播动画)。</summary>
    public void CloseDynamicDetail(bool immediate = false)
    {
        if (!_dynamicDetailOpen) return;
        _dynamicDetailOpen = false;
        var gen = ++_dynamicDetailAnimGen;

        if (immediate)
        {
            StopDynamicDetailAnimations();
            DynamicDetailOverlay.Visibility = Visibility.Collapsed;
            DynamicDetailOverlay.Opacity = 0;
            DynamicDetailPanel.Opacity = 1;
            DynamicDetailScale.ScaleX = 1;
            DynamicDetailScale.ScaleY = 1;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (gen != _dynamicDetailAnimGen || _dynamicDetailOpen) return;
            StopDynamicDetailAnimations();
            DynamicDetailOverlay.Visibility = Visibility.Collapsed;
            DynamicDetailOverlay.Opacity = 0;
            DynamicDetailPanel.Opacity = 1;   // 复位, 下次打开从 0 淡入
            DynamicDetailScale.ScaleX = 1;
            DynamicDetailScale.ScaleY = 1;
        };

        DynamicDetailOverlay.BeginAnimation(OpacityProperty, fade);
        DynamicDetailPanel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        var scale = new DoubleAnimation(1, 0.16, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private void StopDynamicDetailAnimations()
    {
        DynamicDetailOverlay.BeginAnimation(OpacityProperty, null);
        DynamicDetailPanel.BeginAnimation(OpacityProperty, null);
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    /// <summary>
    /// 计算"卡片中心"在详情面板内的相对坐标(RenderTransformOrigin)。
    /// ★ 用 RootGrid 当共同祖先: 卡片在 PageLayer 里、面板在根 Grid 上, 二者不是父子关系,
    ///   直接 TransformToAncestor(面板) 会抛异常。
    /// </summary>
    private Point ComputeDynamicDetailOrigin(FrameworkElement? source)
    {
        try
        {
            if (source == null || !source.IsLoaded) return new Point(0.5, 0.5);
            var panelW = DynamicDetailPanel.ActualWidth;
            var panelH = DynamicDetailPanel.ActualHeight;
            if (panelW <= 0 || panelH <= 0) return new Point(0.5, 0.5);

            var sourceCenter = source.TransformToAncestor(RootGrid)
                .Transform(new Point(source.ActualWidth / 2, source.ActualHeight / 2));
            var panelTopLeft = DynamicDetailPanel.TransformToAncestor(RootGrid)
                .Transform(new Point(0, 0));

            var ox = (sourceCenter.X - panelTopLeft.X) / panelW;
            var oy = (sourceCenter.Y - panelTopLeft.Y) / panelH;
            // 卡片在列表很左边/很下边时原点可能超出面板, 留一点余量即可, 不要拉得太夸张
            ox = Math.Clamp(ox, -0.4, 1.4);
            oy = Math.Clamp(oy, -0.4, 1.4);
            return new Point(ox, oy);
        }
        catch
        {
            return new Point(0.5, 0.5);
        }
    }

    private void OnDynamicDetailScrimClick(object sender, MouseButtonEventArgs e)
    {
        if (DynamicDetailPanel != null && DynamicDetailPanel.IsMouseOver) return;
        CloseDynamicDetail();
        e.Handled = true;
    }

    // ------------------------------------------------------------ 切换账号面板

    /// <summary>点遮罩空白处关闭。面板内部挂着另一个处理器, 会先把事件吃掉。</summary>
    private void OnAccountScrimClick(object sender, MouseButtonEventArgs e)
    {
        App.MainVm.AccountSwitch.Close();
        e.Handled = true;
    }

    private void OnAccountPanelClick(object sender, MouseButtonEventArgs e) => e.Handled = true;

    /// <summary>点某一行 = 切到那个账号(当前账号点一下等于关闭面板)。</summary>
    private void OnAccountRowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AccountItem item }) return;
        var vm = App.MainVm.AccountSwitch;
        if (item.IsCurrent) { vm.Close(); return; }
        if (vm.SwitchAccountCommand.CanExecute(item)) vm.SwitchAccountCommand.Execute(item);
    }

    /// <summary>行尾的小叉: 从这台电脑移除(VM 内部有确认 + 当前账号拦截)。</summary>
    private void OnRemoveAccountClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: AccountItem entry }) return;
        var vm = App.MainVm.AccountSwitch;
        if (vm.RemoveAccountCommand.CanExecute(entry)) vm.RemoveAccountCommand.Execute(entry);
    }

    private void OnDynamicDetailCloseClick(object sender, RoutedEventArgs e) => CloseDynamicDetail();

    private void OnDynamicDetailKeyDown(object sender, KeyEventArgs e)
    {
        // 设置页录制快捷键时, Esc 用于取消录制, 不能顺手把动态详情关掉
        if (ShortcutBox.IsAnyCapturing) return;
        if (e.Key != Key.Escape || !_dynamicDetailOpen) return;
        if (DynamicDetailHost.IsComposerOpen)
        {
            DynamicDetailHost.CloseComposer();
        }
        else
        {
            CloseDynamicDetail();
        }
        e.Handled = true;
    }
}

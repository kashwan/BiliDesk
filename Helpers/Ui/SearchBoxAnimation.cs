using System;
using System.Windows;
using System.Windows.Media.Animation;

namespace BiliDesk.Helpers;

/// <summary>搜索框开合宽度动画(SearchBox / TabSearchBox 共用)。</summary>
internal static class SearchBoxAnimation
{
    public static void AnimateWidth(FrameworkElement control, double to, int durationMs, Action? done = null)
    {
        var from = control.ActualWidth > 0 ? control.ActualWidth : control.Width;
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        anim.Completed += (_, _) =>
        {
            control.BeginAnimation(FrameworkElement.WidthProperty, null);
            control.Width = to;
            done?.Invoke();
        };
        control.BeginAnimation(FrameworkElement.WidthProperty, anim);
    }
}

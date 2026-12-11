using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BiliDesk.Helpers;

/// <summary>
/// 标签下划线的共享位移逻辑(位置与宽度一起动, 缓出)。
///
/// ★ 原来是三个页面各写一份(<c>UserCenterPage.MoveTabIndicator</c> /
///   <c>UserSpacePage.MoveTabIndicator</c> / <c>SubscriptionPage.UpdateTabIndicator</c>),
///   逐行同构: 实测标签坐标 → 读当前值 → 清动画 → 写基准值 → 从当前值动画到终点。
///   这三处改错任何一处, 症状都是"线先跳回旧位置再滑过来"或"线贴到标签左边缘"。
/// ★ 必须**先读当前值再清动画**: 清完动画, X/Width 会回落到上一次动画开始前的本地值,
///   新动画就从那里起步 —— 表现就是线先跳回旧位置再滑回来。
/// ★ 基准值直接设成终点 + <see cref="FillBehavior.Stop"/> ⇒ 动画结束自然停在终点,
///   不需要 Completed 回调; 连点时上一段动画的收尾也没机会把位置改回去。
/// </summary>
public static class TabIndicatorMotion
{
    /// <summary>下划线滑动时长(ms)。三个页面原本各写一个同名常量, 值都是 220。</summary>
    public const int DurationMs = 220;

    /// <summary>
    /// 把 <paramref name="indicator"/> 挪到 <paramref name="target"/> 下面。
    /// <paramref name="placed"/> 是页面的"已经摆过一次"状态 —— 首次只落位不播动画,
    /// 否则页面刚上屏就会看到线从左端滑过来。
    /// </summary>
    /// <param name="inset">左右各内缩的像素(与模板里的 Margin 对齐, 默认 0)。</param>
    public static void Move(
        FrameworkElement strip,
        FrameworkElement indicator,
        TranslateTransform shift,
        FrameworkElement? target,
        bool animate,
        ref bool placed,
        double inset = 0)
    {
        if (target == null || target.ActualWidth <= 0 || strip.ActualWidth <= 0)
        {
            // 布局还没量完: 不碰 placed —— 已经摆过的页面靠 SizeChanged 自愈(条件是 placed),
            // 把它改成 false 等于自愈路径也一起断了; 首次就没量完时 placed 本来就是 false。
            return;
        }

        var to = target.TranslatePoint(new Point(0, 0), strip).X + inset;
        var width = Math.Max(0, target.ActualWidth - inset * 2);

        // 起点取横条**当前**画面上的值: 动画没跑完就连点另一项时, 从半路接着滑。
        var fromX = shift.X;
        var fromWidth = indicator.ActualWidth > 0 ? indicator.ActualWidth : width;

        // 先清动画再写基准值: 残留的 HoldEnd 动画会让直接赋值不生效。
        shift.BeginAnimation(TranslateTransform.XProperty, null);
        indicator.BeginAnimation(FrameworkElement.WidthProperty, null);
        shift.X = to;
        indicator.Width = width;

        if (!animate || !placed)
        {
            placed = true;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(DurationMs));
        shift.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(fromX, to, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        indicator.BeginAnimation(FrameworkElement.WidthProperty,
            new DoubleAnimation(fromWidth, width, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        placed = true;
    }
}

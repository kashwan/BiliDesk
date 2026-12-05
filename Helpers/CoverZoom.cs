using System;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BiliDesk.Helpers;

/// <summary>封面悬停缩放(180ms, QuadraticEase)。卡片只负责持有 ScaleTransform。</summary>
internal static class CoverZoom
{
    public static void Animate(ScaleTransform? scale, double zoom)
    {
        if (scale == null) return;
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var ms = TimeSpan.FromMilliseconds(180);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(scale.ScaleX, zoom, ms) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(scale.ScaleY, zoom, ms) { EasingFunction = ease });
    }
}

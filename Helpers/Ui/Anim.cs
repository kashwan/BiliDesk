using System;
using System.Windows;
using System.Windows.Media.Animation;

namespace BiliDesk.Helpers;

/// <summary>
/// 关键帧与淡入的公共构造。
///
/// ★ 原来这里是两份**逐字复制**的私有静态方法(首页的 HomePage.Animation.cs 与 SearchPage),
///   连注释都一样, 只有淡入的签名各自长歪了一个(FadeIn(target, begin, dur) 与
///   Fade(target, from, to, begin, dur))。收成一份之后页面上只需
///   <c>using static BiliDesk.Helpers.Anim;</c>, 调用点一个字都不用改。
/// ★ 每次都新建动画实例: 同一个实例挂到两处会互相打断。
/// </summary>
public static class Anim
{
    /// <summary>一帧关键帧。给了缓动, 就作用在"上一帧 → 这一帧"这一段上。</summary>
    public static EasingDoubleKeyFrame K(int ms, double value, IEasingFunction? ease = null)
    {
        var frame = new EasingDoubleKeyFrame(value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)));
        if (ease != null) frame.EasingFunction = ease;
        return frame;
    }

    public static DoubleAnimationUsingKeyFrames Keys(params DoubleKeyFrame[] frames)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        foreach (var f in frames) anim.KeyFrames.Add(f);
        return anim;
    }

    /// <summary>把不透明度从 <paramref name="from"/> 淡到 <paramref name="to"/>。</summary>
    public static void Fade(UIElement target, double from, double to, int beginMs, int durationMs)
    {
        target.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(durationMs))
            {
                BeginTime = TimeSpan.FromMilliseconds(beginMs),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    /// <summary>从全透明淡入到 1(展开/入场动画的常见形状)。</summary>
    public static void FadeIn(UIElement target, int beginMs, int durationMs)
        => Fade(target, 0, 1, beginMs, durationMs);
}

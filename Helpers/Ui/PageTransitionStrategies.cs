using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BiliDesk.Helpers;

/// <summary>全应用唯一的切页参数(纯数据, 不依赖 WPF, 可直接单测)。</summary>
public sealed record PageTransitionProfile(int DurationMs, double EnterOffsetPx)
{
    public static PageTransitionProfile Claude { get; } = new(DurationMs: 170, EnterOffsetPx: 8);
}

/// <summary>
/// 入场位移的**整设备像素**量化(纯数学, 不依赖 WPF, 可直接单测)。
///
/// ## 为什么入场位移也要对齐
/// 上浮是 8px → 0 的缓动, 中间帧天然落在小数设备像素上。整棵子树这时还在透明度图层里
/// (见 <see cref="EntryEffects"/>), 图层会被非整数偏移重采样 —— 用户看到的就是
/// "切页/刷新后文字发虚零点几秒, 之后自己变清楚"。
/// 把每帧的值落到整设备像素上, 运动的中间帧与静止帧用同一个字形栅格位置,
/// 观感只剩"逐像素上浮", 不再是"整页糊一下"。
///
/// ## 为什么用离散关键帧而不是帧驱动
/// <see cref="WheelScroll"/> 那种帧驱动要自己管 Rendering 订阅的增删与取消;
/// 入场只有 170ms, 关键帧数量 ~43 条, 拿 WPF 自己的动画时钟就能精确取消
/// (<see cref="PageTransitionVisual.Reset"/> 里 <c>BeginAnimation(…, null)</c> 照旧有效),
/// 不必再引一套生命周期。
/// </summary>
public static class EntryMotion
{
    /// <summary>
    /// 关键帧采样间隔(ms)。取 4ms: 比任何刷新率都密(165Hz 也才 6ms 一帧),
    /// 170ms 只有 ~43 条关键帧, 内存与合成开销可以忽略。
    /// </summary>
    public const double SampleMs = 4.0;

    /// <summary>
    /// <c>CubicEase</c> + <c>EasingMode.EaseOut</c> 的进度函数(与原来那条动画完全同一条曲线)。
    /// 保留它而不是换成别的缓动: 手感是定过的, 这次只改"落在哪个像素"。
    /// </summary>
    public static double EaseOut(double t)
    {
        t = t <= 0 ? 0 : t >= 1 ? 1 : t;
        var inv = 1 - t;
        return 1 - inv * inv * inv;
    }

    /// <summary>
    /// 时间进度 <paramref name="t"/>(0..1) 时的入场位移(DIP), 已对齐整设备像素。
    /// 起点 <paramref name="offsetPx"/>、终点 0。
    /// </summary>
    public static double RiseAt(double offsetPx, double t, double scale)
        => DevicePixels.Snap(offsetPx * (1 - EaseOut(t)), scale);

    /// <summary>
    /// 关键帧的时间点(ms): 0, <see cref="SampleMs"/>, 2×…, 直到 <paramref name="durationMs"/>。
    /// 末项**必定等于**时长, 否则动画会停在最后一个采样点上(剩余距离永远走不完);
    /// 时长不是采样间隔整数倍时, 最后一段短一点, 不去凑整。
    /// </summary>
    public static double[] FrameTimes(int durationMs, double sampleMs = SampleMs)
    {
        if (durationMs <= 0) return new[] { 0.0 };

        var step = sampleMs > 0.5 ? sampleMs : 0.5;
        var times = new List<double>((int)(durationMs / step) + 2);
        for (var ms = 0.0; ms < durationMs; ms += step) times.Add(ms);
        times.Add(durationMs);
        return times.ToArray();
    }
}

/// <summary>
/// Claude 网页式切页: 旧页不动, 换页后新页内容快速淡入并轻微上浮。
/// 导航页与内嵌页共用此实现, 没有第二套动画参数或旧 fade-through 路径。
///
/// ★ 与 2026-11 那版 fade-through(旧页淡出→中点换页→新页淡入)的区别:
///   那一版在中点必然有 1 帧只剩页面底色(数学必然, 1→0→1 要穿过 0), 观感上像"闪一下";
///   这一版旧页**始终完整**, 起播的同一拍就换页并点亮新页底色, 只让新页内容入场 ——
///   任何一帧都没有"两页内容同屏", 也没有"只有底色"的空窗。
///
/// ★ 性能约束(与旧版一致):
///   · 只动画 Opacity 和 TranslateTransform.Y, 不做 Scale / BitmapCache / 整页截图;
///   · 整个过渡同时只有一页参与动画, 卡片墙无需逐卡创建动画。
/// </summary>
public sealed class ClaudePageTransition : IPageTransitionStrategy
{
    public static ClaudePageTransition Instance { get; } = new();

    private ClaudePageTransition() { }

    public string Name => "Claude";
    public int DurationMs => PageTransitionProfile.Claude.DurationMs;

    public void PrepareIncoming(UIElement page)
    {
        PageTransitionVisual.SetOpacity(page, 0);
        var content = PageTransitionVisual.FadeTarget(page);
        PageTransitionVisual.SetOpacity(content, 0);
        PageTransitionVisual.Translate(content).Y = PageTransitionProfile.Claude.EnterOffsetPx;
    }

    public void ResetVisual(UIElement page) => PageTransitionVisual.Reset(page);

    public void Run(UIElement outgoing, UIElement incoming, Func<bool> isCurrent, Action swap, Action done)
    {
        PageTransitionVisual.SetOpacity(outgoing, 1);
        PageTransitionVisual.SetOpacity(PageTransitionVisual.FadeTarget(outgoing), 1);

        var content = PageTransitionVisual.FadeTarget(incoming);
        PageTransitionVisual.SetOpacity(incoming, 0);
        PageTransitionVisual.SetOpacity(content, 0);
        PageTransitionVisual.Translate(content).Y = PageTransitionProfile.Claude.EnterOffsetPx;

        // 同一 dispatcher 操作内完成「旧页退场 → 新页底色亮起 → 内容起播」, 中间不渲染:
        // 新页内容此时仍是 0, 所以不会与旧内容重叠; 新旧页面底色是同一种笔刷, 不闪白。
        swap();
        PageTransitionVisual.SetOpacity(incoming, 1);
        AnimateIncoming(incoming, isCurrent, done);
    }

    public void Enter(UIElement incoming, Func<bool> isCurrent, Action done)
    {
        // 内嵌页已经完成布局且整页隐藏; 先亮底色, 再让内容入场。
        PageTransitionVisual.SetOpacity(incoming, 1);
        AnimateIncoming(incoming, isCurrent, done);
    }

    private static void AnimateIncoming(UIElement page, Func<bool> isCurrent, Action done)
    {
        var content = PageTransitionVisual.FadeTarget(page);
        var profile = PageTransitionProfile.Claude;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(profile.DurationMs);

        // ★ 淡入 = 整棵子树进离屏图层, 文字就不再直接绘制(见 EntryEffects 的说明)。
        //   实机 A/B 关掉它时内容从第一帧起就不透明, 入场只剩上浮。
        DoubleAnimation? fade = EntryEffects.FadeIn
            ? new DoubleAnimation(0, 1, duration) { EasingFunction = ease }
            : null;
        // 上浮: 逐帧对齐整设备像素, 别让中间帧落在小数设备像素上(文字与边框都会被重采样)。
        AnimationTimeline shift = EntryEffects.SnapY
            ? BuildSnappedRise(profile, DevicePixels.ScaleAt(content))
            : new DoubleAnimation(profile.EnterOffsetPx, 0, duration) { EasingFunction = ease };

        // 收尾只挂一条: 淡入开着就挂淡入(与旧行为一致), 关掉时改挂位移 —— 两条都挂会走两次 done。
        AnimationTimeline tail = fade ?? shift;
        tail.Completed += (_, _) => { if (isCurrent()) done(); };

        if (fade != null) content.BeginAnimation(UIElement.OpacityProperty, fade);
        else PageTransitionVisual.SetOpacity(content, 1);

        PageTransitionVisual.Translate(content).BeginAnimation(TranslateTransform.YProperty, shift);
    }

    /// <summary>把 8px 上浮拆成"每个采样点对齐整设备像素"的离散关键帧。</summary>
    private static DoubleAnimationUsingKeyFrames BuildSnappedRise(PageTransitionProfile profile, double scale)
    {
        var duration = profile.DurationMs;
        var rise = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(duration) };

        foreach (var ms in EntryMotion.FrameTimes(duration))
        {
            var t = duration <= 0 ? 1 : ms / duration;
            rise.KeyFrames.Add(new DiscreteDoubleKeyFrame(
                EntryMotion.RiseAt(profile.EnterOffsetPx, t, scale),
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms))));
        }

        return rise;
    }
}

/// <summary>共用的视觉复位工具。只碰 Opacity 和 Y 位移, 不覆盖调用方原有的 Transform。</summary>
internal static class PageTransitionVisual
{
    /// <summary>有 Content 的页面只动内容, 页面底色保持不动; 否则退回页面本身。</summary>
    public static UIElement FadeTarget(UIElement page)
        => page is ContentControl { Content: UIElement content } ? content : page;

    public static TranslateTransform Translate(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform translate) return translate;
        translate = new TranslateTransform();
        element.RenderTransform = translate;
        return translate;
    }

    public static void SetOpacity(UIElement element, double opacity)
    {
        try
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = opacity;
        }
        catch
        {
            // 窗口关闭途中元素可能已断开; 切页视觉复位失败不应影响退出。
        }
    }

    public static void Reset(UIElement page)
    {
        var content = FadeTarget(page);
        SetOpacity(content, 1);
        if (!ReferenceEquals(page, content)) SetOpacity(page, 1);

        var translate = content.RenderTransform as TranslateTransform;
        translate?.BeginAnimation(TranslateTransform.YProperty, null);
        if (translate != null) translate.Y = 0;
    }
}

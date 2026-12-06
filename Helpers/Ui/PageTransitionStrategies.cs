using System;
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
/// 切页策略的扩展点。实现只负责一次动画; 连点取消、过期回调、兜底收尾由 <see cref="PageTransition"/> 统一管理。
/// </summary>
public interface IPageTransitionStrategy
{
    /// <summary>策略名(诊断用)。</summary>
    string Name { get; }

    /// <summary>正常播放的总时长(ms), 用于设置收尾兜底。</summary>
    int DurationMs { get; }

    /// <summary>进入目标页前把目标页藏好。必须在 Visible + UpdateLayout 之前调用。</summary>
    void PrepareIncoming(UIElement page);

    /// <summary>清掉策略挂上的动画/位移, 把页面恢复成完整可见。</summary>
    void ResetVisual(UIElement page);

    /// <summary>
    /// 播一次过渡。outgoing 已完整可见且在上面, incoming 在下面并已完成布局、处于隐藏状态。
    /// swap: 收起旧页并把新页记为当前页; done: 整段过渡收尾。
    /// </summary>
    void Run(UIElement outgoing, UIElement incoming, Func<bool> isCurrent, Action swap, Action done);

    /// <summary>只有新页时的入场动画(内嵌页复用同一套 Claude 效果)。</summary>
    void Enter(UIElement incoming, Func<bool> isCurrent, Action done);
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

        var fade = new DoubleAnimation(0, 1, duration) { EasingFunction = ease };
        fade.Completed += (_, _) => { if (isCurrent()) done(); };
        content.BeginAnimation(UIElement.OpacityProperty, fade);

        var shift = new DoubleAnimation(profile.EnterOffsetPx, 0, duration) { EasingFunction = ease };
        PageTransitionVisual.Translate(content).BeginAnimation(TranslateTransform.YProperty, shift);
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

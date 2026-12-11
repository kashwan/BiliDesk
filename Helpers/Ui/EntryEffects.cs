using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 入场动画的实机 A/B 开关（2026-12-12，排查"切页 / 刷新推荐流后文字发虚零点几秒"）。
///
/// ## 为什么需要这两个开关
/// 切页与卡片入场的"淡入"是**整棵子树**的 <c>Opacity</c> 动画。WPF 对 <c>Opacity &lt; 1</c>
/// 的子树走"离屏图层 + 合成": 文字不再直接绘制, 而这层图层还要跟着 <c>TranslateTransform.Y</c>
/// （8→0 的中间帧是小数）被非整数设备像素重采样 —— 在 125% DPI 下整页文字会明显发虚,
/// 动画结束（<see cref="PageTransitionVisual.Reset"/>）才恢复。这两个因素可以在实机上分开:
///
///   · <c>BILIDESK_NO_ENTRY_FADE=1</c> —— 去掉透明度动画, 只留位移 ⇒ 发虚若消失, 主因是图层;
///   · <c>BILIDESK_ENTRY_SNAP=0</c>    —— 去掉位移的整像素量化      ⇒ 发虚若回来, 主因是小数位移。
///
/// 默认**保持现有观感**（淡入开、量化开）, 两个开关只在实机排查时用。
///
/// ★ 一次性读取（与仓库其它开关一致）, 不要每次建控件都读环境变量。
/// </summary>
public static class EntryEffects
{
    /// <summary>
    /// <c>BILIDESK_NO_ENTRY_FADE=1</c>: 入场不做透明度动画（内容从第一帧起就是不透明的）。
    /// 切页与卡片共用这一个开关, 因为两者是同一个成因（见类型说明）。
    /// </summary>
    public static bool FadeIn { get; } =
        Environment.GetEnvironmentVariable("BILIDESK_NO_ENTRY_FADE") != "1";

    /// <summary>
    /// <c>BILIDESK_ENTRY_SNAP=0</c>: 关掉入场位移的"整设备像素量化"（默认开）。
    /// 量化本身没有观感代价（8px 的步进仍是同一条缓动曲线）, 关掉只为 A/B 取证。
    /// </summary>
    public static bool SnapY { get; } =
        Environment.GetEnvironmentVariable("BILIDESK_ENTRY_SNAP") != "0";
}

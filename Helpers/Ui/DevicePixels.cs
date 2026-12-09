using System;
using System.Windows;
using System.Windows.Media;

namespace BiliDesk.Helpers;

/// <summary>
/// 把滚动偏移对齐到**整设备像素**。
///
/// ## 为什么需要
/// 平滑滚动（<see cref="WheelScroll"/>）与中键自动滚动（<see cref="MiddleClickAutoscroll"/>）
/// 逐帧写的是**小数**偏移。WPF 的 ClearType 只有字形落在整数设备像素上才能正确做子像素混合 ——
/// 位置是小数时整段文字发虚，停住（偏移回到整数）又变清楚。2026-12-09 用户实测
/// "评论区滚动时字体发虚、停下来正常"就是它；图片/边框在小数偏移下同样会被重采样发糊。
///
/// ## 为什么不是把 TextFormattingMode 改成 Display
/// Display 只让**字形**位置取整，偏移仍是小数时图片、边框照样糊；而且它会改变字宽与断行，
/// 影响本项目按字号/行距令牌排好的卡片高度（`UiTextScale`）。对齐偏移是根因层的修法，
/// 排版零变化，只影响运动的中间帧。
///
/// ## 为什么用 PointToScreen 而不是 DpiScaleX
/// 本项目有「软件缩放」（<see cref="UiScale"/>，`LayoutTransform` 作用在窗口的 ScaleRoot 上：
/// 播放器只缩右侧信息栏，其它窗口是整个内容）。
/// 设备像素/DIP = 系统 DPI × 软件缩放（125% DPI + 125% 缩放 = 1.5625 个设备像素）；
/// 只看 `DpiScaleY` 会算成 1.25，对齐到"错误的一格"，文字仍然发虚。
/// 两个相隔 1 DIP 的点的屏幕坐标差，把 DPI 与祖先 LayoutTransform 一并算进去了。
///
/// ★ 量化的只是**写进 ScrollViewer 的值**，滚动模型（两级低通的状态）仍是小数 ——
///   所以 S 曲线的速度和轨迹不变，只是每帧落在最近的整设备像素上。
/// </summary>
public static class DevicePixels
{
    /// <summary>
    /// 把 DIP 偏移对齐到最近的整设备像素。<paramref name="scale"/> 是"1 DIP 等于多少设备像素"，
    /// 由 <see cref="ScaleAt"/> 给出（调用方应当缓存：它要读视觉树）。
    /// </summary>
    public static double Snap(double dip, double scale) =>
        double.IsNaN(scale) || scale <= 0.05 ? dip : Math.Round(dip * scale) / scale;

    /// <summary>
    /// 一次性跳转用：现测一次比例再量化。帧循环不要用这个（每次都要走一遍变换链），
    /// 那里应当把 <see cref="ScaleAt"/> 的结果缓存起来自己调 <see cref="Snap"/>。
    /// </summary>
    public static double SnapFor(Visual anchor, double dip) =>
        Snap(dip, ScaleAt(anchor));

    /// <summary>
    /// 这个视觉树里 1 DIP 等于多少个设备像素（含系统 DPI 与软件缩放）。
    ///
    /// ★ 用 200 DIP 的基线量：不是为了抵消取整，而是双保险 —— WPF 的 `PointToScreen`
    ///   本身**不做像素取整**（差值只受双精度舍入影响，深偏移处相位误差 ~1e-11 像素），
    ///   1 DIP 的基线其实也能算准。基线拉长到 200 DIP 是为了将来有人换成“会取整”的坐标系
    ///   或 WPF 行为变化时，误差仍不超过 1/200。
    ///
    /// ★ 与“DPI × 软件缩放”交叉校验：祖先上可能正挂着 RenderTransform 动画
    ///   （分区切换 0.86→1、详情 0.16→1），那是瞬时缩放，不是设备像素比例 ——
    ///   对不上就回退到 `DpiScaleY × UiScale.Factor`（本工程 ScaleRoot 的 LayoutTransform
    ///   倍率就是它）。
    ///
    /// ★ 拿不到 PresentationSource（还没挂到窗口上）或调用失败时按 1.0 处理；
    ///   结果夹在 0.5~4.0，防的是系统/显示器给的异常值把滚动停掉。
    ///
    /// ★ 已知残留：“滚到底”类路径（`ScrollToEnd`）与 `ScrollViewer` 把偏移夹到
    ///   `ScrollableHeight`（本身可能是小数）—— 这些已改用 <see cref="SnapDownFor"/>，
    ///   但内部夹取那一层管不到，极端情况下仍差不到一个设备像素。
    /// </summary>
    public static double ScaleAt(Visual anchor)
    {
        try
        {
            if (PresentationSource.FromVisual(anchor) == null) return 1.0;

            // 屏幕坐标已经是设备像素：两点相差 200 DIP，差值除以 200 就是每 DIP 的设备像素数。
            var a = anchor.PointToScreen(new Point(0, 0));
            var b = anchor.PointToScreen(new Point(0, BaselineDip));
            var scale = Math.Abs(b.Y - a.Y) / BaselineDip;
            if (!(scale > 0.05)) return 1.0;

            // ★ 与本工程的期望值对一下：对不上说明量到的是祖先的瞬时 RenderTransform
            //   （分区/详情页切换动画），不能拿它当网格。
            var expected = VisualTreeHelper.GetDpi(anchor).DpiScaleY * UiScale.Factor;
            if (expected > 0.05 && Math.Abs(scale / expected - 1) > 0.02) return expected;

            return Math.Clamp(scale, 0.5, 4.0);
        }
        catch
        {
            return 1.0;
        }
    }

    /// <summary>
    /// 向下对齐（用于“滚到底”）：`dip` 本身通常就是小数（`ScrollableHeight`），
    /// 必须向下取整 —— 向上取整会超出可滚范围，被 `ScrollViewer` 夹回小数，等于没对齐。
    /// </summary>
    public static double SnapDown(double dip, double scale) =>
        double.IsNaN(scale) || scale <= 0.05 ? dip : Math.Floor(dip * scale) / scale;

    public static double SnapDownFor(Visual anchor, double dip) =>
        SnapDown(dip, ScaleAt(anchor));

    /// <summary>测量基线（DIP）。见 <see cref="ScaleAt"/> 里为什么不能只取 1 DIP。</summary>
    private const double BaselineDip = 200.0;
}

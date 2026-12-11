using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 入场位移的整设备像素量化（2026-12-12 修"切页 / 刷新推荐流后文字发虚零点几秒"）。
///
/// 只覆盖纯数学部分（<see cref="EntryMotion"/>）：曲线必须与原来那条 <c>CubicEase(EaseOut)</c>
/// 一致（手感不能变），每帧的值必须落在整设备像素上（这才是修发虚的那一步），
/// 关键帧时间点必须覆盖整段时长（否则动画会停在半路）。
/// 真正挂到 <c>TranslateTransform.Y</c> 的那层由实机验证。
/// </summary>
public class EntryMotionTests
{
    [Fact]
    public void 缓动曲线等于CubicEase的EaseOut()
    {
        // CubicEase(EaseOut) 的标准公式: f(t) = 1-(1-t)^3
        Assert.Equal(0, EntryMotion.EaseOut(0), 9);
        Assert.Equal(1, EntryMotion.EaseOut(1), 9);
        Assert.Equal(1 - 0.5 * 0.5 * 0.5, EntryMotion.EaseOut(0.5), 9);
        Assert.Equal(1 - 0.75 * 0.75 * 0.75, EntryMotion.EaseOut(0.25), 9);
        // 越界按端点夹取: 动画时钟偶尔给 1.0000001, 不能算成负位移。
        Assert.Equal(0, EntryMotion.EaseOut(-0.5), 9);
        Assert.Equal(1, EntryMotion.EaseOut(1.5), 9);
    }

    [Fact]
    public void 起点是设定位移终点归零()
    {
        Assert.Equal(8, EntryMotion.RiseAt(8, 0, 1.0), 9);
        Assert.Equal(0, EntryMotion.RiseAt(8, 1, 1.0), 9);

        // 比例不是 1 时也要精确落在整设备像素上
        foreach (var scale in new[] { 1.25, 1.5, 1.5625 })
            Assert.Equal(0, EntryMotion.RiseAt(8, 1, scale) * scale, 6);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5625)]   // 125% 系统 DPI × 125% 软件缩放
    public void 每一帧都落在整设备像素上(double scale)
    {
        for (var i = 0; i <= 100; i++)
        {
            var value = EntryMotion.RiseAt(8, i / 100.0, scale);
            var device = value * scale;
            Assert.True(System.Math.Abs(device - System.Math.Round(device)) < 1e-6,
                $"RiseAt(t={i / 100.0}, scale={scale}) = {value}, device = {device}");
        }
    }

    [Fact]
    public void 位移单调不增且不越过两端()
    {
        var previous = double.MaxValue;
        for (var i = 0; i <= 100; i++)
        {
            var value = EntryMotion.RiseAt(8, i / 100.0, 1.5625);
            Assert.True(value <= previous + 1e-9, $"t={i / 100.0}: {value} > {previous}");
            Assert.InRange(value, 0, 8);
            previous = value;
        }
    }

    [Fact]
    public void 关键帧从零覆盖到整段时长()
    {
        var times = EntryMotion.FrameTimes(170);

        Assert.Equal(0, times[0], 9);
        Assert.Equal(170, times[^1], 9);   // 末帧必须精确落在时长上
        for (var i = 1; i < times.Length; i++)
            Assert.True(times[i] > times[i - 1], $"第 {i} 个时间点没有严格递增: {times[i - 1]} → {times[i]}");

        // 4ms 采样: 170ms → 43 条(0,4,…,168) + 末帧 170
        Assert.Equal(44, times.Length);
    }

    [Fact]
    public void 采样间隔整除时长时末帧不重复()
    {
        var times = EntryMotion.FrameTimes(200, 100);
        Assert.Equal(new[] { 0.0, 100.0, 200.0 }, times);
    }

    [Fact]
    public void 零时长也要给出一个可用关键帧()
    {
        // 参数被改成 0 时(配置/回归)不能返回空数组: 空关键帧集合会被 WPF 拒绝。
        Assert.Single(EntryMotion.FrameTimes(0));
        Assert.Equal(0, EntryMotion.FrameTimes(0)[0], 9);
    }

    [Fact]
    public void 比例非法时不做量化()
    {
        // ScaleAt 拿不到视觉树时给 1.0; 这里再兜一层 0 与非数: 宁可不对齐, 也不能让位移消失。
        // 8px × (1 - EaseOut(0.1)) = 8 × 0.729 = 5.832
        Assert.Equal(5.832, EntryMotion.RiseAt(8, 0.1, 0), 6);
        Assert.Equal(5.832, EntryMotion.RiseAt(8, 0.1, double.NaN), 6);
    }
}

using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 滚动偏移的**整设备像素对齐**（2026-12-09 修"评论区滚动时字体发虚、停下正常"）。
///
/// 这里只覆盖纯数学部分（<see cref="DevicePixels.Snap"/>）：
/// 它必须把偏移落到"偏移 × 比例"为整数的位置上，且把已对齐的值再对齐一次不产生漂移。
/// <see cref="DevicePixels.ScaleAt"/> 依赖真实视觉树，只能在实机验证。
/// </summary>
public class DevicePixelsTests
{
    [Fact]
    public void 比例一时对齐到整数()
    {
        Assert.Equal(10, DevicePixels.Snap(10.4, 1.0), 6);
        Assert.Equal(11, DevicePixels.Snap(10.6, 1.0), 6);
        Assert.Equal(-10, DevicePixels.Snap(-10.4, 1.0), 6);
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.5625)]   // 125% 系统 DPI × 125% 软件缩放
    public void 对齐后落在整设备像素上(double scale)
    {
        foreach (var raw in new[] { 10.4, 63.37, 120.5, 1.2345, 999.9 })
        {
            var snapped = DevicePixels.Snap(raw, scale);
            var device = snapped * scale;
            Assert.True(System.Math.Abs(device - System.Math.Round(device)) < 1e-6,
                $"snap({raw}, {scale}) = {snapped}, device = {device}");
            // 位移不超过半个设备像素
            Assert.True(System.Math.Abs(snapped - raw) * scale <= 0.5 + 1e-6);
        }
    }

    [Fact]
    public void 已对齐的值再对齐不漂移()
    {
        var once = DevicePixels.Snap(63.37, 1.25);
        var twice = DevicePixels.Snap(once, 1.25);
        Assert.Equal(once, twice, 9);
    }

    [Fact]
    public void 银行家舍入与负零()
    {
        // Math.Round 默认 ToEven: 10.5→10、12.5→12。有人改成 AwayFromZero 时这里会报警。
        Assert.Equal(10, DevicePixels.Snap(10.5, 1.0), 6);
        Assert.Equal(12, DevicePixels.Snap(12.5, 1.0), 6);
        // 负零(-0.0)与 0 相等, 不参与任何方向比较。
        Assert.Equal(0, DevicePixels.Snap(-0.4, 1.0), 6);
    }

    [Fact]
    public void 滚到底时向下对齐不超出可滚范围()
    {
        // ScrollableHeight 往往是小数字: 向上取整会被 ScrollViewer 夹回来(等于没对齐),
        // 所以到底必须向下对齐。
        foreach (var scale in new[] { 1.0, 1.25, 1.5625 })
        {
            var bottom = 1234.567;
            var snapped = DevicePixels.SnapDown(bottom, scale);
            Assert.True(snapped <= bottom, $"SnapDown({bottom}, {scale}) = {snapped} 超过了底部");
            Assert.True((bottom - snapped) * scale < 1 + 1e-6, "最多差不到一个设备像素");
            var device = snapped * scale;
            Assert.True(System.Math.Abs(device - System.Math.Round(device)) < 1e-6);
        }
    }

    [Fact]
    public void 比例非法时原样返回()
    {
        // 取不到视觉树/测量失败时 ScaleAt 给 1.0；这里再兜一层 0 与非数：
        // 宁可不对齐，也不能把滚动停掉。
        Assert.Equal(12.3, DevicePixels.Snap(12.3, 0), 9);
        Assert.Equal(12.3, DevicePixels.Snap(12.3, double.NaN), 9);
    }
}

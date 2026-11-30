using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

public class DisplayAdapterInfoTests
{
    [Theory]
    [InlineData("GameViewer Virtual Display Adapter", true)]
    [InlineData("Parsec Virtual Display", true)]
    [InlineData("Microsoft Remote Display Adapter", true)]
    [InlineData("Sunflower Virtual Display", true)]
    [InlineData("ToDesk Virtual Display", true)]
    [InlineData("AMD Radeon RX 6750 GRE", false)]
    [InlineData("NVIDIA GeForce RTX 4070", false)]
    [InlineData("Intel(R) Iris(R) Xe Graphics", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void 虚拟显示适配器名称判定(string? name, bool expected)
        => Assert.Equal(expected, DisplayAdapterInfo.IsVirtualAdapterName(name));

    [Fact]
    public void 主屏物理显卡加已连接虚拟副屏时仍使用软件渲染()
    {
        // 2026-12-02 回归: 只按主屏判断会让这类机器重新闪退。WPF D3D 仍会碰到
        // 已连接的虚拟副屏, 所以必须保守降级。
        var adapters = new[]
        {
            new DisplayAdapterInfo.DisplayAdapter("AMD Radeon RX 6750 GRE", IsPrimary: true, IsAttached: true),
            new DisplayAdapterInfo.DisplayAdapter("GameViewer Virtual Display Adapter", IsPrimary: false, IsAttached: true),
        };

        Assert.True(DisplayAdapterInfo.ShouldUseSoftwareRendering(adapters));
    }

    [Fact]
    public void 主屏为虚拟适配器时使用软件渲染()
    {
        var adapters = new[]
        {
            new DisplayAdapterInfo.DisplayAdapter("Microsoft Remote Display Adapter", IsPrimary: true, IsAttached: true),
            new DisplayAdapterInfo.DisplayAdapter("NVIDIA GeForce RTX 4070", IsPrimary: false, IsAttached: true),
        };

        Assert.True(DisplayAdapterInfo.ShouldUseSoftwareRendering(adapters));
    }

    [Fact]
    public void 未接桌面的虚拟适配器不触发软件渲染()
    {
        var adapters = new[]
        {
            new DisplayAdapterInfo.DisplayAdapter("AMD Radeon RX 6750 GRE", IsPrimary: true, IsAttached: true),
            new DisplayAdapterInfo.DisplayAdapter("GameViewer Virtual Display Adapter", IsPrimary: false, IsAttached: false),
        };

        Assert.False(DisplayAdapterInfo.ShouldUseSoftwareRendering(adapters));
    }

    [Fact]
    public void 无主屏标志时_已连接虚拟适配器走保守软件渲染()
    {
        var adapters = new[]
        {
            new DisplayAdapterInfo.DisplayAdapter("NVIDIA GeForce RTX 4070", IsPrimary: false, IsAttached: true),
            new DisplayAdapterInfo.DisplayAdapter("Parsec Virtual Display", IsPrimary: false, IsAttached: true),
        };

        Assert.True(DisplayAdapterInfo.ShouldUseSoftwareRendering(adapters));
    }

    [Fact]
    public void 全部为物理适配器时不使用软件渲染()
    {
        var adapters = new[]
        {
            new DisplayAdapterInfo.DisplayAdapter("Intel(R) Iris(R) Xe Graphics", IsPrimary: true, IsAttached: true),
            new DisplayAdapterInfo.DisplayAdapter("NVIDIA GeForce RTX 4070", IsPrimary: false, IsAttached: true),
        };

        Assert.False(DisplayAdapterInfo.ShouldUseSoftwareRendering(adapters));
    }

    [Fact]
    public void 枚举不到适配器时保持硬件渲染默认值()
    {
        Assert.False(DisplayAdapterInfo.ShouldUseSoftwareRendering(Array.Empty<DisplayAdapterInfo.DisplayAdapter>()));
    }
}

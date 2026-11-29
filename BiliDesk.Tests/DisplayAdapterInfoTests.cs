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
}

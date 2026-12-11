using System.Threading.Tasks;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 设置页「测试连接」的纯逻辑: 健康端点 URL 与 HTTP 状态→文案的映射。
/// ★ 不测真实网络 —— 连通性本身依赖第三方节点, CI 上不可复现;
///   这里钉住的是"会往哪儿发请求、什么算通", 真实探测列进实机验证清单。
/// ★ BuildStatusUrl 与 BuildUrl 一样接收 TryNormalizeServer 归一化后的地址
///   (结尾 / 已被去掉), 不负责再归一化一次。
/// </summary>
public class SponsorServerCheckTests
{
    [Theory]
    [InlineData("https://bsb.example.com", "https://bsb.example.com/api/status/uptime")]
    [InlineData("https://bsb.example.com/api", "https://bsb.example.com/api/status/uptime")]
    public void 健康端点始终落在Api前缀下(string server, string expected)
        => Assert.Equal(expected, SponsorSegmentService.BuildStatusUrl(server));

    [Theory]
    [InlineData(200)]
    [InlineData(204)]
    public void 只有2xx算服务正常(int status)
    {
        var result = SponsorSegmentService.CheckResultFromStatus(status);
        Assert.True(result.Reachable);
        Assert.Equal("服务正常", result.Message);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(404)]
    [InlineData(502)]
    public void 非2xx报出具体状态码(int status)
    {
        var result = SponsorSegmentService.CheckResultFromStatus(status);
        Assert.False(result.Reachable);
        Assert.Equal($"HTTP {status}", result.Message);
    }

    [Fact]
    public async Task 非Https地址直接判无效且不出网()
    {
        var result = await SponsorSegmentService.Instance.CheckServerAsync("http://bsb.example.com");
        Assert.False(result.Reachable);
        Assert.Equal("地址无效（必须是 https:// 开头的完整地址）", result.Message);
    }
}

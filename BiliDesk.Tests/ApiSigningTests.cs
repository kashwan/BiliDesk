using System.Collections.Generic;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// WBI 签名的**幂等性**契约(2026-12 修)。
///
/// ## 它守的是什么
/// `SignParams` 是原地修改调用方字典的 —— 所有重试路径(-403 刷新密钥、-412 退避、
/// 搜索的 voucher 注册与降级链)都复用**同一份**字典, 而摘要是对字典**全部键**排序拼串算出来的。
/// 第二次签名若把上一次写进去的 `w_rid` 也算进摘要, 服务端按"剔除 w_rid 后重算"校验必然不过:
/// 于是所有"签名坏了再试一次"的补救都带着坏签名, 等于补救从不生效。
///
/// ## 为什么必须单测
/// 这条链只在**已经出错时**才走 —— 平时怎么点都看不出来。`WbiTests` 只覆盖 mixin 算法本身,
/// 覆盖不到"同一字典签两次"。这里直接把失败模式钉住: 第二次签名必须与干净参数签出的结果一致。
/// </summary>
public class ApiSigningTests
{
    /// <summary>任意 32 位 mixin(真实值来自 nav 接口, 与算法无关)。</summary>
    private const string Mixin = "0123456789abcdef0123456789abcdef";

    private const long FixedWts = 1_700_000_000;

    [Fact]
    public void 同一字典连签两次结果不变()
    {
        var ps = new Dictionary<string, string>
        {
            ["bvid"] = "BV1xx411c7mD",
            ["cid"] = "123",
        };

        ApiClient.SignParams(ps, Mixin, FixedWts);
        var first = ps["w_rid"];

        ApiClient.SignParams(ps, Mixin, FixedWts);
        Assert.Equal(first, ps["w_rid"]);
    }

    [Fact]
    public void 带旧签名的字典与干净字典签出相同结果()
    {
        // 干净参数: 从未签过
        var clean = new Dictionary<string, string> { ["aid"] = "1", ["cid"] = "2" };
        ApiClient.SignParams(clean, Mixin, FixedWts);

        // 上一次请求失败后留下的字典: wts / w_rid 都还在里面(重试路径的真实形态)
        var reused = new Dictionary<string, string>
        {
            ["aid"] = "1",
            ["cid"] = "2",
            ["wts"] = "1000000000",
            ["w_rid"] = "deadbeefdeadbeefdeadbeefdeadbeef",
        };
        ApiClient.SignParams(reused, Mixin, FixedWts);

        Assert.Equal(clean["w_rid"], reused["w_rid"]);
        Assert.Equal("1700000000", reused["wts"]);
    }

    [Fact]
    public void 签名只增wts与w_rid两个键()
    {
        var ps = new Dictionary<string, string> { ["x"] = "y" };
        ApiClient.SignParams(ps, Mixin, FixedWts);

        Assert.Equal(3, ps.Count);
        Assert.Equal("y", ps["x"]);
        Assert.True(ps.ContainsKey("wts"));
        Assert.True(ps.ContainsKey("w_rid"));
    }
}

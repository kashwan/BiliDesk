using System;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// <see cref="ApiClient.IsHtmlRiskPage"/> 的回归测试。
///
/// ★ 为什么需要: 搜索在 `code == -2`（响应不是 JSON）时要区分"接口坏了"和"被风控了"——
///   后者必须走降级链，前者应该直接报错。判定只有一次机会（body 拿到就没了）。
/// ★ 这个 body 原来存在 ApiClient 单例的 `_lastNonJsonBody` 字段上，而**后台动态轮询与用户
///   搜索是并发的**：先失败的那一次可能读到后一次留下的 body，于是真风控页被当成解析失败
///   （或反过来把一次正常解析失败当成风控、白走一遍降级链）。现在 body 按调用带回去，
///   判定成了纯函数 —— 所以能在这里钉死。
/// </summary>
public class SearchRiskPageTests
{
    [Theory]
    [InlineData("<!DOCTYPE html><html><body>banned</body></html>")]
    [InlineData("<!doctype html>")]
    [InlineData("<html lang=\"zh\">")]
    [InlineData("<HTML><HEAD>")]
    public void HTML页面判定为风控页(string body)
    {
        Assert.True(ApiClient.IsHtmlRiskPage(body));
    }

    [Theory]
    [InlineData("  \r\n\t<!DOCTYPE html>")]
    [InlineData("\n\n<html>")]
    public void 前导空白不影响判定(string body)
    {
        Assert.True(ApiClient.IsHtmlRiskPage(body));
    }

    [Fact]
    public void 带BOM的HTML也判定为风控页()
    {
        // U+FEFF 在 .NET 里**不算空白字符**, 只 TrimStart() 修不掉它 ——
        // 带 BOM 回页面的服务端会让降级链彻底失效。
        Assert.True(ApiClient.IsHtmlRiskPage("\uFEFF<!DOCTYPE html>"));
        Assert.True(ApiClient.IsHtmlRiskPage("\uFEFF \r\n<html>"));
    }

    [Theory]
    [InlineData("{\"code\":0,\"data\":null}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("<!-- 注释开头, 但不是 html 文档 -->")]
    [InlineData("<body>")]
    public void 非HTML内容不判定为风控页(string body)
    {
        Assert.False(ApiClient.IsHtmlRiskPage(body));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\uFEFF")]
    public void 空内容不判定为风控页(string? body)
    {
        Assert.False(ApiClient.IsHtmlRiskPage(body));
    }
}

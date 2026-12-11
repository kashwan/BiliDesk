using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using BiliDesk.Models;
using BiliDesk.Playback;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 空降助手(2026-12-11 恢复)的两块纯逻辑:
///   · <see cref="SponsorSkipPolicy"/> —— 挑哪些片段 / 这一拍该不该跳;
///   · <see cref="SponsorSegmentService"/> 的协议细节 —— 隐私哈希前缀、URL、响应解析、限流冷却。
///
/// ★ 为什么这两块必须有单测: 它们决定了"往哪儿跳"。跳错位置的用户感知是灾难性的
///   (正看着恰饭广告的结尾, 画面突然跳回开头), 而真实数据里确实混着
///   `actionType: full`(整片标记, segment 是 [0,0])、`votes: -1`(被投下去的存疑标注)、
///   别的分 P 的片段、以及隐私哈希端点在**前缀碰撞**时返回的**别人的**片段。
///   这些边界靠实机试是试不出来的, 只能钉死在这里。
/// </summary>
public class SponsorSkipPolicyTests
{
    private const long Cid = 564881041;

    private static SponsorSegment Seg(
        double start, double end, string category = "sponsor", string action = "skip",
        long cid = Cid, int votes = 1, string uuid = "u1")
        => new()
        {
            Cid = cid,
            Category = category,
            ActionType = action,
            StartSec = start,
            EndSec = end,
            Votes = votes,
            Uuid = uuid,
        };

    // ------------------------------------------------------------ Select

    [Fact]
    public void 开关关闭时一条都不选()
    {
        var raw = new[] { Seg(10, 20) };
        Assert.Empty(SponsorSkipPolicy.Select(raw, Cid, enabled: false, "sponsor"));
    }

    [Fact]
    public void 别的分P的片段必须丢掉()
    {
        var raw = new[] { Seg(10, 20), Seg(30, 40, cid: 999) };
        var selected = SponsorSkipPolicy.Select(raw, Cid, true, "sponsor");
        Assert.Single(selected);
        Assert.Equal(10_000, selected[0].StartMs);
    }

    [Fact]
    public void cid未知的片段也要丢掉_因为无法确认属于哪个分P()
    {
        var raw = new[] { Seg(10, 20, cid: 0) };
        Assert.Empty(SponsorSkipPolicy.Select(raw, Cid, true, "sponsor"));
    }

    [Theory]
    [InlineData("full")]
    [InlineData("mute")]
    [InlineData("poi")]
    public void 只认skip动作(string action)
    {
        var raw = new[] { Seg(0, 0, action: action), Seg(10, 20, action: action) };
        Assert.Empty(SponsorSkipPolicy.Select(raw, Cid, true, "sponsor"));
    }

    [Fact]
    public void 负票数的存疑标注不跳()
    {
        var raw = new[] { Seg(10, 20, votes: -1) };
        Assert.Empty(SponsorSkipPolicy.Select(raw, Cid, true, "sponsor"));
    }

    [Fact]
    public void 按勾选类别过滤_并且结果是按起点排序的()
    {
        var raw = new[]
        {
            Seg(60, 70, category: "outro", uuid: "u3"),
            Seg(10, 20, category: "sponsor", uuid: "u1"),
            Seg(30, 40, category: "intro", uuid: "u2"),
        };

        var selected = SponsorSkipPolicy.Select(raw, Cid, true, "sponsor,intro");
        Assert.Equal(new[] { "u1", "u2" }, new[] { selected[0].Uuid, selected[1].Uuid });
        Assert.Equal(2, selected.Count);
    }

    [Fact]
    public void 畸形区间与空类别串都不产生跳转()
    {
        var raw = new[] { Seg(20, 20), Seg(30, 10) };
        Assert.Empty(SponsorSkipPolicy.Select(raw, Cid, true, "sponsor"));
        Assert.Empty(SponsorSkipPolicy.Select(new[] { Seg(10, 20) }, Cid, true, "  "));
    }

    // ------------------------------------------------------------ FindDue

    [Fact]
    public void 落在片段中段时该跳()
    {
        var active = SponsorSkipPolicy.Select(new[] { Seg(10, 30) }, Cid, true, "sponsor");
        var due = SponsorSkipPolicy.FindDue(active, 15_000, new HashSet<string>());
        Assert.NotNull(due);
        Assert.Equal(30_000, due!.EndMs);
    }

    [Fact]
    public void 起点之前_终点之后都不跳()
    {
        var active = SponsorSkipPolicy.Select(new[] { Seg(10, 30) }, Cid, true, "sponsor");
        var handled = new HashSet<string>();
        Assert.Null(SponsorSkipPolicy.FindDue(active, 9_999, handled));
        Assert.Null(SponsorSkipPolicy.FindDue(active, 30_000, handled));
    }

    [Fact]
    public void 只剩个尾巴时不跳_免得画面无意义地抽一下()
    {
        var active = SponsorSkipPolicy.Select(new[] { Seg(10, 30) }, Cid, true, "sponsor");
        // 距片段结束 500ms < MinRemainMs(1200)
        Assert.Null(SponsorSkipPolicy.FindDue(active, 29_500, new HashSet<string>()));
        // 刚过门槛: 跳过去还能省一秒多
        Assert.NotNull(SponsorSkipPolicy.FindDue(active, 28_700, new HashSet<string>()));
    }

    [Fact]
    public void 处理过的片段不再跳_这就是撤回之后不会被再次跳走的原因()
    {
        var raw = new[] { Seg(10, 30, uuid: "abc") };
        var active = SponsorSkipPolicy.Select(raw, Cid, true, "sponsor");
        var handled = new HashSet<string>(StringComparer.Ordinal);

        var due = SponsorSkipPolicy.FindDue(active, 15_000, handled);
        Assert.NotNull(due);
        handled.Add(SponsorSkipPolicy.KeyOf(due!));

        Assert.Null(SponsorSkipPolicy.FindDue(active, 16_000, handled));
    }

    [Fact]
    public void 没有UUID的标注用类别加区间去重_不能退化成所有无id片段共用一把钥匙()
    {
        var a = Seg(10, 20, uuid: "");
        var b = Seg(30, 40, uuid: "");
        Assert.NotEqual(SponsorSkipPolicy.KeyOf(a), SponsorSkipPolicy.KeyOf(b));

        var active = SponsorSkipPolicy.Select(new[] { a, b }, Cid, true, "sponsor");
        var handled = new HashSet<string> { SponsorSkipPolicy.KeyOf(a) };
        var due = SponsorSkipPolicy.FindDue(active, 35_000, handled);
        Assert.NotNull(due);
        Assert.Equal(40_000, due!.EndMs);
    }

    // ------------------------------------------------------------ 协议: 隐私哈希端点

    [Fact]
    public void 哈希前缀是sha256的前4位_实测对得上服务端()
    {
        // 服务端实测: sha256("BV1bY4y1v7Mb") 的前 4 位 = 7520, 该前缀能直接拿到片段
        Assert.Equal("7520", SponsorSegmentService.HashPrefix("BV1bY4y1v7Mb"));
        Assert.Equal(4, SponsorSegmentService.HashPrefix("BV1xx411c7mD").Length);
    }

    [Fact]
    public void 内置节点走哈希端点_所以URL里没有BV号()
    {
        var url = SponsorSegmentService.BuildUrl(SponsorSegmentService.PrimaryServer, true, "BV1bY4y1v7Mb", Cid);
        Assert.Equal("https://bsb.prts.cc/api/skipSegments/7520", url);
        Assert.DoesNotContain("BV1bY4y1v7Mb", url);
    }

    [Fact]
    public void 自定义节点走老协议_并且能容忍地址里已经带了api()
    {
        var url = SponsorSegmentService.BuildUrl("https://bsb.example.com/api", false, "BV1bY4y1v7Mb", Cid);
        Assert.Equal("https://bsb.example.com/api/skipSegments?videoID=BV1bY4y1v7Mb&cid=564881041", url);
    }

    [Theory]
    [InlineData("https://bsb.example.com", "https://bsb.example.com")]
    [InlineData("  https://bsb.example.com/api/  ", "https://bsb.example.com/api")]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("http://bsb.example.com", null)]      // 明文会让 BV 号裸奔
    [InlineData("bsb.example.com", null)]             // 不是绝对地址
    [InlineData("https://bsb.example.com/?x=1", "https://bsb.example.com")]   // query/fragment 不要
    public void 自定义服务器地址的归一化(string? raw, string? expected)
        => Assert.Equal(expected, SponsorSegmentService.TryNormalizeServer(raw));

    // ------------------------------------------------------------ 协议: 响应解析

    [Fact]
    public void 哈希响应必须按videoID过滤_前缀碰撞时不能拿别人的标注去跳()
    {
        // 实测响应形状: 4 位前缀返回的是"整个前缀下所有视频"的集合
        const string json = """
        [
          {"videoID":"BV1bY4y1v7Mb","segments":[
            {"cid":"564881041","category":"sponsor","actionType":"skip","segment":[18.913,32.876],
             "UUID":"ae31","videoDuration":679,"votes":27},
            {"cid":"564881041","category":"sponsor","actionType":"full","segment":[0,0],
             "UUID":"full1","votes":3}
          ]},
          {"videoID":"BV1DZcAe9EMj","segments":[
            {"cid":"27814004920","category":"intro","actionType":"skip","segment":[0,10.912],
             "UUID":"other","votes":5}
          ]}
        ]
        """;

        var parsed = SponsorSegmentService.ParseGrouped(json, "BV1bY4y1v7Mb");
        Assert.NotNull(parsed);
        Assert.Equal(2, parsed!.Count);
        // 别人的片段一条都不能进来
        Assert.DoesNotContain(parsed, s => s.Uuid == "other");
        Assert.Equal(564881041, parsed[0].Cid);      // cid 是字符串, 要自己转
        Assert.Equal(18_913, parsed[0].StartMs);
        Assert.Equal(32_876, parsed[0].EndMs);
        Assert.Equal(27, parsed[0].Votes);
    }

    [Fact]
    public void 明文响应用cid再筛一遍_因为有的实现会忽略cid参数()
    {
        const string json = """
        [
          {"cid":"564881041","category":"sponsor","actionType":"skip","segment":[18.913,32.876],"UUID":"a"},
          {"cid":"999","category":"sponsor","actionType":"skip","segment":[100,120],"UUID":"b"}
        ]
        """;

        var parsed = SponsorSegmentService.ParseFlat(json, Cid);
        Assert.NotNull(parsed);
        Assert.Single(parsed!);
        Assert.Equal("a", parsed[0].Uuid);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"videoID\":\"BV1\"}")]          // 根不是数组
    [InlineData("")]
    public void 畸形响应算失败而不是空结果_不能把服务端改格式缓存成这个视频没有片段(string json)
    {
        Assert.Null(SponsorSegmentService.ParseGrouped(json, "BV1"));
        Assert.Null(SponsorSegmentService.ParseFlat(json, Cid));
    }

    [Fact]
    public void 没有片段时服务端给空数组_那是成功结果()
    {
        Assert.Empty(SponsorSegmentService.ParseGrouped("[]", "BV1")!);
        Assert.Empty(SponsorSegmentService.ParseFlat("[]", Cid)!);
    }

    // ------------------------------------------------------------ 协议: 限流冷却

    [Fact]
    public void 限流秒数必须读结构化的Delta_过ToString会得到hhmmss并且只冷却10秒()
    {
        using var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        // 服务端要是真发了 Retry-After: 120
        resp.Headers.TryAddWithoutValidation("Retry-After", "120");
        Assert.Equal(120, SponsorSegmentService.RetryAfterSeconds(resp, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void 限流也可以给一个HTTP日期()
    {
        var now = new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);
        using var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(45));
        Assert.Equal(45, SponsorSegmentService.RetryAfterSeconds(resp, now));
    }

    [Fact]
    public void 没给RetryAfter就按默认冷却()
    {
        using var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.Equal(60, SponsorSegmentService.RetryAfterSeconds(resp, DateTimeOffset.UnixEpoch));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("garbage")]
    public void 日期形式的解析失败都退回默认值(string? header)
        => Assert.Equal(60, SponsorSegmentService.ParseRetryAfterDate(header, null, DateTimeOffset.UnixEpoch));

    [Fact]
    public void 日期已经过去时给最小冷却而不是负数()
    {
        var serverDate = new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);
        var seconds = SponsorSegmentService.ParseRetryAfterDate(
            "Fri, 11 Dec 2026 07:59:00 GMT", serverDate, DateTimeOffset.UnixEpoch);
        Assert.Equal(10, seconds);
    }
}

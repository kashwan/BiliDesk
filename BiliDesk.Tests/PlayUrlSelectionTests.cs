using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// playurl 纯选择逻辑的特征测试(不联网): 视频流选择、音轨选择、菜单合并。
/// </summary>
public class PlayUrlSelectionTests
{
    [Fact]
    public void fnval_视频能力位不随高音质音频开关丢失()
    {
        // 4048 = 16|64|128|256|512|1024|2048; 3792 = 去掉音频位 256 后的"全部视频流"。
        // 关键点: 关闭高音质音频时仍必须保留 128(4K)等视频位 —— 旧实现直接退到 16。
        Assert.Equal("4048", ApiClient.PlayUrlSelection.BuildFnval(true));
        Assert.Equal("3792", ApiClient.PlayUrlSelection.BuildFnval(false));

        var withoutAudio = int.Parse(ApiClient.PlayUrlSelection.BuildFnval(false));
        Assert.NotEqual(0, withoutAudio & ApiClient.PlayUrlSelection.Fnval4K);
        Assert.NotEqual(0, withoutAudio & ApiClient.PlayUrlSelection.FnvalHdr);
        Assert.NotEqual(0, withoutAudio & ApiClient.PlayUrlSelection.FnvalDolbyVision);
        Assert.NotEqual(0, withoutAudio & ApiClient.PlayUrlSelection.Fnval8K);
        Assert.Equal(0, withoutAudio & ApiClient.PlayUrlSelection.FnvalDolbyAudio);
    }

    [Fact]
    public void SelectDashVideo_同档优先HEVC_并去重排序()
    {
        using var doc = JsonDocument.Parse("""
            {"video":[
              {"id":80,"codecs":"avc1.640028","baseUrl":"avc"},
              {"id":80,"codecs":"hev1.1.6.L120","baseUrl":"hevc"},
              {"id":64,"codecs":"avc1.64001f","baseUrl":"720"}
            ]}
            """);

        var (best, bestId, qualities) =
            ApiClient.PlayUrlSelection.SelectDashVideo(doc.RootElement.GetProperty("video"), 80);

        Assert.Equal(80, bestId);
        Assert.Equal("hevc", best.GetProperty("baseUrl").GetString());
        Assert.Equal(new[] { 80, 64 }, qualities.Select(q => q.qn).ToArray());
    }

    [Fact]
    public void SelectDashVideo_请求档不可用时退回常规最高档_不选杜比视界()
    {
        using var doc = JsonDocument.Parse("""
            {"video":[
              {"id":126,"codecs":"avc1","baseUrl":"dv"},
              {"id":120,"codecs":"avc1","baseUrl":"4k"}
            ]}
            """);

        var (best, bestId, qualities) =
            ApiClient.PlayUrlSelection.SelectDashVideo(doc.RootElement.GetProperty("video"), 32);

        Assert.Equal(120, bestId);
        Assert.Equal("4k", best.GetProperty("baseUrl").GetString());
        Assert.Equal(new[] { 120 }, qualities.Select(q => q.qn).ToArray());
    }

    [Fact]
    public void SelectDashVideo_只有不可渲染档时才退回最高档()
    {
        using var doc = JsonDocument.Parse("""
            {"video":[{"id":126,"codecs":"avc1","baseUrl":"dv"}]}
            """);

        var (best, bestId, qualities) =
            ApiClient.PlayUrlSelection.SelectDashVideo(doc.RootElement.GetProperty("video"), 32);

        Assert.Equal(126, bestId);
        Assert.Equal("dv", best.GetProperty("baseUrl").GetString());
        Assert.Empty(qualities);
    }

    [Fact]
    public void SelectAudio_自动档优先无损()
    {
        var aac = new ApiClient.AudioCandidate { Id = 30280, Bandwidth = 200, Urls = { "a" } };
        var dolby = new ApiClient.AudioCandidate
        {
            Id = 30250,
            Bandwidth = 300,
            FromDolby = true,
            Urls = { "d" }
        };
        var flac = new ApiClient.AudioCandidate
        {
            Id = 30251,
            Bandwidth = 400,
            FromFlac = true,
            Urls = { "f" }
        };

        var best = ApiClient.PlayUrlSelection.SelectAudio(
            new List<ApiClient.AudioCandidate> { aac, dolby, flac }, AudioTier.Auto);

        Assert.Same(flac, best);
    }

    [Fact]
    public void SelectAudio_指定132K_优先更低档而不是更高档()
    {
        var aac192 = new ApiClient.AudioCandidate { Id = 30280, Bandwidth = 200, Urls = { "192" } };
        var aac64 = new ApiClient.AudioCandidate { Id = 30216, Bandwidth = 100, Urls = { "64" } };

        var best = ApiClient.PlayUrlSelection.SelectAudio(
            new List<ApiClient.AudioCandidate> { aac192, aac64 }, AudioTier.Aac132);

        Assert.Same(aac64, best);
    }

    [Fact]
    public void MergeMenu_DASH目录优先_并补上实际档位()
    {
        var catalog = new List<(int qn, string label)> { (120, "4K"), (80, "1080P") };
        var fallback = new List<(int qn, string label)> { (64, "720P"), (16, "360P") };

        var menu = ApiClient.PlayUrlSelection.MergeMenu(catalog, fallback, 64);

        Assert.Equal(new[] { 120, 80, 64 }, menu.Select(q => q.qn).ToArray());
    }

    [Fact]
    public void MergeMenu_目录为空时用durl列表并过滤不可渲染档()
    {
        var fallback = new List<(int qn, string label)> { (126, "杜比视界"), (64, "720P") };

        var menu = ApiClient.PlayUrlSelection.MergeMenu(null, fallback, 64);

        Assert.Equal(new[] { 64 }, menu.Select(q => q.qn).ToArray());
    }
}

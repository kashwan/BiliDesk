using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// BufferPolicy: 用户“缓冲”设置最终如何变成 mpv 的前向 cache-secs / 前后字节上限。
/// 这些值决定“设置页的缓冲到底有没有生效”，所以按媒体类型逐档锁住。
/// </summary>
public class BufferPolicyTests
{
    [Fact]
    public void 自动点播给1秒前向与64MiB前后缓存()
    {
        var plan = BufferPolicy.Resolve(BufferMediaKind.VodDash, "https://example.com/v.m4s",
            shortVideo: false, userMs: 1000, auto: true);

        Assert.Equal(1.0, plan.ForwardCacheSeconds, 3);
        Assert.Equal(1000, plan.NetworkCachingMs);
        Assert.Equal(64, plan.DemuxerMaxBytesMb);
        Assert.Equal(64, plan.DemuxerMaxBackBytesMb);
    }

    [Fact]
    public void 自动直播给3秒前向但不要回退缓存()
    {
        var plan = BufferPolicy.Resolve(BufferMediaKind.Live, "https://live.bilibili.com/x.flv",
            shortVideo: false, userMs: 1000, auto: true);

        Assert.Equal(3.0, plan.ForwardCacheSeconds, 3);
        Assert.Equal(32, plan.DemuxerMaxBytesMb);
        Assert.Equal(0, plan.DemuxerMaxBackBytesMb);
    }

    [Fact]
    public void 听视频音轨给2秒前向与小内存上限()
    {
        var plan = BufferPolicy.Resolve(BufferMediaKind.ListenAudio, "https://example.com/a.m4s",
            shortVideo: false, userMs: 1000, auto: true);

        Assert.Equal(2.0, plan.ForwardCacheSeconds, 3);
        Assert.Equal(16, plan.DemuxerMaxBytesMb);
        Assert.Equal(16, plan.DemuxerMaxBackBytesMb);
    }

    [Fact]
    public void 极短片自动档封顶到1秒与小缓存()
    {
        var plan = BufferPolicy.Resolve(BufferMediaKind.VodDash, "https://example.com/short.m4s",
            shortVideo: true, userMs: 3000, auto: true);

        Assert.Equal(1.0, plan.ForwardCacheSeconds, 3);
        Assert.Equal(16, plan.DemuxerMaxBytesMb);
    }

    [Fact]
    public void 手动300ms点播真正传给mpv()
    {
        var plan = BufferPolicy.Resolve(BufferMediaKind.VodDash, "https://example.com/v.m4s",
            shortVideo: false, userMs: 300, auto: false);

        Assert.Equal(0.3, plan.ForwardCacheSeconds, 3);
        Assert.Equal(300, plan.NetworkCachingMs);
        Assert.Equal(64, plan.DemuxerMaxBackBytesMb);
    }

    [Fact]
    public void 手动直播仍有2秒保底()
    {
        var plan = BufferPolicy.Resolve(BufferMediaKind.Live, "https://live.bilibili.com/x.flv",
            shortVideo: false, userMs: 300, auto: false);

        Assert.Equal(2.0, plan.ForwardCacheSeconds, 3);
        Assert.Equal(0, plan.DemuxerMaxBackBytesMb);
    }

    [Fact]
    public void 直播断流两次后加深缓存_并按host归因()
    {
        const string hostA = "https://cn-a.bilivideo.com/live/1.flv?expires=1";
        const string hostB = "https://cn-b.bilivideo.com/live/1.flv?expires=1";

        // 一次断流不算"线路劣化": 缓存不加。
        BufferPolicy.ReportLiveReconnect(hostA);
        Assert.Equal(3000, BufferPolicy.ResolveLiveCaching(hostA, 1000, auto: true));

        // 第二次才加深 1 秒。
        BufferPolicy.ReportLiveReconnect(hostA);
        Assert.Equal(4000, BufferPolicy.ResolveLiveCaching(hostA, 1000, auto: true));

        // 归因按 host: 另一条线路不受影响。
        Assert.Equal(3000, BufferPolicy.ResolveLiveCaching(hostB, 1000, auto: true));
    }
}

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
    public void 自动直播给2秒前向但不要回退缓存()
    {
        var plan = BufferPolicy.Resolve(BufferMediaKind.Live, "https://live.bilibili.com/x.flv",
            shortVideo: false, userMs: 1000, auto: true);

        Assert.Equal(2.0, plan.ForwardCacheSeconds, 3);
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
    public void 手动直播仍有1秒保底()
    {
        var plan = BufferPolicy.Resolve(BufferMediaKind.Live, "https://live.bilibili.com/x.flv",
            shortVideo: false, userMs: 300, auto: false);

        Assert.Equal(1.0, plan.ForwardCacheSeconds, 3);
        Assert.Equal(0, plan.DemuxerMaxBackBytesMb);
    }
}

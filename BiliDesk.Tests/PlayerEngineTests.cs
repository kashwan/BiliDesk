using System;
using BiliDesk.Playback;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>播放引擎抽象(feat/mpv-core)里与原生无关的那部分。</summary>
public class PlayerEngineTests
{
    [Fact]
    public void 位置事件按间隔节流()
    {
        var throttle = new TimeChangeThrottle(250);
        Assert.True(throttle.ShouldRaise(1000));
        Assert.False(throttle.ShouldRaise(1100));
        Assert.False(throttle.ShouldRaise(1249));
        Assert.True(throttle.ShouldRaise(1250));
    }

    [Fact]
    public void 节流复位后立刻可以再触发()
    {
        var throttle = new TimeChangeThrottle(250);
        Assert.True(throttle.ShouldRaise(1000));
        Assert.False(throttle.ShouldRaise(1010));
        throttle.Reset();
        Assert.True(throttle.ShouldRaise(1011));
    }

    [Fact]
    public void 播放请求默认值符合B站语义()
    {
        var media = new PlayerMedia { Kind = PlayerMediaKind.VodSingle, Url = "https://example.com/v.m4s" };
        Assert.Equal("https://www.bilibili.com/", media.Referer);
        Assert.Equal(1000, media.Buffer.NetworkCachingMs);
        Assert.Equal(1.0, media.Buffer.ForwardCacheSeconds, 3);
        Assert.Equal(64, media.Buffer.DemuxerMaxBytesMb);
        Assert.Equal(64, media.Buffer.DemuxerMaxBackBytesMb);
        Assert.Null(media.AudioUrl);
        Assert.False(media.IsLive);
    }

    [Fact]
    public void 媒体源形态在信任边界校验()
    {
        // DASH 双流必须给音轨: 缺了会在边界就报错, 而不是静默放成无声。
        Assert.Throws<ArgumentException>(() =>
            new PlayerMedia { Kind = PlayerMediaKind.VodDash, Url = "u" }.Validate());
        // 直播不接受独立音轨。
        Assert.Throws<ArgumentException>(() =>
            new PlayerMedia { Kind = PlayerMediaKind.Live, Url = "u", AudioUrl = "a" }.Validate());
        // 地址不能为空。
        Assert.Throws<ArgumentException>(() =>
            new PlayerMedia { Kind = PlayerMediaKind.VodSingle, Url = " " }.Validate());
        // 合法形态通过。
        new PlayerMedia { Kind = PlayerMediaKind.VodDash, Url = "u", AudioUrl = "a" }.Validate();
        new PlayerMedia { Kind = PlayerMediaKind.Live, Url = "u" }.Validate();
    }

}

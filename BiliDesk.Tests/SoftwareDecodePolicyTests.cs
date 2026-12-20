using BiliDesk.Playback;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>软解时帧级解码线程封顶逐区间钉住(核数 / 4 并夹在 2~4)。</summary>
public class SoftwareDecodePolicyTests
{
    [Fact]
    public void 十六核只给四条线程()
        => Assert.Equal(4, SoftwareDecodePolicy.ThreadCount(16));

    [Fact]
    public void 线程数永远不超过上下限()
    {
        for (var cores = 1; cores <= 256; cores++)
            Assert.InRange(SoftwareDecodePolicy.ThreadCount(cores),
                SoftwareDecodePolicy.MinThreads, SoftwareDecodePolicy.MaxThreads);
    }

    [Fact]
    public void 小核数至少留两条线程()
    {
        Assert.Equal(2, SoftwareDecodePolicy.ThreadCount(1));
        Assert.Equal(2, SoftwareDecodePolicy.ThreadCount(4));
        Assert.Equal(2, SoftwareDecodePolicy.ThreadCount(8));
    }

    [Fact]
    public void 拿不到核数时按最小值兜底()
    {
        Assert.Equal(SoftwareDecodePolicy.MinThreads, SoftwareDecodePolicy.ThreadCount(0));
        Assert.Equal(SoftwareDecodePolicy.MinThreads, SoftwareDecodePolicy.ThreadCount(-1));
    }
}

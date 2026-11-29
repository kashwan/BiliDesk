using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

public class SeekLandingPolicyTests
{
    [Theory]
    [InlineData(4_129_817L, 4_129_817L, 3_000L, true)]
    [InlineData(4_129_817L, 4_126_817L, 3_000L, true)]
    [InlineData(4_129_817L, 4_126_816L, 3_000L, false)]
    [InlineData(-1L, 0L, 3_000L, false)]
    public void 位置贴近目标判定(long observed, long target, long tolerance, bool expected)
        => Assert.Equal(expected, SeekLandingPolicy.IsPinnedNearTarget(observed, target, tolerance));

    [Theory]
    [InlineData(0L, true)]
    [InlineData(29_999L, true)]
    [InlineData(30_000L, false)]
    public void 耐心窗口边界(long ageMs, bool expected)
        => Assert.Equal(expected, SeekLandingPolicy.ShouldWaitForLanding(true, ageMs));

    [Fact]
    public void 没到目标不进入耐心等待()
        => Assert.False(SeekLandingPolicy.ShouldWaitForLanding(false, 1_000));

    [Theory]
    [InlineData(false, false, false, false, true, true)]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, false, false, false, true, false)]
    [InlineData(false, true, false, false, true, false)]
    [InlineData(false, false, true, false, true, false)]
    [InlineData(false, false, false, true, true, false)]
    public void 耐心耗尽后的重建预算(
        bool alreadyRebuilt, bool reliableSource, bool isLive, bool isLocal, bool hasSource, bool expected)
        => Assert.Equal(expected, SeekLandingPolicy.ShouldRebuildAfterPatience(
            pinnedNearTarget: true,
            seekAgeMs: SeekLandingPolicy.PatienceMs,
            alreadyRebuilt: alreadyRebuilt,
            reliableSource: reliableSource,
            isLive: isLive,
            isLocal: isLocal,
            hasSource: hasSource));

    [Fact]
    public void 耐心未耗尽不重建()
        => Assert.False(SeekLandingPolicy.ShouldRebuildAfterPatience(
            true, SeekLandingPolicy.PatienceMs - 1, false, false, false, false, true));
}

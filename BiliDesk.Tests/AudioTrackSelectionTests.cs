using BiliDesk.Playback;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 音轨 id 选择与 aid 解析。锁住两条会让人"彻底没声音"的坑:
///   · 不能用 0 当音轨 id(真实音轨 id 从 1 开始, 写 0 会被拒);
///   · 负值(禁用哨兵)永远不能当候选。
/// </summary>
public class AudioTrackSelectionTests
{
    [Fact]
    public void 优先选回正在播的那条()
    {
        Assert.Equal(2, AudioTrackSelection.Pick(new[] { 1, 2, 3 }, preferredId: 2));
    }

    [Fact]
    public void 偏好不在列表里时退回第一条真实音轨()
    {
        Assert.Equal(1, AudioTrackSelection.Pick(new[] { 1, 2, 3 }, preferredId: 9));
    }

    [Fact]
    public void 负值永远不作候选()
    {
        Assert.Equal(1, AudioTrackSelection.Pick(new[] { -1, 1 }, preferredId: -1));
        Assert.Equal(-1, AudioTrackSelection.Pick(new[] { -1 }, preferredId: -1));
        Assert.Equal(-1, AudioTrackSelection.Pick(null));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData(" 2 ", 2)]
    [InlineData("no", -1)]
    [InlineData("", -1)]
    [InlineData(null, -1)]
    [InlineData("-1", -1)]
    [InlineData("abc", -1)]
    public void aid属性字符串解析成轨道id(string? aid, int expected)
    {
        Assert.Equal(expected, AudioTrackSelection.ParseAid(aid));
    }
}

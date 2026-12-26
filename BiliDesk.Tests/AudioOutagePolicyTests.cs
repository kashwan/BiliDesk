using BiliDesk.Playback;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 音频掉线自愈的判定规则。
///
/// 锁住的行为契约: 正常播放不动手、纯视频天然免疫、起播/暂停/拖动不计时、
/// 掉线持续够久先重选音轨再重建、预算用完放弃。
/// 判据全部来自 mpv 的观察属性（可用音轨数 / aid / current-ao），不依赖 VLC 的
/// Volume&lt;0 或 AudioTrackCount&gt;1 —— 那两条在 mpv 上恒不成立。
/// </summary>
public class AudioOutagePolicyTests
{
    [Fact]
    public void 音轨正常时不动作()
    {
        var p = new AudioOutagePolicy();
        for (var i = 0; i < 20; i++)
        {
            var a = p.Tick(i * 1_000L, eligible: true, audioTrackIds: 1, aid: 1, currentAo: "wasapi");
            Assert.Equal(AudioOutageAction.None, a);
        }
        Assert.True(p.SawAudio);
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 纯视频从未有过音频链时不动作()
    {
        var p = new AudioOutagePolicy();
        for (var i = 0; i < 20; i++)
            Assert.Equal(AudioOutageAction.None,
                p.Tick(i * 1_000L, eligible: true, audioTrackIds: 0, aid: -1, currentAo: null));

        Assert.False(p.SawAudio);
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 暂停或拖动期间不计时()
    {
        var p = new AudioOutagePolicy();
        Assert.Equal(AudioOutageAction.None, p.Tick(0, true, 1, 1, "wasapi"));

        // 掉线但处于过渡期(eligible=false): 不能累计到 3s。
        for (var t = 1_000L; t <= 10_000; t += 1_000)
            Assert.Equal(AudioOutageAction.None, p.Tick(t, eligible: false, 0, -1, null));

        // 恢复合格后从 0 重新计时: 满 3s 才动作(音轨都没了 → 直接重建)。
        Assert.Equal(AudioOutageAction.None, p.Tick(11_000, true, 0, -1, null));
        Assert.Equal(AudioOutageAction.None, p.Tick(13_000, true, 0, -1, null));
        Assert.Equal(AudioOutageAction.Rebuild, p.Tick(14_000, true, 0, -1, null));
    }

    [Fact]
    public void 音轨被丢回未选中时直接重建而不是廉价重选()
    {
        // 有音轨但 aid 读回 -1(no): 廉价重选已在心跳里试过仍没回来, 再试没意义 → 直接 Rebuild。
        var p = new AudioOutagePolicy();
        Assert.Equal(AudioOutageAction.None, p.Tick(0, true, 1, 1, "wasapi"));
        Assert.Equal(AudioOutageAction.None, p.Tick(1_000, true, 1, -1, "wasapi"));
        Assert.Equal(AudioOutageAction.None, p.Tick(3_000, true, 1, -1, "wasapi"));
        Assert.Equal(AudioOutageAction.Rebuild, p.Tick(4_000, true, 1, -1, "wasapi"));
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(1, p.Rebuilds);
    }

    [Fact]
    public void 音频输出掉了先做廉价重选音轨()
    {
        // 音轨还选着、只是 current-ao 变空: 重选音轨触发重新协商, 不动 input。
        var p = new AudioOutagePolicy();
        Assert.Equal(AudioOutageAction.None, p.Tick(0, true, 1, 1, "wasapi"));
        Assert.Equal(AudioOutageAction.None, p.Tick(1_000, true, 1, 1, null));
        Assert.Equal(AudioOutageAction.None, p.Tick(3_000, true, 1, 1, null));
        Assert.Equal(AudioOutageAction.SoftReset, p.Tick(4_000, true, 1, 1, null));
        Assert.Equal(1, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 重建预算用完就放弃()
    {
        var p = new AudioOutagePolicy();
        Assert.Equal(AudioOutageAction.None, p.Tick(0, true, 1, -1, "wasapi"));

        // 第 1 次 Rebuild(沉降 4s)
        Assert.Equal(AudioOutageAction.Rebuild, p.Tick(4_000, true, 1, -1, "wasapi"));
        // 沉降期内不判
        Assert.Equal(AudioOutageAction.None, p.Tick(6_000, true, 1, -1, "wasapi"));
        // 沉降后重新累计 3s → 第 2 次 Rebuild
        Assert.Equal(AudioOutageAction.None, p.Tick(9_000, true, 1, -1, "wasapi"));
        Assert.Equal(AudioOutageAction.Rebuild, p.Tick(12_000, true, 1, -1, "wasapi"));
        // 沉降后再掉线 → 预算用完 → GiveUp
        Assert.Equal(AudioOutageAction.None, p.Tick(18_000, true, 1, -1, "wasapi"));
        Assert.Equal(AudioOutageAction.GiveUp, p.Tick(21_000, true, 1, -1, "wasapi"));
        Assert.Equal(2, p.Rebuilds);

        // 放弃之后不再反复要重建。
        Assert.True(p.GaveUp);
        Assert.Equal(AudioOutageAction.None, p.Tick(40_000, true, 0, -1, null));
    }

    [Fact]
    public void 换片复位后重新拥有预算()
    {
        var p = new AudioOutagePolicy();
        Assert.Equal(AudioOutageAction.None, p.Tick(0, true, 1, -1, "wasapi"));
        Assert.Equal(AudioOutageAction.Rebuild, p.Tick(4_000, true, 1, -1, "wasapi"));
        p.Reset();
        Assert.Equal(0, p.Rebuilds);
        Assert.False(p.SawAudio);
        Assert.False(p.GaveUp);

        // 新片重新武装: 先看到音频链, 再掉线才会动作。
        Assert.Equal(AudioOutageAction.None, p.Tick(0, true, 1, 1, "wasapi"));
        Assert.Equal(AudioOutageAction.None, p.Tick(1_000, true, 1, 1, null));
        Assert.Equal(AudioOutageAction.SoftReset, p.Tick(5_000, true, 1, 1, null));
    }

    [Fact]
    public void 连续健康够久后复位预算()
    {
        var p = new AudioOutagePolicy();
        Assert.Equal(AudioOutageAction.None, p.Tick(0, true, 1, -1, "wasapi"));
        Assert.Equal(AudioOutageAction.Rebuild, p.Tick(4_000, true, 1, -1, "wasapi"));
        Assert.Equal(1, p.Rebuilds);

        // 健康 20s 后预算归零: 之后新的独立故障还能再救。
        for (var t = 8_000L; t <= 30_000; t += 1_000)
            Assert.Equal(AudioOutageAction.None, p.Tick(t, true, 1, 1, "wasapi"));

        Assert.Equal(AudioOutageAction.None, p.Tick(31_000, true, 1, -1, "wasapi"));
        Assert.Equal(AudioOutageAction.Rebuild, p.Tick(35_000, true, 1, -1, "wasapi"));
        // 健康 20s 后预算已归零, 所以这次重建后计数是 1(而不是接着之前的 2)。
        Assert.Equal(1, p.Rebuilds);
    }
}

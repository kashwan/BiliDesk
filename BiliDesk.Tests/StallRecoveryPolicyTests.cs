using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「播放中途卡顿自愈」的决策规则(2026-11-14, issue #81)。
///
/// 这里锁住的是**行为契约**: 什么时候只提示、什么时候真的重建 input、
/// 最多重建几次、以及"位置一动就把预算还回去"。真实时间轴由播放器 500ms 心跳驱动,
/// 所以测试里直接喂毫秒时间戳 —— 不需要真的等。
/// </summary>
public class StallRecoveryPolicyTests
{
    [Fact]
    public void 前六秒保持安静()
    {
        var p = new StallRecoveryPolicy();
        Assert.Equal(StallRecoveryAction.None, p.Tick(0, frozen: true, recoverable: true));
        Assert.Equal(StallRecoveryAction.None, p.Tick(3_000, frozen: true, recoverable: true));
        Assert.Equal(StallRecoveryAction.None, p.Tick(5_999, frozen: true, recoverable: true));
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 六秒开始提示_十秒才重建()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true);

        Assert.Equal(StallRecoveryAction.ShowHint, p.Tick(StallRecoveryPolicy.HintAfterMs, true, true));
        Assert.Equal(StallRecoveryAction.ShowHint, p.Tick(9_000, true, true));
        Assert.Equal(0, p.Rebuilds);   // 还没到 10 秒, 绝不能动播放器

        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(StallRecoveryPolicy.RebuildAfterMs, true, true));
        Assert.Equal(1, p.Rebuilds);
        Assert.False(p.GaveUp);
    }

    [Fact]
    public void 重建后按退避重试_最多三次然后放弃()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true);

        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_000, true, true));      // 第 1 次
        Assert.Equal(StallRecoveryAction.None, p.Tick(11_000, true, true));         // 退避中
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(18_000, true, true));      // 第 2 次(+8s)
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(33_000, true, true));      // 第 3 次(+15s)
        Assert.Equal(3, p.Rebuilds);

        Assert.Equal(StallRecoveryAction.GiveUp, p.Tick(58_000, true, true));       // +25s 仍是冻的
        Assert.True(p.GaveUp);
        // 放弃之后不再反复要重建(避免 UI 被反复刷成失败态)
        Assert.Equal(StallRecoveryAction.None, p.Tick(90_000, true, true));
    }

    [Fact]
    public void 位置一推进就还清重建预算()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true);
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_000, true, true));
        Assert.Equal(1, p.Rebuilds);

        p.OnAdvance();     // 画面回来了
        Assert.False(p.IsFrozen);
        Assert.Equal(0, p.Rebuilds);

        // 下一次卡顿重新拥有完整的 3 次机会
        p.Tick(100_000, true, true);
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(110_000, true, true));
        Assert.Equal(1, p.Rebuilds);
    }

    [Fact]
    public void 不可动播放器时只提示不重建()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true);
        // 用户正在拖进度条 / 播放器不在可恢复状态
        Assert.Equal(StallRecoveryAction.ShowHint, p.Tick(10_000, true, recoverable: false));
        Assert.Equal(0, p.Rebuilds);

        // 条件恢复后立刻补上重建
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_500, true, recoverable: true));
    }

    [Fact]
    public void 缓存还在增长时不累积冻结时间也不重建()
    {
        var p = new StallRecoveryPolicy();
        // mpv 的 paused-for-cache 期间位置本来就不动; 缓存在涨 = 正常缓冲, 不能当卡死。
        for (var t = 0; t <= 60_000; t += 1_000)
            Assert.Equal(StallRecoveryAction.None,
                p.Tick(t, frozen: true, recoverable: true, cacheProgressing: true));
        Assert.Equal(0, p.Rebuilds);

        // 缓存停止增长后从头计时: 6s 提示, 10s 重建。
        Assert.Equal(StallRecoveryAction.None,
            p.Tick(61_000, frozen: true, recoverable: true, cacheProgressing: false));
        Assert.Equal(StallRecoveryAction.ShowHint,
            p.Tick(67_000, frozen: true, recoverable: true, cacheProgressing: false));
        Assert.Equal(StallRecoveryAction.Rebuild,
            p.Tick(71_000, frozen: true, recoverable: true, cacheProgressing: false));
        Assert.Equal(1, p.Rebuilds);
    }

    [Fact]
    public void 缓存恢复增长会暂停已经开始的冻结计时()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, frozen: true, recoverable: true);
        Assert.Equal(StallRecoveryAction.ShowHint,
            p.Tick(6_000, frozen: true, recoverable: true));

        // 缓存在第 7 秒又开始涨: 这次卡顿不再算数, 也不能累计到 10 秒就重建。
        Assert.Equal(StallRecoveryAction.None,
            p.Tick(7_000, frozen: true, recoverable: true, cacheProgressing: true));
        Assert.Equal(StallRecoveryAction.None,
            p.Tick(20_000, frozen: true, recoverable: true, cacheProgressing: true));
        Assert.Equal(0, p.Rebuilds);

        // 再次停住后从头计时。
        Assert.Equal(StallRecoveryAction.None,
            p.Tick(21_000, frozen: true, recoverable: true));
        Assert.Equal(StallRecoveryAction.ShowHint,
            p.Tick(27_000, frozen: true, recoverable: true));
        Assert.Equal(StallRecoveryAction.Rebuild,
            p.Tick(31_000, frozen: true, recoverable: true));
    }

    [Fact]
    public void 重建后缓存再次增长会把下一次重试继续推后()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true);
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_000, true, true));
        Assert.Equal(1, p.Rebuilds);

        // 新 input 开始缓冲且缓存在涨: 不但在退避中, 还要继续后推。
        Assert.Equal(StallRecoveryAction.None,
            p.Tick(12_000, true, true, cacheProgressing: true));
        Assert.Equal(StallRecoveryAction.None, p.Tick(15_000, true, true));
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(20_000, true, true));
        Assert.Equal(2, p.Rebuilds);
    }

    [Fact]
    public void 重建途中位置不再冻结不会清掉预算()
    {
        // 重建后 LibVLC 会先进入 Opening/Buffering, 位置本来就不动 —— 调用方会走
        // "不冻结"分支(OnUnfrozen)。它**不能**把重建次数清掉, 否则会无限重建。
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true);
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_000, true, true));
        Assert.Equal(1, p.Rebuilds);

        p.OnUnfrozen();
        Assert.False(p.IsFrozen);
        Assert.Equal(1, p.Rebuilds);   // 预算还在

        // 重新开始计时, 但仍受"第 1 次重建后的退避"约束
        Assert.Equal(StallRecoveryAction.None, p.Tick(12_000, true, true));
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(18_000, true, true));
        Assert.Equal(2, p.Rebuilds);
    }
}

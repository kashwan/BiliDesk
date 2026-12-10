using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// "进程被系统挂起(睡眠/待机) vs UI 线程被占" 的判据（2026-12-11 修假冻结）。
///
/// 背景：用户把应用留在后台、机器睡眠时，冻结看门狗与 UI 延迟监控都把"唤醒后迟到的
/// 一次采样"记成 5~46 秒的 UI 冻结，一晚刷出 520+ 条，把真实现场淹掉。
/// 这里只钉住纯数学部分；"有没有可见窗口"依赖 WPF，只能在实机验证。
/// </summary>
public class UiLivenessGateTests
{
    [Theory]
    [InlineData(1000, 1000, false)]   // 准时
    [InlineData(2999, 1000, false)]   // 3 倍以内: 正常调度抖动/一次掉帧
    [InlineData(3001, 1000, true)]    // 越过 3 倍: 按系统挂起处理
    [InlineData(60000, 1000, true)]   // 睡眠一分钟
    [InlineData(5000, 0, false)]      // 非法间隔: 不做判断
    public void 时间跳变超过三倍间隔算系统挂起(long deltaMs, int intervalMs, bool expect)
        => Assert.Equal(expect, UiLivenessGate.LooksLikeSuspend(deltaMs, intervalMs));
}

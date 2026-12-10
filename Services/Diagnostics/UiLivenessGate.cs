using System;
using System.Windows;

namespace BiliDesk.Services;

/// <summary>
/// "现在值得测 UI 活性吗" —— 冻结看门狗与 UI 延迟监控共用的前置闸门。
///
/// ## 为什么需要（2026-12-11 实机）
/// 用户把应用留在后台（或最小化到托盘）、机器随后进入睡眠 / Modern Standby：
/// 冻结看门狗派给 UI 线程的空操作要等**唤醒后**才回来，于是每醒一次就报一次
/// "UI 无响应 5~46 秒"，一晚刷出 520+ 条 —— 真实现场被彻底淹没，还会把人引向
/// "应用卡死"的错误结论（同一次会话的日志里，用户其实根本没操作）。
///
/// UI 活性只对"用户看得到的窗口"有意义：
///   · 一个可见且非最小化的窗口都没有 ⇒ 不测，并把已有基线重置；
///   · 两轮采样之间的时间跳变远大于间隔（睡眠/待机）⇒ 那不是 UI 占用，也重置。
///
/// ★ 两条判据缺一不可：只看可见性，托盘里也能被系统唤醒测到"冻结"；
///   只看时间跳变，窗口最小化时仍会持续采样、把无意义的数字写进统计。
/// </summary>
internal static class UiLivenessGate
{
    /// <summary>
    /// 两轮采样间隔超过"设定间隔的这么多倍"就按被系统挂起（睡眠/待机）处理，不算 UI 卡顿。
    /// 取值 3：正常调度抖动/一次掉帧远到不了 3 倍，而睡眠起来会跳几十秒到几分钟。
    /// </summary>
    internal const int SuspendGapFactor = 3;

    /// <summary>是否存在"可见且非最小化"的应用窗口（没有 ⇒ 不该测 UI 活性）。</summary>
    public static bool HasVisibleWindow()
    {
        try
        {
            var app = Application.Current;
            if (app == null) return true;   // 探针 / 测试宿主：不阻挡

            foreach (Window w in app.Windows)
            {
                if (w.IsVisible && w.WindowState != WindowState.Minimized) return true;
            }
            return false;
        }
        catch
        {
            // 窗口枚举失败不该让诊断停摆：宁可测，也别把真卡顿吞掉
            return true;
        }
    }

    /// <summary>这次采样间隔是否像"进程被系统挂起"（而不是 UI 线程被占）。纯函数，可单测。</summary>
    public static bool LooksLikeSuspend(long deltaMs, int intervalMs) =>
        intervalMs > 0 && deltaMs > intervalMs * (long)SuspendGapFactor;
}

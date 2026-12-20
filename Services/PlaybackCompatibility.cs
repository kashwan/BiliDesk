using System.Threading;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// 播放兼容性开关：进程级「本次运行强制软解」标记。
///
/// 画面冻在最后一帧、音频继续时，用软解重建能立刻恢复；但自动切换只是应急，软解更吃 CPU，
/// 是否永久关闭硬解仍留给用户在「设置 → 播放 → 硬件解码」决定，这里只影响当前进程。
/// 稳定播放够久后允许再试硬解，次数有上限（判据见 <see cref="Playback.SoftwareDecodeFallbackPolicy"/>）。
/// </summary>
public static class PlaybackCompatibility
{
    private static int _forceSoftwareDecode;
    private static int _retriesUsed;
    private static int _restoredSinceFallback;

    /// <summary>本次运行是否已经因为画面冻结切到软件解码。</summary>
    public static bool ForceSoftwareDecode => Volatile.Read(ref _forceSoftwareDecode) != 0;

    /// <summary>已经用掉几次「恢复硬解」的重试额度（诊断/日志用）。</summary>
    public static int RetriesUsed => Volatile.Read(ref _retriesUsed);

    /// <summary>播放是否应当走软件解码：用户显式选了软解，或本次运行已回退。</summary>
    public static bool ShouldDisableHardwareDecoding =>
        SettingsStore.Instance.HwdecMode == HwdecMode.No || ForceSoftwareDecode;

    /// <summary>本次运行改用软件解码（幂等；只在检测到画面冻结时调用）。</summary>
    public static void UseSoftwareDecode()
    {
        if (Playback.SoftwareDecodeFallbackPolicy.ShouldCountRetryFailure(
                Volatile.Read(ref _restoredSinceFallback) != 0))
        {
            Interlocked.Increment(ref _retriesUsed);
        }
        Interlocked.Exchange(ref _restoredSinceFallback, 0);
        Interlocked.Exchange(ref _forceSoftwareDecode, 1);
    }

    /// <summary>稳定播放够久之后，撤销强制软解、回到硬解（只影响之后新建的 input）。</summary>
    public static bool TryRestoreHardwareDecoding(long stablePlayMs)
    {
        if (!Playback.SoftwareDecodeFallbackPolicy.ShouldRestore(
                ForceSoftwareDecode, stablePlayMs, RetriesUsed))
            return false;

        Interlocked.Exchange(ref _restoredSinceFallback, 1);
        Interlocked.Exchange(ref _forceSoftwareDecode, 0);
        return true;
    }
}

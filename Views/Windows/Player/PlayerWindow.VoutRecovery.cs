using System;
using System.Threading.Tasks;
using System.Windows;
using BiliDesk.Playback;
using BiliDesk.Services;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{
    // ===== 画面输出冻结自愈(音频在走、画面不再出帧)与软解回退恢复 =====
    //
    // ★ 为什么不能只靠 DecodeErrorPolicy 的 mpv 日志判定: 画面冻住但解码器没报错时
    //   mpv 日志一切正常, time-pos 跟着音频继续走, 只有"已渲染帧序号"不再增长。
    //   这里改用 estimated-frame-number 采样判定画面是否还活着, 判定与预算全部在
    //   Playback/VoutFreezePolicy.cs(纯逻辑可单测), 本文件只负责采样与执行动作。

    /// <summary>帧序号采样间隔: 心跳 500ms, 这里降到 1 秒一次。</summary>
    private const int VoutSampleIntervalMs = 1000;

    /// <summary>画面冻结恢复时的加载文案。</summary>
    private const string VoutRecoveringText = "正在恢复画面…";

    private readonly VoutFreezePolicy _voutPolicy = new();
    private long _lastVoutSampleAt = -1;
    private bool _voutStatsUnavailableLogged;
    private bool _voutRecoveryInFlight;
    private bool _voutGiveUpToasted;

    /// <summary>本片已经稳定播放了多久(毫秒, 暂停/缓冲/跳转不计); 换片清零。</summary>
    private long _vodStableMs;
    private long _vodStableLastTick;

    private void ResetVoutFreezeForNewMedia()
    {
        _voutPolicy.Reset();
        _voutRecoveryInFlight = false;
        _lastVoutSampleAt = -1;
        _voutGiveUpToasted = false;
        _voutStatsUnavailableLogged = false;
        _vodStableMs = 0;
        _vodStableLastTick = 0;
    }

    /// <summary>每个 500ms 心跳采样一次帧序号, 交给 VoutFreezePolicy 判定。</summary>
    private void UpdateVoutFreezeDetector(bool inSeekGrace)
    {
        if (_closing || _engine == null) return;

        // 直播/聆听/播完没有「画面输出」语义: 直接清窗口, 不采样。
        if (_isLive || _isListenMode || _ended)
        {
            _voutPolicy.OnCannotSample();
            return;
        }

        var now = Environment.TickCount64;
        if (_lastVoutSampleAt >= 0 && now - _lastVoutSampleAt < VoutSampleIntervalMs) return;
        _lastVoutSampleAt = now;

        var eligible =
            _engine.IsPlaying
            && !_isSeeking && _pendingSeekMs < 0 && !inSeekGrace
            && !_switchingQuality && !_stallRecoveryInFlight && !_voutRecoveryInFlight
            // 拖窗口 / 全屏切换 / 布局沉降期间 vout 本来就可能短暂不出帧, 不算故障。
            && !_modalResizeInProgress && !_placementSettling
            && (LoadingOverlay == null || LoadingOverlay.Visibility != Visibility.Visible)
            && IsVisible && WindowState != WindowState.Minimized
            && IsActive;

        if (!eligible)
        {
            _voutPolicy.Tick(now, -1, 0, eligible: false);
            return;
        }

        var frame = _engine.FrameNumber;
        if (frame < 0)
        {
            _voutPolicy.OnCannotSample();
            return;
        }
        // VoutFreezePolicy 的计数参数是 int(init 时为了与 VLC 统计对齐); 这里夹取一下。
        var frameInt = frame > int.MaxValue ? int.MaxValue : (int)frame;
        var posMs = CurrentPlaybackMs();
        var action = _voutPolicy.Tick(now, frameInt, posMs, eligible: true);

        if (_voutPolicy.StatsUnavailable && !_voutStatsUnavailableLogged)
        {
            _voutStatsUnavailableLogged = true;
            PlayerLog.Write(
                $"[Vout] 未观察到帧序号增长, 统计可能不可用, 暂不自动恢复 pos={posMs}ms frame={frameInt}\n");
        }

        switch (action)
        {
            case VoutFreezeAction.Recover:
                PlayerLog.Write(
                    $"[Vout] 画面不再出帧: 第{_voutPolicy.Recoveries}次自动恢复 " +
                    $"pos={posMs}ms frame={frameInt} softDecode={PlaybackCompatibility.ForceSoftwareDecode}\n");
                _ = RecoverFromFrozenVoutAsync(posMs);
                break;

            case VoutFreezeAction.GiveUp:
                if (_voutGiveUpToasted) break;
                _voutGiveUpToasted = true;
                PlayerLog.Write(
                    $"[Vout] 自动恢复放弃(已恢复 {_voutPolicy.Recoveries} 次) pos={posMs}ms frame={frameInt}\n");
                Svc.Toast.Show(PlaybackCompatibility.ForceSoftwareDecode
                    ? "画面仍未恢复，请拖动进度条或重新打开视频"
                    : "画面仍未恢复，可在 设置 → 播放 里把硬件解码改为软件解码后重试");
                break;
        }
    }

    /// <summary>
    /// 画面冻结自愈: 把当前 input 用**软件解码**在原地重建, 从当前位置接上。
    /// 地址保鲜复用卡顿自愈那一套: 暂停期间 playurl 过期时先重取, 否则重建会 403。
    /// </summary>
    private async Task RecoverFromFrozenVoutAsync(long posMs)
    {
        if (_closing || _engine == null || _voutRecoveryInFlight || _stallRecoveryInFlight) return;

        var gen = _loadGen;
        _voutRecoveryInFlight = true;
        try
        {
            PlaybackCompatibility.UseSoftwareDecode();
            _engine.ForceSoftwareDecode = true;
            ShowLoading(VoutRecoveringText);
            ClearSeekWatchdog(hideBuffering: false);

            if (ShouldRefreshUrlBeforeRebuild())
            {
                await RefreshPlayUrlAsync();
                if (_closing || gen != _loadGen) return;
                if (_isSeeking || _pendingSeekMs >= 0) return;
            }

            RebuildMediaAndSeek(posMs, loadingText: VoutRecoveringText, retryOnFailure: true);
            // 新 input 的帧序号从 0 开始, 下一拍立即重新取基线。
            _lastVoutSampleAt = -1;
        }
        catch (Exception ex)
        {
            PlayerLog.Write($"[Vout] 自愈异常: {ex}\n");
        }
        finally
        {
            _voutRecoveryInFlight = false;
        }
    }

    /// <summary>
    /// 累计「已经稳定播了多久」, 够久就允许把强制软解撤掉、回到硬解(判据见 SoftwareDecodeFallbackPolicy)。
    /// 只在真的在播、且不在自愈/跳转中时累计; 恢复只影响之后新建的 input。
    /// </summary>
    private void NoteStablePlayback()
    {
        if (_engine == null) return;

        var now = Environment.TickCount64;
        var delta = _vodStableLastTick > 0 ? now - _vodStableLastTick : 0;
        _vodStableLastTick = now;

        if (_voutRecoveryInFlight || _isSeeking) return;
        bool playing;
        try { playing = _engine.IsPlaying; } catch { return; }
        if (!playing) return;

        _vodStableMs += delta;
        if (_vodStableMs < SoftwareDecodeFallbackPolicy.StablePlayMs) return;

        if (PlaybackCompatibility.TryRestoreHardwareDecoding(_vodStableMs))
        {
            _engine.ForceSoftwareDecode = false;
            PlayerLog.Write(
                $"[Vout] 稳定播放 {_vodStableMs / 60_000} 分钟 → 撤销强制软解, 之后新建的 input 回到硬解" +
                $"(已用重试 {PlaybackCompatibility.RetriesUsed}/{SoftwareDecodeFallbackPolicy.MaxRetries})\n");
        }
    }
}

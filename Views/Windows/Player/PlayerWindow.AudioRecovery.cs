using System;
using System.Threading.Tasks;
using System.Windows;
using BiliDesk.Playback;
using BiliDesk.Services;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{
    // ===== 音频掉线自愈: 有音频链 → 突然没了 → 重选音轨 / 重建 input =====
    //
    // ★ 判据全部来自 mpv 的观察属性(纯快照, 不碰原生接口), 见 AudioOutagePolicy:
    //   · track-list 里的可用音轨 id 数掉到 0 → 音频 ES 没了;
    //   · 有音轨但 aid 被丢回未选中(no) → 画面/时间/音量都正常、就是没声音,
    //     拖一下进度条才恢复(issue #150 现场)。
    //
    // ★ 与 VLC 版的差异: VLC 用 Volume<0 / AudioTrackCount>1 当指纹; mpv 的 volume 恒可读、
    //   track-list/count 含视频轨, 那两条判据在 mpv 上不成立(照搬会变成永不触发的死代码)。

    /// <summary>音频掉线采样间隔(毫秒): 心跳 500ms, 这里降到 1 秒一次。</summary>
    private const int AudioSampleIntervalMs = 1000;

    /// <summary>音频自愈检查的宽限期(毫秒): 重建 / 长按快进恢复 1x 之后, aout 与音轨枚举需要时间。</summary>
    private const int AudioHealGraceMs = 1500;

    /// <summary>音频掉线恢复时的加载文案。</summary>
    private const string AudioRecoveringText = "正在恢复声音…";

    private readonly AudioOutagePolicy _audioOutagePolicy = new();
    private long _lastAudioSampleAt = -1;
    private long _audioHealCheckAt = -1;
    private bool _audioRecoveryInFlight;
    private bool _audioOutageGiveUpToasted;

    private void ResetAudioOutageForNewMedia()
    {
        _audioOutagePolicy.Reset();
        _lastAudioSampleAt = -1;
        _audioHealCheckAt = -1;
        _audioRecoveryInFlight = false;
        _audioOutageGiveUpToasted = false;
    }

    /// <summary>每个 500ms 心跳采样一次音频链状态, 交给 AudioOutagePolicy 判定。</summary>
    private void UpdateAudioOutageDetector(bool inSeekGrace)
    {
        if (_closing || _engine == null) return;

        var now = Environment.TickCount64;
        if (_lastAudioSampleAt >= 0 && now - _lastAudioSampleAt < AudioSampleIntervalMs) return;
        _lastAudioSampleAt = now;

        // 顺带补一次"音轨被丢回未选中"的心跳检查(带 1.5s 宽限与"只在播放态查"的闸)。
        HealAudioIfDead("heartbeat");

        // 直播是单流、缓冲语义不同, 不纳入(直播断流由直播重连负责)。
        if (_isLive)
        {
            _audioOutagePolicy.Suspend();
            return;
        }

        var trackIds = _engine.AudioTrackIds.Length;
        var aid = AudioTrackSelection.ParseAid(_engine.AudioTrackId);
        var ao = _engine.CurrentAo;

        var eligible = false;
        try
        {
            eligible = _engine.IsPlaying
                       && !_isSeeking && _pendingSeekMs < 0 && !inSeekGrace
                       && !_switchingQuality && !_stallRecoveryInFlight
                       && !_audioRecoveryInFlight && !_ended;
        }
        catch { eligible = false; }

        var outage = _audioOutagePolicy.Tick(now, eligible, trackIds, aid, ao);
        if (outage != AudioOutageAction.None)
            ExecuteAudioOutageAction(outage, trackIds, aid, ao);
    }

    /// <summary>执行音频掉线兜底给出的动作。</summary>
    private void ExecuteAudioOutageAction(AudioOutageAction action, int trackIds, int aid, string? ao)
    {
        switch (action)
        {
            case AudioOutageAction.SoftReset:
                PlayerLog.Write(
                    $"[AudioOutage] 音频掉线(第{_audioOutagePolicy.SoftResets}次): 重选音轨 " +
                    $"tracks={trackIds} aid={aid} ao={ao ?? "?"} pos={CurrentPlaybackMs()}ms " +
                    $"listen={_isListenMode}\n");
                DiagnosticsState.Note($"音频掉线自愈: 重选音轨(第 {_audioOutagePolicy.SoftResets} 次)");
                if (!PerformAudioSoftReset())
                {
                    DiagnosticsState.Note("音频掉线自愈: 重选音轨失败，立即重建 input");
                    _ = RecoverFromAudioAsync(CurrentPlaybackMs());
                }
                break;

            case AudioOutageAction.Rebuild:
                var pos = CurrentPlaybackMs();
                PlayerLog.Write(
                    $"[AudioOutage] 音频掉线未恢复(第{_audioOutagePolicy.Rebuilds}次): 重建 input " +
                    $"tracks={trackIds} aid={aid} ao={ao ?? "?"} pos={pos} " +
                    $"url={HostOf(CurrentMediaUrl)}\n");
                DiagnosticsState.Note($"音频掉线自愈: 重建 input(第 {_audioOutagePolicy.Rebuilds} 次)");
                _ = RecoverFromAudioAsync(pos);
                break;

            case AudioOutageAction.GiveUp:
                if (_audioOutageGiveUpToasted) break;
                _audioOutageGiveUpToasted = true;
                PlayerLog.Write(
                    $"[AudioOutage] 自动恢复放弃(已重建 {_audioOutagePolicy.Rebuilds} 次) " +
                    $"tracks={trackIds} aid={aid} ao={ao ?? "?"}\n");
                DiagnosticsState.Note("音频掉线自愈放弃");
                Svc.Toast.Show("音频仍未恢复，请拖动进度条或重新打开视频");
                break;
        }
    }

    /// <summary>
    /// seek / 长按快进之后音轨偶发静默的兜底自愈。
    ///
    /// 检查判据(三个条件同时成立才动手, 宁可漏报不可误伤):
    ///   ① 在播放且不在拖动/等待 seek —— 排除过渡期;
    ///   ② 距上次检查超过宽限期 —— 避免对同一次过渡反复操作;
    ///   ③ 有可用音轨而 aid 未选中 —— "有轨道却没选"就是那个指纹。
    /// 修复动作 = 用真实音轨 id 重选回来(见 <see cref="AudioTrackSelection"/>)。
    /// </summary>
    private void HealAudioIfDead(string why)
    {
        if (_closing || _engine == null) return;
        // 预算用尽后不再每秒重选音轨(1.9.8 实机: GiveUp 后仍每 2 秒刷一条 [Audio] 自愈)。
        if (_audioOutagePolicy.GaveUp) return;
        var now = Environment.TickCount64;
        if (_audioHealCheckAt >= 0 && now - _audioHealCheckAt < AudioHealGraceMs) return;
        _audioHealCheckAt = now;
        try
        {
            if (!_engine.IsPlaying || _isSeeking || _pendingSeekMs >= 0) return;
            var ids = _engine.AudioTrackIds;
            if (ids.Length == 0) return;                       // 本来就没有音轨(纯视频/直播占位)
            if (AudioTrackSelection.ParseAid(_engine.AudioTrackId) >= 0) return;  // 音轨选着呢, 一切正常
            var targetId = AudioTrackSelection.Pick(ids);
            if (targetId < 0) return;                          // 没有任何真实音轨可选
            _engine.SetAudioTrack(targetId);
            PlayerLog.Write(
                $"[Audio] 自愈: 检出音轨掉线({why}, tracks={ids.Length}) → SetAudioTrack({targetId})\n");
        }
        catch { /* 播放器已失效就算了 */ }
    }

    /// <summary>
    /// 廉价音频重建: 重新选择音轨(先禁用再选回, 触发 mpv 重新协商音频链)。
    /// 不动 input、不动播放位置。
    ///
    /// ★ 这里**不能**写完就回读快照判“成不成功”: <c>aid</c> 的变更要等 mpv 推属性事件
    ///   才会落到快照, 同步读到的永远是旧值(几乎恒判失败) —— 那会让每次 SoftReset
    ///   白白升级成整条 input 重建。所以“动作已发出”就返回 true, 是否恢复交给下一次
    ///   <see cref="AudioOutagePolicy.Tick"/> 判定(预算在那里)。
    /// </summary>
    /// <returns>true = 重选动作已发出; false = 没东西可选/播放器已失效</returns>
    private bool PerformAudioSoftReset()
    {
        if (_engine == null) return false;
        try
        {
            var ids = _engine.AudioTrackIds;
            if (ids.Length == 0) return false;

            var current = AudioTrackSelection.ParseAid(_engine.AudioTrackId);
            var targetId = current >= 0 ? current : AudioTrackSelection.Pick(ids);
            if (targetId < 0) return false;

            if (current >= 0) _engine.SetAudioTrack(AudioTrackSelection.DisableTrackId);
            _engine.SetAudioTrack(targetId);
            PlayerLog.Write(
                $"[Audio] 已发重选音轨(tracks={ids.Length} current={current} target={targetId})\n");
            return true;
        }
        catch
        {
            return false;   /* 播放器已失效就算了, 交给重建兜底 */
        }
    }

    /// <summary>
    /// 音频自愈: 重建一条全新 input, 从当前位置接上 —— 等价于用户「退出视频重新进入」。
    /// 复用 <see cref="RebuildMediaAndSeek"/> 那条最成熟的重建路径(含地址保鲜、Stop 规则、聆听态选音轨)。
    /// </summary>
    private async Task RecoverFromAudioAsync(long posMs)
    {
        if (_closing || _engine == null || _audioRecoveryInFlight || _stallRecoveryInFlight) return;
        var gen = _loadGen;
        _audioRecoveryInFlight = true;
        try
        {
            ShowLoading(AudioRecoveringText);
            ClearSeekWatchdog(hideBuffering: false);

            // 地址过期时重建必 403 —— 与卡顿自愈同一套保鲜逻辑。
            if (ShouldRefreshUrlBeforeRebuild())
            {
                await RefreshPlayUrlAsync();
                if (_closing || gen != _loadGen) return;
                if (_isSeeking || _pendingSeekMs >= 0) return;
            }

            var resume = posMs > 0 ? posMs : (_lastKnownMs > 0 ? _lastKnownMs : 0);
            RebuildMediaAndSeek(resume, loadingText: AudioRecoveringText, retryOnFailure: true);
            _lastAudioSampleAt = -1;
        }
        catch (Exception ex)
        {
            PlayerLog.Write($"[AudioOutage] 自愈异常: {ex}\n");
        }
        finally
        {
            _audioRecoveryInFlight = false;
        }
    }
}

using System;
using BiliDesk.Playback;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{

    // ===== 播放期自愈: 视频流损坏重建 / 外挂音轨时间戳重置 / seek 静音 =====

    // ------------------------------------------------------------ seek 后音频自愈

    // ------------------------------------------------------------ 视频流损坏自愈(2026-11-22, mpv)
    //
    // ★ 症状(用户实测): 拖动进度条后, 画面停在最后一帧、声音继续 —— mpv 的音频时钟还在走。
    //   native log 里能看到视频那条连接 TLS reset 后重连, 音频流不受影响。
    //   VLC 的时间轴会跟着画面一起停, 原来的卡顿检测能兜住; mpv 不会。
    //   ⇒ 由引擎侧从 mpv/ffmpeg 的 warn 日志判定(解码连续报错 / 音画失步),
    //     见 DecodeErrorPolicy 与 MpvEngine.OnLogMessage。
    private long _videoStallRecoverAt = -1;

    private void HandleVideoStalled()
    {
        if (_closing || _isLive || _isLocalPlayback || _ended) return;
        if (_isSeeking || _pendingSeekMs >= 0) return;
        if (string.IsNullOrEmpty(_lastPlayUrl)) return;
        var now = Environment.TickCount64;
        if (_videoStallRecoverAt >= 0 && now - _videoStallRecoverAt < 30_000) return;
        _videoStallRecoverAt = now;
        var target = _lastKnownMs > 0 ? _lastKnownMs : 0;
        // ★ 不在 UI 线程现读 _engine.Diagnostics: 它是一串 mpv_get_property, 解码错误
        //   风暴期间会等核心锁, 把 UI 线程一起拖住(1.9.8 F3)。诊断行由 PlayerLog 已有的
        //   引擎日志覆盖, 这里只记重建事实。
        PlayerLog.Write($"[VideoStall] 解码报错/音画失步 → 重建自愈 at={target}ms\n");
        RebuildMediaAndSeek(target, loadingText: "正在恢复画面…");
    }

    // ------------------------------------------------------------ 外挂音轨时间戳重置自愈

    /// <summary>
    /// mpv 报 <c>Reset playback due to audio timestamp reset</c> 且紧跟着解码报错:
    /// 外挂音轨吐出了一个跨过 seek 点的陈旧包(|Δpts| ≥ 5s), mpv 于是
    /// <c>reset_playback_state()</c> —— 它重置了**视频解码器**却没有重新定位解复用器,
    /// 于是 HEVC 从 GOP 中间开始解码、缺参考帧。
    ///
    /// ★ 处理方式是**原地重 seek**: mpv 的 seek 会同时 seek 主 demuxer 和外挂音轨
    ///   (playloop.c 的 "Seek external, extra files too"), 陈旧包随之被丢掉。
    ///   比重建 input 便宜一个数量级(不新建 TLS、不重新 audio-add), 也不改变播放状态。
    /// ★ 预算在 <see cref="DecodeErrorPolicy"/> 里: 30s 内第 3 次就升级成
    ///   <see cref="HandleVideoStalled"/> 的重建, 不允许无限重 seek。
    /// </summary>
    private void HandleAudioPtsResetDamaged()
    {
        if (_closing || _isLive || _ended || _engine == null) return;
        // 已经在跳/正在重建: 那次 seek 本来就会冲掉陈旧包, 不必再叠一次。
        if (_isSeeking || _pendingSeekMs >= 0) return;

        var target = _lastKnownMs > 0 ? _lastKnownMs : _engine.TimeMs;
        // 位置拿不准(0)时宁可不动: 跳到 0 会把用户送回片头, 比不修还糟。
        // 这种情况下宽限窗过去后解码报错会照常升级成重建。
        if (target <= 0) return;
        PlayerLog.Write($"[AudioPts] 外挂音轨时间戳错乱已伤到视频 → 原地重 seek at={target}ms\n");
        try { _engine.SeekTo(target); } catch { return; }
        MarkSeekIssued(target);
    }

    // ------------------------------------------------------------ seek 静音

    /// <summary>跳转发出: 静音(记住原音量)。连续拖动时已静音则只更新心跳, 不覆盖原值。</summary>
    private void MuteForSeek()
    {
        if (_closing || _engine == null || _seekMuteSavedVolume >= 0) return;
        try
        {
            // 读权威值而不是原生 _engine.Volume: aout 未就绪时原生读回 -1, 会被 "v<=0" 误判成
            // "本来就静音" 而跳过, 恢复点也就不会把音量补写回 aout(见 _volumeCache 的说明)
            var v = _volumeCache;
            if (v <= 0) return;   // 本来就静音, 无事可做
            _seekMuteSavedVolume = v;
            _engine.Volume = 0;
        }
        catch { /* 播放器已失效就算了 */ }
    }

    /// <summary>画面确认到位(或放弃/换片/播完): 恢复跳转前的音量。
    ///
    /// ★★ 2026-10-31 补"写回被吞"的兜底: aout 未就绪时 libvlc_audio_set_volume 是
    ///   **静默丢弃**的(反编译 3.8.0 确认 setter 不看返回值), 而 seek 到位的那一刻
    ///   新 input 的 aout 可能刚好还没建好 —— 写回丢了, aout 就绪后音量停在 0,
    ///   表现就是"快进过去画面正常但一直没声"。所以写回后要读一次原生值核对,
    ///   读不回(-1)或没写上(≠v)就交给 <see cref="RestoreVolumeWhenReady"/> 延迟补写。</summary>
    private void RestoreVolumeAfterSeek()
    {
        if (_seekMuteSavedVolume < 0) return;
        var v = _seekMuteSavedVolume;
        _seekMuteSavedVolume = -1;
        _volumeCache = v;   // 静音期间滚轮/滑块一直在改权威值, 恢复时对齐一次, 防止两条账本漂移
        try
        {
            if (_engine == null) return;
            _engine.Volume = v;
            var applied = _engine.Volume;   // aout 未就绪时读回 -1
            if (applied != v)
            {
                _volumeRestoreDeadline = Environment.TickCount64 + VolumeRestoreTimeoutMs;
                PlayerLog.Write($"[Audio] 音量写回未生效(applied={applied}, want={v}) → 稍后补写\n");
            }
        }
        catch { }
    }

    /// <summary>音量补写的最长等待(毫秒): 超过就放弃(避免无限期挂着)。</summary>
    private const int VolumeRestoreTimeoutMs = 8000;

    /// <summary>音量补写的截止时刻(>0 表示有补写在排队, 见 RestoreVolumeWhenReady)。</summary>
    private long _volumeRestoreDeadline;

    /// <summary>补写已重试的次数(每次心跳 +1, 夹在超时内; 日志防刷)。</summary>
    private int _volumeRestoreTries;

    /// <summary>
    /// 心跳里调: seek 后音量写回被 aout 就绪窗口"吞掉"时的延迟补写。
    /// 只在 <see cref="_volumeRestoreDeadline"/> 排了队时才干活, 平时零开销。
    /// 超时放弃时按权威值再硬写一次 —— 哪怕这次仍被丢弃, 下一次 Playing/调音量也会对齐。
    /// </summary>
    private void RestoreVolumeWhenReady()
    {
        if (_volumeRestoreDeadline <= 0 || _closing || _engine == null) return;
        var now = Environment.TickCount64;
        try
        {
            var v = _volumeCache;
            if (v <= 0) { _volumeRestoreDeadline = 0; return; }   // 用户自己静音了, 收队
            if (_seekMuteSavedVolume >= 0) return;                // 新一轮 seek 静音接管了, 让位
            _engine.Volume = v;
            var applied = _engine.Volume;
            if (applied == v)
            {
                PlayerLog.Write($"[Audio] 音量补写成功(第{_volumeRestoreTries + 1}次尝试, v={v})\n");
                _volumeRestoreDeadline = 0;
                _volumeRestoreTries = 0;
                return;
            }
        }
        catch { _volumeRestoreDeadline = 0; _volumeRestoreTries = 0; return; }

        if (now >= _volumeRestoreDeadline)
        {
            // 超时: 别再耗着, 直接按权威值硬写一次然后收队(playing 事件还会再补一轮)
            try { _engine.Volume = _volumeCache; } catch { }
            PlayerLog.Write($"[Audio] 音量补写超时放弃(tried={_volumeRestoreTries + 1})\n");
            _volumeRestoreDeadline = 0;
            _volumeRestoreTries = 0;
            return;
        }
        _volumeRestoreTries++;
    }

}

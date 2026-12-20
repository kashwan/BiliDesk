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

    // ===== 倍速切换与「松手后静音」 =====

    // ------------------------------------------------------------ 倍速切换与"松手后静音"
    //
    // ★★★ 2026-10-16 定稿(实测见 .probes/bd-probe-rateguard2, 前面两次结论都有偏差, 以本条为准):
    //
    //  现象: 长按 2x 松手后, 会听到一小段"没有声音"。
    //
    //  根因: **libvlc 在 SetRate 生效时会丢弃整个音频输出缓冲**, 原生日志:
    //          playback way too late (~529-655ms): flushing buffers
    //        官方 flush 定义 = "discard all pending buffers and stop playback as soon as
    //        possible" ⇒ 待播音频被整体丢掉, 要重填才恢复出声。
    //        ★ 这是 **VLC 自身行为**, 不是本项目的代码 bug(探针裸调 libvlc 也复现)。
    //
    //  ★★ 但**这个代价比之前估计的小得多**: 真正的停顿只有 **0.25~0.5s**
    //     (base 变体两次实测: 停顿 0.25s / 0.50s, 松手后吞吐比 1.12 / 0.79)。
    //     曾经记成"约 2 秒"是**误读**: 松手瞬间 OS 缓冲里还排着已解码音频, 它仍以
    //     **2 倍速**播完(实测按住期间吞吐 = 正常 1x 的 3.4 倍)⇒ 听感像"还在快进",
    //     等它播空才轮到那一小段静音。**静音本身只有零点几秒。**
    //
    //  ★★★ 三个"缓解"手段全都**实测更糟**, 已被否掉(别再想):
    //    · 松手前先压音量再改 rate  → 停顿拉长到 2.25s, 吞吐比 0.01
    //    · 按住期间全程静音          → 停顿 2.00s, 吞吐比 0.27
    //    · 松手不改 rate 只补一次 seek → 停顿 1.50s
    //    ⇒ 什么都不做(base)就是最优。**不要去"治"那 0.3 秒。**
    //
    //  ★ 早期逐一实测过、确认**无效**的参数(别再重复): `--network-caching` 1000/3000/5000/6000、
    //    `--no-audio-time-stretch`(libvlc 级与 media 级; 该选项不生效, scaletempo 照旧加载)、
    //    `--aout=mmdevice / directsound / waveout / afile / amem`、`--clock-jitter=0`、
    //    `--clock-synchro=0`、Pause/Play 包住 SetRate、分两步换速率(flush 翻倍)、
    //    SetRate 后补 seek(flush 暴增)、Stop + 重建 Media(更差)、先压音量再 SetRate(同前)。
    //  ★ 也扫过 libvlccore/libvlc 的选项表: **没有**能调 aout 缓冲深度的开关
    //    (--audio-buffer / --aout-buffer / --mmdevice-buffer 等全部不存在)。
    //
    //  ⇒ 结论: 长按快进就用 SetRate。顺滑度是它天生就有的(与倍速按钮同款),
    //    代价只有松手后零点几秒静音 —— 换 seek 式反而会把顺滑度整个丢掉(实测用户反馈"画面和音频均卡顿")。


    /// <summary>当前遮罩是不是我们自己弹的"正在缓冲"/"正在重连"(据此判断能不能收掉)</summary>
    private bool IsShowingBuffering()
        => LoadingOverlay != null && LoadingText != null &&
           LoadingOverlay.Visibility == Visibility.Visible &&
           IsStallOverlayText(LoadingText.Text);

    /// <summary>
    /// 这两条文案都是"卡顿"这套机制自己弹的: 普通缓冲与"网络卡顿，正在重连…"。
    /// 收遮罩、遮罩安全网、文案升级都以它为准 —— 别去动"正在切换清晰度…"那些有自己生命周期的提示。
    /// </summary>
    private static bool IsStallOverlayText(string? text)
        => text == BufferingText || text == StallReconnectingText;

    /// <summary>
    /// 收起"正在缓冲"遮罩 —— **只收这一种**。
    /// 不能直接 HideLoading(): 此刻遮罩上可能写着"正在切换清晰度…""正在获取播放地址…",
    /// 那些有自己的生命周期, 被这里顺手收掉就会露出后面的黑屏。
    /// </summary>
    private void HideBufferingIfShown()
    {
        if (_closing) return;
        // mpv 正在等缓存时不要收: 否则直播的 500ms 心跳会每拍把它收掉(UpdateStallDetector
        // 对直播走 EndStallWatch), 用户看到的是“缓冲遮罩闪一下没了、画面还是卡的”。
        if (_mpvBuffering) return;
        if (IsShowingBuffering()) HideLoading();
    }

    /// <summary>
    /// mpv 原生缓冲状态(paused-for-cache): 是它在等缓存, 不是用户暂停。
    /// 只负责显示/收起“正在缓冲”; 暂停按钮、自愈预算各有各自的状态机, 这里不碰。
    /// </summary>
    private void OnEngineBufferingChanged(PlayerBufferingEventArgs e)
    {
        if (_closing) return;
        _mpvBuffering = e.Active;
        if (e.Active)
        {
            UpdateCacheProgress(e.Percent);
            if (_ended)
            {
                _mpvBuffering = false;
                return;
            }
            if (LoadingOverlay == null || LoadingText == null) return;
            if (LoadingOverlay.Visibility == Visibility.Visible)
            {
                // 只在“自己弹的缓冲/重连”或“正在跳转”上换成缓冲文案;
                // 不覆盖“正在切换清晰度/正在获取播放地址”这些有自己的生命周期。
                if (IsStallOverlayText(LoadingText.Text) ||
                    LoadingText.Text.StartsWith("正在跳转", StringComparison.Ordinal))
                {
                    SetLoadingText(BufferingText);
                }
                return;
            }
            ShowLoading(BufferingText);
            return;
        }

        _mpvCachePercent = -1;
        _mpvCachePercentAt = 0;
        HideBufferingIfShown();
    }

    /// <summary>
    /// mpv 的 playback-restart: 文件真正开始出帧, 或 seek 后播放恢复。
    /// 首帧计时与缓冲遮罩在这里收 —— FILE_LOADED 太早(只是文件读完, 画面还没出来)。
    /// </summary>
    private void OnEnginePlaybackRestarted()
    {
        if (_closing) return;
        if (_playWatch != null)
        {
            PlayerLog.Write($"[Timing] first-frame={_playWatch.ElapsedMilliseconds}ms\n");
            _playWatch = null;
        }
        // ★ 2026-12: mpv 的 playback-restart 是 seek 后真正的“画面恢复”信号。
        //   只在本次 seek 确实被 mpv 受理(EventSeek)且位置已贴近目标时提前收尾;
        //   初始文件的 playback-restart 没有 EventSeek, 不会误伤续播/看门狗。
        if (_pendingSeekMs >= 0 && _seekCommandSeen)
        {
            var target = _pendingSeekMs;
            long time;
            try { time = _engine.TimeMs; } catch { time = -1; }
            if (time >= 0 && SeekLandingPolicy.IsPinnedNearTarget(time, target, SeekSettledToleranceMs))
            {
                ClearSeekWatchdog();
                SyncProgressNow(seekConfirmed: true);
                PlayerLog.Write($"[Seek] playback-restart 确认落地 target={target}ms time={time}ms\n");
            }
        }
        _mpvBuffering = false;
        _mpvCachePercent = -1;
        _mpvCachePercentAt = 0;
        HideBufferingIfShown();
        // ★ IsPlaying 现在由快照派生(要求 !core-idle), 而 core-idle 到 playback-restart 才翻转 ——
        //   Playing(FILE_LOADED)那一刻它还是 true, 按钮会停在“播放”图标。
        //   这里补刷一次(暂停→恢复、起播、seek 落地都走这条路)。
        UpdatePlayButton();
    }

    /// <summary>
    /// 记录缓存百分比的变化。mpv 的 cache-buffering-state 只在变化时推一次;
    /// 上层用它判断“位置冻住但缓存在涨 = 正常缓冲”。
    /// </summary>
    private void UpdateCacheProgress(int percent)
    {
        if (percent < 0 || percent == _mpvCachePercent) return;
        _mpvCachePercent = percent;
        _mpvCachePercentAt = Environment.TickCount64;
    }

    /// <summary>缓存是否仍在增长(最近 <see cref="CacheProgressQuietMs"/> 内百分比变过)。</summary>
    private bool IsCacheProgressing()
        => _mpvBuffering && _mpvCachePercentAt > 0 &&
           Environment.TickCount64 - _mpvCachePercentAt < CacheProgressQuietMs;

}

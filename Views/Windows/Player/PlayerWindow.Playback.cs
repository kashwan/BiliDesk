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

    // ===== 播放控制: 播放/暂停、进度条、seek、尾部进度外推 =====

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_engine == null) return;

        // 已经播完了: 按播放键就是"重播"。LibVLC 到 EOF 之后直接 Play() 有时不会回到开头,
        // 显式把时间归零最稳。
        if (_ended)
        {
            RestartFromBeginning();
            return;
        }

        if (_engine.IsPlaying) _engine.Pause();
        else _engine.Resume();
        UpdatePlayButton();

        // 暂停是一次"自然的段落结束", 补报一次让云端记录的进度与用户当下的位置一致
        // (否则用户看到一半暂停去网页端, 只能续播到最多 15 秒前的旧位置)
        if (!_engine.IsPlaying) SyncProgressNow();
    }

    /// <summary>
    /// 从头重播(播完之后点播放键 / 点遮罩上的「重播」)。
    ///
    /// 这里**不能**只写 `_engine.SeekTo(0); _engine.Resume();` —— 那正是"点了重播没反应"的根因:
    /// LibVLC 到 EOF 之后, 那条 input 已经结束了, 对它发 seek 和 play 都会被丢掉
    /// (状态已经是 Ended, 不再处理控制指令)。所以必须**重新丢一条 Media 进去**,
    /// 让 LibVLC 起一个全新的 input —— 和"点另一个视频"走的是同一条路, 那条路一直是好的。
    ///
    /// 三个来源分别重建: 直播重新拉流、本地文件用 FromPath、在线视频重建音视频组合
    /// (DASH 的音轨是 input-slave 挂上去的, 不带上它重播就只有画面没有声音)。
    /// </summary>
    private void RestartFromBeginning()
    {
        if (_closing || _engine == null) return;
        // ★ 用户明确要重播: 把自动连播的倒计时收掉 —— 否则几秒后它又把画面换走,
        //   用户会以为"点重播没反应, 自己跳去别的视频了"。(那一条仍留在队列里。)
        CancelAutoPlayCountdown();
        // 用户明确要从头重播: 删除本机进度, 否则下次打开又跳回旧位置。
        if (!_isLive && !_isLocalPlayback)
            Svc.PlaybackProgress.MarkCompleted(_currentBvid, _currentCid);
        try
        {
            // ★ 先把"能不能重播"验完, 再动界面状态(2026-10-17 修"点重播黑屏"):
            //   早退发生在验完之后 —— 原来先清 `_ended` / 收起 EndOverlay 再验地址,
            //   于是地址取不到(直播失效、本地文件已被删)时直接 return:
            //   遮罩已经收起、"重播"按钮也没了, 手势层又还压着 EOF 那层不透明黑
            //   (见 OnEndReached), 而新 input 永远不会起来 ⇒ 屏幕上一片死黑,
            //   连重试的入口都没有。验不过就什么都不改, 让用户还能再点一次。
            if (_isLive)
            {
                // 直播没有"从头"的概念: 重新连一次拿一条新的流地址
                // (LoadLiveAsync 自己会重置遮罩与加载提示, 所以这里先不管本地状态)
                _ = LoadLiveAsync(_liveRoomId);
                return;
            }

            if (_isLocalPlayback)
            {
                var path = _lastPlayUrl;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                EnterReplayState();
                ShowLoading("正在重新播放…");
                // ★★★ 2026-11-19(issue #88「点重播偶尔失效」): EOF 后那条 input 停在 ENDED,
                //   LibVLC 3 会**直接忽略** play()。必须先 Stop, 与切清晰度/重建/换片同一条规则。
                try { _engine.Stop(); } catch { }
                // 2026-11-22(mpv): 本地文件直接交给引擎
                var local = BuildMedia(path, null);
                PlayMedia(local);
            }
            else
            {
                var url = _lastPlayUrl;
                if (string.IsNullOrEmpty(url)) return;
                EnterReplayState();
                // 给个加载提示: 重播要重新拉一次流, 几秒内不会有画面 ——
                // 没有提示的话用户会以为"点了没反应"(这正是之前那版的观感)。
                // 遮罩由 Playing 事件负责收起。
                ShowLoading("正在重新播放…");
                // ★★★ 2026-11-19(issue #88「点重播偶尔失效」): 必须先 Stop —— EOF 后的
                //   input 已结束, 直接 play() 会被 LibVLC 忽略(与重建/切清晰度同一条规则)。
                try { _engine.Stop(); } catch { }
                // ★ 聆听态下重播仍然只拉音轨: 重播是"再听一遍", 不该突然开始下视频。
                if (_isListenMode && !string.IsNullOrEmpty(_listenAudioUrl))
                    PlayMedia(BuildMedia(_listenAudioUrl!, null));
                else
                    PlayMedia(BuildMedia(url, _lastAudioUrl));
            }

            // ★★ 2026-10-17 删掉这里的 `MarkSeekIssued(0)`(重播曾报"无限缓冲 + 音频重复")。
            //   它是个**假跳转**: 重播并不需要 seek(新 Media 本来就从 0 开始), 却让看门狗
            //   以为"有一次跳到 0 的 seek 还没确认", 于是:
            //     ① 2.5s 内没到位就走重建分支 → RebuildMediaAndSeek(0) → **又建一次 Media**,
            //        第二次重新拉流 ⇒ 用户看到"进度条在跑、画面却一直缓冲"(无限缓冲);
            //     ② 两次 input 的音轨叠在一起 ⇒ "音频重复播放"。
            //   重播只需要把进度条/时间归零, 不需要任何 seek 机制。
            if (_progressTimer != null) _progressTimer.Interval = ProgressTickIdle;
            _pendingSeekMs = -1;
            _seekObservedMs = -1;
            _anchorMs = -1;
            _displayedMs = -1;
            UpdatePlayButton();
        }
        catch { /* 播放器可能已失效 */ }
    }

    /// <summary>
    /// 真正要起播一个新 input 了, 才把"已播完"这套状态收掉。
    ///
    /// ★★★ 2026-10-17 重播黑屏**真正的修法**在这里(前几次都修错了地方):
    ///   EOF 时 <see cref="OnEndReached"/> 把手势层压成不透明黑, 用来盖住已被拆掉的
    ///   vout HWND 露出的白底。**重播根本不需要那层黑** —— 新 input 的 vout 建好之前
    ///   只有几百毫秒, 而且那种情况下露出的是"背景白", 由 <see cref="LoadingOverlay"/>
    ///   (重播时已经显示"正在重新播放…")全程盖着, 手势层压根不必参与。
    ///   ⇒ 所以在**起播之前**就把手势层还原。原先指望 `Playing`/`Vout` 事后揭幕,
    ///   两者都不可靠: EOF 刻意不调 `_engine.Stop()`(见 OnEndReached), 那条 input 的 vout
    ///   可能并未被销毁, `Vout` 因而不发; 而 `Playing` 在 EOF→新 input 的状态切换里
    ///   也可能不再触发一次。结果黑层就永久留下了 —— 而它在 vout HWND **之上**,
    ///   于是"幕布后面视频正常播放"(用户原话)。
    ///   ★ 也解释了"双击全屏后恢复": 全屏必然重建 vout, 顺带把黑幕撤掉了。
    /// </summary>
    private void EnterReplayState()
    {
        _ended = false;
        HideEndPage();
        // 重播是同一片源的全新 input: 自救计数清零, 之后遇到提前 EOF 仍能续播
        _eofResumeCount = 0;
        _lastEofResumeMs = 0;
        _eofFallbackToStartTried = false;
        _eofSeekRebuildTried = false;
        // 卡顿自愈的 30s 节流同属"这一次尝试"
        _videoStallRecoverAt = -1;
        // 重播本来就是从头播: 任何残留的"起播后恢复进度"都必须作废。
        _resumeAfterSwitchMs = 0;
        _resumeIsSeekTarget = false;
        // "播完后的跳转"那个闸一并清掉: 重播之后用户又能正常拖进度条了。
        // (不清的话, 上一次"播完后点进度条"留下的闸会挡住之后的正常跳转。)
        _seekAfterEndedGuard = false;
        // 空降助手(2026-12-11): “已处理过的片段”也属于"这一次播放"。
        // ★ 不清的话循环重看第二遍时所有片段都会被当成处理过, 自动跳过静默失效
        //   (而用户看到的是"重播以后就不跳了", 像功能坏了)。
        _sponsorHandled.Clear();
        _lastSkipSegment = null;
    }
    private void OnReplayClick(object sender, RoutedEventArgs e) => RestartFromBeginning();

    /// <summary>强制上报一次当前进度(暂停 / 关闭窗口 / seek 确认落地时用), 绕过节流间隔判断</summary>
    /// <param name="seekConfirmed">
    /// true = 调用方刚刚确认 seek **真的落地**了, 此刻 _engine.TimeMs 是画面位置而不是受理回执,
    /// 因此可以无视"等待确认/宽限期"这两道闸。默认 false(暂停等常规路径)。
    /// </param>
    private void SyncProgressNow(bool seekConfirmed = false)
    {
        if (_closing || _engine == null) return;
        if (_aid <= 0 || _currentCid <= 0) return;
        // ★ 跳转还没确认时 _engine.TimeMs 只是受理回执, 不是真实进度(见 MaybeSyncProgress)。
        if (!seekConfirmed &&
            (_pendingSeekMs >= 0 || Environment.TickCount64 < _seekGraceUntil)) return;
        var progressMs = _engine.TimeMs;
        var progressSec = progressMs / 1000;
        // 暂停/拖动是"自然的段落结束", 本机记录也立即落盘。
        Svc.PlaybackProgress.SaveNow(_currentBvid, _currentCid, progressMs, _engine.LengthMs,
            _isLive, _isLocalPlayback);
        _ = Svc.HistorySync.ReportNowAsync(_aid, _currentCid, progressSec);
    }

    private void UpdatePlayButton()
    {
        if (_closing || BtnPlay == null) return;
        // 标准语义: 正在播放时显示"暂停"图标(双竖条), 停止/暂停时显示"播放"图标(三角)
        // 用矢量 Path 而非字体图标, 彻底避免字体缺失时显示为方块的问题
        BtnPlay.Content = _engine.IsPlaying ? CreatePauseIcon() : CreatePlayIcon();
        // 主窗口的「播放页」按钮靠这条通知切换声波律动(暂停时停在静态高度)。
        // 它只在值真的变了时才发事件, 所以放在这里不会跟着进度心跳反复触发。
        NotifyPlaybackStateChanged();
    }

    private static System.Windows.Shapes.Path CreatePlayIcon()
    {
        var geo = System.Windows.Media.Geometry.Parse("M 7,4 L 18,11 L 7,18 Z");
        geo.Freeze();
        return new System.Windows.Shapes.Path
        {
            Data = geo,
            Fill = Brushes.White,
            Width = 15,
            Height = 15,
            Stretch = System.Windows.Media.Stretch.Uniform
        };
    }

    private static System.Windows.Shapes.Path CreatePauseIcon()
    {
        var geo = System.Windows.Media.Geometry.Parse("M 5,4 L 9,4 L 9,18 L 5,18 Z M 12,4 L 16,4 L 16,18 L 12,18 Z");
        geo.Freeze();
        return new System.Windows.Shapes.Path
        {
            Data = geo,
            Fill = Brushes.White,
            Width = 15,
            Height = 15,
            Stretch = System.Windows.Media.Stretch.Uniform
        };
    }

    /// <summary>
    /// 当前播放位置(毫秒): 字幕、章节等"跟随播放位置"的纯显示共用这一处。
    ///
    /// ★ 只认合法的正数(0 与 libvlc 过渡期报的溢出值都不采信): 0 既可能是"真的在片头",
    ///   也可能是换清晰度/重建那一瞬的过渡值, 直接采信会让字幕/章节回跳到开头。
    ///   读不到时退回 <see cref="_lastKnownMs"/> —— 它由 TimeChanged 维护(只收合法值),
    ///   EOF 之后 `_engine.TimeMs` 归零时也靠它停在结尾(见该字段的说明)。
    /// ★ 原生读取可能刚好失效(重建/释放), 所有访问都包在 try 里。
    /// </summary>
    private long CurrentPlaybackMs()
    {
        try
        {
            if (_engine != null)
            {
                var t = _engine.TimeMs;
                if (t > 0 && t < 24L * 3600 * 1000) return t;
            }
        }
        catch
        {
            // 播放器正在重建/释放: 退回最后一次已知位置
        }
        return _lastKnownMs > 0 ? _lastKnownMs : 0;
    }

    private void UpdateProgressUi()
    {
        if (_closing || _engine == null) return;

        // ★ 直播弹幕时钟(2026-11-13, 2026-11-17 改为纯墙钟):
        //   直播的时间轴按块上报、带抖动、缓冲后会前跳, 每 500ms 拿它硬拽一次基准,
        //   表现就是弹幕"匀速走一小段再突然跳一截"(卡顿)。所以直播的标定路由
        //   CalibrateDanmakuClock 内的 `_dmClockLive` 直接短路 —— 不靠"DispatchDanmaku
        //   早退"来挡(2026-11-21 校准已从那里挪到 OnTimeChanged, 与弹幕开关无关)。
        //   直播弹幕是"到达即显示", 没有时间轴语义, 只要一个单调平滑的墙钟就够。
        //   ★ 这里只负责暂停/恢复的冻结(见 SetDanmakuClockRunning 的说明), 恢复后从冻结处续跑。
        if (_isLive)
        {
            try { SetDanmakuClockRunning(_engine.IsPlaying); }
            catch { /* 原生对象可能已失效 */ }
        }

        // 宽限期(SeekGraceMs): 这段时间内不回写进度条。等待期已由下面的看门狗分支挡住,
        // 这里只作为"看门狗提前放行"时的兜底 —— 见 SeekGraceMs 的说明。
        var inSeekGrace = Environment.TickCount64 < _seekGraceUntil;

        // 音频掉线自愈(挂 500ms 心跳, 采样内部降频到 1s)。
        UpdateAudioOutageDetector(inSeekGrace);

        // ---- 跳转看门狗: 目标迟迟没到位就重发 seek, 等待久了给缓冲提示 ----
        if (_pendingSeekMs >= 0 && !_isSeeking && !_ended && _engine.LengthMs > 0)
        {
            var now = Environment.TickCount64;
            var seekAgeMs = now - _seekIssuedAt;

            // ⚠ 这里踩过一个很隐蔽的坑(2026-09-25 实测):
            // LibVLC 的 Time **在 seek 指令发出的那一刻就跳成目标值**(实测 100ms 内),
            // 而此时的画面还冻在旧位置 —— 真正恢复画面要 0.4s(单文件)到 1.4s(DASH 双流)。
            // 所以"Time 接近目标"根本不能单独作为到位依据: 看门狗会在第一个心跳就判成功,
            // 后果有两个 ——
            //   1. 重发 seek 的分支永远不会执行(丢掉的 seek 没人救);
            //   2. "正在缓冲"提示永远不会弹(因为立刻就 return 了), 用户只能对着冻住的画面干等。
            // 正确的判据是"位置落在目标附近 **并且相对上一次观察真的动过**", 那才代表画面回来了。
            var time = _engine.TimeMs;
            var settled = IsSeekSettled(time, _pendingSeekMs, _seekObservedMs, !_engine.IsPlaying);

            // ★★ 2026-10-17 大修: 原来的判据只要求"远离起点 + 远离目标", 没有**上界**,
            //   结果把"seek 彻底失效、位置回到片子开头"误判成"落地但偏早", 于是收手不重试 ——
            //   这正是用户报的"拉过去又跳回去、画面卡住"(探针 bd-probe-seekstick 实测):
            //     拖到 329s → 落在 5.1s, 拖到 724s → 落在 11.1s, 拖到 988s → 落在 200s。
            //   而 `_seekFromMs` 当时是 3.4s / 8.9s / 198s, 用 `> 1500ms` 判"远离起点"轻而易举
            //   就成立 ⇒ 立刻被当成"落地偏早"认账。**判据缺的是"离目标不能太远"这个上界。**
            //
            //   真实"落地偏早"(DASH 分片边界)的偏差是**秒级**: 实测 60s→55.2s(4.8s)、
            //   150s→145.7s(4.3s); 而这次失效的偏差是 324s / 713s / 788s —— 差两个数量级。
            //   所以判据取"偏早不超过目标的 1/8 且不超过 30s": 正常偏早(几秒)仍被认账,
            //   跳到开头/跳到很远的地方则一律判为"没落地", 交给看门狗重发。
            //
            // ★ 为什么上界要用**相对目标的比例**而不是固定值: 目标可能在 5 分钟处也可能在
            //   20 分钟处, 固定 30s 对短跳转太松(5s 目标偏 25s = 完全跑偏却仍认账)。
            var earlyBy = _pendingSeekMs - time;                 // >0 表示落在目标之前
            var earlyUpper = Math.Min(SeekLandingMaxEarlyMs,
                                      Math.Max(SeekLandingMinEarlyMs, _pendingSeekMs / 8));
            var farFromBoth = _seekFromMs >= 0 &&
                              Math.Abs(time - _seekFromMs) > SeekLandingToleranceMs &&
                              Math.Abs(time - _pendingSeekMs) > SeekConfirmWindowMs;
            // ★ 只接受"落在目标之前、且偏早幅度在合理范围内"; 落在目标**之后**超窗也不算
            //   (那同样是跑偏, 该重试)
            var withinEarlyBand = earlyBy > SeekConfirmWindowMs && earlyBy <= earlyUpper;
            var landedElsewhere = farFromBoth && withinEarlyBand &&
                                  _seekElsewhereSeenMs >= 0 && time != _seekElsewhereSeenMs;
            _seekElsewhereSeenMs = farFromBoth ? time : -1;
            // ★ mpv 的 time-pos 有 250ms 节流, "冻结"判据用 15ms 会误伤正常播放。
            //   这里用"贴近目标且相较上一拍几乎没动"作为"已到目标刻度但还没出帧"的信号。
            var prevObserved = _seekObservedMs;
            var frozenSinceLastBeat = prevObserved >= 0 && Math.Abs(time - prevObserved) <= 15;
            var pinnedNearTarget = SeekLandingPolicy.IsPinnedNearTarget(
                time, _pendingSeekMs, SeekConfirmWindowMs);
            var pinnedAndFrozen = pinnedNearTarget && frozenSinceLastBeat;

            // ★★★ "落点弹回起点"的提前重建(2026-10-31 引入, 2026-11-05 修误判):
            //   DASH 双流上远跳偶尔整体失效, 落点直接弹回片子开头(或某个离目标极远的分片)。
            //   这种落点距目标分钟级, settled/landedElsewhere 都判不上, 只能干等
            //   3.5s×3 轮重发 + 一次重建 —— 期间进度条钉在目标、画面停在开头。
            //   ⇒ 判定"弹到天边去了"后直接重建, 不再走无意义的重发。
            //
            //   ★★ 但"弹回"必须**持续** <see cref="SeekBounceConfirmMs"/> 才作数:
            //   原来用"连续两次心跳(≈200ms)采样值不同"当判据, 会把 libvlc 受理 seek 后
            //   "先冲过目标、再回退 1.5s 慢慢爬回"的正常过渡误判成弹回 —— 重建 Media 又打断
            //   正在恢复的 input, 表现为用户报的"一直闪正在缓冲, 最后回到开头"。
            if (!settled && !landedElsewhere && !pinnedAndFrozen && farFromBoth && !_seekRebuildTried)
            {
                if (_seekBounceSeenMs < 0)
                {
                    _seekBounceSeenMs = time;
                    _seekBounceAt = now;
                }
                else if (now - _seekBounceAt >= SeekBounceConfirmMs)
                {
                    _seekRebuildTried = true;
                    var bounceTarget = _pendingSeekMs;
                    var bounceFrom = _seekFromMs;
                    // ★ 先换文案再清看门狗: ClearSeekWatchdog 默认会淡出遮罩, 紧跟着
                    //   RebuildMediaAndSeek 又淡入 —— 中间那 170ms 就是用户看到的"闪屏"。
                    //   保持遮罩可见、只换文案, 整个重建过程一张遮罩盖到底。
                    ShowLoading("正在跳转…");
                    ClearSeekWatchdog(hideBuffering: false);
                    PlayerLog.Write(
                        $"[Seek] 落点弹回别处(time={time}ms target={bounceTarget}ms from={bounceFrom}ms) → 重建 Media\n");
                    RebuildMediaAndSeek(bounceTarget);
                    return;
                }
            }
            else
            {
                _seekBounceSeenMs = -1;
                _seekBounceAt = -1;
            }

            _seekObservedMs = time;

            if (settled || landedElsewhere)
            {
                ClearSeekWatchdog();
                // 跳转**确认落地**后补报一次: 位置是真的, 可以立刻写本机/云端
                // (以前是在松手那一刻用受理回执报, 会写出一条从没播放过的进度)。
                SyncProgressNow(seekConfirmed: true);
            }
            else if (!_isReliableSeekSource &&
                     SeekLandingPolicy.ShouldWaitForLanding(pinnedAndFrozen, seekAgeMs))
            {
                // 只有不可靠的远端 DASH 需要耐心窗口: 可靠源/本地一发就位, 等 30s 只是干等。
                if (LoadingOverlay != null && LoadingText != null &&
                    (LoadingOverlay.Visibility == Visibility.Collapsed || LoadingText.Text != BufferingText))
                    ShowLoading(BufferingText);
                return;
            }
            else if (SeekLandingPolicy.ShouldRebuildAfterPatience(
                         pinnedAndFrozen, seekAgeMs, _seekRebuildTried,
                         _isReliableSeekSource, _isLive, _isLocalPlayback,
                         !string.IsNullOrEmpty(_lastPlayUrl)))
            {
                _seekRebuildTried = true;
                var patientTarget = _pendingSeekMs;
                ShowLoading("正在跳转…");
                ClearSeekWatchdog(hideBuffering: false);
                PlayerLog.Write(
                    $"[Seek] 已到目标刻度但 {SeekLandingPolicy.PatienceMs / 1000}s 未恢复画面 " +
                    $"(time={time}ms target={patientTarget}ms reliable={_isReliableSeekSource}) → 重建 Media\n");
                RebuildMediaAndSeek(patientTarget);
                return;
            }
            else if (pinnedAndFrozen && seekAgeMs >= SeekLandingPolicy.PatienceMs)
            {
                // 可靠源/本地/已用过重建预算: 不再发 exact seek, 如实停在目标刻度, 避免越救越回 0。
                ClearSeekWatchdog();
                SyncProgressNow(seekConfirmed: true);
            }
            else if (now >= _seekDeadline)
            {
                if (_seekRetries < SeekRetryMax)
                {
                    // seek 指令被 LibVLC 丢了: 重发一次(重发后位置会被重新 ack, 观察值也要清)
                    _seekRetries++;
                    _seekDeadline = now + SeekConfirmTimeoutMs;
                    _seekIssuedAt = now;
                    _seekObservedMs = -1;
                    _seekBounceSeenMs = -1;
                    _seekBounceAt = -1;
                    try { _engine.SeekTo(_pendingSeekMs); } catch { }
                }
                else if (!_seekRebuildTried && !_isReliableSeekSource &&
                         !string.IsNullOrEmpty(_lastPlayUrl))
                {
                    // ★★★ 2026-10-17 手术: 重发也救不回来时**重建一次**, 而不是收手。
                    //
                    //   实测(探针 bd-probe-muxed5, DASH+slave): 同一路连跳 90%/55%/80%
                    //   全部被 libvlc 丢掉(偏差 -1180s/-590s/-910s), 而"重发"实测同样无效
                    //   —— 那条 input 的解复用器已经认死了, 再发几次 Time 都一样。
                    //   重建 = 起一条全新 input, 这正是"换片/切清晰度"那条一直好用的路。
                    //
                    //   只对**不可靠源**做: 可靠源(合流单流)本就一发到位, 真走到这里
                    //   说明是网络卡顿, 重建只会白白打断播放。
                    _seekRebuildTried = true;
                    var target = _pendingSeekMs;
                    ShowLoading("正在跳转…");
                    ClearSeekWatchdog(hideBuffering: false);
                    RebuildMediaAndSeek(target);
                }
                else
                {
                    ClearSeekWatchdog();
                }
            }
            else if (now - _seekIssuedAt > SeekBufferingDelayMs &&
                     LoadingOverlay != null && LoadingText != null &&
                     LoadingOverlay.Visibility == Visibility.Collapsed &&
                     !_isLive && !_isLocalPlayback)
            {
                // 跳转后迟迟不到位: 与其让用户对着冻住的老画面干等, 不如把"视频开头那套"
                // 加载动画(转圈 + 颜文字)搬出来说清楚"在缓冲"。
                ShowLoading(BufferingText);
            }

            // 等待期间不回写进度条(目标位置已由 MarkSeekIssued 钉住), 时间文字同理
            return;
        }

        // ---- 播放中途卡顿(网络缓冲)检测: 与"跳转"无关, 纯播放中卡住 ----
        // ★ 兜底: seek 等待期间若流长变成 0(断流/EOF/重建), 上面那支看门狗不会再进来,
        //   _pendingSeekMs 会一直 >=0 卡住进度与卡顿自愈。超时后清掉, 让后续路径恢复。
        if (_pendingSeekMs >= 0 && _engine.LengthMs <= 0 &&
            Environment.TickCount64 - _seekIssuedAt > SeekLandingPolicy.PatienceMs)
        {
            PlayerLog.Write(
                $"[Seek] 等待期间流长变为 0, 超时清除看门狗 target={_pendingSeekMs}ms\n");
            ClearSeekWatchdog();
        }
        UpdateStallDetector(inSeekGrace);
        // ★ seek 后音量写回被 aout 就绪窗口吞掉的延迟补写(没排队时零开销)
        RestoreVolumeWhenReady();

        if (_engine.LengthMs > 0 && !inSeekGrace)
        {
            // ★ 进度条与时间文字必须同源(2026-10-01, 用户截图 24:43/24:49 实锤"进度条卡在
            //   最右端但时间还剩 6 秒"): 以前进度条用 `_engine.Position`, 时间文字用 `_engine.TimeMs`。
            //   尾部解复用把较短的那路流(DASH 的音轨)读完时, Position 会先飘到 ~1.0 而
            //   Time 还在走 —— 两源一错位, 进度条就"提前满格卡住"。统一从 Time 派生后
            //   两者的行为永远一致(播完钉满格的规则不变)。
            // Slider 0-1000, 按比例(_updatingSlider 防止回写触发 ValueChanged 造成 seek 循环)
            var ms = _ended ? _engine.LengthMs : GetDisplayedTimeMs(_engine.LengthMs);
            var pos = ms / (double)_engine.LengthMs; // 0.0~1.0
            if (_ended) pos = 1;
            if (!_isSeeking)
            {
                _updatingSlider = true;
                ProgressSlider.Value = pos * 1000;
                _updatingSlider = false;
            }
            TimeText.Text = $"{FormatClock(TimeSpan.FromMilliseconds(ms))} / " +
                            $"{FormatClock(TimeSpan.FromMilliseconds(_engine.LengthMs))}";
        }
    }

    // --- 尾部进度外推(输入停滞、解码缓冲还在播的那几秒) ---
    // DASH 双流在结尾会出现"Time 停滞几秒"的窗口: 输入线程在等另一路流/最后分片,
    // 而解码缓冲里的内容还在正常播。此时若如实显示, 进度条和时间会冻在最后 5~6 秒
    // (用户报的"进度条最后五秒卡住不动")。尾部(剩余 < TailQuietZoneMs)改用
    // "锚点 + 墙钟 × 倍速"外推显示; 走出尾部或 EOF(钉满格)时自动归位。
    // 中间卡住仍如实显示, 那是真缓冲, 骗用户没有意义。
    //
    // ★★ 外推的触发判据是"真实读数没追上显示值", **不是**"Time 一格不动"(2026-10-01
    //   第二次返工的教训): 第一版只认 Time 完全冻结, 但实测尾部停滞时时钟常常**每跳
    //   挪几十毫秒**—— 每次都算"在走", 外推永远不启动, 进度条就以 ~6% 的速度龟速爬,
    //   看起来照样是卡死。锚点方案对"完全冻结"和"龟速蠕动"一视同仁。
    /// <summary>外推锚点: 最后一次确认"真实读数追上显示"的位置(-1 = 尚未建立)。</summary>
    private long _anchorMs = -1;
    /// <summary>锚点对应的墙钟(毫秒, Environment.TickCount64)。</summary>
    private long _anchorWall;
    /// <summary>
    /// 上一次**显示**的进度。尾部只进不退的钳制基准(见 GetDisplayedTimeMs);
    /// seek / 换片时归零, 否则"从结尾往回跳转"会被钳在旧位置上。
    /// </summary>
    private long _displayedMs = -1;

    /// <summary>取"应该显示的播放位置": 正常时就是 _engine.TimeMs; 尾部按"锚点 + 墙钟×倍速"外推。</summary>
    private long GetDisplayedTimeMs(long lengthMs)
    {
        var t = _engine.TimeMs;
        var wall = Environment.TickCount64;

        // 非尾部 / 暂停: 如实显示, 锚点对齐当下(暂停时不积累外推量, 恢复后从暂停点继续)
        if (!_engine.IsPlaying || lengthMs - t >= TailQuietZoneMs)
        {
            _anchorMs = t;
            _anchorWall = wall;
            _displayedMs = t;
            return t;
        }

        long shown;
        if (t > _displayedMs)
        {
            // 真实读数追上/超过显示值: 以真实为准, 抬锚
            _anchorMs = t;
            _anchorWall = wall;
            shown = t;
        }
        else
        {
            // 真实读数落后(停滞/龟速/时钟回跳): 从锚点按墙钟外推, 封顶在片尾
            if (_anchorMs < 0) { _anchorMs = t; _anchorWall = wall; }
            var rate = _engine.Rate;
            if (rate <= 0) rate = 1.0f;
            shown = Math.Min(_anchorMs + (long)((wall - _anchorWall) * rate), lengthMs);
        }

        // ★ 只进不退: 时钟重锚/回跳不让显示跟着倒。真正允许倒退的路径
        //   (用户拖进度条、点重播、换片)都会先归零 _displayedMs / _anchorMs。
        if (_displayedMs >= 0 && shown < _displayedMs)
            shown = _displayedMs;
        _displayedMs = shown;
        return shown;
    }

    /// <summary>
    /// 跳到评论 / 弹幕里的一个「空降时间点」。
    ///
    /// ★ 统一入口: 评论区的可点时间点与弹幕点击都走这里 —— 否则"直播不能跳"、
    ///   "还没拿到时长"这些闸门会在两处各写一遍, 迟早分叉。
    /// ★ 直播没有"按时间点跳转"这回事(时间轴不是从 0 开始、也不可 seek), 直接提示。
    /// ★ 超出视频长度的时间点不夹到结尾: 那会让用户莫名其妙看到"已播完"页面,
    ///   不如明说这个时间点不存在(评论区里写错时间/写的是别的视频的时间并不少见)。
    /// </summary>
    public void SeekToTimestamp(long milliseconds)
    {
        if (_closing || _engine == null || milliseconds < 0) return;

        if (_isLive)
        {
            Svc.Toast.Show("直播中不能按时间点跳转");
            return;
        }

        var length = _engine.LengthMs;
        if (length <= 0)
        {
            // 时长还没回来(详情/起播未完成): seek 发出去也只会被丢弃, 给个提示更诚实
            Svc.Toast.Show("视频还没准备好, 请稍后再试");
            return;
        }
        if (milliseconds >= length)
        {
            Svc.Toast.Show("这个时间点超出了视频长度");
            return;
        }

        SeekTo(milliseconds);
    }

    /// <summary>
    /// 播放器时间标签的时钟格式: 不足一小时用 mm:ss, **满一小时用 h:mm:ss**。
    /// ★ 之前恒用 mm:ss, 一个多小时的视频总时长"1:13:25"会被截成"01:13"(用户截图实锤:
    ///   播到 46:52 时右侧显示 01:13) —— TimeSpan 的 "mm" 格式符**不会进位到小时**,
    ///   它只是"分钟位的两位数字"。小时位要显式给, B 站的样式是"1:13:25"(小时不补零)。
    /// </summary>
    private static string FormatClock(TimeSpan t)
        => t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}"
            : $"{t.Minutes:D2}:{t.Seconds:D2}";

    /// <summary>
    /// 判断一次跳转是不是**真的**到位了(画面回来了), 而不是只收到了 LibVLC 的"已受理"回执。
    ///
    /// 为什么需要这么拧巴的判据(2026-09-25 真机实测得出来):
    ///   LibVLC 的 Time 在 seek 指令发出的那一刻就跳成目标值 —— 实测发出后 100ms 内返回
    ///   60000ms(正好等于目标), 而画面要到 380ms(单文件源)~1410ms(DASH 双流)后才动。
    ///   换句话说"Time 接近目标"只是一张回执, 完全没有画面信息。
    ///   老代码只看这个, 于是看门狗每个跳转都在第一跳就判成功, 连带两个后果:
    ///     ① 重发 seek 的分支永远走不到 —— 被丢掉的 seek 没人救;
    ///     ② "正在缓冲"提示永远弹不出来 —— 用户只能对着冻住的画面干等(这正是"拖进度条卡"
    ///        最难受的那部分: 不是慢, 是没有任何反馈)。
    ///
    /// 所以判据改成"接近目标 **并且** 相对上一次观察真的动过"。
    /// 唯一的例外是暂停态: 暂停时位置本来就不前进, 而 VLC 已经按目标解出了那一帧,
    /// 这时"接近目标"就是完整的到位信号(不加这条, 暂停中拖进度条会白弹一个缓冲提示)。
    /// </summary>
    /// <param name="timeMs">本次观察到的播放位置(毫秒)</param>
    /// <param name="targetMs">跳转目标(毫秒)</param>
    /// <param name="observedMs">上一次观察到的位置, -1 = 还没观察过</param>
    /// <param name="paused">播放器当前是否处于暂停/停止态</param>
    private static bool IsSeekSettled(long timeMs, long targetMs, long observedMs, bool paused)
    {
        // ★ 2026-11-05: 容差从 900ms 放宽到 3s。libvlc 受理 seek 后 Time 会先冲过目标、
        //   再回退 ~1.5s 逐步爬回; 900ms 会把这个正常过渡误判成"没到位", 进而触发弹回重建。
        if (Math.Abs(timeMs - targetMs) > SeekSettledToleranceMs) return false;
        if (paused) return true;
        return observedMs >= 0 && timeMs != observedMs;
    }

    /// <summary>跳转确认到位(或放弃重试)后收尾: 关掉"正在缓冲"提示, 清掉待确认目标</summary>
    /// <param name="hideBuffering">
    /// 是否顺手收起"正在缓冲…"遮罩。重建 Media 前要传 false —— 由调用方先换成
    /// "正在跳转…"并让同一张遮罩盖到新 input 起播, 避免淡出/淡入造成的闪屏。
    /// </param>
    private void ClearSeekWatchdog(bool hideBuffering = true)
    {
        _pendingSeekMs = -1;
        _seekCommandSeen = false;
        _seekObservedMs = -1;
        _seekFromMs = -1;
        _seekElsewhereSeenMs = -1;
        _seekBounceSeenMs = -1;
        _seekBounceAt = -1;
        if (_progressTimer != null) _progressTimer.Interval = ProgressTickIdle;
        // 卡顿检测的基线也归零: 上一个心跳的参照是"seek 之前的位置", 留着会让落地后的
        // 第一跳被误算成"推进了一大步"(或反过来), 与随后的 2s 冷却一起避免提示闪跳。
        _stallLastMs = -1;
        _stallTicks = 0;
        RestoreVolumeAfterSeek();
        if (hideBuffering) HideBufferingIfShown();
    }

}

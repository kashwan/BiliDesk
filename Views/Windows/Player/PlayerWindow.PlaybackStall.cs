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

    // ===== 播放中途卡顿检测: 位置冻结 → StallRecoveryPolicy → 重建 / GiveUp =====

    // --- 播放中途卡顿检测 ---
    // 在每 500ms 一次的进度刷新里比较 _engine.TimeMs 有没有推进: 连续几个心跳原地不动就是卡住了。
    //
    // ★ 2026-12: mpv 的 paused-for-cache 已经负责“正在缓冲”的显示; 这里仍保留位置冻结检测,
    //   因为它覆盖 mpv 未报 buffering 的其他卡死(CDN 断流/解码器停住), 并驱动 StallRecoveryPolicy。
    //   两套只在“文案相同”这一层重合, 遮罩收放以 mpv 的原生状态优先(见 HideBufferingIfShown)。
    private long _stallLastMs = -1;
    private int _stallTicks;

    /// <summary>mpv 是否正在等缓存(paused-for-cache)。true 时不让自愈逻辑收掉缓冲遮罩。</summary>
    private bool _mpvBuffering;

    /// <summary>mpv cache-buffering-state 的最近取值(-1 = 尚未收到)。</summary>
    private int _mpvCachePercent = -1;

    /// <summary>上一次缓存百分比变化的时刻(TickCount64)。</summary>
    private long _mpvCachePercentAt;

    /// <summary>缓存百分比静默多久视为停止增长(小于 StallRecoveryPolicy 的 6s/10s 阈值)。</summary>
    private const int CacheProgressQuietMs = 3_000;

    /// <summary>连续几次心跳没推进才算卡顿(2 * 500ms ≈ 1 秒, 正常的缓冲抖动不会被判成卡顿)</summary>
    private const int StallTicksToReport = 2;

    /// <summary>判定"没推进"的阈值(毫秒): 500ms 的心跳间隔下正常播放至少推进几百毫秒</summary>
    private const long StallIdleToleranceMs = 60;

    private void UpdateStallDetector(bool inSeekGrace)
    {
        if (_closing || _engine == null) return;

        // 直播/本地文件没有"缓冲卡顿"这回事; 播完了也不算
        if (_isLive || _isLocalPlayback || _ended)
        {
            EndStallWatch();
            return;
        }

        // 暂停/停止/出错: 位置本来就不动, 不是网络卡顿。
        // ★★ 2026-11-14(issue #81): 这里以前是 `!_engine.IsPlaying` 就直接 return(既不清计数
        //   也不收遮罩), 于是 LibVLC 一旦翻成 buffering/stopped, 那张"正在缓冲…"就永久挂在
        //   屏幕上 —— 用户看到的就是"卡在正在缓冲"。现在按**播放器状态**分流:
        //   暂停/停止是正常态, Playing/Buffering 才是可疑态(继续观察)。
        // ★★★ 这里**只能**清位置基线, 绝不能重置自愈预算: 自愈重建走的正是
        //   Stop() → Opening → Playing, 途中状态必然不是 Playing。把预算一起清了
        //   就会变成"重建 → 归零 → 再重建"的无限循环(与 _seekRebuildTried 同一个坑)。
        var state = SafePlayerState();
        if (state != PlayerState.Playing && state != PlayerState.Buffering)
        {
            ClearStallBaseline();
            // 遮罩只在"确定不会自己起来"的状态下收: 暂停/出错/已结束。
            // Stopped/Opening 是重建途中的过渡态, 遮罩必须继续盖着(否则用户看到的是一块黑屏)。
            if (state == PlayerState.Paused || state == PlayerState.Error || state == PlayerState.Ended)
                HideBufferingIfShown();
            return;
        }

        // 起播/重建过渡期拿不到时长: 既判不了"剩余多少", 也判不了卡顿。
        // 同样只清基线(不清预算), 原因见上面那段。
        if (_engine.LengthMs <= 0)
        {
            ClearStallBaseline();
            return;
        }

        // ★ 起播阶段(这条 input 还从来没产生过时间推进)不参与自愈:
        //   "打开视频一直转圈"属于加载链的问题(它有失败提示/重试), 而 10 秒以上的慢起播
        //   在弱网下是常态 —— 这时候重建 input 只会把正在灌的缓冲全部丢掉, 越救越慢。
        //   ★ 已经自愈重建过则例外: 否则重建后卡在 0 会永远等不到"放弃"那一步。
        if (_lastKnownMs <= 0 && _stallPolicy.Rebuilds == 0)
        {
            ClearStallBaseline();
            return;
        }

        // 拖动/跳转宽限期内同理 —— 都不算卡顿
        // ★ 2026-10-16: 这里**不再**豁免长按快进。那条豁免是 seek 式方案加的(那时我们自己
        //   每 400ms 发一次 seek, 位置会一阵阵停住)。改回 SetRate 后位置照常推进
        //   (只是快 2 倍)—— 与"倍速按钮 2x"完全同款, 那个从来没豁免过。
        //   留着反而会掩盖长按期间真实的卡顿。
        if (_isSeeking || inSeekGrace || _pendingSeekMs >= 0)
        {
            ClearStallBaseline();
            return;
        }

        // ★ 2026-11-05: 刚发过 seek 的 2 秒内不参与"中途卡顿"判定。
        //   seek 落地后解码器/音频输出都要重启, 这段短暂停顿属于"跳转尾巴";
        //   它已经由 seek 看门狗统一负责提示, 两套逻辑抢同一张遮罩就是用户看到的闪烁。
        //   ★ 只清位置基线、**不重置自愈预算**: 卡顿自愈的重建本身就会打 MarkSeekIssued,
        //     把预算一起清了就会"重建 → 归零 → 再重建"无限循环。
        if (_seekIssuedAt >= 0 &&
            Environment.TickCount64 - _seekIssuedAt < 2_000)
        {
            ClearStallBaseline();
            return;
        }

        // ★ 结尾豁免(2026-10-01, 用户实测"长视频最后五秒弹'正在缓冲'"): 剩余不足
        // TailQuietZoneMs 时不再报缓冲。DASH 音视频是两路独立流, 长度略有差异,
        // 短的那路数据先耗尽时 Time 会停几秒等另一路 —— 这是"快播完了"的正常形态,
        // 不是网络卡顿(三分钟以下的视频走本地合流单文件没有双流, 所以从来不出这个提示)。
        // 就算真是网络慢, 结尾几秒也没有"等它缓冲好"的价值, EndReached 马上会来收场。
        // ★ 2026-11-14: 尾部也不做自愈 —— 只有几秒了, 重建一次(必然黑屏缓冲一趟)比少几秒更糟。
        var now = _engine.TimeMs;
        var remainingMs = _engine.LengthMs - now;
        if (remainingMs < TailQuietZoneMs)
        {
            _stallTicks = 0;
            _stallLastMs = now;
            _stallPolicy.Reset();
            HideBufferingIfShown();
            return;
        }

        if (_stallLastMs >= 0 && Math.Abs(now - _stallLastMs) < StallIdleToleranceMs)
        {
            _stallTicks++;
            var cacheProgressing = IsCacheProgressing();
            if (_stallTicks >= StallTicksToReport && LoadingOverlay != null &&
                LoadingOverlay.Visibility != Visibility.Visible &&
                // 失败遮罩(含"自动重连失败，请点重试")已经在屏幕上时不要再弹缓冲遮罩
                (FailOverlay == null || FailOverlay.Visibility != Visibility.Visible))
            {
                // 遮罩上已经有别的内容(切清晰度等)就不抢, 免得把对方的文案顶掉
                ShowLoading(BufferingText);
                // 给 BufferPolicy 记一笔(按 CDN host 归因): 同一线路 60s 内卡 2 次,
                // 后续媒体自动加深 1s 预读 —— 只影响下一条, 不动当前在播的源。
                // ★ 用"真正在拉的那条流": 聆听态是音轨 host, 拿视频地址归因会记错 CDN。
                // ★ 2026-12: 缓存还在涨的正常缓冲不算线路劣化, 不要给下一条加深。
                if (!cacheProgressing) BufferPolicy.ReportStall(CurrentMediaUrl);
                // 诊断: 用户报"卡住"时, 这行能说明是"位置冻住了"(而不是没起播)
                PlayerLog.Write(
                    $"[Stall] 播放位置冻结 pos={now}ms listen={_isListenMode} " +
                    $"cache={_mpvCachePercent}% progressing={cacheProgressing} " +
                    $"host={HostOf(CurrentMediaUrl)}\n");
            }

            // ---- 卡顿自愈(2026-11-14, issue #81) ----
            // 位置冻结得够久就重建一次 input —— 这正是用户手动"切一下听视频"做的事。
            // 决策(阈值/退避/上限)全在 StallRecoveryPolicy, 这里只负责执行动作。
            // ★ 正在换清晰度时不算"可救": 那条路自己会重建 input, 两边一起动手会互相打断。
            var recoverable = !_stallRecoveryInFlight && !_switchingQuality;
            var action = _stallPolicy.Tick(Environment.TickCount64, frozen: true, recoverable: recoverable,
                cacheProgressing: cacheProgressing);
            HandleStallAction(action, now);
            return;
        }

        // 位置推进了 -> 卡顿结束。只收我们自己弹的那张遮罩
        _stallLastMs = now;
        _stallTicks = 0;
        _stallPolicy.OnAdvance();
        HideBufferingIfShown();
    }

    /// <summary>
    /// 位置基线归零(下一次心跳重新取参照), 但**保留**自愈预算与退避。
    /// 用在暂停/拖动/刚 seek 完这些"暂时判断不了"的窗口里 —— 见 StallRecoveryPolicy.OnUnfrozen。
    /// </summary>
    private void ClearStallBaseline()
    {
        _stallTicks = 0;
        _stallLastMs = -1;
        _stallPolicy.OnUnfrozen();
    }

    /// <summary>卡顿这段彻底结束(暂停 / 停止 / 播完 / 换片): 基线、预算、遮罩一起收。</summary>
    private void EndStallWatch()
    {
        _stallTicks = 0;
        _stallLastMs = -1;
        _stallPolicy.Reset();
        HideBufferingIfShown();
    }

    /// <summary>把一次跳转记下来: 打上宽限期, 并立刻把进度条/时间钉到目标位置</summary>
    private void MarkSeekIssued(long targetMs)
    {
        var now = Environment.TickCount64;
        _seekGraceUntil = now + SeekGraceMs;
        _seekIssuedAt = now;
        _lastSeekTargetMs = targetMs;
        MuteForSeek();
        // 启动/重置跳转看门狗: 超过 SeekConfirmTimeoutMs 还没回到目标附近就重发 seek
        _pendingSeekMs = targetMs;
        // 新的一次 seek: 等 mpv 发 EventSeek 后才把 playback-restart 当作本次落地信号。
        _seekCommandSeen = false;
        // 记下"跳转前的位置"给看门狗判"是不是真的丢了"(见 _seekFromMs 的说明)。
        // ★ 必须在这里取: 调用方通常已经先调过 `_engine.SeekTo(target)`, 快照读回来的是受理回执
        //   (= 目标值), 拿它当起点会让"落地偏早"永远判不出来。
        _seekFromMs = _lastKnownMs > 0 ? _lastKnownMs : -1;
        _seekRetries = 0;
        _seekDeadline = now + SeekConfirmTimeoutMs;
        // 观察值清空: 第一个心跳拿到的会是"目标值本身"(那是 LibVLC 的 ack, 不是画面), 不能当作推进
        _seekObservedMs = -1;
        _seekElsewhereSeenMs = -1;
        _seekBounceSeenMs = -1;
        _seekBounceAt = -1;
        _ended = false;
        // ★ "播完后的跳转"那个闸在这里清掉: 它只用来挡**同一次点击**的第二条路
        //   (ValueChanged + Thumb.DragCompleted)。新 input 已经起播, 后续的拖动是
        //   正常的 seek, 不该再被这个闸拦住。
        _seekAfterEndedGuard = false;
        // 进度外推的锚点与显示钳制基线作废: 不作废的话, 跳转落地后可能外推出凭空进度,
        // 往回拖进度条也无法倒着显示
        _anchorMs = -1;
        _displayedMs = -1;
        HideEndPage();
        // 等待期把心跳调密, 好让缓冲提示与到位判定都及时(见 ProgressTickSeeking 的说明)
        if (_progressTimer != null) _progressTimer.Interval = ProgressTickSeeking;

        if (_totalMs <= 0) return;
        _updatingSlider = true;
        ProgressSlider.Value = Math.Clamp(targetMs * 1000.0 / _totalMs, 0, 1000);
        _updatingSlider = false;
        TimeText.Text = $"{FormatClock(TimeSpan.FromMilliseconds(targetMs))} / " +
                        $"{FormatClock(TimeSpan.FromMilliseconds(_totalMs))}";
    }

    /// <summary>
    /// 统一的 seek 发起入口 —— **所有跳转都必须走这里**(拖进度条 / 方向键 / 快进快退 /
    /// 点击轨道 / 跳过推广片段)。
    ///
    /// ★ 这里只做三件事：算边界、去重、发一次 seek。**不按距离分段、不在这里重建**。
    ///   "落点是否到位"全部交给 UpdateProgressUi 的看门狗（那里按 _isReliableSeekSource
    ///   决定等多久、要不要重建）。历史教训见下面那段结论留档。
    ///
    /// ★★★ 曾经的补偿为什么全删了(2026-10-17, 结论留档):
    ///   当年以为根因是"libvlc 对 frag-MP4 的 seek 有单次跳跃距离上限", 于是叠了
    ///   分段跳(每段 ≤150s)、重建补跳(最多 20 次、要求连续 3 次稳住)、看门狗重发。
    ///   探针 bd-probe-muxed5 实测否掉了这个前提 —— DASH 双流连发三次同一个 Time,
    ///   落点**完全一样**(偏差 -1180s/-590s/-910s 稳定复现), 说明不是"距离太大"而是
    ///   这条 input 的解复用器**认死了**, 补偿只能把一次跳换成多次跳, 中途照样丢。
    ///
    ///   真正的根因是 **`input-slave` 音轨**这个组合: 去掉它(改用 durl 合流单流)之后,
    ///   seek 一次到位, 于是整套补偿就没有存在意义了(见 BuildMedia 与 ApiClient)。
    /// </summary>
    private void SeekTo(long targetMs)
    {
        if (_closing || _engine == null) return;
        var length = _engine.LengthMs;
        if (length <= 0) return;
        targetMs = Math.Clamp(targetMs, 0, Math.Max(0, length - 500));

        var cur = _lastKnownMs > 0 ? _lastKnownMs : 0;

        // ★★ 2026-11-05: 同一次点击会被**两条路**各发一次 ——
        //   ValueChanged(点击轨道时 WPF 先把值挪到点击点) + Thumb.DragCompleted
        //   (WPF 把点击轨道也当成一次拖动)。第二条到达时第一条的 seek 还在飞,
        //   再设一次 Time 会把 libvlc 的解复用器打断, 正是"点一下进度条却无限缓冲"的放大器。
        //   目标相同(±到位窗口)且上一次还没收尾 ⇒ 直接忽略。
        if (_pendingSeekMs >= 0 &&
            Math.Abs(_pendingSeekMs - targetMs) <= SeekConfirmWindowMs) return;

        // 已经在目标上(或只差 250ms): 没必要为一次"点在滑块上"启动整轮 seek。
        if (_pendingSeekMs < 0 && Math.Abs(cur - targetMs) < 250) return;

        // ★ 用户**主动**发起了一次新跳转 ⇒ 重建预算复位(新的一次该再给一次机会)。
        //   只在这里复位, 不在 MarkSeekIssued 里 —— 见 _seekRebuildTried 的说明。
        _seekRebuildTried = false;
        _eofSeekRebuildTried = false;
        _eofFallbackToStartTried = false;

        // ★★★ 2026-11-05 修「播完 → 点进度条 → 画面全黑、重播按钮消失、没有画面」。
        //   已结束的 input 上发 seek 是**无效操作**: libvlc 只把 Time 改成目标值当回执,
        //   不重建 input、不重建 vout(探针 bd-probe-eofseek 实测 state 恒为 Ended、
        //   vout=0、位置不动)。而 MarkSeekIssued 会顺手把"重播页"收起来 ⇒ 屏幕上只剩黑。
        //   ⇒ 这条路必须**重建 Media**, 与"点重播"同一条路。
        //   判据用 `_ended`(我们自己的播完标记), 不用 `_engine.State`: 直播/本地文件也可能
        //   停在别的状态, 但它们根本不会走到这里(进度条对直播是禁用的)。
        //
        // ★ `_seekAfterEndedGuard` 挡住**同一次点击的第二条路**(ValueChanged +
        //   Thumb.DragCompleted): 第一条已经重建过了, 第二条若再对刚起播的新 input
        //   发一次 seek, 就会把它的解复用器打断(表现: 又要缓冲一次)。
        if (_seekAfterEndedGuard)
        {
            PlayerLog.Write("[Seek] 播完后的跳转已处理过, 忽略重复触发的那条\n");
            return;
        }
        if (_ended)
        {
            _seekAfterEndedGuard = true;
            // ★ 用户在「已播完」页面拖了进度条 = 他要继续看这一条, 不是想换下一条。
            //   立刻收掉自动连播倒计时(它那条仍留在队列里, 下次播完还会再提示)。
            CancelAutoPlayCountdown();
            PlayerLog.Write($"[Seek] 已播完, 进度条跳转 → 重建 Media(目标 {targetMs}ms)\n");
            RebuildMediaAndSeek(targetMs);
            return;
        }

        // 发一次，剩下的交给看门狗（UpdateProgressUi 里那套）。
        //
        // ★★★ 2026-12-06: 这里原先按"片源可靠 / DASH 短跳 ≤150s / DASH 长跳"分三支，
        //   但三支的**方法体完全相同**（都是 `Time = target` + MarkSeekIssued）——
        //   分支只在注释里存在。合并成一条，行为不变。
        //
        //   历史（保留，免得有人再"按距离优化"一次）：2026-10 之前 DASH 双流
        //   (input-slave) 远跳会被 libvlc 丢回开头，当时叠了分段跳 + 重建补跳，
        //   实测只是把"一次跳"换成"多次跳"，中途照样丢。主路换成可靠源之后补偿全部删除。
        //   真正需要按可靠度分叉的是**看门狗**（等多久、要不要重建），
        //   那部分仍在 UpdateProgressUi 里按 _isReliableSeekSource 分流。
        //   ★ 2026-10-31 曾试过"长跳一律直接重建"，引入"打开黑屏 / 拖进度条卡死"，已回退。
        try { _engine.SeekTo(targetMs); } catch { }
        MarkSeekIssued(targetMs);
    }

    /// <summary>
    /// 当前片源的 seek 是否"一发就准"(单文件合流, 无 input-slave)。
    ///
    /// 由 <see cref="BuildMedia"/> 在建 Media 时顺带置位 —— 判定依据是"远端分片流":
    /// 挂了 input-slave 的 DASH 双流、以及「听视频」的音轨单流都是**分片 fMP4**
    /// (远跳不可靠), 只有 durl 合流单流与本地文件是普通 MP4(可靠)。
    /// </summary>
    private bool _isReliableSeekSource = true;

    /// <summary>
    /// 重建 Media 后跳到目标 —— **看门狗放弃时的兜底**(不是长跳的常规路径)。
    ///
    /// ★ 这就是"换片/切清晰度"那条路: 丢一条全新的 Media 进去, 起播后立刻设目标。
    ///   实测落点偏差 416ms(见探针 I 段)。音轨 slave 与主输入**一起新建**,
    ///   不存在"slave 远跳掉线"的状态。
    ///
    /// ★★★ 2026-10-31 补 `Stop()`(修"打开长视频黑屏 / 拖进度条程序卡死"):
    ///   这条路径原先**漏了 Stop**。它此前只在看门狗彻底放弃时才走到, 而那种时刻旧
    ///   input 往往已经死了(seek 失败 → 状态回落), 所以 `play()` 还能被接受, 一直没暴露。
    ///   一旦让它承接更常见的情形, 就会踩中 LibVLC 3 的硬规则:
    ///   **已有 input 在播时 `play()` 被直接忽略**(返回值 false, 见 SwitchQualityAsync 的同款
    ///   注释) ⇒ 新 Media 根本没起播, 画面被 ShowLoading 遮着 ⇒ **黑屏**;
    ///   而 `_resumeAfterSwitchMs` 永远等不到 Playing, 那次跳转的恢复也一并丢失。
    ///   ⇒ 必须先 Stop 再 Play(与换片/切清晰度/重播那几条路完全一致)。
    ///   ★ 代价: `Stop()` 会阻塞约 1 秒(见 TeardownAndCloseAsync 的实测)。这条路径本来就
    ///     已经压着"正在跳转…"遮罩, 用户感知是"缓冲了一下", 可接受; 但**绝不能让它在
    ///     常规操作里反复触发** —— 那才会变成"卡死"。这正是长跳不再一律走这里的理由。
    /// </summary>
    /// <param name="stallRecovery">
    /// 这次重建是不是"播放中途卡顿自愈"发起的。失败时的收尾不同:
    /// 卡顿自愈要引导用户点「重试」, 而不是退回"已播完/重播"态(那会误导成片子看完了)。
    /// </param>
    private void RebuildMediaAndSeek(long targetMs, bool stallRecovery = false,
        string loadingText = "正在跳转…", bool retryOnFailure = false)
    {
        if (_closing) return;

        // ★ 诊断标记(2026-12-05): 重建 Media 要建新 input、重新拉流、重新建解码器 ——
        //   是跳转/自愈路径里最重的一步, 也是最容易"看起来卡住"的地方。
        //   冻结看门狗靠这个标记判断"卡在哪"(见 DiagnosticsState.BeginUiOperation)。
        using var _rebuildScope = DiagnosticsState.BeginUiOperation("重建 Media");

        // 2026-12: VLC 的 :start-time / startTimeLocate 路径已删除。mpv 的 seek 可靠，
        // 统一"正常起播 + Playing 里设 Time"；重建不再传 Media 的起播位置。

        // ★ 2026-11-05: 这条重建可能是因为"在已结束的 input 上点了进度条"
        //   (见 SeekTo 里 _ended 的分支)。那种情况下必须先收掉"已播完"这套状态:
        //   否则 EndOverlay(重播页)还挂着, 用户看到的是"遮罩上盖着遮罩"。
        //   _ended 由 Playing 事件起播后自然清掉(见 MarkSeekIssued), 这里先清一次,
        //   保证"重播按钮消失"与"画面回来"是同步的。
        _ended = false;
        HideEndPage();

        // ★ 2026-11-19: 目标是 0(重播/兜底从头)时, 旧 seek 的 pending 必须彻底清掉 ——
        //   否则新 input 一开播就会被旧看门狗当成"还在等目标", 既不再落库进度,
        //   又可能把刚起来的画面重新 seek 走。
        if (targetMs <= 0) ClearSeekWatchdog(hideBuffering: false);

        if (_isLocalPlayback)
        {
            var path = _lastPlayUrl;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                // 地址没了(文件被删): 什么都做不了, 但**别把重播入口也弄丢** ——
                // 让用户还能看到"已播完"并点重播重试。
                if (retryOnFailure) ShowFail("播放中断，请点击重试");
                else RestoreEndedOverlay();
                return;
            }
            ShowLoading(loadingText);
            _resumeAfterSwitchMs = targetMs;
            _resumeIsSeekTarget = targetMs > 0;
            try { _engine.Stop(); } catch { }   // 同上: 不 Stop 则 play() 被忽略
            if (!PlayMedia(BuildMedia(path, null)))
            {
                _resumeAfterSwitchMs = 0;
                _resumeIsSeekTarget = false;
                PlayerLog.Write("[Seek] 重建后 play() 未被接受(本地文件)\n");
                if (retryOnFailure) ShowFail("播放中断，请点击重试");
                else RestoreEndedOverlay();
            }
            return;
        }

        var url = _lastPlayUrl;
        if (string.IsNullOrEmpty(url))
        {
            // 地址没了(直播失效/切走了): 同样别把重播入口弄丢
            if (stallRecovery) ShowFail("播放地址已失效, 请点击重试重新获取");
            else if (retryOnFailure) ShowFail("播放中断，请点击重试");
            else RestoreEndedOverlay();
            return;
        }

        // ★★★ 2026-11-14(issue #81): 聆听态必须用**音轨地址**重建。
        //   原来固定拿 `_lastPlayUrl`(视频流)再传 `audioUrl: null`, 于是聆听态下一旦
        //   走重建(卡顿自愈 / seek 看门狗), 就会建出一条"只有画面没有声音"的 input ——
        //   而顶栏还写着"正在聆听"。这和 EnterListenMode/重播/切清晰度的约定相反。
        var audioForRebuild = _isListenMode ? null : _lastAudioUrl;
        var urlForRebuild = _isListenMode && !string.IsNullOrEmpty(_listenAudioUrl)
            ? _listenAudioUrl!
            : url;
        PlayerLog.Write(
            $"[Seek] 重建 Media url={(urlForRebuild == url ? "video" : "listen-audio")} " +
            $"audio={(!string.IsNullOrEmpty(audioForRebuild) ? "slave" : "none")} " +
            $"stall={stallRecovery} target={targetMs}ms\n");
        ShowLoading(loadingText);
        // ★ 重建前把"最后已知位置"清掉: 它记的是**旧 input** 的位置(比如 72 万 ms),
        //   留着的话补跳会拿它当"当前位置"算出荒谬的下一段(2026-10-17 实测踩到)。
        _lastKnownMs = 0;
        // 起播后由 Playing 事件读到这个值并设 Time + 起看门狗。
        _resumeAfterSwitchMs = targetMs;
        _resumeIsSeekTarget = targetMs > 0;
        // ★★ 必须先 Stop: LibVLC 3 里已有 input 在播时 play() 会被**直接忽略**
        //    —— 漏掉这一步就是"黑屏 + 恢复进度丢失"(见方法说明)。
        // ★ 2026-11-05: 播完之后那条 input 已经停在 ENDED(EOF 时刻意不 Stop),
        //   `play()` 同样会被忽略 —— 探针 bd-probe-eofseek 实测: 不 Stop 时新 Media
        //   根本起不来(state 恒为 Ended、vout=0), 于是"画面全黑、没有画面"。
        //   ⇒ 播完后的跳转必须 Stop 掉那条死 input, 与上面那条路完全一致。
        try { _engine.Stop(); } catch { }
        // ★ 2026-12: 不再把目标交给 Media 的 :start-time。mpv 下统一正常起播，
        //   起播后由 Playing 事件里的 `_engine.SeekTo(resumeTarget)` 完成定位。
        if (!PlayMedia(BuildMedia(urlForRebuild, audioForRebuild)))
        {
            _resumeAfterSwitchMs = 0;
            _resumeIsSeekTarget = false;
            PlayerLog.Write("[Seek] 重建后 play() 未被接受(远端流)\n");
            // 起播没被接受 ⇒ 屏幕上不会有画面。此时必须把"重播"入口还回去,
            // 否则用户面对的是"遮罩收掉了但什么都没有"(这正是本次要修的那个症状)。
            // ★ 卡顿自愈发起的重建: 退回"已播完"是误导(用户会以为片子看完了),
            //   应该给出可重试的失败态。
            if (stallRecovery) ShowFail("网络卡顿，自动重连失败，请检查网络后重试");
            else if (retryOnFailure) ShowFail("播放中断，请点击重试");
            else RestoreEndedOverlay();
        }
    }

    /// <summary>
    /// 重建失败时把"已播完"那套界面状态还回去 —— 让用户还能看到重播按钮并重试。
    ///
    /// ★ 2026-11-05: 这是"播完点进度条"那条路的**兜底**。正常情况下重建成功,
    ///   画面回来、重播页收起; 但若地址失效/播放没被接受, 就会出现
    ///   "遮罩没了、按钮也没了、什么都没有" —— 与用户报的症状一模一样。
    ///   ⇒ 失败时宁可退回"已播完"态(有按钮可点), 也不要留一个死界面。
    /// </summary>
    private void RestoreEndedOverlay()
    {
        if (_closing) return;
        _ended = true;
        // ★ 自动连播(2026-11-19): 退回"已播完"态时收起倒计时胶囊。
        //   倒计时那块在用户拖进度条时已经被 CancelAutoPlayCountdown 收了状态,
        //   但胶囊可见性还停在倒计时态 —— 不切回来的话用户会看到「0 秒后自动播放」。
        //   播完页本身仍然显示(ShowEndPage 内部保证), 内容与上次一致, 不必重排网格。
        ShowEndNormalState();
        // 播完页的遮罩是半透明的, 底下是 EOF 黑层 —— 那层黑此刻正好盖住被拆掉的
        // vout 露出的白底, 所以不用额外处理。
        // ★ 闸要放开: 退回"已播完"态是让用户**再试一次**, 不能把他锁在"点进度条没反应"里。
        _seekAfterEndedGuard = false;
        // 任何残留遮罩都收掉: 若停在"正在跳转…", 它会在半透明的已播完遮罩后面继续转圈。
        HideLoading();
        PlayerLog.Write("[Seek] 重建失败 → 退回「已播完」态(保留重播入口)\n");
    }

    /// <summary>
    /// 进度条值变化。
    ///
    /// ★ 2026-11-20 起"按下/拖动/松手"由 PlayerWindow.Controls.cs 全权接管
    ///   (见 OnProgressSliderPreviewMouseDown / FinishProgressScrub), 本处理器只剩两个职责:
    ///     ① 拖动期间**一个 seek 都不发**(拖动中反复 seek 会打断解复用器 → 无限缓冲);
    ///     ② 非拖动的程序化改动(心跳回写 / seek 钉值)不碰气泡。
    ///   ★ 正常操作下它**不会再**触发跳转 —— 拖动写 Value 走的是 _updatingSlider 闸门,
    ///     松手那次 seek 由 FinishProgressScrub 显式发出。这里保留兜底: 若哪天有别的路径
    ///     直接改 Value(键盘/脚本), 行为与旧版一致(直接跳)。
    /// </summary>
    private void OnProgressValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // ★ 底部进度线(控制栏收起时)必须放在所有 early return **之前**:
        //   心跳回写时 _updatingSlider=True, 下面会直接 return; 但那一刻 Value 已经变了,
        //   这条线要跟着走, 否则控制栏收起后进度会停在旧位置。
        //   animate:true = 正常播放的一个心跳步进做 500ms 匀速补间; 跳转/暂停/隐藏会自动瞬切。
        UpdateMiniProgressFill(e.NewValue, animate: true);
        if (_closing || _engine == null || _updatingSlider) return;

        // 拖动中: 只更新气泡, 不发 seek。气泡通常已由 TrackProgressFromPointer 更新过,
        // 这里补一次是为了"拖动中别的地方改了 Value"这类边界不至于没有反馈。
        if (_isSeeking)
        {
            if (_progressDragMoved) UpdateProgressDragHint(e.NewValue);
            return;
        }

        // ★ 非拖动的程序化回写(心跳/seek 钉值)不该赶走悬停气泡: 悬停时气泡显示的是
        //   **鼠标位置**的时间, 跟播放进度无关; 而且此时气泡如果是悬停亮起的,
        //   这里若把它藏掉, 用户会发现气泡"自己灭了"。程序化改动不碰气泡。
        if (_engine.LengthMs <= 0) return;

        // 用 Time(毫秒) 而不是 Position(0~1 的浮点): 位置量本身就是毫秒,
        // 少一层换算, 短视频(6 秒时 0.001 只代表 6ms)上也不会被"变化太小"的过滤挡掉。
        var targetMs = (long)Math.Round(e.NewValue / 1000.0 * _engine.LengthMs);
        // ★ 这里读 _lastKnownMs 而不是 _engine.TimeMs: seek 受理后 _engine.TimeMs 已经是**目标值**,
        //   用它判"已在附近"等于永远成立, 同一次点击的第二条 seek 就挡不住。
        var currentMs = _lastKnownMs > 0 ? _lastKnownMs : _engine.TimeMs;
        if (Math.Abs(currentMs - targetMs) < 250) return; // 已经在目标附近, 不必发跳转
        SeekTo(targetMs);
    }

    private void OnLengthChanged(object? sender, PlayerLengthChangedEventArgs e)
    {
        var epoch = _mediaEpoch;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || epoch != _mediaEpoch) return;
            // 只接受合法时长: 过渡期(重建/停止)可能报 0, 覆盖掉接口给的 timelength 后,
            // EOF 判定会失去"片尾"基准, 把假 EOF 误判成播完。
            if (e.LengthMs <= 0) return;
            _totalMs = e.LengthMs;
            UpdateTotalDurationText();
            // 总时长变了 ⇒ 章节刻度的比例要重算(2026-11-21)。真实流长常与接口给的
            // timelength 差几毫秒到几秒, 刻度必须按**同一个** total 画才不会与气泡/进度条错位。
            RenderChapterMarks();
            // 视频加载完成、真实时长已知: 若光标正停在进度条上, 立刻按新时长重画气泡+缩略图。
            // 否则"加载中就把指针放到进度条"的情形会停在旧的/空的状态, 要再动一下鼠标才恢复。
            RefreshProgressHintAtPointerIfHovering();
        }));
    }

    /// <summary>上一次 TimeChanged 的位置(遮罩安全网用来判"位置真的在推进")。-1 = 还没收到。</summary>
    private long _lastLoadingRevealMs = -1;

    private void OnTimeChanged(object? sender, PlayerTimeChangedEventArgs e)
    {
        // ★ 2026-11-19: 旧 input 的时间戳不能在换片后才派发到 UI —— 否则会把新片的
        //   _lastKnownMs 改成上一条的位置, 续播/EOF 判定全部跟着错。
        var epoch = _mediaEpoch;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || epoch != _mediaEpoch) return;
            // 记下最后已知位置: EOF 之后 _engine.TimeMs 会归零(那条 input 已结束),
            // "提前结束自救"只能靠这里留底
            //
            // ★ 只收**合法值**: libvlc 在 input 重建 / 分段 seek 途中会报出 -1 或
            //   超大值(实测读到 18446744073709551 —— ulong 溢出), 一旦写进 _lastKnownMs,
            //   依赖它的分段跳/看门狗就会算出一个荒谬的目标(2026-10-17 修 seek 时踩到)。
            if (e.TimeMs >= 0 && e.TimeMs < 24L * 3600 * 1000)
                _lastKnownMs = e.TimeMs;
            // ★ EOF 黑层: 能收到时间推进 = 视频正在出帧, 这一刻撤掉最准。
            //   不能只靠 Playing 事件 —— 进全屏时视频本来就在播, Playing 不会再来一次。
            RestoreVideoAreaBackground();
            // ★★ 2026-10-31 遮罩安全网(修"打开长视频黑屏"的兜底):
            //   "正在跳转…""正在缓冲视频…"这类遮罩**只由 Playing 事件收掉**。万一那次
            //   play() 没被接受(或被 LibVLC 直接忽略), Playing 永远不来, 遮罩就一直盖着
            //   画面 —— 用户看到的就是"黑屏"(其实背后可能已经在播)。
            //   这里加一道客观判据: **位置真的在推进**(连续两次 TimeChanged 且值在涨)说明
            //   画面已经在出帧, 遮罩没有存在意义, 强制收起。
            //   ★ 只收"跳转/缓冲"这一类, 不动"正在切换清晰度""正在获取播放地址" ——
            //     那些是加载链自己的生命周期(见 HideBufferingIfShown 的同款约定)。
            if (e.TimeMs >= 0 && e.TimeMs != _lastLoadingRevealMs)
            {
                if (_lastLoadingRevealMs >= 0 && e.TimeMs > _lastLoadingRevealMs &&
                    LoadingOverlay != null && LoadingOverlay.Visibility == Visibility.Visible &&
                    LoadingText != null &&
                    (IsStallOverlayText(LoadingText.Text) ||
                     LoadingText.Text.StartsWith("正在跳转", StringComparison.Ordinal)))
                {
                    HideLoading();
                }
                _lastLoadingRevealMs = e.TimeMs;
            }
            // ★ 这里**不**调 UpdateProgressUi —— 进度条与跳转看门狗的唯一心跳是 _progressTimer。
            //   曾经这里也在调, 于是进度 UI 有两个时钟: 等待期定时器 100ms 一跳, 而 TimeChanged
            //   会在两跳之间插进来。这不只是重复干活 —— 看门狗判"落地但偏早"要求
            //   **连续两次心跳**都成立(见 UpdateProgressUi), 那道闸的用意是挡掉 input 重启
            //   那一瞬的过渡位置; 双时钟会把"两次采样"压到 1ms 内, 过渡值照样骗过它,
            //   后果是 seek 静音提前解除、缓冲提示提前消失(画面没回来声音先到)。
            //   定时器全程在跑(构造里 Start, 等待期 100ms / 平时 500ms), 少这一个调用不丢刷新。
            // ★★★ 2026-11-21: 弹幕时钟的校准放在这里, 不再放在 DispatchDanmaku 里 ——
            //   那个方法第一句就是 `if (!_danmakuOn ...) return;`, 关掉弹幕之后时钟永远
            //   得不到校准、停在 0; 字幕曾经借这个时钟取时间, 于是"关弹幕看网课"就表现为
            //   字幕一直停在第一句(见 RefreshSubtitleNow 的说明)。
            //   校准只取决于"媒体时间推进", 与弹幕开关无关, 所以在 TimeChanged 里无条件做。
            //   ★ 用事件自带的 e.TimeMs 而不是再读一次 _engine.TimeMs: 同一个值, 少一次原生读取。
            if (e.TimeMs >= 0 && e.TimeMs < 24L * 3600 * 1000)
                CalibrateDanmakuClock(e.TimeMs / 1000.0);

            DispatchDanmaku();
            // 字幕同样要在这对齐一次(2026-11-15): 心跳是 100ms 粒度, seek 后靠 TimeChanged
            // 立即把字幕切到新位置 —— 否则拖完进度条字幕还会挂在旧画面上最多 100ms。
            RefreshSubtitleNow();
            MaybeSyncProgress();
        }));
    }

    /// <summary>
    /// 播放中周期上报进度到云端历史。
    /// 节流逻辑全部在 HistorySyncService 里, 这里只是"到点就报"。
    /// 两个额外的守卫:
    ///   - 只在真正处于播放态时上报(暂停/拖动时不报, 避免上报错误的中间进度);
    ///   - 拖动进度条期间(_isSeeking)跳过, 松手后下一次心跳自然会带上新位置。
    /// 整个调用是 fire-and-forget: 上报失败绝不能影响播放。
    /// </summary>
    private void MaybeSyncProgress()
    {
        if (_closing || _engine == null) return;
        if (!_engine.IsPlaying || _isSeeking) return;
        // ★★★ 2026-11-19(issue #93 "播放记录对不上"): seek 刚发出时 LibVLC 会把 Time
        //   立刻改成**目标值**(受理回执), 但它并不代表画面真的到了那里。把这个值写进
        //   本机/云端记录, 就得到一条"用户从没看过"的进度; 下次打开又从坏位置续播,
        //   形成"每次打开都提示已播完"的循环。等待确认期间一律不落库。
        if (_pendingSeekMs >= 0 || Environment.TickCount64 < _seekGraceUntil) return;
        if (_aid <= 0 || _currentCid <= 0) return;

        var progressSec = _engine.TimeMs / 1000;
        // 本机进度: 比云端 15 秒上报更细, 关闭/崩溃后也能续播。
        Svc.PlaybackProgress.MaybeSave(_currentBvid, _currentCid, _engine.TimeMs, _engine.LengthMs,
            _isLive, _isLocalPlayback);

        // ShouldReport 内部已含"未登录不上报"的语义(ReportHistoryAsync 会静默跳过),
        // 这里先做一次本地判断, 避免无意义地起 Task。
        if (!Svc.HistorySync.ShouldReport(_aid, _currentCid, progressSec)) return;

        _ = Svc.HistorySync.ReportAsync(_aid, _currentCid, progressSec);
    }

    private void UpdateTotalDurationText()
    {
        if (_closing || _totalMs <= 0) return;
        TimeText.Text = $"00:00 / {FormatClock(TimeSpan.FromMilliseconds(_totalMs))}";
    }

    /// <summary>
    /// 播放结束。LibVLC 官方警告: 绝不能在其事件回调线程里直接调 Stop()(必死锁),
    /// 必须异步派发到 UI 线程执行, 且 Stop 包 try/catch(状态竞争时可能抛异常)
    /// </summary>
    /// <summary>
    /// 播完了。**刻意不调用 `_engine.Stop()`**:
    /// Stop 会把视频输出整个拆掉, 那个 HWND 就成一块没有内容的空白面 —— 浅色界面下看着
    /// 就是"整块全白"(用户报的就是这个)。停在那里不动、上面盖一层遮罩, 既挡住空白,
    /// 又能顺手给出"重播"入口; 下次播放走 RestartFromBeginning 把时间归零。
    ///
    /// LibVLC 官方警告: 绝不能在其事件回调线程里直接操作播放器(必死锁), 所以这里依旧
    /// 异步派发到 UI 线程。
    /// </summary>
    private void OnEndReached(object? sender, EventArgs e)
    {
        // ★ 2026-11-19(issue #88 的"偶现"): 事件在 LibVLC 线程触发, 派发到 UI 时可能已经换片。
        //   记下触发那一刻的 Media 代次, 派发体里比对不上就直接丢弃 —— 旧 input 的 EOF
        //   绝不能把刚起来的新片盖成「已播完」。
        var epoch = _mediaEpoch;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || epoch != _mediaEpoch) return;
            HandleEndReached();
        }));
    }

    private void HandleEndReached()
    {
        // 已经在「已播完」态: 重复的 EOF 事件(同一条 input 可能补发)不再处理,
        // 否则会在重播页上又触发一次重建/续播。
        if (_ended) return;

        // 结束时 mpv 的 paused-for-cache 可能还停在 true; 本地遮罩不能因此被卡住。
        _mpvBuffering = false;

        // ★★★ 2026-12-06(issue #146「看直播时明明没播完却弹出已播完」):
        //   直播的 EOF 不是"播完了" —— B 站直播是长时间 FLV 长连接, 断流 /
        //   CDN 节点轮换 / 转播切源都会让引擎发一次 EOF, 而这一场其实还在继续。
        //   这条分支只做自动重连, 永远不进下面的「已播完」路径。
        if (_isLive)
        {
            HandleLiveEndReached();
            return;
        }

        // ---- 提前结束(假 EOF)的处置 ----
        // 远端流可能在离结尾还很远时 EOF(网络截断 / 服务端只给到某一段 / seek 甩到流尾),
        // 这类事件绝不能当成"播完了"。具体走哪条路交给 PlaybackEndPolicy:
        //   · 位置真的在片尾 / 时长未知 → Finished;
        //   · 有未落地的 seek → 重建到目标(只给一次预算);
        //   · 普通提前 EOF → 从最后已知位置续播(最多 3 次, 防止无限重建);
        //   · 都接不上 → 兜底从头起播一次; 仍失败 → 失败重试态。
        //   (直播在上面就已经单独分流走了, 不会走到这里。)
        // 以前这里直接按"有没有独立音轨"决定救不救, 单文件源(durl/合流)会被漏掉,
        // 而且预算用完后一律显示「已播完」—— 那正是 issue #88/#93 的主要症状。
        //
        // 长度基准仍用 **_engine.LengthMs**(LibVLC 实际解封装出的时长), 而不是接口 timelength:
        // 后者常比流长几秒, 按它判断会把"正常播完"误判成提前结束, 触发一次无谓回跳。
        var effectiveTotalMs = _engine.LengthMs > 0 ? _engine.LengthMs : _totalMs;
        var seekAgeMs = _seekIssuedAt >= 0
            ? Environment.TickCount64 - _seekIssuedAt
            : long.MaxValue;
        var seekLooksUnlanded = _lastSeekTargetMs >= 0 &&
                                seekAgeMs <= SeekEofRecoverWindowMs &&
                                Math.Abs(_lastKnownMs - _lastSeekTargetMs) > SeekEofRecoverMinMissMs;
        // ★★★ 2026-11-19(issue #88 / #93): 到底是不是"播完了"由 PlaybackEndPolicy 统一裁决。
        //   核心约束: **位置还在中间时绝不返回 Finished** —— 以前"重建预算用完"就直接
        //   显示已播完, 正是用户报的"拖动进度条/从历史打开长视频后直接显示已播完"。
        var canResumeFromPosition = !_isLive &&
                                    _lastKnownMs > 0 &&
                                    _lastKnownMs - _lastEofResumeMs >= EofResumeMinAdvanceMs &&
                                    !string.IsNullOrEmpty(_lastPlayUrl);
        var action = PlaybackEndPolicy.Decide(
            posMs: _lastKnownMs,
            durationMs: effectiveTotalMs,
            isLive: _isLive,
            seekPending: _pendingSeekMs >= 0,
            seekLooksUnlanded: seekLooksUnlanded,
            seekRebuildTried: _eofSeekRebuildTried,
            canResume: canResumeFromPosition,
            resumeCount: _eofResumeCount,
            resumeMax: EofResumeMax,
            restartFromStartTried: _eofFallbackToStartTried,
            hasPlayableSource: !string.IsNullOrEmpty(_lastPlayUrl),
            liveReconnectCount: _liveReconnectAttempts,
            liveReconnectMax: LiveReconnectMaxAttempts);

        PlayerLog.Write(
            $"[EndReached] action={action} pos={_lastKnownMs}ms length={effectiveTotalMs}ms " +
            $"pending={_pendingSeekMs} target={_lastSeekTargetMs} unlanded={seekLooksUnlanded} " +
            $"resume={_eofResumeCount}/{EofResumeMax} fallback={_eofFallbackToStartTried}\n");

        switch (action)
        {
            case PlaybackEndAction.ReconnectLive:
            {
                // 防御性分支: 正常路径已在 HandleEndReached 顶部按 _isLive 分流。
                _ = ReconnectLiveAsync();
                return;
            }

            case PlaybackEndAction.RebuildSeek:
            {
                var target = _pendingSeekMs >= 0 ? _pendingSeekMs : _lastSeekTargetMs;
                _ended = false;
                _eofSeekRebuildTried = true;
                PlayerLog.Write(
                    $"[EndReached] 疑似远跳假EOF(target={target}ms time={_lastKnownMs}ms " +
                    $"pending={_pendingSeekMs}) → 重建 Media 续跳\n");
                // ★ 先换文案再清看门狗并保持遮罩可见: 避免淡出/淡入造成闪屏。
                ShowLoading("正在跳转…");
                ClearSeekWatchdog(hideBuffering: false);
                RebuildMediaAndSeek(target);
                return;
            }

            case PlaybackEndAction.ResumeFromPosition:
            {
                _eofResumeCount++;
                _lastEofResumeMs = _lastKnownMs;
                var resume = _lastKnownMs;
                PlayerLog.Write(
                    $"[EndReached] 提前 EOF → 从 {resume}ms 续播(第{_eofResumeCount}次)\n");
                ShowLoading("正在继续播放…");
                // 起播后由 Playing 事件恢复到断点(见 _resumeAfterSwitchMs 那套机制)
                _resumeAfterSwitchMs = resume;
                _resumeIsSeekTarget = false;
                // ★★★ 必须先 Stop: EOF 后那条 input 停在 ENDED, 直接 play() 会被忽略
                //   (与 RebuildMediaAndSeek 同一条 LibVLC 规则) —— 否则自救只是白转圈。
                try { _engine.Stop(); } catch { }
                // ★ 2026-11-14(issue #81): 聆听态只能续音轨。原来无条件用
                //   BuildMedia(_lastPlayUrl, _lastAudioUrl) —— 在聆听态下会把"视频+音轨"
                //   整个塞回来(画面突然复活、还多拉一路视频流)。与 EnterListenMode /
                //   RebuildMediaAndSeek 的约定保持一致。
                try
                {
                    if (_isListenMode && !string.IsNullOrEmpty(_listenAudioUrl))
                        PlayMedia(BuildMedia(_listenAudioUrl!, null));
                    else
                        PlayMedia(BuildMedia(_lastPlayUrl!, _lastAudioUrl));
                }
                catch { }
                return;
            }

            case PlaybackEndAction.RestartFromStart:
            {
                _eofFallbackToStartTried = true;
                _ended = false;
                PlayerLog.Write("[EndReached] 续播/重建都接不上 → 兜底从头起播\n");
                Svc.Toast.Show("无法从上次位置继续播放，已从头开始");
                ClearSeekWatchdog(hideBuffering: false);
                RebuildMediaAndSeek(0, loadingText: "正在重新播放…", retryOnFailure: true);
                return;
            }

            case PlaybackEndAction.Fail:
            {
                _ended = false;
                CancelAutoPlayCountdown();
                ClearSeekWatchdog(hideBuffering: false);
                RestoreVolumeAfterSeek();
                HideLoading();
                PlayerLog.Write("[EndReached] 提前结束且无法自救 → 失败重试态(不显示已播完)\n");
                // 先把真实位置落库: 点「重试」/下次打开能从断点接上, 而不是从头。
                if (_lastKnownMs > 0 && !_isLive && !_isLocalPlayback)
                    Svc.PlaybackProgress.SaveNow(_currentBvid, _currentCid,
                        _lastKnownMs, effectiveTotalMs, false, false);
                ShowFail("播放中断，请点击重试");
                return;
            }
        }

        // ================= 真的播完了 =================
        _ended = true;
        RestoreVolumeAfterSeek();   // 播完若还挂在 seek 静音里, 立刻恢复(重播/下一条别哑)
        // ★ 收掉所有残留遮罩: 以前只收"正在缓冲…", 若停在"正在跳转…"就会在
        //   半透明的「已播完」后面继续转圈(issue #88 截图)。
        HideLoading();
        EndStallWatch();
        // ★ 2026-12: keep-open=yes + keep-open-pause=yes => EOF 停在最后一帧,
        //   不再需要把 VideoAreaRoot 压黑 (旧版 keep-open=no 时 vout 会被拆掉,
        //   视频 HWND 露出白底, 才需要黑布)。最后帧保留在「已播完」半透明遮罩下,
        //   观感比黑屏自然; 重播/换片时 loadfile replace 会正常替换。
        PlayerLog.Write(
            $"[EndReached] keep-open 保留最后帧 time={_lastKnownMs} bgBefore={DescribeVideoAreaBg()}\n");
        // 播完了: 跳转看门狗必须收掉 —— 它在外面的条件是 !_ended, 留着 _pendingSeekMs >= 0
        // 会让卡顿检测被永久跳过(那个判断里也有 _pendingSeekMs >= 0), 之后重播的卡顿就不再提示了。
        _pendingSeekMs = -1;
        _seekObservedMs = -1;
        if (_progressTimer != null) _progressTimer.Interval = ProgressTickIdle;
        // 字幕必须藏: 播完页下面还挂着最后一行字幕, 起重播后又会闪出旧文本
        HideSubtitleLayer();
        // 播完页(2026-12-05): 统一入口 —— 顺带收控制栏、恢复光标、按片源类型切完整/简易态。
        ShowEndPage();
        // 进度条钉在满格 + 时间显示成总时长, 否则 Position 可能报 0, 看起来像"回到开头了"
        UpdateProgressUi();
        UpdatePlayButton();

        // 播到结尾也算一次"自然的段落结束", 把进度补报到云端(下次能从结尾续上)。
        // 注意不能用 _engine.TimeMs —— EOF 之后它已经归零, 会把云端进度错误地报成 0;
        // 用 TimeChanged 留底的 _lastKnownMs 才是真实看完的位置。
        // ★ 本机记录在看完时删除: 下次打开这条视频应该从头开始, 而不是一进去就播完。
        Svc.PlaybackProgress.MarkCompleted(_currentBvid, _currentCid);
        if (_aid > 0 && _currentCid > 0)
            _ = Svc.HistorySync.ReportNowAsync(_aid, _currentCid, _lastKnownMs / 1000);

        // ★ 自动连播(2026-11-19): 有下一条就起 5 秒倒计时, 没有就保持「已播完 + 重播」。
        //   放在最后: 上面那条 MarkCompleted / 历史补报说的是**这一条**播完了, 必须先落库,
        //   否则换片之后这些状态就跟着新视频走了。
        TryStartAutoPlayCountdown();
    }

}

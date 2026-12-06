using System;
using System.Threading.Tasks;
using System.Windows;
using BiliDesk.Helpers;
using BiliDesk.Playback;
using BiliDesk.Services;

namespace BiliDesk.Views;

/// <summary>
/// ★ 2026-12-06 由上游移植（`f57c8de` + `86b6c46` 的直播部分，按 mpv 内核重写）。
/// 本文件：直播断流自动重连。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    // ------------------------------------------------------------ 直播断流自动重连(issue #146)
    //
    // 现象: 看赛事直播时, 画面还在播、弹幕还在滚, 却弹出「已播完 + 重播」遮罩。
    //
    // 根因: B 站直播是一条长时间 FLV 长连接。断流 / CDN 节点轮换 / 转播切源
    //       (赛事在两个比赛之间切换导播)都会让播放引擎发一次 EOF,
    //       而这一场其实还在继续。旧代码把「直播 EOF」直接判成 Finished,
    //       于是界面进了播完态 —— 也就是 issue 截图里的那一幕。
    //
    // 修法: 直播的 EndReached 一律先自动重连(重取播放地址 → 起新 input),
    //       只有连续重连都失败(或取流接口明确说房间已下播)才落到失败重试态。
    //       **直播永远不会显示「已播完 + 重播」**。
    //
    // ★ 为什么不直接复用 LoadLiveAsync: 那条路会重新拉主播信息、重连弹幕 WS、
    //   重置整块界面。断流时弹幕连接通常还活着, 重连弹幕反而丢消息; 这里只需要
    //   "换一条视频流", 与「切换直播清晰度」的重建方式一致。

    /// <summary>一次断流最多自动重连几次(超过就交给失败遮罩上的「重试」)。</summary>
    private const int LiveReconnectMaxAttempts = 3;

    /// <summary>重连失败后的退避间隔: 首次很快(多是瞬时断流), 后面逐渐拉长。</summary>
    private static readonly int[] LiveReconnectBackoffMs = { 1_500, 3_000, 5_000 };

    /// <summary>
    /// 稳定播放超过这个时长, 才把本次断流的重连预算清零 ——
    /// 既能防止"连上 2 秒又断"的死循环, 又让稳定看了几分钟后偶发断流还能继续救。
    /// </summary>
    private const int LiveReconnectStableMs = 30_000;

    /// <summary>
    /// 记下本次直播连接"第一次真的播起来"的时刻(由 Playing 事件调用)。
    /// ★ 只在第一次落锚: Playing 会因 seek / 暂停恢复反复触发, 每次都刷新时间戳会让
    ///   "稳定播放 30s"永远达不到。每次新 input 都先把 <c>_livePlayingSince</c> 清成 0
    ///   (见 <see cref="PlayLiveStream"/>)。
    /// </summary>
    private void NoteLivePlaying()
    {
        if (_livePlayingSince != 0) return;
        _livePlayingSince = Environment.TickCount64;
    }

    /// <summary>
    /// 复位直播连接会话状态: 重连预算、在途闸、稳定播放锚点、候选线路、轮换游标,
    /// 并把会话代次 `++`(让还挂在 await 里的旧重连任务作废)。
    ///
    /// ★ 两个调用点:
    ///   · <see cref="ResetForNewMedia"/> —— 换片/换直播间;
    ///   · <see cref="LoadLiveAsync"/> —— 首次进入直播间, 以及失败遮罩上的「重试」
    ///     (那条路不经过换片重置)。两处都必须清: 否则上一轮那串还在退避等待里的重连任务
    ///     会在几秒后醒来, 跟这次新连接抢同一个播放器。
    /// ★ 代次只增不减(与 _loadGen/_mediaEpoch 同理): 它的语义正是"让旧任务作废",
    ///   清回同一个值反而会让旧任务重新撞上。
    /// </summary>
    private void ResetLiveReconnectState()
    {
        _liveReconnectAttempts = 0;
        _liveReconnectInFlight = false;
        _livePlayingSince = 0;
        _liveConnectionGen++;
        // 候选线路属于"上一次取流": 换片/重试都会重新取, 留着只会让轮换基于过期列表。
        _liveUrlCandidates.Clear();
        _liveUrlIndex = 0;
    }

    /// <summary>
    /// 从候选里挑下一条直播线路: **优先 host 与当前正在播的那条不同**, 并推进轮换游标。
    /// 候选为空返回 null(调用方退回接口给的第一条)。
    /// </summary>
    private string? PickNextLiveUrl()
    {
        var candidates = _liveUrlCandidates;
        if (candidates.Count == 0) return null;
        if (candidates.Count == 1)
        {
            _liveUrlIndex = 0;
            return candidates[0];
        }

        // 先找"换一条线路"; 全都同 host(接口只给了一个 CDN)时退化成单纯轮换。
        var idx = LiveUrlRotation.FindAlternateIndex(candidates, _lastPlayUrl, _liveUrlIndex + 1);
        if (idx < 0) idx = LiveUrlRotation.NextIndex(_liveUrlIndex, candidates.Count);

        _liveUrlIndex = idx;
        return candidates[idx];
    }

    /// <summary>
    /// 直播收到 EOF: 判断还能不能自动重连, 然后行动。<b>始终不会进入「已播完」态。</b>
    /// </summary>
    private void HandleLiveEndReached()
    {
        if (_closing) return;
        // 已经落到失败遮罩: 重复的 EOF/error 事件不再重复走一遍(否则会反复 Stop 弹幕、反复写日志)。
        // 用户点「重试」会走 LoadLiveAsync → ResetLiveReconnectState 重新开始。
        if (FailOverlay != null && FailOverlay.Visibility == Visibility.Visible) return;

        // ★ 稳定播放够久就先把预算还回去: 看半小时后偶发一次断流, 应该还能救满 3 次,
        //   而不是继承半小时前那几次失败。判据挂在**断流这一刻**, 不依赖 Playing 事件
        //   的触发次数(seek / 暂停恢复都会让它反复触发)。
        if (_livePlayingSince > 0 &&
            Environment.TickCount64 - _livePlayingSince >= LiveReconnectStableMs)
        {
            _liveReconnectAttempts = 0;
            PlayerLog.Write("[Live] 已稳定播放超过 30s → 重连预算回满\n");
        }

        var action = PlaybackEndPolicy.Decide(
            posMs: 0,
            durationMs: 0,
            isLive: true,
            seekPending: false,
            seekLooksUnlanded: false,
            seekRebuildTried: false,
            canResume: false,
            resumeCount: 0,
            resumeMax: 0,
            restartFromStartTried: false,
            hasPlayableSource: !string.IsNullOrEmpty(_lastPlayUrl),
            liveReconnectCount: _liveReconnectAttempts,
            liveReconnectMax: LiveReconnectMaxAttempts);

        if (action == PlaybackEndAction.ReconnectLive)
        {
            _ = ReconnectLiveAsync();
            return;
        }

        // 预算用完 / 地址都没了: 失败重试态, 绝不显示「已播完」。
        PlayerLog.Write("[Live] 断流且重连预算用完 → 失败重试态(不显示已播完)\n");
        StopLiveDanmaku();
        ShowFail("直播连接中断，请点击重试");
    }

    /// <summary>
    /// 直播断流自动重连: 重取播放地址 → Stop 旧 input → 起一条全新直播流。
    /// 不动弹幕连接(视频流断了弹幕往往还在, 重连 WS 反而会丢消息)。
    /// </summary>
    private async Task ReconnectLiveAsync()
    {
        if (_closing || !_isLive || _liveReconnectInFlight || _switchingQuality) return;

        var roomId = _liveRoomId;
        if (roomId <= 0)
        {
            ShowFail("直播连接中断，请点击重试");
            return;
        }

        var gen = _liveConnectionGen;
        _liveReconnectInFlight = true;
        try
        {
            // ★ 循环条件看**累计**次数, 不是本次调用内的局部计数: 一次断流救回来后
            //   如果很快又断, 下一轮 ReconnectLiveAsync 必须接着上一轮的预算往下数,
            //   否则"断-连-断-连"会变成永远重连不完的死循环。
            while (_liveReconnectAttempts < LiveReconnectMaxAttempts)
            {
                if (!IsCurrentLiveSession(roomId, gen)) return;

                _liveReconnectAttempts++;
                ShowLoading("直播流中断，正在重连…");
                PlayerLog.Write(
                    $"[Live] 断流重连第 {_liveReconnectAttempts}/{LiveReconnectMaxAttempts} 次 room={roomId}\n");

                var (ok, err, url, actualQn, qualities, urls) =
                    await Svc.Api.GetLivePlayUrlAsync(roomId, _liveQn);
                if (!IsCurrentLiveSession(roomId, gen)) return;

                if (!ok || string.IsNullOrEmpty(url))
                {
                    // 接口明确说房间没开播: 这一场确实结束了, 再重试也没意义。
                    if (IsLiveOfflineError(err))
                    {
                        PlayerLog.Write($"[Live] 房间已下播({err}) → 直播已结束\n");
                        StopLiveDanmaku();
                        ShowFail("直播已结束");
                        return;
                    }
                    PlayerLog.Write($"[Live] 重连取流失败: {err}\n");
                }
                else
                {
                    // ★ 断流重连优先**换一条线路**(host 与刚才那条不同)。
                    //   以前每次都取 url_info[0], 线路劣化时会反复断在同一条上。
                    _liveUrlCandidates = urls;
                    var next = PickNextLiveUrl() ?? url;
                    _lastPlayUrl = next;
                    _lastAudioUrl = null;   // 直播是单流, 没有独立音轨
                    _qualities.Clear();
                    _qualities.AddRange(qualities);
                    if (actualQn > 0) { _currentQn = actualQn; _liveQn = actualQn; }
                    FillQualityMenu(actualQn);

                    // 新 input 的媒体时间从 0 开始: 在飞的滚动弹幕时间轴对不上, 清掉
                    // (右侧聊天列表保留, 与「切换直播清晰度」同款)。
                    ResetLiveDanmakuLayer();

                    // 已有 input 在播时 play() 会被忽略, 必须先 Stop。
                    try { _engine.Stop(); } catch { /* 旧 input 可能已经拆解 */ }

                    // 直播缓冲自适应: 记一次断流, 之后同一条线路的缓存会加深。
                    BufferPolicy.ReportLiveReconnect(next);

                    if (PlayLiveStream(next, roomId))
                    {
                        PlayerLog.Write($"[Live] 重连起播成功 host={LiveUrlRotation.HostOf(next)}\n");
                        return;   // 遮罩由 Playing 事件收起
                    }
                    PlayerLog.Write("[Live] 重连取到地址但起播失败\n");
                }

                if (_liveReconnectAttempts < LiveReconnectMaxAttempts)
                {
                    var idx = Math.Min(_liveReconnectAttempts - 1, LiveReconnectBackoffMs.Length - 1);
                    await Task.Delay(LiveReconnectBackoffMs[idx]);
                    if (!IsCurrentLiveSession(roomId, gen)) return;
                }
            }

            PlayerLog.Write("[Live] 自动重连全部失败 → 失败重试态\n");
            StopLiveDanmaku();
            ShowFail("直播连接中断，请点击重试");
        }
        catch (Exception ex)
        {
            PlayerLog.Write($"[Live] 重连异常: {ex.Message}\n");
            if (!_closing) ShowFail("直播连接中断，请点击重试");
        }
        finally
        {
            // ★ 只有还属于本次会话才关闸: 期间用户可能点了「重试」开了新会话,
            //   那串重连会自己管自己的闸, 这里清掉会让它失去防重入保护。
            if (gen == _liveConnectionGen) _liveReconnectInFlight = false;
        }
    }

    /// <summary>重连任务每次 await 之后都要确认: 还是同一个直播会话、没换房间、没关窗。</summary>
    private bool IsCurrentLiveSession(long roomId, int gen)
        => !_closing && _isLive && roomId == _liveRoomId && gen == _liveConnectionGen;

    /// <summary>取流接口是否明确表示"房间没在直播"(主播下播 / 未开播)。</summary>
    private static bool IsLiveOfflineError(string? err)
        => !string.IsNullOrEmpty(err) &&
           (err.Contains("还没有开播", StringComparison.Ordinal) ||
            err.Contains("未开播", StringComparison.Ordinal) ||
            err.Contains("已下播", StringComparison.Ordinal));
}

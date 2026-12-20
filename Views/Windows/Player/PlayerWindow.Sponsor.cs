using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using BiliDesk.Models;
using BiliDesk.Playback;
using BiliDesk.Services;

namespace BiliDesk.Views;

/// <summary>
/// 「空降助手」: 按社区标注自动跳过赞助/推广片段(2026-12-11 恢复, 数据源换成社区节点)。
///
/// ## 几个不能动的约束
///   · **绝不阻塞起播**: 查询与取流并行, 结果晚到就交给 500ms 心跳按正常时机跳 ——
///     绝不能为了"开场就是广告"去等它(2026-10-30 的教训: 服务端首包 2.6 秒,
///     等 800ms 的结果是每条视频白等且一次也没跳成)。
///   · **绝不抢用户的跳转**: 正在拖动进度条 / 上一次 seek 还没落地 / 视频暂停中都不跳
///     (见 MaybeSkipSponsor 的闸门)。
///   · **绝不重复跳**: 每条片段处理过一次(跳过或撤回)就进 _sponsorHandled, 撤回后不会再被跳走。
///   · 任何失败都静默: 没有片段就是没有片段, 不弹错、不影响播放。
/// </summary>
public partial class PlayerWindow
{
    /// <summary>服务端返回的原始片段(未按开关/类别过滤) —— 改设置时用它重算, 不再发请求</summary>
    private IReadOnlyList<SponsorSegment> _sponsorRaw = Array.Empty<SponsorSegment>();

    /// <summary>当前真正生效的片段(已按开关 + 勾选类别过滤 + 按起点排序)</summary>
    private IReadOnlyList<SponsorSegment> _sponsorActive = Array.Empty<SponsorSegment>();

    /// <summary>已经处理过的片段 key(跳过 / 被用户撤回)。★ 换片时必须清</summary>
    private readonly HashSet<string> _sponsorHandled = new(StringComparer.Ordinal);

    /// <summary>在途查询的取消源(换片 / 关窗时掐掉, 免得旧结果写进新片)</summary>
    private CancellationTokenSource? _sponsorCts;

    /// <summary>最近一次被跳过的片段 —— 「撤回」要退回到它的开头</summary>
    private SponsorSegment? _lastSkipSegment;

    /// <summary>跳过提示条的自动收起定时器。★ 由 StopAllTimers 反射自动停, 不必登记</summary>
    private DispatcherTimer? _skipNoticeTimer;

    /// <summary>
    /// 这份片段数据属于哪个视频(bvid|cid)。
    /// ★ 登记在 PerMediaStateFields 里: 换片必须换 key, 否则"查 A 的结果"会被当成"B 的"落地。
    /// </summary>
    private string _sponsorKey = "";

    /// <summary>进度条色块上次是按哪个时长/宽度画的 —— 变了才重画(时长要到取流之后才知道)</summary>
    private (long Total, double Width) _sponsorMarksDrawnFor;

    // ------------------------------------------------------------ 查询与落地

    /// <summary>当前视频的身份串(bvid|cid), 用于判断"这份片段数据还是不是当前这个视频的"</summary>
    private string SponsorKey() => _currentBvid + "|" + _currentCid;

    /// <summary>
    /// 起播流程里调一次(详情到手、cid 定下来之后)。
    /// ★ **不 await**: 查询与取流并行; 没有在线语境(直播 / 本地文件)或功能没开时一个请求都不发。
    /// </summary>
    private void StartSponsorQuery()
    {
        CancelSponsorFetch();

        // 上一条视频的片段/提示/去重表一律作废 —— 不然新片会按旧片的时间轴跳。
        _sponsorRaw = Array.Empty<SponsorSegment>();
        _sponsorActive = Array.Empty<SponsorSegment>();
        _sponsorHandled.Clear();
        _lastSkipSegment = null;
        RenderSponsorMarks();
        HideSkipNotice();
        // ★ 空串 = "这条视频没有发过查询"。它同时是"这份数据属于哪个视频"的钥匙:
        //   没发过查询就不该有任何在途结果能落地(见 LoadSponsorAsync 的 key 比对),
        //   以及"播放中打开开关时要不要补发一次查询"的判定依据(见 OnSponsorSettingsChanged)。
        _sponsorKey = "";

        if (!Svc.Settings.SponsorBlockEnabled) return;
        if (_isLive || _isLocalPlayback) return;
        if (_currentCid <= 0 || string.IsNullOrEmpty(_currentBvid)) return;

        _sponsorKey = SponsorKey();
        var cts = new CancellationTokenSource();
        _sponsorCts = cts;
        _ = LoadSponsorAsync(_currentBvid, _currentCid, _sponsorKey, cts);
    }

    /// <summary>
    /// 后台取片段并落地。
    /// ★ 只认"还是同一个视频"的那份数据 —— 用户可能已经换片/关窗了。
    /// </summary>
    private async Task LoadSponsorAsync(string bvid, long cid, string key, CancellationTokenSource cts)
    {
        IReadOnlyList<SponsorSegment> raw;
        try
        {
            raw = await Svc.Sponsor
                .GetRawAsync(bvid, cid, Svc.Settings.SponsorBlockServerUrl, cts.Token)
                .ConfigureAwait(true);
        }
        catch
        {
            raw = Array.Empty<SponsorSegment>();   // 服务本身不抛, 这里只兜"没想到的情况"
        }

        if (_closing || cts.IsCancellationRequested || key != _sponsorKey) return;

        _sponsorRaw = raw;
        RecalcSponsorActive();
        if (raw.Count > 0)
            PlayerLog.Write($"[Sponsor] {bvid} cid={cid} raw={raw.Count} active={_sponsorActive.Count}\n");
    }

    /// <summary>换片 / 关窗时掐掉还没回来的查询(否则上一个视频的结果会写进新视频的状态)</summary>
    private void CancelSponsorFetch()
    {
        var cts = _sponsorCts;
        _sponsorCts = null;
        if (cts == null) return;
        try { cts.Cancel(); } catch { /* 已经取消了也无所谓 */ }
        try { cts.Dispose(); } catch { }
    }

    /// <summary>
    /// 按当前设置从**原始数据**里重算"该跳哪些", 并同步刷新进度条上的色块。
    /// 用原始数据算, 所以用户在设置页改类别时不需要再问一次第三方。
    /// </summary>
    private void RecalcSponsorActive()
    {
        _sponsorActive = SponsorSkipPolicy.Select(
            _sponsorRaw, _currentCid, Svc.Settings.SponsorBlockEnabled, Svc.Settings.SponsorBlockCategories);
        _sponsorMarksDrawnFor = default;   // 片段变了, 色块必须重画
        RenderSponsorMarks();
    }

    /// <summary>
    /// 设置页动了"跳过赞助片段"(开关 / 类别 / 服务器): 关掉要**下一次心跳立刻**停跳,
    /// 改类别要立刻重算。两者都用手里已有的原始数据完成, 不产生新请求。
    /// ★ 改服务器时缓存已由 SettingsStore 清掉, 但这片视频不会自动重新查 —— 回设置页改完
    ///   再回来重播才是新节点的数据; 那是可以的, 不值得为它再造一条重查路径。
    /// </summary>
    private void OnSponsorSettingsChanged() => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_closing) return;
        RecalcSponsorActive();
        if (!Svc.Settings.SponsorBlockEnabled)
        {
            HideSkipNotice();
            return;
        }
        // 开关是在**播放中**才打开的: 这条视频从来没有发过查询(开关关着时一个请求都不发)。
        // 不补发的话用户看到的是"开了开关却没反应", 得等下一个视频 —— 那看起来就像开关坏了。
        if (_sponsorRaw.Count == 0 && _sponsorKey.Length == 0 &&
            !_isLive && !_isLocalPlayback &&
            _currentCid > 0 && !string.IsNullOrEmpty(_currentBvid))
        {
            StartSponsorQuery();
        }
    }));

    // ------------------------------------------------------------ 心跳里的跳过判定

    /// <summary>
    /// 心跳里的跳过判定。六道闸门缺一不可:
    ///   · <c>_pendingSeekMs</c> —— 上一次跳转还没确认时再跳会把目标改来改去, 让看门狗去重发;
    ///   · <c>_isSeeking</c> —— 用户正拖着进度条, 这时跳是跟用户抢;
    ///   · <c>_isLive/_isLocalPlayback</c> —— 没有在线语境, 也没有片段数据;
    ///   · <c>_engine.LengthMs &lt;= 0</c> —— 还没探到时长, Time 不可信;
    ///   · <c>_engine.IsPlaying</c> —— 暂停时**不跳**: 用户暂停往往就是为了看清这一帧
    ///     (截图/读字幕), 把画面推走是喧宾夺主; 恢复播放后自然会跳;
    ///   · <see cref="SponsorSkipPolicy.MinRemainMs"/> —— 快到片段尾巴了, 跳过去只前进一点点,
    ///     观感像画面抽了一下(判定在 policy 里)。
    /// </summary>
    private void MaybeSkipSponsor()
    {
        if (_closing || _engine == null) return;
        if (_sponsorActive.Count == 0) return;
        if (!Svc.Settings.SponsorBlockEnabled) return;
        if (_isLive || _isLocalPlayback) return;
        if (_ended || _isSeeking) return;
        if (_pendingSeekMs >= 0) return;
        if (_engine.LengthMs <= 0) return;
        if (!_engine.IsPlaying) return;

        var t = _engine.TimeMs;
        var due = SponsorSkipPolicy.FindDue(_sponsorActive, t, _sponsorHandled);
        if (due == null) return;

        _sponsorHandled.Add(SponsorSkipPolicy.KeyOf(due));
        SkipSponsorSegment(due, t);
    }

    /// <summary>
    /// 真正跳过去。
    /// ★ 走 <see cref="SeekTo"/>(“所有跳转必须走这里”那条约定), 不自拼 `MarkSeekIssued` + 设 `Time`:
    ///   那会丢掉 SeekTo 的目标夹取(脏数据 EndMs 超出时长时目标永远对不上)、
    ///   “已播完 ⇒ 先重建 Media”（已结束的 input 上 seek 是无效操作）与两道预算复位。
    /// </summary>
    private void SkipSponsorSegment(SponsorSegment seg, long fromMs)
    {
        _lastSkipSegment = seg;
        SeekTo(seg.EndMs);
        ShowSkipNotice($"已跳过{seg.Label} {DurationText(seg.EndMs - fromMs)}");
        PlayerLog.Write(
            $"[Sponsor] skip {seg.Category} {seg.StartSec:0.##}~{seg.EndSec:0.##}s (from {fromMs / 1000.0:0.##}s)\n");
    }

    /// <summary>跳过时长的读法("13 秒" / "1 分 20 秒")—— 比 m:ss 那个时间戳格式更像"省了多少"</summary>
    private static string DurationText(long ms)
    {
        var seconds = Math.Max(1, (int)Math.Round(ms / 1000.0));
        if (seconds < 60) return seconds + " 秒";
        var minutes = seconds / 60;
        var rest = seconds % 60;
        return rest == 0 ? $"{minutes} 分钟" : $"{minutes} 分 {rest} 秒";
    }

    // ------------------------------------------------------------ 跳过提示 + 撤回

    /// <summary>显示跳过提示(带「撤回」)。常驻 6 秒 —— 短了来不及反应, 长了挡画面。</summary>
    private void ShowSkipNotice(string text)
    {
        if (SkipNoticeBorder == null || SkipNoticeText == null) return;
        SkipNoticeText.Text = text;
        SkipNoticeBorder.BeginAnimation(OpacityProperty, null);
        SkipNoticeBorder.Opacity = 0;
        SkipNoticeBorder.Visibility = Visibility.Visible;
        SkipNoticeBorder.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));

        // 复用同一个定时器实例(只改间隔), 不要每次提示都 new 一个: DispatcherTimer 一旦
        // Start 就会被 Dispatcher 长期持有, 反复建新的等于反复往 Dispatcher 上挂对象。
        if (_skipNoticeTimer == null)
        {
            _skipNoticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            _skipNoticeTimer.Tick += (_, _) =>
            {
                _skipNoticeTimer?.Stop();
                HideSkipNotice();
            };
        }
        else
        {
            _skipNoticeTimer.Stop();
        }
        _skipNoticeTimer.Start();
    }

    /// <summary>收起跳过提示(淡出后真正隐藏, 并把基准透明度归零 —— 下次才能再从 0 淡入)</summary>
    private void HideSkipNotice()
    {
        _skipNoticeTimer?.Stop();
        if (SkipNoticeBorder == null || SkipNoticeBorder.Visibility != Visibility.Visible) return;

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));
        fade.Completed += (_, _) =>
        {
            SkipNoticeBorder.BeginAnimation(OpacityProperty, null);
            SkipNoticeBorder.Opacity = 0;
            SkipNoticeBorder.Visibility = Visibility.Collapsed;
        };
        SkipNoticeBorder.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// 「撤回」: 退回被跳过的那条片段的开头。
    /// 这条片段已经在 _sponsorHandled 里, 所以退回去之后**不会**再被自动跳走 —— 这正是撤回的意义。
    /// </summary>
    private void OnSkipUndoClick(object sender, RoutedEventArgs e)
    {
        var seg = _lastSkipSegment;
        HideSkipNotice();
        if (_closing || _engine == null || seg == null) return;

        SeekTo(seg.StartMs);
        PlayerLog.Write($"[Sponsor] undo -> {seg.StartSec:0.##}s\n");
    }

    // ------------------------------------------------------------ 进度条上的片段色块

    /// <summary>类别 → 色块笔刷(建一次就冻结复用; 色块每帧都在重画, 别每次都 new 一个)</summary>
    private static readonly Dictionary<string, Brush> SponsorMarkBrushes = new(StringComparer.Ordinal);

    private static Brush SponsorMarkBrush(string category)
    {
        lock (SponsorMarkBrushes)
        {
            if (SponsorMarkBrushes.TryGetValue(category, out var cached)) return cached;

            var brush = new SolidColorBrush(Colors.Gray);
            try
            {
                if (ColorConverter.ConvertFromString(SponsorCategories.MarkColorHex(category)) is Color c)
                    brush = new SolidColorBrush(c);
            }
            catch
            {
                // 颜色表写错不该让播放器崩: 灰块照旧能表达"这一段有东西"
            }
            brush.Freeze();
            SponsorMarkBrushes[category] = brush;
            return brush;
        }
    }

    /// <summary>
    /// 只在"时长或轨道宽度变了"时才重画。
    /// ★ 为什么要这道闸: 片段通常比时长先到(查询与取流并行, 时长要等取流回来),
    ///   落地那一刻 _totalMs 还是 0, 按比例画不出来。挂在心跳上按需补画最省事。
    /// </summary>
    private void MaybeRenderSponsorMarks()
    {
        if (SponsorMarks == null) return;
        var total = _totalMs > 0 ? _totalMs : (_engine?.LengthMs ?? 0);
        var width = SponsorMarks.ActualWidth;
        if (total == _sponsorMarksDrawnFor.Total && width == _sponsorMarksDrawnFor.Width) return;
        RenderSponsorMarks();
    }

    /// <summary>
    /// 把"当前生效的片段"画成进度条上的色块。
    ///
    /// 只画 _sponsorActive(已按开关 + 勾选类别过滤) —— 所以关掉开关、改类别时它跟着变,
    /// 与"实际会跳哪些"永远一致, 不会出现"画了色块却不跳"的鬼故事。
    /// 每段长度按毫秒比例映射; 起点/终点都 clamp 到轨道内, 防止服务端给的脏数据(超出时长)画出界。
    /// </summary>
    private void RenderSponsorMarks()
    {
        if (SponsorMarks == null) return;
        SponsorMarks.Children.Clear();

        var total = _totalMs > 0 ? _totalMs : (_engine?.LengthMs ?? 0);
        _sponsorMarksDrawnFor = (total, SponsorMarks.ActualWidth);
        if (_sponsorActive.Count == 0 || total <= 0) return;

        var (offset, usable) = TrackMetrics();
        if (usable <= 1) return;

        // 色块压在 3px 的白色轨道上, 给 5px 才一眼能看见; 竖直居中(圆角端头, 像一段"贴纸")
        const double markHeight = 5;
        var canvasHeight = SponsorMarks.ActualHeight;
        if (canvasHeight <= 0) canvasHeight = 14;
        var top = (canvasHeight - markHeight) / 2;

        foreach (var seg in _sponsorActive)
        {
            var ratio1 = Math.Clamp(seg.StartMs / (double)total, 0, 1);
            var ratio2 = Math.Clamp(seg.EndMs / (double)total, 0, 1);
            var x1 = offset + usable * ratio1;
            var x2 = offset + usable * ratio2;
            if (x1 >= usable + offset) continue;      // 整段都在轨道外(脏数据) -> 不画

            var rect = new Rectangle
            {
                // 最短给 2px: 极短的片段(比如 1 秒的一闪而过)按比例算出来不到 1px, 会整个消失
                Width = Math.Max(2, x2 - x1),
                Height = markHeight,
                RadiusX = markHeight / 2,
                RadiusY = markHeight / 2,
                Fill = SponsorMarkBrush(seg.Category)
            };
            Canvas.SetLeft(rect, x1);
            Canvas.SetTop(rect, top);
            SponsorMarks.Children.Add(rect);
        }
    }
}

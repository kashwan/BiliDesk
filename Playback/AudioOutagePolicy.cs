using System;

namespace BiliDesk.Playback;

/// <summary>音频掉线看门狗此刻该做什么(见 <see cref="AudioOutagePolicy"/>)</summary>
public enum AudioOutageAction
{
    /// <summary>什么都不用做(还没确认过音频链 / 还没到阈值 / 正在沉降 / 过渡期)</summary>
    None,

    /// <summary>先做一次廉价重建(重选音轨), 不动 input、不动位置</summary>
    SoftReset,

    /// <summary>廉价手段没救回来: 重建一条全新 input</summary>
    Rebuild,

    /// <summary>自动恢复预算用完仍然掉线: 收手, 交给用户</summary>
    GiveUp,
}

/// <summary>
/// 「本片确实有过音频, 之后音频链突然消失」的兜底判定。
///
/// ★ 判据全部来自 mpv 的观察属性(纯快照, 不碰原生接口):
///   · <c>track-list/count</c> —— 轨道总数; 音频轨消失时会变小;
///   · <c>aid</c> —— 当前选中音轨; 读回 <c>no</c>/空 = 音轨被丢回"未选中"
///     (画面/时间/音量都正常, 就是没声音; 拖一下进度条才恢复);
///   · <c>current-ao</c> —— 音频输出模块名; 掉线后变空。
///
/// ★ 与 LibVLC 版本的关键差异(不要照搬 VLC 的判据):
///   · VLC 用 <c>Volume &lt; 0</c> 当"aout 没了"的指纹 —— mpv 的 volume 属性**永远可读**,
///     那条判据在 mpv 上恒不成立, 是死代码;
///   · VLC 用 AudioTrackCount &gt; 1 且未选中 —— mpv 的 <c>track-list/count</c> 是**全部轨道数**
///     (含视频/字幕), 不能当"音频轨数"用; 真正可用的音频轨 id 列表由引擎从 track-list 里筛出
///     (见 <see cref="AudioTrackSelection"/> 与 <c>MpvPlayer</c> 的 AudioTrackIds)。
///
/// 误伤防护(宁可漏救, 也不要在正常播放里反复打断画面):
///   · 先要求本片"确实出现过音频链"(有过可用音轨 id 或有过 current-ao) —— 纯视频天然免疫;
///   · 掉线要持续 <see cref="OutageAfterMs"/> 才动作(起播瞬间属性未就绪是正常的);
///   · 每次动作后进入 <see cref="SettleAfterActionMs"/> 沉降期;
///   · 连续健康 <see cref="HealthyResetMs"/> 后复位预算, 让后续新的独立故障还能再救。
///
/// 纯逻辑: 不碰 WPF / 不碰 mpv, 单测直接喂 (nowMs, eligible, audioTrackIds, aid, currentAo) 断言。
/// </summary>
public sealed class AudioOutagePolicy
{
    /// <summary>"曾有过音频、之后掉线"要持续这么久(毫秒)才算数, 过滤起播/seek 的抖动。</summary>
    public const long OutageAfterMs = 3_000;

    /// <summary>一次自动恢复后的沉降期(毫秒): 新 aout 建立期间属性本来就不稳, 不能算掉线。</summary>
    public const long SettleAfterActionMs = 4_000;

    /// <summary>连续健康这么久(毫秒)后复位软重试/重建预算, 让后续新的独立故障还能再救。</summary>
    public const long HealthyResetMs = 20_000;

    /// <summary>同片最多做几次廉价重建(重选音轨)。</summary>
    public const int MaxSoftResets = 3;

    /// <summary>同片最多做几次完整重建(input)。</summary>
    public const int MaxRebuilds = 2;

    private bool _sawAudio;      // 本片是否确认出现过音频链(可用音轨或 aout)
    private bool _sawAo;         // 本片是否确认出现过音频输出(current-ao 非空)
    private long _outageSince = -1;
    private long _settleUntil = -1;
    private long _healthySince = -1;
    private bool _softResetThisEpisode;
    private int _softResets;
    private int _rebuilds;
    private bool _gaveUp;

    /// <summary>本片已经做过几次廉价重建(诊断用)</summary>
    public int SoftResets => _softResets;

    /// <summary>本片已经做过几次完整重建(诊断用)</summary>
    public int Rebuilds => _rebuilds;

    /// <summary>本片是否确认出现过音频链(诊断用)</summary>
    public bool SawAudio => _sawAudio;

    /// <summary>本片是否已经放弃自动恢复(预算用完)。放弃后心跳不再重选音轨/刷日志。</summary>
    public bool GaveUp => _gaveUp;

    /// <summary>彻底归零(换片 / 重新打开视频)。</summary>
    public void Reset()
    {
        _sawAudio = false;
        _sawAo = false;
        _outageSince = -1;
        _settleUntil = -1;
        _healthySince = -1;
        _softResetThisEpisode = false;
        _softResets = 0;
        _rebuilds = 0;
        _gaveUp = false;
    }

    /// <summary>明确告知"此刻音频链已就绪"(起播/重建时)。</summary>
    public void NoteAudioReady() => _sawAudio = true;

    /// <summary>
    /// 过渡期(直播 / 换片 / 暂停 / 拖动 / 其它自愈在重建)调用: 只作废判定窗口, **不动预算**。
    /// </summary>
    public void Suspend()
    {
        _outageSince = -1;
    }

    /// <summary>心跳调用一次(约每秒一次)。</summary>
    /// <param name="nowMs">当前时刻(Environment.TickCount64)</param>
    /// <param name="eligible">
    /// 此刻是否允许判定: 正在播放且非直播、不在拖动/等待 seek/换清晰度/长按倍速/别的自愈里。
    /// false 时此拍不计时, 但"是否出现过音频链"依然照记。
    /// </param>
    /// <param name="audioTrackIds">可用的真实音轨 id 列表(不含禁用哨兵)</param>
    /// <param name="aid">当前选中的音轨 id(-1 = 未选中/被丢回 no)</param>
    /// <param name="currentAo">当前音频输出模块名(空 = 还没起来/已掉线)</param>
    public AudioOutageAction Tick(long nowMs, bool eligible, int audioTrackIds, int aid, string? currentAo)
    {
        // 采样到可用音轨或 aout 都说明本片确实有音频链(与是否为合格拍无关)。
        if (audioTrackIds > 0) _sawAudio = true;
        if (!string.IsNullOrWhiteSpace(currentAo))
        {
            _sawAudio = true;
            _sawAo = true;
        }

        if (_gaveUp) return AudioOutageAction.None;

        // 过渡期: 清判定窗口, 保留预算与"曾有过音频"。
        if (!eligible)
        {
            _outageSince = -1;
            return AudioOutageAction.None;
        }

        // 沉降期: 动作后新 aout 建立需要时间, 期间不判。
        if (_settleUntil > 0)
        {
            if (nowMs < _settleUntil)
            {
                _outageSince = -1;
                return AudioOutageAction.None;
            }
            _settleUntil = -1;
        }

        // 从未见过任何音频链证据: 纯视频 / 还没起播 —— 不判。
        if (!_sawAudio)
        {
            _outageSince = -1;
            return AudioOutageAction.None;
        }

        // 掉线判据(都用"曾出现过"做闸, 避免起播阶段属性未就绪被误判):
        //   · 有过音频链, 现在一条真实音轨都不剩           → 音频 ES 没了;
        //   · 有音轨但 aid 被丢回未选中                     → 音轨被丢回 no(issue #150 现场);
        //   · 见过 aout, 现在 current-ao 空且音轨还选着     → 音频输出掉了(重新协商能救)。
        var tracksLost = audioTrackIds <= 0;
        var trackDeselected = audioTrackIds > 0 && aid < 0;
        var aoutLost = _sawAo && audioTrackIds > 0 && aid >= 0
                       && string.IsNullOrWhiteSpace(currentAo);
        var outage = tracksLost || trackDeselected || aoutLost;
        if (!outage)
        {
            // 健康: 连续够久就复位预算(允许后续新故障再救)。
            _outageSince = -1;
            if (_healthySince < 0) _healthySince = nowMs;
            else if (nowMs - _healthySince >= HealthyResetMs)
            {
                _softResetThisEpisode = false;
                _softResets = 0;
                _rebuilds = 0;
            }
            return AudioOutageAction.None;
        }

        // 掉线中: 计时, 不足阈值先不动。
        _healthySince = -1;
        if (_outageSince < 0)
        {
            _outageSince = nowMs;
            return AudioOutageAction.None;
        }
        if (nowMs - _outageSince < OutageAfterMs) return AudioOutageAction.None;

        // 到阈值: 按预算决定动作。
        //   · aoutLost(音轨还选着、只是音频输出没了): 先做廉价重建(重选音轨触发重新协商),
        //     不动 input、不动位置;
        //   · trackDeselected: 心跳里的廉价重选已用真实 id 试过仍没回来, 再试无意义 → 重建;
        //   · tracksLost: 一条音轨都不剩, 没有可选的东西 → 重建。
        if (aoutLost && !_softResetThisEpisode && _softResets < MaxSoftResets)
        {
            _softResetThisEpisode = true;
            _softResets++;
            ArmSettle(nowMs);
            return AudioOutageAction.SoftReset;
        }

        if (_rebuilds < MaxRebuilds)
        {
            _rebuilds++;
            ArmSettle(nowMs);
            return AudioOutageAction.Rebuild;
        }

        _gaveUp = true;
        return AudioOutageAction.GiveUp;
    }

    private void ArmSettle(long nowMs)
    {
        _settleUntil = nowMs + SettleAfterActionMs;
        _outageSince = -1;
    }
}

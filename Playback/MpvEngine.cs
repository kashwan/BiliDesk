using System;
using System.Globalization;
using System.Text;
using System.Threading;
using BiliDesk.Mpv;

namespace BiliDesk.Playback;

/// <summary>
/// libmpv 实现(2026-11-22, feat/mpv-core)。
///
/// 这一层的唯一职责: 把播放器的语义翻译到 libmpv,
/// 以及把 mpv 的事件/属性翻译回上层熟悉的事件(TimeChanged / LengthChanged / Playing /
/// Paused / EndReached / EncounteredError)。
///
/// ★ 状态真源是 <see cref="MpvPlayer.Snapshot"/>(观察属性缓存), 本类**不维护**第二份
///   状态机: State/IsPlaying/TimeMs/LengthMs 全部从快照派生。这样只有一处可能与 mpv
///   失同步, 而不是散落在若干 bool 字段里。
///   读快照是纯内存操作 —— UI 线程的心跳/进度条不会再碰到 mpv 核心锁。
///
/// 与 VLC 实现的行为差异(有意为之, 也是迁移收益):
///   · 没有 input-slave / start-time / demuxer 选项 —— 双流靠 FILE_LOADED 后的 audio-add,
///     起播定位靠起播后的精确 seek;
///   · 没有 seek 看门狗重建补偿 —— mpv 的 exact seek 直接落在目标上;
///   · 没有「seek 后音轨掉线」那个竞态, 但仍保留音频链掉线兜底(判据不同, 见
///     <see cref="AudioOutagePolicy"/> 与 PlayerWindow.AudioRecovery)。
/// </summary>
public sealed class MpvEngine : IDisposable
{
    private readonly MpvPlayer _player;
    private readonly TimeChangeThrottle _timeThrottle = new();
    private readonly Action<string>? _log;
    private readonly DecodeErrorPolicy _decodeStall = new();
    private readonly string _hwdecOption;

    private bool _isLive;
    private readonly bool _smoothMotion;
    private bool _endRaised;
    private bool _hwdecLoggedForCurrent;
    /// <summary>暂停发生在缓冲期间(被抑制): 缓冲结束后补发一条 Paused, 否则 UI 一直显示播放中。</summary>
    private bool _pauseSuppressedDuringBuffer;
    /// <summary>是否已经起播过至少一次(用于把"还没 Play"与 Opening 区分开)。</summary>
    private bool _hasPlayed;
    private bool _disposed;
    private int _disposeStarted;

    public MpvEngine(PlayerEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _log = options.Log;
        _hwdecOption = options.Hwdec;
        _smoothMotion = options.SmoothMotion && !options.Headless;
        _player = new MpvPlayer(
            new MpvGlobalOptions
            {
                WindowId = options.WindowHandle,
                Headless = options.Headless,
                Hwdec = options.Hwdec,
                VerboseLog = options.VerboseLog,
                AudioStreamSilence = options.AudioStreamSilence,
                SmoothMotion = options.SmoothMotion,
            },
            options.Log);

        _player.FileLoaded += OnFileLoaded;
        _player.EndFile += OnEndFile;
        _player.PropertyChanged += OnPropertyChanged;
        _player.LogMessage += OnLogMessage;
        _player.PlaybackRestarted += OnPlaybackRestarted;
        _player.Seeked += (_, _) => Seeked?.Invoke(this, EventArgs.Empty);
    }

    public static bool IsAvailable => MpvPlayer.IsAvailable;

    /// <summary>当前播放状态快照(纯内存, 可在任意线程读)。</summary>
    public MpvPlaybackSnapshot Snapshot => _player.Snapshot;

    /// <summary>
    /// 播放状态(由快照派生, 不自己维护状态机)。
    /// 与 mpv 内部的判定同源: 结束态看 END_FILE 的 reason, 其余看 pause/core-idle/eof。
    /// </summary>
    public PlayerState State
    {
        get
        {
            if (_disposed) return PlayerState.Idle;
            var s = _player.Snapshot;
            if (s.FileEnded)
            {
                // stop/quit 是"用户停了"而不是"播完了": 旧状态机在这里返回 Idle,
                // 上层(卡顿判定/日志)靠这个区分"自然播完"与"主动停流"。
                // redirect 也不是"播完"(mpv 自己跳到了另一个文件) —— 归到 Idle,
                // 否则 PlaybackEndPolicy / 自动连播会把它当播完处理。
                return s.EndReason switch
                {
                    MpvNative.EndFileError => PlayerState.Error,
                    MpvNative.EndFileStop or MpvNative.EndFileQuit => PlayerState.Idle,
                    MpvNative.EndFileRedirect => PlayerState.Idle,
                    _ => PlayerState.Ended,
                };
            }
            if (!_hasPlayed) return PlayerState.Idle;
            if (!s.FileLoaded) return PlayerState.Opening;
            if (s.Paused) return PlayerState.Paused;
            if (s.EofReached) return PlayerState.Ended;
            if (s.PausedForCache || s.CoreIdle) return PlayerState.Buffering;
            return PlayerState.Playing;
        }
    }

    /// <summary>是否真的在出帧/出声(与 mpv 的 playback_active 同源)。</summary>
    public bool IsPlaying => !_disposed && _player.Snapshot.IsPlaying;

    /// <summary>当前播放位置(毫秒)。纯快照读, 不碰原生接口。</summary>
    public long TimeMs
    {
        get
        {
            var pos = _player.Snapshot.TimePos;
            return double.IsNaN(pos) || pos <= 0 ? 0 : (long)Math.Round(pos * 1000.0);
        }
    }

    /// <summary>总时长(毫秒)。直播没有总时长语义, 恒为 0。</summary>
    public long LengthMs
    {
        get
        {
            // ★ 直播没有"总时长"语义。mpv 对 HLS/FLV 直播会给出一个滚动窗口的
            //   duration(实测 17s), 会被当成点播时长显示 "00:00 / 00:17" 且进度条可拖。
            if (_isLive) return 0;
            var duration = _player.Snapshot.Duration;
            return double.IsNaN(duration) || duration <= 0 ? 0 : (long)Math.Round(duration * 1000.0);
        }
    }

    public float Rate
    {
        get
        {
            var r = _player.Snapshot.Speed;
            return double.IsFinite(r) && r > 0 ? (float)r : 1.0f;
        }
    }

    public int Volume => (int)Math.Round(_player.Snapshot.Volume);

    public bool Mute => _player.Snapshot.Mute;

    public event EventHandler<PlayerTimeChangedEventArgs>? TimeChanged;
    public event EventHandler<PlayerLengthChangedEventArgs>? LengthChanged;
    public event EventHandler? Playing;
    public event EventHandler? Paused;
    public event EventHandler? EndReached;
    public event EventHandler<PlayerErrorEventArgs>? EncounteredError;

    /// <summary>文件加载/seek 后真正开始播放(首帧就绪/播放恢复)。</summary>
    public event EventHandler? PlaybackRestarted;

    /// <summary>mpv 收到 seek 命令(已受理, 不代表画面已到位)。</summary>
    public event EventHandler? Seeked;

    /// <summary>缓存缓冲状态变化(来自 mpv paused-for-cache, 不是我们自己推断的)。</summary>
    public event EventHandler<PlayerBufferingEventArgs>? BufferingChanged;

    /// <summary>
    /// 视频流已损坏、该重建 input(2026-12: 信号来自 mpv/ffmpeg 的 warn 日志,
    /// 判定规则见 <see cref="DecodeErrorPolicy"/>)。
    /// </summary>
    public event EventHandler? VideoStalled;

    /// <summary>
    /// mpv 判定外挂音轨时间戳错乱并重置了播放状态, 且已经连累到视频解码
    /// (<c>Reset playback due to audio timestamp reset</c> 之后紧跟解码报错)。
    /// 上层应先原地重 seek 冲掉陈旧音轨包, 压不住再升级成 <see cref="VideoStalled"/>。
    /// </summary>
    public event EventHandler? AudioPtsResetDamaged;

    /// <summary>
    /// 诊断快照(写日志/用户反馈用): 一次给出引擎侧关键状态。
    /// ★ 这里允许现读原生属性 —— 它是低频诊断路径, 不在心跳里。
    /// </summary>
    public string GetDiagnostics()
    {
        var s = Snapshot;
        var sb = new StringBuilder();
        sb.Append("state=").Append(State)
          .Append(" pos=").Append(TimeMs)
          .Append(" len=").Append(LengthMs)
          .Append(" rate=").Append(Rate.ToString("0.##", CultureInfo.InvariantCulture))
          .Append(" volume=").Append(Volume)
          .Append(" mute=").Append(Mute)
          .Append(" avsync=").Append(_player.GetString("avsync"))
          .Append('\n');
        sb.Append("video=").Append(s.VideoCodec)
          .Append(" audio=").Append(s.AudioCodec)
          .Append(" tracks=").Append(s.TrackCount)
          .Append(" cache=").Append(_player.GetString("demuxer-cache-duration"))
          .Append(" buffering=").Append(s.CacheBufferingState)
          .Append(" pausedForCache=").Append(s.PausedForCache)
          .Append(" hwdec=").Append(s.HwdecCurrent)
          .Append('\n');
        sb.Append("drop=").Append(_player.GetString("frame-drop-count"))
          .Append(" decDrop=").Append(_player.GetString("decoder-frame-drop-count"))
          .Append(" mpv=").Append(_player.GetString("mpv-version"))
          .Append(" ffmpeg=").Append(_player.GetString("ffmpeg-version"))
          .Append('\n');
        return sb.ToString();
    }

    public bool Play(PlayerMedia media)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(media);
        media.Validate();

        var software = _hwdecOption == "no";
        var request = new MpvMediaRequest
        {
            Url = media.Url,
            AudioUrl = media.AudioUrl,
            IsLive = media.IsLive,
            Referer = media.Referer,
            UserAgent = media.UserAgent,
            SmoothMotion = _smoothMotion,
            CacheSecs = media.Buffer.ForwardCacheSeconds,
            DemuxerMaxBytesMb = media.Buffer.DemuxerMaxBytesMb,
            DemuxerMaxBackBytesMb = media.Buffer.DemuxerMaxBackBytesMb,
            Hwdec = _hwdecOption,
            VdLavcThreads = software
                ? SoftwareDecodePolicy.ThreadCount(Environment.ProcessorCount)
                : 0,
        };

        _isLive = media.IsLive;
        _decodeStall.Reset();
        _endRaised = false;
        _hwdecLoggedForCurrent = false;
        _pauseSuppressedDuringBuffer = false;
        _timeThrottle.Reset();
        // ★ 只有 load 真的被受理才算“已经起播过”: 被拒时保持 Idle,
        //   否则 State 会一直停在 Opening(上层会以为还在加载)。
        if (_player.Load(request) < 0) return false;
        _hasPlayed = true;
        return true;
    }

    public void Pause()
    {
        if (_disposed) return;
        _player.SetPause(true);
    }

    public void Resume()
    {
        if (_disposed) return;
        _player.SetPause(false);
    }

    public void Stop()
    {
        if (_disposed) return;
        _player.CommandAsync("stop");
    }

    public void SeekTo(long ms)
    {
        if (_disposed) return;
        var length = LengthMs;
        // ★ 上界必须再夹一次 0: 时长不足 500ms 的片源(本地短片/接口给了异常短的 duration)
        //   会让 `length - 500` 变成负数, 而 Math.Clamp 在 min > max 时**抛 ArgumentException**
        //   (不是夹到边界)。与 PlayerWindow.Playback.cs 的进度条夹取保持一致。
        if (length > 0) ms = Math.Clamp(ms, 0, Math.Max(0, length - 500));
        if (ms < 0) ms = 0;
        _player.SeekAbsolute(ms / 1000.0);
    }

    public void SetRate(float rate)
    {
        if (_disposed || float.IsNaN(rate) || rate <= 0) return;
        _player.Speed = rate;
    }

    public void SetVolume(int volume)
    {
        if (_disposed) return;
        _player.Volume = Math.Clamp(volume, 0, 100);
    }

    public void SetMute(bool mute)
    {
        if (_disposed) return;
        _player.Mute = mute;
    }

    /// <summary>选音轨: <paramref name="id"/> &lt; 0 表示禁用(<c>aid=no</c>), 否则写轨道 id。</summary>
    public void SetAudioTrack(int id)
    {
        if (_disposed) return;
        _player.SetAudioTrack(id < 0 ? "no" : id.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// 用 mpv 自己的 warn 兜底: 解码器连续报错 / mpv 自己报音画失步
    /// 都说明视频流已经被 CDN 的断流/重连弄坏了
    /// (实机: 音频继续、画面冻住, 但 time-pos 跟着音频走, 位置冻结检测看不到)。
    ///
    /// ★ 外挂音轨的时间戳重置单独一路: 它是**病因**, 后面刷出来的解码报错是**后果**。
    ///   那种情况重建 input 代价大且治不了本(下次大跨度 seek 还会再来),
    ///   先让上层原地重 seek 把陈旧音轨包冲掉(见 <see cref="AudioPtsResetDamaged"/>)。
    ///   判定规则与预算在 <see cref="DecodeErrorPolicy"/>。
    /// </summary>
    private void OnLogMessage(object? sender, MpvLogEventArgs e)
    {
        if (_disposed) return;
        switch (_decodeStall.Tick(e.Text, Environment.TickCount64))
        {
            case StallVerdict.AudioPtsResetDamaged:
                _log?.Invoke("[mpv] 外挂音轨时间戳错乱已伤到视频 → 原地重 seek\n");
                AudioPtsResetDamaged?.Invoke(this, EventArgs.Empty);
                break;
            case StallVerdict.StreamBroken:
                _log?.Invoke("[mpv] 解码错误/音画失步 → 判定视频流损坏, 触发自愈\n");
                VideoStalled?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    /// <summary>
    /// 首帧/seek 后播放恢复。
    ///
    /// ★ 2026-12: 硬解实际生效情况只能在这里读 —— FILE_LOADED 时解码器尚未初始化,
    ///   hwdec-current 是空串。这里只在每条 input 上报一次, 避免 seek 时刷屏。
    /// </summary>
    private void OnPlaybackRestarted(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (!_hwdecLoggedForCurrent)
        {
            _hwdecLoggedForCurrent = true;
            // 事件线程上现读, 不依赖快照里的旧值(换片/换清晰度时属性事件可能晚一拍)。
            var requested = _player.GetString("hwdec");
            var current = _player.GetString("hwdec-current");
            var interop = _player.GetString("hwdec-interop");
            _log?.Invoke($"[mpv] hwdec 实际生效: {current}" +
                         (string.IsNullOrEmpty(interop) ? "" : $" interop={interop}") +
                         $" (请求 {requested})\n");
            // 显式选了某个后端但实际没用上(显卡/驱动不支持): 明确记一条, 不静默
            if (!string.IsNullOrEmpty(requested) && requested is not ("auto-safe" or "auto" or "auto-copy") &&
                !string.Equals(current, requested, StringComparison.Ordinal))
            {
                _log?.Invoke($"[mpv] 硬解回退: 请求 {requested}, 实际 {current}(显卡/驱动不支持或后端初始化失败)\n");
            }
        }
        PlaybackRestarted?.Invoke(this, EventArgs.Empty);
    }

    private void OnFileLoaded(object? sender, EventArgs e)
    {
        if (_disposed) return;
        // ★ mpv 的 pause 是**全局属性**, loadfile 不会复位它: 暂停中重建 input
        //   (切清晰度 / 自愈 / 重播)会让新文件停在暂停态, 而 UI 按 Playing 收遮罩、
        //   把按钮切成"播放中" —— 用户点播放键也没反应(pause 本来就是 true,
        //   不会发变更事件)。新 input 一律以播放态起, 与上层"起播即播放"的模型一致。
        if (Snapshot.Paused) _player.SetPause(false);
        // ★ 旧 input 的日志可能在换片瞬间还在事件队列里; 它们不能算到新片的判定窗口上
        //   (否则一次旧日志爆发就会让新片立刻触发自愈)。真正开始解码从这里起算。
        _decodeStall.Reset();
        _log?.Invoke($"[mpv] file-loaded codec={_player.GetString("video-codec")} " +
                     $"audio-stream-silence={_player.GetString("audio-stream-silence")}\n");
        Playing?.Invoke(this, EventArgs.Empty);
    }

    private void OnEndFile(object? sender, MpvEndFileEventArgs e)
    {
        if (_disposed) return;
        // 结束前若在缓冲态, 补一条“缓冲结束”: 否则上层的缓冲遮罩会一直盖着
        // (新 input 不会有 paused-for-cache=false 的变更事件来收它)。
        // ★ 用事件携带的 WasBuffering, 不用快照 —— 快照在发事件前已被清空。
        if (e.WasBuffering)
            BufferingChanged?.Invoke(this, new PlayerBufferingEventArgs(false, 0));
        _pauseSuppressedDuringBuffer = false;
        if (e.IsEof)
        {
            if (!_endRaised)
            {
                _endRaised = true;
                EndReached?.Invoke(this, EventArgs.Empty);
            }
        }
        else if (e.Reason == MpvNative.EndFileError)
        {
            EncounteredError?.Invoke(this, new PlayerErrorEventArgs(MpvPlayer.ErrorText(e.Error)));
        }
        // 用户 stop / 换片: 不触发 EndReached(与 VLC 语义一致)
    }

    private void OnPropertyChanged(object? sender, MpvPropertyEventArgs e)
    {
        if (_disposed) return;
        var s = Snapshot;
        switch (e.Name)
        {
            case "time-pos":
            {
                var ms = (long)Math.Round(e.AsDouble() * 1000.0);
                if (ms < 0) return;
                if (_timeThrottle.ShouldRaise(Environment.TickCount64))
                    TimeChanged?.Invoke(this, new PlayerTimeChangedEventArgs(ms));
                break;
            }
            case "duration":
            {
                // 直播的 duration 是滚动窗口, 不能传给上层(否则 "00:00 / 00:17")
                if (_isLive) break;
                var ms = (long)Math.Round(e.AsDouble() * 1000.0);
                if (ms > 0) LengthChanged?.Invoke(this, new PlayerLengthChangedEventArgs(ms));
                break;
            }
            case "pause":
            {
                var paused = e.Value is true;
                if (paused)
                {
                    // ★ 缓存不足带来的暂停不是用户暂停。mpv 内部把 paused_for_cache 也计入
                    //   “内部暂停”(get_internal_paused = opts->pause || paused_for_cache),
                    //   所以缓冲时 pause 属性也可能被翻成 true。
                    //   ★ 两个属性的变更事件到达顺序不可靠(谁先谁后都实测出现过), 所以
                    //   这里**不现读原生属性**(那要拿核心锁, 而本方法在事件线程上跑) ——
                    //   只在快照已经看到 paused-for-cache 时不弹; 若它晚到一步,
                    //   下面的 paused-for-cache 分支会补发一条 Paused。
                    if (s.PausedForCache)
                    {
                        // 缓冲中: 不发 Paused 事件(上层按 Buffering 处理);
                        // 记一笔, 缓冲结束后若仍是暂停态再补发。
                        _pauseSuppressedDuringBuffer = true;
                    }
                    else if (!s.FileEnded && !s.EofReached)
                    {
                        Paused?.Invoke(this, EventArgs.Empty);
                    }
                    // keep-open-pause 的 EOF 暂停不当作“用户暂停”: 不弹 Paused 事件。
                }
                else if (!s.FileEnded && !s.EofReached)
                {
                    // 旧实现的条件是 `_state is Paused or Opening or Buffering` ——
                    // 不要求 FileLoaded: 解暂停可能发生在 Opening 阶段(文件刚读完)。
                    _pauseSuppressedDuringBuffer = false;
                    Playing?.Invoke(this, EventArgs.Empty);
                }
                break;
            }
            case "paused-for-cache":
            {
                var active = e.Value is true;
                BufferingChanged?.Invoke(this,
                    new PlayerBufferingEventArgs(active,
                        s.CacheBufferingState < 0 ? 0 : Math.Clamp(s.CacheBufferingState, 0, 100)));
                // 缓冲开始时被抑制的 Paused: 缓冲结束后补发(用户确实处于暂停态)。
                if (!active && _pauseSuppressedDuringBuffer)
                {
                    _pauseSuppressedDuringBuffer = false;
                    if (s.Paused && !s.FileEnded && !s.EofReached)
                        Paused?.Invoke(this, EventArgs.Empty);
                }
                break;
            }
            case "cache-buffering-state":
            {
                // 缓存还在涨是“正常缓冲”的证据; 把百分比变化推给上层用于判断
                // “位置冻住但缓存在涨”不应触发重建。
                if (s.PausedForCache && s.CacheBufferingState >= 0)
                    BufferingChanged?.Invoke(this,
                        new PlayerBufferingEventArgs(true, Math.Clamp(s.CacheBufferingState, 0, 100)));
                break;
            }
            case "eof-reached" when e.Value is true:
                // keep-open 的 eof-reached 会持续为 true; 新 Play 之后在 FILE_LOADED 前
                // 的旧事件不能把新 input 提前标成已播完。
                if (!s.FileLoaded) break;
                if (!_endRaised)
                {
                    _endRaised = true;
                    EndReached?.Invoke(this, EventArgs.Empty);
                }
                break;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        if (_disposed) return;
        _disposed = true;
        _player.Dispose();
    }
}

/// <summary>
/// 事件节流: mpv 的 time-pos 回调可能比 4Hz 密, 上层(进度条/弹幕时钟)按 VLC 的节奏走即可。
/// 纯逻辑, 单测直接断言。
/// </summary>
public sealed class TimeChangeThrottle
{
    private readonly int _intervalMs;
    private long _lastAt = long.MinValue / 2;

    public TimeChangeThrottle(int intervalMs = 250)
    {
        if (intervalMs < 0) throw new ArgumentOutOfRangeException(nameof(intervalMs));
        _intervalMs = intervalMs;
    }

    public bool ShouldRaise(long nowMs)
    {
        if (nowMs - _lastAt < _intervalMs) return false;
        _lastAt = nowMs;
        return true;
    }

    public void Reset() => _lastAt = long.MinValue / 2;
}

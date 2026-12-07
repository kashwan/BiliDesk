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
/// 与 VLC 实现的行为差异(有意为之, 也是迁移收益):
///   · 没有 input-slave / start-time / demuxer 选项 —— 双流靠 FILE_LOADED 后的 audio-add,
///     起播定位靠起播后的精确 seek;
///   · 没有 seek 看门狗重建补偿 —— mpv 的 exact seek 直接落在目标上;
///   · 没有音轨自愈 —— mpv 没有 VLC 那个"seek 后音轨掉线"的竞态。
/// </summary>
public sealed class MpvEngine : IDisposable
{
    private readonly MpvPlayer _player;
    private readonly TimeChangeThrottle _timeThrottle = new();
    private readonly Action<string>? _log;
    private readonly DecodeErrorPolicy _decodeStall = new();
    private long _startMs;
    private bool _isLive;
    private readonly bool _smoothMotion;
    private int _loadGeneration;
    private bool _pausedForCache;
    private int _cachePercent;
    private bool _endRaised;
    private bool _fileLoadedForCurrent;
    private bool _hwdecLoggedForCurrent;
    private PlayerState _state = PlayerState.Idle;
    private bool _disposed;
    private int _disposeStarted;

    public MpvEngine(PlayerEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _log = options.Log;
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

    public PlayerState State => _state;

    public bool IsPlaying => _state == PlayerState.Playing;

    public long TimeMs
    {
        get
        {
            var pos = _player.TimePos;
            return double.IsNaN(pos) || pos <= 0 ? 0 : (long)Math.Round(pos * 1000.0);
        }
    }

    public long LengthMs
    {
        get
        {
            // ★ 2026-11-22: 直播没有"总时长"语义。mpv 对 HLS/FLV 直播会给出一个
            //   滚动窗口的 duration(实测 17s), App 会把它当成点播时长显示
            //   "00:00 / 00:17" 且进度条可拖 —— 与 main 分支的直播行为不一致。
            if (_isLive) return 0;
            var duration = _player.Duration;
            return double.IsNaN(duration) || duration <= 0 ? 0 : (long)Math.Round(duration * 1000.0);
        }
    }

    public float Rate => (float)_player.Speed;

    public int Volume => (int)Math.Round(_player.Volume);

    public bool Mute => _player.Mute;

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

    /// <summary>诊断快照(写日志/用户反馈用): 一次给出引擎侧关键状态。</summary>
    public string GetDiagnostics()
    {
        var sb = new StringBuilder();
        sb.Append("state=").Append(State)
          .Append(" pos=").Append(TimeMs)
          .Append(" len=").Append(LengthMs)
          .Append(" rate=").Append(Rate.ToString("0.##", CultureInfo.InvariantCulture))
          .Append(" volume=").Append(Volume)
          .Append(" mute=").Append(Mute)
          .Append(" avsync=").Append(_player.GetString("avsync"))
          .Append(" frames=").Append(ReadFrameNumber())
          .Append('\n');
        sb.Append("video=").Append(_player.GetString("video-codec"))
          .Append(" audio=").Append(_player.GetString("audio-codec-name"))
          .Append(" tracks=").Append(_player.GetString("track-list/count"))
          .Append(" cache=").Append(_player.GetString("demuxer-cache-duration"))
          .Append(" buffering=").Append(_player.GetString("cache-buffering-state"))
          .Append(" pausedForCache=").Append(_player.GetString("paused-for-cache"))
          .Append(" hwdec=").Append(_player.GetString("hwdec-current"))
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

        var request = new MpvMediaRequest
        {
            Url = media.Url,
            AudioUrl = media.AudioUrl,
            StartMs = media.StartMs,
            IsLive = media.IsLive,
            Referer = media.Referer,
            UserAgent = media.UserAgent,
            SmoothMotion = _smoothMotion,
            CacheSecs = media.Buffer.ForwardCacheSeconds,
            DemuxerMaxBytesMb = media.Buffer.DemuxerMaxBytesMb,
            DemuxerMaxBackBytesMb = media.Buffer.DemuxerMaxBackBytesMb,
        };

        _state = PlayerState.Opening;
        _startMs = media.StartMs;
        _isLive = media.IsLive;
        _loadGeneration++;
        _decodeStall.Reset();
        _pausedForCache = false;
        _cachePercent = 0;
        _endRaised = false;
        _fileLoadedForCurrent = false;
        _hwdecLoggedForCurrent = false;
        _timeThrottle.Reset();
        return _player.Load(request) >= 0;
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
        _player.Command("stop");
        _state = PlayerState.Idle;
    }

    public void SeekTo(long ms)
    {
        if (_disposed) return;
        var length = LengthMs;
        if (length > 0) ms = Math.Clamp(ms, 0, length - 500);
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

    /// <summary>当前已渲染的帧序号(现读属性, 仅用于诊断快照)。</summary>
    private long ReadFrameNumber() => _player.GetLong("estimated-frame-number");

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
        if (_player.IsPaused) _player.SetPause(false);
        // ★ 旧 input 的日志可能在换片瞬间还在事件队列里; 它们不能算到新片的判定窗口上
        //   (否则一次旧日志爆发就会让新片立刻触发自愈)。真正开始解码从这里起算。
        _decodeStall.Reset();
        _state = PlayerState.Playing;
        _fileLoadedForCurrent = true;
        _log?.Invoke($"[mpv] file-loaded codec={_player.GetString("video-codec")} " +
                     $"audio-stream-silence={_player.GetString("audio-stream-silence")}\n");
        Playing?.Invoke(this, EventArgs.Empty);

        // ★ 2026-11-22: mpv 的 `start` 选项在个别片源/线路上不生效, 会从 0 起播;
        //   App 侧以为解复用器已定位(不再二次 seek), 表现就是"重建后回到开头"。
        //   这里兜底核对一次, 明显没到目标就补一次精确 seek。
        if (_startMs > 1000) ArmStartFallback(_loadGeneration, _startMs);
    }

    private void ArmStartFallback(int generation, long startMs)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200).ConfigureAwait(false);
                if (_disposed || generation != _loadGeneration) return;
                var now = TimeMs;
                if (now + 2500 >= startMs) return;
                _log?.Invoke($"[mpv] start 未生效(now={now}ms want={startMs}ms) → 补 seek\n");
                _player.SeekAbsolute(startMs / 1000.0);
            }
            catch { }
        });
    }

    private void OnEndFile(object? sender, MpvEndFileEventArgs e)
    {
        if (_disposed) return;
        var wasBuffering = _pausedForCache;
        _pausedForCache = false;
        _cachePercent = 0;
        if (wasBuffering)
            BufferingChanged?.Invoke(this, new PlayerBufferingEventArgs(false, 0));
        if (e.IsEof)
        {
            _state = PlayerState.Ended;
            if (!_endRaised)
            {
                _endRaised = true;
                EndReached?.Invoke(this, EventArgs.Empty);
            }
        }
        else if (e.Reason == MpvNative.EndFileError)
        {
            _state = PlayerState.Error;
            EncounteredError?.Invoke(this, new PlayerErrorEventArgs(MpvPlayer.ErrorText(e.Error)));
        }
        else
        {
            // 用户 stop / 换片: 不触发 EndReached(与 VLC 语义一致)
            _state = PlayerState.Idle;
        }
    }

    private void OnPropertyChanged(object? sender, MpvPropertyEventArgs e)
    {
        if (_disposed) return;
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
                    // ★ 2026-12: 缓存不足带来的暂停不是用户暂停。mpv 会先置 pause,
                    //   随后 paused-for-cache=true; 这里也主动读一次该属性,
                    //   避免那一瞬间把播放器显示成“已暂停”。
                    if (_pausedForCache || _player.GetFlag("paused-for-cache"))
                    {
                        _pausedForCache = true;
                        _state = PlayerState.Buffering;
                    }
                    else if (_state != PlayerState.Ended && !_player.GetFlag("eof-reached"))
                    {
                        _state = PlayerState.Paused;
                        Paused?.Invoke(this, EventArgs.Empty);
                    }
                    // keep-open-pause 的 EOF 暂停不当作“用户暂停”: 不弹 Paused 事件。
                }
                else if (_state is PlayerState.Paused or PlayerState.Opening or PlayerState.Buffering)
                {
                    _state = PlayerState.Playing;
                    _pausedForCache = false;
                    Playing?.Invoke(this, EventArgs.Empty);
                }
                break;
            }
            case "paused-for-cache":
            {
                var active = e.Value is true;
                _pausedForCache = active;
                if (active) _state = PlayerState.Buffering;
                else if (_state == PlayerState.Buffering) _state = PlayerState.Playing;
                BufferingChanged?.Invoke(this, new PlayerBufferingEventArgs(active, _cachePercent));
                break;
            }
            case "cache-buffering-state":
            {
                var percent = (int)Math.Clamp(Math.Round(e.AsDouble()), 0, 100);
                var changed = percent != _cachePercent;
                _cachePercent = percent;
                // 缓存还在涨是“正常缓冲”的证据; 把百分比变化推给上层用于判断
                // “位置冻住但缓存在涨”不应触发重建。
                if (changed && _pausedForCache)
                    BufferingChanged?.Invoke(this, new PlayerBufferingEventArgs(true, percent));
                break;
            }
            case "eof-reached" when e.Value is true:
                // keep-open 的 eof-reached 会持续为 true; 新 Play 之后在 FILE_LOADED 前
                // 的旧事件不能把新 input 提前标成已播完。
                if (!_fileLoadedForCurrent) break;
                _state = PlayerState.Ended;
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

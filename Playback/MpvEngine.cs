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
    private long _frameNumber = -1;
    private string? _videoCodec;
    private long _stallWindowAt = -1;
    private long _stallWindowTimeMs = -1;
    private long _stallWindowFrame = -1;
    private int _stallStreak;
    private long _startMs;
    private bool _isLive;
    private readonly string _requestedHwdec;
    private readonly bool _smoothMotion;
    private int _loadGeneration;
    private int _decodeErrors;
    private long _decodeWindowAt = -1;
    private long _lastDecodeStallAt = -1;
    private bool _pausedForCache;
    private int _cachePercent;
    private bool _endRaised;
    private bool _fileLoadedForCurrent;
    private PlayerState _state = PlayerState.Idle;
    private bool _disposed;
    private int _disposeStarted;

    public MpvEngine(PlayerEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _log = options.Log;
        _requestedHwdec = options.Hwdec;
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
        _player.PlaybackRestarted += (_, _) => PlaybackRestarted?.Invoke(this, EventArgs.Empty);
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

    /// <summary>时间在走、但视频帧号不再前进(2026-11-22: mpv 下拖动后视频流重连、画面冻结的兜底信号)。</summary>
    public event EventHandler? VideoStalled;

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
          .Append(" frames=").Append(_frameNumber)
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
        _frameNumber = -1;
        _stallWindowAt = -1;
        _stallWindowTimeMs = -1;
        _stallWindowFrame = -1;
        _stallStreak = 0;
        _decodeErrors = 0;
        _decodeWindowAt = -1;
        _lastDecodeStallAt = -1;
        _pausedForCache = false;
        _cachePercent = 0;
        _endRaised = false;
        _fileLoadedForCurrent = false;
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
    /// 视频卡死检测: 每 ~2 秒看一次"时间推进了多少 / 帧号动没动"。
    /// ★ 只把"时间在走 + 帧号不动"当卡死 —— 暂停/缓冲时两者都不动, 不能误判。
    /// ★★ 帧号**直接读属性**而不是用观察到的值: 观察事件在部分片源上收不到/恒为 0,
    ///    会把它误判成"画面停住"(实测: 起播 2 秒就触发一次假自愈)。
    /// ★★ 连续两个窗口都不动才判定, 且起播 5 秒内不判 —— 起播缓冲阶段帧号本来就可能滞后。
    /// </summary>
    private void CheckVideoStall(long timeMs)
    {
        // mpv 自己说在等缓存: 这不是“画面冻结”, 不能触发解码/视频流自愈。
        if (_pausedForCache)
        {
            _stallWindowAt = -1;
            _stallStreak = 0;
            return;
        }
        if (string.IsNullOrEmpty(_videoCodec))
        {
            _stallWindowAt = -1;
            _stallStreak = 0;
            return;
        }

        var frames = ReadFrameNumber();
        if (frames <= 0 || timeMs < 5000)
        {
            _stallWindowAt = -1;
            _stallStreak = 0;
            return;
        }

        var now = Environment.TickCount64;
        if (_stallWindowAt < 0)
        {
            _stallWindowAt = now;
            _stallWindowTimeMs = timeMs;
            _stallWindowFrame = frames;
            return;
        }

        if (now - _stallWindowAt < 2000) return;

        var advanced = timeMs - _stallWindowTimeMs;
        var framesMoved = frames != _stallWindowFrame;
        if (advanced > 1500 && !framesMoved)
        {
            _stallStreak++;
            if (_stallStreak >= 2) VideoStalled?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _stallStreak = 0;
        }

        _stallWindowAt = now;
        _stallWindowTimeMs = timeMs;
        _stallWindowFrame = frames;
    }

    /// <summary>
    /// 用 mpv 的 warn 日志兜底: 硬件解码器连续报 "Error while decoding / Invalid NAL"
    /// 说明视频流已经被 CDN 的断流/重连弄坏了(2026-11-22 实测: 音频继续、画面冻住,
    /// 但时间在走, 原来的 Time 卡顿检测完全看不到)。
    /// </summary>
    private void OnLogMessage(object? sender, MpvLogEventArgs e)
    {
        if (_disposed) return;
        var text = e.Text;
        if (!text.Contains("Error while decoding", StringComparison.Ordinal) &&
            !text.Contains("Invalid NAL", StringComparison.Ordinal) &&
            !text.Contains("Error splitting", StringComparison.Ordinal))
            return;

        var now = Environment.TickCount64;
        if (_decodeWindowAt < 0 || now - _decodeWindowAt > 10_000)
        {
            _decodeWindowAt = now;
            _decodeErrors = 0;
        }

        _decodeErrors++;
        if (_decodeErrors < 3) return;
        if (_lastDecodeStallAt >= 0 && now - _lastDecodeStallAt < 30_000) return;

        _lastDecodeStallAt = now;
        _decodeErrors = 0;
        _log?.Invoke("[mpv] 连续解码错误 → 判定视频流损坏, 触发自愈\n");
        VideoStalled?.Invoke(this, EventArgs.Empty);
    }

    private long ReadFrameNumber() => _frameNumber;

    private void OnFileLoaded(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _state = PlayerState.Playing;
        _fileLoadedForCurrent = true;
        _videoCodec = _player.GetString("video-codec");
        var requested = _player.GetString("hwdec");
        var current = _player.GetString("hwdec-current");
        _log?.Invoke($"[mpv] file-loaded hwdec={requested}/{current} " +
                     $"audio-stream-silence={_player.GetString("audio-stream-silence")}\n");
        // 显式选了某个后端但实际没用上(常见于显卡/驱动不支持): 明确记一条, 不静默
        if (!string.IsNullOrEmpty(requested) && requested is not ("auto-safe" or "auto" or "auto-copy") &&
            !string.Equals(current, requested, StringComparison.Ordinal))
        {
            _log?.Invoke($"[mpv] 硬解回退: 请求 {requested}, 实际 {current}(显卡/驱动不支持或后端初始化失败)\n");
        }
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
                CheckVideoStall(ms);
                break;
            }
            case "estimated-frame-number":
                _frameNumber = e.Value is long f ? f : _frameNumber;
                break;
            case "video-codec":
                _videoCodec = e.Value as string;
                break;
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

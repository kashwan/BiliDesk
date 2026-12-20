using System;
using System.Threading;
using BiliDesk.Views.Controls;

namespace BiliDesk.Playback;

/// <summary>
/// mpv 引擎宿主(2026-11-22, feat/mpv-core): 给 PlayerWindow 提供播放器门面,
/// 内部全部转发到 <see cref="MpvEngine"/>。
///
/// ★ 这层不是过渡残留: PlayerWindow 的交互逻辑依赖它的**延迟创建**与事件转发。
///   延迟创建/绑定 HWND/事件转发/首次 Play 前的音量/速率/静音补写都集中在这里;
///   删掉它会把生命周期摊回 PlayerWindow, 风险远大于收益。
///
/// ★ 成员命名遵循"播放器语义", 不再沿用 VLC 的形状:
///   · 读位置是 `TimeMs`(只读), 跳转是显式 `SeekTo(ms)` —— 不再有"写 Time 即 seek"的隐式语义;
///   · 继续播放是 `Resume()`, 起播是 `Play(media)` —— 不再有同名两义的重载。
///
/// 生命周期:
///   · 构造时**不创建引擎**(那时 VideoView 的 HWND 还没建好);
///   · 第一次 Play 时才创建 mpv, 并绑定 <see cref="PlayerVideoView.SurfaceHandle"/>;
///   · 构造到首次 Play 之间设置的音量/速率会被记住并补写。
/// </summary>
public sealed class MpvEngineHost : IDisposable
{
    private readonly PlayerVideoView _view;
    private readonly Action<string>? _log;
    private MpvEngine? _engine;
    private PlayerMedia? _pendingMedia;
    private int _volume = 100;
    private float _rate = 1.0f;
    private bool _mute;
    private bool _disposed;
    private int _disposeStarted;

    /// <summary>硬件解码模式(mpv --hwdec), 由 PlayerWindow 在构造时从设置里取。</summary>
    public string Hwdec { get; init; } = "auto";

    /// <summary>暂停时保持音频流(mpv --audio-stream-silence)。</summary>
    public bool AudioStreamSilence { get; init; }

    /// <summary>平滑播放(mpv video-sync=display-resample + interpolation)。</summary>
    public bool SmoothMotion { get; init; }

    public MpvEngineHost(PlayerVideoView view, Action<string>? log = null)
    {
        _view = view ?? throw new ArgumentNullException(nameof(view));
        _log = log;
        // 本地文件是同步起播路径: PlayerService 刚 Show() 完窗口就调 Play, 此时
        // HwndHost 可能还没 BuildWindowCore。等 SurfaceReady 再真正起播, 否则 mpv
        // 会因为 wid=0 自己开一个独立窗口。
        _view.SurfaceReady += OnSurfaceReady;
    }

    public event EventHandler<PlayerTimeChangedEventArgs>? TimeChanged;
    public event EventHandler<PlayerLengthChangedEventArgs>? LengthChanged;
    public event EventHandler? Playing;
    public event EventHandler? Paused;
    public event EventHandler? EndReached;
    public event EventHandler<PlayerErrorEventArgs>? EncounteredError;

    /// <summary>mpv 文件加载/seek 后真正开始播放(首帧就绪/播放恢复)。</summary>
    public event EventHandler? PlaybackRestarted;

    /// <summary>mpv 收到 seek 命令(已受理, 不代表画面已到位)。</summary>
    public event EventHandler? Seeked;

    /// <summary>mpv 原生缓存缓冲状态。</summary>
    public event EventHandler<PlayerBufferingEventArgs>? BufferingChanged;

    /// <summary>mpv 侧检测到视频流损坏(解码连续报错/音画失步)时触发(见 MpvEngine.OnLogMessage)。</summary>
    public event EventHandler? VideoStalled;

    /// <summary>mpv 判定外挂音轨时间戳错乱并已连累视频解码(应先原地重 seek, 见 MpvEngine.OnLogMessage)。</summary>
    public event EventHandler? AudioPtsResetDamaged;

    public PlayerState State => _engine?.State ?? PlayerState.Idle;

    public bool IsPlaying => _engine?.IsPlaying ?? false;

    /// <summary>当前播放位置(毫秒, 只读快照)。跳转用 <see cref="SeekTo"/>。</summary>
    public long TimeMs => _engine?.TimeMs ?? 0;

    public long LengthMs => _engine?.LengthMs ?? 0;

    public float Rate
    {
        get => _engine?.Rate ?? _rate;
        set
        {
            _rate = value;
            _engine?.SetRate(value);
        }
    }

    public int Volume
    {
        get => _engine?.Volume ?? _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 100);
            _engine?.SetVolume(_volume);
        }
    }

    public bool Mute
    {
        get => _engine?.Mute ?? _mute;
        set
        {
            _mute = value;
            _engine?.SetMute(value);
        }
    }

    /// <summary>当前选中的音轨 id 字符串("no" = 未选/禁用; null = 未知)。纯快照读。</summary>
    public string? AudioTrackId => _engine?.Snapshot.AudioTrackId;

    /// <summary>可用音轨 id 列表(不含禁用哨兵)。纯快照读。</summary>
    public int[] AudioTrackIds => _engine?.Snapshot.AudioTrackIds ?? Array.Empty<int>();

    /// <summary>当前音频输出模块名(null = 还没起来)。纯快照读。</summary>
    public string? CurrentAo => _engine?.Snapshot.CurrentAo;

    /// <summary>
    /// 起播。返回值语义是"**被受理**", 不是"已经播起来":
    /// 宿主句柄还没就绪时这里只把媒体记下来(返回 true), 真正的起播在 SurfaceReady 里发生。
    /// ★ 调用方(PlayerWindow.PlayMedia)拿它决定要不要留首帧计时器 —— 推迟起播也要留, 所以 true 是对的。
    /// </summary>
    public bool Play(PlayerMedia media)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_engine == null && _view.SurfaceHandle == IntPtr.Zero)
        {
            // 还没有引擎、宿主句柄也没就绪: 先记住最新一条, 等 SurfaceReady 后播。
            _pendingMedia = media;
            _log?.Invoke("[mpv] 视频宿主句柄未就绪, 等 SurfaceReady 后起播\n");
            return true;
        }
        EnsureEngine();
        return _engine?.Play(media) ?? false;
    }

    private void OnSurfaceReady(object? sender, EventArgs e)
    {
        if (_disposed) return;
        var pending = _pendingMedia;
        _pendingMedia = null;
        if (pending == null) return;
        try
        {
            if (Play(pending)) return;
            _log?.Invoke("[mpv] 宿主就绪后起播失败(引擎未创建)\n");
            EncounteredError?.Invoke(this, new PlayerErrorEventArgs("播放器初始化失败"));
        }
        catch (Exception ex)
        {
            // ★ 必须在就地里兜住: SurfaceReady 是由 PlayerVideoView 在 UI 线程上直接触发的,
            //   引擎初始化失败(libmpv 缺失 / 驱动拒绝 / mpv_create 失败)的异常逃出去
            //   就是一次未捕获异常 —— 用户看到的是"点开视频没反应"或直接崩。
            _log?.Invoke("[mpv] 宿主就绪后起播异常: " + ex.Message + "\n");
            EncounteredError?.Invoke(this, new PlayerErrorEventArgs("播放器初始化失败: " + ex.Message));
        }
    }

    /// <summary>继续播放(从暂停态恢复)。</summary>
    public void Resume() => _engine?.Resume();

    public void Pause() => _engine?.Pause();

    /// <summary>暂停/恢复二合一。</summary>
    public void SetPause(bool pause)
    {
        if (pause) _engine?.Pause();
        else _engine?.Resume();
    }

    public void Stop() => _engine?.Stop();

    /// <summary>绝对跳转(毫秒)。</summary>
    public void SeekTo(long ms) => _engine?.SeekTo(ms);

    public void SetRate(float rate) => Rate = rate;

    /// <summary>选音轨(id &lt; 0 = 禁用)。</summary>
    public void SetAudioTrack(int id) => _engine?.SetAudioTrack(id);

    /// <summary>引擎诊断快照(PlayerWindow 的调试快捷键用)。</summary>
    public string Diagnostics => _engine?.GetDiagnostics() ?? "engine=not-created";

    private void EnsureEngine()
    {
        if (_engine != null || _disposed) return;

        var hwnd = _view.SurfaceHandle;
        if (hwnd == IntPtr.Zero)
        {
            _log?.Invoke("[mpv] 视频宿主句柄还没建好, 放弃创建引擎(等 SurfaceReady 重试)\n");
            return;
        }

        var verbose = Environment.GetEnvironmentVariable("BILIDESK_MPV_DEBUG") == "1";
        _engine = new MpvEngine(new PlayerEngineOptions
        {
            WindowHandle = hwnd.ToInt64(),
            Hwdec = Hwdec,
            AudioStreamSilence = AudioStreamSilence,
            SmoothMotion = SmoothMotion,
            VerboseLog = verbose,
            Log = _log,
        });

        _engine.TimeChanged += (_, e) => TimeChanged?.Invoke(this, e);
        _engine.LengthChanged += (_, e) => LengthChanged?.Invoke(this, e);
        _engine.Playing += (_, _) => Playing?.Invoke(this, EventArgs.Empty);
        _engine.Paused += (_, _) => Paused?.Invoke(this, EventArgs.Empty);
        _engine.EndReached += (_, _) => EndReached?.Invoke(this, EventArgs.Empty);
        _engine.EncounteredError += (_, e) => EncounteredError?.Invoke(this, e);
        _engine.VideoStalled += (_, _) => VideoStalled?.Invoke(this, EventArgs.Empty);
        _engine.AudioPtsResetDamaged += (_, _) => AudioPtsResetDamaged?.Invoke(this, EventArgs.Empty);
        _engine.PlaybackRestarted += (_, _) => PlaybackRestarted?.Invoke(this, EventArgs.Empty);
        _engine.Seeked += (_, _) => Seeked?.Invoke(this, EventArgs.Empty);
        _engine.BufferingChanged += (_, e) => BufferingChanged?.Invoke(this, e);

        _log?.Invoke("[Engine] " + _engine.GetDiagnostics() + "\n");
        _engine.SetVolume(_volume);
        _engine.SetRate(_rate);
        _engine.SetMute(_mute);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        if (_disposed) return;
        _disposed = true;
        try { _view.SurfaceReady -= OnSurfaceReady; } catch { }
        _pendingMedia = null;
        _engine?.Dispose();
        _engine = null;
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace BiliDesk.Mpv;

/// <summary>播放器事件(在 mpv 的事件线程上触发, 调用方需要自己切回 UI 线程)。</summary>
public sealed class MpvPropertyEventArgs : EventArgs
{
    public MpvPropertyEventArgs(string name, object? value)
    {
        Name = name;
        Value = value;
    }

    public string Name { get; }

    /// <summary>double / long / bool / string / null(属性当前无值)。</summary>
    public object? Value { get; }

    public double AsDouble() => Value switch
    {
        double d => d,
        long l => l,
        bool b => b ? 1 : 0,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) => r,
        _ => 0,
    };
}

/// <summary>mpv 原生日志(客户端 API 收到的 msg-level &lt;= warn 的消息)。</summary>
public sealed class MpvLogEventArgs : EventArgs
{
    public MpvLogEventArgs(string prefix, string level, string text)
    {
        Prefix = prefix;
        Level = level;
        Text = text;
    }

    public string Prefix { get; }
    public string Level { get; }
    public string Text { get; }
}

public sealed class MpvEndFileEventArgs : EventArgs
{
    public MpvEndFileEventArgs(int reason, int error)
    {
        Reason = reason;
        Error = error;
    }

    public int Reason { get; }
    public int Error { get; }

    /// <summary>正常播完(区别于用户 stop / 切片 / 出错)。</summary>
    public bool IsEof => Reason == MpvNative.EndFileEof;
}

/// <summary>
/// libmpv 播放器封装(2026-11-22, feat/mpv-core)。
///
/// 设计原则:
///   · 只做"播放内核"该做的事 —— 加载、播放控制、时间/时长/速率/音量、事件;
///   · 不碰 UI、不碰 B 站接口、不做 seek 兜底(这些留给调用方, 与现有 VLC 内核同构);
///   · 事件在后台线程触发, 与 LibVLCSharp 的语义一致, 调用方自己 BeginInvoke。
///
/// ★ 生命周期: mpv_create → set options → mpv_initialize → 事件线程 → loadfile…
///   Dispose 时先 quit 让事件线程退出, 再 mpv_terminate_destroy(顺序反了会崩)。
/// </summary>
public sealed class MpvPlayer : IDisposable
{
    private readonly IntPtr _handle;
    private readonly Thread? _eventThread;
    private readonly Action<string>? _log;
    private volatile bool _disposed;
    private int _disposeStarted;

    /// <summary>下一次 FILE_LOADED 时要挂上去的外部音轨(DASH 双流用 audio-add, 见 AttachExternalAudio)。
    /// ★ 2026-12: 从单字段改成按 load 顺序的队列 —— 快速连续换片时, 单字段会被后一次 load 覆盖,
    ///   导致 A 的 FILE_LOADED 挂上 B 的音轨、B 反而没有音轨。</summary>
    private readonly object _audioQueueGate = new();
    private readonly Queue<(string? Audio, int Serial)> _pendingAudio = new();
    private string? _audioForCurrentFile;
    private int _audioForCurrentFileSerial;
    private int _loadSerial;

    /// <summary>
    /// 在途的 audio-add 数(线程池里的 mpv_command)。Dispose 必须等它归零才能销毁句柄 ——
    /// mpv_command 在慢 CDN 上会阻塞很久, 与 terminate_destroy 并发就是原生访问违例。
    /// </summary>
    private int _audioAddInFlight;
    private readonly ManualResetEventSlim _audioIdle = new(true);

    /// <summary>
    /// mpv 日志去重: HEVC 流被 CDN 断流搞坏时, ffmpeg 会在同一毫秒里连报上百条
    /// (实机是三条循环各 40 次), 把真正有用的上下文全稀释掉。
    /// 规则见 <see cref="MpvLogDeduper"/>。
    /// ★ 事件线程写(Push)、UI 线程换片时清(Reset), 内部已加锁。
    /// </summary>
    private readonly MpvLogDeduper _logDeduper = new();

    /// <summary>把一条 mpv 原生日志写出去, 刷屏的消息会被折叠。</summary>
    private void EmitLog(string prefix, string text)
    {
        var line = _logDeduper.Push("[mpv] " + prefix + text, Environment.TickCount64);
        if (line != null) _log?.Invoke(line);
    }

    public MpvPlayer(MpvGlobalOptions options, Action<string>? log = null)
    {
        _log = log;
        if (!MpvNative.IsLibraryPresent)
            throw new DllNotFoundException("libmpv-2.dll 不在 " + MpvNative.LibraryPath);

        _handle = MpvNative.mpv_create();
        if (_handle == IntPtr.Zero) throw new InvalidOperationException("mpv_create 失败");

        foreach (var kv in MpvOptions.BuildGlobal(options))
        {
            var rc = MpvNative.mpv_set_option_string(_handle, kv.Key, kv.Value);
            if (rc < 0) _log?.Invoke($"[mpv] option {kv.Key}={kv.Value} rejected: {ErrorText(rc)}");
        }

        var init = MpvNative.mpv_initialize(_handle);
        if (init < 0)
        {
            // 初始化失败时 mpv_create 拿到的句柄还没人持有: 不销毁就会每失败一次泄漏
            // 一个 client(换硬解模式反复重开会累积原生内存与 core 线程)。
            try { MpvNative.mpv_terminate_destroy(_handle); } catch { }
            throw new InvalidOperationException("mpv_initialize 失败: " + ErrorText(init));
        }

        // 默认只接 warn/error(TLS reset/重连这些正好在 warn), BILIDESK_MPV_DEBUG=1 时接全量
        MpvNative.mpv_request_log_messages(_handle, options.VerboseLog ? "v" : "warn");

        // 观察对上层有用的属性; 其余按需用 GetDouble/GetString 现读
        foreach (var (name, format) in new[]
                 {
                     ("time-pos", MpvNative.FormatDouble),
                     ("duration", MpvNative.FormatDouble),
                     ("pause", MpvNative.FormatFlag),
                     ("speed", MpvNative.FormatDouble),
                     ("volume", MpvNative.FormatDouble),
                     ("mute", MpvNative.FormatFlag),
                     ("eof-reached", MpvNative.FormatFlag),
                     ("idle-active", MpvNative.FormatFlag),
                     ("paused-for-cache", MpvNative.FormatFlag),
                     ("cache-buffering-state", MpvNative.FormatInt64),
                     // ★ 不要 observe estimated-frame-number: 它不在 mpv 的属性通知表里
                     //   (只有 TICK/VIDEO_RECONFIG 等列出的属性才会推变更), observe 只会拿到
                     //   一次初始值(那时还在 Idle, 不可用 ⇒ -1), 之后永远不动。
                     //   诊断快照里的帧号是现读的(见 MpvEngine.GetDiagnostics)。
                 })
        {
            MpvNative.mpv_observe_property(_handle, 0, name, format);
        }

        _eventThread = new Thread(EventLoop)
        {
            IsBackground = true,
            Name = "mpv-event-loop",
        };
        _eventThread.Start();
    }

    public static bool IsAvailable => MpvNative.IsLibraryPresent;

    /// <summary>原生句柄(嵌入/高级调用用, 平时不需要)。</summary>
    public IntPtr Handle => _handle;

    public event EventHandler? FileLoaded;
    public event EventHandler<MpvEndFileEventArgs>? EndFile;
    public event EventHandler<MpvPropertyEventArgs>? PropertyChanged;
    public event EventHandler<MpvLogEventArgs>? LogMessage;
    /// <summary>文件加载/seek 后真正开始播放(首帧就绪/播放恢复)。</summary>
    public event EventHandler? PlaybackRestarted;
    /// <summary>mpv 收到 seek 命令(已受理, 不代表画面已到位)。</summary>
    public event EventHandler? Seeked;

    /// <summary>加载一个媒体。外部 DASH 音轨按 load 顺序排队, 在 FILE_LOADED 后 audio-add。</summary>
    public int Load(MpvMediaRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        foreach (var kv in MpvOptions.BuildStreamOptions(request))
        {
            // 2026-12: 全部走全局 options/<name>。file-local 在 loadfile 之前写会报错,
            // 旧代码的 fallback 实际上一直走的就是全局; 真正每文件的 start 在 loadfile 参数里。
            var rc = MpvNative.mpv_set_property_string(_handle, kv.Key, kv.Value);
            if (rc < 0) _log?.Invoke($"[mpv] option {kv.Key}={kv.Value} rejected: {ErrorText(rc)}");
        }

        var serial = Interlocked.Increment(ref _loadSerial);
        lock (_audioQueueGate) _pendingAudio.Enqueue((request.AudioUrl, serial));
        _logDeduper.Reset();   // 换片: 上一条的刷屏计数不要带到新片

        var loadRc = Command(MpvOptions.BuildLoadFileCommand(request.Url, request.StartMs));
        if (loadRc < 0)
        {
            // loadfile 被拒时别把这条音轨留给下一次成功的加载(否则会挂到别的视频上)。
            lock (_audioQueueGate) _pendingAudio.Clear();
            _audioForCurrentFile = null;
            _audioForCurrentFileSerial = 0;
            _log?.Invoke($"[mpv] loadfile failed: {ErrorText(loadRc)}\n");
        }
        return loadRc;
    }

    public int Command(params string[] args)
    {
        if (_disposed) return -1;
        var pointers = new IntPtr[args.Length + 1];
        IntPtr array = IntPtr.Zero;
        try
        {
            for (var i = 0; i < args.Length; i++) pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            pointers[args.Length] = IntPtr.Zero;
            array = Marshal.AllocHGlobal(IntPtr.Size * pointers.Length);
            Marshal.Copy(pointers, 0, array, pointers.Length);
            return MpvNative.mpv_command(_handle, array);
        }
        catch
        {
            return -1;
        }
        finally
        {
            foreach (var p in pointers)
                if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
            if (array != IntPtr.Zero) Marshal.FreeHGlobal(array);
        }
    }

    /// <summary>绝对跳转(秒), 精确模式 —— 对应 VLC 的 `Time = x`, 但不需要 start-time 兜底。</summary>
    public int SeekAbsolute(double seconds)
    {
        var rc = Command(MpvOptions.BuildSeekCommand(seconds));
        if (rc < 0)
        {
            _log?.Invoke($"[mpv] seek {seconds.ToString("0.###", CultureInfo.InvariantCulture)} failed: " +
                        $"{ErrorText(rc)}\n");
        }
        return rc;
    }

    public double TimePos => GetDouble("time-pos");
    public double Duration => GetDouble("duration");
    public bool IsPaused => GetFlag("pause");
    public bool EofReached => GetFlag("eof-reached");

    public double Speed
    {
        get => GetDouble("speed");
        set => SetDouble("speed", value);
    }

    public double Volume
    {
        get => GetDouble("volume");
        set => SetDouble("volume", value);
    }

    public bool Mute
    {
        get => GetFlag("mute");
        set => SetFlag("mute", value);
    }

    public void SetPause(bool pause) => SetFlag("pause", pause);

    public double GetDouble(string name) =>
        _disposed ? 0 : (MpvNative.mpv_get_property_double(_handle, name, MpvNative.FormatDouble, out var v) >= 0 ? v : 0);

    /// <summary>读一个整数属性; 属性不可用(未加载/无视频轨)时返回 -1。</summary>
    public long GetLong(string name) =>
        !_disposed && MpvNative.mpv_get_property_long(_handle, name, MpvNative.FormatInt64, out var v) >= 0 ? v : -1;

    public bool GetFlag(string name) =>
        !_disposed && MpvNative.mpv_get_property_int(_handle, name, MpvNative.FormatFlag, out var v) >= 0 && v != 0;

    public string? GetString(string name)
    {
        if (_disposed) return null;
        var ptr = MpvNative.mpv_get_property_string(_handle, name);
        if (ptr == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(ptr); }
        finally { MpvNative.mpv_free(ptr); }
    }

    public void SetDouble(string name, double value)
    {
        if (_disposed) return;
        MpvNative.mpv_set_property_double(_handle, name, MpvNative.FormatDouble, ref value);
    }

    public void SetFlag(string name, bool value)
    {
        if (_disposed) return;
        var v = value ? 1 : 0;
        MpvNative.mpv_set_property_int(_handle, name, MpvNative.FormatFlag, ref v);
    }

    public static string ErrorText(int code)
    {
        try
        {
            var ptr = MpvNative.mpv_error_string(code);
            return ptr == IntPtr.Zero ? code.ToString(CultureInfo.InvariantCulture) : Marshal.PtrToStringUTF8(ptr) ?? "";
        }
        catch
        {
            return code.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void EventLoop()
    {
        while (!_disposed)
        {
            IntPtr ptr;
            try { ptr = MpvNative.mpv_wait_event(_handle, 0.2); }
            catch { return; }
            if (_disposed) return;
            // ★ mpv_wait_event 返回的是指向**内部事件结构**的指针(不是结构体本身),
            //   生命周期只到下一次 wait_event —— 必须立刻拷出来, 不能存引用。
            if (ptr == IntPtr.Zero) continue;
            try
            {
                var ev = Marshal.PtrToStructure<MpvNative.MpvEvent>(ptr);

                switch (ev.EventId)
                {
                    case MpvNative.EventNone:
                        continue;
                    case MpvNative.EventShutdown:
                        return;
                    case MpvNative.EventStartFile:
                    {
                        // 每个 loadfile 对应一个 start-file; 按 load 顺序取走它的音轨。
                        // 这样快速换片时不会被“后一次 Load 覆盖 pending”搞混。
                        string? audio = null;
                        var serial = 0;
                        lock (_audioQueueGate)
                        {
                            if (_pendingAudio.Count > 0)
                            {
                                var next = _pendingAudio.Dequeue();
                                audio = next.Audio;
                                serial = next.Serial;
                            }
                        }
                        _audioForCurrentFile = audio;
                        _audioForCurrentFileSerial = serial;
                        break;
                    }
                    case MpvNative.EventFileLoaded:
                        // ★ 不要占住 mpv 事件线程发同步 audio-add: mpv_command 会阻塞到播放内核
                        //   就绪(慢 CDN 上可无限长), 若此时 Dispose 在 1.5s 后强拆, 事件线程
                        //   仍拿着同一 mpv_handle 并发使用 → 原生访问违例。
                        //   丢到线程池里发, mpv_command 本身是线程安全的。
                        {
                            var audio = _audioForCurrentFile;
                            var serial = _audioForCurrentFileSerial;
                            _audioForCurrentFile = null;
                            _audioForCurrentFileSerial = 0;
                            // 文件自带音轨时不要重复 audio-add; 没有音轨才挂外部 DASH 音轨。
                            var hasAudio = !string.IsNullOrEmpty(GetString("audio-codec-name"));
                            if (!hasAudio && !string.IsNullOrEmpty(audio))
                                ThreadPool.QueueUserWorkItem(_ => AttachExternalAudio(audio, serial));
                        }
                        Raise(FileLoaded);
                        break;
                    case MpvNative.EventPlaybackRestart:
                        Raise(PlaybackRestarted);
                        break;
                    case MpvNative.EventSeek:
                        Raise(Seeked);
                        break;
                    case MpvNative.EventPropertyChange when ev.Data != IntPtr.Zero:
                        RaiseProperty(ev);
                        break;
                    case MpvNative.EventEndFile when ev.Data != IntPtr.Zero:
                    {
                        var end = Marshal.PtrToStructure<MpvNative.MpvEventEndFile>(ev.Data);
                        EndFile?.Invoke(this, new MpvEndFileEventArgs(end.Reason, end.Error));
                        break;
                    }
                    case MpvNative.EventLogMessage when ev.Data != IntPtr.Zero:
                    {
                        var msg = Marshal.PtrToStructure<MpvNative.MpvEventLogMessage>(ev.Data);
                        var text = msg.Text == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(msg.Text) ?? "";
                        var prefix = msg.Prefix == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(msg.Prefix) ?? "";
                        EmitLog(prefix, text);
                        LogMessage?.Invoke(this, new MpvLogEventArgs(prefix, "", text));
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                // 订阅方异常绝不能从裸 Thread 逃出(会终止进程且无提示), 只记日志。
                _log?.Invoke("[mpv] event-loop error: " + ex.Message + "\n");
            }
        }
    }

    /// <summary>
    /// 文件加载完成后挂外部音轨(DASH 视频/音频分离)。
    ///
    /// ★ 为什么不用 file-local 的 `audio-file`: 实测那个选项在当前 libmpv 上不会生效
    ///   (track-list 里根本没有音轨, audio-codec-name 为空), 必须走 `audio-add` 命令。
    /// ★ 必须等 FILE_LOADED 之后: 提前发 audio-add 会因为"还没有当前文件"被拒。
    /// ★ 2026-12: 带 load serial —— 若排队期间用户已经换了片(又发了一次 loadfile),
    ///   这条旧音轨会被丢弃, 不会挂到新视频上。
    /// </summary>
    private void AttachExternalAudio(string? audio, int serial)
    {
        // ★ 在途计数: mpv_command 会阻塞到播放内核就绪(慢 CDN 上可无限长)。
        //   Dispose 只 Join 事件线程, 不算上这个线程就会拿同一个句柄与 terminate_destroy 并发。
        Interlocked.Increment(ref _audioAddInFlight);
        _audioIdle.Reset();
        try
        {
            if (_disposed) return;
            if (string.IsNullOrEmpty(audio)) return;
            if (serial != Volatile.Read(ref _loadSerial))
            {
                _log?.Invoke("[mpv] audio-add skipped: stale load\n");
                return;
            }
            var rc = Command(MpvOptions.BuildAudioAddCommand(audio));
            _log?.Invoke(rc < 0
                ? $"[mpv] audio-add failed: {ErrorText(rc)}"
                : "[mpv] audio-add ok");
        }
        finally
        {
            if (Interlocked.Decrement(ref _audioAddInFlight) == 0) _audioIdle.Set();
        }
    }

    private void RaiseProperty(MpvNative.MpvEvent ev)
    {
        var prop = Marshal.PtrToStructure<MpvNative.MpvEventProperty>(ev.Data);
        var name = prop.Name == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(prop.Name) ?? "";
        object? value = null;
        if (prop.Data != IntPtr.Zero)
        {
            value = prop.Format switch
            {
                MpvNative.FormatDouble => Marshal.PtrToStructure<double>(prop.Data),
                MpvNative.FormatInt64 => Marshal.PtrToStructure<long>(prop.Data),
                MpvNative.FormatFlag => Marshal.ReadInt32(prop.Data) != 0,
                MpvNative.FormatString => Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(prop.Data)),
                _ => null,
            };
        }
        PropertyChanged?.Invoke(this, new MpvPropertyEventArgs(name, value));
    }

    private static void Raise(EventHandler? handler)
    {
        try { handler?.Invoke(null, EventArgs.Empty); } catch { /* 订阅方自己负责 */ }
    }

    /// <summary>进程线程数(诊断用; 拿不到返回 -1)。连开连关时用它看原生线程有没有回落。</summary>
    private static int ProcessThreadCount()
    {
        try { using var p = System.Diagnostics.Process.GetCurrentProcess(); return p.Threads.Count; }
        catch { return -1; }
    }

    public void Dispose()
    {
        // ★ Interlocked: 两个线程并发 Dispose(快速连续关窗/窗口复用)会 double-free 原生句柄。
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        _disposed = true;
        // ★ 2026-12-09 诊断: 连开连关后"卡死"的现场没有栈, 只能靠各阶段耗时定位。
        //   每次 Dispose 都在 player-debug 里留一行, 泄漏/卡住的那一次一眼能看出来。
        var disposeStart = Environment.TickCount64;
        var eventThread = _eventThread;
        try { MpvNative.mpv_command_string(_handle, "quit"); } catch { }

        var eventExited = eventThread == null || eventThread.Join(1_500);
        if (!eventExited)
        {
            // 可能只是正在处理最后一个事件; 再给一次 quit 和更长的等待。
            try { MpvNative.mpv_command_string(_handle, "quit"); } catch { }
            eventExited = eventThread!.Join(2_000);
        }

        // ★ 事件线程之外, 线程池里可能还有在途的 audio-add(它的 mpv_command 可能正卡在
        //   慢 CDN 上)。两者都退出后才能在同一句柄上 terminate_destroy。
        var audioIdle = false;
        if (eventExited)
        {
            audioIdle = _audioIdle.Wait(2_000);
            if (audioIdle)
            {
                try { MpvNative.mpv_terminate_destroy(_handle); } catch { }
                _log?.Invoke($"[mpv] dispose 完成: eventThread=yes audioIdle=yes 用时={Environment.TickCount64 - disposeStart}ms 进程线程={ProcessThreadCount()}\n");
                return;
            }
        }
        else
        {
            _log?.Invoke($"[mpv] dispose: 事件线程 3.5s 内未退出 (用时={Environment.TickCount64 - disposeStart}ms)\n");
        }

        // 等不到就转后台继续等: 运行期不会持续泄漏句柄, 进程关闭时随进程回收。
        var handle = _handle;
        _log?.Invoke($"[mpv] 事件线程/在途命令未在超时内退出, 转后台等待后再 terminate_destroy (eventExited={eventExited} audioIdle={audioIdle})\n");
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                eventThread?.Join();
                _audioIdle.Wait();
                MpvNative.mpv_terminate_destroy(handle);
            }
            catch { }
        });
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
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
    public MpvEndFileEventArgs(int reason, int error, bool wasBuffering = false)
    {
        Reason = reason;
        Error = error;
        WasBuffering = wasBuffering;
    }

    public int Reason { get; }
    public int Error { get; }

    /// <summary>
    /// END_FILE 之前是否处于「等缓存」态。
    /// ★ 必须由事件携带: 快照里的 PausedForCache 在发事件前就被清掉了,
    ///   上层要靠这个值补发一条「缓冲结束」, 否则缓冲遮罩会一直盖着。
    /// </summary>
    public bool WasBuffering { get; }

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
    /// 当前这条 input 的代次(在 START_FILE 时取**当时最新的** `_loadSerial`)。
    /// ★ 用途只有一个: 换片瞬间旧 input 也会发 END_FILE(stop/quit), 它不能算到新片头上 ——
    ///   否则新片刚起播就收到"已播完"或错误遮罩(旧片自然播完 + 立即点头像换集时必现)。
    /// ★ 特意用 `_loadSerial` 而不是音轨队列里 dequeue 出的 serial: 队列是 1:1 假设, 一旦
    ///   某次 loadfile 被拒 / mpv 合并了两次 START_FILE, 队列会整体错位一位 —— 那时
    ///   END_FILE 守卫会把**当前** input 的结束事件全部误丢(自动连播不触发、错误遮罩不弹)。
    /// </summary>
    private int _inputSerial;

    /// <summary>
    /// 已发给 mpv、还没收到 COMMAND_REPLY 的命令参数块(seq → 单块非托管内存)。
    /// ★ 必须持到 reply 才释放: 保守地假设 mpv 可能延后读这块内存 ——
    ///   少释放一次只多占几十字节, 早释放一次就是原生堆损坏。
    /// ★ 事件线程退出后会由 <see cref="FreePendingCommands"/> 扫地。
    /// </summary>
    private readonly ConcurrentDictionary<ulong, IntPtr> _pendingArgs = new();
    private int _cmdSeq;

    /// <summary>
    /// mpv 日志去重: HEVC 流被 CDN 断流搞坏时, ffmpeg 会在同一毫秒里连报上百条
    /// (实机是三条循环各 40 次), 把真正有用的上下文全稀释掉。
    /// 规则见 <see cref="MpvLogDeduper"/>。
    /// ★ 事件线程写(Push)、UI 线程换片时清(Reset), 内部已加锁。
    /// </summary>
    private readonly MpvLogDeduper _logDeduper = new();

    /// <summary>
    /// 观察属性的缓存(唯一状态真源)。
    ///
    /// ★ 为什么必须缓存: <c>mpv_get_property</c> 要拿 mpv 核心锁 —— 加载/seek/缓冲期间
    ///   会阻塞调用线程, 而读时间/时长的都是 UI 线程的进度心跳。所有上层要用的属性
    ///   都在构造期 observe 过, mpv 会主动推变更, 缓存下来读就是纯内存操作。
    /// ★ 写入只在事件线程(PropertyChanged / StartFile / EndFile), 读取可来自任意线程。
    /// </summary>
    private readonly object _snapshotGate = new();
    private MpvPlaybackSnapshot _snapshot = new();

    /// <summary>当前播放状态快照(线程安全; 纯内存副本, 不调任何原生接口)。</summary>
    public MpvPlaybackSnapshot Snapshot
    {
        get { lock (_snapshotGate) return _snapshot; }
    }

    /// <summary>用某个字段的新值改写快照(事件线程调用; 保持记录不可变, 读方拿到的是完整副本)。</summary>
    private void UpdateSnapshot(Func<MpvPlaybackSnapshot, MpvPlaybackSnapshot> change)
    {
        lock (_snapshotGate) _snapshot = change(_snapshot);
    }

    /// <summary>
    /// 清掉「换片瞬间」的合成状态(只清本类自己维护的 FileLoaded/FileEnded/EndReason)。
    ///
    /// ★ 不要清 mpv 观察到的字段(time-pos/aid/current-ao/track-list/count 等):
    ///   mpv 的属性通知是**变化驱动**的 —— 新文件的值若与上一片相同(例如换清晰度后
    ///   aid 仍是 "1"、current-ao 仍是 "wasapi"), mpv 不会重新推送事件。先清空快照
    ///   会让这些字段永远停在默认值, 上层把正常流误判成“音轨掉线”(实机 1.9.8 F1/F2)。
    ///   观察字段交给变更事件以及 <see cref="RefreshAudioTracks"/> 在 FILE_LOADED 时读取。
    /// </summary>
    private void ResetPerFileSnapshot()
    {
        UpdateSnapshot(s => s with
        {
            FileLoaded = false,
            FileEnded = false,
            EndReason = -1,
        });
    }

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
                     ("core-idle", MpvNative.FormatFlag),
                     ("paused-for-cache", MpvNative.FormatFlag),
                     ("cache-buffering-state", MpvNative.FormatInt64),
                     ("track-list/count", MpvNative.FormatInt64),
                     ("aid", MpvNative.FormatString),
                     ("current-ao", MpvNative.FormatString),
                     ("video-codec", MpvNative.FormatString),
                     ("audio-codec-name", MpvNative.FormatString),
                     ("hwdec-current", MpvNative.FormatString),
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

        // 新 input 立刻清掉上一片的每文件状态: 否则在 START_FILE 到达前, 上层读到的
        // 还是上一片 "FileLoaded/FileEnded" 的快照(换片瞬间会报一次错状态)。
        // START_FILE 到达时再清一次(幂等) —— 那条路覆盖非 Load 驱动的换文件。
        ResetPerFileSnapshot();

        foreach (var kv in MpvOptions.BuildStreamOptions(request))
        {
            // 2026-12: 全部走**全局选项**(选项名就是属性名, 无前缀)。file-local 在 loadfile 之前写会报错,
            // 旧代码的 fallback 实际上一直走的就是全局; 没有每文件的 start(见 BuildLoadFileCommand)。
            var rc = MpvNative.mpv_set_property_string(_handle, kv.Key, kv.Value);
            if (rc < 0) _log?.Invoke($"[mpv] option {kv.Key}={kv.Value} rejected: {ErrorText(rc)}");
        }

        var serial = Interlocked.Increment(ref _loadSerial);
        lock (_audioQueueGate) _pendingAudio.Enqueue((request.AudioUrl, serial));
        _logDeduper.Reset();   // 换片: 上一条的刷屏计数不要带到新片

        var loadRc = CommandAsync(MpvOptions.BuildLoadFileCommand(request.Url));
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

    /// <summary>
    /// 发一条**不等待执行**的命令(<c>mpv_command_async</c>), 结果走 COMMAND_REPLY 事件。
    ///
    /// ★ 为什么必须异步: <c>mpv_command</c> 会阻塞到播放内核就绪 —— loadfile 与 exact seek
    ///   在慢 CDN 上能卡几秒到无限长, 而这两条正是用户点得最频繁的路径, 调用它们的是 UI 线程。
    ///   (audio-add 早就为此挪到线程池了, 主路径却一直没挪 —— 这就是"起播/拖进度条卡住"的来源。)
    /// ★ 参数块一直保留到 COMMAND_REPLY 才释放(见 <see cref="_pendingArgs"/>)。
    /// ★ 返回值只表示"命令被受理", 不代表执行成功 —— 真正的错误码在 COMMAND_REPLY 的 ev.Error,
    ///   由 <see cref="EventLoop"/> 记日志。
    /// </summary>
    public int CommandAsync(params string[] args)
    {
        if (_disposed) return -1;

        var block = BuildCommandArgs(args);
        var seq = (ulong)Interlocked.Increment(ref _cmdSeq);
        // 先入表再发: 回复可能比本线程的下一句还早到, 先发后入表会漏掉那一次释放。
        _pendingArgs[seq] = block;

        var rc = MpvNative.mpv_command_async(_handle, seq, block);
        if (rc < 0)
        {
            // 没被受理就不会有 COMMAND_REPLY: 当场释放
            if (_pendingArgs.TryRemove(seq, out var dropped)) Marshal.FreeHGlobal(dropped);
            _log?.Invoke($"[mpv] command rejected: {(args.Length > 0 ? args[0] : "")} {ErrorText(rc)}\n");
            return rc;
        }
        return 0;
    }

    /// <summary>
    /// 把命令参数打包成**一块**非托管内存: 前面是 <c>char**</c> 指针表, 后面连排 UTF8 字符串。
    /// 单块分配 / 单块释放, 不会出现"字符串释放了指针表没释放"这类分叉。
    /// </summary>
    private static IntPtr BuildCommandArgs(string[] args)
    {
        var tableBytes = IntPtr.Size * (args.Length + 1);
        var textBytes = 0;
        foreach (var a in args) textBytes += Encoding.UTF8.GetByteCount(a) + 1;

        var block = Marshal.AllocHGlobal(tableBytes + textBytes);
        var textCursor = block + tableBytes;
        var table = new IntPtr[args.Length + 1];
        for (var i = 0; i < args.Length; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(args[i]);
            Marshal.Copy(bytes, 0, textCursor, bytes.Length);
            Marshal.WriteByte(textCursor + bytes.Length, 0);
            table[i] = textCursor;
            textCursor += bytes.Length + 1;
        }
        table[args.Length] = IntPtr.Zero;
        Marshal.Copy(table, 0, block, table.Length);
        return block;
    }

    /// <summary>绝对跳转(秒), 精确模式 —— 对应 VLC 的 `Time = x`, 但不需要 start-time 兜底。</summary>
    public int SeekAbsolute(double seconds)
    {
        var rc = CommandAsync(MpvOptions.BuildSeekCommand(seconds));
        if (rc < 0)
        {
            _log?.Invoke($"[mpv] seek {seconds.ToString("0.###", CultureInfo.InvariantCulture)} failed: " +
                        $"{ErrorText(rc)}\n");
        }
        return rc;
    }

    /// <summary>当前播放位置(秒, 快照读; 不可用为 NaN)。★ 不现读原生属性。</summary>
    public double TimePos => Snapshot.TimePos;

    /// <summary>总时长(秒, 快照读; 不可用为 NaN)。★ 不现读原生属性。</summary>
    public double Duration => Snapshot.Duration;

    /// <summary>是否暂停(快照读)。</summary>
    public bool IsPaused => Snapshot.Paused;

    /// <summary>是否已到 EOF(快照读)。</summary>
    public bool EofReached => Snapshot.EofReached;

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

    /// <summary>选音轨(<c>aid</c>): "no" = 禁用, 否则为轨道 id 字符串。</summary>
    public void SetAudioTrack(string track) =>
        MpvNative.mpv_set_property_string(_handle, "aid",
            string.IsNullOrWhiteSpace(track) ? "auto" : track.Trim());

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
        // mpv_set_property_* 是同步写(拿到核心锁才返回): 成功就立刻同步快照,
        // 上层写后立刻读回不用等异步属性事件(1.9.8 实机 F5: seek 静音后写回音量,
        // 立刻读快照仍是静音时的 0 → 误报"写回未生效")。
        if (MpvNative.mpv_set_property_double(_handle, name, MpvNative.FormatDouble, ref value) < 0) return;
        switch (name)
        {
            case "speed": UpdateSnapshot(s => s with { Speed = value }); break;
            case "volume": UpdateSnapshot(s => s with { Volume = value }); break;
        }
    }

    public void SetFlag(string name, bool value)
    {
        if (_disposed) return;
        var v = value ? 1 : 0;
        if (MpvNative.mpv_set_property_int(_handle, name, MpvNative.FormatFlag, ref v) < 0) return;
        switch (name)
        {
            case "pause": UpdateSnapshot(s => s with { Paused = value }); break;
            case "mute": UpdateSnapshot(s => s with { Mute = value }); break;
        }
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
                        // 当前 input 的代次: END_FILE 靠它判断"这是不是上一条的尾巴"。
                        // ★ 取当下最新的 loadSerial, 不跟音轨队列的 serial 绑定(见 _inputSerial)。
                        _inputSerial = Volatile.Read(ref _loadSerial);
                        // 新 input: 清掉上一片的每文件属性(与 mpv 的 START_FILE 通知对齐)。
                        ResetPerFileSnapshot();
                        break;
                    }
                    case MpvNative.EventFileLoaded:
                        // ★ 命令改走异步之后, audio-add 不用再丢线程池: mpv_command_async 不阻塞
                        //   调用线程, 直接在事件线程上发是安全的(以前 mpv_command 会阻塞到播放内核就绪,
                        //   所以不得不腾一个线程池线程来发)。
                        {
                            var audio = _audioForCurrentFile;
                            var serial = _audioForCurrentFileSerial;
                            _audioForCurrentFile = null;
                            _audioForCurrentFileSerial = 0;
                            // 文件自带音轨时不要重复 audio-add; 没有音轨才挂外部 DASH 音轨。
                            var hasAudio = !string.IsNullOrEmpty(GetString("audio-codec-name"));
                            if (!hasAudio && !string.IsNullOrEmpty(audio))
                                AttachExternalAudio(audio, serial);
                        }
                        UpdateSnapshot(s => s with { FileLoaded = true });
                        RefreshAudioTracks();
                        Raise(FileLoaded);
                        break;
                    case MpvNative.EventPlaybackRestart:
                        RefreshAudioTracks();
                        Raise(PlaybackRestarted);
                        break;
                    case MpvNative.EventSeek:
                        Raise(Seeked);
                        break;
                    case MpvNative.EventPropertyChange when ev.Data != IntPtr.Zero:
                        RaiseProperty(ev);
                        break;
                    case MpvNative.EventCommandReply:
                    {
                        // 异步命令的收尾: 释放参数块 + 撤在途计数。
                        // ★ 失败要落日志 —— 异步命令的错误码只会出现在这里, 不记就真的丢了。
                        if (_pendingArgs.TryRemove(ev.ReplyUserData, out var args)) Marshal.FreeHGlobal(args);
                        if (ev.Error < 0) _log?.Invoke($"[mpv] async command failed: {ErrorText(ev.Error)}\n");
                        break;
                    }
                    case MpvNative.EventQueueOverflow:
                        // ★ 队列溢出时 mpv 会**丢掉**事件: time-pos / eof-reached / paused-for-cache
                        //   的变更可能就此消失, 状态会停在旧值上(如永远"缓冲中")。必须留痕。
                        _log?.Invoke("[mpv] 事件队列溢出, 期间的部分属性/结束事件已丢失\n");
                        break;
                    case MpvNative.EventEndFile when ev.Data != IntPtr.Zero:
                    {
                        // ★ 旧 input 的 END_FILE 必须丢弃: 换片(含切清晰度/自动连播)时,
                        //   上一条 input 会先后发 END_FILE(stop/quit), 而它们到达事件线程的时机
                        //   可能晚于新片的 START_FILE。不判归属的话, 新片刚起播就会被标成
                        //   "已播完"(或弹出上一条的错误), 甚至触发自动续播。
                        //   同类的 eof-reached 属性早已有 _fileLoadedForCurrent 守卫, 这里是同一个坑。
                        if (_inputSerial != 0 && _inputSerial != Volatile.Read(ref _loadSerial))
                        {
                            EmitLog("", "上一条 input 的 END_FILE 已丢弃(已经换了片)\n");
                            break;
                        }
                        var end = Marshal.PtrToStructure<MpvNative.MpvEventEndFile>(ev.Data);
                        // 先取出旧值再清快照: 上层要拿 WasBuffering 补发「缓冲结束」。
                        var wasBuffering = Snapshot.PausedForCache;
                        UpdateSnapshot(s => s with
                        {
                            FileEnded = true,
                            EndReason = end.Reason,
                            PausedForCache = false,
                            CacheBufferingState = -1,
                        });
                        EndFile?.Invoke(this, new MpvEndFileEventArgs(end.Reason, end.Error, wasBuffering));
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
        if (_disposed) return;
        if (string.IsNullOrEmpty(audio)) return;
        if (serial != Volatile.Read(ref _loadSerial))
        {
            _log?.Invoke("[mpv] audio-add skipped: stale load\n");
            return;
        }
        // 失败码会在 COMMAND_REPLY 里被记一条日志; 这里记"已发" ——
        // 换档后挂外部音轨是静默的, 没这行就分不清"换档后没声音"是没发还是发失败。
        CommandAsync(MpvOptions.BuildAudioAddCommand(audio));
        _log?.Invoke("[mpv] audio-add 已发\n");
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
        // 先更新快照, 再发事件: 订阅方在事件里读 Snapshot 要能拿到这一次的值。
        ApplyToSnapshot(name, value);
        // track-list 变化(换片/挂上外挂音轨)后重建音轨 id 缓存 —— 读取只在这里做,
        // 绝不在 UI 线程调 mpv_get_property。
        if (name is "track-list/count" or "aid")
            RefreshAudioTracks();
        PropertyChanged?.Invoke(this, new MpvPropertyEventArgs(name, value));
    }

    /// <summary>把一条属性变更写进快照(未知属性忽略)。</summary>
    private void ApplyToSnapshot(string name, object? value)
    {
        UpdateSnapshot(s => name switch
        {
            "time-pos" => s with { TimePos = value is double d ? d : double.NaN },
            "duration" => s with { Duration = value is double dur ? dur : double.NaN },
            "pause" => s with { Paused = value is true },
            "paused-for-cache" => s with { PausedForCache = value is true },
            "eof-reached" => s with { EofReached = value is true },
            "core-idle" => s with { CoreIdle = value is not false },
            "speed" => s with { Speed = value is double sp ? sp : 1 },
            "volume" => s with { Volume = value is double vol ? vol : 100 },
            "mute" => s with { Mute = value is true },
            "cache-buffering-state" => s with { CacheBufferingState = value is long cbs ? (int)cbs : -1 },
            "track-list/count" => s with { TrackCount = value is long tc ? tc : -1 },
            "aid" => s with { AudioTrackId = value as string },
            "current-ao" => s with { CurrentAo = value as string },
            "video-codec" => s with { VideoCodec = value as string },
            "audio-codec-name" => s with { AudioCodec = value as string },
            "hwdec-current" => s with { HwdecCurrent = value as string },
            _ => s,
        });
    }

    /// <summary>
    /// 在事件线程上重建音轨 id 缓存(不含禁用哨兵)。
    /// ★ 这是本类唯一会在事件线程上读 track-list 的地方: 它由属性变更触发,
    ///   UI 线程只读快照里的缓存结果。
    /// </summary>
    private void RefreshAudioTracks()
    {
        // ★ 这里必须在事件线程上现读 mpv(mpv_get_property 要拿核心锁, UI 线程禁止)。
        //   不能依赖快照里的 TrackCount: 属性通知是变化驱动的, 换片后轨道数可能与
        //   上一片相同(不会推事件), 且本类不再清空观察字段以避免丢状态。
        var count = GetLong("track-list/count");
        var ids = new List<int>();
        if (count > 0)
        {
            ids = new List<int>((int)Math.Min(count, 16));
            for (long i = 0; i < count; i++)
            {
                var prefix = "track-list/" + i.ToString(CultureInfo.InvariantCulture);
                var type = GetString(prefix + "/type");
                if (!string.Equals(type, "audio", StringComparison.OrdinalIgnoreCase)) continue;
                var id = GetLong(prefix + "/id");
                if (id >= 0) ids.Add((int)id);
            }
        }
        var next = ids.ToArray();
        var aid = GetString("aid");
        var ao = GetString("current-ao");
        UpdateSnapshot(s => s with
        {
            TrackCount = count,
            AudioTrackIds = next,
            AudioTrackId = aid,
            CurrentAo = ao,
        });
    }

    private void Raise(EventHandler? handler)
    {
        // ★ 订阅方异常不能吞得无声无息: 以前这里是空 catch, 一旦 MpvEngine 的
        //   OnFileLoaded 抛了, 状态机就停在旧态而日志里一个字都没有。
        try { handler?.Invoke(null, EventArgs.Empty); }
        catch (Exception ex) { _log?.Invoke("[mpv] 事件处理器异常: " + ex.Message + "\n"); }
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

        // ★ 现在没有任何会阻塞的 native 调用在别的线程上跑(mpv_command_async 立即返回,
        //   audio-add 也不再来线程池), 所以只要事件线程退出就可以直接销毁句柄。
        if (eventExited)
        {
            FreePendingCommands();
            try { MpvNative.mpv_terminate_destroy(_handle); } catch { }
            _log?.Invoke($"[mpv] dispose 完成: 用时={Environment.TickCount64 - disposeStart}ms 进程线程={ProcessThreadCount()}\n");
            return;
        }

        _log?.Invoke($"[mpv] dispose: 事件线程 3.5s 内未退出 (用时={Environment.TickCount64 - disposeStart}ms)\n");

        // ★ 兜底必须有界: 以前后台任务里是无超时的 Join()/Wait(), 事件线程真卡住时
        //   每次开关播放器就永久占一个线程池线程 + 一个不释放的句柄。
        //   再等 5 秒还不退就**放弃销毁**(泄漏一个句柄) —— 总比两个线程并发用同一个句柄强。
        //   ＊放弃销毁时 _pendingArgs 里的参数块也一起留着: 事件线程还活着, 此刻释放
        //     反而可能被它读(真正的泄漏面是句柄 + mpv 自己的线程, 随进程回收)。
        var handle = _handle;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (!eventThread!.Join(5_000))
                {
                    _log?.Invoke("[mpv] 事件线程 8.5s 仍未退出, 放弃 terminate_destroy(句柄随进程回收)\n");
                    return;
                }
                FreePendingCommands();
                MpvNative.mpv_terminate_destroy(handle);
            }
            catch { }
        });
    }

    /// <summary>释放所有还在等 COMMAND_REPLY 的参数块(事件线程已退出, 不会再有回复)。</summary>
    private void FreePendingCommands()
    {
        foreach (var seq in _pendingArgs.Keys)
            if (_pendingArgs.TryRemove(seq, out var block)) Marshal.FreeHGlobal(block);
    }
}

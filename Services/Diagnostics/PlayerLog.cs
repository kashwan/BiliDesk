using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace BiliDesk.Services;

/// <summary>
/// 播放器诊断日志(2026-11-22, mpv 迁移)。
///
/// 为什么重做:
///   · 换成 mpv 之后, 原来的 `vlc-debug.txt` 名字已经不准确, 而且**没有时间戳** ——
///     出问题时无法把 App 侧的事件与 mpv 原生日志对齐;
///   · 原来超过 256KB 直接删文件, 关键上下文会丢; 现在改成 4MB 滚动, 保留上一份;
///   · mpv 的 warn/error 日志(重连、TLS reset 等)以前只有设置环境变量才看得到,
///     现在默认就落到这里 —— 用户反馈问题时只要发一份 player-debug.txt。
///
/// 兼容: 仍然写在 %LOCALAPPDATA%\BiliDesk\ 下, 只是文件名换成 player-debug.txt。
/// </summary>
public static class PlayerLog
{
    private const long MaxBytes = 4 * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly object DiskGate = new();
    private static readonly System.Text.StringBuilder Pending = new();
    private static readonly AutoResetEvent WriterSignal = new(false);
    private static readonly ManualResetEventSlim FlushDone = new(false);
    private static readonly Thread WriterThread;
    private static DateTime _pendingAt;
    private static bool _flushRequested;

    static PlayerLog()
    {
        // ★ 2026-12: 磁盘 I/O 全部挪到后台线程。mpv 的 warn/error 日志在事件线程上,
        //   慢盘/杀软扫描时同步 AppendAllText 会把事件线程卡住, 进而让 MpvPlayer.Dispose
        //   等不到事件线程退出, 只能泄漏原生句柄。这里 Write 只入内存, 写盘由这个线程做。
        WriterThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "player-log-writer",
        };
        WriterThread.Start();
    }

    /// <summary>
    /// 日志文件路径。**每次读取时按当前 <see cref="AppPaths.DataDir"/> 计算**,
    /// 不在类型初始化时固定 —— 静态初始化可能发生在 AppPaths.Init() 之前,
    /// 那时 DataDir 还是空串, 会被永久固化成相对路径(具体落到哪取决于进程当前目录)。
    /// </summary>
    public static string FilePath => Path.Combine(AppPaths.DataDir, "player-debug.txt");

    /// <summary>写入多行文本; 每行自动加时间戳(App 侧日志与 mpv 日志共用一条时间轴)。</summary>
    public static void Write(string content)
    {
        if (string.IsNullOrEmpty(content)) return;
        var stamped = WithTimestamps(content, DateTime.Now);
        lock (Gate)
        {
            Pending.Append(stamped);
            if (_pendingAt == default) _pendingAt = DateTime.Now;
            if (Pending.Length >= 16 * 1024 || DateTime.Now - _pendingAt >= TimeSpan.FromSeconds(1))
                WriterSignal.Set();
        }
        // 不碰磁盘: 调用者可能是 mpv 事件线程或 UI 线程。
    }

    /// <summary>把缓冲日志一次性落盘; 播放器关窗与进程退出时调用。</summary>
    /// <remarks>
    /// ★ 只"请求并等待"后台线程: 写盘永远在 player-log-writer 上做。原先等不到时会在
    ///   **调用方线程**再 DrainPending 一次, 而这个方法的调用点就是关窗时的 UI 线程 ——
    ///   慢盘/杀软扫描时正好把关闭流程卡住, 与类注释里"磁盘 I/O 全部挪到后台线程"相反。
    /// </remarks>
    public static void Flush()
    {
        RequestFlush();
        // 最多等 2 秒, 不把关闭流程挂死; 等不到也只是少最后几行日志, 不影响功能。
        FlushDone.Wait(2_000);
    }

    /// <summary>
    /// best-effort flush: 最多等 <paramref name="timeoutMs"/> 毫秒让后台线程完成; 超时也不抛。
    /// ★ 专供崩溃处理路径: 崩溃现场不能为了抢锁/等磁盘把进程挂死。
    /// </summary>
    public static void TryFlush(int timeoutMs)
    {
        if (timeoutMs < 0) timeoutMs = 0;
        try
        {
            RequestFlush();
            FlushDone.Wait(timeoutMs);
        }
        catch
        {
            // 崩溃路径: 任何异常都不再向上抛
        }
    }

    private static void RequestFlush()
    {
        lock (Gate)
        {
            FlushDone.Reset();
            _flushRequested = true;
        }
        WriterSignal.Set();
    }

    /// <summary>
    /// 只把缓冲交给后台线程、**不等待**。给"在 UI 线程上发起"的调用点用
    /// (播放器关窗): 那里等 2 秒就是用户能感觉到的卡顿, 而进程还没退出, 晚一点落盘没影响。
    /// 进程退出路径仍用 <see cref="Flush"/>(那里必须等)。
    /// </summary>
    public static void RequestFlushOnly() => RequestFlush();

    private static void WriterLoop()
    {
        while (true)
        {
            try
            {
                WriterSignal.WaitOne(250);
                DrainPending(force: false);
            }
            catch
            {
                // 日志写盘失败不能让后台线程死掉; 下一轮继续。
            }
        }
    }

    /// <summary>把当前缓冲交给磁盘写入器; force=true 时忽略 1 秒/16KB 的批处理阈值。</summary>
    private static void DrainPending(bool force)
    {
        string? text = null;
        var signalDone = false;
        lock (Gate)
        {
            var now = DateTime.Now;
            if (_flushRequested)
            {
                _flushRequested = false;
                signalDone = true;
                force = true;
            }

            if (Pending.Length > 0 &&
                (force || Pending.Length >= 16 * 1024 || now - _pendingAt >= TimeSpan.FromSeconds(1)))
            {
                text = Pending.ToString();
                Pending.Clear();
                _pendingAt = default;
            }
        }

        if (text != null) WriteText(text);
        if (signalDone) FlushDone.Set();
    }

    private static void WriteText(string text)
    {
        try
        {
            lock (DiskGate)
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes) Rotate();
                File.AppendAllText(FilePath, text, Encoding.UTF8);
            }
        }
        catch
        {
            // 日志失败不能影响播放
        }
    }

    /// <summary>结构化快照: 每行 key=value, 一次写一组。</summary>
    public static void Snapshot(string tag, IEnumerable<KeyValuePair<string, string>> fields)
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(tag).Append(']');
        foreach (var kv in fields) sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
        sb.Append('\n');
        Write(sb.ToString());
    }

    /// <summary>会话头: 版本/引擎/原生库位置, 排查时先看这几行。</summary>
    public static void SessionHeader(string engine, string engineVersion, string nativePath)
    {
        Write($"\n===== session {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====\n" +
              $"app={App.AppVersion} os={Environment.OSVersion}\n" +
              $"engine={engine} version={engineVersion}\n" +
              $"native={nativePath} exists={File.Exists(nativePath)}\n" +
              $"base={AppContext.BaseDirectory}\n");
    }

    /// <summary>
    /// 给每一行加 "[HH:mm:ss.fff] " 前缀; 空行原样保留。
    /// 抽成纯函数是为了能单测(日志格式坏了, 排查时最难受)。
    /// </summary>
    public static string WithTimestamps(string content, DateTime now)
    {
        var stamp = "[" + now.ToString("HH:mm:ss.fff") + "] ";
        var sb = new StringBuilder(content.Length + 16 * 4);
        var start = 0;
        while (start <= content.Length)
        {
            var end = content.IndexOf('\n', start);
            var line = end < 0 ? content.Substring(start) : content.Substring(start, end - start);
            line = line.TrimEnd('\r');
            if (line.Length > 0)
            {
                sb.Append(stamp).Append(line);
                if (end >= 0) sb.Append('\n');
            }
            else if (end >= 0)
            {
                sb.Append('\n');
            }

            if (end < 0) break;
            start = end + 1;
        }
        return sb.ToString();
    }

    private static void Rotate()
    {
        try
        {
            var backup = FilePath + ".1";
            if (File.Exists(backup)) File.Delete(backup);
            File.Move(FilePath, backup);
        }
        catch
        {
            try { File.Delete(FilePath); } catch { }
        }
    }
}

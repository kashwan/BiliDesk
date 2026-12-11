using System;
using BiliDesk.Playback;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{

    // ===== 播放期内存回收(GC + 工作集修剪的节奏控制) =====

    // ------------------------------------------------------------ 播放期内存回收

    /// <summary>播放期内存回收的检查节拍: 每分钟最多一次(闸门本身还有 256MB / 5 分钟, 见 MemoryTrimPolicy)。</summary>
    private const int PlaybackTrimCheckIntervalMs = 60_000;

    /// <summary>上一次检查播放期内存回收的时刻(0 = 还没检查过)。</summary>
    private long _lastPlaybackTrimCheck;

    /// <summary>
    /// 播放期间定期请求一次**温和**内存回收(后台并发, 不阻塞 UI, 不交还工作集)。
    ///
    /// ★★★ 为什么必须挂在**播放器自己的心跳**上, 而不是主窗口的空闲计时器:
    ///   主窗口那条路径(见 MainWindow.Input.cs 的 StartForegroundIdleTimer)要求
    ///   「主窗口在前台、可见、非最大化且 15s 无输入」—— 而看视频时前台是**播放器窗口**,
    ///   主窗口通常失焦甚至被遮住, 那条路根本不会触发 ⇒ 连续看几小时内存只涨不落。
    ///   上游把同一个检查放在播放器状态心跳里(2026-12-05), 这里对齐。
    /// ★ 闸门(256MB 增长 + 5 分钟冷却)在 MemoryTrimPolicy, 不会因为"检查得勤"而回收得勤。
    /// </summary>
    private void MaybeRequestPlaybackTrim()
    {
        var now = Environment.TickCount64;
        if (_lastPlaybackTrimCheck != 0 && now - _lastPlaybackTrimCheck < PlaybackTrimCheckIntervalMs) return;
        _lastPlaybackTrimCheck = now;
        MemoryTrim.RequestPlaybackTrim();
    }

}

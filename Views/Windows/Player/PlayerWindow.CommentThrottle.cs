using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
using BiliDesk.Views.Controls;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{

    // ===== 限流冷却: -412 的 30→60→120→180s 退避闸(说明与实现原来被内容窗口隔开了 300 行) =====

    // ------------------------------------------------------------ 限流冷却(2026-11-09)
    //
    // ★ 用户报"评论区提示请求过于频繁"。B 站 -412 是 **IP 级限流**(见 ApiClient.Core),
    //   恢复窗口实测 45~180 秒。旧实现撞上之后只会在 API 层退避 1.5s/3s 再试两次,
    //   然后返回错误; 用户切 tab / 切排序 / 换视频又会立刻再打一轮, 反而把限流拖得更久。
    //   这里在评论区加一层"冷却闸":
    //     · 命中限流 → 30 秒内不再发起评论请求, 提示里显示倒计时;
    //     · 冷却结束自动重试一次; 再次被限流则翻倍(30 → 60 → 120 → 180 秒);
    //     · 成功加载后清零, 下次限流重新从 30 秒开始。
    //   ★ 冷却状态**不随换视频清空**: 限流是 IP 级的, 换一个视频也照样会被拦。

    private DateTime _commentCooldownUntilUtc;
    private int _commentCooldownSeconds;
    private DispatcherTimer? _commentCooldownTimer;

    /// <summary>下一页游标(data.cursor.next); 0 = 没有下一页</summary>
    private long _commentNext;

    /// <summary>接口是否还有下一页(不包含"本地缓冲里还没展示的部分")</summary>
    private bool _commentHasMore;

    /// <summary>是否正在补下一页(滚轮会连续触发 ScrollChanged, 必须防重入)</summary>
    private bool _commentLoadingMore;

    /// <summary>上一次补页是否失败(失败后底部显示"点击重试", 而不是假装到底了)</summary>
    private bool _commentLoadMoreFailed;

    // ------------------------------------------------------------ 限流冷却实现

    /// <summary>接口错误文案是不是 B 站 -412(IP 限流)。</summary>
    private static bool IsCommentRateLimitError(string? err)
        => CommentWindow.IsRateLimitMessage(err);

    /// <summary>冷却是否还没结束; remainingSeconds 为剩余秒数(向上取整)。</summary>
    private bool CommentCooldownActive(out int remainingSeconds)
    {
        remainingSeconds = 0;
        var left = _commentCooldownUntilUtc - DateTime.UtcNow;
        if (left <= TimeSpan.Zero) return false;
        remainingSeconds = (int)Math.Ceiling(left.TotalSeconds);
        return true;
    }

    /// <summary>
    /// 命中限流: 进入/延长冷却。冷却时长按 30 → 60 → 120 → 180 秒翻倍 ——
    /// B 站说恢复要 45~180 秒, 固定 30 秒会连续撞墙, 每次都多打一轮请求。
    /// </summary>
    private void EnterCommentRateLimitCooldown()
    {
        if (_closing) return;
        _commentCooldownSeconds = CommentWindow.NextRateLimitCooldown(_commentCooldownSeconds);
        _commentCooldownUntilUtc = DateTime.UtcNow.AddSeconds(_commentCooldownSeconds);
        ShowCommentCooldown();
    }

    /// <summary>成功加载(或失败原因不是限流)时清零冷却与退避档位。</summary>
    private void ClearCommentCooldown()
    {
        _commentCooldownSeconds = 0;
        _commentCooldownUntilUtc = default;
        _commentCooldownTimer?.Stop();
    }

    /// <summary>把"请求过于频繁 + 倒计时"显示出来, 并确保倒计时定时器在跑。</summary>
    private void ShowCommentCooldown()
    {
        if (_closing) return;
        if (!CommentCooldownActive(out var seconds)) return;

        CommentLoadingRing.Visibility = Visibility.Collapsed;
        CommentSkeleton.IsActive = false;
        // 列表还没加载成功时把排序入口收起(避免用户点来点去又触发请求);
        // 已经有旧列表时不动它, 只是提示暂时刷不了。
        if (!_commentsLoaded) UpdateCommentSortUi(visible: false);
        CommentHint.Text = $"请求过于频繁，{seconds} 秒后自动重试";
        StartCommentCooldownTimer();
    }

    private void StartCommentCooldownTimer()
    {
        if (_closing) return;
        if (_commentCooldownTimer == null)
        {
            _commentCooldownTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _commentCooldownTimer.Tick += (_, _) => OnCommentCooldownTick();
        }
        if (!_commentCooldownTimer.IsEnabled) _commentCooldownTimer.Start();
    }

    private void OnCommentCooldownTick()
    {
        if (_closing)
        {
            _commentCooldownTimer?.Stop();
            return;
        }

        if (CommentCooldownActive(out var seconds))
        {
            // 用户切到别的 tab 时不刷这句提示, 回来自会按剩余时间继续显示
            if (CommentsPanel != null && CommentsPanel.Visibility == Visibility.Visible)
                CommentHint.Text = $"请求过于频繁，{seconds} 秒后自动重试";
            return;
        }

        _commentCooldownTimer?.Stop();
        // 冷却结束: 还停在评论 tab、且没有加载成功过, 自动重试一次。
        // 再次被限流会走 EnterCommentRateLimitCooldown, 时长翻倍。
        if (!_commentsLoaded && !_commentLoadingMore && _aid > 0 &&
            CommentsPanel != null && CommentsPanel.Visibility == Visibility.Visible &&
            !IsCommentDetailOpen)
        {
            _ = LoadCommentsAsync(force: true);
        }
    }

    /// <summary>
    /// 同步排序入口的可见性与选中态。
    ///
    /// ★ 选中态只在这里写 Tag(与 ContentActionTabStyle 同一套约定: 字符串 "on"/"off")。
    ///   分散着改两个按钮的 Tag 必然出现"两边都亮"或"两边都不亮"。
    /// ★ sortOverride: 热门接口返回空、本次实际按时间拉了一次时传 2, 让高亮跟着真实顺序走;
    ///   不传就用用户记住的 _commentSort。
    /// </summary>
    private void UpdateCommentSortUi(bool visible, int? sortOverride = null)
    {
        var sort = sortOverride ?? _commentSort;
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        if (BtnCommentSortHot != null)
        {
            BtnCommentSortHot.Visibility = vis;
            BtnCommentSortHot.Tag = sort == 3 ? "on" : "off";
        }
        if (BtnCommentSortTime != null)
        {
            BtnCommentSortTime.Visibility = vis;
            BtnCommentSortTime.Tag = sort == 2 ? "on" : "off";
        }
    }

    private void OnCommentSortHotClick(object sender, RoutedEventArgs e) => SetCommentSort(3);

    private void OnCommentSortTimeClick(object sender, RoutedEventArgs e) => SetCommentSort(2);

}

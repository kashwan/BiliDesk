using System;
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

/// <summary>
/// ★ 2026-12-06 由 <c>PlayerWindow.Danmaku.cs</c> 拆出（纯移动、零逻辑改动）。本文件：当前视频的离线缓存（下载按钮）。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    // ------------------------------------------------------------ 缓存当前视频

    private void OnCacheClick(object sender, RoutedEventArgs e)
    {
        if (_closing || string.IsNullOrEmpty(_currentBvid)) return;
        // 与卡片右键"下载视频"同一条链路: 弹选择窗(清晰度 + 保存位置) → 后台下载。
        // ★ 下载是**一次性**动作(不像点赞可来回切), 所以这里等结果、成功后把按钮染成绿色
        //   并换成"已下载" —— 设计稿 v4 第 07 节把下载归为"拿走"这一组, 色相是绿。
        //   失败/取消不动按钮(保持中性), 有对话框自己的提示兜底。
        var bvid = _currentBvid;
        _ = DownloadFromPlayerAsync(bvid);
    }

    /// <summary>下载并收尾按钮状态(见 OnCacheClick)。</summary>
    private async Task DownloadFromPlayerAsync(string bvid)
    {
        try
        {
            // ★ 传当前实际清晰度做默认档、传当前 cid(播放器手里就有, 不用再查详情),
            //   这样用户"看着 1080P 点下载"时菜单里默认就是 1080P。
            // 传当前封面: 下载成功后写进 downloads.json, 离线缓存页据此显示封面。
            // ★ 分 P 列表也一并传入: 下载窗据此支持多选, 不必再查一次详情。
            var episodes = _pages
                .Where(page => page.Cid > 0)
                .Select(page => new DownloadEpisode
                {
                    Index = page.Page > 0 ? page.Page : _pages.IndexOf(page) + 1,
                    Cid = page.Cid,
                    Title = page.DisplayTitle,
                    DurationMs = page.DurationSec > 0 ? page.DurationSec * 1000L : 0
                })
                .ToList();
            var saved = await DownloadActions.ShowAndDownloadAsync(
                bvid, _currentCid, VideoTitleText.Text, _currentQn, this, _coverUrl,
                episodes.Count > 1 ? episodes : null, _currentCid);
            if (_closing) return;
            // 期间用户可能已经换片: 只给"还是当前这条"的按钮点绿
            if (saved.Count > 0 && string.Equals(bvid, _currentBvid, StringComparison.Ordinal))
                MarkCacheDownloaded();
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    /// <summary>
    /// 把下载按钮标成"已下载"(绿)。
    /// ★ 走 UpdateActionCounts 收口, 不在这里自己刷颜色 —— 否则"绿色"会有两个出口,
    ///   迟早出现"这里绿了那里又灰回去"。
    /// </summary>
    private void MarkCacheDownloaded()
    {
        _cacheDownloaded = true;
        UpdateActionCounts();
        if (BtnCache != null) BtnCache.ToolTip = "已下载";
    }

}

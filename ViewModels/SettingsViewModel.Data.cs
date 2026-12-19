using System;
using System.IO;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Views.Windows;

namespace BiliDesk.ViewModels;

/// <summary>设置页 ViewModel: 外观 + 账户 + 数据 + 关于</summary>
public partial class SettingsViewModel : ObservableObject
{
    /// <summary>
    /// 当前是否处于无痕模式（含仅本次）。设置页勾选 = 开启并保存为永久；取消 = 退出无痕。
    /// ★ 与「我的」页「我的收藏」标题行的无痕按钮读写同一个 IncognitoService 状态。
    /// </summary>
    public bool IncognitoEnabled
    {
        get => Svc.Incognito.IsActive;
        set
        {
            if (value == Svc.Incognito.IsActive) return;
            Svc.Incognito.SetEnabled(value, permanent: value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IncognitoHint));
        }
    }

    public string IncognitoHint => Svc.Incognito.IsActive
        ? (Svc.Incognito.IsPermanent
            ? "已开启（永久）· 搜索与观看记录不落盘，关闭后恢复"
            : "已开启（仅本次）· 搜索与观看记录不落盘，关闭后恢复")
        : "搜索不携带身份信息，不产生搜索/观看记录；点赞、收藏、评论等主动操作照常";

    /// <summary>进入设置页时刷新</summary>
    public void OnNavigated()
    {
        // 下载位置可能被外部改过(设置页长期缓存着, 不会重建 ViewModel), 进来先同步一次路径。
        RefreshCacheLocation();
        // 软件缩放的草稿同理: 进来先与已生效值对齐, 免得滑杆停在旧草稿上(见 UiScaleDraft)。
        SyncUiScaleDraft();
        // 两块内部缓存的占用也重新量一次: 播放过程中会新增封面/短视频合流缓存,
        // 而这个 ViewModel 是长期存活的, 只在构造时量一次的话隔天再看就是旧数字。
        UpdateCacheSizeText();
        UpdateVideoCacheSizeText();
        _ = RefreshUserAsync();
        // 快捷键 Tab: 若已经建过列表, 进来时同步一次(覆盖项可能被手改配置或未来别的入口改过)
        if (_shortcutGroupsBuilt) RefreshShortcutRows();
        // 冻结统计与崩溃转储状态都会随运行变化, 进来时同步一次
        OnPropertyChanged(nameof(FreezeStatsText));
        OnPropertyChanged(nameof(CrashDumpHint));
    }

    private void UpdateVideoCacheSizeText()
    {
        VideoCacheSizeText = "计算中…";
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            var (count, bytes) = ShortVideoCache.GetStats();
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                VideoCacheSizeText = count == 0
                    ? "尚无缓存(只对 1 分钟 / 8MB 以内的视频做本地合流)"
                    : $"{count} 个视频 · 共 {FormatBytes(bytes)}");
        });
    }

    private void UpdateCacheSizeText()
    {
        // 缓存目录可能有数千个文件, 枚举大小必须在后台线程做,
        // 否则 UI 线程同步遍历会冻结界面("清缓存卡死"的根因)
        CacheSizeText = "计算中…";
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            var bytes = CoverLoader.GetDiskCacheSize();
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                CacheSizeText = FormatBytes(bytes));
        });
    }

    private static string FormatBytes(long bytes) => ByteSize.Format(bytes);

    public async System.Threading.Tasks.Task RefreshUserAsync()
    {
        IsLoggedIn = Svc.Session.HasLogin;
        if (!IsLoggedIn)
        {
            UserName = "";
            UserFace = "";
            UserLevel = 0;
            UserCoins = 0;
            return;
        }

        var (_, _, user) = await Svc.Api.GetUserStateAsync();
        if (user is { IsLogin: true })
        {
            UserName = user.Name;
            UserFace = user.Face;
            UserLevel = user.Level;
            UserCoins = user.Coins;
        }
        else
        {
            UserName = "(登录状态可能已过期)";
        }
    }

    /// <summary>退出登录: 清除会话 + 清除 WebView2 中的 Cookie</summary>
    private async System.Threading.Tasks.Task LogoutAsync()
    {
        if (!ConfirmDialog.Show(
                "退出登录后需要重新扫码才能登录, 确定退出吗?",
                "退出登录", "退出登录"))
            return;

        Svc.Session.Clear();
        try
        {
            // ★ 2026-11-07 P4: 临时建一个隐藏 WebView2 去清 Profile 里的 Cookie, 用完 Dispose
            //   (不再依赖主窗口里那个常驻的 1×1 控件 —— 它已经删掉了)。
            await Svc.WebView2.WithHiddenAsync(wv => Svc.WebView2.ClearProfileCookiesAsync(wv));
        }
        catch
        {
            // 清理失败不影响本地退出
        }
        await RefreshUserAsync();
    }
}

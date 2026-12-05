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
    /// <summary>启动后自动检查更新(默认关; 关闭时仍可用下面的「检查更新」按钮手动查)</summary>
    public bool AutoCheckUpdate
    {
        get => Svc.Settings.AutoCheckUpdate;
        set
        {
            if (value == Svc.Settings.AutoCheckUpdate) return;
            Svc.Settings.SetAutoCheckUpdate(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoCheckUpdateHint));
        }
    }

    public string AutoCheckUpdateHint => Svc.Settings.AutoCheckUpdate
        ? "启动后在后台检查一次, 有新版本或网络异常时弹窗提醒(网络异常每天最多提示一次)"
        : "已关闭, 仍可随时点「检查更新」手动检查";

    public string[] UpdateMirrorOptions { get; } = { "gh-proxy", "自定义" };

    /// <summary>使用更新镜像(关闭 = 直连 GitHub)</summary>
    public bool UseUpdateMirror
    {
        get => Svc.Settings.UpdateMirrorEnabled;
        set
        {
            if (value == Svc.Settings.UpdateMirrorEnabled) return;
            Svc.Settings.SetUpdateMirror(value, Svc.Settings.UpdateMirrorPreset, Svc.Settings.UpdateMirrorCustom);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCustomUpdateMirror));
            OnPropertyChanged(nameof(UpdateMirrorHint));
        }
    }

    /// <summary>镜像预设(gh-proxy / 自定义)</summary>
    public string UpdateMirrorPreset
    {
        get => Svc.Settings.UpdateMirrorPreset;
        set
        {
            var next = value is "gh-proxy" or "自定义" ? value : "gh-proxy";
            if (next == Svc.Settings.UpdateMirrorPreset) return;
            Svc.Settings.SetUpdateMirror(Svc.Settings.UpdateMirrorEnabled, next, Svc.Settings.UpdateMirrorCustom);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCustomUpdateMirror));
            OnPropertyChanged(nameof(UpdateMirrorHint));
        }
    }

    public bool IsCustomUpdateMirror => Svc.Settings.UpdateMirrorEnabled && Svc.Settings.UpdateMirrorPreset == "自定义";

    /// <summary>自定义镜像地址(前缀或含 {url} 的模板); 仅预设=自定义且开关打开时生效</summary>
    public string UpdateMirrorCustom
    {
        get => Svc.Settings.UpdateMirrorCustom;
        set
        {
            var next = (value ?? "").Trim();
            if (next == Svc.Settings.UpdateMirrorCustom) return;
            Svc.Settings.SetUpdateMirror(Svc.Settings.UpdateMirrorEnabled, Svc.Settings.UpdateMirrorPreset, next);
            OnPropertyChanged();
            OnPropertyChanged(nameof(UpdateMirrorHint));
        }
    }

    public string UpdateMirrorHint => !Svc.Settings.UpdateMirrorEnabled
        ? "未开启，直连 GitHub"
        : string.IsNullOrEmpty(Svc.Settings.UpdateMirror)
            ? "地址为空或无效，直连 GitHub"
            : $"当前走镜像：{Svc.Settings.UpdateMirror}";

    /// <summary>最近一次检查的结果(手动检查的反馈就落在这里, 让用户确认按钮点下去有反应)</summary>
    private string _updateStatusText = "";
    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => SetProperty(ref _updateStatusText, value);
    }

    /// <summary>防抖: 手动检查进行中再点按钮直接忽略, 避免连点弹两个窗</summary>
    private bool _checkingUpdate;

    public ICommand CheckUpdateCommand { get; }

    /// <summary>
    /// 手动检查更新。与新版弹窗共用 UpdatePromptWindow —— 但手动检查时用户是主动来的,
    /// 「跳过此版本」没有意义, 那个按钮会被隐藏。
    /// </summary>
    private async System.Threading.Tasks.Task CheckUpdateAsync()
    {
        if (_checkingUpdate) return;
        _checkingUpdate = true;
        UpdateStatusText = "正在检查更新…";
        try
        {
            var info = await UpdateChecker.CheckAsync();
            if (info == null)
            {
                UpdateStatusText = $"已是最新版本 v{App.AppVersion}";
                Svc.Toast.Show("已是最新版本");
                return;
            }

            UpdateStatusText = $"发现新版本 v{info.Version}";
            var owner = System.Windows.Application.Current.MainWindow;
            var win = new Views.Windows.UpdatePromptWindow(info)
            {
                Owner = owner,
                WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner
            };
            win.AllowSkip = false;
            win.ShowDialog();
        }
        catch (UpdateCheckException ex)
        {
            // 失败原因已经分好类了(VPN/超时/限流…), 直接给用户看具体的那一句,
            // 不再笼统地说"检查更新失败"。
            UpdateStatusText = ex.UserMessage;
            App.ReportError(ex);
            Svc.Toast.Show(ex.UserMessage);
        }
        catch (Exception ex)
        {
            UpdateStatusText = "检查失败, 请稍后再试";
            // catch 不静默是本项目的硬规矩: 记日志但不打断用户
            App.ReportError(ex);
            Svc.Toast.Show("检查更新失败, 请检查网络后重试");
        }
        finally
        {
            _checkingUpdate = false;
        }
    }
}

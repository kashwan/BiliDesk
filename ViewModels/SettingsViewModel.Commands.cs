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
    public ICommand ThemeSystemCommand { get; }
    public ICommand ThemeLightCommand { get; }
    public ICommand ThemeDarkCommand { get; }

    /// <summary>
    /// 「添加账号」(多账号): 打开登录窗口的"添加"模式。
    /// ★ 真正的账号切换列表在「我的」页(那里有头像与昵称), 这里只给一个"加一个账号"的入口 ——
    ///   设置页这一格本来就窄, 塞一整个列表会把卡片撑爆。
    /// </summary>
    public ICommand SwitchAccountCommand { get; }

    public ICommand LoginCommand { get; }
    public ICommand LogoutCommand { get; }
    public ICommand ClearCacheCommand { get; }
    public ICommand ClearVideoCacheCommand { get; }
    /// <summary>改缓存位置(弹系统选目录对话框)</summary>
    public ICommand ChangeCacheLocationCommand { get; }
    /// <summary>缓存位置恢复默认</summary>
    public ICommand ResetCacheLocationCommand { get; }
    /// <summary>在资源管理器里打开缓存目录</summary>
    public ICommand OpenCacheLocationCommand { get; }

    /// <summary>
    /// 保留"恢复默认"命令的强类型引用。
    /// ★ 它的可用性取决于当前是不是自定义位置(见 RefreshCacheLocation) ——
    ///   WPF 的 ICommand 不会自己重新询问 CanExecute, 必须在状态变化时显式喊一声
    ///   (只声明 canExecute 而不 RaiseCanExecuteChanged 的典型症状: 按钮该亮/该灰时不动)。
    /// </summary>
    private RelayCommand? _resetCacheLocationCommand;
    public ICommand ShowDisclaimerCommand { get; }

    /// <summary>关于页显示的真实地址(绑在副标题上, 让用户点之前就知道会去哪)。
    /// ★ 必须是**实例属性**: WPF 绑定按实例属性描述符查找, static 属性绑不上。</summary>
    public string GitHubRepoUrl => UpdateChecker.RepoPageUrl;
    public string FeedbackUrl => UpdateChecker.IssuesPageUrl;

    /// <summary>打开 GitHub 仓库。2026-11-17 用户要求: 原来的「作者 B 站主页」栏
    /// 改成开源仓库地址 + 反馈入口, 统一走**内置浏览器**(与正文链接同一入口,
    /// 共用 WebView2 Profile, 不用切到系统浏览器)。</summary>
    public ICommand OpenRepoCommand { get; }
    /// <summary>打开 GitHub Issues(反馈入口)。</summary>
    public ICommand OpenFeedbackCommand { get; }

    // ----------------- 问题诊断(2026-11-28 新增) -----------------

    /// <summary>是否开启崩溃转储(见 <see cref="CrashDumpService"/>)。</summary>
    public bool CrashDumpEnabled
    {
        get => Svc.Settings.CrashDumpEnabled;
        set
        {
            if (value == Svc.Settings.CrashDumpEnabled) return;
            var ok = Svc.Settings.SetCrashDumpEnabled(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(CrashDumpHint));
            // ★ 能力没落地必须告诉用户 —— 否则界面显示"已开启"、崩了却没有转储。
            if (!ok)
                Svc.Toast.Show(value
                    ? "崩溃转储没能开启(转储目录不可写), 详情已记入日志"
                    : "崩溃转储没能关闭, 详情已记入日志");
            else if (value && !CrashDumpService.IsRuntimeDumpActive)
                // createdump 的环境变量只能在进程启动前给, 当前进程开了也要下次启动才生效。
                Svc.Toast.Show("崩溃转储已开启, 重启 BiliDesk 后生效");
        }
    }

    /// <summary>崩溃转储那一行的说明。写清楚"什么时候开、开了会发生什么"。</summary>
    public string CrashDumpHint
    {
        get
        {
            if (!CrashDumpEnabled)
                return "已关闭(默认关闭)。开启后由 .NET 运行时的 createdump 在崩溃时落盘, " +
                       "能定位原生层崩溃(这类崩溃不会留下托管栈)";
            var dir = CrashDumpService.CurrentDumpDirectory() ?? CrashDumpService.DefaultDumpDirectory;
            var count = CrashDumpService.ListDumpFiles(dir).Length;
            var active = CrashDumpService.IsRuntimeDumpActive ? "本进程已生效" : "重启后生效";
            return $"已开启（{active}）。转储文件保存在 {dir}(当前 {count} 个); 崩溃后导出报告时会一并打包";
        }
    }

    /// <summary>导出诊断报告(zip)。</summary>
    public ICommand ExportDiagnosticReportCommand { get; }

    /// <summary>在资源管理器里打开报告所在目录。</summary>
    public ICommand OpenReportFolderCommand { get; }

    /// <summary>
    /// 最近一次导出的报告路径(空 = 还没导过)。
    /// ★ 只给「打开目录」用: 没导过时它落到下载目录, 导过之后落到报告所在的目录 ——
    ///   用户点完"导出"紧接着去"打开目录", 期望看到的就是刚生成的那个文件。
    /// </summary>
    private string _lastReportPath = "";

    /// <summary>导出诊断报告的说明文字。</summary>
    public string ExportReportHint =>
        "把运行日志、播放诊断、崩溃记录和系统信息打包成一个 zip, 存到「下载」文件夹。" +
        "反馈问题时把这个文件一起发出来, 定位会快很多(不含登录凭据与个人信息)";

    /// <summary>
    /// 本次运行的"界面卡住"统计。
    ///
    /// ★ 为什么把它显示给用户看: 用户报"卡住了"时, 最难的是分不清"真卡了"还是"我以为卡了"。
    ///   看门狗是**客观**测出来的(从另一个线程问 UI 线程), 显示出来用户就能自己确认 ——
    ///   顺便也让人知道"这功能一直在跑, 卡了会被记下来"。
    /// </summary>
    public string FreezeStatsText
    {
        get
        {
            var watchdog = Svc.FreezeWatchdog;
            if (watchdog == null) return "界面卡住检测: 未启动";
            var count = watchdog.FreezeCount;
            return count == 0
                ? "界面卡住检测: 本次运行未检测到卡住"
                : $"界面卡住检测: 本次运行检测到 {count} 次卡住(最近一次: {watchdog.LastFreezeSummary})";
        }
    }

    /// <summary>
    /// 导出诊断报告。
    ///
    /// ★ 打包要读几个日志文件 + 事件日志, 都是磁盘 IO ⇒ 放后台线程,
    ///   免得点了按钮界面卡住(日志动辄几百 KB, 事件日志还要解码)。
    /// ★ 导出完**在资源管理器里选中那个文件** —— 用户下一步就是把它发出去,
    ///   直接把文件摆在他眼前比只弹一句"导出成功"有用得多。
    /// </summary>
    private async Task ExportDiagnosticReportAsync()
    {
        try
        {
            var path = await System.Threading.Tasks.Task.Run(() =>
                DiagnosticReportService.Export());
            _lastReportPath = path;
            Svc.Toast.Show("诊断报告已导出: " + path);
            RevealInExplorer(path);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            Svc.Toast.Show("导出诊断报告失败: " + ex.Message);
        }
    }

    /// <summary>在资源管理器里选中文件(失败就退化成打开所在目录)。</summary>
    private static void RevealInExplorer(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe")
            {
                Arguments = "/select,\"" + path + "\"",
                UseShellExecute = true
            });
        }
        catch
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Path.GetDirectoryName(path) ?? AppPaths.DownloadDir)
                {
                    UseShellExecute = true
                });
            }
            catch { /* 打开不了就算了, 路径已经显示给用户了 */ }
        }
    }

    /// <summary>打开上次导出的报告所在目录。</summary>
    private void OpenReportFolder()
    {
        try
        {
            var dir = string.IsNullOrEmpty(_lastReportPath)
                ? AppPaths.DownloadDir
                : Path.GetDirectoryName(_lastReportPath) ?? AppPaths.DownloadDir;
            System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("打开目录失败: " + ex.Message);
        }
    }
}

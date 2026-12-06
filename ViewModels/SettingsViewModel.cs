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
    private bool _isLoggedIn;
    private string _userName = "";
    private string _userFace = "";
    private int _userLevel;
    private double _userCoins;
    private string _cacheSizeText = "计算中…";
    private string _videoCacheSizeText = "计算中…";

    public bool IsLoggedIn
    {
        get => _isLoggedIn;
        private set
        {
            if (!SetProperty(ref _isLoggedIn, value)) return;
            // 免登录 1080P 的副标题跟着登录态走(见 NoLogin1080PHint) ——
            // 登录/退出后不刷它, 用户会看到"已登录"却还写着"未登录也能看 1080P"。
            OnPropertyChanged(nameof(NoLogin1080PHint));
        }
    }
    public string UserName { get => _userName; private set => SetProperty(ref _userName, value); }
    public string UserFace { get => _userFace; private set => SetProperty(ref _userFace, value); }
    public int UserLevel { get => _userLevel; private set => SetProperty(ref _userLevel, value); }
    public double UserCoins { get => _userCoins; private set => SetProperty(ref _userCoins, value); }
    public string CacheSizeText { get => _cacheSizeText; private set => SetProperty(ref _cacheSizeText, value); }

    /// <summary>短视频下载缓存(1080P 本地合流的产物)的占用</summary>
    public string VideoCacheSizeText
    {
        get => _videoCacheSizeText;
        private set => SetProperty(ref _videoCacheSizeText, value);
    }

    /// <summary>
    /// 自动清理规则。直接读 ShortVideoCache 里的常量拼出来 ——
    /// 界面上写的规则必须和 Prune 真正在用的阈值是同一个数, 否则就是骗用户。
    /// </summary>
    public string VideoCacheHint =>
        $"位置: {ShortVideoCache.Dir}\n" +
        $"自动清理: 超 {ShortVideoCache.MaxAge.TotalDays:0} 天 / {ShortVideoCache.MaxFiles} 个 / " +
        $"{FormatBytes(ShortVideoCache.MaxTotalBytes)} 时按最久没播放过的先删 (启动时也会清一次)";

    /// <summary>
    /// 封面图片缓存的自动清理规则。与 <see cref="VideoCacheHint"/> 同款: 直接读
    /// <see cref="CoverCachePrune"/> 里的常量, 界面上写的必须和真在跑的是同一个数。
    /// </summary>
    public string CoverCacheHint =>
        $"位置: {AppPaths.CacheDir}\n" +
        $"自动清理: 超 {CoverCachePrune.MaxAge.TotalDays:0} 天 / {CoverCachePrune.MaxFiles} 个 / " +
        $"{FormatBytes(CoverCachePrune.MaxTotalBytes)} 时按最久未使用的先删 (启动时也会清一次)";

    // ------------------------------------------------------------ 下载/缓存位置

    /// <summary>
    /// 当前**实际生效**的下载位置(下载的视频 / 图片另存为都存这里)。
    /// ★ 读 AppPaths.DownloadDir 而不是 Svc.Settings.DownloadDir: 设置里存的是"用户填了什么",
    ///   而这里要显示的是"真的落在哪" —— 用户填了非法路径(比如拔掉的移动盘)时两者会不同,
    ///   显示实际值才能让他看出"我那个填错了/盘没插"。
    /// ★ 界面上叫"缓存位置"是沿用用户的说法(离线缓存页也是这个说法), 实际语义是下载目录。
    /// </summary>
    public string CacheLocation => AppPaths.DownloadDir;

    /// <summary>下载位置那一行的说明: 是否用了自定义位置</summary>
    public string CacheLocationHint => string.Equals(
        AppPaths.DownloadDir, AppPaths.DefaultDownloadDir, StringComparison.OrdinalIgnoreCase)
        ? "默认位置(系统「下载」文件夹)。可改到其它盘, 只影响以后下载的视频"
        : "自定义位置; 下载的视频与另存的图片都会存到这里";

    /// <summary>当前是否用的是自定义位置(决定"恢复默认"按钮是否可点)</summary>
    public bool IsCustomCacheLocation => !string.Equals(
        AppPaths.DownloadDir, AppPaths.DefaultDownloadDir, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 弹窗让用户选下载目录。
    ///
    /// ★ 用 .NET 8 自带的 <see cref="Microsoft.Win32.OpenFolderDialog"/>: 它就是系统原生的
    ///   选文件夹对话框(与 Windows 设置里选目录同款), 不需要引 WinForms 的 FolderBrowserDialog
    ///   (那是另一套老界面), 也不用自己 P/Invoke。
    /// ★ 已下载的视频**不会被搬走**: 那是用户的成品文件。改了位置只影响以后的新下载。
    /// </summary>
    private void PickCacheLocation()
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择下载位置",
                // 打开时就落在当前下载目录上, 用户不用自己一路点过去
                InitialDirectory = AppPaths.DownloadDir,
                Multiselect = false
            };
            if (dialog.ShowDialog() != true) return;

            var effective = Svc.Settings.SetDownloadDir(dialog.FolderName);
            RefreshCacheLocation();
            Svc.Toast.Show($"下载位置已改为 {effective}");
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("选择下载位置失败: " + ex.Message);
        }
    }

    /// <summary>把下载位置恢复成默认的系统「下载」文件夹</summary>
    private void ResetCacheLocation()
    {
        var effective = Svc.Settings.SetDownloadDir(null);
        RefreshCacheLocation();
        Svc.Toast.Show($"下载位置已恢复默认: {effective}");
    }

    /// <summary>在资源管理器里打开下载目录</summary>
    private void OpenCacheLocation()
    {
        try
        {
            var dir = AppPaths.DownloadDir;
            System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("打开下载目录失败: " + ex.Message);
        }
    }

    /// <summary>关于页外链(仓库 / Issues)走设置里的打开方式(默认内置浏览器, 也可改成系统浏览器)。
    /// LinkLauncher 已做同地址去重, 这里只需要把"没开起来"的情况反馈给用户。</summary>
    private static void OpenAboutLink(string url)
    {
        try
        {
            LinkLauncher.OpenInBrowser(url);
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("打开链接失败: " + ex.Message);
        }
    }

    /// <summary>下载位置变化后, 重算这一行的绑定(内部缓存占用不受影响, 不必重量)</summary>
    private void RefreshCacheLocation()
    {
        OnPropertyChanged(nameof(CacheLocation));
        OnPropertyChanged(nameof(CacheLocationHint));
        OnPropertyChanged(nameof(IsCustomCacheLocation));
        // "恢复默认"的可用性跟着 IsCustomCacheLocation 变 —— 命令不会自己重查, 必须显式喊
        _resetCacheLocationCommand?.RaiseCanExecuteChanged();
    }
    /// <summary>
    /// 「关于」卡片里软件名下面那一行的副标题: 只写技术栈。
    /// 不在这里重复版本号 —— 卡片下方本来就有独立的「版本号」一栏,
    /// 两处都写版本会显得啰嗦, 而且改版本时要同步的地方多一处。
    /// </summary>
    public string RuntimeInfo => ".NET 10 / WPF";

    /// <summary>「关于 → 版本号」一栏右侧显示的版本(与 App.AppVersion 单一来源, 别在这里写死)</summary>
    public string VersionNumber => "v" + App.AppVersion;

    // ----------------- 顶部 Tab(2026-10-03 重做) -----------------

    private int _tabIndex;

    /// <summary>当前选中 Tab 的序号(0=通用 1=播放 2=快捷键 3=数据管理 4=关于)。
    /// 页面用它切内容; 五个 bool 属性是给 XAML 胶囊 Tab 双向绑定的投影。</summary>
    public int TabIndex
    {
        get => _tabIndex;
        set
        {
            if (!SetProperty(ref _tabIndex, value)) return;
            OnPropertyChanged(nameof(IsGeneralTab));
            OnPropertyChanged(nameof(IsPlaybackTab));
            OnPropertyChanged(nameof(IsShortcutTab));
            OnPropertyChanged(nameof(IsDataTab));
            OnPropertyChanged(nameof(IsAboutTab));
        }
    }

    /// <summary>
    /// Tab 投影。★ **只写 true**: RadioButton 组里的一个被勾上时, WPF 会先把**上一个**
    /// Radio 的 IsChecked 置 false —— TwoWay 绑定把 false 也写进来, 如果无条件执行
    /// TabIndex = 0, 刚切到的 Tab 会被立刻盖回去, 表现就是"五个 Tab 都点不动"。
    /// false 只来自"取消勾选", 目标 Tab 自己的 true 会跟着来, 忽略即可。
    /// </summary>
    public bool IsGeneralTab  { get => TabIndex == 0; set { if (value) TabIndex = 0; } }
    public bool IsPlaybackTab { get => TabIndex == 1; set { if (value) TabIndex = 1; } }
    public bool IsShortcutTab { get => TabIndex == 2; set { if (value) TabIndex = 2; } }
    public bool IsDataTab     { get => TabIndex == 3; set { if (value) TabIndex = 3; } }
    public bool IsAboutTab    { get => TabIndex == 4; set { if (value) TabIndex = 4; } }

    // ----------------- 设置项搜索(2026-11-28) -----------------
    //
    // 用户要求"设置页增加搜索功能, 按钮放在胶囊的右边默认收缩态"。
    // 形态与收藏页/历史页的吸顶搜索完全一致(Views/Controls/TabSearchBox),
    // 这里只管**搜什么、命中哪些**; "切 Tab + 滚到那一行 + 高亮"是页面的活
    // (它才拿得到可视树, 见 SettingsPage.OnLocateRequested)。
    //
    // ★ 索引在 Models/SettingsSearchCatalog 里: 纯静态、无网络, 52 条行 + 快捷键目录投影。
    //   每次输入遍历一遍即可, 不需要防抖 —— 也不该防抖: 本地几十条, 延迟只会让人觉得卡。

    private string _searchText = "";
    private readonly System.Collections.ObjectModel.ObservableCollection<SettingsSearchEntry> _searchHits = new();

    /// <summary>搜索框里的关键词(双向绑到 TabSearchBox)。</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? "")) return;
            RebuildSearchHits();
        }
    }

    /// <summary>当前命中的设置项(右上角悬浮卡片的列表源)</summary>
    public System.Collections.ObjectModel.ObservableCollection<SettingsSearchEntry> SearchHits => _searchHits;

    /// <summary>有没有关键词(决定结果卡片显不显示)</summary>
    public bool HasSearch => SearchText.Trim().Length > 0;

    /// <summary>关键词有没有命中任何设置项</summary>
    public bool HasSearchHits => _searchHits.Count > 0;

    /// <summary>有词但零命中: 结果卡片里显示一句提示, 而不是整块消失(用户会以为没响应)</summary>
    public bool ShowSearchEmpty => HasSearch && _searchHits.Count == 0;

    /// <summary>结果卡片的标题行(只在有命中时显示)</summary>
    public string SearchSummaryText => $"找到 {_searchHits.Count} 项设置";

    /// <summary>点结果卡片里的一行</summary>
    public ICommand ActivateSearchHitCommand { get; }

    /// <summary>
    /// 请求页面把某条设置项滚到视野里并高亮。
    /// ★ 走事件而不是让 VM 直接碰可视树: VM 在设置页长期缓存、且完全没有 UI 引用;
    ///   页面在 OnLoaded 里订阅(见 SettingsPage)。
    /// </summary>
    public event Action<SettingsSearchEntry>? LocateRequested;

    private void RebuildSearchHits()
    {
        _searchHits.Clear();
        foreach (var hit in SettingsSearchCatalog.Search(_searchText))
            _searchHits.Add(hit);

        OnPropertyChanged(nameof(HasSearch));
        OnPropertyChanged(nameof(HasSearchHits));
        OnPropertyChanged(nameof(ShowSearchEmpty));
        OnPropertyChanged(nameof(SearchSummaryText));
    }

    /// <summary>
    /// 跳到一条命中项: 先清空关键词(结果卡片随之收起、搜索框收回圆), 再切 Tab 并请求定位。
    /// ★ 必须**先**清空: 否则结果卡片会盖在刚跳过去的那一行上, 用户看不到高亮。
    /// ★ 清空后 TabSearchBox 不会自己收回(它只在失焦/Esc/点外面时收), 由页面补一次
    ///   CollapseIfEmpty。
    /// </summary>
    public void ActivateSearchHit(SettingsSearchEntry? hit)
    {
        if (hit == null) return;
        SearchText = "";
        TabIndex = hit.TabIndex;
        LocateRequested?.Invoke(hit);
    }

    /// <summary>回车 = 跳到第一条命中项(没有命中就什么都不做, 让事件继续往下走)。</summary>
    public bool ActivateFirstSearchHit()
    {
        if (_searchHits.Count == 0) return false;
        ActivateSearchHit(_searchHits[0]);
        return true;
    }

    // ----------------- 主题色 -----------------


    // ---------------- 快捷键自定义(2026-11-28) ----------------
    //
    // 目录(哪些操作、默认键、分组、说明)全部来自 Models/ShortcutCatalog, 这里只负责把它
    // 投影成设置页可绑定的分组列表。改绑/校验/落盘/重建映射都在 Services/ShortcutService 里;
    // 本 VM 的职责是"改完之后把每一行的显示都刷新一遍" —— 否则让出默认键的那一行会停在旧值。

    private readonly System.Collections.ObjectModel.ObservableCollection<ShortcutGroupViewModel> _shortcutGroups = new();
    private bool _shortcutGroupsBuilt;
    private RelayCommand? _resetAllShortcutsCommand;


    // ---------------- 软件缩放(2026-10-06; 2026-11-29 改拖动提交模型) ----------------
    //
    // ★ 与"系统 DPI 缩放"是两件事: 那个由 Windows 管、作用于所有程序; 这个是本程序自己缩界面。
    // ★★ 播放器的缩放范围: **只有右侧信息栏(含评论区)跟着缩, 视频画面与顶栏保持原尺寸**。
    //    不能连视频区一起缩 —— LibVLCSharp.WPF 3.8.0 把控制栏/弹幕层放在一棵独立浮层窗口里,
    //    那层按局部坐标定尺寸、不认祖先缩放, 实测会与视频区错开 195×186px(整窗缩放实测数据见
    //    .probes/bd-probe-uiscale-player)。说明文案要把这条讲清楚, 否则用户会以为"视频没缩放"是 bug。
    //
    // ★★★ 为什么滑杆绑的是"草稿值"而不是 UiScalePercent(2026-11-29 修"拖动时精度难控"):
    //   软件缩放作用于**整窗内容(含设置页自身)**。旧写法每改一档就 SetUiScalePercent → ApplyAll,
    //   整页重排、滑杆随缩放不断长大/位移, 鼠标下的滑块一路跑开, 根本没法微调到某个百分比。
    //   现在: 拖动只更新 <see cref="UiScaleDraft"/> 与说明文字, **不碰布局**; 松手(DragCompleted)、
    //   点轨道、键盘方向键时由 <see cref="CommitUiScaleDrag"/> 一次性提交并落盘。
    //   提交判定走 <see cref="Helpers.UiScale.NeedsApply"/>: 与已生效值相同就 no-op, 不 Save 不重排。


    // ----------------- 检查更新 -----------------


    // ----------------- 弹幕设置(全局) -----------------



    public SettingsViewModel()
    {
        using var operation = DiagnosticsState.BeginUiOperation("SettingsViewModel 构造");
        ThemeSystemCommand = new RelayCommand(() => ThemeMode = AppTheme.System);
        ThemeLightCommand = new RelayCommand(() => ThemeMode = AppTheme.Light);
        ThemeDarkCommand = new RelayCommand(() => ThemeMode = AppTheme.Dark);

        // 恢复默认 = 落回空串(存"没自定义过", 而不是存 "#FB7299" —— 这样默认色以后调了会跟着变)
        ResetAccentCommand = new RelayCommand(() => AccentColor = "");

        // 设置项搜索(2026-11-28): 结果卡片里每一行带自己的 entry 当 CommandParameter
        ActivateSearchHitCommand = new RelayCommand(
            p => ActivateSearchHit(p as SettingsSearchEntry));

        // 界面字体(2026-11-14): 导入文件 / 恢复默认。下拉选择走 FontSelected(TwoWay)。
        ImportFontCommand = new RelayCommand(ImportFont);
        _resetFontCommand = new RelayCommand(ResetFont,
            // 已经是默认字体时按钮置灰(与"缓存位置恢复默认"同款)
            canExecute: () => !IsDefaultFont);
        ResetFontCommand = _resetFontCommand;

        CheckUpdateCommand = new AsyncRelayCommand(CheckUpdateAsync);

        // 只读查看免责声明。和首次启动那个弹窗是**同一个窗口 + 同一份正文**:
        // 用户事后能翻到的, 就是他当初点"同意"时看到的那一份。
        ShowDisclaimerCommand = new RelayCommand(() =>
        {
            var owner = System.Windows.Application.Current.MainWindow;
            var win = new Views.Windows.DisclaimerWindow(viewer: true)
            {
                Owner = owner,
                WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner
            };
            win.ShowDialog();
        });

        LoginCommand = new RelayCommand(() =>
        {
            var owner = System.Windows.Application.Current.MainWindow;
            var win = new Views.LoginWindow
            {
                Owner = owner,
                WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner
            };
            win.ShowDialog();
        });

        LogoutCommand = new AsyncRelayCommand(LogoutAsync);

        // GitHub 仓库 / 问题反馈(设置页「关于」Tab, 2026-11-17 取代原作者主页入口)
        OpenRepoCommand = new RelayCommand(() => OpenAboutLink(UpdateChecker.RepoPageUrl));
        OpenFeedbackCommand = new RelayCommand(() => OpenAboutLink(UpdateChecker.IssuesPageUrl));

        // 问题诊断(2026-11-28 新增): 一键导出诊断报告 + 打开报告所在目录
        ExportDiagnosticReportCommand = new AsyncRelayCommand(ExportDiagnosticReportAsync);
        OpenReportFolderCommand = new RelayCommand(OpenReportFolder);

        // 立即收进托盘(按钮点一下就能验证"关闭到托盘"是什么效果, 不用真的去点关闭键)
        MinimizeToTrayCommand = new RelayCommand(() => TrayService.Instance.MinimizeToTray());

        // 快捷键: 全部恢复默认(没有覆盖项时按钮置灰)
        _resetAllShortcutsCommand = new RelayCommand(
            ResetAllShortcuts,
            canExecute: () => Svc.Settings.Shortcuts.Count > 0);
        ResetAllShortcutsCommand = _resetAllShortcutsCommand;

        // 原来这里还有"清空本机观看历史" —— 本机历史已整体移除(历史统一走云端), 一并删掉。

        ClearCacheCommand = new AsyncRelayCommand(async () =>
        {
            var freed = await System.Threading.Tasks.Task.Run(() => CoverLoader.ClearDiskCache());
            UpdateCacheSizeText();
            Svc.Toast.Show($"图片缓存已清理, 释放 {FormatBytes(freed)}");
        });

        // 清短视频缓存。删文件要遍历目录, 同样放后台线程 ——
        // 虽然一般只有几十个文件, 但万一用户缓存了几百个, 同步删会在 UI 线程上卡出白屏。
        //
        // 清完把"正在播的那个视频"也一并忘掉是不必要的: 播放器手里握的是文件句柄,
        // 正在播的文件删不掉(Windows 会拦), 所以不会把播放中的视频从脚底下抽走。
        ClearVideoCacheCommand = new AsyncRelayCommand(async () =>
        {
            var freed = await System.Threading.Tasks.Task.Run(() => ShortVideoCache.ClearAll());
            UpdateVideoCacheSizeText();
            Svc.Toast.Show(freed > 0
                ? $"短视频缓存已清理, 释放 {FormatBytes(freed)}"
                : "没有可清理的短视频缓存");
        });

        // 下载位置: 改 / 恢复默认 / 打开目录。三个都只做很小的事 ——
        // 真正的写入在 SettingsStore.SetDownloadDir 里(它会过 AppPaths 的校验)。
        // ★ 不搬文件: 已下载的视频是用户成品, 不该被程序自动挪走。
        ChangeCacheLocationCommand = new RelayCommand(PickCacheLocation);
        _resetCacheLocationCommand = new RelayCommand(ResetCacheLocation,
            // 已经是默认位置时按钮置灰: 点了没有任何效果, 留着反而让人怀疑"点了没反应"
            canExecute: () => IsCustomCacheLocation);
        ResetCacheLocationCommand = _resetCacheLocationCommand;
        OpenCacheLocationCommand = new RelayCommand(OpenCacheLocation);

        SessionManager.Instance.Changed += () => _ = RefreshUserAsync();

        // ★ 缓存位置变化也可能来自别处(将来别的入口/多窗口), 统一在这里跟一次 ——
        //   只靠"点了按钮自己刷", 换个入口就会看到界面上的路径是旧的。
        Svc.Settings.DownloadDirChanged += RefreshCacheLocation;
        _ = RefreshUserAsync();
        UpdateCacheSizeText();
        UpdateVideoCacheSizeText();
        BuildSponsorCategoryOptions();
    }

}

/// <summary>
/// 设置页里"跳过赞助片段"的一个类别勾选项。
///
/// 单独做一个 ViewModel 项(而不是直接在 XAML 里绑字符串集合的 CheckBox):
/// 勾选状态要能回写、还要触发"重新拼 category 串 + 落盘 + 刷新说明文字",
/// 这三件事需要一个带变更通知的对象来承载。
/// </summary>
public sealed class SponsorCategoryOption : ObservableObject
{
    private readonly Action _onChanged;
    private bool _isChecked;

    public SponsorCategoryOption(string id, string label, bool isChecked, Action onChanged)
    {
        Id = id;
        Label = label;
        _isChecked = isChecked;
        _onChanged = onChanged;
    }

    /// <summary>服务端的 category 原值(存进设置用的就是它)</summary>
    public string Id { get; }

    /// <summary>界面显示的中文名</summary>
    public string Label { get; }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            // 构造时赋初值不走通知, 也不该触发落盘
            if (!SetProperty(ref _isChecked, value)) return;
            _onChanged();
        }
    }
}

/// <summary>
/// 字号 / 行距分段按钮的一项(2026-12-05)。
///
/// 只承载"百分比 + 文案"两个值, 选中态由 XAML 用 <c>IsChecked</c> 绑定比较得出
/// (见 SettingsTabs.xaml 里那两个分段按钮的 ItemTemplate)。
/// ★ 不做成 ObservableObject: 它是**不可变的常量集合**, 选中态是每次读设置算出来的,
///   自己存一份会与 SettingsStore 漂移。
/// </summary>
public sealed class TextScalePresetOption
{
    public TextScalePresetOption(int percent, string label)
    {
        Percent = percent;
        Label = label;
    }

    /// <summary>百分比(直接存进设置)</summary>
    public int Percent { get; }

    /// <summary>界面显示的中文档位名(紧凑/标准/大…)</summary>
    public string Label { get; }

    /// <summary>按钮上的完整文字: "大 110%" —— 只写档位名看不出实际大小, 两者都给。</summary>
    public string Display => Label + " " + Percent + "%";
}

/// <summary>
/// 界面字体下拉的一项(2026-11-14): 显示名 + 存储值 + 预览字体。
/// ★ Preview 让每一项用自己的字体渲染(所见即所得); 「默认」项用默认字体栈。
/// ★ 相等性只看 Stored: 下拉重建后新旧实例仍能匹配成同一项 ——
///   否则 ComboBox.SelectedItem 在重建后找不到相等项, 选中显示会落空。
/// </summary>
public sealed class FontOption : IEquatable<FontOption>
{
    public FontOption(string label, string stored, FontFamily preview)
    {
        Label = label;
        Stored = stored;
        Preview = preview;
    }

    /// <summary>界面显示名(系统字体优先中文名; 导入项带"（已导入）"后缀)</summary>
    public string Label { get; }

    /// <summary>存储值(空串 = 默认; 字体名 = 系统字体; "file:目录名" = 导入), 见 Helpers.UiFont</summary>
    public string Stored { get; }

    /// <summary>预览用字体(下拉项与选中框都用它渲染)</summary>
    public FontFamily Preview { get; }

    public bool Equals(FontOption? other)
        => other != null && string.Equals(Stored, other.Stored, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as FontOption);

    public override int GetHashCode() => Stored.GetHashCode();

    /// <summary>
    /// ★ 必须重写: SettingsComboStyle 关闭态的选中框是 `Text="{Binding SelectionBoxItem}"`
    ///   (为字符串数组写的模板), 对象项不重写就会显示成类名。下拉项本身仍走 ItemTemplate
    ///   用各自字体渲染; 选中框显示字体名(用当前界面字体), 不改共享模板免得波及其它下拉。
    /// </summary>
    public override string ToString() => Label;
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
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
    /// <summary>软件缩放百分比(已生效值, 80~150, 默认 100)。UI 滑杆不直接绑它, 见 UiScaleDraft。</summary>
    public int UiScalePercent
    {
        get => Svc.Settings.UiScalePercent;
        set
        {
            if (value == Svc.Settings.UiScalePercent) return;
            Svc.Settings.SetUiScalePercent(value);
            // 外部改值(测试/命令)时把草稿也拉齐, 免得滑杆还停在旧草稿上。
            _uiScaleDraft = Svc.Settings.UiScalePercent;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UiScaleDraft));
            OnPropertyChanged(nameof(UiScaleText));
        }
    }

    /// <summary>
    /// 缩放滑杆双向绑定的**草稿值**: 拖动中只更新它和文字, 不触发全局缩放(见类注释)。
    /// get 在未初始化(-1)时回落到已生效值; set 一律夹到合法范围。
    /// </summary>
    public int UiScaleDraft
    {
        get => _uiScaleDraft >= 0 ? _uiScaleDraft : Svc.Settings.UiScalePercent;
        set
        {
            var v = Helpers.UiScale.ClampPercent(value);
            if (_uiScaleDraft == v) return;
            _uiScaleDraft = v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UiScaleText));
        }
    }

    /// <summary>是否正在拖动缩放滑杆(决定说明文字是否带"松开鼠标生效")</summary>
    private bool _uiScaleDragging;

    /// <summary>草稿值; -1 = 尚未与已生效值同步(首次读取时回落)</summary>
    private int _uiScaleDraft = -1;

    /// <summary>缩放滑杆下方那行说明(拖动中显示"松开鼠标生效")</summary>
    public string UiScaleText
    {
        get
        {
            var pct = UiScaleDraft;
            if (_uiScaleDragging && pct != Svc.Settings.UiScalePercent)
                return $"界面缩放 {pct}%（松开鼠标生效）";
            return pct == 100
                ? "界面缩放 100%（默认）"
                : $"界面缩放 {pct}%";
        }
    }

    /// <summary>滑杆开始拖动: 只改说明文字, 不动布局。</summary>
    public void BeginUiScaleDrag()
    {
        if (_uiScaleDragging) return;
        _uiScaleDragging = true;
        OnPropertyChanged(nameof(UiScaleText));
    }

    /// <summary>
    /// 提交草稿: 结束拖动并真正应用缩放。松手 / 点轨道 / 键盘改变都走这里。
    /// ★ 与已生效值相同则 no-op(不 Save、不 ApplyAll), 避免初始化同步时白重排一次。
    /// </summary>
    public void CommitUiScaleDrag()
    {
        var wasDragging = _uiScaleDragging;
        _uiScaleDragging = false;

        var draft = UiScaleDraft;
        if (Helpers.UiScale.NeedsApply(draft, Svc.Settings.UiScalePercent))
            Svc.Settings.SetUiScalePercent(draft);

        // 回读已生效值(夹取后), 让滑杆/文字与存储一致。
        _uiScaleDraft = Svc.Settings.UiScalePercent;
        OnPropertyChanged(nameof(UiScaleDraft));
        OnPropertyChanged(nameof(UiScalePercent));
        if (wasDragging) OnPropertyChanged(nameof(UiScaleText));
    }

    /// <summary>把草稿同步成已生效值(进入设置页 / 外部改值后调)。</summary>
    public void SyncUiScaleDraft()
    {
        _uiScaleDraft = Svc.Settings.UiScalePercent;
        OnPropertyChanged(nameof(UiScaleDraft));
        OnPropertyChanged(nameof(UiScaleText));
    }

    /// <summary>缩放滑杆下限(取自 Helpers.UiScale, 单一来源)</summary>
    public double UiScaleMin => Helpers.UiScale.MinPercent;
    /// <summary>缩放滑杆上限</summary>
    public double UiScaleMax => Helpers.UiScale.MaxPercent;

    // ---------------- 字号 / 行距(2026-12-05) ----------------
    //
    // ★ 与上面的「软件缩放」是**两件事**, 说明文案必须把它们区分开(用户已经混过一次):
    //   软件缩放 = 整窗按比例放大(字、控件、间距、图片一起变, 一屏条目数变少);
    //   字号缩放 = **只放大文字**(控件不动, 一屏条目数几乎不变)。
    // ★★ 为什么这里**不需要**"拖动只预览、松手才提交"那套(与软件缩放相反):
    //   软件缩放要重排整棵树, 拖动中提交会让滑杆在鼠标底下跑开;
    //   而字号只是改字典里的几个 Double, WPF 增量重排、滑杆自身尺寸不受影响。
    //   所以这里用分段按钮**点一下就生效**, 手感与"调字号"的预期一致(立刻看到字变大)。
    // ★ 用分段按钮而不是滑杆: 五档够用, 且"标准/大/更大"比"112%"更好理解。
    //   档位定义只在 Helpers/UiTextScale.Presets 一处。

    /// <summary>字号缩放百分比(已生效值, 85~140, 默认 110)。</summary>
    public int UiTextScalePercent
    {
        get => Svc.Settings.UiTextScalePercent;
        set
        {
            if (value == Svc.Settings.UiTextScalePercent) return;
            Svc.Settings.SetUiTextScalePercent(value);
            RaiseTextScaleChanged();
        }
    }

    /// <summary>字号档位的可选项(设置页分段按钮的数据源)。</summary>
    public IReadOnlyList<TextScalePresetOption> TextScaleOptions { get; } = BuildTextScaleOptions();

    private static IReadOnlyList<TextScalePresetOption> BuildTextScaleOptions()
    {
        var list = new List<TextScalePresetOption>();
        foreach (var (percent, label) in Helpers.UiTextScale.Presets)
            list.Add(new TextScalePresetOption(percent, label));
        return list;
    }

    /// <summary>
    /// 字号那一行的说明文字: 当前档 + 具体百分比 + 与"软件缩放"的区别。
    /// ★ 说明必须点明"只放大文字、控件不变" —— 否则用户会以为它与软件缩放重复。
    /// </summary>
    public string TextScaleText
    {
        get
        {
            var pct = Svc.Settings.UiTextScalePercent;
            var label = LabelFor(pct);
            var head = label.Length > 0 ? $"{label}（{pct}%）" : $"{pct}%";
            return pct == Helpers.UiTextScale.DefaultPercent
                ? $"字号 {head}（默认）；只放大文字，按钮与间距不变"
                : $"字号 {head}；只放大文字，按钮与间距不变";
        }
    }

    private static string LabelFor(int percent)
    {
        foreach (var (p, label) in Helpers.UiTextScale.Presets)
            if (p == percent) return label;
        return "";
    }

    /// <summary>字号是否处于默认档(设置页「恢复默认」按钮据此置灰)。</summary>
    public bool IsTextScaleDefault => Svc.Settings.UiTextScalePercent == Helpers.UiTextScale.DefaultPercent;

    /// <summary>把字号恢复默认档(设置页「恢复默认」按钮)。</summary>
    public void ResetTextScale() => UiTextScalePercent = Helpers.UiTextScale.DefaultPercent;

    /// <summary>行距倍率百分比(已生效值, 85~150, 默认 100)。</summary>
    public int UiLineSpacingPercent
    {
        get => Svc.Settings.UiLineSpacingPercent;
        set
        {
            if (value == Svc.Settings.UiLineSpacingPercent) return;
            Svc.Settings.SetUiLineSpacingPercent(value);
            RaiseTextScaleChanged();
        }
    }

    /// <summary>行距档位的可选项(设置页分段按钮的数据源)。</summary>
    public IReadOnlyList<TextScalePresetOption> LineSpacingOptions { get; } = BuildLineSpacingOptions();

    private static IReadOnlyList<TextScalePresetOption> BuildLineSpacingOptions()
    {
        var list = new List<TextScalePresetOption>();
        foreach (var (percent, label) in Helpers.UiTextScale.LineSpacingPresets)
            list.Add(new TextScalePresetOption(percent, label));
        return list;
    }

    /// <summary>行距那一行的说明文字。</summary>
    public string LineSpacingText
    {
        get
        {
            var pct = Svc.Settings.UiLineSpacingPercent;
            var label = LabelForLineSpacing(pct);
            var head = label.Length > 0 ? $"{label}（{pct}%）" : $"{pct}%";
            return pct == Helpers.UiTextScale.DefaultLineSpacing
                ? $"行距 {head}（默认）；只影响多行段落，单行标签不变"
                : $"行距 {head}；只影响多行段落，单行标签不变";
        }
    }

    private static string LabelForLineSpacing(int percent)
    {
        foreach (var (p, label) in Helpers.UiTextScale.LineSpacingPresets)
            if (p == percent) return label;
        return "";
    }

    /// <summary>把行距恢复默认档。</summary>
    public void ResetLineSpacing() => UiLineSpacingPercent = Helpers.UiTextScale.DefaultLineSpacing;

    /// <summary>字号/行距任一变化后, 把相关属性一起通知一遍(思路同 RaiseAccentChanged)。</summary>
    private void RaiseTextScaleChanged()
    {
        OnPropertyChanged(nameof(UiTextScalePercent));
        OnPropertyChanged(nameof(TextScaleText));
        OnPropertyChanged(nameof(IsTextScaleDefault));
        OnPropertyChanged(nameof(IsTextScale90));
        OnPropertyChanged(nameof(IsTextScale100));
        OnPropertyChanged(nameof(IsTextScale110));
        OnPropertyChanged(nameof(IsTextScale120));
        OnPropertyChanged(nameof(IsTextScale130));
        OnPropertyChanged(nameof(UiLineSpacingPercent));
        OnPropertyChanged(nameof(LineSpacingText));
        OnPropertyChanged(nameof(IsLineSpacingDefault));
        OnPropertyChanged(nameof(IsLineSpacing90));
        OnPropertyChanged(nameof(IsLineSpacing100));
        OnPropertyChanged(nameof(IsLineSpacing115));
        OnPropertyChanged(nameof(IsLineSpacing130));
    }

    /// <summary>行距是否处于默认档。</summary>
    public bool IsLineSpacingDefault
        => Svc.Settings.UiLineSpacingPercent == Helpers.UiTextScale.DefaultLineSpacing;

    // 分段单选(RadioButton)的选中态。
    // ★ 沿用「主题色来源」「窗口背景材质」那套写法: 每个档位一个 bool 属性,
    //   而不是 ItemsControl + 转换器 —— 那套在这两处已经用了两次, 再引入第三种写法
    //   会让设置页出现三种"看起来一样、行为略有差异"的分段控件。
    // ★ setter 里的 `if (!value) return` 不是多余的: 同组里被取消选中的旧项也会收到
    //   false, 不挡掉就会"先落一次别的档, 界面闪一下再变回目标档"。

    /// <summary>字号档: 紧凑 90%</summary>
    public bool IsTextScale90
    {
        get => Svc.Settings.UiTextScalePercent == 90;
        set { if (value) UiTextScalePercent = 90; }
    }

    /// <summary>字号档: 标准 100%</summary>
    public bool IsTextScale100
    {
        get => Svc.Settings.UiTextScalePercent == 100;
        set { if (value) UiTextScalePercent = 100; }
    }

    /// <summary>字号档: 大 110%(默认)</summary>
    public bool IsTextScale110
    {
        get => Svc.Settings.UiTextScalePercent == 110;
        set { if (value) UiTextScalePercent = 110; }
    }

    /// <summary>字号档: 更大 120%</summary>
    public bool IsTextScale120
    {
        get => Svc.Settings.UiTextScalePercent == 120;
        set { if (value) UiTextScalePercent = 120; }
    }

    /// <summary>字号档: 超大 130%</summary>
    public bool IsTextScale130
    {
        get => Svc.Settings.UiTextScalePercent == 130;
        set { if (value) UiTextScalePercent = 130; }
    }

    /// <summary>行距档: 紧凑 90%</summary>
    public bool IsLineSpacing90
    {
        get => Svc.Settings.UiLineSpacingPercent == 90;
        set { if (value) UiLineSpacingPercent = 90; }
    }

    /// <summary>行距档: 标准 100%(默认)</summary>
    public bool IsLineSpacing100
    {
        get => Svc.Settings.UiLineSpacingPercent == 100;
        set { if (value) UiLineSpacingPercent = 100; }
    }

    /// <summary>行距档: 宽松 115%</summary>
    public bool IsLineSpacing115
    {
        get => Svc.Settings.UiLineSpacingPercent == 115;
        set { if (value) UiLineSpacingPercent = 115; }
    }

    /// <summary>行距档: 很宽松 130%</summary>
    public bool IsLineSpacing130
    {
        get => Svc.Settings.UiLineSpacingPercent == 130;
        set { if (value) UiLineSpacingPercent = 130; }
    }

    /// <summary>字号档位上限/下限(分段按钮用不到, 留给将来的滑杆与单测)。</summary>
    public double TextScaleMin => Helpers.UiTextScale.MinPercent;
    /// <inheritdoc cref="TextScaleMin"/>
    public double TextScaleMax => Helpers.UiTextScale.MaxPercent;

    // ---------------- 滚轮速度(2026-11-07) ----------------
    //
    // ★ 语义是"每格滑多远"的百分比: 100% = 与引擎默认一格的距离相同, 250% = 2.5 倍。
    //   弹簧平滑(滑过去而不是瞬移)由 Helpers/Ui/WheelScroll 统一施加, 这里只调距离。
    // ★ 条目滚动的虚拟化列表(动态页动态流等)不受影响, 保持引擎原生的"一格 3 条"。

    /// <summary>滚轮速度百分比(100 = 原生距离; 默认 250)</summary>
    public int WheelSpeedPercent
    {
        get => Svc.Settings.WheelSpeedPercent;
        set
        {
            if (value == Svc.Settings.WheelSpeedPercent) return;
            Svc.Settings.SetWheelSpeedPercent(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(WheelSpeedText));
        }
    }

    /// <summary>滚轮速度滑杆下方那行说明(与其它滑杆同款: 数值写进描述行)</summary>
    public string WheelSpeedText => WheelSpeedPercent == 100
        ? "滚轮速度 100%（与系统默认距离相同）"
        : $"滚轮速度 {WheelSpeedPercent}%（系统默认的 {WheelSpeedPercent / 100.0:0.##} 倍）";

    /// <summary>滚轮速度滑杆下限(取自 Helpers/Ui/WheelScroll, 单一来源)</summary>
    public double WheelSpeedMin => Helpers.WheelScroll.MinPercent;
    /// <summary>滚轮速度滑杆上限</summary>
    public double WheelSpeedMax => Helpers.WheelScroll.MaxPercent;

    // ---------------- 卡片列数(2026-10-06) ----------------
    //
    // ★ 0 = 自动(按窗口宽度算, 沿用原有行为); 2~8 = 固定列数。
    // ★ 作用于**所有**卡片页: 首页/历史/收藏/搜索/分区/稍后再看/关注/个人空间 共用同一套卡片墙。

    /// <summary>卡片页每行显示几列(0 = 自动)</summary>
    public int CardColumns
    {
        get => Svc.Settings.CardColumns;
        set
        {
            if (value == Svc.Settings.CardColumns) return;
            Svc.Settings.SetCardColumns(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(CardColumnsText));
            OnPropertyChanged(nameof(IsCardColumnsAuto));
        }
    }

    /// <summary>列数是"自动"还是"固定几列"</summary>
    public bool IsCardColumnsAuto => CardColumns <= 0;

    /// <summary>列数滑杆下方那行说明(与其它滑杆同款: 数值写进描述行)</summary>
    public string CardColumnsText => CardColumns <= 0
        ? "自动（按窗口宽度排列）"
        : $"固定每行 {CardColumns} 列";

    /// <summary>列数滑杆下限(0 = 自动)</summary>
    public double CardColumnsMin => 0;
    /// <summary>列数滑杆上限(取自 Helpers.CardWall, 单一来源)</summary>
    public double CardColumnsMax => Helpers.CardWall.FixedColumnsMax;

    // ----------------- 首页推荐来源(网页版 / App 端) -----------------

    /// <summary>推荐来源下拉框的显示项</summary>
    private static readonly (string Label, RecommendSource Value)[] RecommendChoices =
    {
        ("网页版推荐", RecommendSource.Web),
        ("App 端推荐", RecommendSource.App),
    };

    /// <summary>下拉框数据源(顺序即界面顺序)</summary>
    public string[] RecommendOptions { get; } =
        RecommendChoices.Select(c => c.Label).ToArray();

    /// <summary>
    /// 当前推荐来源(字符串投影, 理由同 ThemeSelected —— SettingsStore 没有变化通知)。
    /// setter 里落盘 + 推自己的通知: 下拉框的 SelectedItem 靠 getter 读回显示文字。
    /// </summary>
    public string RecommendSelected
    {
        get
        {
            foreach (var c in RecommendChoices)
                if (c.Value == Svc.Settings.RecommendSource) return c.Label;
            return RecommendChoices[0].Label;
        }
        set
        {
            var hit = RecommendChoices.FirstOrDefault(c => c.Label == value);
            if (hit.Label == null) return;
            if (hit.Value == Svc.Settings.RecommendSource) return;
            Svc.Settings.SetRecommendSource(hit.Value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(RecommendSourceHint));
        }
    }

    /// <summary>
    /// 当前来源的一句话说明。
    /// ★ 不强推 App "更准": 历史实测它对第三方客户端可能返回更通用的内容,
    ///   文案要如实说明差异, 由用户自己选。
    /// </summary>
    public string RecommendSourceHint => Svc.Settings.RecommendSource == RecommendSource.App
        ? "使用 B 站手机客户端首页推荐流, 每次 10 条; 第三方客户端拿到的内容可能比网页版更通用"
        : "使用网页版「为你推荐」流, 每次最多 30 条, 通常更贴近网页端口味";

    // ----------------- 托盘 -----------------

    /// <summary>
    /// 关闭主窗口时最小化到托盘(默认开)。
    /// 关闭这个开关后, 点右上角关闭键就是真的退出程序 —— 一部分用户不接受"关了还在后台跑"。
    /// </summary>
    public bool CloseToTray
    {
        get => Svc.Settings.CloseToTray;
        set
        {
            if (value == Svc.Settings.CloseToTray) return;
            Svc.Settings.SetCloseToTray(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(CloseToTrayHint));
        }
    }

    public string CloseToTrayHint => Svc.Settings.CloseToTray
        ? "点右上角关闭键会收进系统托盘, 双击托盘图标可恢复"
        : "点右上角关闭键将直接退出程序";

    /// <summary>立即把主界面收进托盘(等价于点关闭键的效果, 方便先试一下手感)</summary>
    public ICommand MinimizeToTrayCommand { get; }

    /// <summary>重新打开设置向导(设置 → 关于 → 软件「重新打开」)。</summary>
    public ICommand ShowOnboardingCommand { get; }

    // ----------------- 链接打开方式(issue #111) -----------------

    /// <summary>
    /// 点击正文里的链接时用系统默认浏览器打开(默认关 = 用内置浏览器)。
    /// ★ 只影响**网页**链接(<see cref="LinkLauncher.OpenWebBrowser"/>); 内置浏览器里的
    /// ★ B 站视频 / 番剧 / 直播链接不走这里 —— 它们在应用内播放(见 <see cref="Services.BiliMediaRouter"/>)。
    ///   "在浏览器中打开"按钮始终走系统浏览器, 不受这个开关影响。
    /// </summary>
    public bool OpenLinksInExternalBrowser
    {
        get => Svc.Settings.OpenLinksInExternalBrowser;
        set
        {
            if (value == Svc.Settings.OpenLinksInExternalBrowser) return;
            Svc.Settings.OpenLinksInExternalBrowser = value;
            Svc.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(OpenLinksInExternalBrowserHint));
        }
    }

    public string OpenLinksInExternalBrowserHint => Svc.Settings.OpenLinksInExternalBrowser
        ? "普通网页链接交给系统默认浏览器打开; B 站视频 / 番剧 / 直播链接始终在应用内播放"
        : "普通网页链接在应用内置浏览器中打开, 共用 B 站登录态; B 站视频 / 番剧 / 直播链接始终在应用内播放";

    // ----------------- 免登录 1080P -----------------

    /// <summary>
    /// 未登录时把匿名可见清晰度从 360P/480P 提到 720P/1080P(默认开)。
    /// 已登录用户不受影响 —— 那种情况按账号等级取流, 开关不参与(见 ApiClient.ApplyTryLook)。
    /// </summary>
    public bool NoLogin1080P
    {
        get => Svc.Settings.NoLogin1080P;
        set
        {
            if (value == Svc.Settings.NoLogin1080P) return;
            Svc.Settings.SetNoLogin1080P(value);
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 副标题随登录态变化 —— 这个开关只对未登录有意义, 登录用户看到"已登录, 按账号等级取流"
    /// 才不会以为是开关坏了。
    /// </summary>
    public string NoLogin1080PHint => IsLoggedIn
        ? "已登录, 按账号等级取流, 此开关不参与"
        : "未登录也能看 1080P; 关闭后回到 360P/480P";

    // ----------------- 播放器窗口大小记忆 -----------------

    // ----------------- 空降助手(社区众筹片段标注) -----------------

    /// <summary>
    /// 总开关。关掉之后: 播放器不再自动跳过任何片段, 也不会再向第三方服务查询。
    /// ★ 默认关 —— 开启意味着每条视频都会向社区标注服务发一次查询, 必须由用户自己选。
    /// </summary>
    public bool SponsorBlockEnabled
    {
        get => Svc.Settings.SponsorBlockEnabled;
        set
        {
            if (value == Svc.Settings.SponsorBlockEnabled) return;
            Svc.Settings.SetSponsorBlock(value, Svc.Settings.SponsorBlockCategories,
                Svc.Settings.SponsorBlockServerUrl);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SponsorBlockSummary));
        }
    }

    /// <summary>
    /// 片段类别勾选项(多选)。列表本身来自 <see cref="SponsorCategories.All"/> ——
    /// 界面顺序、id、中文名都只有那一处定义, 加一个类别不用改这里。
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<SponsorCategoryOption> SponsorCategoryOptions { get; } = new();

    /// <summary>当前勾选情况的一句话说明(让用户确认自己的勾选被解析成了什么)</summary>
    public string SponsorBlockSummary
    {
        get
        {
            var checkedCount = SponsorCategoryOptions.Count(o => o.IsChecked);
            if (checkedCount == 0) return "未勾选任何类别 —— 相当于不跳过";
            var names = string.Join("、", SponsorCategoryOptions.Where(o => o.IsChecked).Select(o => o.Label));
            return $"已勾选 {checkedCount} 类: {names}";
        }
    }

    /// <summary>
    /// 自定义标注服务器地址(留空 = 内置主站 + 镜像)。
    /// ★ 地址非法/非 https 时设置层会归一化成空串, 所以 setter 里必须把
    ///   输入框拉回来(OnPropertyChanged), 否则用户看到的是一串"看似保存了"的废地址。
    /// </summary>
    public string SponsorBlockServerUrl
    {
        get => Svc.Settings.SponsorBlockServerUrl;
        set
        {
            var raw = (value ?? "").Trim();
            if (raw == Svc.Settings.SponsorBlockServerUrl)
            {
                // 输回空/原值时把上一次的否决标记和测试结论一起清掉 ——
                // 否则地址改回内置节点后, 测试按钮还会拿着上一次的失败提示。
                _sponsorServerRejected = false;
                SponsorServerTestText = "";
                return;
            }
            Svc.Settings.SetSponsorBlock(Svc.Settings.SponsorBlockEnabled,
                Svc.Settings.SponsorBlockCategories, raw);
            // 输了个不合法地址时, 设置层会归一化成空串 —— 光把输入框拉回空的话,
            // 用户只会看到自己刚输的内容消失, 完全不知道为什么。这里记一笔让提示文案说清楚。
            _sponsorServerRejected = raw.Length > 0 && Svc.Settings.SponsorBlockServerUrl.Length == 0;
            SponsorServerTestText = ""; // 结论只对测试时的地址有效, 换地址必须重测
            OnPropertyChanged();
            OnPropertyChanged(nameof(SponsorBlockServerHint));
        }
    }

    /// <summary>上次输入的地址被否决了(只在界面上提示, 不落盘)</summary>
    private bool _sponsorServerRejected;

    /// <summary>当前实际会连的服务器 + 它会拿到什么隐私信息(不能只写在文档里)</summary>
    public string SponsorBlockServerHint
    {
        get
        {
            if (_sponsorServerRejected)
                return "这个地址不合法（必须是 https:// 开头的完整地址）, 已忽略, 仍用内置节点";

            var custom = Svc.Settings.SponsorBlockServerUrl;
            return custom.Length > 0
                ? $"当前使用自定义服务器 {custom}（老协议明文查询: BV 号与分 P 编号会发给它）"
                : $"留空用内置节点 {SponsorSegmentService.PrimaryServer}（隐私哈希: 只发 BV 号 SHA-256 的前 4 位, 不含 BV 本身）";
        }
    }

    /// <summary>最近一次「测试连接」的结论。空 = 还没测过(或地址改过了)。</summary>
    private string _sponsorServerTestText = "";
    public string SponsorServerTestText
    {
        get => _sponsorServerTestText;
        private set => SetProperty(ref _sponsorServerTestText, value);
    }

    public ICommand TestSponsorServerCommand { get; }

    /// <summary>
    /// 测试当前生效的标注服务器。用 AsyncRelayCommand 而不是 RelayCommand:
    /// 它会在请求期间自动把按钮置灰, 不用再自己维护一个 _testing 布尔量。
    /// </summary>
    private async Task TestSponsorServerAsync()
    {
        if (_sponsorServerRejected)
        {
            SponsorServerTestText = "地址无效（必须是 https:// 开头的完整地址）";
            return;
        }

        SponsorServerTestText = "正在测试…";
        try
        {
            var result = await SponsorSegmentService.Instance.CheckServerAsync(
                Svc.Settings.SponsorBlockServerUrl);
            SponsorServerTestText = result.Message;
        }
        catch (Exception ex)
        {
            // 网络异常已在服务层降级成"无法连接", 走到这里属于真意外: 记日志不打断界面。
            App.ReportError(ex);
            SponsorServerTestText = "测试失败, 请稍后再试";
        }
    }

    /// <summary>把勾选项拼成逗号分隔的 category 串(存进设置的那份)</summary>
    private string CurrentSponsorCategoryCsv()
        => string.Join(",", SponsorCategoryOptions.Where(o => o.IsChecked).Select(o => o.Id));

    /// <summary>类别勾选变化: 重新落盘并刷新说明文字(不产生新请求 —— 播放器用手的原始数据重算)</summary>
    private void OnSponsorCategoryOptionChanged()
    {
        Svc.Settings.SetSponsorBlock(Svc.Settings.SponsorBlockEnabled, CurrentSponsorCategoryCsv(),
            Svc.Settings.SponsorBlockServerUrl);
        OnPropertyChanged(nameof(SponsorBlockSummary));
    }

    /// <summary>按设置里的类别串初始化勾选项(构造时调一次)</summary>
    private void BuildSponsorCategoryOptions()
    {
        SponsorCategoryOptions.Clear();
        var selected = SponsorCategories.Split(Svc.Settings.SponsorBlockCategories);
        foreach (var (id, label) in SponsorCategories.All)
            SponsorCategoryOptions.Add(new SponsorCategoryOption(id, label, selected.Contains(id), OnSponsorCategoryOptionChanged));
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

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
    /// 主题色(强调色)。读写设置并立刻重刷笔刷, 不用重启就生效。
    /// 「跟随系统」时返回系统强调色 —— 调色盘和 HEX 框显示的就是当前**实际生效**的颜色,
    /// 而不是"跟随系统"这个模式本身(模式由 <see cref="IsAccentSystem"/> 那个单选表示)。
    /// </summary>
    public string AccentColor
    {
        get => ThemeService.ToHex(Svc.Theme.Accent);
        set
        {
            // 跟随系统时不比较: 否则用户手打一个正好等于系统色的 HEX 会被当成"没变化",
            // 于是没法用它退出"跟随系统"。
            if (!Svc.Theme.IsAccentSystem &&
                string.Equals(value, AccentColor, StringComparison.OrdinalIgnoreCase)) return;
            Svc.Theme.SetAccent(value);
            RaiseAccentChanged();
        }
    }

    /// <summary>
    /// 调色盘双向绑定的那一份颜色。
    ///
    /// 为什么不直接把 <see cref="AccentColor"/> 给调色盘: 那个属性是字符串(存储格式),
    /// 拖动时每帧都要序列化一次; 更要紧的是拖到纯黑时 `#000000` 反推不出色相, 游标会自己跳
    /// (见 <see cref="Views.Controls.ColorPalette"/> 的类注释)。这里让调色盘直接持有 Color。
    ///
    /// ★ 拖动中不需要任何特殊处理(2026-11-08): 强调色笔刷是**共享实例**, 改 Color 后所有
    ///   引用它的元素在下一帧就变色, 没有"缓存页面还拿着旧色"这回事 —— 旧的
    ///   `settle: false` / `Settle()` 那一套全树 InvalidateProperty 已经随换字典方案一起删除。
    /// </summary>
    public Color AccentPickerColor
    {
        get => Svc.Theme.Accent;
        set
        {
            if (value == Svc.Theme.Accent) return;
            Svc.Theme.SetAccent(ThemeService.ToHex(value));
            RaiseAccentChanged();
        }
    }

    /// <summary>
    /// 调色盘开始 / 结束拖动。
    ///
    /// ★ 2026-11-08 起这两个回调**什么都不用做**: 强调色笔刷是共享可变实例, 拖动过程中每次
    ///   `SetAccent` 改 Color, 所有引用它的元素下一帧就跟着变, 不存在"要等松手才全量刷新"
    ///   的问题。旧的 `settle: false` + 松手补一次全树 InvalidateProperty 已随换字典方案删除。
    ///   保留这两个方法是因为 SettingsPage 已经把它们挂到调色盘的 DragStarted/DragEnded 上 ——
    ///   删掉签名会牵动 UI 代码, 而这里本来就没有副作用需要执行。
    /// </summary>
    public void BeginAccentDrag() { }

    public void EndAccentDrag() { }

    /// <summary>主题色用默认的 B 站粉(单选之一, 默认选中)</summary>
    public bool IsAccentDefault
    {
        get => Svc.Theme.IsDefaultAccent;
        set
        {
            // 单选按钮只会把选中项置 true。置 false 的那一次是"同组里被取消的旧项",
            // 必须忽略 —— 否则会先落一次默认色, 界面闪一下再变回目标色。
            if (!value || value == IsAccentDefault) return;
            // 落回空串 = "没自定义过", 而不是存 "#FB7299" —— 这样默认色以后调了会跟着变
            Svc.Theme.SetAccent("");
            RaiseAccentChanged();
        }
    }

    /// <summary>强调色跟随系统(单选之二)</summary>
    public bool IsAccentSystem
    {
        get => Svc.Theme.IsAccentSystem;
        set
        {
            if (!value || value == IsAccentSystem) return;
            Svc.Theme.SetAccent(ThemeService.AccentSystem);
            RaiseAccentChanged();
        }
    }

    /// <summary>强调色用自定义颜色(单选之三)。就是"既不是默认粉、也不是跟随系统"。</summary>
    public bool IsAccentCustom
    {
        get => !Svc.Theme.IsDefaultAccent && !Svc.Theme.IsAccentSystem;
        set
        {
            if (!value || value == IsAccentCustom) return;
            // 切到自定义: 拿**当前**颜色当起点, 用户想改再拖调色盘 ——
            // 直接跳回默认粉会让"我只是想微调一下当前色"变成"颜色整个变了"。
            Svc.Theme.SetAccent(ThemeService.ToHex(Svc.Theme.Accent));
            RaiseAccentChanged();
        }
    }

    /// <summary>
    /// 调色盘能不能用。
    /// 只有「跟随系统」时不可用 —— 那个颜色由 Windows 决定, 让用户拖了却改不动是骗人。
    /// 「B 站粉」下**保持可用**: 粉只是一个具体颜色, 用户想微调就拖, 一拖就自动变成「自定义」。
    /// </summary>
    public bool CanEditAccent => !Svc.Theme.IsAccentSystem;

    /// <summary>强调色是不是"没自定义过"(存储里空串 = 默认 B 站粉)</summary>
    public bool IsDefaultAccent => Svc.Theme.IsDefaultAccent;

    /// <summary>拖动调色盘 / 切来源之后, 一整组相关属性都要通知一遍</summary>
    private void RaiseAccentChanged()
    {
        OnPropertyChanged(nameof(AccentColor));
        OnPropertyChanged(nameof(AccentPickerColor));
        OnPropertyChanged(nameof(IsAccentDefault));
        OnPropertyChanged(nameof(IsAccentSystem));
        OnPropertyChanged(nameof(IsAccentCustom));
        OnPropertyChanged(nameof(CanEditAccent));
        OnPropertyChanged(nameof(IsDefaultAccent));
    }

    /// <summary>恢复默认的 B 站粉</summary>
    public ICommand ResetAccentCommand { get; }

    public AppTheme ThemeMode
    {
        get => Svc.Theme.Mode;
        set => Svc.Theme.SetMode(value);
    }

    /// <summary>颜色模式下拉框的投影(AppTheme 枚举 0=System 1=Light 2=Dark, 顺序即下拉顺序)。
    /// ComboBox 的 SelectedIndex 只吃 int, 枚举值本身按数字排列, 直接透传。</summary>
    public int ThemeModeInt
    {
        get => (int)Svc.Theme.Mode;
        set => ThemeMode = (AppTheme)value;
    }

    /// <summary>
    /// 下拉框的 ItemsSource(字符串)与选中投影。
    /// ★ 为什么不用 SelectedIndex + ComboBoxItem: ThemeService.Mode **没有**变化通知,
    ///   ComboBox 的 SelectedIndex 初始化读一次后, 主题在别处被改(跟随系统的自动逻辑)
    ///   下拉框不会跟着刷; 用"字符串列表 + SelectedItem"再靠 OnPropertyChanged 推,
    ///   至少能保证"打开页面就是当前值、点选就生效"。
    /// </summary>
    public string[] ThemeOptions { get; } = { "跟随系统", "浅色", "深色" };

    public string ThemeSelected
    {
        get => ThemeOptions[(int)Svc.Theme.Mode];
        set
        {
            var idx = Array.IndexOf(ThemeOptions, value);
            if (idx < 0 || (int)Svc.Theme.Mode == idx) return;
            ThemeMode = (AppTheme)idx;
            // ★ 必须显式通知: SelectedItem 的显示 = getter 的返回值, 但 TwoWay 回写时
            //   WPF 不会重新读一遍 —— 主题模式在 ThemeService 侧落定后, 这里不推通知的话
            //   方框里的文字保持空白/旧值(真机实证)。
            OnPropertyChanged();
        }
    }

    // ---------------- 图片查看器主题(2026-12-19) ----------------
    //
    // ★ 与「应用主题」独立: 查看器是整窗整体浅色/深色(画布、顶栏、
    //   底部工具条胶囊、文字与图标一起变), 不是只换组件。
    // ★ 默认「跟随应用主题」, 老配置缺字段时就是这个值。

    /// <summary>下拉框的 ItemsSource。顺序必须与 <see cref="ImageViewerTheme"/> 的枚举值一致。</summary>
    // ---------------- 播放器主题(2026-12-13; 从「控制栏配色」改名并搬到「通用 → 外观») ----------------
    //
    // ★ 与上面的"应用主题"独立: 播放器那一整套配色(控制栏/弹层/提示气泡/聆听画布)
    //   压在视频画面上, 可读性场景与界面不同。名字改成「播放器主题」是因为它管的
    //   远不止底部那一条控制栏。
    // ★ 默认「跟随应用主题」, 老配置缺字段时就是这个值, 行为与新增本设置项之前一致。

    /// <summary>下拉框的 ItemsSource。顺序必须与 <see cref="PlayerChromeTheme"/> 的枚举值一致。</summary>
    public string[] PlayerChromeOptions { get; } = { "跟随应用主题", "深色", "浅色" };

    public string PlayerChromeSelected
    {
        get => PlayerChromeOptions[(int)Svc.Theme.PlayerChrome];
        set
        {
            var idx = Array.IndexOf(PlayerChromeOptions, value);
            if (idx < 0 || (int)Svc.Theme.PlayerChrome == idx) return;
            Svc.Theme.SetPlayerChrome((PlayerChromeTheme)idx);
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlayerChromeHint));
        }
    }

    public string PlayerChromeHint => Svc.Theme.PlayerChrome switch
    {
        PlayerChromeTheme.Dark => "控制栏、弹层、提示气泡与聆听画布始终用深色半透明底 + 白字",
        PlayerChromeTheme.Light => "控制栏、弹层、提示气泡与聆听画布始终用白底 + 深字, 适合亮色画面",
        _ => "跟随上面的「应用主题」; 深色主题下是半透明深底, 浅色主题下是白底"
    };

    public string[] ImageViewerThemeOptions { get; } = { "跟随应用主题", "深色", "浅色" };

    /// <summary>
    /// 图片查看器主题(字符串投影, 写法同 ThemeSelected)。
    /// ★ 必须显式通知两项: 下拉框显示的是 getter 返回值, 不推通知会停在旧值; 副标题也要跟着换。
    /// </summary>
    public string ImageViewerThemeSelected
    {
        get => ImageViewerThemeOptions[(int)Svc.Theme.ImageViewerTheme];
        set
        {
            var idx = Array.IndexOf(ImageViewerThemeOptions, value);
            if (idx < 0 || (int)Svc.Theme.ImageViewerTheme == idx) return;
            Svc.Theme.SetImageViewerTheme((ImageViewerTheme)idx);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ImageViewerThemeHint));
        }
    }

    /// <summary>副标题: 说清这一项管的是哪块界面。</summary>
    public string ImageViewerThemeHint => Svc.Theme.ImageViewerTheme switch
    {
        ImageViewerTheme.Dark => "查看器始终用近黑画布 + 白字, 看暗色图片不刺眼",
        ImageViewerTheme.Light => "查看器始终用浅灰画布 + 深字, 适合亮色界面与浅色图片",
        _ => "跟随上面的「应用主题」; 浅色主题下查看器是浅色, 深色主题下是深色"
    };

    /// <summary>
    /// 播放器/图片查看器的主题也可能在各自窗口的太阳/月亮按钮上被改，
    /// 设置页下拉必须跟着刷新（否则回到设置页还显示旧值，要切 Tab 才变）。
    /// </summary>
    private void OnExternalThemeChanged()
    {
        OnPropertyChanged(nameof(PlayerChromeSelected));
        OnPropertyChanged(nameof(PlayerChromeHint));
        OnPropertyChanged(nameof(ImageViewerThemeSelected));
        OnPropertyChanged(nameof(ImageViewerThemeHint));
    }

    /// <summary>无痕状态也可能在「我的」页标题行按钮上被改，设置页开关要跟着同步。</summary>
    private void OnIncognitoChangedExternally()
    {
        OnPropertyChanged(nameof(IncognitoEnabled));
        OnPropertyChanged(nameof(IncognitoHint));
    }

    // ---------------- 窗口背景材质(2026-10-06 合并为四选一) ----------------
    //
    // ★★★ 为什么合并: 原来"亚克力背景"是个开关、云母/云母Alt 是它下面的子选项 ——
    //   这在语义上是错的(云母根本不是亚克力), 而且"关掉开关就选不了云母"很别扭。
    //   现在四种材质**平级**: 无 / 亚克力 / 云母 / 云母Alt, 选"无"就是关闭。
    //
    // ★ 为什么给用户选材质、而不是给"模糊度"滑杆: 系统**没有**改模糊半径的 API
    //   (模糊是 DWM 写死的内部常量, 唯一办法是注入 dwm.exe hook 私有符号, 普通应用做不到)。
    //   官方开放的只有"用哪种材质"(DWMWA_SYSTEMBACKDROP_TYPE), 所以把这一层开放出来。
    //   详见 Models.BackdropMaterial 的说明。
    //
    // ★★ 四个 bool 投影的写法照抄"主题色来源"那一组(那里已经踩过坑, 见 MEMORY):
    //    RadioButton 组切换时 WPF 会先把旧项 IsChecked 写 false, TwoWay 绑定会把 false 也送进
    //    setter —— 所以 setter **只处理 true**(`if (!value || ...) return;`),
    //    无条件处理 false 会把刚选中的那一项立刻盖回去(表现为"点了没反应")。

    /// <summary>材质: 无(不用任何材质=关闭)</summary>
    public bool IsMaterialNone
    {
        get => Svc.Settings.AcrylicMaterial == BackdropMaterial.None;
        set { if (!value || IsMaterialNone) return; ApplyMaterial(BackdropMaterial.None); }
    }

    /// <summary>材质: 亚克力(半透明磨砂, 实时透出桌面)</summary>
    public bool IsMaterialAcrylic
    {
        get => Svc.Settings.AcrylicMaterial == BackdropMaterial.Acrylic;
        set { if (!value || IsMaterialAcrylic) return; ApplyMaterial(BackdropMaterial.Acrylic); }
    }

    /// <summary>材质: 云母(不透明, 只采样壁纸)</summary>
    public bool IsMaterialMica
    {
        get => Svc.Settings.AcrylicMaterial == BackdropMaterial.Mica;
        set { if (!value || IsMaterialMica) return; ApplyMaterial(BackdropMaterial.Mica); }
    }

    /// <summary>材质: 云母 Alt / 标签页材质</summary>
    public bool IsMaterialMicaAlt
    {
        get => Svc.Settings.AcrylicMaterial == BackdropMaterial.MicaAlt;
        set { if (!value || IsMaterialMicaAlt) return; ApplyMaterial(BackdropMaterial.MicaAlt); }
    }

    /// <summary>
    /// 当前**是否用到了半透明材质**(亚克力) —— 只有它为 true 时, 下面那两条透明度滑杆才有意义。
    /// ★ 云母是不透明的(只采样壁纸), 对它调"页面底不透明度"没有实际效果,
    ///   所以 UI 上要把滑杆折叠掉, 免得用户调了半天发现没反应。
    /// </summary>
    public bool IsTransparentMaterial => Svc.Settings.AcrylicMaterial == BackdropMaterial.Acrylic;

    private void ApplyMaterial(BackdropMaterial material)
    {
        Svc.Settings.SetAcrylicMaterial(material);
        // 四个投影都要通知: 组里被取消选中的那一项也得跟着刷新
        OnPropertyChanged(nameof(IsMaterialNone));
        OnPropertyChanged(nameof(IsMaterialAcrylic));
        OnPropertyChanged(nameof(IsMaterialMica));
        OnPropertyChanged(nameof(IsMaterialMicaAlt));
        OnPropertyChanged(nameof(AcrylicMaterialHint));
        // 透明度滑杆的显隐跟着"是不是半透明材质"走
        OnPropertyChanged(nameof(IsTransparentMaterial));
    }

    /// <summary>当前材质对应的说明(用户一眼知道这个材质是透还是不透)</summary>
    /// ★ 2026-10-17 起云母的说明要提到"壁纸色调由程序自己算": 实测不少机器上 DWM 的云母
    ///   会退化成纯灰白(见 Helpers/Ui/DesktopTint 的说明), 只靠系统材质的话用户会觉得"没生效"。
    ///   现在颜色由我们自己保证, 说明里讲清楚这一点, 用户才不会以为那是 bug。
    public string AcrylicMaterialHint => Svc.Settings.AcrylicMaterial switch
    {
        BackdropMaterial.Acrylic => "亚克力: 半透明磨砂, 实时透出桌面内容；窗口失焦时改用主题底色(系统限制)",
        BackdropMaterial.Mica => "云母: 取壁纸色调染在窗口底色上(不透明, 不透出后面的窗口)",
        BackdropMaterial.MicaAlt => "云母 Alt: 与云母同源, 色调更淡、层次更平",
        _ => "不使用材质: 窗口用主题纯色背景"
    };

    /// <summary>
    /// 亚克力透明度——浅色主题(默认 30, 可调 0~50)。数值越小越透明, 越大越不透明。
    /// 改透明度与开关一样要走存储层落盘 + 广播, 所有窗口立即重设背景。
    /// </summary>
    public int AcrylicOpacityLight
    {
        get => Svc.Settings.AcrylicOpacityLight;
        set
        {
            if (value == Svc.Settings.AcrylicOpacityLight) return;
            Svc.Settings.SetAcrylicOpacityLight(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(AcrylicOpacityLightText));
        }
    }

    /// <summary>浅色透明度滑杆下方那行说明(与"弹幕显示区域"同款: 数值写进描述行)</summary>
    public string AcrylicOpacityLightText => $"页面底不透明度 {AcrylicOpacityLight}%";

    // ★ 滑杆上下限直接取存储层的常量(单一来源): 以后改范围只动 SettingsStore 一处,
    //   XAML 不用跟着改 —— 否则"滑杆能拉到 100 但 setter 夹回 70"会让滑杆自己弹回去。
    /// <summary>浅色透明度滑杆下限</summary>
    public double AcrylicOpacityLightMin => SettingsStore.AcrylicOpacityLightMin;
    /// <summary>浅色透明度滑杆上限</summary>
    public double AcrylicOpacityLightMax => SettingsStore.AcrylicOpacityLightMax;

    /// <summary>亚克力透明度——深色主题(默认 50, 可调 30~70)</summary>
    public int AcrylicOpacityDark
    {
        get => Svc.Settings.AcrylicOpacityDark;
        set
        {
            if (value == Svc.Settings.AcrylicOpacityDark) return;
            Svc.Settings.SetAcrylicOpacityDark(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(AcrylicOpacityDarkText));
        }
    }

    /// <summary>深色透明度滑杆下方那行说明</summary>
    public string AcrylicOpacityDarkText => $"页面底不透明度 {AcrylicOpacityDark}%";

    /// <summary>深色透明度滑杆下限</summary>
    public double AcrylicOpacityDarkMin => SettingsStore.AcrylicOpacityDarkMin;
    /// <summary>深色透明度滑杆上限</summary>
    public double AcrylicOpacityDarkMax => SettingsStore.AcrylicOpacityDarkMax;

    // ---------------- 界面字体(2026-11-14) ----------------
    //
    // ★ 全局文字字体: 所有窗口继承 FluentWindow, 选中即生效(不用重启); 弹幕跟随同一字体。
    //   图标字体不受影响(元素局部值优先于继承)。存储语义/导入生命周期见 Helpers/Ui/UiFont 类注释。
    // ★ 系统字体列表**懒加载**: 首次展开字体下拉时才枚举(进程级缓存), 不拖启动、也不卡设置页打开。

    private readonly System.Collections.ObjectModel.ObservableCollection<FontOption> _fontOptions = new();
    private bool _fontOptionsBuilt;
    /// <summary>系统字体全表是否已追加进下拉(展开下拉时才做, 见 EnsureAllFontOptions)</summary>
    private bool _allFontOptionsLoaded;
    /// <summary>分批追加是否在途(防止重复排派发; RebuildFontOptions 会把它置 false 作废)</summary>
    private bool _fontBatchRunning;
    private int _fontBatchCursor;

    /// <summary>
    /// 字体下拉数据源。首次访问只建"默认 / 已导入 / 当前系统字体"这几项 ——
    /// 全表枚举要上百毫秒, 推迟到用户真正展开下拉时再做(见 EnsureAllFontOptions)。
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<FontOption> FontOptions
    {
        get { EnsureFontOptions(); return _fontOptions; }
    }

    private void EnsureFontOptions()
    {
        if (_fontOptionsBuilt) return;
        _fontOptionsBuilt = true;
        RebuildFontOptions();
    }

    /// <summary>
    /// 展开字体下拉时调用: 把系统字体全表分批补进 <see cref="FontOptions"/>。
    ///
    /// ★ 为什么不在打开设置页时做: 枚举全部系统字体 + 为每一项建 FontFamily 实测上百毫秒
    ///   (见 UiFont.SystemFonts 的说明), 是“点设置页卡一下”的来源。多数用户只是路过设置页,
    ///   真正要改字体的人才会展开这份全表。
    /// ★ 每批 24 项: 一次 Add 一两百项会让下拉弹出/滚动掉帧。
    /// </summary>
    public void EnsureAllFontOptions()
    {
        EnsureFontOptions();
        if (_allFontOptionsLoaded || _fontBatchRunning) return;
        _fontBatchRunning = true;
        _fontBatchCursor = 0;
        // 第一批也排到 Background: 枚举全表要上百毫秒, 不能让它卡在 DropDownOpened
        // 的输入事件里(否则下拉弹出本身会顿一下)。没有 Application(测试宿主)时直接跑。
        if (System.Windows.Application.Current is { } app)
            app.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background, new Action(AppendFontBatch));
        else
            AppendFontBatch();
    }

    private void AppendFontBatch()
    {
        if (!_fontBatchRunning) return;   // RebuildFontOptions 作废了在途批次
        using var _diagScope = DiagnosticsState.BeginUiOperation("枚举系统字体");
        var fonts = UiFont.SystemFonts;   // 枚举一次, 进程级缓存
        const int batchSize = 24;
        var added = 0;
        while (_fontBatchCursor < fonts.Count && added < batchSize)
        {
            var (source, display) = fonts[_fontBatchCursor++];
            if (_fontOptions.Any(o => string.Equals(o.Stored, source, StringComparison.OrdinalIgnoreCase)))
                continue;
            _fontOptions.Add(new FontOption(display, source, new FontFamily(UiFont.BuildSystemSource(source))));
            added++;
        }

        if (_fontBatchCursor < fonts.Count)
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background, new Action(AppendFontBatch));
            return;
        }
        _allFontOptionsLoaded = true;
        _fontBatchRunning = false;
    }

    /// <summary>
    /// 重建下拉: 「默认」+ 当前导入的字体(若有) + 当前系统字体(若有) (+ 已展开时的全表)。
    /// ★ 每一项用自己的字体渲染(Preview) —— 所见即所得, 不用逐个试。
    /// </summary>
    private void RebuildFontOptions()
    {
        // 作废可能已排队的批次; 重建后按“之前是否已展开”决定要不要重新补全表
        var wasLoaded = _allFontOptionsLoaded;
        _fontBatchRunning = false;
        _allFontOptionsLoaded = false;

        _fontOptions.Clear();
        _fontOptions.Add(new FontOption("默认", "", UiFont.DefaultFamily));

        var stored = Svc.Settings.UiFontFamily;
        var (kind, name) = UiFont.ParseStored(stored);
        if (kind == UiFont.StoredKind.File &&
            UiFont.TryGetImport(name, out var importFamily, out var importDisplay))
        {
            _fontOptions.Add(new FontOption(importDisplay + "（已导入）", stored, importFamily));
        }
        else if (kind == UiFont.StoredKind.System && name.Length > 0)
        {
            // 当前生效的系统字体必须马上在列表里, 否则 SelectedItem 会变成空。
            // 直接用 UiFont.Current(已解析好的 FontFamily), 不再为拿显示名去枚举全表。
            _fontOptions.Add(new FontOption(UiFont.CurrentDisplay, stored, UiFont.Current));
        }

        if (wasLoaded) EnsureAllFontOptions();
    }

    /// <summary>
    /// 当前选中的字体项(字符串投影思路同 ThemeSelected: 存储层没有变化通知, 靠显式推)。
    /// getter 按存储值在列表里找; 找不到(理论上不会, 存储值已清洗)回落「默认」。
    /// </summary>
    public FontOption? FontSelected
    {
        get
        {
            EnsureFontOptions();
            var stored = Svc.Settings.UiFontFamily;
            return _fontOptions.FirstOrDefault(o => string.Equals(o.Stored, stored, StringComparison.Ordinal))
                   ?? _fontOptions[0];
        }
        set
        {
            if (value == null) return;
            if (string.Equals(value.Stored, Svc.Settings.UiFontFamily, StringComparison.Ordinal)) return;
            var hadImport = HasImportOption;
            Svc.Settings.SetUiFont(value.Stored);
            // 「已导入」项的存在性变了才重建(从导入字体切到系统字体时它该消失, 文件也已被清理);
            // 其余情况不动集合 —— 避免下拉正在选择时做无谓的 Clear/Add。
            var wantImport = UiFont.ParseStored(Svc.Settings.UiFontFamily).Kind == UiFont.StoredKind.File;
            if (hadImport != wantImport) RebuildFontOptions();
            RaiseFontChanged();
        }
    }

    private bool HasImportOption => _fontOptions.Any(o =>
        o.Stored.StartsWith(UiFont.FilePrefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>是否用的默认字体(决定「恢复默认」按钮是否可点)</summary>
    public bool IsDefaultFont => Svc.Settings.UiFontFamily.Length == 0;

    /// <summary>字体行说明: 当前生效的字体名 + 作用范围(弹幕跟随、图标不受影响)</summary>
    public string FontHint => IsDefaultFont
        ? (UiFont.HasBuiltinFonts
            ? "默认字体（抖音美好体 / HarmonyOS Sans）；弹幕跟随同一字体，图标不受影响"
            : "默认字体（系统字体：微软雅黑）；弹幕跟随同一字体，图标不受影响")
        : $"当前：{UiFont.CurrentDisplay}；弹幕跟随同一字体，图标不受影响";

    /// <summary>导入字体文件(.ttf / .otf / .ttc): 复制到数据目录, 无需安装到系统</summary>
    public ICommand ImportFontCommand { get; }

    /// <summary>恢复默认字体</summary>
    public ICommand ResetFontCommand { get; }

    /// <summary>强类型引用: 可用性随 IsDefaultFont 变, 状态变化时要显式 RaiseCanExecuteChanged</summary>
    private RelayCommand? _resetFontCommand;

    private void ImportFont()
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择字体文件",
                Filter = "字体文件 (*.ttf;*.otf;*.ttc)|*.ttf;*.otf;*.ttc",
                Multiselect = false
            };
            if (dialog.ShowDialog() != true) return;

            var stored = UiFont.ImportFile(dialog.FileName, out var display);
            if (stored == null)
            {
                Svc.Toast.Show("导入失败: 不是可用的字体文件(支持 .ttf / .otf / .ttc)");
                return;
            }
            Svc.Settings.SetUiFont(stored);
            RebuildFontOptions();   // 把新导入的项加进下拉
            RaiseFontChanged();
            Svc.Toast.Show($"已导入并启用字体: {display}");
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("导入字体失败: " + ex.Message);
        }
    }

    private void ResetFont()
    {
        Svc.Settings.SetUiFont("");
        RebuildFontOptions();   // 移除「已导入」项(文件已由存储层清理)
        RaiseFontChanged();
    }

    /// <summary>换字体后一整组相关属性都要通知一遍(思路同 RaiseAccentChanged)</summary>
    private void RaiseFontChanged()
    {
        OnPropertyChanged(nameof(FontSelected));
        OnPropertyChanged(nameof(FontHint));
        OnPropertyChanged(nameof(IsDefaultFont));
        _resetFontCommand?.RaiseCanExecuteChanged();
    }
    // ----------------- 骨架屏动效 -----------------

    /// <summary>
    /// 骨架屏占位动效是否跟随系统「动画效果」(默认)。
    ///
    /// ★ 三档做成三颗 RadioButton(与「窗口背景材质」「主题色来源」同一套 SegmentRadioStyle),
    ///   这个坑在 IsMaterialNone 那组已经踩过并写在注释里, 这里照抄同一套写法。
    /// </summary>
    public bool IsSkeletonMotionFollowSystem
    {
        get => Svc.Settings.SkeletonMotionMode == SkeletonMotionMode.FollowSystem;
        set { if (!value || IsSkeletonMotionFollowSystem) return; ApplySkeletonMotion(SkeletonMotionMode.FollowSystem); }
    }

    /// <summary>骨架动效: 总是播放(系统关掉动画时也播)。</summary>
    public bool IsSkeletonMotionAlways
    {
        get => Svc.Settings.SkeletonMotionMode == SkeletonMotionMode.Always;
        set { if (!value || IsSkeletonMotionAlways) return; ApplySkeletonMotion(SkeletonMotionMode.Always); }
    }

    /// <summary>骨架动效: 从不播放(骨架静止显形, 也不做淡出)。</summary>
    public bool IsSkeletonMotionNever
    {
        get => Svc.Settings.SkeletonMotionMode == SkeletonMotionMode.Never;
        set { if (!value || IsSkeletonMotionNever) return; ApplySkeletonMotion(SkeletonMotionMode.Never); }
    }

    /// <summary>当前档位的说明(用户一眼知道选了会怎样)。</summary>
    public string SkeletonMotionHint => Svc.Settings.SkeletonMotionMode switch
    {
        SkeletonMotionMode.Always => "加载时占位块持续呼吸, 即使系统已关闭动画效果",
        SkeletonMotionMode.Never => "占位块静止显示, 不做呼吸也不做淡出 —— 最省电, 适合低配机",
        _ => Svc.Settings.SkeletonMotionMode == SkeletonMotionMode.FollowSystem
             ? "跟随系统「辅助功能 → 视觉效果 → 动画效果」开关; 系统关掉时占位块静止"
             : "跟随系统「动画效果」开关",
    };

    private void ApplySkeletonMotion(SkeletonMotionMode mode)
    {
        Svc.Settings.SetSkeletonMotionMode(mode);
        // 组里被取消选中的那两项也要跟着刷新
        OnPropertyChanged(nameof(IsSkeletonMotionFollowSystem));
        OnPropertyChanged(nameof(IsSkeletonMotionAlways));
        OnPropertyChanged(nameof(IsSkeletonMotionNever));
        OnPropertyChanged(nameof(SkeletonMotionHint));
    }
}

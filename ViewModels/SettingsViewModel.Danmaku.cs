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
    public bool DanmakuEnabled
    {
        get => Svc.Settings.DanmakuEnabled;
        set
        {
            Svc.Settings.UpdateDanmakuSettings(value, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter);
            OnPropertyChanged();
        }
    }

    /// <summary>弹幕显示区域占比(25~100)</summary>
    public int DanmakuAreaPercent
    {
        get => Svc.Settings.DanmakuAreaPercent;
        set
        {
            Svc.Settings.UpdateDanmakuSettings(Svc.Settings.DanmakuEnabled, value, Svc.Settings.DanmakuSmartFilter);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DanmakuAreaText));
        }
    }

    public string DanmakuAreaText => $"画面上方 {DanmakuAreaPercent}%";

    // ---- 外观三项: 不透明度 / 字号 / 速度(2026-10-12 新增) ----
    //
    // ★ 三个属性写法与上面的 DanmakuAreaPercent 完全一致: 只把"自己这一项"作为可选覆盖
    //   传给存储层, 其余传 null(= 不改)。这样加新字段时不需要回头改这些调用点。

    /// <summary>弹幕不透明度(20~100)。低于 100 时弹幕会半透明, 白字压亮画面不再晃眼。</summary>
    public int DanmakuOpacityPercent
    {
        get => Svc.Settings.DanmakuOpacityPercent;
        set
        {
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
                opacityPercent: value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DanmakuOpacityText));
        }
    }

    public string DanmakuOpacityText => $"{DanmakuOpacityPercent}%";

    /// <summary>弹幕字号倍率(50~300)。★ 改了会连带泳道高一起变, 见 PlayerWindow.DanmakuLaneRatio</summary>
    public int DanmakuFontScalePercent
    {
        get => Svc.Settings.DanmakuFontScalePercent;
        set
        {
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
                fontScalePercent: value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DanmakuFontScaleText));
        }
    }

    /// <summary>
    /// 字号的人话描述。倍率直接印成 "150%" 不好懂 —— 玩家关心的是"比默认大多少/小多少"。
    /// </summary>
    public string DanmakuFontScaleText
    {
        get
        {
            var p = DanmakuFontScalePercent;
            if (p == 100) return "默认大小";
            return p > 100 ? $"放大到 {p}%" : $"缩小到 {p}%";
        }
    }

    /// <summary>弹幕速度档位(0 最慢 ~ 4 最快)</summary>
    public int DanmakuSpeedLevel
    {
        get => Svc.Settings.DanmakuSpeedLevel;
        set
        {
            var v = Math.Clamp(value,
                BiliDesk.Helpers.DanmakuMotion.MinSpeedLevel, BiliDesk.Helpers.DanmakuMotion.MaxSpeedLevel);
            if (v == Svc.Settings.DanmakuSpeedLevel) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
                speedLevel: v);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DanmakuSpeedText));
        }
    }

    public string DanmakuSpeedText => BiliDesk.Helpers.DanmakuMotion.SpeedLabel(DanmakuSpeedLevel);

    /// <summary>
    /// 弹幕是否带半透明圆角胶囊底衬(2026-11-05 新增)。
    ///
    /// ★ 默认开: 纯白字压在明亮画面上会看不清, 底衬正是为了解决这个问题。
    ///   关掉就回到 2026-10-07 之后的纯文字观感(那时用户明确要求去掉长方形底衬)。
    /// ★ 走"只把自己这一项作为可选覆盖传下去"的写法, 与上面三个外观项完全一致。
    /// </summary>
    public bool DanmakuPillBackground
    {
        get => Svc.Settings.DanmakuPillBackground;
        set
        {
            if (value == Svc.Settings.DanmakuPillBackground) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
                pillBackground: value);
            OnPropertyChanged();
        }
    }

    // ---- 弹幕文字效果: 重墨 / 描边 / 45°投影 / 关 ----
    //
    // ★ 写法与下面的"速度五档"完全一致: RadioButton 的 IsChecked 是 bool, 枚举是四档,
    //   中间没有现成转换器, 所以每个档位给一个"读枚举、判等号、转发 setter"的投影属性。
    //   四条都走 SetDanmakuTextEffect, 落库与广播只有一处。

    /// <summary>是否选中「重墨」</summary>
    public bool DanmakuTextEffectIsHeavyInk
    {
        get => Svc.Settings.DanmakuTextEffect == Helpers.DanmakuTextEffect.HeavyInk;
        set { if (value) SetDanmakuTextEffect(Helpers.DanmakuTextEffect.HeavyInk); }
    }

    /// <summary>是否选中「描边」(默认档)</summary>
    public bool DanmakuTextEffectIsOutline
    {
        get => Svc.Settings.DanmakuTextEffect == Helpers.DanmakuTextEffect.Outline;
        set { if (value) SetDanmakuTextEffect(Helpers.DanmakuTextEffect.Outline); }
    }

    /// <summary>是否选中「45°投影」</summary>
    public bool DanmakuTextEffectIsShadow45
    {
        get => Svc.Settings.DanmakuTextEffect == Helpers.DanmakuTextEffect.Shadow45;
        set { if (value) SetDanmakuTextEffect(Helpers.DanmakuTextEffect.Shadow45); }
    }

    /// <summary>是否选中「关」(纯文字)</summary>
    public bool DanmakuTextEffectIsOff
    {
        get => Svc.Settings.DanmakuTextEffect == Helpers.DanmakuTextEffect.Off;
        set { if (value) SetDanmakuTextEffect(Helpers.DanmakuTextEffect.Off); }
    }

    /// <summary>切档: 走 UpdateDanmakuSettings 的可选参数, 然后把四个选中态一起刷新。</summary>
    private void SetDanmakuTextEffect(Helpers.DanmakuTextEffect effect)
    {
        if (effect == Svc.Settings.DanmakuTextEffect) return;
        Svc.Settings.UpdateDanmakuSettings(
            Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
            textEffect: effect);
        OnPropertyChanged(nameof(DanmakuTextEffectIsHeavyInk));
        OnPropertyChanged(nameof(DanmakuTextEffectIsOutline));
        OnPropertyChanged(nameof(DanmakuTextEffectIsShadow45));
        OnPropertyChanged(nameof(DanmakuTextEffectIsOff));
    }

    /// <summary>速度可选值的文案列表(给播放器里的说明文案复用)</summary>
    public string[] DanmakuSpeedOptions => BiliDesk.Helpers.DanmakuMotion.SpeedLevelLabels;

    // ---- 五个档位各自的"选中态" ----
    //
    // ★ 为什么是 5 个 bool 属性而不是把 int 档位绑进 RadioButtonGroup:
    //   RadioButton 的 IsChecked 是 bool, 档位是 int, 中间隔着一个不存在的转换器。
    //   那种写法(Slider→int 直绑)在这里会静默失灵, 而且失效时不报任何错。
    //   5 个属性各自"读档位、判等号、转发 setter", 选中逻辑一眼可读, 也好加档。
    //   命名末尾用数字而不是名字: 档位号与 DanmakuSpeedLevel 的值必须一一对应。

    /// <summary>是否选中「慢」档(档位 0)。set 为 true 时把档位设成 0。</summary>
    public bool DanmakuSpeedIs0 { get => IsSpeed(0); set { if (value) SetSpeed(0); } }

    /// <summary>是否选中「较慢」档(档位 1)</summary>
    public bool DanmakuSpeedIs1 { get => IsSpeed(1); set { if (value) SetSpeed(1); } }

    /// <summary>是否选中「适中」档(档位 2)</summary>
    public bool DanmakuSpeedIs2 { get => IsSpeed(2); set { if (value) SetSpeed(2); } }

    /// <summary>是否选中「较快」档(档位 3)</summary>
    public bool DanmakuSpeedIs3 { get => IsSpeed(3); set { if (value) SetSpeed(3); } }

    /// <summary>是否选中「极快」档(档位 4)</summary>
    public bool DanmakuSpeedIs4 { get => IsSpeed(4); set { if (value) SetSpeed(4); } }

    private bool IsSpeed(int level) => DanmakuSpeedLevel == level;

    /// <summary>切档: 走 DanmakuSpeedLevel 的 setter, 然后把五个选中态一起刷新</summary>
    private void SetSpeed(int level)
    {
        DanmakuSpeedLevel = level;
        OnPropertyChanged(nameof(DanmakuSpeedIs0));
        OnPropertyChanged(nameof(DanmakuSpeedIs1));
        OnPropertyChanged(nameof(DanmakuSpeedIs2));
        OnPropertyChanged(nameof(DanmakuSpeedIs3));
        OnPropertyChanged(nameof(DanmakuSpeedIs4));
    }


    public bool DanmakuSmartFilter
    {
        get => Svc.Settings.DanmakuSmartFilter;
        set
        {
            Svc.Settings.UpdateDanmakuSettings(Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, value);
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 弹幕关键词屏蔽(用户手写黑名单)—— **2026-11-05 已删除这个功能**。
    ///
    /// ★ 为什么删: 关键词黑名单要用户自己手写词表, 命中率低、维护成本高, 而"智能屏蔽"
    ///   (超长弹幕 + 刷屏弹幕)已经覆盖了绝大多数真实场景。列表侧的"标题/UP 屏蔽"
    ///   仍在首页那套面板里(那是另一套东西, 见 Helpers/Ui/FilterService)。
    /// ★ 删的时候是**整条链路**一起删的: 设置项 + 存储字段 + 解析器 + 播放器过滤分支,
    ///   只删界面会让"老配置里的关键词"变成看不见却仍生效的幽灵设置。
    /// </summary>

    // ---- 弹幕类型过滤(滚动/固定/彩色/高级) ----
    // 四个属性写法完全一致, 只是把"自己这一项"作为可选覆盖传给存储层 ——
    // UpdateDanmakuSettings 的其余参数传 null 表示"不改那一项",
    // 所以这里不需要把别的开关再抄一遍(抄了反而会在加字段时漏掉)。

    /// <summary>滚动弹幕(mode 1/2/3/6)</summary>
    public bool DanmakuFilterScroll
    {
        get => Svc.Settings.DanmakuFilterScroll;
        set
        {
            if (value == Svc.Settings.DanmakuFilterScroll) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent,
                Svc.Settings.DanmakuSmartFilter, filterScroll: value);
            OnPropertyChanged(nameof(DanmakuTypeFilterHint));
            OnPropertyChanged();
        }
    }

    /// <summary>固定弹幕(顶部/底部)</summary>
    public bool DanmakuFilterFixed
    {
        get => Svc.Settings.DanmakuFilterFixed;
        set
        {
            if (value == Svc.Settings.DanmakuFilterFixed) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent,
                Svc.Settings.DanmakuSmartFilter, filterFixed: value);
            OnPropertyChanged(nameof(DanmakuTypeFilterHint));
            OnPropertyChanged();
        }
    }

    /// <summary>彩色弹幕(按颜色过滤, 与 DanmakuColorful 的"是否上色"不同)</summary>
    public bool DanmakuFilterColorful
    {
        get => Svc.Settings.DanmakuFilterColorful;
        set
        {
            if (value == Svc.Settings.DanmakuFilterColorful) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent,
                Svc.Settings.DanmakuSmartFilter, filterColorful: value);
            OnPropertyChanged(nameof(DanmakuTypeFilterHint));
            OnPropertyChanged();
        }
    }

    /// <summary>高级弹幕(mode 7/8/9)</summary>
    public bool DanmakuFilterAdvanced
    {
        get => Svc.Settings.DanmakuFilterAdvanced;
        set
        {
            if (value == Svc.Settings.DanmakuFilterAdvanced) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent,
                Svc.Settings.DanmakuSmartFilter, filterAdvanced: value);
            OnPropertyChanged(nameof(DanmakuTypeFilterHint));
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 类型过滤的说明文案(四个开关上方的提示)。
    /// 全部打开时说"不过滤", 这样用户一眼知道当前是默认态。
    /// </summary>
    public string DanmakuTypeFilterHint =>
        Svc.Settings.DanmakuFilterScroll && Svc.Settings.DanmakuFilterFixed
        && Svc.Settings.DanmakuFilterColorful && Svc.Settings.DanmakuFilterAdvanced
            ? "当前显示全部类型; 关掉某一类即可把它从画面里去掉"
            : "只显示已选中的类型";
}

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
    /// <summary>快捷键 Tab 的分组数据(首次访问时构建, 与字体下拉同一套懒加载思路)</summary>
    public System.Collections.ObjectModel.ObservableCollection<ShortcutGroupViewModel> ShortcutGroups
    {
        get { EnsureShortcutGroups(); return _shortcutGroups; }
    }

    /// <summary>全部恢复默认(只在有覆盖项时可点)</summary>
    public ICommand ResetAllShortcutsCommand { get; }

    private void EnsureShortcutGroups()
    {
        if (_shortcutGroupsBuilt) return;
        _shortcutGroupsBuilt = true;
        RebuildShortcutGroups();
    }

    private void RebuildShortcutGroups()
    {
        _shortcutGroups.Clear();
        foreach (var groupTitle in ShortcutCatalog.Groups)
        {
            var items = ShortcutCatalog.All
                .Where(d => d.Group == groupTitle)
                .Select((d, index) => new ShortcutItemViewModel(this, d, index == 0))
                .ToList();
            if (items.Count > 0)
                _shortcutGroups.Add(new ShortcutGroupViewModel(groupTitle, items));
        }
    }

    /// <summary>改绑一项(空串 = 清空)。失败原因交给行 VM 弹 Toast。</summary>
    internal bool TryAssignShortcut(ShortcutItemViewModel item, string? raw, out string error)
    {
        if (!Svc.Shortcuts.TryAssign(item.Action, raw, out error)) return false;
        RefreshShortcutRows();
        return true;
    }

    /// <summary>单项恢复默认</summary>
    internal void ResetShortcut(ShortcutItemViewModel item)
    {
        Svc.Shortcuts.Reset(item.Action);
        RefreshShortcutRows();
    }

    private void ResetAllShortcuts()
    {
        Svc.Shortcuts.ResetAll();
        RefreshShortcutRows();
        Svc.Toast.Show("已恢复默认快捷键");
    }

    /// <summary>
    /// 改绑/重置后刷新所有行。★ 不能只刷当前行: 一条覆盖项可能让出/占用另一个默认键
    /// (例如把「静音」改成 K 后, 原本用 K 的自定义项会被校验拦下, 但显示必须一致)。
    /// </summary>
    private void RefreshShortcutRows()
    {
        foreach (var group in _shortcutGroups)
            foreach (var item in group.Items)
                item.RaiseGestureChanged();
        _resetAllShortcutsCommand?.RaiseCanExecuteChanged();
    }

    // ---------------- 鼠标侧键翻页(2026-12-15) ----------------
    //
    // 侧键不是键盘键, 进不了 ShortcutCatalog(那套只认 Key 枚举); 这里单独一组:
    // 一个总开关 + 两个方向各自选鼠标键。规则/清洗在 Helpers.SideKeyNavigationPolicy,
    // 落盘在 SettingsStore, 主窗口在鼠标按下时现读 —— 改完立即生效。

    private static readonly IReadOnlyList<SideKeyChoice> SideKeyChoices = SideKeyNavigationPolicy.CreateChoices();

    /// <summary>鼠标侧键翻页总开关(默认开)。关闭后侧键不再翻页, 但保留各方向已选的键。</summary>
    public bool SideKeyNavigationEnabled
    {
        get => Svc.Settings.SideKeyNavigationEnabled;
        set
        {
            if (value == Svc.Settings.SideKeyNavigationEnabled) return;
            Svc.Settings.SetSideKeyNavigationEnabled(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SideKeyNavigationHint));
        }
    }

    /// <summary>开关下面那行说明: 关闭时明确告诉用户侧键不再翻页。</summary>
    public string SideKeyNavigationHint => Svc.Settings.SideKeyNavigationEnabled
        ? "用鼠标侧键(默认后侧键返回、前侧键前进)在页面历史里后退 / 前进"
        : "已关闭: 鼠标侧键不再翻页; 各方向选过的按键会保留, 重新打开即恢复";

    /// <summary>两个下拉框共用的鼠标键选项(含「不使用」)。</summary>
    public IReadOnlyList<SideKeyChoice> SideKeyButtonOptions => SideKeyChoices;

    /// <summary>「返回上一页」当前选择的鼠标键。</summary>
    public SideKeyChoice SideKeyBackSelected
    {
        get => FindSideKeyChoice(Svc.Settings.SideKeyBackButton, SideKeyButton.XButton1);
        set
        {
            if (value == null || Svc.Settings.SideKeyBackButton == value.Token) return;
            Svc.Settings.SetSideKeyBackButton(value.Token);
            OnPropertyChanged();
        }
    }

    /// <summary>「前进下一页」当前选择的鼠标键。</summary>
    public SideKeyChoice SideKeyForwardSelected
    {
        get => FindSideKeyChoice(Svc.Settings.SideKeyForwardButton, SideKeyButton.XButton2);
        set
        {
            if (value == null || Svc.Settings.SideKeyForwardButton == value.Token) return;
            Svc.Settings.SetSideKeyForwardButton(value.Token);
            OnPropertyChanged();
        }
    }

    private static SideKeyChoice FindSideKeyChoice(string? token, SideKeyButton fallback)
    {
        var parsed = SideKeyNavigationPolicy.ParseToken(token, fallback);
        var canonical = SideKeyNavigationPolicy.ToToken(parsed);
        return SideKeyChoices.FirstOrDefault(c => string.Equals(c.Token, canonical, StringComparison.Ordinal))
               ?? SideKeyChoices[0];
    }
}

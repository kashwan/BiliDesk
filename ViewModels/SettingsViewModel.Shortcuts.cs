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
}

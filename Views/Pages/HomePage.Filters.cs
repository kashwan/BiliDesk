using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

public partial class HomePage : UserControl, IRefreshable
{
    /// <summary>
    /// 把首页的三个列表纳入全局屏蔽。
    /// 只挂一次(FilterService 内部会去重), 放在 Loaded 里是因为 DataContext 要等外部赋值。
    /// </summary>
    private void AttachFilterViews()
    {
        if (Vm == null) return;
        // ★ 2026-11-20: 传"这一面墙现在是否真的在显示" —— 四个 tab 常驻, 但一次只显示一个。
        //   隐藏 tab 的墙有几百个卡片容器, 规则一变就 Refresh 会同步销毁/重建整墙;
        //   现在它只记账, 切到那个 tab 时再由 FilterService.RequestPendingRefresh 补刷。
        FilterService.Instance.Attach(Vm.RecommendItems,
            isActive: () => IsVisible && Vm?.IsRecommendTab == true);
        FilterService.Instance.Attach(Vm.PopularItems,
            isActive: () => IsVisible && Vm?.IsPopularTab == true);
        FilterService.Instance.Attach(Vm.LiveItems,
            isActive: () => IsVisible && Vm?.IsLiveTab == true);
    }

    private void OnFilterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FilterService.HasFilter)) RefreshFilterButton();
    }

    /// <summary>有屏蔽条件时按钮变强调色, 让用户知道"现在看到的列表是被挡过内容的"</summary>
    private void RefreshFilterButton()
    {
        if (BtnFilter == null) return;
        var on = FilterService.Instance.HasFilter;
        BtnFilter.Foreground = on
            ? (System.Windows.Media.Brush)FindResource("AccentTextBrush")
            : (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        BtnFilter.ToolTip = on ? "屏蔽内容(已启用): " + FilterService.Instance.Description
                               : "屏蔽内容(标题 / UP 主)";
    }

    /// <summary>
    /// 筛选弹层「点一下展开, 再点一下收起」的接线。
    ///
    /// ★ StaysOpen=False 的 WPF 弹层在用户点入口按钮时, 会在 **MouseDown 阶段先自动收起**
    ///   (对弹层而言那是"外部点击"), 等 Click 到达时 IsOpen 恒为 false ——
    ///   只写 `IsOpen = !IsOpen` 就会永远走"展开"分支, 这正是"再次点击不关闭"的原因。
    /// ★ 两层防线(与播放器弹层同一套):
    ///   ① PreviewMouseLeftButtonDown 到达时弹层还开着 → 直接收起并吞掉这一下;
    ///   ② WPF 已经先收起 → 用 IsOpen 变更回调记下"光标正压在按钮上"的收起时刻,
    ///      Click 时由 <see cref="PopupToggle.Decide"/> 认出这是同一次点击, 保持收起。
    /// ★ 用 GetCursorPos + PointToScreen(屏幕物理像素)而不是 IsMouseOver:
    ///   弹层握着鼠标捕获时, 入口按钮的 IsMouseOver 未必及时更新。
    /// </summary>
    private void HookFilterPopupToggle()
    {
        // HomePage 实例被 MainWindow 长期缓存(生命周期等同于应用), 这里的订阅无需退订。
        var descriptor = DependencyPropertyDescriptor.FromProperty(
            Popup.IsOpenProperty, typeof(Popup));
        EventHandler onIsOpenChanged = (_, _) =>
        {
            if (FilterPopup.IsOpen) return;
            // 点别处 / 点面板里的按钮 / Esc 引起的收起不记, 否则下次点筛选会被误吞一下。
            if (CursorHitTest.IsOver(BtnFilter)) _filterPopupClosedAt = Environment.TickCount64;
        };
        descriptor.AddValueChanged(FilterPopup, onIsOpenChanged);

        BtnFilter.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!FilterPopup.IsOpen) return;
            FilterPopup.IsOpen = false;
            // 这一下已经被我们吞掉, 不会再走 Click —— 清掉刚记下的收起时刻,
            // 让用户紧接着再点一次时能立刻重新展开(不被 350ms 抑制窗口误吞)。
            _filterPopupClosedAt = null;
            e.Handled = true;
        };
    }

    private void OnFilterClick(object sender, RoutedEventArgs e)
    {
        var action = PopupToggle.Decide(
            FilterPopup.IsOpen,
            _filterPopupClosedAt,
            Environment.TickCount64);

        switch (action)
        {
            case PopupToggle.Action.Close:
                FilterPopup.IsOpen = false;
                break;
            case PopupToggle.Action.StayClosed:
                // 这一下正是"再点一下收起": WPF 已在 MouseDown 阶段收起, 保持收起不重开
                break;
            default:
                FilterPopup.IsOpen = true;
                FilterTitleBox.Focus();
                break;
        }
    }

    private void OnClearFilterClick(object sender, RoutedEventArgs e)
    {
        FilterService.Instance.Clear();
        RefreshFilterButton();
    }

    /// <summary>面板里点某条规则的 ×: 只撤销这一条(含它带来的 UID 规则)</summary>
    private void OnRemoveFilterRuleClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: FilterRule rule })
            FilterService.Instance.RemoveRule(rule);
    }

    // ------------------------------------------------------------ 关键词标签(issue #98)

    /// <summary>添加关键词后清空输入框并留在原地, 方便连着加几个词。</summary>
    private void AddFilterKeywords(FilterRuleKind kind, TextBox box)
    {
        var raw = box.Text;
        if (string.IsNullOrWhiteSpace(raw)) { box.Focus(); return; }

        FilterService.Instance.AddKeywords(kind, raw);
        box.Clear();
        box.Focus();
    }

    /// <summary>回车 = 添加。不用为加一个词先把鼠标挪到「添加」按钮上。</summary>
    private void OnFilterTitleBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AddFilterKeywords(FilterRuleKind.TitleKeyword, FilterTitleBox);
    }

    private void OnFilterUpBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AddFilterKeywords(FilterRuleKind.UpKeyword, FilterUpBox);
    }

    private void OnAddTitleKeywordClick(object sender, RoutedEventArgs e)
        => AddFilterKeywords(FilterRuleKind.TitleKeyword, FilterTitleBox);

    private void OnAddUpKeywordClick(object sender, RoutedEventArgs e)
        => AddFilterKeywords(FilterRuleKind.UpKeyword, FilterUpBox);

    /// <summary>导入期间不要再点第二次(接口要翻页, 连点会叠出两轮请求)。</summary>
    private bool _importingBlacklist;

    /// <summary>
    /// 把当前登录账号的 B 站黑名单导入「已屏蔽的 UP 主」(issue #98)。
    /// ★ 幂等: 已存在的规则不重复加, 重复点击只会得到"都已经在列表里"。
    /// ★ 走 <see cref="FilterService.BlockUps"/> 批量入口: 500 条逐条加会刷 500 次全列表。
    /// </summary>
    private async void OnImportBlacklistClick(object sender, RoutedEventArgs e)
    {
        if (_importingBlacklist) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("请先登录后再导入 B 站黑名单");
            return;
        }

        _importingBlacklist = true;
        try
        {
            var (ok, err, data) = await Svc.Api.GetBlacklistAsync();
            if (!ok)
            {
                Svc.Toast.Show(err ?? "获取黑名单失败");
                return;
            }
            if (data.Count == 0)
            {
                Svc.Toast.Show("B 站黑名单是空的");
                return;
            }

            var added = FilterService.Instance.BlockUps(
                data.Select(x => new BlockedUpEntry { Mid = x.Mid, Name = x.Name }));
            RefreshFilterButton();
            Svc.Toast.Show(added > 0
                ? $"已从 B 站黑名单导入 {added} 个 UP 主"
                : "黑名单里的 UP 主都已经在屏蔽列表里了");
        }
        finally
        {
            _importingBlacklist = false;
        }
    }

    /// <summary>
    /// 屏蔽条件刚落到列表上。等这次布局跑完再判断"当前页内容够不够一屏",
    /// 不够就补下一页 —— 否则一键屏蔽十几个 UP 之后, 页面会停在一大片空白上。
    ///
    /// ★ 布局回调里若分帧填充还在进行, TriggerAutoLoad 的 fill.IsActive 闸门会先挡住 ——
    ///   这是对的: 屏蔽 Refresh 让 DeferredFill 回到填充态, 不能拿"半途的高度"判"不够一屏"。
    ///   等它填完抛出的 ScrollChanged 会再次走到补页判断, 那一拍才是真的"还缺内容"。
    /// </summary>
    private void OnFilterApplied()
    {
        if (!IsLoaded || !IsVisible) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!IsLoaded || !IsVisible || DataContext is not HomeViewModel vm) return;
            if (CurrentTabFromVm() is not { } tab) return;
            if (ScrollOf(tab) is not { } sv) return;
            _ = TriggerAutoLoad(sv, vm);
        }));
    }
}

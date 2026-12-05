using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 搜索结果里的一个用户 / UP 主(2026-11-06 新增, issue #47)。
/// 左键单击 → 在主窗口内容区里打开 TA 的主页。
/// </summary>
public partial class UserCard : UserControl
{
    /// <summary>本次左键手势是否从这一行上按下(issue #50)。</summary>
    private readonly PressPair _press = new();

    public UserCard()
    {
        InitializeComponent();
        // 容器复用/换数据时清掉手势标记, 避免上一行残留的"已按下"状态误开下一个用户。
        DataContextChanged += (_, _) => _press.Cancel();
    }

    private void OnCardPress(object sender, MouseButtonEventArgs e) => _press.Press();

    private void OnCardLeave(object sender, MouseEventArgs e) => _press.Cancel();

    private void OnOpen(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (!_press.Take()) return;

        if (DataContext is not SearchUserItem u || u.Mid <= 0) return;

        // 与搜索卡片/动态页左栏同一条路: 内嵌进主窗口, 自带返回按钮
        new NavigationDispatcher(Window.GetWindow(this)).OpenUserSpace(u.Mid.ToString());
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Services;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 用户行卡片的共用点击逻辑: 左键按下/抬起配对 + 打开 UP 主主页。
/// 具体从 DataContext 里取哪个模型、哪个 Mid, 由派生卡片决定。
/// </summary>
public class UserCardBase : UserControl
{
    private readonly PressPair _press = new();

    protected UserCardBase()
    {
        // 容器复用/换数据时清掉手势标记, 避免上一行残留的"已按下"状态误开下一个用户。
        DataContextChanged += (_, _) => _press.Cancel();
    }

    protected virtual bool TryGetUserId(out long mid)
    {
        mid = 0;
        return false;
    }

    protected void OnCardPress(object sender, MouseButtonEventArgs e) => _press.Press();

    protected void OnCardLeave(object sender, MouseEventArgs e) => _press.Cancel();

    protected void OnOpen(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (!_press.Take()) return;
        if (!TryGetUserId(out var mid)) return;

        // 与搜索卡片/动态页左栏同一条路: 内嵌进主窗口, 自带返回按钮
        new NavigationDispatcher(Window.GetWindow(this)).OpenUserSpace(mid.ToString());
    }
}

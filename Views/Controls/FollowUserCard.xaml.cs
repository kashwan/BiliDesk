using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 关注 / 粉丝列表里的一行(2026-11-18 新增, issue #90)。
/// 左键单击 → 在主窗口内容区里打开 TA 的主页。
///
/// ★ 与 <see cref="UserCard"/> 同款的"配对 Down"判定:
///   打开动作挂在 MouseLeftButtonUp 上, 而 Up 是按抬起坐标重新命中测试的 ——
///   窗口最大化/列表重排后, 同一个屏幕坐标可能落到另一行上。
///   没有配对 Down 的 Up 一律丢弃, 避免误打开别人的主页(issue #50 的教训)。
/// </summary>
public partial class FollowUserCard : UserCardBase
{
    public FollowUserCard() => InitializeComponent();

    protected override bool TryGetUserId(out long mid)
    {
        if (DataContext is FollowUser u && u.Mid > 0)
        {
            mid = u.Mid;
            return true;
        }
        mid = 0;
        return false;
    }
}

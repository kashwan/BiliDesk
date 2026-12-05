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
public partial class UserCard : UserCardBase
{
    public UserCard() => InitializeComponent();

    protected override bool TryGetUserId(out long mid)
    {
        if (DataContext is SearchUserItem u && u.Mid > 0)
        {
            mid = u.Mid;
            return true;
        }
        mid = 0;
        return false;
    }
}

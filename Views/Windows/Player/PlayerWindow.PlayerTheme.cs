using System.Windows;
using System.Windows.Controls;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Views;

/// <summary>
/// 播放器 · 顶栏右上角的播放器主题切换(太阳/月亮, 点了随时切)。
///
/// ★ 它改的是**播放器主题**(<see cref="ThemeService.PlayerChrome"/>): 控制栏、弹层、提示气泡、
///   聆听态画布那一整套深浅配色 —— 与「应用主题」(整个界面)是两件事。
///   与设置页「通用 → 外观 → 播放器主题」下拉框读写的是同一个配置。
/// ★ 点击写的是**显式**的 <see cref="PlayerChromeTheme.Light"/>/<see cref="PlayerChromeTheme.Dark"/>,
///   不写 FollowApp: 用户点这颗按钮就是在说"我要这个", 否则应用主题一变就被冲掉。
/// ★ 图标画的是**当前**状态(太阳 = 浅色 / 月亮 = 深色), 与顶栏其它按钮一致;
///   具体动作写在 ToolTip 里。
/// ★ 字形必须写在显式 TextBlock 上: 全局隐式 TextBlock 样式带 Foreground setter,
///   写 Button.Foreground 对字形无效。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    /// <summary>太阳(E706 Sunny): 当前是浅色播放器主题。</summary>
    private const string PlayerThemeLightGlyph = "\uE706";

    /// <summary>月亮(E708): 当前是深色播放器主题。★ 别换成 E70B —— 那是"一页折角的纸"。</summary>
    private const string PlayerThemeDarkGlyph = "\uE708";

    /// <summary>顶栏「播放器主题」按钮: 浅色 ↔ 深色, 点一次切一次。</summary>
    private void OnPlayerThemeToggleClick(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        // 判据用**解析后**的 IsPlayerChromeLight 而不是 PlayerChrome == FollowApp。
        var light = ThemeService.Instance.IsPlayerChromeLight;
        ThemeService.Instance.SetPlayerChrome(light ? PlayerChromeTheme.Dark : PlayerChromeTheme.Light);
        // SetPlayerChrome 同步触发 PlayerChromeChanged(→ UpdatePlayerThemeButton), 但别依赖顺序。
        UpdatePlayerThemeButton();
        Svc.Toast.Show(ThemeService.Instance.IsPlayerChromeLight ? "播放器主题: 浅色" : "播放器主题: 深色");
    }

    /// <summary>配色变化(播放器主题或应用主题)时同步图标与提示。</summary>
    private void OnPlayerThemeChanged()
    {
        UpdatePlayerThemeButton();
    }

    /// <summary>
    /// 同步顶栏「播放器主题」按钮的图标与提示(当前状态)。
    /// 幂等、可重复调用: 初始化(Loading)、配色变化、点击之后都会走这里。
    /// 按钮/字形还没建好时直接返回。
    /// </summary>
    private void UpdatePlayerThemeButton()
    {
        if (BtnPlayerTheme == null || PlayerThemeGlyph == null) return;
        var light = ThemeService.Instance.IsPlayerChromeLight;
        PlayerThemeGlyph.Text = light ? PlayerThemeLightGlyph : PlayerThemeDarkGlyph;
        BtnPlayerTheme.ToolTip = light
            ? "播放器主题: 浅色（点击切换到深色）"
            : "播放器主题: 深色（点击切换到浅色）";
    }
}

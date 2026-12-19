using System;
using System.IO;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「播放器主题」这个设置项的落点(移植上游 016b18c):
///   ① 设置里那一项从「控制栏配色」改名「播放器主题」, 并从「播放 → 播放页」搬到「通用 → 外观」;
///   ② 播放器顶栏右上角加一颗太阳/月亮, 点了随时切 —— 与设置页读写**同一个配置**。
///
/// ★ 断言只读源码文本(测试工程不引 WPF, 见 BiliDesk.Tests.csproj)。
/// </summary>
public class PlayerThemeEntryTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln, 无法定位仓库根");
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(RepoRoot, Path.Combine(parts)));

    private static string SettingsTabs() => Read("Views", "Pages", "Settings", "SettingsTabs.xaml");
    private static string PlayerXaml() => Read("Views", "Windows", "Player", "PlayerWindow.xaml");
    private static string ThemePartial() => Read("Views", "Windows", "Player", "PlayerWindow.PlayerTheme.cs");

    /// <summary>
    /// ★★ 设置项: 标题「播放器主题」, 而且必须在**通用**模板里(不是播放模板)。
    /// 判据用模板的先后位置: GeneralTabTemplate 在 PlaybackTabTemplate 之前。
    /// ★ 旧名字「控制栏配色」不许残留。
    /// </summary>
    [Fact]
    public void 设置项改名为播放器主题且落在通用页外观()
    {
        var xaml = SettingsTabs();
        var generalAt = xaml.IndexOf("GeneralTabTemplate", StringComparison.Ordinal);
        var playbackAt = xaml.IndexOf("PlaybackTabTemplate", StringComparison.Ordinal);
        Assert.True(generalAt > 0 && playbackAt > generalAt, "SettingsTabs.xaml 的模板顺序变了, 这条判据要重写");

        var titleAt = xaml.IndexOf("Text=\"播放器主题\"", StringComparison.Ordinal);
        Assert.True(titleAt > generalAt, "设置里找不到标题为「播放器主题」的行");
        Assert.True(titleAt < playbackAt, "「播放器主题」必须在「通用」模板里(现在跑到播放页去了)");
        Assert.DoesNotContain("Text=\"控制栏配色\"", xaml);
        var appearanceAt = xaml.IndexOf("Content=\"外观\"", StringComparison.Ordinal);
        Assert.True(appearanceAt > generalAt && appearanceAt < titleAt,
            "「播放器主题」应当排在「通用 → 外观」区块标题之后");
    }

    /// <summary>
    /// ★★★ 顶栏按钮: 存在、接了事件、字形是太阳/月亮两态。
    /// ★ 字形码位钉死: 太阳 U+E706, 月亮 U+E708(E70B 是一页纸, 不是月亮)。
    /// </summary>
    [Fact]
    public void 顶栏右上角有播放器主题切换按钮()
    {
        var xaml = PlayerXaml();
        Assert.Contains("x:Name=\"BtnPlayerTheme\"", xaml);
        Assert.Contains("Click=\"OnPlayerThemeToggleClick\"", xaml);
        Assert.Contains("x:Name=\"PlayerThemeGlyph\"", xaml);
        Assert.Contains("Text=\"&#xE706;\"", xaml);
        // 位置: 紧跟在「铺满窗口」右边 —— 在 BtnFillWindow 之后、上一集/下一集两箭头之前;
        // 当然也仍在窗口控制按钮之前。
        var fillAt = xaml.IndexOf("BtnFillWindow", StringComparison.Ordinal);
        var themeBtnAt = xaml.IndexOf("BtnPlayerTheme", StringComparison.Ordinal);
        var prevAt = xaml.IndexOf("BtnPrevVideo", StringComparison.Ordinal);
        var windowButtonsAt = xaml.IndexOf("<controls:WindowButtons", StringComparison.Ordinal);
        Assert.True(fillAt > 0 && themeBtnAt > fillAt, "播放器主题按钮应紧跟在「铺满窗口」右边");
        Assert.True(prevAt > themeBtnAt, "播放器主题按钮应排在「上一个视频」之前");
        Assert.True(windowButtonsAt > themeBtnAt, "播放器主题按钮应排在窗口控制按钮之前");

        var code = ThemePartial();
        Assert.Contains("PlayerThemeLightGlyph = \"\\uE706\"", code);
        Assert.Contains("PlayerThemeDarkGlyph = \"\\uE708\"", code);
        Assert.Contains("private void OnPlayerThemeToggleClick", code);
        Assert.Contains("private void UpdatePlayerThemeButton", code);
    }

    /// <summary>
    /// ★★★ 按钮与设置页必须读写**同一个配置**, 且按钮写的是**显式** Light/Dark。
    /// 写成 FollowApp 的话: 用户点"深色"之后, 应用主题一变播放器主题又被改回去。
    /// </summary>
    [Fact]
    public void 顶栏按钮写显式深浅且与设置页同一个配置()
    {
        var code = ThemePartial();
        Assert.Contains("ThemeService.Instance.SetPlayerChrome(", code);
        Assert.Contains("PlayerChromeTheme.Dark", code);
        Assert.Contains("PlayerChromeTheme.Light", code);
        Assert.DoesNotContain("PlayerChromeTheme.FollowApp", code);
        Assert.Contains("IsPlayerChromeLight", code);
    }
}

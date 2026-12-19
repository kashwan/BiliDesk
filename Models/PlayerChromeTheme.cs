namespace BiliDesk.Models;

/// <summary>播放器主题(控制栏 / 弹层 / 气泡 / OSD / 小窗栏等一整套)的配色模式。</summary>
public enum PlayerChromeTheme
{
    /// <summary>跟随应用深浅色主题(默认)</summary>
    FollowApp,

    /// <summary>始终深色(半透明深底 + 白字)</summary>
    Dark,

    /// <summary>始终浅色(白底 + 深字)</summary>
    Light
}

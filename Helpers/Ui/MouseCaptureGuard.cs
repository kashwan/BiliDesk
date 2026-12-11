using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace BiliDesk.Helpers;

/// <summary>
/// 鼠标捕获清理(2026-12-09, issue: 点评论区 @提及后"点哪又跳一次主页")。
///
/// ## 根因
/// 只读 RichTextBox 里的 Hyperlink 在 MouseLeftButtonDown 时捕获鼠标; 而 Up 事件被
/// 文本框截走 ⇒ 捕获会留下来。Win32 的鼠标捕获是全局的, 捕获留在链接/文本框上之后,
/// 之后所有点击都被重定向回它 —— 点主窗口任何位置都像在点那条 @链接, 连"返回"都点不动。
///
/// ## 为什么要集中到这里
/// 链接侧(RichTextBuilder)、导航入口(NavigationDispatcher)、主窗口开内嵌页、播放器关窗
/// 四个地方都要清一次: 有的路径因为"已经在看同一个主页"直接返回, 根本走不到链接侧的清理;
/// 有的则在窗口 Hide() 之后的隐藏期里捕获仍然有效。每个入口主动收一次, 互不依赖。
/// 释放失败不影响主流程(下一次点击会重新判定), 所以这里有意吞掉异常。
/// </summary>
public static class MouseCaptureGuard
{
    /// <summary>如果这个窗口(含其子树)正握着鼠标捕获, 就释放掉。不碰其它窗口的拖动。</summary>
    public static void ReleaseFrom(Window? window)
    {
        try
        {
            if (window == null) return;
            if (Mouse.Captured is not DependencyObject captured) return;
            if (ReferenceEquals(Window.GetWindow(captured), window))
                Mouse.Capture(null);
        }
        catch
        {
            // 释放失败不影响主流程
        }
    }

    /// <summary>如果捕获者是富文本链接/承载它的 RichTextBox, 就释放掉。</summary>
    public static void ReleaseFromRichTextLinks()
    {
        try
        {
            if (Mouse.Captured == null) return;
            if (Mouse.Captured is Hyperlink or RichTextBox)
            {
                Mouse.Capture(null);
                return;
            }
            if (Mouse.Captured is DependencyObject captured
                && VisualTreeUtil.FindAncestor<RichTextBox>(captured) != null)
            {
                Mouse.Capture(null);
            }
        }
        catch
        {
            // 释放失败不影响主流程
        }
    }
}

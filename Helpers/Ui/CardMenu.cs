using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace BiliDesk.Helpers;

/// <summary>卡片右键菜单的统一工厂(VideoCard / DynamicCard 共用)。</summary>
internal static class CardMenu
{
    public static MenuItem MakeItem(string header, string glyph, RoutedEventHandler onClick,
        string? toolTip = null)
    {
        var item = new MenuItem { Header = header };
        if (!string.IsNullOrEmpty(toolTip)) item.ToolTip = toolTip;
        item.Icon = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        item.Click += onClick;
        return item;
    }

    public static MenuItem MakeItem(string header, string glyph, Action onClick)
        => MakeItem(header, glyph, (_, _) => onClick());
}

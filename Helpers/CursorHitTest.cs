using System;
using System.Runtime.InteropServices;
using System.Windows;

namespace BiliDesk.Helpers;

/// <summary>
/// 光标是否落在某个 WPF 元素上。用 Win32 的屏幕物理像素(GetCursorPos + PointToScreen)
/// 而不是 IsMouseOver/命中测试: 判定常发生在弹层收起的回调里, 那时 WPF 的命中状态未必已刷新。
/// </summary>
internal static class CursorHitTest
{
    public static bool IsOver(FrameworkElement element)
    {
        try
        {
            if (!GetCursorPos(out var pt)) return false;
            var tl = element.PointToScreen(new Point(0, 0));
            var br = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            return pt.X >= tl.X && pt.X <= br.X && pt.Y >= tl.Y && pt.Y <= br.Y;
        }
        catch { return false; /* 元素已脱离可视树: 不记时刻即可 */ }
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint pt);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }
}

using System.Windows;
using System.Windows.Input;

namespace BiliDesk.Helpers;

/// <summary>把 "点窗口其它地方" 的 PreviewMouseDown 钩子挂到宿主窗口(搜索框共用)。</summary>
internal sealed class WindowMouseDownHook
{
    private Window? _window;
    private MouseButtonEventHandler? _handler;

    public void Attach(FrameworkElement owner, MouseButtonEventHandler handler)
    {
        var win = Window.GetWindow(owner);
        if (win == null || ReferenceEquals(win, _window)) return;
        Detach();
        _window = win;
        _handler = handler;
        win.PreviewMouseDown += handler;
    }

    public void Detach()
    {
        if (_window == null) return;
        if (_handler != null) _window.PreviewMouseDown -= _handler;
        _window = null;
        _handler = null;
    }
}

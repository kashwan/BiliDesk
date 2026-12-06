using System;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace BiliDesk.Helpers;

/// <summary>
/// 播放器 OSD(倍速/音量)的显示、停留与淡出。
/// ★ 顺序必须保留: 淡出 Completed 里先摘动画、把 Opacity 归位到 1, 再 Collapsed;
///   只 Collapsed 会让下一次淡入整块透明(见 PlayerWindow 的历史注释)。
/// </summary>
internal sealed class OsdFader
{
    private readonly FrameworkElement _osd;
    private readonly Func<bool> _closing;
    private DispatcherTimer? _timer;

    public OsdFader(FrameworkElement osd, Func<bool> closing)
    {
        _osd = osd;
        _closing = closing;
    }

    /// <summary>淡入并停留 <paramref name="hold"/>, 到点后自动淡出。</summary>
    public void Show(TimeSpan hold, bool clearAnimation)
    {
        ShowFadeIn(clearAnimation);
        _timer = new DispatcherTimer { Interval = hold };
        _timer.Tick += (_, _) =>
        {
            _timer?.Stop();
            _timer = null;
            if (_closing()) return;
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240))
            { FillBehavior = FillBehavior.Stop };
            fade.Completed += (_, _) =>
            {
                if (_closing() || _timer != null) return;
                _osd.BeginAnimation(UIElement.OpacityProperty, null);
                _osd.Opacity = 1;
                _osd.Visibility = Visibility.Collapsed;
            };
            _osd.BeginAnimation(UIElement.OpacityProperty, fade);
        };
        _timer.Start();
    }

    /// <summary>淡入并保持显示(长按倍速期间)。</summary>
    public void ShowPersistent(bool clearAnimation) => ShowFadeIn(clearAnimation);

    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
    }

    /// <summary>立刻收起(打断手势/关闭流程)。</summary>
    public void Hide()
    {
        Stop();
        _osd.BeginAnimation(UIElement.OpacityProperty, null);
        _osd.Opacity = 1;
        _osd.Visibility = Visibility.Collapsed;
    }

    private void ShowFadeIn(bool clearAnimation)
    {
        Stop();
        _osd.Visibility = Visibility.Visible;
        if (clearAnimation) _osd.BeginAnimation(UIElement.OpacityProperty, null);
        _osd.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(Math.Min(1.0, _osd.Opacity), 1, TimeSpan.FromMilliseconds(120)));
    }
}

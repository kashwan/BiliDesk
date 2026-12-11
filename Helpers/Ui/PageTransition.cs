using System;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace BiliDesk.Helpers;

/// <summary>
/// 主窗口切页过渡控制器, 全应用统一使用 Claude 网页式「新页内容快速淡入 + 8px 上浮」。
///
/// 旧页保持完整, 新页先在旧页遮挡下完成布局; 起播的同一拍换页并立即显示新页底色, 只让内容做入场。
/// 导航页与内嵌页共用同一套参数、视觉复位和取消逻辑, 不再保留第二套切页动画。
///
/// 性能约束:
///   · 只动画 Opacity 和 TranslateTransform.Y, 不做 Scale、BitmapCache、整页截图;
///   · 整个过渡同时只有一页参与动画, 卡片墙无需逐卡创建动画;
///   · 目标页布局仍由调用方在旧页遮挡下完成, 首次建页不会露出白底。
/// </summary>
public sealed class PageTransition
{
    private readonly ClaudePageTransition _strategy = ClaudePageTransition.Instance;
    private int _epoch;
    private UIElement? _outgoing;
    private UIElement? _incoming;
    private Action? _swap;
    private Action? _done;
    private DispatcherTimer? _safety;

    /// <summary>是否有过渡正在跑。</summary>
    public bool InFlight { get; private set; }

    /// <summary>过渡开始前调用: 在目标页 Visible + UpdateLayout 之前把它完全藏好。</summary>
    public void PrepareIncoming(UIElement page) => _strategy.PrepareIncoming(page);

    /// <summary>不播过渡地显示某一页时, 清掉可能残留的动画和位移。</summary>
    public void ResetVisual(UIElement page) => _strategy.ResetVisual(page);

    /// <summary>
    /// 播一次过渡。outgoing 必须在上层(ZIndex 更高), incoming 在下面且已经完成布局。
    /// swap 在起播同一拍调用(旧页退场、新页亮底色、内容开始入场);
    /// done 在整段过渡收尾后调用。
    /// </summary>
    public void Run(UIElement outgoing, UIElement incoming, Action swap, Action done)
    {
        StopSafety();

        var epoch = ++_epoch;
        InFlight = true;
        _outgoing = outgoing;
        _incoming = incoming;
        _swap = swap;
        _done = done;

        var strategy = _strategy;
        strategy.Run(outgoing, incoming,
            isCurrent: () => epoch == _epoch,
            swap: () =>
            {
                if (epoch != _epoch) return;
                swap();
            },
            done: () =>
            {
                if (epoch != _epoch) return;
                Complete();
            });

        // 窗口最小化/渲染被挂起时 Completed 可能不来。目标页在此之前一直不可点击,
        // 必须准时落定, 否则整页会像卡死。700ms 对 170ms 的动画是很宽的兜底余量。
        StartSafety(strategy.DurationMs + 700);
    }

    /// <summary>
    /// 内嵌页入场: 新页已完成布局且整页隐藏。与导航页共用 170ms / 8px 参数,
    /// 并复用同一套取消、兜底与复位逻辑。
    /// </summary>
    public void Enter(UIElement incoming, Action? done = null)
    {
        if (InFlight) FinishNow();

        var epoch = ++_epoch;
        InFlight = true;
        _incoming = incoming;
        _done = done;

        _strategy.Enter(incoming,
            isCurrent: () => epoch == _epoch,
            done: () =>
            {
                if (epoch == _epoch) Complete();
            });

        StartSafety(_strategy.DurationMs + 700);
    }

    private void StartSafety(int ms)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) =>
        {
            if (ReferenceEquals(timer, _safety)) Complete();
        };
        _safety = timer;
        timer.Start();
    }

    private void StopSafety()
    {
        if (_safety == null) return;
        _safety.Stop();
        _safety = null;
    }

    /// <summary>
    /// 立即结束当前过渡(连点导航时用), 把最终状态落定并调用 done。
    /// 先递增 epoch 作废策略里的 Completed 回调, 再统一复位两页。
    /// </summary>
    public void FinishNow()
    {
        if (!InFlight) return;
        _epoch++;
        Complete();
    }

    /// <summary>
    /// 不播动画、清掉可能挂着的过渡(首次显示窗口 / 强制跳页时用)。
    /// 不会调用 swap/done —— 调用方自己设置"当前页"。
    /// </summary>
    public void Cancel()
    {
        _epoch++;
        InFlight = false;
        StopSafety();

        var outgoing = _outgoing;
        var incoming = _incoming;
        _outgoing = _incoming = null;
        _swap = _done = null;

        if (outgoing != null) _strategy.ResetVisual(outgoing);
        if (incoming != null) _strategy.ResetVisual(incoming);
    }

    private void Complete()
    {
        if (!InFlight) return;
        StopSafety();

        // 兜底/立即结束时, 策略可能还没走到 swap, 这里补上以保证当前页记账正确。
        var swap = _swap;
        _swap = null;
        swap?.Invoke();

        var outgoing = _outgoing;
        var incoming = _incoming;
        var done = _done;
        _outgoing = _incoming = null;
        _done = null;
        InFlight = false;

        if (outgoing != null) _strategy.ResetVisual(outgoing);
        if (incoming != null) _strategy.ResetVisual(incoming);

        done?.Invoke();
    }
}

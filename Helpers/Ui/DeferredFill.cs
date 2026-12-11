using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.ViewModels;

namespace BiliDesk.Helpers;



/// <summary>
/// 分帧挂载器: 把"ItemsSource 一挂就在一次布局里同步生成全部卡片容器"拆成
/// 首屏一批 + 之后每帧一批。
///
/// ★ 2026-12-12 从 `Views/Pages/HomePage.DeferredFill.cs` 挪到这里: 它早就不只服务首页
///   (收藏/稍后再看/搜索/分区/历史 6 个页面都在用), 而 `DeferredFillBatch` 还是纯函数、
///   有单测。留在 `HomePage.*` 下面等于把"公共组件"挂在了某个页面的名下,
///   按 AGENTS.md 的判据(能不能脱离 WPF 单测 / 是否被多页共用)它属于 Helpers/Ui。
///
/// 为什么需要它: 首页几个列表是 ItemsControl + WrapPanel(外面还套了自己的 ScrollViewer),
/// 这种结构**没有虚拟化**, 挂上几百条数据就同步生成几百张 VideoCard —— 用户点
/// 热门/直播入口时"卡一下"的直接来源。分帧之后点击瞬间只生成一批(约 24 张),
/// 其余的插在渲染间隙里补, 眼睛看到的是"立刻出来了、多滚几下逐渐铺满", 而不是"卡死一下再全出来"。
///
/// 实现要点:
/// - ★ 数据源是**默认 CollectionView**(而不是原始集合): 全局屏蔽(FilterService)装在视图的
///   Filter 谓词上, 直接按索引复制原始集合会把被屏蔽的内容原样搬进界面 —— 那正是
///   "右键屏蔽了、右下角也显示已屏蔽, 首页却还在推荐"的根(2026-11-06 用户报)。
///   从视图读, 拿到的天然就是过滤后的可见项; 屏蔽条件变化时 FilterService 会 Refresh 视图,
///   视图发 Reset, 下面的重建逻辑正好接住。
/// - 读数据源用 **索引快照** 而不是枚举器: 填充过程中数据源还可能被改(直播 tab 切回会
///   Clear+重灌、滚动加载会 Add、屏蔽刷新会 Reset), 枚举器一遇到修改就抛异常, 索引不会。
/// - 填充中的 Add 不直接进视图(交给游标自然扫到, 保证顺序); 填充完的 Add 进**待补队列**,
///   由同一个泵按小批(8 张/帧)分帧补 —— 2026-11-14 用户报"滑到未加载内容顿 1 秒"的另一半:
///   原来加载更多的 20~30 条在一个回调里逐条 Add, 一次布局同步生成 30 张 VideoCard
///   (标题换行排版最贵), 就是"新卡片出现瞬间整界面冻结"的来源。首屏 24 张/批在页面
///   刚出现时可接受, 滚动中的追加必须更小批, 帧间隔才贴得住 60fps。
/// - Reset/Remove/Replace/Move 一律全量重同步: 这些只发生在"刷新/屏蔽变化"语义里, 简单正确优先。
/// </summary>
internal sealed class DeferredFill
{
    private readonly ItemsControl _list;
    private readonly IList _source;
    private readonly ICollectionView? _viewSource;
    private readonly ObservableCollection<object> _view = new();
    private readonly int _chunk;

    /// <summary>"加载更多"追加时的**初始**每帧批量; 之后按帧间隔自适应(见 <see cref="_appendBatch"/>)。</summary>
    private const int AppendBatchStart = DeferredFillBatch.Start;

    /// <summary>
    /// 当前每帧追加几张。**按帧间隔自适应**(见 <see cref="OnPumpTiming"/>) ——
    /// 固定值在 Debug 构建/弱机器上会偏大(一帧插入的容器更贵), 在强机器上又偏小(追加拖太久)。
    /// </summary>
    private int _appendBatch = AppendBatchStart;

    /// <summary>上一次泵回调的时刻, 用来量"上一帧实际花了多久"(含布局/渲染, 比只量 Add 准)。</summary>
    private long _lastPumpTick;

    /// <summary>已填完后收到的追加条目(按到达顺序), 由 <see cref="FillChunk"/> 分帧搬进视图。</summary>
    private readonly Queue<object> _appends = new();

    private DispatcherOperation? _pending;
    private int _index;
    private bool _completed;
    private bool _disposed;

    /// <summary>每补完一批(含最后一批)触发一次; 页面用它逐步尝试恢复滚动位置</summary>
    public event EventHandler? Progress;

    public DeferredFill(ItemsControl list, IEnumerable source, int chunk)
    {
        _list = list;
        _source = (IList)source;
        // 默认视图拿不到时(极少数集合)存 null —— FillChunk 会按"没有视图"处理,
        // 行为与旧版(直接读原始集合)一致, 不至于让填充整个失效。
        _viewSource = CollectionViewSource.GetDefaultView(source);
        _chunk = chunk;
    }

    public ItemsControl List => _list;
    public ObservableCollection<object> View => _view;

    /// <summary>
    /// 还没填完 / 还有待补的追加 / 没被丢弃(此间自动加载要暂停, 否则会拿"内容不够一屏"的假象去拉下一页)。
    /// ★ 待补队列也算"进行中": 追加分帧期间内容高度一格格在长, 判据同样不可信。
    /// </summary>
    public bool IsActive => (!_completed || _appends.Count > 0) && !_disposed;

    public void Start()
    {
        _list.ItemsSource = _view;
        // 订阅**视图**而不是原始集合: 屏蔽 Refresh 发的 Reset 只在视图上, 原始集合收不到。
        // 视图的 CollectionChanged 会把原始集合自己的 Add/Reset 一起带过来, 不会漏。
        if (_viewSource is INotifyCollectionChanged ncc) ncc.CollectionChanged += OnSourceChanged;
        Pump();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pending?.Abort();
        if (_viewSource is INotifyCollectionChanged ncc) ncc.CollectionChanged -= OnSourceChanged;
    }

    private void OnSourceChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                // 填充中: 不动, 游标会自然扫到(直接塞会乱序 —— 游标后面还有没扫完的旧数据);
                // 已填完: 普通的滚动加载追加 —— 进队列由泵分帧补(见类注释, 不再当场逐条 Add)。
                if (_completed && e.NewItems != null)
                {
                    foreach (var item in e.NewItems) _appends.Enqueue(item!);
                    Pump();
                }
                break;
            case NotifyCollectionChangedAction.Reset:
                _index = 0;
                _completed = false;
                _appends.Clear();          // 整批换掉: 旧追加不再有意义, 快照游标会重新扫到
                _rebuildPending = true;    // 换列表整段推迟到下一拍, 见 _rebuildPending 的说明
                Pump();
                break;
            case NotifyCollectionChangedAction.Remove:
                // ★ 2026-11-29: 编辑态「删除所选 / 移出」是逐条 Remove。旧实现落到 default
                //   走"整批清空 + 分帧重填", 删一条就要重建整墙——选了几十条时每次删除都触发一次
                //   分帧重建, 越删越卡。这里增量化: 已填完且无待重建时, 直接从视图里原地摘掉。
                if (_completed && !_rebuildPending && e.OldItems != null)
                {
                    foreach (var item in e.OldItems)
                    {
                        var idx = _view.IndexOf(item!);
                        if (idx >= 0) _view.RemoveAt(idx);
                    }
                    // 游标只服务于初始填充; 填充完成后视图变短不影响追加逻辑(见 DrainAppends)。
                    break;
                }
                // 填充中/重建中出现的删除: 退回整批重同步, 保证顺序与内容一致
                _index = 0;
                _completed = false;
                _appends.Clear();
                _rebuildPending = true;
                Pump();
                break;
            // 列表里没有替换/移动的语义, 兜底走全量重同步
            default:
                _index = 0;
                _completed = false;
                _appends.Clear();
                _rebuildPending = true;
                Pump();
                break;
        }
    }

    /// <summary>
    /// "源列表被整体换掉了, 但视图还没换"。
    ///
    /// ★★ 为什么不能在这一拍就 Clear + 重填(2026-10-01, "推荐页点刷新后页面自己滑动" 的根):
    ///   刷新走的是 `RecommendItems.Clear()` → 再逐条 Add。Clear 发 Reset 时**源还是空的**,
    ///   此时若立刻 `_view.Clear()`, 视图就真的空了一拍 —— 视图一空, ScrollViewer 的内容高度
    ///   塌到 0, 当前滚动偏移被夹成 0/一小截(探针实测 700 → 140), 滚动条也消失一次;
    ///   等下一拍数据填回来, 用户的位置已经回不去了(而且夹小之后每一次补页都会把偏移再推一下,
    ///   看起来就是"页面自己在往下滑")。
    ///   推迟到下一拍: Clear 与第一批填充落在**同一个 dispatcher 回调**里, 中间没有布局/渲染,
    ///   内容高度根本不会塌 —— 列表从旧内容直接换成新内容。
    /// </summary>
    private bool _rebuildPending;

    /// <summary>
    /// 把数据源(过滤后的视图)的下一批补进视图, 返回补了几条(Reset 的"先清后填"也在这里合并完成)。
    ///
    /// ★★ 关键点 1: `_view.Clear()` 与随后的第一批填充必须在**同一个调用**里落地。
    ///   本类原来的 Reset 分支是"当场 Clear + 排一帧再填", 中间隔了一次布局/渲染的机会 ——
    ///   ScrollViewer 会看到内容高度塌到 0 并把滚动偏移夹小(探针实测 700 → 140),
    ///   用户的位置就再也回不去了, 表现是"点刷新后页面自己滑走"。
    ///
    /// ★★ 关键点 2: 每次进来先对视图做一份**索引快照**再按游标切块。
    ///   不能直接对视图枚举着数 —— 填充进行中屏蔽条件可能再变(Refresh → Reset),
    ///   视图枚举器遇到修改会抛异常; 快照只在这一次调用内存活, 天然免疫中途变化。
    /// </summary>
    private void FillChunk()
    {
        if (_disposed) return;

        // ★★★ 2026-11-14(用户报"往下滑到未加载内容卡 1 秒"): 追加阶段**不再建数据源快照**。
        //   旧写法每进一次 FillChunk 都要把整个过滤视图枚举一遍(每个条目都要过一遍屏蔽谓词),
        //   而追加时每帧都会进来 —— 墙滚到几千张之后, 每追加一页就白跑好几次全表过滤。
        if (_completed && !_rebuildPending)
        {
            DrainAppends();
            return;
        }

        // 过滤后的可见项快照。视图存在就用视图(屏蔽生效的关键); 拿不到时退回原始集合。
        // ★ 2026-11-20: 快照提到重建分支之前 —— 屏蔽 Refresh 发的 Reset 要先拿它和当前画面
        //   做增量对账, 对不上才退回"整批清空 + 分帧重填"。
        IList snapshot;
        if (_viewSource != null)
        {
            var visible = new List<object>();
            foreach (var item in _viewSource) visible.Add(item!);
            snapshot = visible;
        }
        else
        {
            snapshot = _source;
        }

        if (_rebuildPending)
        {
            _rebuildPending = false;
            // ★★★ 2026-11-20(用户报"屏蔽/取消屏蔽卡 1 秒再刷新"):
            //   屏蔽规则变化只是"可见集合少了几条 / 多回几条"。旧写法无条件 `_view.Clear()`
            //   再按 24 张/帧重填 —— 首页几面墙各有上百张卡, Clear 会在同一拍里把它们
            //   全部销毁, 重填又要几百毫秒, 用户看到的就是"点完屏蔽先卡 1 秒"。
            //   现在先尝试**增量对账**: 只摘掉被屏蔽的卡、插回恢复可见的卡, 其余容器原地不动。
            //   差得太多(刷新/换 tab)才退回整批重填。
            if (TryReconcile(snapshot))
            {
                Progress?.Invoke(this, EventArgs.Empty);
                return;
            }
            _view.Clear();
        }

        var added = 0;
        while (added < _chunk && _index < snapshot.Count)
        {
            _view.Add(snapshot[_index]!);
            _index++;
            added++;
        }
        if (_index >= snapshot.Count) _completed = true;

        // ★ 已填完后的追加(滚动加载更多)跟着搬一小批 —— 首批与"数据到位"同帧落地,
        //   用户到底时立刻有反馈; 其余的由泵按帧补完(见 DrainAppends)。
        if (_completed) added += DrainAppends();

        if (added > 0) Progress?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 把界面集合 <see cref="_view"/> 与新可见快照做增量对账，返回 true 表示已完成对账
    /// （调用方不要再清空重填）。
    ///
    /// ★ 只用于"屏蔽规则变化"这种小改动: 两批内容大半相同、且保留下来的条目顺序一致。
    ///   刷新 / 换 tab / 换 UP 是整批换掉 —— 那种情况交给原来的"清空 + 分帧重填"。
    /// ★ 恢复可见的条目一次补太多会重新制造卡顿, 超过上限也走整批重填(分帧摊开)。
    /// </summary>
    private bool TryReconcile(IList snapshot)
    {
        if (_view.Count == 0 || snapshot.Count == 0) return false;

        var wanted = new HashSet<object>();
        foreach (var item in snapshot) wanted.Add(item!);

        var survivors = 0;
        foreach (var item in _view)
            if (wanted.Contains(item)) survivors++;

        // 保留下来不到一半 ⇒ 是整批数据被换掉, 不是屏蔽增删
        if (survivors * 2 < Math.Min(_view.Count, snapshot.Count)) return false;

        // 留下的条目在新快照里必须保持同序 —— 顺序全变说明换了一批内容, 整批重填更稳
        // （马上要被摘掉的条目不在快照里, 不参与同序检查）
        var j = 0;
        foreach (var item in _view)
        {
            if (!wanted.Contains(item)) continue;
            while (j < snapshot.Count && !ReferenceEquals(snapshot[j], item)) j++;
            if (j >= snapshot.Count) return false;
            j++;
        }

        // 一次性补回太多(取消一大批屏蔽)会重新制造一次长冻结 ⇒ 交给分帧重填
        const int maxInserts = 6;
        var missing = snapshot.Count - survivors;
        if (missing > maxInserts) return false;

        // 1) 摘掉被屏蔽/已不在快照里的条目(只销毁这几张卡的容器)
        for (var i = _view.Count - 1; i >= 0; i--)
            if (!wanted.Contains(_view[i])) _view.RemoveAt(i);

        // 2) 把恢复可见的条目插回原位
        j = 0;
        foreach (var item in snapshot)
        {
            if (j < _view.Count && ReferenceEquals(_view[j], item))
            {
                j++;
                continue;
            }
            _view.Insert(j, item!);
            j++;
        }

        _appends.Clear();
        _index = snapshot.Count;
        _completed = true;
        return true;
    }

    /// <summary>
    /// 把待补队列按**这一帧的批量**搬进视图, 返回搬了几条。
    ///
    /// ★ 追加的卡片不播入场淡入(见 <c>VideoCard.MarkNoEntranceAnimation</c>):
    ///   一页 20~30 张同时起 160ms 的 Opacity 动画, 合成器要同时混合这么多动画层,
    ///   那一下的卡顿有一半来自这里 —— 而"滚动中追加上来的卡片"本来就不该再演一次入场。
    /// </summary>
    private int DrainAppends()
    {
        if (_appends.Count == 0) return 0;

        var added = 0;
        while (_appends.Count > 0 && added < _appendBatch)
        {
            var item = _appends.Dequeue();
            BiliDesk.Views.Controls.VideoCard.MarkNoEntranceAnimation(item);
            _view.Add(item);
            added++;
        }
        return added;
    }

    private void Pump()
    {
        // 有存货 = 游标还没扫完 或 还有追加待补(见 IsActive: 追加也算"填充进行中")
        if (_disposed || (_completed && _appends.Count == 0) || _pending != null) return;
        // Background 优先级: 让输入和渲染先走 —— 每一批都插在"用户还能操作"的间隙里
        _pending = _list.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _pending = null;
            var now = Environment.TickCount64;
            OnPumpTiming(now);
            _lastPumpTick = now;
            FillChunk();
            if (!_completed || _appends.Count > 0) Pump();   // 还有存货, 继续排下一帧
        });
    }

    /// <summary>
    /// 按**帧间隔**自适应追加批量。
    ///
    /// ★ 为什么量帧间隔而不是量 FillChunk 自己花了多久: 插入容器的真正开销在**布局/渲染**里
    ///   (标题换行排版、模板实例化), 不在 <c>_view.Add</c> 那一句上。泵运行在 Background
    ///   优先级 = 渲染之后, 于是两次泵之间的间隔就近似"上一帧整帧花了多久"。
    /// ★ 间隔偏长(>40ms) ⇒ 这机器/这个构建撑不住当前批量, 对半砍; 很宽裕(<20ms) ⇒ 慢慢加回来。
    ///   Debug 构建下会自动收敛到 2~4 张/帧, Release 下会爬回 10+。
    /// </summary>
    private void OnPumpTiming(long now)
    {
        if (_lastPumpTick == 0) return;
        _appendBatch = DeferredFillBatch.Next(_appendBatch, now - _lastPumpTick);
    }
}

/// <summary>
/// 分帧追加的批量策略(纯函数, 有单测)。
///
/// ★ 从 <see cref="DeferredFill"/> 的自适应逻辑里抽出来, 只为可单测:
///   间隔 &gt;40ms 说明这机器/这个构建撑不住当前批量 ⇒ 对半砍(下限 <see cref="Min"/>)；
///   很宽裕(&lt;20ms) ⇒ 慢慢加回来(上限 <see cref="Max"/>)；其余保持不动。
/// </summary>
public static class DeferredFillBatch
{
    /// <summary>追加阶段的初始每帧批量。</summary>
    public const int Start = 6;

    /// <summary>每帧追加的下限(弱机器 / Debug 构建会收敛到这里)。</summary>
    public const int Min = 2;

    /// <summary>每帧追加的上限(强机器 / Release 构建会爬回这里)。</summary>
    public const int Max = 16;

    /// <summary>按上一帧的实际间隔计算下一帧该追加几张。</summary>
    public static int Next(int current, long frameDeltaMs)
    {
        if (frameDeltaMs > 40) return Math.Max(Min, current / 2);
        if (frameDeltaMs < 20) return Math.Min(Max, current + 1);
        return current;
    }
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;

namespace BiliDesk.Models;

/// <summary>
/// 私信会话(消息页左侧列表的一项)。
/// 需要 INotifyPropertyChanged 是因为: 打开会话要清未读角标、发完消息要更新摘要,
/// 这两件事都发生在对象已经绑到界面上之后。
/// </summary>
public class MsgSession : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name)
        => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

    /// <summary>对话对象的 UID(群聊时是群 id)</summary>
    public long TalkerId { get; set; }

    private string _name = "";
    public string Name
    {
        get => _name;
        set { if (_name == value) return; _name = value; Raise(nameof(Name)); Raise(nameof(DisplayName)); }
    }

    private string _face = "";
    public string Face
    {
        get => _face;
        set { if (_face == value) return; _face = value; Raise(nameof(Face)); }
    }

    private string _preview = "";
    /// <summary>最后一条消息的摘要</summary>
    public string Preview
    {
        get => _preview;
        set { if (_preview == value) return; _preview = value; Raise(nameof(Preview)); }
    }

    private string _timeText = "";
    /// <summary>最后活跃时间</summary>
    public string TimeText
    {
        get => _timeText;
        set { if (_timeText == value) return; _timeText = value; Raise(nameof(TimeText)); }
    }

    private int _unreadCount;
    public int UnreadCount
    {
        get => _unreadCount;
        set { if (_unreadCount == value) return; _unreadCount = value; Raise(nameof(UnreadCount)); Raise(nameof(HasUnread)); }
    }

    /// <summary>已读到的序号 / 服务端最新序号(标记已读用)</summary>
    public long AckSeqno { get; set; }
    public long MaxSeqno { get; set; }

    public bool HasUnread => UnreadCount > 0;

    /// <summary>服务端名字拿不到时兜底显示</summary>
    public string DisplayName => string.IsNullOrEmpty(Name) ? $"UID {TalkerId}" : Name;
}

/// <summary>一条私信</summary>
public class MsgItem : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public long SenderUid { get; set; }
    /// <summary>消息序号: 用它排序而不是靠接口返回顺序 —— 接口在新旧方向上没有稳定保证</summary>
    public long Seqno { get; set; }
    /// <summary>是不是自己发的(决定气泡靠左还是靠右)</summary>
    public bool IsMine { get; set; }
    public string Text { get; set; } = "";
    public string ImageUrl { get; set; } = "";
    public string TimeText { get; set; } = "";

    /// <summary>消息类型(msg_type)。1=文字 2=图片 6=自定义表情 18=系统提示 …</summary>
    public int MsgType { get; set; } = 1;

    /// <summary>秒级时间戳(排序/分组用; 0 = 接口没给)</summary>
    public long Timestamp { get; set; }

    /// <summary>
    /// 这条消息是不是"自定义表情"(msg_type=6)。
    /// ★ 它和图片消息结构一样(url + 宽高), 但界面上不该按 260px 的大图显示 ——
    ///   表情就是个 100px 左右的小图, 且**不要**套气泡底色。
    /// </summary>
    public bool IsEmote { get; set; }

    /// <summary>
    /// 正文里出现的表情: 短代码 → 表情。
    /// 私信的表情表来自 fetch_session_msgs 的 data.e_infos(整段会话一次性给出),
    /// 解析时把**这条消息真的用到**的那些挑出来挂在消息上, 渲染时就不用再查全局表。
    ///
    /// ★★ 这是个**可变字典**, 而且是 get-only 属性 —— 往里加东西**不会**让 WPF 重新求值绑定
    ///   (绑定读到的一直是同一个实例, 依赖属性也不会因为"内容变了"而触发变更回调)。
    ///   所以补表情之后必须显式调 <see cref="RaiseEmotesChanged"/>, 否则界面不会重建
    ///   (表现是"数据里明明有图, 气泡里还是短代码")。见 MessageText 里对 DataContext 的监听。
    /// </summary>
    public Dictionary<string, MsgEmote> Emotes { get; } = new();

    /// <summary>
    /// 通知界面"表情表内容变了, 请重建排版"。
    ///
    /// ★★★ 为什么需要它(2026-11-28 修"切页面回来表情变文字"的最后一公里):
    ///   本地表情面板是**懒加载**的 —— 私信历史先回来、面板后到。面板到位后
    ///   <see cref="ViewModels.MessagesViewModel"/> 会把缺的表情补进这个字典,
    ///   但字典是同一个实例, 绑定层看不出任何变化 ⇒ 气泡不会重排。
    ///   这里补一次 PropertyChanged, MessageText 收到后自己 Rebuild。
    /// </summary>
    public void RaiseEmotesChanged()
        => PropertyChanged?.Invoke(this,
            new System.ComponentModel.PropertyChangedEventArgs(nameof(Emotes)));

    private bool _showHeader = true;

    /// <summary>
    /// 微信式布局: 这一条要不要显示"头像 + 昵称"。
    ///
    /// ★ 连续同一个人发的消息只在**第一条**显示头像, 后面几条只留气泡 —— 这是微信的规矩,
    ///   也是长对话里能一眼看出"谁连着说了三句"的关键。分组由 VM 在加载完消息后统一算
    ///   (见 MessagesViewModel.MarkGroups), 不放在解析里: 解析时还看不到前后关系。
    /// ★ 必须带变更通知: 分组是在消息**已经绑到界面之后**才补算的, 不通知的话
    ///   ItemsControl 里那一条仍然显示着上一次的 ShowHeader(表现为"发完第二条还是带头像")。
    /// </summary>
    public bool ShowHeader
    {
        get => _showHeader;
        set
        {
            if (_showHeader == value) return;
            _showHeader = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ShowHeader)));
        }
    }

    /// <summary>同一个人连续消息之间的紧凑间距(不显示头像的那些)</summary>
    public bool Compact => !ShowHeader;

    public bool IsImage => ImageUrl.Length > 0 && !IsEmote;
    public bool IsText => ImageUrl.Length == 0;
    public bool IsSystem => MsgType == 18;

    /// <summary>纯文字气泡(不含图片/表情), 决定要不要画气泡底</summary>
    public bool IsBubbleText => IsText && Text.Length > 0 && !IsSystem;
}

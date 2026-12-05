namespace BiliDesk.Helpers;

/// <summary>
/// 卡片级"按下/抬起配对"闸门。
///
/// 打开动作挂在 MouseLeftButtonUp 上, 而 Up 是按抬起坐标重新命中测试的 ——
/// 窗口最大化/列表重排后, 同一个屏幕坐标可能落到另一行上。没有配对 Down 的 Up 一律丢弃,
/// 避免误打开别人的主页/视频(issue #50 的教训)。
/// </summary>
internal sealed class PressPair
{
    private bool _armed;

    public void Press() => _armed = true;

    public void Cancel() => _armed = false;

    public bool Take()
    {
        if (!_armed) return false;
        _armed = false;
        return true;
    }
}

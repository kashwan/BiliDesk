using System;
using System.Threading.Tasks;
using BiliDesk.Services;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{
    // ===== 点播本地回放缓存(issue #67) =====
    //
    // 把远端流 URL 交给 PlaybackCacheService 的本地回环代理, 由它带 Range 缓存已下载的字节。
    // mpv 回退到已播过的位置时直接读本地缓存, 不再重新向 CDN 拉流。
    // 生命周期: 每窗口一个 PlaybackCacheSession; 关闭窗口时销毁并删缓存文件(见 DisposePlayCacheSession)。
    // 本会话只尝试创建一次: 服务被禁用(环境变量/监听起不来)时 CreateSession 返回 null,
    // 之后不再反复尝试, 也不会重复刷日志。换片不清(同窗口的重建/切清晰度复用同一会话)。

    private PlaybackCacheSession? _playCacheSession;
    private bool _playCacheSessionTried;

    /// <summary>
    /// 把一条远端流交给播放缓存代理, 返回代理 URL; 不可用返回 null(调用方回退直连)。
    /// </summary>
    private string? TryRegisterPlayCacheUrl(string url)
    {
        try
        {
            if (_playCacheSession == null && !_playCacheSessionTried)
            {
                _playCacheSessionTried = true;
                _playCacheSession = PlaybackCacheService.Instance.CreateSession();
                PlayerLog.Write(_playCacheSession != null
                    ? "[PlayCache] 会话已建立(远端流走本地回放缓存)\n"
                    : "[PlayCache] 未启用(回退直连)\n");
            }
            return _playCacheSession?.Register(url);
        }
        catch (Exception ex)
        {
            _playCacheSessionTried = true;
            PlayerLog.Write("[PlayCache] 注册失败(回退直连): " + ex.Message + "\n");
            return null;
        }
    }

    /// <summary>窗口关闭 / 拆解完成后销毁缓存会话并删掉本窗口的缓存文件。</summary>
    ///
    /// ★ 放到后台线程做: 会话里可能攒了几百 MB ~ 4 GiB 的缓存文件, 同步删除会把 UI 线程
    ///   卡住数秒以上; 删不掉/进程立刻退出由启动时的 <see cref="PlaybackCacheService.PruneStale"/> 兜底;
    ///   Dispose 自身幂等, 进程退出时 Shutdown() 再调一次也安全。
    private void DisposePlayCacheSession()
    {
        var session = _playCacheSession;
        _playCacheSession = null;
        if (session == null) return;
        _ = Task.Run(() =>
        {
            try { session.Dispose(); } catch { /* 清理失败下次启动 Prune */ }
        });
    }
}

namespace BiliDesk.Models;

/// <summary>
/// 硬件解码模式(2026-11-22, mpv 迁移; 原 VideoOutputMode 改为映射 mpv 的 --hwdec)。
///
/// ★ AutoSafe(默认)= mpv 的 auto: 优先尝试硬解, 失败自动回退软解。
/// ★ No = 纯软解(排查花屏/绿屏/驱动问题时用)。
/// ★ 其余是指定后端: D3D11VA / NVDEC / Vulkan, "-copy" 表示解码后拷贝回内存
///   (兼容性更好, 但多一次拷贝)。
/// ★ 2026-12: 移除 "D3D12" —— mpv 没有官方 d3d12 hwdec(issue #12071), 旧配置里的
///   数值 4 会在 SettingsStore 读取时被 Enum.IsDefined 挡回 AutoSafe。
/// ★ hwdec 在播放器创建时确定, 改完需要重新打开播放器; 不需要重启整个应用。
/// </summary>
public enum HwdecMode
{
    /// <summary>自动(优先硬解) —— mpv `hwdec=auto`</summary>
    AutoSafe = 0,
    /// <summary>自动 + 拷贝回内存 —— mpv `hwdec=auto-copy`</summary>
    AutoCopy = 1,
    /// <summary>Direct3D 11 Video Acceleration(需要 vo=gpu + d3d11 context, Windows 8+)</summary>
    D3D11Va = 2,
    /// <summary>D3D11VA + 拷贝回内存</summary>
    D3D11VaCopy = 3,
    // 4 = 已移除的 D3D12。保留数值空洞, 防止 Nvdec/Vulkan/No 的落盘值整体错位;
    // 旧配置读到 4 时由 SettingsStore 的 Enum.IsDefined 归一到 AutoSafe。
    /// <summary>NVIDIA NVDEC(原生硬解走 Vulkan context)</summary>
    Nvdec = 5,
    /// <summary>Vulkan Video(需要 vo=gpu-next + gpu-context=winvk)</summary>
    Vulkan = 6,
    /// <summary>关闭硬解 —— mpv `hwdec=no`</summary>
    No = 7,
}

public static class HwdecModeExtensions
{
    /// <summary>映射到 mpv 的 --hwdec 取值。</summary>
    public static string ToMpvValue(this HwdecMode mode) => mode switch
    {
        HwdecMode.AutoCopy => "auto-copy",
        HwdecMode.D3D11Va => "d3d11va",
        HwdecMode.D3D11VaCopy => "d3d11va-copy",
        HwdecMode.Nvdec => "nvdec",
        HwdecMode.Vulkan => "vulkan",
        HwdecMode.No => "no",
        HwdecMode.AutoSafe => "auto",
        _ => "auto",
    };
}

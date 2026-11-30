using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BiliDesk.Helpers;

/// <summary>
/// 显示适配器探测。虚拟显示/远程桌面适配器(GameViewer、Parsec、RDP、ToDesk 等)
/// 上的 WPF D3D 首次渲染偶发 CoreCLR ExecutionEngineException(0x80131506),
/// 此时让 WPF 走软件渲染即可规避; mpv 视频窗口是独立的原生 HWND, 不受影响。
/// </summary>
public static class DisplayAdapterInfo
{
    private const int AttachedToDesktop = 0x1;
    private const int PrimaryDevice = 0x4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, uint deviceNum, ref DisplayDevice displayDevice, uint flags);

    /// <summary>当前枚举到的显示适配器(仅用于渲染策略判断)。</summary>
    public readonly record struct DisplayAdapter(string? Name, bool IsPrimary, bool IsAttached);

    /// <summary>
    /// 兼容旧调用: 只要枚举到任意虚拟适配器就返回 true(包括未接桌面的)。
    /// 新的渲染策略请用 <see cref="ShouldUseSoftwareRendering()"/>。
    /// </summary>
    public static bool HasVirtualAdapter()
    {
        var device = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
        for (uint i = 0; i < 16; i++)
        {
            if (!EnumDisplayDevices(null, i, ref device, 0)) break;
            if (IsVirtualAdapterName(device.DeviceString)) return true;
            device.DeviceName = "";
            device.DeviceString = "";
            device.DeviceID = "";
            device.DeviceKey = "";
        }
        return false;
    }

    /// <summary>
    /// 是否应让整个 WPF 进程走软件渲染。
    ///
    /// ★ 2026-12-01: 旧策略只要机器上装了虚拟适配器就强制软件渲染 —— 用户的
    ///   GameViewer 虚拟显示器装在 AMD 独显旁边, 即使窗口在实际 AMD 显示器上,
    ///   整个进程也被降成软件渲染, 首页大卡片墙切页/滚动因此明显变慢。
    ///   现在只看**主显示器**所属的适配器: 主屏是虚拟/远程适配器才降级;
    ///   主屏是真实 GPU 时使用 WPF 默认(硬件)渲染, 即使还存在副屏虚拟适配器。
    ///   没有主屏标志的异常环境退回"任一已连接虚拟适配器即降级"的保守策略。
    /// </summary>
    public static bool ShouldUseSoftwareRendering()
    {
        try
        {
            var adapters = EnumerateDisplayAdapters();
            if (adapters.Count == 0) return HasVirtualAdapter();
            return ShouldUseSoftwareRendering(adapters);
        }
        catch
        {
            try { return HasVirtualAdapter(); }
            catch { return false; }
        }
    }

    /// <summary>纯策略判定, 便于单测覆盖主屏为独显 + 副屏虚拟适配器等组合。</summary>
    public static bool ShouldUseSoftwareRendering(IReadOnlyList<DisplayAdapter> adapters)
    {
        DisplayAdapter? primary = null;
        var attachedVirtual = false;
        var attachedCount = 0;
        for (var i = 0; i < adapters.Count; i++)
        {
            var adapter = adapters[i];
            if (!adapter.IsAttached) continue;
            attachedCount++;
            if (adapter.IsPrimary) primary = adapter;
            if (IsVirtualAdapterName(adapter.Name)) attachedVirtual = true;
        }

        if (attachedCount == 0) return false;
        if (primary is { } p) return IsVirtualAdapterName(p.Name);
        return attachedVirtual;
    }

    /// <summary>启动诊断日志用: 当前主显示器适配器名称。</summary>
    public static string? GetPrimaryAdapterName()
    {
        try
        {
            var adapters = EnumerateDisplayAdapters();
            for (var i = 0; i < adapters.Count; i++)
            {
                if (adapters[i].IsAttached && adapters[i].IsPrimary)
                    return adapters[i].Name;
            }
        }
        catch { /* 诊断失败不影响启动 */ }
        return null;
    }

    private static List<DisplayAdapter> EnumerateDisplayAdapters()
    {
        var result = new List<DisplayAdapter>();
        for (uint i = 0; i < 16; i++)
        {
            var device = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(null, i, ref device, 0)) break;
            var attached = (device.StateFlags & AttachedToDesktop) != 0;
            var primary = (device.StateFlags & PrimaryDevice) != 0;
            result.Add(new DisplayAdapter(device.DeviceString, primary, attached));
        }
        return result;
    }

    /// <summary>纯名称判定, 便于单测覆盖各家虚拟显示/远程桌面驱动命名。</summary>
    public static bool IsVirtualAdapterName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("virtual", StringComparison.OrdinalIgnoreCase)
            || name.Contains("gameviewer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("parsec", StringComparison.OrdinalIgnoreCase)
            || name.Contains("remote desktop", StringComparison.OrdinalIgnoreCase)
            || name.Contains("remote display", StringComparison.OrdinalIgnoreCase)
            || name.Contains("rdp", StringComparison.OrdinalIgnoreCase)
            || name.Contains("sunflower", StringComparison.OrdinalIgnoreCase)
            || name.Contains("todesk", StringComparison.OrdinalIgnoreCase);
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BiliDesk.Helpers;

/// <summary>
/// 显示适配器探测。虚拟显示/远程桌面适配器(GameViewer、Parsec、RDP、ToDesk 等)
/// 上的 WPF D3D 合成容易丢帧/闪烁, 也可能放大 .NET 10 的 CoreCLR
/// ExecutionEngineException(0x80131506)。连接桌面时降级软件渲染是缓解项,
/// 但不能保证消除该运行时崩溃; 真正的规避见 csproj 的 CetCompat=false。
/// mpv 视频窗口是独立的原生 HWND, 不受 WPF 渲染模式影响。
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
    /// ★ 2026-12-01: 曾把策略收窄为“只看主显示器”, 想让“装了虚拟副屏但实际用独显”
    ///   的机器恢复硬件渲染。结果这类机器上 WPF 的 D3D 仍会碰到已连接的虚拟适配器,
    ///   又出现 CoreCLR ExecutionEngineException 闪退 —— 性能不能拿稳定性换。
    ///   现在只要存在**已连接到桌面**的虚拟/远程适配器就降级; 只有驱动装了但没接桌面
    ///   (显示器禁用/拔掉)时才不触发, 避免完全无关的残留驱动拖慢整个进程。
    ///   没有主屏标志、或适配器 enumeration 为空时退回旧的“任一虚拟适配器即降级”。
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

    /// <summary>纯策略判定, 便于单测覆盖“物理主屏 + 虚拟副屏”“虚拟适配器未接桌面”等组合。</summary>
    public static bool ShouldUseSoftwareRendering(IReadOnlyList<DisplayAdapter> adapters)
    {
        var attachedCount = 0;
        var attachedVirtual = false;
        for (var i = 0; i < adapters.Count; i++)
        {
            var adapter = adapters[i];
            if (!adapter.IsAttached) continue;
            attachedCount++;
            if (IsVirtualAdapterName(adapter.Name)) attachedVirtual = true;
        }

        if (attachedCount == 0) return false;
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

    /// <summary>启动诊断日志用: 列出所有适配器及连接/主屏标记, 方便用户回报闪退现场。</summary>
    public static string GetAdapterSummary()
    {
        try
        {
            var adapters = EnumerateDisplayAdapters();
            if (adapters.Count == 0) return "未枚举到";
            var parts = new List<string>(adapters.Count);
            for (var i = 0; i < adapters.Count; i++)
            {
                var adapter = adapters[i];
                var flags = adapter.IsAttached ? "已连接" : "未连接";
                if (adapter.IsPrimary) flags += "/主屏";
                parts.Add($"{adapter.Name ?? "未知"} [{flags}]");
            }
            return string.Join("; ", parts);
        }
        catch { return "枚举失败"; }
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

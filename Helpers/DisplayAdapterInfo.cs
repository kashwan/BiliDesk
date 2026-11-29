using System;
using System.Runtime.InteropServices;

namespace BiliDesk.Helpers;

/// <summary>
/// 显示适配器探测。虚拟显示/远程桌面适配器(GameViewer、Parsec、RDP、ToDesk 等)
/// 上的 WPF D3D 首次渲染偶发 CoreCLR ExecutionEngineException(0x80131506),
/// 此时让 WPF 走软件渲染即可规避; mpv 视频窗口是独立的原生 HWND, 不受影响。
/// </summary>
public static class DisplayAdapterInfo
{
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

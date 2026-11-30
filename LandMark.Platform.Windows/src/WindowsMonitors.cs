using System.Runtime.InteropServices;

namespace LandMark.Platform.Windows;

/// <summary>Display enumeration with stable hardware IDs and Per-Monitor V2 DPI.</summary>
internal static class WindowsMonitors
{
    /// <summary>Connected displays, unordered and unnumbered (the engine normalizes them).</summary>
    public static List<MonitorInfo> Enumerate()
    {
        var list = new List<MonitorInfo>();
        Native.MonitorEnumProc callback = (IntPtr hMonitor, IntPtr hdc, ref Native.RECT rect, IntPtr data) =>
        {
            var info = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (!Native.GetMonitorInfo(hMonitor, ref info)) return true;

            uint dpiX = 96;
            try { Native.GetDpiForMonitor(hMonitor, 0, out dpiX, out _); } catch { dpiX = 96; }

            var (id, model) = Identify(info.szDevice);
            list.Add(new MonitorInfo
            {
                Id = id,
                DeviceName = info.szDevice,
                Model = model,
                Bounds = info.rcMonitor.ToRectangle(),
                WorkArea = info.rcWork.ToRectangle(),
                Primary = (info.dwFlags & 1) != 0,
                ScalePercent = (int)Math.Round(dpiX * 100 / 96.0),
            });
            return true;
        };
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return list;
    }

    private static (string Id, string Model) Identify(string adapterDevice)
    {
        try
        {
            var dd = new Native.DISPLAY_DEVICE { cb = Marshal.SizeOf<Native.DISPLAY_DEVICE>() };
            if (Native.EnumDisplayDevices(adapterDevice, 0, ref dd, Native.EDD_GET_DEVICE_INTERFACE_NAME)
                && !string.IsNullOrWhiteSpace(dd.DeviceID))
            {
                return (dd.DeviceID, string.IsNullOrWhiteSpace(dd.DeviceString) ? "Display" : dd.DeviceString);
            }
        }
        catch { }
        return (adapterDevice, "Display");
    }
}

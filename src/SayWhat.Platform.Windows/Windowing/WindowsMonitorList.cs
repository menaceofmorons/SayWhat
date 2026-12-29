using System.ComponentModel;
using System.Runtime.InteropServices;
using SayWhat.Core.Windowing;

namespace SayWhat.Platform.Windows.Windowing;

public sealed class WindowsMonitorList : IMonitorList
{
    private const uint PrimaryFlag = 1;

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr deviceContext, IntPtr clip, IntPtr data);

    public IReadOnlyList<ScreenMonitor> Monitors()
    {
        var monitors = new List<ScreenMonitor>();
        MonitorCallback add = (handle, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(handle, ref info))
            {
                var work = info.WorkArea;
                monitors.Add(new ScreenMonitor(
                    info.DeviceName,
                    new ScreenRect(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top),
                    (info.Flags & PrimaryFlag) != 0));
            }

            return true;
        };

        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, add, IntPtr.Zero))
        {
            throw new Win32Exception();
        }

        GC.KeepAlive(add);
        return monitors;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr deviceContext, IntPtr clip, MonitorCallback callback, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Bounds;
        public NativeRect WorkArea;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }
}

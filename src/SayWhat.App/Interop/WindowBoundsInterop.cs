using System.ComponentModel;
using System.Runtime.InteropServices;
using SayWhat.Core.Windowing;

namespace SayWhat.App.Interop;

internal static class WindowBoundsInterop
{
    private const uint NoZOrderNoActivate = 0x0004 | 0x0010;

    public static ScreenRect Bounds(IntPtr window)
    {
        if (!GetWindowRect(window, out var rect))
        {
            throw new Win32Exception();
        }

        return new ScreenRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    public static void Move(IntPtr window, ScreenRect bounds)
    {
        if (!SetWindowPos(window, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, NoZOrderNoActivate))
        {
            throw new Win32Exception();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}

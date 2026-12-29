using System.Runtime.InteropServices;

namespace SayWhat.App.Interop;

internal static class WindowStyleInterop
{
    private const int StyleIndex = -16;
    private const long MaximizeBox = 0x00010000L;

    public static void RemoveMaximizeBox(IntPtr window)
    {
        var style = GetWindowLongPtr(window, StyleIndex).ToInt64();
        SetWindowLongPtr(window, StyleIndex, new IntPtr(style & ~MaximizeBox));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
}

using System.Windows;
using System.Windows.Interop;
using SayWhat.App.Interop;
using SayWhat.Core.Windowing;

namespace SayWhat.App.Shell;

internal static class WindowPlacementBinding
{
    public static void Attach(Window window, WindowPlacementService placement)
    {
        if (placement.Load() is { } saved)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.SourceInitialized += (_, _) => WindowBoundsInterop.Move(Handle(window), saved.Bounds);
        }

        window.Closing += (_, e) =>
        {
            if (!e.Cancel && Handle(window) != IntPtr.Zero)
            {
                placement.Save(NormalBounds(window));
            }
        };
    }

    private static IntPtr Handle(Window window) => new WindowInteropHelper(window).Handle;

    private static ScreenRect NormalBounds(Window window)
    {
        if (window.WindowState == WindowState.Normal)
        {
            return WindowBoundsInterop.Bounds(Handle(window));
        }

        var toPixels = PresentationSource.FromVisual(window).CompositionTarget.TransformToDevice;
        var restored = window.RestoreBounds;
        var origin = toPixels.Transform(restored.TopLeft);
        var corner = toPixels.Transform(restored.BottomRight);
        var x = (int)Math.Round(origin.X);
        var y = (int)Math.Round(origin.Y);
        return new ScreenRect(x, y, (int)Math.Round(corner.X) - x, (int)Math.Round(corner.Y) - y);
    }
}

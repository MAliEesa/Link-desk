using System.Runtime.InteropServices;
using LinkDesk.Core;

namespace LinkDesk.Platform.Linux;

/// <summary>
/// Detects whether the current Linux desktop session is running X11 or Wayland
/// and provides virtual screen dimensions.
/// </summary>
public static class LinuxSessionDetector
{
    public static DesktopSessionKind DetectSession()
    {
        string? xdgType = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE")?.Trim().ToLowerInvariant();
        if (xdgType == "wayland") return DesktopSessionKind.LinuxWayland;
        if (xdgType == "x11") return DesktopSessionKind.LinuxX11;

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            return DesktopSessionKind.LinuxWayland;
        }

        return DesktopSessionKind.LinuxX11;
    }
}

public sealed class LinuxScreenMetrics : IScreenMetrics
{
    public ScreenRect GetVirtualScreenBounds()
    {
        // Query X11 display dimensions (works on X11 and XWayland)
        try
        {
            IntPtr display = XOpenDisplay(IntPtr.Zero);
            if (display != IntPtr.Zero)
            {
                try
                {
                    int screen = XDefaultScreen(display);
                    int w = XDisplayWidth(display, screen);
                    int h = XDisplayHeight(display, screen);
                    if (w > 0 && h > 0)
                    {
                        return new ScreenRect(0, 0, w, h);
                    }
                }
                finally
                {
                    XCloseDisplay(display);
                }
            }
        }
        catch
        {
            // Fall back to default if libX11 is unavailable (pure Wayland without XWayland)
        }

        return new ScreenRect(0, 0, 1920, 1080);
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XDefaultScreen(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XDisplayWidth(IntPtr display, int screenNumber);
    [DllImport("libX11.so.6")] private static extern int XDisplayHeight(IntPtr display, int screenNumber);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
}

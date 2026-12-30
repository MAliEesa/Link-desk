using System.Runtime.InteropServices;
using LinkDesk.Core;

namespace LinkDesk.Platform.Linux;

/// <summary>
/// Linux X11 input injector using libX11 + libXtst (XTest extension).
/// Automatically selected when LinkDesk starts in an X11 session.
/// </summary>
public sealed class LinuxXTestInputInjector : IInputInjector
{
    private readonly IScreenMetrics _screenMetrics;
    private readonly IntPtr _display;
    private readonly object _lock = new();

    public LinuxXTestInputInjector(IScreenMetrics screenMetrics)
    {
        _screenMetrics = screenMetrics;
        _display = XOpenDisplay(IntPtr.Zero);
    }

    public void MoveMouseNormalized(double nx, double ny, int wheelDelta = 0, int hWheelDelta = 0)
    {
        if (_display == IntPtr.Zero) return;

        var b = _screenMetrics.GetVirtualScreenBounds();
        int x = b.Left + (int)Math.Round(Math.Clamp(nx, 0.0, 1.0) * Math.Max(1, b.Width - 1));
        int y = b.Top + (int)Math.Round(Math.Clamp(ny, 0.0, 1.0) * Math.Max(1, b.Height - 1));

        lock (_lock)
        {
            XTestFakeMotionEvent(_display, -1, x, y, 0);

            if (wheelDelta != 0)
            {
                uint btn = wheelDelta > 0 ? 4u : 5u;
                XTestFakeButtonEvent(_display, btn, true, 0);
                XTestFakeButtonEvent(_display, btn, false, 0);
            }

            if (hWheelDelta != 0)
            {
                uint btn = hWheelDelta > 0 ? 7u : 6u;
                XTestFakeButtonEvent(_display, btn, true, 0);
                XTestFakeButtonEvent(_display, btn, false, 0);
            }

            XFlush(_display);
        }
    }

    public void SendMouseClick(MouseButtonKind button, bool isDown, double nx, double ny)
    {
        if (_display == IntPtr.Zero) return;

        MoveMouseNormalized(nx, ny);

        uint xButton = button switch
        {
            MouseButtonKind.Left => 1,
            MouseButtonKind.Middle => 2,
            MouseButtonKind.Right => 3,
            MouseButtonKind.XButton1 => 8,
            MouseButtonKind.XButton2 => 9,
            _ => 1
        };

        lock (_lock)
        {
            XTestFakeButtonEvent(_display, xButton, isDown, 0);
            XFlush(_display);
        }
    }

    public void SendKeyEvent(int virtualKey, int scanCode, bool isDown, bool isExtended)
    {
        if (_display == IntPtr.Zero) return;

        int evdev = KeyCodeMapper.WindowsVkToLinuxEvdev(virtualKey);
        if (evdev <= 0) return;

        // Standard evdev-to-X11 keycode offset is +8
        uint xKeyCode = (uint)(evdev + 8);

        lock (_lock)
        {
            XTestFakeKeyEvent(_display, xKeyCode, isDown, 0);
            XFlush(_display);
        }
    }

    public void Dispose()
    {
        if (_display != IntPtr.Zero)
        {
            XCloseDisplay(_display);
        }
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr display);
    [DllImport("libXtst.so.6")] private static extern int XTestFakeMotionEvent(IntPtr display, int screenNumber, int x, int y, ulong delay);
    [DllImport("libXtst.so.6")] private static extern int XTestFakeButtonEvent(IntPtr display, uint button, bool isPress, ulong delay);
    [DllImport("libXtst.so.6")] private static extern int XTestFakeKeyEvent(IntPtr display, uint keycode, bool isPress, ulong delay);
}

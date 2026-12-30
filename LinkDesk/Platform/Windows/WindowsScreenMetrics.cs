using System.Runtime.InteropServices;
using LinkDesk.Core;

namespace LinkDesk.Platform.Windows;

/// <summary>
/// Queries the Windows multi-monitor virtual screen bounds via Win32 GetSystemMetrics.
/// </summary>
public sealed class WindowsScreenMetrics : IScreenMetrics
{
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    public ScreenRect GetVirtualScreenBounds()
    {
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return w > 0 && h > 0 ? new ScreenRect(x, y, w, h) : new ScreenRect(0, 0, 1920, 1080);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}

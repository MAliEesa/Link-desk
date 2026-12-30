using System.Runtime.InteropServices;
using LinkDesk.Platform.Linux;
using LinkDesk.Platform.Windows;

namespace LinkDesk.Core;

/// <summary>
/// Selects and instantiates the appropriate OS-specific backends at startup
/// (Windows, Linux X11, or Linux Wayland).
/// </summary>
public static class PlatformFactory
{
    public static DesktopSessionKind DetectSessionKind()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return DesktopSessionKind.Windows;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return LinuxSessionDetector.DetectSession();
        }

        throw new PlatformNotSupportedException("LinkDesk supports Windows and Linux.");
    }

    public static IScreenMetrics CreateScreenMetrics(DesktopSessionKind session) => session switch
    {
        DesktopSessionKind.Windows => new WindowsScreenMetrics(),
        DesktopSessionKind.LinuxX11 or DesktopSessionKind.LinuxWayland => new LinuxScreenMetrics(),
        _ => throw new PlatformNotSupportedException()
    };

    public static IInputCapture CreateInputCapture(DesktopSessionKind session, IScreenMetrics metrics) => session switch
    {
        DesktopSessionKind.Windows => new WindowsInputCapture(),
        DesktopSessionKind.LinuxX11 or DesktopSessionKind.LinuxWayland => new LinuxEvdevInputCapture(metrics),
        _ => throw new PlatformNotSupportedException()
    };

    public static IInputInjector CreateInputInjector(DesktopSessionKind session, IScreenMetrics metrics) => session switch
    {
        DesktopSessionKind.Windows => new WindowsInputInjector(),
        DesktopSessionKind.LinuxX11 => new LinuxXTestInputInjector(metrics),
        DesktopSessionKind.LinuxWayland => new LinuxUinputInjector(),
        _ => throw new PlatformNotSupportedException()
    };

    public static IClipboardSyncService CreateClipboardSync(
        DesktopSessionKind session,
        NetworkManager network,
        FileTransferService fileTransfer) => session switch
    {
        DesktopSessionKind.Windows when OperatingSystem.IsWindows() => new WindowsClipboardService(network, fileTransfer),
        DesktopSessionKind.LinuxX11 or DesktopSessionKind.LinuxWayland => new LinuxClipboardService(network, fileTransfer, session),
        _ => throw new PlatformNotSupportedException()
    };

    public static IDragDropBridge CreateDragDropBridge(
        DesktopSessionKind session,
        NetworkManager network,
        MachineLayout layout,
        FileTransferService fileTransfer,
        IClipboardSyncService clipboard) => session switch
    {
        DesktopSessionKind.Windows when OperatingSystem.IsWindows() => new WindowsDragDropBridge(network, layout, fileTransfer),
        DesktopSessionKind.LinuxX11 => new LinuxX11DragDropBridge(network, layout, fileTransfer),
        DesktopSessionKind.LinuxWayland => new LinuxWaylandDragDropFallback(fileTransfer, (LinuxClipboardService)clipboard),
        _ => throw new PlatformNotSupportedException()
    };
}

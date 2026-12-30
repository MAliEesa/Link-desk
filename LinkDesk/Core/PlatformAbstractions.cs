namespace LinkDesk.Core;

/// <summary>
/// Cross-platform virtual desktop rectangle (supports multi-monitor setups).
/// </summary>
public readonly record struct ScreenRect(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
}

/// <summary>
/// Detected desktop environment on the current host.
/// </summary>
public enum DesktopSessionKind
{
    Windows,
    LinuxX11,
    LinuxWayland
}

/// <summary>
/// Provides virtual desktop dimensions for coordinate normalization across Windows and Linux.
/// </summary>
public interface IScreenMetrics
{
    ScreenRect GetVirtualScreenBounds();
}

/// <summary>
/// Captures local mouse and keyboard events and forwards them when the remote machine owns the cursor.
/// </summary>
public interface IInputCapture : IDisposable
{
    bool IsCapturingForRemote { get; set; }
    bool IsLeftMouseDown { get; }

    event Action<int, int, int, int>? LocalMouseMoved; // x, y, wheelDelta, hWheelDelta
    event Action<int, int>? RemoteDeltaMoved;          // dx, dy while capturing for remote
    event Action<MouseButtonKind, bool, int, int>? MouseButtonEvent;
    event Action<int, int, bool, bool>? KeyboardEvent; // Windows VK code, scan/evdev code, isDown, isExtended
    event Action<RelativePosition>? HotkeySwitchRequested;

    void Start();
    void Stop();
}

/// <summary>
/// Injects mouse and keyboard events received from the remote peer into the local OS.
/// </summary>
public interface IInputInjector : IDisposable
{
    void MoveMouseNormalized(double nx, double ny, int wheelDelta = 0, int hWheelDelta = 0);
    void SendMouseClick(MouseButtonKind button, bool isDown, double nx, double ny);
    void SendKeyEvent(int virtualKey, int scanCode, bool isDown, bool isExtended);
}

/// <summary>
/// Monitors and applies OS clipboard changes (text and file drop lists) across Windows and Linux.
/// </summary>
public interface IClipboardSyncService : IDisposable
{
    void Start();
    void Stop();
    void HandleRemoteClipboardUpdate(ReadOnlySpan<byte> frame);
}

/// <summary>
/// Bridges cross-machine drag-and-drop (native OLE on Windows, XDND on Linux X11,
/// or clipboard-assisted fallback on Linux Wayland).
/// </summary>
public interface IDragDropBridge : IDisposable
{
    bool IsNativeDragDropSupported { get; }
    string ModeDescription { get; }

    event Action<double, double>? RequestHandoffToRemote;

    void Initialize();
    void UpdateDragArmState(bool isLeftButtonDown);
    void NotifyOutgoingMouseUp(double normalizedX, double normalizedY);
    void HandleRemoteDragStart(ReadOnlySpan<byte> frame);
    void HandleRemoteDragDrop(ReadOnlySpan<byte> frame);
    void HandleRemoteDragCancel(ReadOnlySpan<byte> frame);
}

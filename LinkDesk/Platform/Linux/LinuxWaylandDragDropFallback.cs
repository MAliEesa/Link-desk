using LinkDesk.Core;

namespace LinkDesk.Platform.Linux;

/// <summary>
/// Wayland Drag-and-Drop Fallback Bridge.
///
/// PLATFORM LIMITATION (Wayland Compositor Sandboxing):
/// Unlike Windows (OLE IDropTarget/DoDragDrop) and Linux X11 (XDND), Wayland's security
/// architecture isolates pointer grabs and drag-and-drop surfaces per client. A background
/// application cannot intercept an in-flight drag from another Wayland app (e.g. Nautilus/Dolphin)
/// at a screen edge or synthesize a cross-client native drag surface without compositor-private APIs.
///
/// Therefore, when LinkDesk detects a Wayland session, it automatically uses this clipboard-based
/// file transfer fallback:
/// - Incoming DragStart/DragDrop from Windows/X11 stages the transferred files locally and places
///   them on the Wayland clipboard (text/uri-list via wl-copy), so pressing Ctrl+V in any Wayland
///   folder or app immediately pastes the transferred files.
/// - Outgoing file transfers on Wayland work seamlessly via Ctrl+C (synced by LinuxClipboardService).
/// </summary>
public sealed class LinuxWaylandDragDropFallback : IDragDropBridge
{
    private readonly FileTransferService _fileTransfer;
    private readonly LinuxClipboardService _clipboard;

    public bool IsNativeDragDropSupported => false;
    public string ModeDescription => "Wayland Clipboard Fallback (Wayland sandboxing blocks cross-app native drag-drop)";

    public event Action<double, double>? RequestHandoffToRemote { add { } remove { } }

    public LinuxWaylandDragDropFallback(FileTransferService fileTransfer, LinuxClipboardService clipboard)
    {
        _fileTransfer = fileTransfer;
        _clipboard = clipboard;
    }

    public void Initialize() { }
    public void UpdateDragArmState(bool isLeftButtonDown) { }
    public void NotifyOutgoingMouseUp(double normalizedX, double normalizedY) { }

    public void HandleRemoteDragStart(ReadOnlySpan<byte> frame)
    {
        var payload = Protocol.DeserializeJson<DragStartPayload>(frame[1..]);

        _ = Task.Run(async () =>
        {
            var localPaths = new List<string>(payload.TransferIds.Length);
            foreach (string id in payload.TransferIds)
            {
                try
                {
                    string? path = await _fileTransfer.WaitForIncomingFileAsync(id, TimeSpan.FromMinutes(10));
                    if (!string.IsNullOrEmpty(path)) localPaths.Add(path);
                }
                catch { }
            }

            if (localPaths.Count > 0)
            {
                // Place received files on the Wayland clipboard so Ctrl+V pastes them immediately
                await _clipboard.SetClipboardFilesAsync(localPaths.ToArray());
            }
        });
    }

    public void HandleRemoteDragDrop(ReadOnlySpan<byte> frame) { }
    public void HandleRemoteDragCancel(ReadOnlySpan<byte> frame) { }
    public void Dispose() { }
}

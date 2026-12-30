using System.Runtime.InteropServices;
using System.Text;
using LinkDesk.Core;

namespace LinkDesk.Platform.Linux;

/// <summary>
/// Native Linux X11 Drag-and-Drop bridge implementing the XDND v5 protocol over libX11:
/// - Sender side: creates a 4px override-redirect XdndAware edge window along the shared
///   screen edge (armed when the left mouse button is held). When an X11 file manager drags
///   a file onto it, it replies with XdndStatus, requests text/uri-list via XConvertSelection,
///   streams the raw files via FileTransferService, sends DragStart, and hands off control.
/// - Receiver side: locates the X11 window under the remote cursor, sends XdndEnter/XdndPosition/
///   XdndDrop, and serves text/uri-list SelectionRequest events for the staged files.
/// </summary>
public sealed class LinuxX11DragDropBridge : IDragDropBridge
{
    private const int ClientMessage = 33;
    private const int SelectionNotify = 31;
    private const int SelectionRequest = 30;
    private const int PropertyChangeMask = 1 << 22;
    private const int StructureNotifyMask = 1 << 17;
    private const int PropModeReplace = 0;

    private readonly NetworkManager _network;
    private readonly MachineLayout _layout;
    private readonly FileTransferService _fileTransfer;

    private IntPtr _display = IntPtr.Zero;
    private IntPtr _edgeWindow = IntPtr.Zero;
    private Thread? _x11Thread;
    private CancellationTokenSource? _cts;

    private IntPtr _xdndAware;
    private IntPtr _xdndEnter;
    private IntPtr _xdndPosition;
    private IntPtr _xdndStatus;
    private IntPtr _xdndDrop;
    private IntPtr _xdndFinished;
    private IntPtr _xdndSelection;
    private IntPtr _xdndActionCopy;
    private IntPtr _textUriList;
    private IntPtr _linkDeskProp;

    private IntPtr _currentDragSourceWin;
    private string? _activeOutgoingDragSessionId;
    private volatile bool _isEdgeVisible;

    private string[]? _outgoingToLocalPaths;
    private volatile bool _remoteDropRequested;
    private volatile bool _remoteCancelRequested;

    public bool IsNativeDragDropSupported => true;
    public string ModeDescription => "Linux X11 Native XDND v5 Protocol";

    public event Action<double, double>? RequestHandoffToRemote;

    public LinuxX11DragDropBridge(NetworkManager network, MachineLayout layout, FileTransferService fileTransfer)
    {
        _network = network;
        _layout = layout;
        _fileTransfer = fileTransfer;
    }

    public void Initialize()
    {
        if (_x11Thread is not null) return;
        _cts = new CancellationTokenSource();

        _x11Thread = new Thread(() => X11EventLoop(_cts.Token))
        {
            IsBackground = true,
            Name = "LinkDesk-X11-XDND"
        };
        _x11Thread.Start();
    }

    public void UpdateDragArmState(bool isLeftButtonDown)
    {
        if (_display == IntPtr.Zero || _edgeWindow == IntPtr.Zero) return;
        bool shouldShow = _network.State == ConnectionState.Connected && isLeftButtonDown;
        if (shouldShow == _isEdgeVisible) return;

        _isEdgeVisible = shouldShow;
        if (shouldShow)
        {
            PositionEdgeWindow();
            XMapRaised(_display, _edgeWindow);
        }
        else
        {
            XUnmapWindow(_display, _edgeWindow);
        }
        XFlush(_display);
    }

    public void NotifyOutgoingMouseUp(double normalizedX, double normalizedY)
    {
        if (_activeOutgoingDragSessionId is null) return;
        string sessionId = _activeOutgoingDragSessionId;
        _activeOutgoingDragSessionId = null;

        _ = _network.SendAsync(Protocol.SerializeJson(
            MessageType.DragDrop,
            new DragDropPayload(sessionId, normalizedX, normalizedY)));
    }

    public void HandleRemoteDragStart(ReadOnlySpan<byte> frame)
    {
        var payload = Protocol.DeserializeJson<DragStartPayload>(frame[1..]);
        _remoteDropRequested = false;
        _remoteCancelRequested = false;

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

            if (localPaths.Count == 0 || _remoteCancelRequested) return;
            _outgoingToLocalPaths = localPaths.ToArray();
            WaitAndDeliverXdndDrop();
        });
    }

    public void HandleRemoteDragDrop(ReadOnlySpan<byte> frame)
    {
        _ = Protocol.DeserializeJson<DragDropPayload>(frame[1..]);
        _remoteDropRequested = true;
    }

    public void HandleRemoteDragCancel(ReadOnlySpan<byte> frame)
    {
        _ = Protocol.DeserializeJson<DragCancelPayload>(frame[1..]);
        _remoteCancelRequested = true;
    }

    private void X11EventLoop(CancellationToken ct)
    {
        _display = XOpenDisplay(IntPtr.Zero);
        if (_display == IntPtr.Zero) return;

        int screen = XDefaultScreen(_display);
        IntPtr root = XRootWindow(_display, screen);

        _xdndAware = XInternAtom(_display, "XdndAware", false);
        _xdndEnter = XInternAtom(_display, "XdndEnter", false);
        _xdndPosition = XInternAtom(_display, "XdndPosition", false);
        _xdndStatus = XInternAtom(_display, "XdndStatus", false);
        _xdndDrop = XInternAtom(_display, "XdndDrop", false);
        _xdndFinished = XInternAtom(_display, "XdndFinished", false);
        _xdndSelection = XInternAtom(_display, "XdndSelection", false);
        _xdndActionCopy = XInternAtom(_display, "XdndActionCopy", false);
        _textUriList = XInternAtom(_display, "text/uri-list", false);
        _linkDeskProp = XInternAtom(_display, "LINKDESK_XDND_DATA", false);

        var attrs = new XSetWindowAttributes { override_redirect = 1 };
        const ulong CWOverrideRedirect = 1UL << 9;
        _edgeWindow = XCreateWindow(
            _display, root, 0, 0, 4, 100, 0, 0, 2 /* InputOnly */, IntPtr.Zero, CWOverrideRedirect, ref attrs);

        // Advertise XDND v5 support on the edge window
        IntPtr version = (IntPtr)5;
        XChangeProperty(_display, _edgeWindow, _xdndAware, 4 /* XA_ATOM */, 32, PropModeReplace, ref version, 1);
        XSelectInput(_display, _edgeWindow, StructureNotifyMask | PropertyChangeMask);
        XFlush(_display);

        IntPtr evBuf = Marshal.AllocHGlobal(192);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (XPending(_display) == 0)
                {
                    Thread.Sleep(5);
                    continue;
                }

                XNextEvent(_display, evBuf);
                int type = Marshal.ReadInt32(evBuf, 0);

                if (type == ClientMessage)
                {
                    HandleClientMessage(evBuf);
                }
                else if (type == SelectionNotify)
                {
                    HandleSelectionNotify(evBuf);
                }
                else if (type == SelectionRequest)
                {
                    HandleSelectionRequest(evBuf);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(evBuf);
            if (_edgeWindow != IntPtr.Zero) XDestroyWindow(_display, _edgeWindow);
            XCloseDisplay(_display);
        }
    }

    private void PositionEdgeWindow()
    {
        _layout.RefreshLocalBounds();
        ScreenRect b = _layout.LocalVirtualBounds;
        const int thickness = 4;

        (int x, int y, int w, int h) = _layout.RemotePosition switch
        {
            RelativePosition.Right => (b.Right - thickness, b.Top, thickness, b.Height),
            RelativePosition.Left => (b.Left, b.Top, thickness, b.Height),
            RelativePosition.Bottom => (b.Left, b.Bottom - thickness, b.Width, thickness),
            RelativePosition.Top => (b.Left, b.Top, b.Width, thickness),
            _ => (b.Right - thickness, b.Top, thickness, b.Height)
        };

        XMoveResizeWindow(_display, _edgeWindow, x, y, (uint)w, (uint)h);
    }

    private void HandleClientMessage(IntPtr evBuf)
    {
        // XClientMessageEvent layout on x86_64: message_type at offset 40, data.l[0..4] at offset 56
        IntPtr msgType = Marshal.ReadIntPtr(evBuf, 40);
        IntPtr l0 = Marshal.ReadIntPtr(evBuf, 56);
        IntPtr l2 = Marshal.ReadIntPtr(evBuf, 72);

        if (msgType == _xdndEnter)
        {
            _currentDragSourceWin = l0;
        }
        else if (msgType == _xdndPosition)
        {
            _currentDragSourceWin = l0;
            SendXdndStatus(_currentDragSourceWin, accept: true);

            // Trigger immediate transfer + cursor hand-off as soon as the drag hits the edge
            XConvertSelection(_display, _xdndSelection, _textUriList, _linkDeskProp, _edgeWindow, IntPtr.Zero);
            XFlush(_display);
        }
        else if (msgType == _xdndDrop)
        {
            SendXdndFinished(_currentDragSourceWin);
        }
    }

    private void HandleSelectionNotify(IntPtr evBuf)
    {
        IntPtr property = Marshal.ReadIntPtr(evBuf, 56);
        if (property == IntPtr.Zero) return;

        int res = XGetWindowProperty(
            _display, _edgeWindow, _linkDeskProp, 0, 65536, true, IntPtr.Zero,
            out _, out _, out ulong nItems, out _, out IntPtr propData);

        if (res != 0 || propData == IntPtr.Zero || nItems == 0) return;

        try
        {
            string uriList = Marshal.PtrToStringUTF8(propData, (int)nItems) ?? string.Empty;
            string[] paths = uriList
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                .Select(l => Uri.TryCreate(l.Trim(), UriKind.Absolute, out var u) ? u.LocalPath : string.Empty)
                .Where(p => !string.IsNullOrEmpty(p) && (File.Exists(p) || Directory.Exists(p)))
                .ToArray();

            if (paths.Length > 0)
            {
                OnLocalFilesDraggedToEdge(paths);
            }
        }
        finally
        {
            XFree(propData);
        }
    }

    private void HandleSelectionRequest(IntPtr evBuf)
    {
        // Serve text/uri-list to the target X11 window on the receiver side
        if (_outgoingToLocalPaths is null || _outgoingToLocalPaths.Length == 0) return;

        IntPtr requestor = Marshal.ReadIntPtr(evBuf, 40);
        IntPtr target = Marshal.ReadIntPtr(evBuf, 56);
        IntPtr property = Marshal.ReadIntPtr(evBuf, 64);

        if (target == _textUriList && property != IntPtr.Zero)
        {
            string uriList = string.Join("\r\n", _outgoingToLocalPaths.Select(p => new Uri(Path.GetFullPath(p)).AbsoluteUri)) + "\r\n";
            byte[] bytes = Encoding.UTF8.GetBytes(uriList);
            IntPtr unmanaged = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, unmanaged, bytes.Length);
            XChangeProperty(_display, requestor, property, _textUriList, 8, PropModeReplace, unmanaged, bytes.Length);
            Marshal.FreeHGlobal(unmanaged);
        }

        XFlush(_display);
    }

    private void OnLocalFilesDraggedToEdge(string[] paths)
    {
        if (_network.State != ConnectionState.Connected) return;

        string sessionId = Guid.NewGuid().ToString("N");
        _activeOutgoingDragSessionId = sessionId;

        _isEdgeVisible = false;
        XUnmapWindow(_display, _edgeWindow);
        XFlush(_display);

        RequestHandoffToRemote?.Invoke(0.02, 0.5);

        _ = Task.Run(async () =>
        {
            var sent = await _fileTransfer.SendFilesAsync(paths, isForDragDrop: true);
            if (sent.Count == 0)
            {
                _activeOutgoingDragSessionId = null;
                return;
            }

            long totalBytes = sent.Sum(s => s.TotalBytes);
            var startPayload = new DragStartPayload(
                sessionId,
                sent.Select(s => s.TransferId).ToArray(),
                sent.Select(s => s.RelativePath).ToArray(),
                totalBytes);
            await _network.SendAsync(Protocol.SerializeJson(MessageType.DragStart, startPayload));
        });
    }

    private void WaitAndDeliverXdndDrop()
    {
        // Wait until Machine A releases the mouse button (DragDrop) or cancels
        while (!_remoteDropRequested && !_remoteCancelRequested)
        {
            Thread.Sleep(15);
        }

        if (_remoteCancelRequested || _display == IntPtr.Zero || _outgoingToLocalPaths is null) return;

        // Claim XdndSelection ownership on our edge window so target X11 apps can read text/uri-list
        XSetSelectionOwner(_display, _xdndSelection, _edgeWindow, IntPtr.Zero);

        // Query pointer to find the X11 window directly under the cursor
        IntPtr root = XRootWindow(_display, XDefaultScreen(_display));
        XQueryPointer(_display, root, out _, out IntPtr childWin, out int rootX, out int rootY, out _, out _, out _);
        if (childWin != IntPtr.Zero)
        {
            SendXdndClientMessage(childWin, _xdndEnter, _edgeWindow, (IntPtr)(5 << 24), _textUriList, IntPtr.Zero, IntPtr.Zero);
            SendXdndClientMessage(childWin, _xdndPosition, _edgeWindow, IntPtr.Zero, (IntPtr)((rootX << 16) | (rootY & 0xFFFF)), IntPtr.Zero, _xdndActionCopy);
            SendXdndClientMessage(childWin, _xdndDrop, _edgeWindow, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            XFlush(_display);
        }
    }

    private void SendXdndStatus(IntPtr targetWin, bool accept)
    {
        SendXdndClientMessage(
            targetWin, _xdndStatus, _edgeWindow,
            accept ? (IntPtr)1 : IntPtr.Zero,
            IntPtr.Zero, IntPtr.Zero,
            accept ? _xdndActionCopy : IntPtr.Zero);
        XFlush(_display);
    }

    private void SendXdndFinished(IntPtr targetWin)
    {
        SendXdndClientMessage(targetWin, _xdndFinished, _edgeWindow, (IntPtr)1, _xdndActionCopy, IntPtr.Zero, IntPtr.Zero);
        XFlush(_display);
    }

    private void SendXdndClientMessage(IntPtr targetWin, IntPtr msgType, IntPtr l0, IntPtr l1, IntPtr l2, IntPtr l3, IntPtr l4)
    {
        IntPtr ev = Marshal.AllocHGlobal(192);
        try
        {
            for (int i = 0; i < 192; i += 8) Marshal.WriteInt64(ev, i, 0);
            Marshal.WriteInt32(ev, 0, ClientMessage);
            Marshal.WriteIntPtr(ev, 24, _display);
            Marshal.WriteIntPtr(ev, 32, targetWin);
            Marshal.WriteIntPtr(ev, 40, msgType);
            Marshal.WriteInt32(ev, 48, 32); // format = 32
            Marshal.WriteIntPtr(ev, 56, l0);
            Marshal.WriteIntPtr(ev, 64, l1);
            Marshal.WriteIntPtr(ev, 72, l2);
            Marshal.WriteIntPtr(ev, 80, l3);
            Marshal.WriteIntPtr(ev, 88, l4);
            XSendEvent(_display, targetWin, false, 0, ev);
        }
        finally
        {
            Marshal.FreeHGlobal(ev);
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XSetWindowAttributes
    {
        public IntPtr background_pixmap; public ulong background_pixel; public IntPtr border_pixmap; public ulong border_pixel;
        public int bit_gravity; public int win_gravity; public int backing_store; public ulong backing_planes;
        public ulong backing_pixel; public int save_under; public long event_mask; public long do_not_propagate_mask;
        public int override_redirect; public IntPtr colormap; public IntPtr cursor;
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XDefaultScreen(IntPtr display);
    [DllImport("libX11.so.6")] private static extern IntPtr XRootWindow(IntPtr display, int screen);
    [DllImport("libX11.so.6")] private static extern IntPtr XInternAtom(IntPtr display, string atomName, bool onlyIfExists);
    [DllImport("libX11.so.6")] private static extern IntPtr XCreateWindow(IntPtr display, IntPtr parent, int x, int y, uint width, uint height, uint borderWidth, int depth, uint @class, IntPtr visual, ulong valuemask, ref XSetWindowAttributes attributes);
    [DllImport("libX11.so.6")] private static extern int XDestroyWindow(IntPtr display, IntPtr w);
    [DllImport("libX11.so.6")] private static extern int XMapRaised(IntPtr display, IntPtr w);
    [DllImport("libX11.so.6")] private static extern int XUnmapWindow(IntPtr display, IntPtr w);
    [DllImport("libX11.so.6")] private static extern int XMoveResizeWindow(IntPtr display, IntPtr w, int x, int y, uint width, uint height);
    [DllImport("libX11.so.6")] private static extern int XSelectInput(IntPtr display, IntPtr w, long eventMask);
    [DllImport("libX11.so.6")] private static extern int XChangeProperty(IntPtr display, IntPtr w, IntPtr property, IntPtr type, int format, int mode, ref IntPtr data, int nelements);
    [DllImport("libX11.so.6")] private static extern int XChangeProperty(IntPtr display, IntPtr w, IntPtr property, IntPtr type, int format, int mode, IntPtr data, int nelements);
    [DllImport("libX11.so.6")] private static extern int XConvertSelection(IntPtr display, IntPtr selection, IntPtr target, IntPtr property, IntPtr requestor, IntPtr time);
    [DllImport("libX11.so.6")] private static extern int XSetSelectionOwner(IntPtr display, IntPtr selection, IntPtr owner, IntPtr time);
    [DllImport("libX11.so.6")] private static extern int XGetWindowProperty(IntPtr display, IntPtr w, IntPtr property, long longOffset, long longLength, bool delete, IntPtr reqType, out IntPtr actualType, out int actualFormat, out ulong nItems, out ulong bytesAfter, out IntPtr prop);
    [DllImport("libX11.so.6")] private static extern int XQueryPointer(IntPtr display, IntPtr w, out IntPtr rootReturn, out IntPtr childReturn, out int rootX, out int rootY, out int winX, out int winY, out uint mask);
    [DllImport("libX11.so.6")] private static extern int XSendEvent(IntPtr display, IntPtr w, bool propagate, long eventMask, IntPtr eventSend);
    [DllImport("libX11.so.6")] private static extern int XPending(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(IntPtr display, IntPtr eventReturn);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XFree(IntPtr data);
}

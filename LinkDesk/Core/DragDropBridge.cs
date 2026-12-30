using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace LinkDesk.Core;

/// <summary>
/// Bridges native OS-level OLE drag-and-drop across the network boundary:
/// - Sender side (Machine A): activates a 3px transparent IDropTarget edge-catcher window along
///   the shared screen edge whenever the left mouse button is held down. When a file/folder
///   is dragged onto that edge, Windows OLE delivers the real CF_HDROP data object to our
///   IDropTarget.DragEnter, which starts streaming the raw files via FileTransferService,
///   sends DragStart to Machine B, and hands off cursor control.
/// - Receiver side (Machine B): waits for the staged files (or starts as soon as ready) and
///   invokes native ole32 DoDragDrop with a custom IDropSource on an STA thread so the user
///   sees a real Windows drag operation that drops into any Explorer folder or app window
///   when the mouse button is released on Machine A.
/// </summary>
public sealed class DragDropBridge : IDisposable
{
    private readonly NetworkManager _network;
    private readonly MachineLayout _layout;
    private readonly FileTransferService _fileTransfer;

    private Window? _edgeCatcherWindow;
    private EdgeDropTarget? _edgeDropTarget;
    private string? _activeOutgoingDragSessionId;

    // Receiver-side OLE drag state
    private volatile bool _remoteDropRequested;
    private volatile bool _remoteCancelRequested;

    public event Action<double, double>? RequestHandoffToRemote;

    public DragDropBridge(NetworkManager network, MachineLayout layout, FileTransferService fileTransfer)
    {
        _network = network;
        _layout = layout;
        _fileTransfer = fileTransfer;
    }

    /// <summary>
    /// Initializes the hidden edge-catcher window on the WPF UI (STA) thread.
    /// </summary>
    public void InitializeOnUiThread()
    {
        if (_edgeCatcherWindow is not null) return;

        _edgeCatcherWindow = new Window
        {
            Title = "LinkDeskEdgeDropBridge",
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(1, 0, 0, 0)),
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            Visibility = Visibility.Collapsed
        };

        _edgeCatcherWindow.SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(_edgeCatcherWindow).Handle;
            _edgeDropTarget = new EdgeDropTarget(OnLocalFilesDraggedToEdge);
            RegisterDragDrop(hwnd, _edgeDropTarget);
        };

        // Force handle creation without stealing focus
        _edgeCatcherWindow.ShowActivated = false;
        _edgeCatcherWindow.Show();
        _edgeCatcherWindow.Hide();
    }

    /// <summary>
    /// Called when local left-mouse-button state changes so the edge catcher is only active during drags.
    /// </summary>
    public void UpdateDragArmState(bool isLeftButtonDown)
    {
        if (_edgeCatcherWindow is null) return;

        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_network.State != ConnectionState.Connected || !isLeftButtonDown)
            {
                if (_edgeCatcherWindow.IsVisible)
                {
                    _edgeCatcherWindow.Hide();
                }
                return;
            }

            PositionEdgeCatcher(_edgeCatcherWindow);
            if (!_edgeCatcherWindow.IsVisible)
            {
                _edgeCatcherWindow.Show();
            }
        });
    }

    /// <summary>
    /// Called by InputCapture when the user releases the left mouse button while controlling the remote machine.
    /// </summary>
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
                    if (!string.IsNullOrEmpty(path))
                    {
                        localPaths.Add(path);
                    }
                }
                catch
                {
                }
            }

            if (localPaths.Count == 0 || _remoteCancelRequested) return;

            StartNativeOleDragOnStaThread(localPaths.ToArray());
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

    private void OnLocalFilesDraggedToEdge(string[] paths, int screenX, int screenY)
    {
        if (paths.Length == 0 || _network.State != ConnectionState.Connected) return;

        string sessionId = Guid.NewGuid().ToString("N");
        _activeOutgoingDragSessionId = sessionId;

        // Hide the edge catcher immediately so cursor can cross freely
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => _edgeCatcherWindow?.Hide());

        var (nx, ny) = _layout.NormalizeLocalPoint(screenX, screenY);
        RequestHandoffToRemote?.Invoke(nx, ny);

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

    private void StartNativeOleDragOnStaThread(string[] localFilePaths)
    {
        var staThread = new Thread(() =>
        {
            OleInitialize(IntPtr.Zero);
            try
            {
                var files = new StringCollection();
                files.AddRange(localFilePaths);

                var dataObj = new System.Windows.Forms.DataObject();
                dataObj.SetFileDropList(files);

                var dropSource = new RemoteDropSource(
                    shouldDrop: () => _remoteDropRequested,
                    shouldCancel: () => _remoteCancelRequested);

                const int DROPEFFECT_COPY = 1;
                const int DROPEFFECT_MOVE = 2;
                DoDragDrop(
                    (System.Runtime.InteropServices.ComTypes.IDataObject)dataObj,
                    dropSource,
                    DROPEFFECT_COPY | DROPEFFECT_MOVE,
                    out _);
            }
            finally
            {
                OleUninitialize();
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();
    }

    private void PositionEdgeCatcher(Window window)
    {
        _layout.RefreshLocalBounds();
        var b = _layout.LocalVirtualBounds;
        const int thickness = 4;

        switch (_layout.RemotePosition)
        {
            case RelativePosition.Right:
                window.Left = b.Right - thickness;
                window.Top = b.Top;
                window.Width = thickness;
                window.Height = b.Height;
                break;
            case RelativePosition.Left:
                window.Left = b.Left;
                window.Top = b.Top;
                window.Width = thickness;
                window.Height = b.Height;
                break;
            case RelativePosition.Bottom:
                window.Left = b.Left;
                window.Top = b.Bottom - thickness;
                window.Width = b.Width;
                window.Height = thickness;
                break;
            case RelativePosition.Top:
                window.Left = b.Left;
                window.Top = b.Top;
                window.Width = b.Width;
                window.Height = thickness;
                break;
        }
    }

    public void Dispose()
    {
        if (_edgeCatcherWindow is not null)
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                IntPtr hwnd = new WindowInteropHelper(_edgeCatcherWindow).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    RevokeDragDrop(hwnd);
                }
                _edgeCatcherWindow.Close();
            });
            _edgeCatcherWindow = null;
        }
    }

    #region Native OLE COM Interfaces (IDropTarget & IDropSource)

    [ComImport]
    [Guid("00000122-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOleDropTarget
    {
        [PreserveSig]
        int DragEnter(
            [In, MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject pDataObj,
            [In] int grfKeyState,
            [In] POINTL pt,
            [In, Out] ref int pdwEffect);

        [PreserveSig]
        int DragOver([In] int grfKeyState, [In] POINTL pt, [In, Out] ref int pdwEffect);

        [PreserveSig]
        int DragLeave();

        [PreserveSig]
        int Drop(
            [In, MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject pDataObj,
            [In] int grfKeyState,
            [In] POINTL pt,
            [In, Out] ref int pdwEffect);
    }

    [ComImport]
    [Guid("00000121-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOleDropSource
    {
        [PreserveSig]
        int QueryContinueDrag([In, MarshalAs(UnmanagedType.Bool)] bool fEscapePressed, [In] int grfKeyState);

        [PreserveSig]
        int GiveFeedback([In] int dwEffect);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTL
    {
        public int x;
        public int y;
    }

    private sealed class EdgeDropTarget : IOleDropTarget
    {
        private const int S_OK = 0;
        private const int DROPEFFECT_NONE = 0;
        private const int DROPEFFECT_COPY = 1;

        private readonly Action<string[], int, int> _onFilesEntered;

        public EdgeDropTarget(Action<string[], int, int> onFilesEntered)
        {
            _onFilesEntered = onFilesEntered;
        }

        public int DragEnter(
            System.Runtime.InteropServices.ComTypes.IDataObject pDataObj,
            int grfKeyState,
            POINTL pt,
            ref int pdwEffect)
        {
            string[]? files = ExtractFileDropPaths(pDataObj);
            if (files is { Length: > 0 })
            {
                pdwEffect = DROPEFFECT_COPY;
                _onFilesEntered(files, pt.x, pt.y);
            }
            else
            {
                pdwEffect = DROPEFFECT_NONE;
            }
            return S_OK;
        }

        public int DragOver(int grfKeyState, POINTL pt, ref int pdwEffect)
        {
            pdwEffect = DROPEFFECT_COPY;
            return S_OK;
        }

        public int DragLeave() => S_OK;

        public int Drop(
            System.Runtime.InteropServices.ComTypes.IDataObject pDataObj,
            int grfKeyState,
            POINTL pt,
            ref int pdwEffect)
        {
            pdwEffect = DROPEFFECT_NONE;
            return S_OK;
        }

        private static string[]? ExtractFileDropPaths(System.Runtime.InteropServices.ComTypes.IDataObject comDataObj)
        {
            try
            {
                var wfData = new System.Windows.Forms.DataObject(comDataObj);
                if (wfData.GetDataPresent(System.Windows.Forms.DataFormats.FileDrop))
                {
                    return wfData.GetData(System.Windows.Forms.DataFormats.FileDrop) as string[];
                }
            }
            catch
            {
            }
            return null;
        }
    }

    private sealed class RemoteDropSource : IOleDropSource
    {
        private const int S_OK = 0;
        private const int DRAGDROP_S_DROP = 0x00040100;
        private const int DRAGDROP_S_CANCEL = 0x00040101;
        private const int DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;

        private readonly Func<bool> _shouldDrop;
        private readonly Func<bool> _shouldCancel;

        public RemoteDropSource(Func<bool> shouldDrop, Func<bool> shouldCancel)
        {
            _shouldDrop = shouldDrop;
            _shouldCancel = shouldCancel;
        }

        public int QueryContinueDrag(bool fEscapePressed, int grfKeyState)
        {
            if (fEscapePressed || _shouldCancel())
            {
                return DRAGDROP_S_CANCEL;
            }

            if (_shouldDrop())
            {
                return DRAGDROP_S_DROP;
            }

            return S_OK;
        }

        public int GiveFeedback(int dwEffect) => DRAGDROP_S_USEDEFAULTCURSORS;
    }

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(IntPtr pvReserved);

    [DllImport("ole32.dll")]
    private static extern void OleUninitialize();

    [DllImport("ole32.dll")]
    private static extern int RegisterDragDrop(IntPtr hwnd, IOleDropTarget pDropTarget);

    [DllImport("ole32.dll")]
    private static extern int RevokeDragDrop(IntPtr hwnd);

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop(
        System.Runtime.InteropServices.ComTypes.IDataObject pDataObj,
        IOleDropSource pDropSource,
        int dwOKEffects,
        out int pdwEffect);

    #endregion
}

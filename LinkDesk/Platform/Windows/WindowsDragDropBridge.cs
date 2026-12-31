using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using LinkDesk.Core;

namespace LinkDesk.Platform.Windows;

/// <summary>
/// Native Windows OLE drag-and-drop bridge (IDropTarget edge-catcher on sender +
/// DoDragDrop/IDropSource/IDataObject with CF_HDROP on receiver), implemented with pure
/// Win32/COM P/Invoke so no WinForms/WPF dependency is required.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsDragDropBridge : IDragDropBridge
{
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint LWA_ALPHA = 0x02;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_HIDE = 0;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_APP_UPDATE_EDGE = 0x8001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOZORDER = 0x0004;

    private readonly NetworkManager _network;
    private readonly MachineLayout _layout;
    private readonly FileTransferService _fileTransfer;

    private Thread? _edgeThread;
    private IntPtr _edgeHwnd = IntPtr.Zero;
    private WndProcDelegate? _wndProc;
    private EdgeDropTarget? _edgeDropTarget;
    private string? _activeOutgoingDragSessionId;

    private volatile bool _remoteDropRequested;
    private volatile bool _remoteCancelRequested;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    public bool IsNativeDragDropSupported => true;
    public string ModeDescription => "Windows Native OLE Drag-and-Drop (IDropTarget / DoDragDrop)";

    public event Action<double, double>? RequestHandoffToRemote;

    public WindowsDragDropBridge(NetworkManager network, MachineLayout layout, FileTransferService fileTransfer)
    {
        _network = network;
        _layout = layout;
        _fileTransfer = fileTransfer;
    }

    public void Initialize()
    {
        if (_edgeThread is not null) return;

        var ready = new ManualResetEventSlim(false);
        _edgeThread = new Thread(() =>
        {
            OleInitialize(IntPtr.Zero);
            try
            {
                _wndProc = WindowProc;
                string className = $"LinkDeskEdge_{Guid.NewGuid():N}";
                var wc = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                    lpszClassName = className
                };
                RegisterClassEx(ref wc);

                _edgeHwnd = CreateWindowEx(
                    WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                    className,
                    "LinkDeskEdgeDropBridge",
                    WS_POPUP,
                    0, 0, 4, 100,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

                SetLayeredWindowAttributes(_edgeHwnd, 0, 1, LWA_ALPHA);
                _edgeDropTarget = new EdgeDropTarget(OnLocalFilesDraggedToEdge);
                RegisterDragDrop(_edgeHwnd, _edgeDropTarget);
                ready.Set();

                while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            finally
            {
                if (_edgeHwnd != IntPtr.Zero) RevokeDragDrop(_edgeHwnd);
                OleUninitialize();
            }
        });
        _edgeThread.SetApartmentState(ApartmentState.STA);
        _edgeThread.IsBackground = true;
        _edgeThread.Start();
        ready.Wait(TimeSpan.FromSeconds(3));
    }

    public void UpdateDragArmState(bool isLeftButtonDown)
    {
        if (_edgeHwnd == IntPtr.Zero) return;
        bool shouldShow = _network.State == ConnectionState.Connected && isLeftButtonDown;
        PostMessage(_edgeHwnd, WM_APP_UPDATE_EDGE, shouldShow ? (IntPtr)1 : IntPtr.Zero, IntPtr.Zero);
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

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_APP_UPDATE_EDGE)
        {
            if (wParam != IntPtr.Zero)
            {
                PositionEdgeCatcher(hwnd);
                ShowWindow(hwnd, SW_SHOWNOACTIVATE);
            }
            else
            {
                ShowWindow(hwnd, SW_HIDE);
            }
            return IntPtr.Zero;
        }
        if (msg == WM_DESTROY)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void PositionEdgeCatcher(IntPtr hwnd)
    {
        _layout.RefreshLocalBounds();
        ScreenRect b = _layout.LocalVirtualBounds;
        const int thickness = 8;

        (int x, int y, int w, int h) = _layout.RemotePosition switch
        {
            RelativePosition.Right => (b.Right - thickness, b.Top, thickness, b.Height),
            RelativePosition.Left => (b.Left, b.Top, thickness, b.Height),
            RelativePosition.Bottom => (b.Left, b.Bottom - thickness, b.Width, thickness),
            RelativePosition.Top => (b.Left, b.Top, b.Width, thickness),
            _ => (b.Right - thickness, b.Top, thickness, b.Height)
        };

        SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_NOACTIVATE | SWP_NOZORDER);
    }

    private void OnLocalFilesDraggedToEdge(string[] paths, int screenX, int screenY)
    {
        if (paths.Length == 0 || _network.State != ConnectionState.Connected) return;

        string sessionId = Guid.NewGuid().ToString("N");
        _activeOutgoingDragSessionId = sessionId;

        if (_edgeHwnd != IntPtr.Zero)
        {
            PostMessage(_edgeHwnd, WM_APP_UPDATE_EDGE, IntPtr.Zero, IntPtr.Zero);
        }

        // Cancel the sender's local Explorer DoDragDrop loop cleanly so it doesn't stay
        // modal on the sender PC while the user continues dragging on the remote PC.
        SendEscapeKey();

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
                // Ensure the receiver OS sees the left mouse button held down before DoDragDrop starts,
                // otherwise Windows OLE immediately aborts DoDragDrop without tracking the cursor.
                mouse_event(0x0002 /* MOUSEEVENTF_LEFTDOWN */, 0, 0, 0, UIntPtr.Zero);

                var dataObj = new FileDropDataObject(localFilePaths);
                var dropSource = new RemoteDropSource(
                    shouldDrop: () => _remoteDropRequested,
                    shouldCancel: () => _remoteCancelRequested);

                const int DROPEFFECT_COPY = 1;
                const int DROPEFFECT_MOVE = 2;
                DoDragDrop(dataObj, dropSource, DROPEFFECT_COPY | DROPEFFECT_MOVE, out _);
            }
            finally
            {
                mouse_event(0x0004 /* MOUSEEVENTF_LEFTUP */, 0, 0, 0, UIntPtr.Zero);
                OleUninitialize();
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();
    }

    public void Dispose()
    {
        if (_edgeHwnd != IntPtr.Zero)
        {
            PostMessage(_edgeHwnd, WM_DESTROY, IntPtr.Zero, IntPtr.Zero);
            _edgeHwnd = IntPtr.Zero;
        }
    }

    #region Native OLE COM Interfaces & CF_HDROP IDataObject

    [ComImport]
    [Guid("00000122-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOleDropTarget
    {
        [PreserveSig] int DragEnter([In, MarshalAs(UnmanagedType.Interface)] IDataObject pDataObj, [In] int grfKeyState, [In] POINTL pt, [In, Out] ref int pdwEffect);
        [PreserveSig] int DragOver([In] int grfKeyState, [In] POINTL pt, [In, Out] ref int pdwEffect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop([In, MarshalAs(UnmanagedType.Interface)] IDataObject pDataObj, [In] int grfKeyState, [In] POINTL pt, [In, Out] ref int pdwEffect);
    }

    [ComImport]
    [Guid("00000121-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOleDropSource
    {
        [PreserveSig] int QueryContinueDrag([In, MarshalAs(UnmanagedType.Bool)] bool fEscapePressed, [In] int grfKeyState);
        [PreserveSig] int GiveFeedback([In] int dwEffect);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTL { public int x; public int y; }

    private sealed class EdgeDropTarget : IOleDropTarget
    {
        private const int S_OK = 0;
        private const int DROPEFFECT_NONE = 0;
        private const int DROPEFFECT_COPY = 1;
        private const short CF_HDROP = 15;

        private readonly Action<string[], int, int> _onFilesEntered;

        public EdgeDropTarget(Action<string[], int, int> onFilesEntered) => _onFilesEntered = onFilesEntered;

        public int DragEnter(IDataObject pDataObj, int grfKeyState, POINTL pt, ref int pdwEffect)
        {
            string[]? files = ExtractFileDropPaths(pDataObj);
            if (files is { Length: > 0 })
            {
                pdwEffect = DROPEFFECT_COPY;
                _onFilesEntered(files, pt.x, pt.y);
            }
            else pdwEffect = DROPEFFECT_NONE;
            return S_OK;
        }

        public int DragOver(int grfKeyState, POINTL pt, ref int pdwEffect) { pdwEffect = DROPEFFECT_COPY; return S_OK; }
        public int DragLeave() => S_OK;
        public int Drop(IDataObject pDataObj, int grfKeyState, POINTL pt, ref int pdwEffect) { pdwEffect = DROPEFFECT_NONE; return S_OK; }

        private static string[]? ExtractFileDropPaths(IDataObject dataObj)
        {
            var fmt = new FORMATETC
            {
                cfFormat = CF_HDROP,
                ptd = IntPtr.Zero,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL
            };

            try
            {
                dataObj.GetData(ref fmt, out STGMEDIUM medium);
                if (medium.unionmember == IntPtr.Zero) return null;
                try
                {
                    return WindowsClipboardService.ReadHDropPaths(medium.unionmember);
                }
                finally
                {
                    ReleaseStgMedium(ref medium);
                }
            }
            catch
            {
                return null;
            }
        }
    }

    private sealed class FileDropDataObject : IDataObject
    {
        private const short CF_HDROP = 15;
        private const int DV_E_FORMATETC = unchecked((int)0x80040064);
        private const int E_NOTIMPL = unchecked((int)0x80004001);

        private readonly string[] _paths;

        public FileDropDataObject(string[] paths) => _paths = paths;

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            medium = default;
            if (format.cfFormat != CF_HDROP || (format.tymed & TYMED.TYMED_HGLOBAL) == 0)
            {
                Marshal.ThrowExceptionForHR(DV_E_FORMATETC);
            }

            medium.tymed = TYMED.TYMED_HGLOBAL;
            medium.unionmember = WindowsClipboardService.BuildHDropGlobal(_paths);
            medium.pUnkForRelease = null;
        }

        public int QueryGetData(ref FORMATETC format) =>
            format.cfFormat == CF_HDROP && (format.tymed & TYMED.TYMED_HGLOBAL) != 0 ? 0 : DV_E_FORMATETC;

        public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
        {
            var fmt = new FORMATETC
            {
                cfFormat = CF_HDROP,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL
            };
            return new SingleFormatEnumerator(fmt);
        }

        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => Marshal.ThrowExceptionForHR(E_NOTIMPL);
        public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut) { formatOut = formatIn; return 1; }
        public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release) => Marshal.ThrowExceptionForHR(E_NOTIMPL);
        public int DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection) { connection = 0; return E_NOTIMPL; }
        public void DUnadvise(int connection) => Marshal.ThrowExceptionForHR(E_NOTIMPL);
        public int EnumDAdvise(out IEnumSTATDATA? enumAdvise) { enumAdvise = null; return E_NOTIMPL; }

        private sealed class SingleFormatEnumerator : IEnumFORMATETC
        {
            private readonly FORMATETC _fmt;
            private int _index;
            public SingleFormatEnumerator(FORMATETC fmt) => _fmt = fmt;
            public int Next(int celt, FORMATETC[] rgelt, int[] pceltFetched)
            {
                if (_index == 0 && celt > 0)
                {
                    rgelt[0] = _fmt;
                    if (pceltFetched is not null && pceltFetched.Length > 0) pceltFetched[0] = 1;
                    _index = 1;
                    return 0;
                }
                if (pceltFetched is not null && pceltFetched.Length > 0) pceltFetched[0] = 0;
                return 1;
            }
            public int Skip(int celt) { _index = Math.Min(1, _index + celt); return _index == 1 ? 0 : 1; }
            public int Reset() { _index = 0; return 0; }
            public void Clone(out IEnumFORMATETC newEnum) => newEnum = new SingleFormatEnumerator(_fmt) { _index = _index };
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
            if (fEscapePressed || _shouldCancel()) return DRAGDROP_S_CANCEL;
            if (_shouldDrop()) return DRAGDROP_S_DROP;
            return S_OK;
        }

        public int GiveFeedback(int dwEffect) => DRAGDROP_S_USEDEFAULTCURSORS;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra;
        public int cbWndExtra; public IntPtr hInstance; public IntPtr hIcon; public IntPtr hCursor;
        public IntPtr hbrBackground; public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int ptX; public int ptY; }

    [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr pvReserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")] private static extern int RegisterDragDrop(IntPtr hwnd, IOleDropTarget pDropTarget);
    [DllImport("ole32.dll")] private static extern int RevokeDragDrop(IntPtr hwnd);
    [DllImport("ole32.dll")] private static extern int DoDragDrop(IDataObject pDataObj, IOleDropSource pDropSource, int dwOKEffects, out int pdwEffect);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int nExitCode);
    [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private static void SendEscapeKey()
    {
        const byte VK_ESCAPE = 0x1B;
        const uint KEYEVENTF_KEYUP = 0x0002;
        keybd_event(VK_ESCAPE, 0, 0, UIntPtr.Zero);
        keybd_event(VK_ESCAPE, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    #endregion
}

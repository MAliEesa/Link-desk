using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using LinkDesk.Core;

namespace LinkDesk.Platform.Windows;

/// <summary>
/// Windows clipboard sync using a dedicated hidden Win32 message window + AddClipboardFormatListener
/// and native CF_UNICODETEXT / CF_HDROP clipboard access (no WinForms/WPF dependency).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsClipboardService : IClipboardSyncService
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int WM_DESTROY = 0x0002;
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_HDROP = 15;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_ZEROINIT = 0x0040;

    private readonly NetworkManager _network;
    private readonly FileTransferService _fileTransfer;

    private Thread? _msgThread;
    private IntPtr _hwnd = IntPtr.Zero;
    private WndProcDelegate? _wndProc;
    private volatile bool _isApplyingRemoteClipboard;
    private string? _lastText;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    public WindowsClipboardService(NetworkManager network, FileTransferService fileTransfer)
    {
        _network = network;
        _fileTransfer = fileTransfer;
    }

    public void Start()
    {
        if (_msgThread is not null) return;

        var ready = new ManualResetEventSlim(false);
        _msgThread = new Thread(() =>
        {
            _wndProc = WindowProc;
            string className = $"LinkDeskClip_{Guid.NewGuid():N}";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                lpszClassName = className
            };
            RegisterClassEx(ref wc);

            _hwnd = CreateWindowEx(0, className, "LinkDeskClipboard", 0, 0, 0, 0, 0, new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            AddClipboardFormatListener(_hwnd);
            ready.Set();

            while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        });
        _msgThread.SetApartmentState(ApartmentState.STA);
        _msgThread.IsBackground = true;
        _msgThread.Start();
        ready.Wait(TimeSpan.FromSeconds(3));
    }

    public void Stop()
    {
        if (_hwnd != IntPtr.Zero)
        {
            PostMessage(_hwnd, WM_DESTROY, IntPtr.Zero, IntPtr.Zero);
            _hwnd = IntPtr.Zero;
        }
        _msgThread = null;
    }

    public void HandleRemoteClipboardUpdate(ReadOnlySpan<byte> frame)
    {
        var payload = Protocol.DeserializeJson<ClipboardUpdatePayload>(frame[1..]);

        if (payload.Kind == ClipboardDataKind.Text && payload.Text is not null)
        {
            _ = Task.Run(() => SetClipboardTextOnSta(payload.Text));
        }
        else if (payload.Kind == ClipboardDataKind.Files && payload.TransferIds is { Length: > 0 })
        {
            _ = Task.Run(async () =>
            {
                var receivedPaths = new List<string>(payload.TransferIds.Length);
                foreach (string id in payload.TransferIds)
                {
                    try
                    {
                        string? localPath = await _fileTransfer.WaitForIncomingFileAsync(id, TimeSpan.FromMinutes(10));
                        if (!string.IsNullOrEmpty(localPath))
                        {
                            receivedPaths.Add(localPath);
                        }
                    }
                    catch { }
                }

                if (receivedPaths.Count > 0)
                {
                    SetClipboardFilesOnSta(receivedPaths.ToArray());
                }
            });
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_CLIPBOARDUPDATE && !_isApplyingRemoteClipboard && _network.State == ConnectionState.Connected)
        {
            OnLocalClipboardChanged();
        }
        else if (msg == WM_DESTROY)
        {
            RemoveClipboardFormatListener(hwnd);
            PostQuitMessage(0);
            return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void OnLocalClipboardChanged()
    {
        if (!OpenClipboard(_hwnd)) return;
        try
        {
            if (IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                IntPtr hData = GetClipboardData(CF_UNICODETEXT);
                if (hData != IntPtr.Zero)
                {
                    IntPtr ptr = GlobalLock(hData);
                    if (ptr != IntPtr.Zero)
                    {
                        try
                        {
                            string? text = Marshal.PtrToStringUni(ptr);
                            if (!string.IsNullOrEmpty(text) && !string.Equals(text, _lastText, StringComparison.Ordinal))
                            {
                                _lastText = text;
                                byte[] frame = Protocol.SerializeJson(
                                    MessageType.ClipboardUpdate,
                                    new ClipboardUpdatePayload(ClipboardDataKind.Text, text, null, null));
                                _ = _network.SendAsync(frame);
                            }
                        }
                        finally { GlobalUnlock(hData); }
                    }
                }
            }
            else if (IsClipboardFormatAvailable(CF_HDROP))
            {
                IntPtr hDrop = GetClipboardData(CF_HDROP);
                if (hDrop != IntPtr.Zero)
                {
                    string[] paths = ReadHDropPaths(hDrop);
                    if (paths.Length > 0)
                    {
                        _ = Task.Run(async () =>
                        {
                            var sent = await _fileTransfer.SendFilesAsync(paths, isForDragDrop: false);
                            if (sent.Count == 0) return;

                            var payload = new ClipboardUpdatePayload(
                                ClipboardDataKind.Files,
                                null,
                                sent.Select(s => s.TransferId).ToArray(),
                                sent.Select(s => s.RelativePath).ToArray());
                            await _network.SendAsync(Protocol.SerializeJson(MessageType.ClipboardUpdate, payload));
                        });
                    }
                }
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    private void SetClipboardTextOnSta(string text)
    {
        var t = new Thread(() =>
        {
            _isApplyingRemoteClipboard = true;
            try
            {
                _lastText = text;
                if (!OpenClipboard(IntPtr.Zero)) return;
                try
                {
                    EmptyClipboard();
                    byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
                    IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes.Length);
                    if (hGlobal == IntPtr.Zero) return;
                    IntPtr ptr = GlobalLock(hGlobal);
                    Marshal.Copy(bytes, 0, ptr, bytes.Length);
                    GlobalUnlock(hGlobal);
                    SetClipboardData(CF_UNICODETEXT, hGlobal);
                }
                finally { CloseClipboard(); }
            }
            finally { _isApplyingRemoteClipboard = false; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(2000);
    }

    private void SetClipboardFilesOnSta(string[] paths)
    {
        var t = new Thread(() =>
        {
            _isApplyingRemoteClipboard = true;
            try
            {
                if (!OpenClipboard(IntPtr.Zero)) return;
                try
                {
                    EmptyClipboard();
                    IntPtr hGlobal = BuildHDropGlobal(paths);
                    if (hGlobal != IntPtr.Zero)
                    {
                        SetClipboardData(CF_HDROP, hGlobal);
                    }
                }
                finally { CloseClipboard(); }
            }
            finally { _isApplyingRemoteClipboard = false; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(2000);
    }

    internal static IntPtr BuildHDropGlobal(string[] paths)
    {
        // DROPFILES struct (20 bytes) + double-null-terminated UTF-16LE file list
        string joined = string.Join('\0', paths) + "\0\0";
        byte[] pathBytes = Encoding.Unicode.GetBytes(joined);
        int totalSize = 20 + pathBytes.Length;

        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (UIntPtr)totalSize);
        if (hGlobal == IntPtr.Zero) return IntPtr.Zero;

        IntPtr ptr = GlobalLock(hGlobal);
        try
        {
            Marshal.WriteInt32(ptr, 0, 20); // pFiles offset
            Marshal.WriteInt32(ptr, 16, 1); // fWide = TRUE (Unicode)
            Marshal.Copy(pathBytes, 0, IntPtr.Add(ptr, 20), pathBytes.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
        return hGlobal;
    }

    internal static string[] ReadHDropPaths(IntPtr hDrop)
    {
        uint count = DragQueryFile(hDrop, 0xFFFFFFFF, null, 0);
        var list = new List<string>((int)count);
        var sb = new StringBuilder(1024);
        for (uint i = 0; i < count; i++)
        {
            sb.Clear();
            uint len = DragQueryFile(hDrop, i, sb, (uint)sb.Capacity);
            if (len > 0) list.Add(sb.ToString());
        }
        return list.ToArray();
    }

    public void Dispose() => Stop();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra;
        public int cbWndExtra; public IntPtr hInstance; public IntPtr hIcon; public IntPtr hCursor;
        public IntPtr hbrBackground; public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int ptX; public int ptY; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int nExitCode);
    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint uFormat);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFile(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);
}

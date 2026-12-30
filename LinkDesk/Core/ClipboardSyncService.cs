using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LinkDesk.Core;

/// <summary>
/// Synchronizes clipboard text and file drop lists between the two machines
/// using Win32 AddClipboardFormatListener, with loop prevention so remote updates
/// do not echo back to the sender.
/// </summary>
public sealed class ClipboardSyncService : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    private readonly NetworkManager _network;
    private readonly FileTransferService _fileTransfer;

    private HwndSource? _hwndSource;
    private bool _isApplyingRemoteClipboard;
    private string? _lastTextHash;

    public ClipboardSyncService(NetworkManager network, FileTransferService fileTransfer)
    {
        _network = network;
        _fileTransfer = fileTransfer;
    }

    /// <summary>
    /// Must be called on the WPF UI (STA) thread.
    /// </summary>
    public void Start()
    {
        if (_hwndSource is not null) return;

        var parameters = new HwndSourceParameters("LinkDeskClipboardListener")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
        AddClipboardFormatListener(_hwndSource.Handle);
    }

    public void Stop()
    {
        if (_hwndSource is null) return;
        RemoveClipboardFormatListener(_hwndSource.Handle);
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
        _hwndSource = null;
    }

    public void HandleRemoteClipboardUpdate(ReadOnlySpan<byte> frame)
    {
        var payload = Protocol.DeserializeJson<ClipboardUpdatePayload>(frame[1..]);

        if (payload.Kind == ClipboardDataKind.Text && payload.Text is not null)
        {
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                _isApplyingRemoteClipboard = true;
                try
                {
                    _lastTextHash = payload.Text;
                    System.Windows.Clipboard.SetText(payload.Text);
                }
                catch
                {
                    // Clipboard can be briefly locked by another app
                }
                finally
                {
                    _isApplyingRemoteClipboard = false;
                }
            });
        }
        else if (payload.Kind == ClipboardDataKind.Files && payload.TransferIds is { Length: > 0 })
        {
            _ = Task.Run(async () =>
            {
                var receivedPaths = new StringCollection();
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
                    catch
                    {
                    }
                }

                if (receivedPaths.Count == 0) return;

                await System.Windows.Application.Current!.Dispatcher.InvokeAsync(() =>
                {
                    _isApplyingRemoteClipboard = true;
                    try
                    {
                        System.Windows.Clipboard.SetFileDropList(receivedPaths);
                    }
                    catch
                    {
                    }
                    finally
                    {
                        _isApplyingRemoteClipboard = false;
                    }
                });
            });
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE && !_isApplyingRemoteClipboard && _network.State == ConnectionState.Connected)
        {
            OnLocalClipboardChanged();
        }
        return IntPtr.Zero;
    }

    private void OnLocalClipboardChanged()
    {
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                string text = System.Windows.Clipboard.GetText();
                if (string.Equals(text, _lastTextHash, StringComparison.Ordinal)) return;
                _lastTextHash = text;

                byte[] frame = Protocol.SerializeJson(
                    MessageType.ClipboardUpdate,
                    new ClipboardUpdatePayload(ClipboardDataKind.Text, text, null, null));
                _ = _network.SendAsync(frame);
            }
            else if (System.Windows.Clipboard.ContainsFileDropList())
            {
                StringCollection files = System.Windows.Clipboard.GetFileDropList();
                if (files.Count == 0) return;

                string[] paths = new string[files.Count];
                files.CopyTo(paths, 0);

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
        catch
        {
            // Ignore transient clipboard access contention
        }
    }

    public void Dispose()
    {
        Stop();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}

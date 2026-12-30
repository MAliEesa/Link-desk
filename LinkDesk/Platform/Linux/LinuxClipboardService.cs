using System.Diagnostics;
using LinkDesk.Core;

namespace LinkDesk.Platform.Linux;

/// <summary>
/// Cross-session Linux clipboard synchronization for both X11 (via xclip) and Wayland (via wl-copy/wl-paste).
/// Supports UTF-8 text and file drop lists (text/uri-list) so copy-paste works identically between
/// Windows and Linux in both directions.
/// </summary>
public sealed class LinuxClipboardService : IClipboardSyncService
{
    private readonly NetworkManager _network;
    private readonly FileTransferService _fileTransfer;
    private readonly DesktopSessionKind _session;

    private CancellationTokenSource? _cts;
    private volatile bool _isApplyingRemoteClipboard;
    private string? _lastText;
    private string? _lastUriList;

    public LinuxClipboardService(
        NetworkManager network,
        FileTransferService fileTransfer,
        DesktopSessionKind session)
    {
        _network = network;
        _fileTransfer = fileTransfer;
        _session = session;
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => PollLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
    }

    public void HandleRemoteClipboardUpdate(ReadOnlySpan<byte> frame)
    {
        var payload = Protocol.DeserializeJson<ClipboardUpdatePayload>(frame[1..]);

        if (payload.Kind == ClipboardDataKind.Text && payload.Text is not null)
        {
            _ = Task.Run(async () =>
            {
                _isApplyingRemoteClipboard = true;
                try
                {
                    _lastText = payload.Text;
                    await SetClipboardAsync("text/plain;charset=utf-8", payload.Text);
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
                var receivedPaths = new List<string>(payload.TransferIds.Length);
                foreach (string id in payload.TransferIds)
                {
                    try
                    {
                        string? localPath = await _fileTransfer.WaitForIncomingFileAsync(id, TimeSpan.FromMinutes(10));
                        if (!string.IsNullOrEmpty(localPath)) receivedPaths.Add(localPath);
                    }
                    catch { }
                }

                if (receivedPaths.Count == 0) return;

                await SetClipboardFilesAsync(receivedPaths.ToArray());
            });
        }
    }

    public async Task SetClipboardFilesAsync(string[] localPaths)
    {
        string uriList = string.Join("\n", localPaths.Select(p => new Uri(Path.GetFullPath(p)).AbsoluteUri)) + "\n";
        _isApplyingRemoteClipboard = true;
        try
        {
            _lastUriList = uriList;
            await SetClipboardAsync("text/uri-list", uriList);
        }
        finally
        {
            _isApplyingRemoteClipboard = false;
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_isApplyingRemoteClipboard && _network.State == ConnectionState.Connected)
                {
                    string? uriList = await ReadClipboardAsync("text/uri-list", ct);
                    if (!string.IsNullOrWhiteSpace(uriList) && !string.Equals(uriList, _lastUriList, StringComparison.Ordinal))
                    {
                        _lastUriList = uriList;
                        string[] paths = ParseUriList(uriList);
                        if (paths.Length > 0)
                        {
                            var sent = await _fileTransfer.SendFilesAsync(paths, isForDragDrop: false, ct);
                            if (sent.Count > 0)
                            {
                                var payload = new ClipboardUpdatePayload(
                                    ClipboardDataKind.Files,
                                    null,
                                    sent.Select(s => s.TransferId).ToArray(),
                                    sent.Select(s => s.RelativePath).ToArray());
                                await _network.SendAsync(Protocol.SerializeJson(MessageType.ClipboardUpdate, payload), ct);
                            }
                        }
                    }
                    else
                    {
                        string? text = await ReadClipboardAsync("text/plain", ct);
                        if (!string.IsNullOrEmpty(text) && !string.Equals(text, _lastText, StringComparison.Ordinal))
                        {
                            _lastText = text;
                            byte[] frame = Protocol.SerializeJson(
                                MessageType.ClipboardUpdate,
                                new ClipboardUpdatePayload(ClipboardDataKind.Text, text, null, null));
                            await _network.SendAsync(frame, ct);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }

            await Task.Delay(500, ct);
        }
    }

    private static string[] ParseUriList(string uriList)
    {
        var paths = new List<string>();
        foreach (string rawLine in uriList.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.StartsWith('#') || !line.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) continue;
            if (Uri.TryCreate(line, UriKind.Absolute, out Uri? uri) && uri.IsFile)
            {
                string local = uri.LocalPath;
                if (File.Exists(local) || Directory.Exists(local))
                {
                    paths.Add(local);
                }
            }
        }
        return paths.ToArray();
    }

    private Task<string?> ReadClipboardAsync(string mimeType, CancellationToken ct)
    {
        (string exe, string args) = _session == DesktopSessionKind.LinuxWayland
            ? ("wl-paste", $"--no-newline --type {mimeType}")
            : ("xclip", $"-selection clipboard -o -t {mimeType}");
        return RunProcessReadAsync(exe, args, ct);
    }

    private Task SetClipboardAsync(string mimeType, string content)
    {
        (string exe, string args) = _session == DesktopSessionKind.LinuxWayland
            ? ("wl-copy", $"--type {mimeType}")
            : ("xclip", $"-selection clipboard -i -t {mimeType}");
        return RunProcessWriteAsync(exe, args, content);
    }

    private static async Task<string?> RunProcessReadAsync(string exe, string args, CancellationToken ct)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo(exe, args)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            string output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return proc.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task RunProcessWriteAsync(string exe, string args, string input)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo(exe, args)
                {
                    RedirectStandardInput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            await proc.StandardInput.WriteAsync(input);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync();
        }
        catch
        {
        }
    }

    public void Dispose() => Stop();
}

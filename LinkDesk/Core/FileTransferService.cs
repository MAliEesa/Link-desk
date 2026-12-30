using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;

namespace LinkDesk.Core;

public sealed record FileTransferProgressInfo(
    string TransferId,
    string FileName,
    long BytesTransferred,
    long TotalBytes,
    bool IsOutgoing,
    bool IsCompleted,
    bool IsVerified);

/// <summary>
/// Transfers any file type (and recursively enumerated folders) as raw byte streams
/// in 64 KB chunks with original filenames/extensions preserved and SHA-256 integrity verification.
/// </summary>
public sealed class FileTransferService
{
    public const int ChunkSize = 64 * 1024;

    private readonly NetworkManager _network;
    private readonly string _downloadsDir;
    private readonly string _dragStagingDir;

    private sealed class IncomingTransferState
    {
        public required FileTransferInitPayload Init { get; init; }
        public required string TempPath { get; init; }
        public required string FinalPath { get; init; }
        public required FileStream Stream { get; init; }
        public long BytesReceived { get; set; }
        public TaskCompletionSource<string?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<string, IncomingTransferState> _incoming = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _completedIncomingPaths = new();

    public event Action<FileTransferProgressInfo>? ProgressChanged;

    public FileTransferService(NetworkManager network)
    {
        _network = network;
        _downloadsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "LinkDesk");
        _dragStagingDir = Path.Combine(Path.GetTempPath(), "LinkDesk", "DragStaging");

        Directory.CreateDirectory(_downloadsDir);
        Directory.CreateDirectory(_dragStagingDir);
    }

    /// <summary>
    /// Expands files and folders into individual file entries with preserved relative paths,
    /// computes SHA-256 hashes, and streams them over the encrypted TCP connection.
    /// </summary>
    public async Task<List<(string TransferId, string RelativePath, long TotalBytes)>> SendFilesAsync(
        IEnumerable<string> localPaths,
        bool isForDragDrop,
        CancellationToken ct = default)
    {
        var filesToSend = ExpandPaths(localPaths);
        var sentMetadata = new List<(string TransferId, string RelativePath, long TotalBytes)>(filesToSend.Count);

        foreach (var (fullPath, relativePath) in filesToSend)
        {
            string transferId = Guid.NewGuid().ToString("N");
            var info = new FileInfo(fullPath);
            long totalBytes = info.Length;
            string sha256 = await ComputeSha256Async(fullPath, ct);

            sentMetadata.Add((transferId, relativePath, totalBytes));

            var init = new FileTransferInitPayload(transferId, relativePath, totalBytes, sha256, isForDragDrop);
            await _network.SendAsync(Protocol.SerializeJson(MessageType.FileTransferInit, init), ct);

            byte[] buffer = new byte[ChunkSize];
            long offset = 0;

            await using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, useAsync: true))
            {
                int bytesRead;
                while ((bytesRead = await fs.ReadAsync(buffer, ct)) > 0)
                {
                    byte[] chunkFrame = Protocol.SerializeFileChunk(transferId, offset, buffer.AsSpan(0, bytesRead));
                    await _network.SendAsync(chunkFrame, ct);
                    offset += bytesRead;

                    ProgressChanged?.Invoke(new FileTransferProgressInfo(
                        transferId,
                        Path.GetFileName(relativePath),
                        offset,
                        totalBytes,
                        IsOutgoing: true,
                        IsCompleted: false,
                        IsVerified: false));
                }
            }

            await _network.SendAsync(
                Protocol.SerializeJson(MessageType.FileTransferComplete, new FileTransferCompletePayload(transferId, true, null)),
                ct);

            ProgressChanged?.Invoke(new FileTransferProgressInfo(
                transferId,
                Path.GetFileName(relativePath),
                totalBytes,
                totalBytes,
                IsOutgoing: true,
                IsCompleted: true,
                IsVerified: true));
        }

        return sentMetadata;
    }

    public Task<string?> WaitForIncomingFileAsync(string transferId, TimeSpan timeout)
    {
        var tcs = _completedIncomingPaths.GetOrAdd(
            transferId,
            _ => new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously));

        return tcs.Task.WaitAsync(timeout);
    }

    public void HandleFileTransferInit(ReadOnlySpan<byte> frame)
    {
        var init = Protocol.DeserializeJson<FileTransferInitPayload>(frame[1..]);

        string baseDir = init.IsForDragDrop
            ? Path.Combine(_dragStagingDir, init.TransferId)
            : _downloadsDir;

        // Prevent path traversal from malformed relative paths
        string safeRelative = init.RelativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        string finalPath = Path.GetFullPath(Path.Combine(baseDir, safeRelative));
        string baseFull = Path.GetFullPath(baseDir);
        if (!finalPath.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase))
        {
            finalPath = Path.Combine(baseFull, Path.GetFileName(safeRelative));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        string tempPath = finalPath + ".part";

        var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, ChunkSize, useAsync: true);
        var state = new IncomingTransferState
        {
            Init = init,
            TempPath = tempPath,
            FinalPath = finalPath,
            Stream = fs
        };

        _incoming[init.TransferId] = state;
        _completedIncomingPaths.TryAdd(init.TransferId, state.Completion);

        ProgressChanged?.Invoke(new FileTransferProgressInfo(
            init.TransferId,
            Path.GetFileName(finalPath),
            0,
            init.TotalBytes,
            IsOutgoing: false,
            IsCompleted: false,
            IsVerified: false));
    }

    public void HandleFileChunk(ReadOnlyMemory<byte> frame)
    {
        var (transferId, offset, chunkData) = Protocol.DeserializeFileChunk(frame);
        if (!_incoming.TryGetValue(transferId, out var state)) return;

        lock (state.Stream)
        {
            if (state.Stream.Position != offset)
            {
                state.Stream.Seek(offset, SeekOrigin.Begin);
            }
            state.Stream.Write(chunkData.Span);
            state.BytesReceived += chunkData.Length;
        }

        ProgressChanged?.Invoke(new FileTransferProgressInfo(
            transferId,
            Path.GetFileName(state.FinalPath),
            state.BytesReceived,
            state.Init.TotalBytes,
            IsOutgoing: false,
            IsCompleted: false,
            IsVerified: false));
    }

    public void HandleFileTransferComplete(ReadOnlySpan<byte> frame)
    {
        var complete = Protocol.DeserializeJson<FileTransferCompletePayload>(frame[1..]);
        if (!_incoming.TryRemove(complete.TransferId, out var state)) return;
        _ = CompleteFileTransferAsync(complete, state);
    }

    private async Task CompleteFileTransferAsync(FileTransferCompletePayload complete, IncomingTransferState state)
    {
        try
        {
            await state.Stream.FlushAsync();
            await state.Stream.DisposeAsync();

            if (!complete.Success)
            {
                TryDelete(state.TempPath);
                state.Completion.TrySetResult(null);
                return;
            }

            string actualHash = await ComputeSha256Async(state.TempPath, CancellationToken.None);
            bool verified = string.Equals(actualHash, state.Init.Sha256Hex, StringComparison.OrdinalIgnoreCase);

            if (!verified)
            {
                TryDelete(state.TempPath);
                state.Completion.TrySetResult(null);
                await _network.SendAsync(Protocol.SerializeJson(
                    MessageType.FileTransferAck,
                    new FileTransferAckPayload(complete.TransferId, false, null, "SHA-256 checksum mismatch")));
                return;
            }

            if (File.Exists(state.FinalPath))
            {
                File.Delete(state.FinalPath);
            }
            File.Move(state.TempPath, state.FinalPath);

            state.Completion.TrySetResult(state.FinalPath);

            ProgressChanged?.Invoke(new FileTransferProgressInfo(
                complete.TransferId,
                Path.GetFileName(state.FinalPath),
                state.Init.TotalBytes,
                state.Init.TotalBytes,
                IsOutgoing: false,
                IsCompleted: true,
                IsVerified: true));

            await _network.SendAsync(Protocol.SerializeJson(
                MessageType.FileTransferAck,
                new FileTransferAckPayload(complete.TransferId, true, state.FinalPath, null)));
        }
        catch (Exception ex)
        {
            state.Completion.TrySetResult(null);
            await _network.SendAsync(Protocol.SerializeJson(
                MessageType.FileTransferAck,
                new FileTransferAckPayload(complete.TransferId, false, null, ex.Message)));
        }
    }

    private static List<(string FullPath, string RelativePath)> ExpandPaths(IEnumerable<string> paths)
    {
        var result = new List<(string, string)>();
        foreach (string path in paths)
        {
            if (File.Exists(path))
            {
                result.Add((path, Path.GetFileName(path)));
            }
            else if (Directory.Exists(path))
            {
                string rootName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.Combine(rootName, Path.GetRelativePath(path, file));
                    result.Add((file, rel));
                }
            }
        }
        return result;
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

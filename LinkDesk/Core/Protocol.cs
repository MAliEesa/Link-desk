using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace LinkDesk.Core;

/// <summary>
/// Wire message types exchanged over the LinkDesk TCP connection.
/// </summary>
public enum MessageType : byte
{
    // Pairing & session control (PairHello/PairChallenge/PairVerify happen before AES session key is active)
    PairHello = 1,
    PairChallenge = 2,
    PairVerify = 3,
    PairResult = 4,

    // Core KVM & sync messages (all AES-256-GCM encrypted after pairing)
    MouseMove = 10,
    MouseClick = 11,
    KeyEvent = 12,
    FocusSwitch = 13,
    LayoutSync = 14,
    ClipboardUpdate = 20,

    // File transfer messages
    FileTransferInit = 30,
    FileChunk = 31,
    FileTransferComplete = 32,
    FileTransferAck = 33,

    // Native Drag-and-Drop bridge messages
    DragStart = 40,
    DragDrop = 41,
    DragCancel = 42,

    // Connection keepalive
    Heartbeat = 50
}

public sealed record PairHelloPayload(string MachineName, string ClientNonceBase64, int ScreenWidth, int ScreenHeight);
public sealed record PairChallengePayload(string MachineName, string ServerNonceBase64, int ScreenWidth, int ScreenHeight);
public sealed record PairVerifyPayload(string ClientProofBase64);
public sealed record PairResultPayload(bool Accepted, string Reason, string ServerProofBase64);

public sealed record MouseMovePayload(double NormalizedX, double NormalizedY, int WheelDelta, int HorizontalWheelDelta);
public sealed record MouseClickPayload(MouseButtonKind Button, bool IsDown, double NormalizedX, double NormalizedY);
public sealed record KeyEventPayload(int VirtualKey, int ScanCode, bool IsDown, bool IsExtended);
public sealed record FocusSwitchPayload(bool TargetOwnsCursor, double EntryNormalizedX, double EntryNormalizedY);
public sealed record LayoutSyncPayload(RelativePosition SenderSeesRemoteAt, int ScreenWidth, int ScreenHeight);

public sealed record ClipboardUpdatePayload(ClipboardDataKind Kind, string? Text, string[]? TransferIds, string[]? FileNames);

public sealed record FileTransferInitPayload(
    string TransferId,
    string RelativePath,
    long TotalBytes,
    string Sha256Hex,
    bool IsForDragDrop);

public sealed record FileTransferCompletePayload(string TransferId, bool Success, string? ErrorMessage);
public sealed record FileTransferAckPayload(string TransferId, bool Accepted, string? SavedLocalPath, string? ErrorMessage);

public sealed record DragStartPayload(string DragSessionId, string[] TransferIds, string[] FileNames, long TotalBytes);
public sealed record DragDropPayload(string DragSessionId, double NormalizedX, double NormalizedY);
public sealed record DragCancelPayload(string DragSessionId);

public sealed record HeartbeatPayload(long TimestampUtcTicks);

public enum MouseButtonKind : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
    XButton1 = 3,
    XButton2 = 4
}

public enum ClipboardDataKind : byte
{
    Text = 1,
    Files = 2
}

/// <summary>
/// Represents a single framed message on the wire:
/// [4-byte big-endian payload length][1-byte MessageType][payload bytes].
/// For FileChunk, payload is raw binary: [16-byte TransferId ASCII/UTF8? -> 4-byte idLen + idBytes + 8-byte offset + raw chunk bytes]
/// so large files transfer without Base64 overhead. All other messages use UTF-8 JSON.
/// </summary>
public static class Protocol
{
    public const int MaxFrameSize = 16 * 1024 * 1024; // 16 MB safety cap

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static byte[] SerializeJson<T>(MessageType type, T payload)
    {
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        byte[] frame = new byte[1 + jsonBytes.Length];
        frame[0] = (byte)type;
        Buffer.BlockCopy(jsonBytes, 0, frame, 1, jsonBytes.Length);
        return frame;
    }

    public static T DeserializeJson<T>(ReadOnlySpan<byte> payloadWithoutType)
    {
        return JsonSerializer.Deserialize<T>(payloadWithoutType, JsonOptions)
               ?? throw new InvalidDataException($"Failed to deserialize {typeof(T).Name}.");
    }

    /// <summary>
    /// Serializes a raw binary FileChunk frame without Base64 encoding overhead:
    /// [1-byte MessageType.FileChunk][4-byte idLen][UTF8 transferId][8-byte offset][4-byte dataLen][raw chunk bytes].
    /// </summary>
    public static byte[] SerializeFileChunk(string transferId, long offset, ReadOnlySpan<byte> chunkData)
    {
        byte[] idBytes = Encoding.UTF8.GetBytes(transferId);
        int totalLen = 1 + 4 + idBytes.Length + 8 + 4 + chunkData.Length;
        byte[] frame = new byte[totalLen];
        Span<byte> span = frame.AsSpan();

        int pos = 0;
        span[pos++] = (byte)MessageType.FileChunk;
        BinaryPrimitives.WriteInt32BigEndian(span.Slice(pos, 4), idBytes.Length);
        pos += 4;
        idBytes.CopyTo(span.Slice(pos, idBytes.Length));
        pos += idBytes.Length;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(pos, 8), offset);
        pos += 8;
        BinaryPrimitives.WriteInt32BigEndian(span.Slice(pos, 4), chunkData.Length);
        pos += 4;
        chunkData.CopyTo(span.Slice(pos, chunkData.Length));

        return frame;
    }

    public static (string TransferId, long Offset, ReadOnlyMemory<byte> ChunkData) DeserializeFileChunk(
        ReadOnlyMemory<byte> frameMemory)
    {
        ReadOnlySpan<byte> span = frameMemory.Span;
        int pos = 1; // skip MessageType byte
        int idLen = BinaryPrimitives.ReadInt32BigEndian(span.Slice(pos, 4));
        pos += 4;
        string transferId = Encoding.UTF8.GetString(span.Slice(pos, idLen));
        pos += idLen;
        long offset = BinaryPrimitives.ReadInt64BigEndian(span.Slice(pos, 8));
        pos += 8;
        int dataLen = BinaryPrimitives.ReadInt32BigEndian(span.Slice(pos, 4));
        pos += 4;
        ReadOnlyMemory<byte> data = frameMemory.Slice(pos, dataLen);

        return (transferId, offset, data);
    }
}

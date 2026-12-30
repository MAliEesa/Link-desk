using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace LinkDesk.Core;

public enum ConnectionState
{
    Disconnected,
    Listening,
    Connecting,
    Pairing,
    Connected
}

/// <summary>
/// Manages the TCP socket server/client, AES-256-GCM encrypted framing,
/// connection lifecycle, heartbeats, and automatic client reconnection.
/// </summary>
public sealed class NetworkManager : IDisposable
{
    private readonly PairingService _pairingService;
    private readonly MachineLayout _layout;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private TcpListener? _listener;
    private TcpClient? _activeClient;
    private NetworkStream? _activeStream;
    private AesGcm? _aesGcm;
    private long _sendNonceCounter;

    private CancellationTokenSource? _serviceCts;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _reconnectCts;

    private string? _reconnectHost;
    private int _reconnectPort;
    private string? _reconnectTargetName;
    private string? _reconnectSecurityKey;
    private bool _userRequestedDisconnect;

    private DateTime _lastReceiveUtc = DateTime.UtcNow;

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public string? ConnectedPeerName { get; private set; }
    public string LastStatusMessage { get; private set; } = "Not connected";

    public event Action<ConnectionState, string?, string>? ConnectionStateChanged;
    public event Action<MessageType, ReadOnlyMemory<byte>>? MessageReceived;

    public NetworkManager(PairingService pairingService, MachineLayout layout)
    {
        _pairingService = pairingService;
        _layout = layout;
    }

    public void StartListening(int port)
    {
        Stop();
        _userRequestedDisconnect = false;
        _serviceCts = new CancellationTokenSource();

        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        SetState(ConnectionState.Listening, null, $"Listening on port {port}");

        _ = Task.Run(() => AcceptLoopAsync(_serviceCts.Token));
    }

    /// <summary>
    /// Connects to a remote LinkDesk instance by machine name or IP address using the displayed security key.
    /// Automatically retries if the connection drops until Disconnect() is called.
    /// </summary>
    public async Task<(bool Success, string Message)> ConnectToPeerAsync(
        string targetNameOrIp,
        int port,
        string securityKey,
        CancellationToken ct = default)
    {
        _userRequestedDisconnect = false;
        _reconnectCts?.Cancel();
        _reconnectCts = new CancellationTokenSource();

        SetState(ConnectionState.Connecting, null, $"Resolving {targetNameOrIp}...");

        string? resolvedIp = await _pairingService.ResolveTargetAddressAsync(targetNameOrIp, ct);
        if (string.IsNullOrWhiteSpace(resolvedIp))
        {
            SetState(ConnectionState.Listening, null, $"Could not find '{targetNameOrIp}' on LAN.");
            return (false, $"Could not find '{targetNameOrIp}' on the local network. Try entering its IP address directly.");
        }

        _reconnectHost = resolvedIp;
        _reconnectPort = port;
        _reconnectTargetName = targetNameOrIp;
        _reconnectSecurityKey = securityKey;

        return await ConnectInternalAsync(resolvedIp, port, targetNameOrIp, securityKey, ct);
    }

    public void Disconnect()
    {
        _userRequestedDisconnect = true;
        _reconnectCts?.Cancel();
        CloseActiveSession("Disconnected by user");
    }

    public async Task SendAsync(byte[] plainFrame, CancellationToken ct = default)
    {
        NetworkStream? stream = _activeStream;
        AesGcm? aes = _aesGcm;
        if (stream is null || aes is null || State != ConnectionState.Connected)
        {
            return;
        }

        await _sendLock.WaitAsync(ct);
        try
        {
            // Re-check after acquiring lock
            if (_activeStream is null || _aesGcm is null || State != ConnectionState.Connected)
                return;

            await WriteEncryptedFrameAsync(_activeStream, _aesGcm, plainFrame, ct);
        }
        catch (Exception)
        {
            // Receive/heartbeat loop will handle disconnect & reconnect
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct);
                if (State == ConnectionState.Connected)
                {
                    // Already paired in a 1-to-1 session; reject extra connections.
                    client.Dispose();
                    continue;
                }

                ConfigureSocket(client);
                _ = Task.Run(() => HandleIncomingClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleIncomingClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            NetworkStream stream = client.GetStream();
            SetState(ConnectionState.Pairing, null, "Incoming pairing request...");

            var (success, peerName, sessionAesKey, error) =
                await _pairingService.RunServerHandshakeAsync(stream, ct);

            if (!success || sessionAesKey is null || peerName is null)
            {
                client.Dispose();
                SetState(ConnectionState.Listening, null, $"Pairing rejected: {error}");
                return;
            }

            StartActiveSession(client, stream, peerName, sessionAesKey);
        }
        catch (Exception ex)
        {
            client.Dispose();
            SetState(ConnectionState.Listening, null, $"Pairing error: {ex.Message}");
        }
    }

    private async Task<(bool Success, string Message)> ConnectInternalAsync(
        string host,
        int port,
        string expectedNameOrIp,
        string securityKey,
        CancellationToken ct)
    {
        TcpClient? client = null;
        try
        {
            SetState(ConnectionState.Connecting, null, $"Connecting to {host}:{port}...");
            client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            await client.ConnectAsync(host, port, timeoutCts.Token);
            ConfigureSocket(client);

            NetworkStream stream = client.GetStream();
            SetState(ConnectionState.Pairing, null, "Verifying security key...");

            var (success, peerName, sessionAesKey, error) =
                await _pairingService.RunClientHandshakeAsync(stream, expectedNameOrIp, securityKey, ct);

            if (!success || sessionAesKey is null || peerName is null)
            {
                client.Dispose();
                SetState(ConnectionState.Listening, null, error);
                return (false, error);
            }

            StartActiveSession(client, stream, peerName, sessionAesKey);
            return (true, $"Connected to {peerName}");
        }
        catch (Exception ex)
        {
            client?.Dispose();
            string msg = $"Connection failed: {ex.Message}";
            SetState(ConnectionState.Listening, null, msg);
            return (false, msg);
        }
    }

    private void StartActiveSession(TcpClient client, NetworkStream stream, string peerName, byte[] sessionAesKey)
    {
        CloseActiveSession(null, suppressStateChange: true);

        _activeClient = client;
        _activeStream = stream;
        _aesGcm = new AesGcm(sessionAesKey, tagSizeInBytes: 16);
        _sendNonceCounter = 0;
        _lastReceiveUtc = DateTime.UtcNow;
        _sessionCts = new CancellationTokenSource();

        SetState(ConnectionState.Connected, peerName, $"Connected to {peerName} (AES-256-GCM)");

        // Sync our layout immediately after connecting
        byte[] layoutFrame = Protocol.SerializeJson(
            MessageType.LayoutSync,
            new LayoutSyncPayload(
                _layout.RemotePosition,
                _layout.LocalVirtualBounds.Width,
                _layout.LocalVirtualBounds.Height));
        _ = SendAsync(layoutFrame);

        CancellationToken sessionToken = _sessionCts.Token;
        _ = Task.Run(() => ReceiveLoopAsync(stream, _aesGcm, sessionToken), sessionToken);
        _ = Task.Run(() => HeartbeatLoopAsync(sessionToken), sessionToken);
    }

    private async Task ReceiveLoopAsync(NetworkStream stream, AesGcm aes, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                byte[]? plainFrame = await ReadEncryptedFrameAsync(stream, aes, ct);
                if (plainFrame is null || plainFrame.Length == 0)
                {
                    break;
                }

                _lastReceiveUtc = DateTime.UtcNow;
                var msgType = (MessageType)plainFrame[0];
                if (msgType == MessageType.Heartbeat)
                {
                    continue;
                }

                MessageReceived?.Invoke(msgType, plainFrame);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Fall through to disconnect handling
        }

        HandleSessionDropped();
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);

                if (DateTime.UtcNow - _lastReceiveUtc > TimeSpan.FromSeconds(10))
                {
                    HandleSessionDropped();
                    break;
                }

                byte[] hb = Protocol.SerializeJson(MessageType.Heartbeat, new HeartbeatPayload(DateTime.UtcNow.Ticks));
                await SendAsync(hb, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void HandleSessionDropped()
    {
        if (_userRequestedDisconnect) return;

        bool hadReconnectTarget = !string.IsNullOrEmpty(_reconnectHost) && !string.IsNullOrEmpty(_reconnectSecurityKey);
        CloseActiveSession("Connection lost");

        if (hadReconnectTarget && _reconnectCts is not null && !_reconnectCts.IsCancellationRequested)
        {
            _ = Task.Run(() => ReconnectLoopAsync(_reconnectCts.Token));
        }
    }

    private async Task ReconnectLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_userRequestedDisconnect && State != ConnectionState.Connected)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            if (_reconnectHost is null || _reconnectTargetName is null || _reconnectSecurityKey is null) break;

            var (success, _) = await ConnectInternalAsync(
                _reconnectHost,
                _reconnectPort,
                _reconnectTargetName,
                _reconnectSecurityKey,
                ct);

            if (success) break;
        }
    }

    private void CloseActiveSession(string? reason, bool suppressStateChange = false)
    {
        _sessionCts?.Cancel();
        _sessionCts?.Dispose();
        _sessionCts = null;

        try { _activeStream?.Dispose(); } catch { }
        try { _activeClient?.Dispose(); } catch { }
        try { _aesGcm?.Dispose(); } catch { }

        _activeStream = null;
        _activeClient = null;
        _aesGcm = null;

        if (!suppressStateChange)
        {
            ConnectionState nextState = _listener is not null ? ConnectionState.Listening : ConnectionState.Disconnected;
            SetState(nextState, null, reason ?? "Disconnected");
        }
    }

    private async Task WriteEncryptedFrameAsync(NetworkStream stream, AesGcm aes, byte[] plainFrame, CancellationToken ct)
    {
        // Encrypted wire packet: [4-byte totalLen][12-byte nonce][16-byte tag][ciphertext]
        byte[] nonce = new byte[12];
        long counter = Interlocked.Increment(ref _sendNonceCounter);
        BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4, 8), counter);

        byte[] ciphertext = new byte[plainFrame.Length];
        byte[] tag = new byte[16];
        aes.Encrypt(nonce, plainFrame, ciphertext, tag);

        int payloadLen = 12 + 16 + ciphertext.Length;
        byte[] packet = new byte[4 + payloadLen];
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), payloadLen);
        Buffer.BlockCopy(nonce, 0, packet, 4, 12);
        Buffer.BlockCopy(tag, 0, packet, 16, 16);
        Buffer.BlockCopy(ciphertext, 0, packet, 32, ciphertext.Length);

        await stream.WriteAsync(packet, ct);
    }

    private static async Task<byte[]?> ReadEncryptedFrameAsync(NetworkStream stream, AesGcm aes, CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, ct)) return null;

        int payloadLen = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
        if (payloadLen < 28 || payloadLen > Protocol.MaxFrameSize) return null;

        byte[] packet = new byte[payloadLen];
        if (!await ReadExactAsync(stream, packet, ct)) return null;

        return DecryptPacket(aes, packet);
    }

    private static byte[] DecryptPacket(AesGcm aes, byte[] packet)
    {
        ReadOnlySpan<byte> nonce = packet.AsSpan(0, 12);
        ReadOnlySpan<byte> tag = packet.AsSpan(12, 16);
        ReadOnlySpan<byte> ciphertext = packet.AsSpan(28);

        byte[] plaintext = new byte[ciphertext.Length];
        aes.Decrypt(nonce, ciphertext, tag, plaintext);
        return plaintext;
    }

    internal static async Task WritePlainFrameAsync(NetworkStream stream, byte[] frame, CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, frame.Length);
        await stream.WriteAsync(lenBuf, ct);
        await stream.WriteAsync(frame, ct);
    }

    internal static async Task<byte[]?> ReadPlainFrameAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, ct)) return null;

        int len = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
        if (len <= 0 || len > Protocol.MaxFrameSize) return null;

        byte[] buf = new byte[len];
        if (!await ReadExactAsync(stream, buf, ct)) return null;
        return buf;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    private static void ConfigureSocket(TcpClient client)
    {
        client.NoDelay = true; // Disable Nagle's algorithm for low-latency mouse/keyboard events
        client.SendBufferSize = 256 * 1024;
        client.ReceiveBufferSize = 256 * 1024;
    }

    private void SetState(ConnectionState state, string? peerName, string message)
    {
        State = state;
        ConnectedPeerName = peerName;
        LastStatusMessage = message;
        ConnectionStateChanged?.Invoke(state, peerName, message);
    }

    public void Stop()
    {
        _userRequestedDisconnect = true;
        _reconnectCts?.Cancel();
        CloseActiveSession("Stopped", suppressStateChange: true);
        _serviceCts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        SetState(ConnectionState.Disconnected, null, "Disconnected");
    }

    public void Dispose()
    {
        Stop();
        _sendLock.Dispose();
    }
}

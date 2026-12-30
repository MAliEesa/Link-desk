using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LinkDesk.Core;

/// <summary>
/// Handles LAN machine-name discovery (UDP broadcast) and the mutual HMAC-SHA256
/// name+key pairing handshake before upgrading the TCP stream to AES-256-GCM.
/// </summary>
public sealed class PairingService : IDisposable
{
    private readonly KeyRotationService _keyRotation;
    private readonly MachineLayout _layout;
    private readonly ConcurrentDictionary<string, (string IpAddress, DateTime LastSeenUtc)> _discoveredPeers =
        new(StringComparer.OrdinalIgnoreCase);

    private UdpClient? _discoveryListener;
    private CancellationTokenSource? _discoveryCts;
    private int _discoveryPort = 48722;
    private int _tcpPort = 48721;

    private sealed record DiscoveryPacket(string Magic, string MachineName, int TcpPort, bool IsQuery);

    public PairingService(KeyRotationService keyRotation, MachineLayout layout)
    {
        _keyRotation = keyRotation;
        _layout = layout;
    }

    public void StartDiscovery(int discoveryPort, int tcpPort)
    {
        StopDiscovery();
        _discoveryPort = discoveryPort;
        _tcpPort = tcpPort;
        _discoveryCts = new CancellationTokenSource();

        try
        {
            _discoveryListener = new UdpClient(discoveryPort)
            {
                EnableBroadcast = true
            };
            _ = Task.Run(() => DiscoveryListenLoopAsync(_discoveryCts.Token));
        }
        catch
        {
            // Port may already be bound; direct IP connection still works as fallback.
        }
    }

    public void StopDiscovery()
    {
        _discoveryCts?.Cancel();
        try { _discoveryListener?.Dispose(); } catch { }
        _discoveryListener = null;
    }

    /// <summary>
    /// Resolves a machine name (e.g. "My Desktop") via UDP LAN broadcast or accepts a direct IP/hostname.
    /// </summary>
    public async Task<string?> ResolveTargetAddressAsync(string machineNameOrIp, CancellationToken ct)
    {
        string trimmed = machineNameOrIp.Trim();
        if (IPAddress.TryParse(trimmed, out _))
        {
            return trimmed;
        }

        if (_discoveredPeers.TryGetValue(trimmed, out var cached) &&
            DateTime.UtcNow - cached.LastSeenUtc < TimeSpan.FromSeconds(30))
        {
            return cached.IpAddress;
        }

        // Send a UDP broadcast query to locate the machine by name on the LAN
        try
        {
            using var sender = new UdpClient { EnableBroadcast = true };
            byte[] queryBytes = JsonSerializer.SerializeToUtf8Bytes(
                new DiscoveryPacket("LINKDESK_V1", _layout.LocalMachineName, _tcpPort, IsQuery: true));
            await sender.SendAsync(queryBytes, new IPEndPoint(IPAddress.Broadcast, _discoveryPort), ct);
        }
        catch
        {
            // Ignore broadcast failure; try DNS fallback below
        }

        // Wait briefly for UDP discovery response
        for (int i = 0; i < 15; i++)
        {
            await Task.Delay(100, ct);
            if (_discoveredPeers.TryGetValue(trimmed, out var found))
            {
                return found.IpAddress;
            }
        }

        // Fallback to local DNS / NetBIOS resolution
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(trimmed, ct);
            IPAddress? ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (ipv4 is not null) return ipv4.ToString();
        }
        catch
        {
        }

        return null;
    }

    public async Task<(bool Success, string? PeerName, byte[]? SessionAesKey, string Error)> RunServerHandshakeAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        byte[]? helloFrame = await NetworkManager.ReadPlainFrameAsync(stream, ct);
        if (helloFrame is null || (MessageType)helloFrame[0] != MessageType.PairHello)
        {
            return (false, null, null, "Expected PairHello.");
        }

        var hello = Protocol.DeserializeJson<PairHelloPayload>(helloFrame.AsSpan(1));
        byte[] clientNonce = Convert.FromBase64String(hello.ClientNonceBase64);

        byte[] serverNonce = RandomNumberGenerator.GetBytes(16);
        var challenge = new PairChallengePayload(
            _layout.LocalMachineName,
            Convert.ToBase64String(serverNonce),
            _layout.LocalVirtualBounds.Width,
            _layout.LocalVirtualBounds.Height);
        await NetworkManager.WritePlainFrameAsync(stream, Protocol.SerializeJson(MessageType.PairChallenge, challenge), ct);

        byte[]? verifyFrame = await NetworkManager.ReadPlainFrameAsync(stream, ct);
        if (verifyFrame is null || (MessageType)verifyFrame[0] != MessageType.PairVerify)
        {
            return (false, null, null, "Expected PairVerify.");
        }

        var verify = Protocol.DeserializeJson<PairVerifyPayload>(verifyFrame.AsSpan(1));
        byte[] clientProof = Convert.FromBase64String(verify.ClientProofBase64);

        string activeKey = _keyRotation.CurrentKey;
        byte[] expectedClientProof = KeyRotationService.ComputeHandshakeProof(activeKey, "CLIENT", clientNonce, serverNonce);

        if (!CryptographicOperations.FixedTimeEquals(clientProof, expectedClientProof))
        {
            var reject = new PairResultPayload(false, "Invalid security key or expired key.", string.Empty);
            await NetworkManager.WritePlainFrameAsync(stream, Protocol.SerializeJson(MessageType.PairResult, reject), ct);
            return (false, null, null, "Client presented an invalid or rotated security key.");
        }

        byte[] serverProof = KeyRotationService.ComputeHandshakeProof(activeKey, "SERVER", clientNonce, serverNonce);
        var accept = new PairResultPayload(true, "Paired", Convert.ToBase64String(serverProof));
        await NetworkManager.WritePlainFrameAsync(stream, Protocol.SerializeJson(MessageType.PairResult, accept), ct);

        // Lock the key for the duration of this connected session
        _keyRotation.LockKey();
        _layout.RemoteMachineName = hello.MachineName;
        _layout.UpdateRemoteScreenSize(hello.ScreenWidth, hello.ScreenHeight);

        byte[] sessionKey = KeyRotationService.DeriveSessionAesKey(activeKey, clientNonce, serverNonce);
        return (true, hello.MachineName, sessionKey, string.Empty);
    }

    public async Task<(bool Success, string? PeerName, byte[]? SessionAesKey, string Error)> RunClientHandshakeAsync(
        NetworkStream stream,
        string expectedTargetNameOrIp,
        string securityKey,
        CancellationToken ct)
    {
        byte[] clientNonce = RandomNumberGenerator.GetBytes(16);
        var hello = new PairHelloPayload(
            _layout.LocalMachineName,
            Convert.ToBase64String(clientNonce),
            _layout.LocalVirtualBounds.Width,
            _layout.LocalVirtualBounds.Height);
        await NetworkManager.WritePlainFrameAsync(stream, Protocol.SerializeJson(MessageType.PairHello, hello), ct);

        byte[]? challengeFrame = await NetworkManager.ReadPlainFrameAsync(stream, ct);
        if (challengeFrame is null || (MessageType)challengeFrame[0] != MessageType.PairChallenge)
        {
            return (false, null, null, "Expected PairChallenge.");
        }

        var challenge = Protocol.DeserializeJson<PairChallengePayload>(challengeFrame.AsSpan(1));
        if (!IPAddress.TryParse(expectedTargetNameOrIp.Trim(), out _) &&
            !string.Equals(challenge.MachineName, expectedTargetNameOrIp.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (false, null, null, $"Connected machine is '{challenge.MachineName}', expected '{expectedTargetNameOrIp}'.");
        }

        byte[] serverNonce = Convert.FromBase64String(challenge.ServerNonceBase64);
        byte[] clientProof = KeyRotationService.ComputeHandshakeProof(securityKey, "CLIENT", clientNonce, serverNonce);
        await NetworkManager.WritePlainFrameAsync(
            stream,
            Protocol.SerializeJson(MessageType.PairVerify, new PairVerifyPayload(Convert.ToBase64String(clientProof))),
            ct);

        byte[]? resultFrame = await NetworkManager.ReadPlainFrameAsync(stream, ct);
        if (resultFrame is null || (MessageType)resultFrame[0] != MessageType.PairResult)
        {
            return (false, null, null, "Expected PairResult.");
        }

        var result = Protocol.DeserializeJson<PairResultPayload>(resultFrame.AsSpan(1));
        if (!result.Accepted)
        {
            return (false, null, null, string.IsNullOrWhiteSpace(result.Reason) ? "Pairing rejected." : result.Reason);
        }

        byte[] serverProof = Convert.FromBase64String(result.ServerProofBase64);
        byte[] expectedServerProof = KeyRotationService.ComputeHandshakeProof(securityKey, "SERVER", clientNonce, serverNonce);
        if (!CryptographicOperations.FixedTimeEquals(serverProof, expectedServerProof))
        {
            return (false, null, null, "Server failed mutual key verification.");
        }

        _keyRotation.LockKey();
        _layout.RemoteMachineName = challenge.MachineName;
        _layout.UpdateRemoteScreenSize(challenge.ScreenWidth, challenge.ScreenHeight);

        byte[] sessionKey = KeyRotationService.DeriveSessionAesKey(securityKey, clientNonce, serverNonce);
        return (true, challenge.MachineName, sessionKey, string.Empty);
    }

    private async Task DiscoveryListenLoopAsync(CancellationToken ct)
    {
        if (_discoveryListener is null) return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await _discoveryListener.ReceiveAsync(ct);
                var packet = JsonSerializer.Deserialize<DiscoveryPacket>(result.Buffer);
                if (packet is null || packet.Magic != "LINKDESK_V1") continue;
                if (string.Equals(packet.MachineName, _layout.LocalMachineName, StringComparison.OrdinalIgnoreCase)) continue;

                string remoteIp = result.RemoteEndPoint.Address.ToString();
                _discoveredPeers[packet.MachineName] = (remoteIp, DateTime.UtcNow);

                if (packet.IsQuery)
                {
                    byte[] reply = JsonSerializer.SerializeToUtf8Bytes(
                        new DiscoveryPacket("LINKDESK_V1", _layout.LocalMachineName, _tcpPort, IsQuery: false));
                    await _discoveryListener.SendAsync(reply, result.RemoteEndPoint, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        StopDiscovery();
    }
}

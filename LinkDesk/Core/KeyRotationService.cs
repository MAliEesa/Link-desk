using System.Security.Cryptography;
using System.Text;

namespace LinkDesk.Core;

/// <summary>
/// Generates and automatically rotates the session pairing security key every few minutes
/// until two machines successfully connect. Once paired, the key is locked for the session
/// so it cannot be invalidated mid-session, with a manual regenerate option for re-pairing.
/// </summary>
public sealed class KeyRotationService : IDisposable
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // Ambiguity-free characters (no 0/O, 1/I)
    private readonly TimeSpan _rotationInterval;
    private readonly System.Threading.Timer _timer;
    private readonly object _lock = new();

    private string _currentKey = string.Empty;
    private bool _isLocked;
    private DateTime _nextRotationUtc;

    public event Action<string, bool>? KeyChanged;

    public KeyRotationService(TimeSpan? rotationInterval = null)
    {
        _rotationInterval = rotationInterval ?? TimeSpan.FromMinutes(3);
        _currentKey = GenerateRandomKey();
        _nextRotationUtc = DateTime.UtcNow.Add(_rotationInterval);
        _timer = new System.Threading.Timer(OnTimerTick, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public string CurrentKey
    {
        get { lock (_lock) return _currentKey; }
    }

    public bool IsLocked
    {
        get { lock (_lock) return _isLocked; }
    }

    public TimeSpan TimeUntilNextRotation
    {
        get
        {
            lock (_lock)
            {
                if (_isLocked) return TimeSpan.Zero;
                TimeSpan remaining = _nextRotationUtc - DateTime.UtcNow;
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }

    /// <summary>
    /// Locks the current key when a session is established so rotation pauses.
    /// </summary>
    public void LockKey()
    {
        string key;
        lock (_lock)
        {
            if (_isLocked) return;
            _isLocked = true;
            key = _currentKey;
        }
        KeyChanged?.Invoke(key, true);
    }

    /// <summary>
    /// Unlocks and immediately generates a fresh key (called on disconnect or manual re-pair).
    /// </summary>
    public string RegenerateKey(bool unlock = true)
    {
        string newKey;
        bool locked;
        lock (_lock)
        {
            if (unlock) _isLocked = false;
            _currentKey = GenerateRandomKey();
            _nextRotationUtc = DateTime.UtcNow.Add(_rotationInterval);
            newKey = _currentKey;
            locked = _isLocked;
        }
        KeyChanged?.Invoke(newKey, locked);
        return newKey;
    }

    /// <summary>
    /// Normalizes a user-typed key (uppercases, strips spaces/dashes) for comparison and key derivation.
    /// </summary>
    public static string NormalizeKey(string rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return string.Empty;
        var sb = new StringBuilder(rawKey.Length);
        foreach (char c in rawKey.Trim().ToUpperInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Derives a 256-bit AES session key from the shared pairing key and both handshake nonces.
    /// </summary>
    public static byte[] DeriveSessionAesKey(string securityKey, byte[] clientNonce, byte[] serverNonce)
    {
        string normalized = NormalizeKey(securityKey);
        byte[] ikm = Encoding.UTF8.GetBytes(normalized);
        byte[] salt = new byte[clientNonce.Length + serverNonce.Length];
        Buffer.BlockCopy(clientNonce, 0, salt, 0, clientNonce.Length);
        Buffer.BlockCopy(serverNonce, 0, salt, clientNonce.Length, serverNonce.Length);

        return HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            ikm,
            outputLength: 32,
            salt: salt,
            info: Encoding.UTF8.GetBytes("LinkDesk-AES256GCM-Session-v1"));
    }

    /// <summary>
    /// Computes an HMAC-SHA256 proof over the handshake transcript so the raw key is never sent over the network.
    /// </summary>
    public static byte[] ComputeHandshakeProof(string securityKey, string roleLabel, byte[] clientNonce, byte[] serverNonce)
    {
        string normalized = NormalizeKey(securityKey);
        byte[] keyBytes = Encoding.UTF8.GetBytes(normalized);
        using var hmac = new HMACSHA256(keyBytes);

        byte[] labelBytes = Encoding.UTF8.GetBytes(roleLabel);
        byte[] data = new byte[labelBytes.Length + clientNonce.Length + serverNonce.Length];
        Buffer.BlockCopy(labelBytes, 0, data, 0, labelBytes.Length);
        Buffer.BlockCopy(clientNonce, 0, data, labelBytes.Length, clientNonce.Length);
        Buffer.BlockCopy(serverNonce, 0, data, labelBytes.Length + clientNonce.Length, serverNonce.Length);

        return hmac.ComputeHash(data);
    }

    private void OnTimerTick(object? state)
    {
        string? rotatedKey = null;
        lock (_lock)
        {
            if (_isLocked) return;
            if (DateTime.UtcNow >= _nextRotationUtc)
            {
                _currentKey = GenerateRandomKey();
                _nextRotationUtc = DateTime.UtcNow.Add(_rotationInterval);
                rotatedKey = _currentKey;
            }
        }

        if (rotatedKey is not null)
        {
            KeyChanged?.Invoke(rotatedKey, false);
        }
    }

    private static string GenerateRandomKey()
    {
        Span<char> chars = stackalloc char[14]; // XXXX-XXXX-XXXX
        Span<byte> random = stackalloc byte[12];
        RandomNumberGenerator.Fill(random);

        int outIdx = 0;
        for (int i = 0; i < 12; i++)
        {
            if (i > 0 && i % 4 == 0)
            {
                chars[outIdx++] = '-';
            }
            chars[outIdx++] = Alphabet[random[i] % Alphabet.Length];
        }
        return new string(chars);
    }

    public void Dispose()
    {
        _timer.Dispose();
    }
}

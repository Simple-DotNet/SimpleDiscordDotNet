using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Encrypts traffic between cluster machines. Before the first call, the two machines agree a fresh session key with an
/// ECDH key exchange (P-256). The exchange itself is signed with the token-derived cluster key (see <see cref="ClusterAuth"/>),
/// so no one can sit in the middle. Each message body is then encrypted with AES-GCM, one key per direction, and bound to
/// its method, path, time and one-off number. The key pairs are thrown away after the exchange, so recorded traffic stays
/// unreadable even if the bot token leaks later. Sessions last <see cref="SessionLifetime"/>; the caller then agrees a new one.
/// Route names, timing and sizes stay visible; only bodies are encrypted.
/// </summary>
internal static class ClusterCrypto
{
    public const string SessionHeader = "X-Cluster-Session";
    public const string HelloPath = "/cluster/hello";

    /// <summary>How long a session key is used before the caller agrees a new one.</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(1);

    /// <summary>Extra time the receiver keeps a session, so calls already on their way when it is renewed still work.</summary>
    public static readonly TimeSpan SessionGrace = TimeSpan.FromMinutes(5);

    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static ReadOnlySpan<byte> Info => "SimpleDiscordNet.ClusterSession.v1"u8;

    /// <summary>Throws when this machine can't do AES-GCM (on Linux it comes from OpenSSL).</summary>
    public static void ThrowIfUnsupported()
    {
        if (!AesGcm.IsSupported)
            throw new PlatformNotSupportedException("Cluster encryption needs AES-GCM, which this machine doesn't support. On Linux, install OpenSSL 1.1 or later.");
    }

    public static ECDiffieHellman NewKeyPair() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>
    /// The two session keys, client-to-server and server-to-client, from one side's key pair and the other's public key.
    /// Both sides get the same keys. Throws CryptographicException for a key that isn't a P-256 public key.
    /// </summary>
    public static (byte[] ClientToServer, byte[] ServerToClient) DeriveKeys(ECDiffieHellman own, byte[] otherPublicKey, byte[] clientPublicKey, byte[] serverPublicKey, string sessionId)
        => DeriveKeys(own, otherPublicKey, SHA256.HashData([.. clientPublicKey, .. serverPublicKey]), [.. Info, .. Encoding.ASCII.GetBytes(sessionId)]);

    /// <summary>
    /// The two session keys from an ECDH agreement, expanded with HKDF-SHA256 under the given salt and info. The host's
    /// encryption for client bots (Hosting.HostEncryption) uses this with its own salt and info.
    /// </summary>
    internal static (byte[] ClientToServer, byte[] ServerToClient) DeriveKeys(ECDiffieHellman own, byte[] otherPublicKey, byte[] salt, byte[] info)
    {
        using ECDiffieHellman other = ECDiffieHellman.Create();
        other.ImportSubjectPublicKeyInfo(otherPublicKey, out int read);
        if (read != otherPublicKey.Length || other.KeySize != 256)
            throw new CryptographicException("The other machine's key isn't a P-256 public key.");

        byte[] secret = own.DeriveRawSecretAgreement(other.PublicKey);
        byte[] material = [];
        try
        {
            material = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, KeySize * 2, salt, info);
            return (material[..KeySize], material[KeySize..]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(material);
        }
    }

    public static string NewSessionId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    /// <summary>True for an ID in the form <see cref="NewSessionId"/> makes: 32 hex digits.</summary>
    public static bool IsSessionId([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigit);

    /// <summary>What a request's encryption is bound to, so a body can't be moved to another call.</summary>
    public static byte[] RequestContext(string method, string pathAndQuery, long timeMs, string nonce)
        => Encoding.UTF8.GetBytes(string.Join('\n', "request", method.ToUpperInvariant(), pathAndQuery, timeMs.ToString(CultureInfo.InvariantCulture), nonce));

    /// <summary>What a response's encryption is bound to.</summary>
    public static byte[] ResponseContext(int status, string requestNonce, long timeMs)
        => Encoding.UTF8.GetBytes(string.Join('\n', "response", status.ToString(CultureInfo.InvariantCulture), requestNonce, timeMs.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Encrypts a body: a random 12-byte number, then the encrypted bytes, then the 16-byte tag. An empty body stays empty.</summary>
    public static byte[] Encrypt(byte[] key, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> context)
    {
        if (plain.IsEmpty) return [];
        byte[] sealedBody = new byte[NonceSize + plain.Length + TagSize];
        Span<byte> nonce = sealedBody.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using AesGcm aes = new(key, TagSize);
        aes.Encrypt(nonce, plain, sealedBody.AsSpan(NonceSize, plain.Length), sealedBody.AsSpan(NonceSize + plain.Length), context);
        return sealedBody;
    }

    /// <summary>Decrypts a body from <see cref="Encrypt"/>, or returns null if it was changed or uses another key.</summary>
    public static byte[]? Decrypt(byte[] key, ReadOnlySpan<byte> sealedBody, ReadOnlySpan<byte> context)
    {
        if (sealedBody.IsEmpty) return [];
        if (sealedBody.Length < NonceSize + TagSize) return null;
        int length = sealedBody.Length - NonceSize - TagSize;
        byte[] plain = new byte[length];
        try
        {
            using AesGcm aes = new(key, TagSize);
            aes.Decrypt(sealedBody[..NonceSize], sealedBody.Slice(NonceSize, length), sealedBody[^TagSize..], plain, context);
            return plain;
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
    }
}

/// <summary>One agreed session: its ID, a key for each direction and when it ends.</summary>
internal sealed class ClusterSession(string id, byte[] sendKey, byte[] receiveKey, long expiresAtMs)
{
    private long _lastUsedMs;

    public string Id { get; } = id;
    public byte[] SendKey { get; } = sendKey;
    public byte[] ReceiveKey { get; } = receiveKey;
    public long ExpiresAtMs { get; } = expiresAtMs;

    /// <summary>When the receiver last found this session for a request (or added it), on its store's clock.</summary>
    public long LastUsedMs { get => Interlocked.Read(ref _lastUsedMs); set => Interlocked.Exchange(ref _lastUsedMs, value); }

    /// <summary>True once the receiver has found this session for a request after adding it.</summary>
    public bool Used { get; set; }

    public bool IsExpired(long nowMs) => nowMs >= ExpiresAtMs;

    /// <summary>Wipes the keys. Best effort: the GC may have copied them.</summary>
    public void Wipe()
    {
        CryptographicOperations.ZeroMemory(SendKey);
        CryptographicOperations.ZeroMemory(ReceiveKey);
    }
}

/// <summary>
/// The receiver's sessions. Only callers holding the cluster key can make one. A session ends at its lifetime, and
/// earlier when it isn't used: one never used within <see cref="UnusedLimit"/> of being agreed, or one not used for
/// <see cref="IdleLimit"/>. A caller whose session was dropped is answered 401 and agrees a new one, so a burst of
/// key exchanges fills the store for a minute at most.
/// A place is reserved before a session is added, so key exchanges arriving together can't pass <see cref="MaxSessions"/>.
/// </summary>
internal sealed class ClusterSessionStore(Func<long> clockMs)
{
    public const int MaxSessions = 4096;

    /// <summary>A caller uses a session at once for the call that made it agree one, so one unused this long was abandoned.</summary>
    public static readonly TimeSpan UnusedLimit = TimeSpan.FromMinutes(1);

    /// <summary>A session not used for this long is dropped; its caller agrees a new one on its next call.</summary>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, ClusterSession> _sessions = new(StringComparer.Ordinal);
    private int _reserved; // sessions held plus places being filled; never above MaxSessions once a session is added

    /// <summary>A store on <see cref="Environment.TickCount64"/>, the clock session lifetimes are set on.</summary>
    public ClusterSessionStore() : this(static () => Environment.TickCount64) { }

    public int Count => _sessions.Count;

    /// <summary>Adds a session, first removing ended and unused ones when full. False if the store is still full.</summary>
    public bool TryAdd(ClusterSession session)
    {
        long now = clockMs();
        if (Interlocked.Increment(ref _reserved) > MaxSessions)
        {
            // Ended sessions aren't wiped here or in Get: a request may still be using one. Clear wipes them all.
            foreach ((string id, ClusterSession old) in _sessions)
            {
                if (HasEnded(old, now)) Remove(id);
            }
            if (Volatile.Read(ref _reserved) > MaxSessions)
            {
                Interlocked.Decrement(ref _reserved);
                return false;
            }
        }

        session.LastUsedMs = now;
        if (_sessions.TryAdd(session.Id, session)) return true;
        Interlocked.Decrement(ref _reserved);
        return false;
    }

    public ClusterSession? Get(string? id)
    {
        if (id is null || !_sessions.TryGetValue(id, out ClusterSession? session)) return null;
        long now = clockMs();
        if (!HasEnded(session, now))
        {
            session.Used = true;
            session.LastUsedMs = now;
            return session;
        }
        Remove(id);
        return null;
    }

    private static bool HasEnded(ClusterSession session, long nowMs)
        => session.IsExpired(nowMs)
           || nowMs - session.LastUsedMs >= (long)(session.Used ? IdleLimit : UnusedLimit).TotalMilliseconds;

    private bool Remove(string id, out ClusterSession? session)
    {
        if (!_sessions.TryRemove(id, out session)) return false;
        Interlocked.Decrement(ref _reserved);
        return true;
    }

    private void Remove(string id) => Remove(id, out _);

    public void Clear()
    {
        foreach (string id in _sessions.Keys)
        {
            if (Remove(id, out ClusterSession? session)) session?.Wipe();
        }
    }
}

/// <summary>The caller's hello: its public key for this exchange.</summary>
internal sealed class ClusterHello
{
    public required string key { get; init; }
}

/// <summary>The receiver's answer: the session ID, its public key and how long the session lasts.</summary>
internal sealed class ClusterHelloReply
{
    public required string session { get; init; }
    public required string key { get; init; }
    public int lifetime_seconds { get; init; }
}

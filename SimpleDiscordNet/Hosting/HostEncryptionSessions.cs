using System.Collections.Concurrent;
using System.Security.Cryptography;
using SimpleDiscordNet.Sharding;

namespace SimpleDiscordNet.Hosting;

/// <summary>An encrypted REST session the host agreed with one client.</summary>
internal sealed class HostEncryptedSession(string id, HostedClient client, byte[] receiveKey, byte[] sendKey, long endsAt)
{
    public string Id { get; } = id;
    public HostedClient Client { get; } = client;

    /// <summary>The client's sending key.</summary>
    public byte[] ReceiveKey { get; } = receiveKey;

    /// <summary>The host's sending key.</summary>
    public byte[] SendKey { get; } = sendKey;

    /// <summary>When the host stops taking it (Environment.TickCount64), its lifetime plus the grace.</summary>
    public long EndsAt { get; } = endsAt;

    public ReplayWindow Sequences { get; } = new();

    /// <summary>How often the host writes a warning about refused copies of calls of one session.</summary>
    internal static readonly TimeSpan WarnEvery = TimeSpan.FromMinutes(1);

    private readonly Lock _warnGate = new();
    private long _warnedAt;
    private bool _warned;
    private int _skipped;

    /// <summary>
    /// True when a warning about a refused copy may be written now (the first one, or one more than <see cref="WarnEvery"/>
    /// after the last); <paramref name="skipped"/> is then how many refusals went without one since. False counts it.
    /// </summary>
    public bool TryWarn(long now, out int skipped)
    {
        lock (_warnGate)
        {
            if (_warned && now - _warnedAt < (long)WarnEvery.TotalMilliseconds)
            {
                _skipped++;
                skipped = 0;
                return false;
            }
            _warned = true;
            _warnedAt = now;
            skipped = _skipped;
            _skipped = 0;
            return true;
        }
    }

    public bool Ended(long now) => now >= EndsAt || Client.Removed;

    /// <summary>Wipes the keys. Best effort: a call under way may still have them.</summary>
    public void Wipe()
    {
        CryptographicOperations.ZeroMemory(ReceiveKey);
        CryptographicOperations.ZeroMemory(SendKey);
    }
}

/// <summary>
/// The host's side of <see cref="HostEncryption"/>: checking hellos and keeping the REST sessions, at most
/// <see cref="HostEncryption.MaxSessionsPerClient"/> per client (a new one replaces that client's oldest). Sessions live
/// in memory only, so after a restart clients agree new ones.
/// </summary>
internal sealed class HostEncryptionSessions(Func<string, HostedClient?> findClient, Func<bool>? credentialsPending = null)
{
    private readonly ConcurrentDictionary<string, HostEncryptedSession> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<HostedClient, Queue<HostEncryptedSession>> _byClient = [];
    private readonly Lock _gate = new();
    private readonly NonceCache _hellos = new(HostEncryption.MaxClockDifference * 2 + TimeSpan.FromMinutes(1));
    // When each client's current minute of signed hellos began, and how many it has sent in it (see HelloLimitPerMinute)
    private readonly Dictionary<HostedClient, (long Start, int Count)> _helloRates = [];

    /// <summary>
    /// The most new signed, fresh hellos (each with a nonce not seen before; a replay isn't counted) the host takes from one client in a minute. A client agrees a few sessions an hour and
    /// one per gateway connection, so this is far more than a correct client sends; it bounds how many nonces one client
    /// key can make the host remember (a nonce is kept for about 21 minutes), and the work of forgetting them.
    /// </summary>
    internal const int HelloLimitPerMinute = 120;

    /// <summary>For tests only: how long a REST session lasts.</summary>
    public TimeSpan Lifetime { get; set; } = HostEncryption.SessionLifetime;

    /// <summary>For tests only: the clock sessions end by (Environment.TickCount64 milliseconds), so a test moves time instead of waiting for it.</summary>
    public Func<long> Ticks { get; set; } = static () => Environment.TickCount64;

    public int Count => _byId.Count;

    /// <summary>True while the host is still working out client IDs, so an ID that is unknown now may be known shortly.</summary>
    public bool CredentialsPending => credentialsPending?.Invoke() == true;

    /// <summary>An agreed handshake: who the client is, the keys and the answer to send.</summary>
    internal sealed record Agreed(HostedClient Client, string Session, byte[] ClientToHost, byte[] HostToClient, byte[] Reply);

    /// <summary>
    /// Checks a hello and agrees the keys, or returns null for a hello that is malformed, of another kind, from an
    /// unknown client, badly signed, out of time or seen before.
    /// </summary>
    /// <param name="pending">True when the ID is unknown while the host is still working out client IDs: the client should try again shortly.</param>
    public Agreed? Accept(ReadOnlySpan<byte> helloJson, string kind, out bool pending)
    {
        pending = false;
        HostEncryption.Hello? hello = HostEncryption.ReadHello(helloJson);
        if (hello is null || hello.Kind != kind) return null;
        HostedClient? client = findClient(hello.Id);
        if (client is null)
        {
            pending = credentialsPending?.Invoke() == true;
            return null;
        }
        if (client.Removed || client.Encryption is not { } credentials) return null;
        byte[] signingKey = credentials.SigningKey; // kept with the client: not cleared here
        try
        {
            if (!HostEncryption.HelloSigned(hello, signingKey) || !HostEncryption.IsFresh(hello.TimeMs)) return null;
            // Only a hello signed with the client's key counts: anyone else's is refused above and is never kept. Only a hello
            // whose nonce is new uses up the client's minute: a replay of one captured hello is refused by the nonce check
            // first, so repeating it can't block the client's real handshakes. A client at its limit is refused before its
            // nonce is kept (so the limit still bounds what is kept); the count itself is taken after the nonce check.
            if (HelloLimitReached(client) || !_hellos.TryUse(hello.Id + ":" + hello.Nonce) || !HelloAllowed(client)) return null;
            using ECDiffieHellman own = ClusterCrypto.NewKeyPair();
            byte[] hostKey = own.PublicKey.ExportSubjectPublicKeyInfo();
            string session = ClusterCrypto.NewSessionId();
            (byte[] toHost, byte[] toClient) = HostEncryption.DeriveKeys(own, hello.PublicKey, hello.PublicKey, hostKey, signingKey, session);
            int seconds = kind == HostEncryption.Rest ? (int)Math.Max(1, Lifetime.TotalSeconds) : 0;
            return new Agreed(client, session, toHost, toClient, HostEncryption.WriteReply(session, hostKey, seconds, hello, signingKey));
        }
        catch (CryptographicException)
        {
            return null; // not a P-256 public key
        }
    }

    /// <summary>True when this client has already sent <see cref="HelloLimitPerMinute"/> new hellos in the minute it is in. Counts nothing.</summary>
    private bool HelloLimitReached(HostedClient client)
    {
        long now = Ticks();
        lock (_gate)
            return _helloRates.TryGetValue(client, out (long Start, int Count) rate) && now - rate.Start < 60_000 && rate.Count >= HelloLimitPerMinute;
    }

    /// <summary>
    /// Counts a signed, fresh hello of this client whose nonce is new and says whether it is within <see cref="HelloLimitPerMinute"/> for the
    /// minute it falls in (a fixed minute that starts at the client's first hello after the last one ended).
    /// </summary>
    private bool HelloAllowed(HostedClient client)
    {
        long now = Ticks();
        lock (_gate)
        {
            if (!_helloRates.TryGetValue(client, out (long Start, int Count) rate) || now - rate.Start >= 60_000) rate = (now, 0);
            if (rate.Count >= HelloLimitPerMinute)
            {
                _helloRates[client] = rate;
                return false;
            }
            _helloRates[client] = (rate.Start, rate.Count + 1);
            return true;
        }
    }

    /// <summary>Keeps an agreed REST session, replacing the client's oldest when it has the most it may.</summary>
    public void Add(Agreed agreed)
    {
        TimeSpan grace = Lifetime < HostEncryption.SessionGrace ? Lifetime : HostEncryption.SessionGrace;
        HostEncryptedSession session = new(agreed.Session, agreed.Client, agreed.ClientToHost, agreed.HostToClient,
            Ticks() + (long)(Lifetime + grace).TotalMilliseconds);
        lock (_gate)
        {
            if (!_byClient.TryGetValue(agreed.Client, out Queue<HostEncryptedSession>? sessions)) _byClient[agreed.Client] = sessions = new();
            while (sessions.Count >= HostEncryption.MaxSessionsPerClient) _byId.TryRemove(sessions.Dequeue().Id, out _);
            sessions.Enqueue(session);
            _byId[session.Id] = session;
        }
    }

    /// <summary>The handshake signing key of the client with this encryption ID, or null when no such client is known.</summary>
    public byte[]? SigningKeyOf(string? clientId)
        => clientId is not null && findClient(clientId) is { Removed: false, Encryption: { } credentials } ? credentials.SigningKey : null;

    /// <summary>The session, or null when it is unknown, ended or its client was removed.</summary>
    public HostEncryptedSession? Get(string? id)
    {
        if (id is null || !_byId.TryGetValue(id, out HostEncryptedSession? session)) return null;
        return session.Ended(Ticks()) ? null : session;
    }

    /// <summary>Forgets ended sessions and those of removed clients.</summary>
    public void Prune()
    {
        long now = Ticks();
        lock (_gate)
        {
            foreach ((HostedClient client, (long start, int _)) in _helloRates.ToArray())
            {
                if (client.Removed || now - start >= 60_000) _helloRates.Remove(client);
            }
            foreach ((HostedClient client, Queue<HostEncryptedSession> sessions) in _byClient.ToArray())
            {
                Queue<HostEncryptedSession> kept = new(sessions.Where(s => !s.Ended(now)));
                // Not wiped: a call that began just before the end may still be using the keys
                foreach (HostEncryptedSession gone in sessions.Where(s => s.Ended(now))) _byId.TryRemove(gone.Id, out _);
                if (kept.Count == 0) _byClient.Remove(client);
                else _byClient[client] = kept;
            }
        }
    }

    /// <summary>Forgets every session, as a restart does.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            foreach (HostEncryptedSession session in _byId.Values) session.Wipe();
            _byId.Clear();
            _byClient.Clear();
            _helloRates.Clear();
        }
    }
}

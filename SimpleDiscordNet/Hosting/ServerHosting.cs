using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Serialization;

namespace SimpleDiscordNet.Hosting;

/// <summary>What the host needs from the bot. Every call is made for one server, so caps, fair share and statistics apply.</summary>
internal interface IHostBackend
{
    Task<RawRestResponse> RestAsync(ulong guildId, HttpMethod method, string route, ReadOnlyMemory<byte> body, string? contentType, string? reason, CancellationToken ct);
    Task GatewayAsync(ulong guildId, int opcode, ReadOnlyMemory<byte> data, CancellationToken ct);
    Task<string> ApplicationIdAsync(CancellationToken ct);

    /// <summary>Every server's command list, shared with the bot's own commands.</summary>
    Commands.GuildCommandRegistry Commands { get; }

    /// <summary>True if the bot itself has a handler for this button, menu or modal ID in the server.</summary>
    bool OwnerHandlesComponent(ulong guildId, string customId);

    /// <summary>The bot the host runs in, as the sender of errors the host raises; null when there is none (tests).</summary>
    DiscordBot? Bot => null;
}

/// <summary>A client's encryption ID and handshake signing key (see <see cref="HostEncryption.Credentials"/>).</summary>
internal sealed record EncryptionCredentials(string Id, byte[] SigningKey);

/// <summary>A client the owner added: its name, the hash of its key, its server, its sessions and its own limits.</summary>
internal sealed class HostedClient(string name, string keyHash, ulong guildId, HostedClientOwner? owner = null, HostedClientEmojis? emojis = null)
{
    /// <summary>The client's application emojis: assigned ones, its upload prefix and cap.</summary>
    public HostedClientEmojis Emojis { get; } = emojis ?? new HostedClientEmojis();

    private readonly Lock _limits = new();
    private readonly Queue<long> _gatewayRequests = new();
    private long _lastLogin = long.MinValue;

    public string Name { get; } = name;
    public string KeyHash { get; } = keyHash;
    public ulong GuildId { get; } = guildId;

    /// <summary>Who the client is told owns its application; null: no owner and no team.</summary>
    public HostedClientOwner? Owner { get; } = owner;

    /// <summary>
    /// The ID a client using this library's encryption names itself with, and the key its handshake is signed with
    /// (see <see cref="HostEncryption.Credentials"/>). Worked out in the background after the client is added, since it
    /// is deliberately slow; null until then.
    /// </summary>
    public EncryptionCredentials? Encryption { get => Volatile.Read(ref _encryption); set => Volatile.Write(ref _encryption, value); }
    private EncryptionCredentials? _encryption;
    public ConcurrentDictionary<string, HostSession> Sessions { get; } = new(StringComparer.Ordinal);
    public volatile bool Removed;

    /// <summary>True if the client may log in now: once per interval (ServerHostingOptions.ClientLoginInterval), across its connections.</summary>
    public bool TryStartLogin(long now, TimeSpan interval)
    {
        lock (_limits)
        {
            if (_lastLogin != long.MinValue && now - _lastLogin < (long)interval.TotalMilliseconds) return false;
            _lastLogin = now;
            return true;
        }
    }

    /// <summary>
    /// True if the client may pass on another gateway request (voice state, member or soundboard request) now. These
    /// go out on the shard's connection, whose send budget the bot and every other server there share.
    /// </summary>
    public bool TryGatewayRequest(long now, int perMinute)
    {
        lock (_limits)
        {
            while (_gatewayRequests.Count > 0 && now - _gatewayRequests.Peek() >= 60_000) _gatewayRequests.Dequeue();
            if (_gatewayRequests.Count >= perMinute) return false;
            _gatewayRequests.Enqueue(now);
            return true;
        }
    }
}

/// <summary>
/// Discord's refusals (401, 403, 429) of one hosted server's calls over the last 10 minutes, counted by minute, and the
/// client's calls waiting for Discord's reply, which count until they are answered.
/// </summary>
internal sealed class InvalidReplies
{
    private const int Minutes = 10;
    private readonly long[] _counts = new long[Minutes];
    private readonly long[] _stamps = new long[Minutes];
    private readonly Lock _gate = new();
    private int _inFlight;
    private bool _retired;

    /// <summary>What <see cref="TryReserve"/> found.</summary>
    public enum Reservation
    {
        /// <summary>A place was taken: release it with <see cref="Release"/> once the call is answered.</summary>
        Taken,

        /// <summary>The refusals and the calls in flight reach the limit: the call may not go.</summary>
        Full,

        /// <summary>This record was dropped as unused; ask a new one.</summary>
        Retired,
    }

    /// <summary>Counts a refusal. False when the record was dropped as unused; count it on a new one.</summary>
    public bool TryAdd(long nowMs)
    {
        lock (_gate)
        {
            if (_retired) return false;
            AddLocked(nowMs);
            return true;
        }
    }

    private void AddLocked(long nowMs)
    {
        long minute = nowMs / 60_000;
        int slot = (int)(minute % Minutes);
        if (_stamps[slot] != minute)
        {
            _stamps[slot] = minute;
            _counts[slot] = 0;
        }
        _counts[slot]++;
    }

    public long Count(long nowMs)
    {
        lock (_gate) return CountLocked(nowMs);
    }

    private long CountLocked(long nowMs)
    {
        long minute = nowMs / 60_000;
        long total = 0;
        for (int i = 0; i < Minutes; i++)
        {
            if (minute - _stamps[i] < Minutes) total += _counts[i];
        }
        return total;
    }

    /// <summary>
    /// Takes a place for a call about to go to Discord, unless the refusals of the last 10 minutes and the calls still
    /// waiting for a reply reach <paramref name="limit"/>. Checked and taken under one lock, so calls sent at once can't
    /// all pass.
    /// </summary>
    public Reservation TryReserve(long nowMs, int limit)
    {
        lock (_gate)
        {
            if (_retired) return Reservation.Retired;
            if (CountLocked(nowMs) + _inFlight >= limit) return Reservation.Full;
            _inFlight++;
            return Reservation.Taken;
        }
    }

    /// <summary>
    /// Gives back a place <see cref="TryReserve"/> took; <paramref name="refusals"/> is how many of Discord's replies to
    /// the calls made for it were refusals, each counted.
    /// </summary>
    public void Release(long nowMs, int refusals)
    {
        lock (_gate)
        {
            _inFlight--;
            for (int i = 0; i < refusals; i++) AddLocked(nowMs);
        }
    }

    /// <summary>Marks the record unused (no refusal in 10 minutes, no call in flight) so it can be dropped. False when it is in use.</summary>
    public bool TryRetire(long nowMs)
    {
        lock (_gate)
        {
            if (_inFlight > 0 || CountLocked(nowMs) > 0) return false;
            _retired = true;
            return true;
        }
    }
}

/// <summary>
/// The built-in host: other bots (clients) connect to it as if it were Discord and run through this bot, each
/// seeing and acting on only its own server, with at most one client per server. The library does the work: it logs each client in with only its
/// server, forwards only that server's events, checks every REST call against the server, makes the client's
/// commands its server's commands (they update at once), passes its interactions through, and counts its calls
/// for that server, so caps and the fair share apply. Developers who build their own host instead point their
/// clients at it with custom addresses.
/// <example>
/// <code>
/// var bot = DiscordBot.NewBuilder().WithToken(token).WithRawMode()
///     .WithServerHosting(new ServerHostingOptions
///     {
///         ListenAddress = "https://+:9443/", PublicAddress = "https://bots.example.com:9443",
///         CertificatePath = "fullchain.pem", CertificateKeyPath = "privkey.pem",
///     })
///     .Build();
/// string key = ServerHosting.NewClientKey();          // give this to the client as its bot token
/// bot.Hosting!.AddClient(key, guildId, "Customer 42");
/// await bot.StartAsync();
/// </code>
/// </example>
/// </summary>
public sealed class ServerHosting : IAsyncDisposable
{
    private static readonly TimeSpan InteractionLifetime = DiscordLimits.InteractionTokenLifetime;
    private static readonly long LookupKeepMs = (long)TimeSpan.FromMinutes(5).TotalMilliseconds;

    private readonly IHostBackend _backend;
    private readonly NativeLogger _logger;
    private readonly HostRouteGuard _guard;
    private readonly HostGatewayHandler _gateway;
    private static readonly TimeSpan GatewayRequestWait = TimeSpan.FromSeconds(30);
    private static readonly string[] ApplicationFields =
        ["id", "name", "icon", "description", "summary", "bot_public", "bot_require_code_grant", "verify_key", "flags", "bot"];

    // Clients' emoji prefixes (see HostedClientEmojis), each used once; changed under _clientsLock
    private readonly HashSet<string> _emojiPrefixes = new(StringComparer.OrdinalIgnoreCase);

    // Users named as clients' owners (see HostedClientOwner), as Discord gave them; pruned when no client names them
    private readonly ConcurrentDictionary<ulong, byte[]> _ownerUsers = new();

    // Writers take the lock, so a client's key and server entries change together; readers don't
    private readonly Lock _clientsLock = new();
    private readonly ConcurrentDictionary<string, HostedClient> _byKey = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HostedClient> _byEncryptionId = new(StringComparer.Ordinal);
    private readonly bool _secure;
    // One client per server: AddClient refuses a second
    private readonly ConcurrentDictionary<ulong, HostedClient> _byGuild = new();
    private readonly ConcurrentDictionary<string, HostSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<HostConnection, byte> _connections = new();
    // Keyed by the asking server and the route: a call made under one server's budget is shared only by that server's
    // callers, so its cap refusing the call can't fail another server's lookup
    private readonly ConcurrentDictionary<(ulong Guild, string Route), Task<ulong?>> _lookupsInFlight = new();
    private sealed record CachedApplication(byte[] Body, long Expires);
    private volatile CachedApplication? _application;
    // The application call in flight, per asking server: a call is made under one server's budget, so its cap refusing it must
    // not fail another server's client (see ApplicationAsync)
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<RawRestResponse>> _applicationCalls = new();
    private int _stopping;
    // Ends when the first DisposeAsync has finished stopping, so a later (or concurrent) DisposeAsync returns only then
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<ulong, HostedServer> _scopes = new();
    private readonly ConcurrentDictionary<ulong, (ulong? Guild, long Expires)> _channelGuilds = new();
    private readonly ConcurrentDictionary<ulong, (ulong? Guild, long Expires)> _webhookGuilds = new();
    private readonly ConcurrentDictionary<string, (ulong? Guild, long Expires)> _inviteGuilds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (ulong Guild, long Expires)> _interactions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    // Read once, so work still running after DisposeAsync (which disposes _cts) can use the token
    private readonly CancellationToken _stoppingToken;
    // The path PublicAddress ends in (see ServerHostingOptions.PublicPathPrefix), taken off requests that carry it
    private readonly string? _pathPrefix;
    private Web.WebServer? _server;
    private Web.ServerCertificate? _certificate;
    private Task _pruneLoop = Task.CompletedTask;
    private string? _applicationId;
    private ulong _applicationIdValue;
    private readonly long _startedMs;

    /// <summary>Per hosted server: the messages and interactions its clients made through the host (see <see cref="HostComponentRecord"/>).</summary>
    private readonly ConcurrentDictionary<ulong, HostComponentRecord> _components = new();

    /// <summary>
    /// Who each recent click goes to, decided once when its INTERACTION_CREATE arrives (<see cref="OnDispatch"/>), so the
    /// bot's own handling asks by its ID and gets the same answer: interaction ID to (client's, expires).
    /// </summary>
    private readonly ConcurrentDictionary<ulong, (bool Client, long Expires)> _routed = new();

    /// <summary>Hosted servers where a client holds the bot's voice connection (it sent a voice state with a channel).</summary>
    private readonly ConcurrentDictionary<ulong, byte> _clientVoice = new();

    /// <summary>Per hosted server: its live guild data, when the host keeps a copy (see ServerHostingOptions.CacheGuildData).</summary>
    private readonly ConcurrentDictionary<ulong, HostedGuildStore> _guildStores = new();

    /// <summary>Per hosted server: how its cache answered; surfaced by <see cref="GuildCaches"/>.</summary>
    private readonly ConcurrentDictionary<ulong, CacheCounters> _cacheCounters = new();

    /// <summary>
    /// Striped locks that order store application with a login's store build. Fixed size, so serving many guilds over
    /// weeks doesn't grow an entry per guild; a stripe may be shared by a few guilds.
    /// </summary>
    private readonly Lock[] _storeLocks = CreateStoreLocks(256);

    private static Lock[] CreateStoreLocks(int count)
    {
        Lock[] locks = new Lock[count];
        for (int i = 0; i < locks.Length; i++) locks[i] = new Lock();
        return locks;
    }

    /// <summary>The full member read in flight for a server, shared by the sessions that ask meanwhile.</summary>
    private readonly ConcurrentDictionary<ulong, Lazy<Task<bool>>> _memberReads = new();

    /// <summary>When a failed member read was last logged, per server, so a bot without the intent doesn't flood the log.</summary>
    private readonly ConcurrentDictionary<ulong, long> _storeWarned = new();

    /// <summary>When a failed member read may be tried again, per server (Environment.TickCount64).</summary>
    private readonly ConcurrentDictionary<ulong, long> _memberReadRetry = new();

    private static readonly long StoreWarnMs = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
    private static readonly long MemberReadRetryMs = (long)TimeSpan.FromSeconds(30).TotalMilliseconds;
    private const int MemberPageSize = 1000;
    private const int MemberMaxPages = 1000;
    private const int MemberChunkMembers = 100;
    // The gateway frame around a chunk: {"op":0,"s":<seq>,"t":"GUILD_MEMBERS_CHUNK","d":...}
    private const int MemberChunkFrameOverhead = 64;

    /// <summary>The bot's user ID, known once a client logged in.</summary>
    private ulong _botUserId;

    /// <summary>Per hosted server: Discord's 401, 403 and 429 replies to its calls, by minute (see ServerHostingOptions.ClientInvalidRequestLimit).</summary>
    private readonly ConcurrentDictionary<ulong, InvalidReplies> _invalid = new();

    /// <summary>A hosted client may hold this many gateway sessions; a new one ends its oldest.</summary>
    internal const int MaxSessionsPerClient = 8;

    internal ServerHosting(ServerHostingOptions options, IHostBackend backend, NativeLogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Options = options;
        _backend = backend;
        _logger = logger;
        _stoppingToken = _cts.Token;
        _pathPrefix = options.PublicPathPrefix();
        _secure = Web.ListenAddress.Parse(options.ListenAddress).Secure;
        Encryption = new HostEncryptionSessions(id => _byEncryptionId.GetValueOrDefault(id), () => Volatile.Read(ref _pendingCredentials) > 0);
        _guard = new HostRouteGuard(() => Volatile.Read(ref _applicationIdValue), ChannelGuildAsync, WebhookGuildAsync, InviteGuildAsync, InteractionGuild,
            backend.OwnerHandlesComponent) { MaxJsonBytes = options.MaxJsonBodyBytes };
        _gateway = new HostGatewayHandler(this, logger);
        _startedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _emojis = new HostEmojis((guild, method, route, body, type, ct) => _backend.RestAsync(guild, method, route, body, type, null, ct),
            () => Volatile.Read(ref _applicationIdValue), options.SharedEmojiIds, logger);
    }

    /// <summary>
    /// The most emojis an application holds, the owner's and every client's together (Discord's limit, as this library
    /// knows it). A client's upload is refused when the application is full.
    /// </summary>
    public const int MaxApplicationEmojis = 2000;

    private readonly HostEmojis _emojis;

    /// <summary>
    /// Tells the host the application's emojis changed outside it (the bot's own create, rename or delete), so clients
    /// see the change at once rather than within <see cref="HostEmojis.RefreshInterval"/>.
    /// </summary>
    internal void EmojisChanged() => _emojis.Changed();

    /// <summary>The host's settings.</summary>
    public ServerHostingOptions Options { get; }

    /// <summary>The bot the host runs in, when known.</summary>
    internal DiscordBot? Bot => _backend.Bot;

    /// <summary>The gateway address clients connect to, such as wss://bots.example.com:9443/gateway.</summary>
    public string GatewayAddress
    {
        get
        {
            string address = Options.BaseAddress();
            int colon = address.IndexOf(':', StringComparison.Ordinal);
            return (address.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws") + address[colon..] + "/gateway";
        }
    }

    /// <summary>The REST address clients use, such as https://bots.example.com:9443/api/v10.</summary>
    public string RestAddress => Options.BaseAddress() + "/api/v10";

    /// <summary>A client connected (logged in or resumed).</summary>
    public event EventHandler<HostedClientEvent>? ClientConnected;

    /// <summary>A client's connection ended. It may resume within the resume window.</summary>
    public event EventHandler<HostedClientEvent>? ClientDisconnected;

    /// <summary>A new random client key: give it to a client as its bot token.</summary>
    public static string NewClientKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// Lets a client run in one server. The client logs in with <paramref name="clientKey"/> as its bot token and sees only
    /// that server. Keys must be at least 32 characters and unique; <see cref="NewClientKey"/> makes one. The key isn't kept,
    /// only its hash. A server has at most one client: adding a second one to a server throws ArgumentException; to give
    /// a server another client, call <see cref="RemoveClient"/> first. <paramref name="owner"/> is who the client is told owns its
    /// application (see <see cref="HostedClientOwner"/>); without it, the client is told of no owner. The host's own
    /// owner and team are never shown to a client. <paramref name="emojis"/> is which application emojis the client
    /// sees and how it uploads its own (see <see cref="HostedClientEmojis"/>); without it, it sees only the host's
    /// <see cref="ServerHostingOptions.SharedEmojiIds"/> and can't upload.
    /// Example: bot.Hosting!.AddClient(key, guildId, "Customer 42", new HostedClientOwner(customerUserId), new HostedClientEmojis("c42"));
    /// </summary>
    /// <exception cref="InvalidOperationException">The key is already used by a client.</exception>
    /// <exception cref="ArgumentException">
    /// The key is too short or starts or ends with whitespace, the server already has a client (paramName guildId), or
    /// another client uses the emoji prefix.
    /// </exception>
    public void AddClient(string clientKey, ulong guildId, string? name = null, HostedClientOwner? owner = null, HostedClientEmojis? emojis = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientKey);
        // A client sends its key trimmed in REST calls, so a key kept with spaces around it would log in on the gateway and be refused everywhere else
        if (clientKey.Trim().Length != clientKey.Length) throw new ArgumentException("A client key can't start or end with whitespace; use ServerHosting.NewClientKey().", nameof(clientKey));
        if (clientKey.Length < 32) throw new ArgumentException("A client key must be at least 32 characters; use ServerHosting.NewClientKey().", nameof(clientKey));
        if (guildId == 0) throw new ArgumentOutOfRangeException(nameof(guildId), "A server ID can't be 0.");
        owner?.Validate();
        emojis?.Validate();
        string hash = Hash(clientKey);
        HostedClient client = new(name ?? $"Client for server {guildId}", hash, guildId, owner, emojis);
        lock (_clientsLock)
        {
            if (_byKey.ContainsKey(hash)) throw new InvalidOperationException("That client key is already used.");
            // One client per server: every client in a server would see its events, interactions and voice, and replace its commands
            if (_byGuild.ContainsKey(guildId))
                throw new ArgumentException($"Server {guildId} already has a client; a server has at most one. Remove it first to add another.", nameof(guildId));
            if (emojis?.Prefix is { } prefix && !_emojiPrefixes.Add(prefix))
                throw new ArgumentException($"Another client already uses the emoji prefix '{prefix}'.", nameof(emojis));
            _byKey[hash] = client;
            _byGuild[guildId] = client;
        }
        QueueEncryptionCredentials(client);
    }

    /// <summary>At most this many clients' encryption IDs are worked out at once, so the host keeps a core for its work.</summary>
    private readonly SemaphoreSlim _credentialSlots = new(Math.Max(1, Environment.ProcessorCount - 1));
    private int _pendingCredentials;

    /// <summary>
    /// Works out a new client's encryption ID and signing key in the background (about 10 ms of CPU each: see
    /// <see cref="HostEncryption.KeyRounds"/>), so adding thousands of clients doesn't hold up the caller. Until it is
    /// done, a handshake that names an unknown ID is told to try again (<see cref="HostEncryption.PendingError"/>).
    /// </summary>
    private void QueueEncryptionCredentials(HostedClient client)
    {
        Interlocked.Increment(ref _pendingCredentials);
        _ = Task.Run(async () =>
        {
            try
            {
                await _credentialSlots.WaitAsync(_stoppingToken).ConfigureAwait(false);
                try
                {
                    if (client.Removed) return;
                    byte[] hash = Convert.FromHexString(client.KeyHash);
                    (string id, byte[] signingKey) = HostEncryption.Credentials(hash);
                    CryptographicOperations.ZeroMemory(hash);
                    lock (_clientsLock)
                    {
                        // Checked under the lock RemoveClient takes, so a removed client's ID is never put back
                        if (client.Removed) return;
                        client.Encryption = new EncryptionCredentials(id, signingKey);
                        _byEncryptionId[id] = client;
                    }
                }
                finally
                {
                    _credentialSlots.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // The host is stopping
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"Working out the encryption ID of {client.Name} failed: {ex.Message}", ex);
            }
            finally
            {
                Interlocked.Decrement(ref _pendingCredentials);
            }
        });
    }

    /// <summary>
    /// Removes a client and closes its connections; its commands leave its server, and what the host kept for it there
    /// (its interactions' tokens, its hold on the bot's voice connection) is dropped, so a client added to the server
    /// later starts with none of it. The messages it made are no client's from then on: a client added to the server
    /// later (the same one with a new key, say) can edit them, and gets the clicks on them unless the bot itself handles
    /// that custom_id. Another client may then be added to the server. False if no client has that key.
    /// </summary>
    public bool RemoveClient(string clientKey)
    {
        ArgumentNullException.ThrowIfNull(clientKey);
        HostedClient? client;
        lock (_clientsLock)
        {
            if (!_byKey.TryRemove(Hash(clientKey), out client)) return false;
            client.Removed = true;
            if (client.Emojis.Prefix is { } prefix) _emojiPrefixes.Remove(prefix);
            if (client.Encryption is { } encryption) _byEncryptionId.TryRemove(encryption.Id, out _);
            _byGuild.TryRemove(new KeyValuePair<ulong, HostedClient>(client.GuildId, client));
            // Under the lock AddClient takes, so a client added to the server next finds the server cleared, and this
            // can't clear what that new client starts to build
            ForgetServerLocked(client.GuildId);
        }
        // Ended, not just closed, so a resume or login already under way can't bring a session back
        foreach ((string id, HostSession session) in client.Sessions)
        {
            _sessions.TryRemove(id, out _);
            client.Sessions.TryRemove(id, out _);
            session.End((WebSocketCloseStatus)4004, "Authentication failed");
        }
        return true;
    }

    /// <summary>What the host kept for a server's client, dropped when it is removed. Call with _clientsLock held.</summary>
    private void ForgetServerLocked(ulong guildId)
    {
        _backend.Commands.RemoveClient(guildId); // its commands leave the server too (marked now, sent in the background)
        _clientVoice.TryRemove(guildId, out _);
        // Kept: without it, the host would take the removed client's messages for the bot's own
        if (_components.TryGetValue(guildId, out HostComponentRecord? record)) record.ReleaseClient();
        // Its guild data and what a read in flight would answer with; the read itself ends into the dropped object
        _guildStores.TryRemove(guildId, out _);
        _cacheCounters.TryRemove(guildId, out _);
        _memberReads.TryRemove(guildId, out _);
        _storeWarned.TryRemove(guildId, out _);
        _memberReadRetry.TryRemove(guildId, out _);
        foreach ((string token, (ulong guild, long _)) in _interactions)
        {
            if (guild == guildId) _interactions.TryRemove(token, out _);
        }
    }

    /// <summary>The clients, without their keys.</summary>
    public IReadOnlyList<HostedClientInfo> Clients
    {
        get => _byKey.Values.Select(static c => new HostedClientInfo(c.Name, c.GuildId, c.Sessions.Values.Count(static s => s.IsConnected))).ToArray();
    }

    /// <summary>
    /// The cache's current contents and answer counts for every server it keeps, for tests, diagnostics and raw-mode
    /// development. A host that doesn't cache guild data returns an empty list. Each read snapshots the stores and
    /// decodes their area blobs, so it is not meant for frequent polling. Safe to read while logins and events run.
    /// Counters live for the host process and the guild's entry is removed with its client/store.
    /// </summary>
    public IReadOnlyList<HostedGuildCacheInfo> GuildCaches
    {
        get
        {
            List<HostedGuildCacheInfo> caches = new(_guildStores.Count);
            foreach ((ulong guildId, HostedGuildStore store) in _guildStores)
            {
                GuildSnapshot snapshot = store.Snapshot();
                CacheCounters counters = CacheCountersFor(guildId);
                int members = 0;
                foreach (MemberBlock block in snapshot.Members) members += block.Count;
                caches.Add(new HostedGuildCacheInfo
                {
                    GuildId = guildId,
                    StorePresent = true,
                    Unavailable = snapshot.Unavailable,
                    MembersComplete = snapshot.MembersComplete,
                    MemberCount = members,
                    Channels = AreaRowCount(snapshot.Channels),
                    Threads = AreaRowCount(snapshot.Threads),
                    Roles = AreaRowCount(snapshot.Roles),
                    Emojis = AreaRowCount(snapshot.Emojis),
                    Stickers = AreaRowCount(snapshot.Stickers),
                    ScheduledEvents = AreaRowCount(snapshot.ScheduledEvents),
                    SoundboardSounds = AreaRowCount(snapshot.SoundboardSounds),
                    StageInstances = AreaRowCount(snapshot.StageInstances),
                    Generation = snapshot.Generation,
                    LoginStoreHits = Interlocked.Read(ref counters.LoginStoreHits),
                    LoginRestBuilds = Interlocked.Read(ref counters.LoginRestBuilds),
                    Op8Requests = Interlocked.Read(ref counters.Op8Requests),
                    Op8StoreAnswers = Interlocked.Read(ref counters.Op8StoreAnswers),
                    Op8Forwarded = Interlocked.Read(ref counters.Op8Forwarded),
                    MemberReadAttempts = Interlocked.Read(ref counters.MemberReadAttempts),
                    MemberReadFailures = Interlocked.Read(ref counters.MemberReadFailures),
                    EventsApplied = Interlocked.Read(ref counters.EventsApplied),
                    LastMemberReadUtc = TimeFromUnixMs(Volatile.Read(ref counters.LastMemberReadUnixMs)),
                    LastEventUtc = TimeFromUnixMs(Volatile.Read(ref counters.LastEventUnixMs)),
                });
            }
            return caches;
        }
    }

    private CacheCounters CacheCountersFor(ulong guildId) => _cacheCounters.GetOrAdd(guildId, static _ => new CacheCounters());

    private static int AreaRowCount(byte[]? blob) =>
        blob is not null && ColumnarJson.TryDecode(blob, out ColumnTable? table) ? table.RowCount : 0;

    private static DateTimeOffset? TimeFromUnixMs(long value) =>
        value == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(value);

    private sealed class CacheCounters
    {
        public long LoginStoreHits;
        public long LoginRestBuilds;
        public long Op8Requests;
        public long Op8StoreAnswers;
        public long Op8Forwarded;
        public long MemberReadAttempts;
        public long MemberReadFailures;
        public long EventsApplied;
        public long LastMemberReadUnixMs;
        public long LastEventUnixMs;
    }

    /// <summary>
    /// One server, scoped: its events, and REST calls with the same checks clients get. For code in this program that
    /// should only ever touch one server.
    /// Example: HostedServer server = bot.Hosting!.Server(guildId); server.EventReceived += (_, e) => ...;
    /// </summary>
    public HostedServer Server(ulong guildId)
    {
        if (guildId == 0) throw new ArgumentOutOfRangeException(nameof(guildId), "A server ID can't be 0.");
        return _scopes.GetOrAdd(guildId, static (id, host) => new HostedServer(host, id), this);
    }

    /// <summary>True if a client runs in the server (a server has at most one).</summary>
    internal bool HasClients(ulong guildId) => _byGuild.ContainsKey(guildId);

    /// <summary>
    /// True if an interaction in the server is a hosted client's, so it goes to the client and the bot leaves it alone.
    /// Commands are the client's when it registered them; buttons, menus and modals are the client's unless the bot
    /// itself handles their ID. Everything else in a server without clients is the bot's.
    /// </summary>
    internal bool IsClientInteraction(ulong guildId, int type, ulong commandId, string? customId)
        => IsClientInteraction(guildId, type, commandId, customId, null, 1);

    /// <summary>
    /// True if the interaction belongs to a hosted client. For commands, the name and command type let the registry
    /// decide before it has read the server's list (just after a restart): a command that isn't the bot's own is the client's.
    /// </summary>
    internal bool IsClientInteraction(ulong guildId, int type, ulong commandId, string? customId, string? commandName, int commandType)
    {
        if (!HasClients(guildId)) return false;
        return type switch
        {
            2 or 4 => _backend.Commands.IsClientCommand(guildId, commandId, commandName, commandType),
            3 or 5 => customId is not null && !_backend.OwnerHandlesComponent(guildId, customId),
            _ => false,
        };
    }

    /// <summary>
    /// True if the interaction belongs to a hosted client, decided by <see cref="OnDispatch"/> when it arrived (the bot's
    /// own handling calls this after it, with the interaction's ID, and gets the same answer). An interaction the host
    /// didn't see is decided by its command (with its name and type, as <see cref="OnDispatch"/> passes them) or
    /// custom_id alone.
    /// </summary>
    internal bool IsClientInteraction(ulong guildId, string? interactionId, int type, ulong commandId, string? customId, string? commandName = null, int commandType = 1)
    {
        if (ulong.TryParse(interactionId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && _routed.TryGetValue(id, out (bool Client, long Expires) decided))
            return decided.Client;
        return IsClientInteraction(guildId, type, commandId, customId, commandName, commandType);
    }

    /// <summary>
    /// Who an arriving interaction goes to. A button, menu or modal click on a message goes by the message: to the client
    /// when the message is one the host made for a client, or answers an interaction it passed to one; to the bot when the
    /// host's record covers the message and it isn't a client's (see <see cref="HostComponentRecord"/>). When the record
    /// doesn't cover it (a message from before the host started, say), and for a modal opened without a message, the
    /// custom_id decides: the client's unless the bot handles that ID.
    /// </summary>
    private bool IsClientInteraction(ulong guildId, JsonElement interaction)
    {
        int type = interaction.TryGetProperty("type"u8, out JsonElement t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out int n) ? n : 0;
        JsonElement data = interaction.TryGetProperty("data"u8, out JsonElement d) ? d : default;
        ulong commandId = type is 2 or 4 ? JsonIds.Read(data, "id"u8) : 0;
        bool hasData = data.ValueKind == JsonValueKind.Object;
        string? customId = type is 3 or 5 && hasData && data.TryGetProperty("custom_id"u8, out JsonElement c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        string? commandName = type is 2 or 4 && hasData && data.TryGetProperty("name"u8, out JsonElement nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() : null;
        int commandType = type is 2 or 4 && hasData && data.TryGetProperty("type"u8, out JsonElement ct) && ct.ValueKind == JsonValueKind.Number && ct.TryGetInt32(out int ctv) ? ctv : 1;
        if (type is 3 or 5 && HasClients(guildId) && interaction.TryGetProperty("message"u8, out JsonElement message) && message.ValueKind == JsonValueKind.Object)
        {
            ulong answered = AnsweredInteraction(message);
            bool webhook = answered == 0 && JsonIds.Read(message, "webhook_id"u8) != 0;
            switch (Components(guildId).OwnerOf(JsonIds.Read(message, "id"u8), answered, webhook, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            {
                case ComponentOwner.Client: return true;
                case ComponentOwner.Bot: return false;
            }
        }
        return IsClientInteraction(guildId, type, commandId, customId, commandName, commandType);
    }

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    internal HostedClient? FindClient(string clientKey) => _byKey.GetValueOrDefault(Hash(clientKey));

    // ----- Starting and stopping -----

    /// <summary>True once the host is stopping: new connections are refused.</summary>
    internal bool Stopping => Volatile.Read(ref _stopping) != 0;

    /// <summary>A gateway connection opened; it is closed with a close frame when the host stops.</summary>
    internal void Track(HostConnection connection)
    {
        _connections[connection] = 0;
        if (Stopping) connection.Close(WebSocketCloseStatus.EndpointUnavailable, "Host stopping");
    }

    internal void Untrack(HostConnection connection) => _connections.TryRemove(connection, out _);

    /// <summary>For tests only: how many gateway connections the host still tracks (one ends, with its login, when it is untracked).</summary>
    internal int TrackedConnections => _connections.Count;

    /// <summary>What the largest JSON body the host reads takes of the room for bodies in memory: its 3 copies and the room for reading it.</summary>
    private long JsonBodyCost => (3L + HostRouteGuard.JsonReserveFactor) * Math.Min(Options.MaxJsonBodyBytes, Options.MaxRequestBytes);

    /// <summary>
    /// Starts listening. Throws ObjectDisposedException when the host was disposed before or while it started: a
    /// DisposeAsync that ran meanwhile found nothing listening yet, so the server this made is stopped here instead,
    /// and nothing is left listening.
    /// </summary>
    internal async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Stopping, this);
        _applicationId = await _backend.ApplicationIdAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _applicationIdValue, ulong.Parse(_applicationId, NumberStyles.None, CultureInfo.InvariantCulture));
        ObjectDisposedException.ThrowIf(Stopping, this); // nothing is made after a stop

        Web.ServerCertificate? certificate = Options.Certificate is not null ? Web.ServerCertificate.FromCertificate(Options.Certificate)
            : Options.CertificatePath is not null ? Web.ServerCertificate.FromFiles(Options.CertificatePath, Options.CertificateKeyPath, Options.CertificatePassword, _logger)
            : Options.SelfSignedCertificatePath is not null ? Web.ServerCertificate.SelfSigned(SelfSignedSource(), _logger)
            : null;
        Web.WebServerLimits limits = new()
        {
            MaxConnections = Options.MaxConnections,
            MaxConnectionsPerAddress = Options.MaxConnectionsPerAddress,
            // Bodies in memory at once: room for a few uploads at the largest size, at least 256 MiB. A call holds up to
            // 3 times its body (an encrypted call: as received, decrypted, and the guard's copy; see HandleRestAsync and
            // HandleEncryptedRestAsync), and each copy is counted, so the room is 3 times what the bodies alone take.
            // A JSON body the host reads (the guard's checks, a client's commands and emojis) costs more than 3 copies: it
            // is at most MaxJsonBodyBytes, and takes HostRouteGuard.JsonReserveFactor times its size from this room before
            // it is read, so a body of tiny JSON tokens is counted for what reading it takes. The room always holds two
            // such bodies at the cap (each with its 3 copies), whatever MaxRequestBytes is: with the defaults that is
            // 312 MiB, the same as 12 times the default MaxRequestBytes
            MaxBodyBytesInFlight = Math.Max(Math.Max(256L * 1024 * 1024, 3L * 8 * Options.MaxRequestBytes), 2 * JsonBodyCost),
            MaxBodyBytesPerAddress = Options.MaxConnectionsPerAddress == 0 ? 0 : Math.Max(3L * 4 * Options.MaxRequestBytes, 2 * JsonBodyCost),
            // A connection that hasn't shown a client key (or an encryption session) may wait only briefly between requests
            UnauthenticatedIdleTimeout = UnauthenticatedIdleTimeout,
        };
        Web.WebServer server;
        try
        {
            server = new Web.WebServer(Options.ListenAddress, certificate, HandleRequestAsync, _logger, limits);
        }
        catch
        {
            certificate?.Dispose();
            throw;
        }
        try
        {
            server.Start();
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false); // disposes the certificate too
            throw;
        }
        Volatile.Write(ref _certificate, certificate);
        // Published with a full fence, then the stop flag read: either DisposeAsync (which sets the flag, then reads
        // _server) sees this server and stops it, or this sees the flag and stops it itself. Both may: stopping twice
        // does nothing the second time
        Interlocked.Exchange(ref _server, server);
        if (Stopping)
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(GetType().FullName, "The host was stopped while it started.");
        }
        // Ends when the host stops (the token is cancelled by DisposeAsync, also if it already ran)
        Volatile.Write(ref _pruneLoop, Task.Run(() => PruneAsync(_stoppingToken)));
        _logger.Log(LogLevel.Information, $"Hosting clients at {RestAddress} and {GatewayAddress}.");
        if (!_secure && Options.RequireEncryption)
            _logger.Log(LogLevel.Information, "The host listens on plain http and takes only clients using this library's encryption (RequireEncryption): others are refused.");
        else if (!_secure)
            _logger.Log(LogLevel.Warning, "The host listens on plain http: client keys, events and REST calls travel unencrypted, readable and changeable on the way, " +
                                          "except for clients of this library that turn on WithEncryptedPlainConnections. Serve https, or set RequireEncryption to refuse unencrypted clients.");
        if (certificate?.Served is { } served)
            _logger.Log(LogLevel.Information, $"Serving https with the certificate for {served.Subject}, valid until {served.NotAfter:u}. SHA-256 fingerprint: {served.Fingerprint}");
    }

    /// <summary>
    /// How long a REST connection on which no request showed a client's key or encryption session may wait for its next
    /// request (one that did waits the web server's idle limit, 120 seconds).
    /// </summary>
    internal static readonly TimeSpan UnauthenticatedIdleTimeout = TimeSpan.FromSeconds(10);

    private Web.SelfSignedCertificate SelfSignedSource()
    {
        (IReadOnlyList<string> dns, IReadOnlyList<IPAddress> ips) = Options.SelfSignedNames();
        return new Web.SelfSignedCertificate(Options.SelfSignedCertificatePath!, Options.CertificatePassword, dns, ips, CertificateTime);
    }

    /// <summary>For tests only: the clock a gateway connection's time limits (the login limit, the silence limit) run by.</summary>
    internal TimeProvider GatewayTime { get; init; } = TimeProvider.System;

    /// <summary>For tests only: the clock the self-signed certificate is made and renewed by.</summary>
    internal TimeProvider CertificateTime { get; init; } = TimeProvider.System;

    /// <summary>The certificate being served, once started over https.</summary>
    internal Web.ServerCertificate? ServingCertificate => Volatile.Read(ref _certificate);

    /// <summary>The encrypted REST sessions agreed with clients of this library (see <see cref="HostEncryption"/>).</summary>
    internal HostEncryptionSessions Encryption { get; }

    /// <summary>
    /// The SHA-256 fingerprint of the certificate the host serves now, as colon-separated hex pairs (as openssl prints
    /// it), such as "3A:F1:...". Clients of this library trust a self-signed host with it:
    /// builder.WithHostCertificatePin(fingerprint). Null before the host starts, or when it doesn't serve https. It is
    /// also logged at start, and changes when the certificate is renewed.
    /// </summary>
    public string? CertificateFingerprint => ServingCertificate?.Served.Fingerprint;

    /// <summary>
    /// The certificate the host serves now, without its private key, as PEM text. Save it to a .crt or .pem file and
    /// give it to clients, which trust the host with builder.WithHostCertificateFile(path). Throws
    /// InvalidOperationException before the host starts, or when it doesn't serve https.
    /// Example: File.WriteAllText("host.crt", bot.Hosting!.ExportCertificatePem());
    /// </summary>
    public string ExportCertificatePem()
        => (ServingCertificate ?? throw new InvalidOperationException("The host has no certificate yet: it is made or loaded when the host starts, and only for https.")).Served.Pem;

    /// <summary>
    /// Stops listening and closes every client connection with a close frame (1001), waiting a few seconds for them to
    /// go. Clients reconnect and start new sessions when the host is back. A second call (also one made while the first
    /// is still stopping) returns once the first has finished.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0)
        {
            await _stopped.Task.ConfigureAwait(false);
            return;
        }
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _stopped.TrySetResult();
        }
    }

    private async Task StopAsync()
    {
        foreach (HostConnection connection in _connections.Keys) connection.Close(WebSocketCloseStatus.EndpointUnavailable, "Host stopping");
        // Each closing connection sends its close frame within HostConnection.CloseLimit, or is cut
        long deadline = Environment.TickCount64 + (long)HostConnection.CloseLimit.TotalMilliseconds + 1000;
        while (!_connections.IsEmpty && Environment.TickCount64 < deadline) await Task.Delay(20).ConfigureAwait(false);
        await _cts.CancelAsync().ConfigureAwait(false);
        // A StartAsync still under way stops the server it makes itself (see StartAsync)
        if (Volatile.Read(ref _server) is { } server) await server.DisposeAsync().ConfigureAwait(false);
        try { await Volatile.Read(ref _pruneLoop).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        catch (Exception ex)
        {
            // PruneAsync catches everything itself; logged in case that ever changes, so stopping still goes on
            _logger.Log(LogLevel.Error, $"The host's clean-up loop failed: {ex.Message}", ex);
        }
        foreach (HostedServer scope in _scopes.Values) scope.Stop();
        Encryption.Clear();
        _cts.Dispose();
    }

    private async Task HandleRequestAsync(Web.WebServerRequest request, CancellationToken stopping)
    {
        string path = request.Path;
        // Under PublicAddress's path, for a proxy that passes calls on as they came; one that takes it off sends them plain
        if (_pathPrefix is not null && path.StartsWith(_pathPrefix, StringComparison.Ordinal) && path.Length > _pathPrefix.Length && path[_pathPrefix.Length] == '/')
            path = path[_pathPrefix.Length..];
        try
        {
            if (Stopping)
            {
                if (!_secure && path == "/api/v10" + HostEncryption.CallRoute)
                    await RefuseCallAsync(request, 503, "stopping", Encryption.Get(request.Header(HostEncryption.SessionHeader)?.Trim()), null).ConfigureAwait(false);
                else
                    await WriteAsync(request, 503, ErrorJson("503: Service Unavailable", 0)).ConfigureAwait(false);
                return;
            }
            if (path.TrimEnd('/') == "/gateway" && request.IsWebSocketRequest)
            {
                // This library's encryption is offered on http only: https already encrypts the connection
                bool encrypted = !_secure && request.Header(HostEncryption.GatewayHeader)?.Trim() == HostEncryption.Version;
                WebSocket? socket = await request.AcceptWebSocketAsync().ConfigureAwait(false);
                if (socket is null) return;
                using (socket)
                {
                    WebSocket? secured = null;
                    try
                    {
                        if (encrypted)
                        {
                            secured = await AcceptEncryptedGatewayAsync(socket).ConfigureAwait(false);
                            if (secured is not null) await _gateway.RunAsync(secured, _stoppingToken).ConfigureAwait(false);
                        }
                        else if (!_secure && Options.RequireEncryption)
                        {
                            await RefuseGatewayAsync(socket, "Encryption required").ConfigureAwait(false);
                        }
                        else
                        {
                            await _gateway.RunAsync(socket, _stoppingToken).ConfigureAwait(false);
                        }
                        // The host's close frame is out: what the client still sends is read and dropped before the connection
                        // closes, so the close isn't lost to a reset (the socket itself, not the encrypting one around it)
                        await HostGatewayHandler.DrainAsync(socket, _stoppingToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        secured?.Dispose();
                    }
                }
                return;
            }
            if (path.StartsWith("/api/v10/", StringComparison.Ordinal))
            {
                string route = path["/api/v10".Length..];
                if (!_secure && route == HostEncryption.HelloRoute)
                    await HandleHelloAsync(request).ConfigureAwait(false);
                else if (!_secure && route == HostEncryption.CallRoute)
                    await HandleEncryptedRestAsync(request).ConfigureAwait(false);
                else if (!_secure && Options.RequireEncryption)
                    await request.RespondAsync(401, ErrorJson("401: Unauthorized", 0), "application/json", [new(HostEncryption.ErrorHeader, "required")]).ConfigureAwait(false);
                else
                    await HandleRestAsync(request, route).ConfigureAwait(false);
                return;
            }
            await WriteAsync(request, 404, ErrorJson("404: Not Found", 0)).ConfigureAwait(false);
        }
        catch (Web.RequestBodyRefusedException) when (!request.Responded)
        {
            throw; // the server answers it (400 for a malformed body, 503 when too many bodies are being read)
        }
        catch (Exception ex) when (_stoppingToken.IsCancellationRequested || ex is IOException or ObjectDisposedException or OperationCanceledException or WebSocketException)
        {
            // The client went away or the host is stopping
        }
        catch (Exception ex) when (!request.Responded)
        {
            _logger.Log(LogLevel.Error, $"The host failed on {HostRouteGuard.ForLog(path)}: {ex.Message}", ex);
            await WriteAsync(request, 500, ErrorJson("500: Internal Server Error", 0)).ConfigureAwait(false);
        }
    }

    // ----- REST -----

    /// <summary>The client's key is checked before the body is read, so a caller without one can't make the host read anything.</summary>
    private async Task HandleRestAsync(Web.WebServerRequest request, string path)
    {
        string? auth = request.Header("Authorization");
        HostedClient? client = auth is not null && auth.StartsWith("Bot ", StringComparison.Ordinal) ? FindClient(auth[4..].Trim()) : null;
        if (client is null)
        {
            await WriteAsync(request, 401, ErrorJson("401: Unauthorized", 0)).ConfigureAwait(false);
            return;
        }
        request.MarkAuthenticated();

        byte[]? body = await request.ReadBodyAsync(Options.MaxRequestBytes).ConfigureAwait(false);
        if (body is null)
        {
            await WriteAsync(request, 413, ErrorJson("Request entity too large", 40005)).ConfigureAwait(false);
            return;
        }
        // The guard may write the body again (what it checked is what is sent): that copy counts against the server's
        // limits on bodies in memory too, until the call is answered
        if (!request.TryReserveMore(body.Length))
        {
            await request.RespondAsync(503, ErrorJson("503: Service Unavailable", 0), "application/json", [new("Retry-After", "1")]).ConfigureAwait(false);
            return;
        }

        RestReply reply = await ServeRestAsync(client, request.Method, path, request.Query, body, request.Header("Content-Type"), request.Header("X-Audit-Log-Reason"), request.TryReserveMore).ConfigureAwait(false);
        await request.RespondAsync(reply.Status, reply.Body, reply.ContentType, reply.Headers).ConfigureAwait(false);
    }

    /// <summary>What a client's REST call is answered with.</summary>
    private readonly record struct RestReply(int Status, byte[] Body, string? ContentType, IReadOnlyList<KeyValuePair<string, string>>? Headers = null);

    /// <summary>There was no room among the limits on bodies in memory to read a call's JSON body; answered 503 with Retry-After.</summary>
    internal sealed class HostBusyException() : Exception("There is no room to read the request body.");

    /// <summary>
    /// A client's REST call, plain or decrypted: checked by the guard and the caps, then answered or sent to Discord.
    /// Both kinds come through here, so they are treated the same.
    /// </summary>
    private async Task<RestReply> ServeRestAsync(HostedClient client, string method, string path, string query, ReadOnlyMemory<byte> body, string? contentType, string? escapedReason, Func<long, bool>? reserve)
    {
        string? reason = escapedReason is not null ? Uri.UnescapeDataString(escapedReason) : null;
        // A place among the server's refusals and calls in flight is taken before the call and given back after it, so
        // calls sent at once can't all pass the limit
        InvalidReplies? reserved = null;
        if (Options.ClientInvalidRequestLimit > 0 && (reserved = ReserveInvalidPlace(client.GuildId)) is null)
        {
            // Discord refused too many of this server's calls lately: they would count towards the bot's IP block
            _logger.Log(LogLevel.Debug, $"Held back {method} {HostRouteGuard.ForLog(path)} for {client.Name}: Discord refused {Options.ClientInvalidRequestLimit} of the server's calls in 10 minutes, counting those still waiting for a reply.");
            return new RestReply(429, RateLimitedJson(InvalidWait), "application/json", RateLimitedHeaders(InvalidWait));
        }
        // Every one of Discord's replies to calls made for this one counts: the forwarded call, and the calls the host
        // makes to answer it itself (a server list or command list takes several)
        int refusals = 0;
        try
        {
            RawRestResponse reply = await CallAsync(client.GuildId, method, path, query, body, contentType, reason, _stoppingToken, fromClient: true, client,
                status => { if (status is 401 or 403 or 429) Interlocked.Increment(ref refusals); }, reserve).ConfigureAwait(false);
            if (reply.StatusCode is 200 or 201) RecordClientMessage(client, method, path, reply.Body);
            return new RestReply(reply.StatusCode, reply.Body, reply.ContentType);
        }
        catch (HostBusyException)
        {
            // No room for reading the call's JSON body (see HostRouteGuard.JsonReserveFactor): told to try again, as when the body itself didn't fit
            _logger.Log(LogLevel.Debug, $"Refused {method} {HostRouteGuard.ForLog(path)} for {client.Name}: too many request bodies are being read at once.");
            return new RestReply(503, ErrorJson("503: Service Unavailable", 0), "application/json", [new("Retry-After", "1")]);
        }
        catch (ArgumentException ex) when (ex.ParamName == "route")
        {
            // The REST client refused the route as given (its query, say): the client's mistake, answered as Discord
            // answers a malformed request, without a call
            _logger.Log(LogLevel.Debug, $"Refused {method} {HostRouteGuard.ForLog(path)} for {client.Name}: {ex.Message}");
            return new RestReply(400, ErrorJson("400: Bad Request", 0), "application/json");
        }
        catch (Exception ex) when (IsRateLimit(ex))
        {
            // The server's cap dropped the call, or Discord kept answering 429: the client is told to wait, as Discord would
            _logger.Log(LogLevel.Debug, $"Rate limited {method} {HostRouteGuard.ForLog(path)} for {client.Name}: {ex.Message}");
            if (ex is HttpRequestException) Interlocked.Increment(ref refusals); // Discord's own 429s, not the cap's
            TimeSpan wait = (ex as Rest.RestCallDroppedException)?.RetryAfter ?? (ex as Rest.RestRateLimitedException)?.RetryAfter ?? DefaultRetryAfter;
            return new RestReply(429, RateLimitedJson(wait), "application/json", RateLimitedHeaders(wait));
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } upstream)
        {
            // Discord refused a call the host made to answer this one (reading the server's command list): answered with its
            // status when that says something about the client's request (403, 404), otherwise as a bad gateway, not as a
            // failure of the host. The status was told to the refusal count when the reply came
            int status = upstream is HttpStatusCode.Forbidden or HttpStatusCode.NotFound ? (int)upstream : 502;
            _logger.Log(status == 502 ? LogLevel.Warning : LogLevel.Debug, $"Discord answered {(int)upstream} to a call the host made for {client.Name}'s {method} {HostRouteGuard.ForLog(path)}: {ex.Message}");
            return new RestReply(status, status == 502 ? ErrorJson("502: Bad Gateway", 0) : ErrorJson($"Discord answered {status} when the host read the server's commands.", 0), "application/json");
        }
        finally
        {
            // Without a reservation the limit is off, and nothing is counted
            reserved?.Release(Environment.TickCount64, Volatile.Read(ref refusals));
        }
    }

    /// <summary>
    /// Takes a place for one of a client's calls among its server's recent refusals and calls in flight (see
    /// <see cref="ServerHostingOptions.ClientInvalidRequestLimit"/>), or null when they reach the limit.
    /// </summary>
    private InvalidReplies? ReserveInvalidPlace(ulong guildId)
    {
        while (true)
        {
            InvalidReplies counts = _invalid.GetOrAdd(guildId, static _ => new InvalidReplies());
            switch (counts.TryReserve(Environment.TickCount64, Options.ClientInvalidRequestLimit))
            {
                case InvalidReplies.Reservation.Taken: return counts;
                case InvalidReplies.Reservation.Full: return null;
                default: _invalid.TryRemove(new KeyValuePair<ulong, InvalidReplies>(guildId, counts)); break; // dropped as unused meanwhile
            }
        }
    }

    // ----- This library's encryption on http (see HostEncryption) -----

    /// <summary>A REST handshake: a signed hello in, the signed answer out. Refused with 401 and "handshake" in <see cref="HostEncryption.ErrorHeader"/>.</summary>
    private async Task HandleHelloAsync(Web.WebServerRequest request)
    {
        if (request.Method != "POST")
        {
            await WriteAsync(request, 405, ErrorJson("405: Method Not Allowed", 0)).ConfigureAwait(false);
            return;
        }
        if (request.HasBody && request.ContentLength is null)
        {
            // Anyone may send a hello, so its size is known before any of it is read: no chunked body (this library sends a length)
            request.KeepAlive = false;
            await WriteAsync(request, 411, ErrorJson("411: Length Required", 0)).ConfigureAwait(false);
            return;
        }
        byte[]? hello = await request.ReadBodyAsync(HostEncryption.MaxHelloBytes).ConfigureAwait(false);
        if (hello is null)
        {
            await WriteAsync(request, 413, ErrorJson("Request entity too large", 40005)).ConfigureAwait(false);
            return;
        }
        HostEncryptionSessions.Agreed? agreed = Encryption.Accept(hello, HostEncryption.Rest, out bool pending);
        if (pending)
        {
            await RespondPendingAsync(request).ConfigureAwait(false);
            return;
        }
        if (agreed is null)
        {
            _logger.Log(LogLevel.Debug, $"Refused an encryption handshake from {request.Remote}.");
            await EncryptionErrorAsync(request, "handshake").ConfigureAwait(false);
            return;
        }
        Encryption.Add(agreed);
        request.MarkAuthenticated(); // signed with a client's key
        await request.RespondAsync(200, agreed.Reply, "application/json").ConfigureAwait(false);
    }

    /// <summary>
    /// An encrypted REST call. The session is checked before the body is read, the body is decrypted and its number
    /// used once, then the call inside goes through <see cref="ServeRestAsync"/> as a plain one does, and the answer goes
    /// back encrypted. Refusals are signed (see <see cref="RefuseCallAsync"/>).
    /// </summary>
    private async Task HandleEncryptedRestAsync(Web.WebServerRequest request)
    {
        HostEncryptedSession? session = Encryption.Get(request.Header(HostEncryption.SessionHeader)?.Trim());
        if (request.Method != "POST")
        {
            await RefuseCallAsync(request, 405, "method", session, null).ConfigureAwait(false);
            return;
        }
        if (session is null)
        {
            // Still working out client IDs (just started, or clients just added) and this client's isn't known yet: the
            // refusal can't be signed, since the signing key isn't worked out either. Answered as a hello is, so the
            // client waits and sends the call again (this delivery didn't run: the host has no session to run it in)
            if (Encryption.CredentialsPending && Encryption.SigningKeyOf(request.Header(HostEncryption.ClientHeader)?.Trim()) is null)
                await RespondPendingAsync(request).ConfigureAwait(false);
            else
                await RefuseCallAsync(request, 401, "session", null, null).ConfigureAwait(false);
            return;
        }
        if (!ulong.TryParse(request.Header(HostEncryption.SequenceHeader), NumberStyles.None, CultureInfo.InvariantCulture, out ulong sequence) || sequence == 0)
        {
            await RefuseCallAsync(request, 401, "invalid", session, null).ConfigureAwait(false);
            return;
        }
        // MaxRequestBytes is at most 1 GiB (see its Validate), so this sum can't overflow
        byte[]? sealedCall;
        try
        {
            sealedCall = await request.ReadBodyAsync(Options.MaxRequestBytes + HostEncryption.EnvelopeOverhead).ConfigureAwait(false);
        }
        catch (Web.RequestBodyRefusedException refused) when (refused.Status == 503 && !request.Responded)
        {
            // Too many bodies are being read at once: refused signed, as the later room check is, so the client knows it is the host's answer
            await RefuseCallAsync(request, 503, "busy", session, null).ConfigureAwait(false);
            return;
        }
        if (sealedCall is null)
        {
            await RefuseCallAsync(request, 413, "size", session, null).ConfigureAwait(false);
            return;
        }
        // The decrypted call, and the guard's copy of its body, count against the server's limits on bodies in memory
        // too, until the call is answered
        if (!request.TryReserveMore(2L * sealedCall.Length))
        {
            await RefuseCallAsync(request, 503, "busy", session, sealedCall).ConfigureAwait(false);
            return;
        }
        byte[]? plain = HostEncryption.Open(session.ReceiveKey, sequence, sealedCall, HostEncryption.RequestContext(session.Id));
        if (plain is null)
        {
            await RefuseCallAsync(request, 401, "invalid", session, sealedCall).ConfigureAwait(false);
            return;
        }
        // Only after it decrypted, so nobody without the keys can use up numbers
        switch (session.Sequences.Take(sequence))
        {
            case ReplayWindow.Use.Used:
                WarnOfRefusedCopy(session, request, "Refused a replayed encrypted call");
                await RefuseCallAsync(request, 401, "replay", session, sealedCall).ConfigureAwait(false);
                return;
            case ReplayWindow.Use.TooOld:
                // Older than the window: whether it was used can't be told any more. This library's client never has
                // that many calls out at once on one session, so this is a delayed copy
                WarnOfRefusedCopy(session, request, $"Refused an encrypted call that is older than the last {ReplayWindow.Size} calls");
                await RefuseCallAsync(request, 401, "old", session, sealedCall).ConfigureAwait(false);
                return;
        }
        request.MarkAuthenticated(); // it decrypted with the session's keys

        RestReply reply = await ServeEncryptedCallAsync(session.Client, plain, request.TryReserveMore).ConfigureAwait(false);
        byte[] answer = HostEncryption.WriteResponse(reply.Status, [.. reply.ContentType is null ? [] : new[] { new KeyValuePair<string, string>("Content-Type", reply.ContentType) },
            .. reply.Headers ?? []], reply.Body);
        await request.RespondAsync(200, HostEncryption.Seal(session.SendKey, sequence, answer, HostEncryption.ResponseContext(session.Id)), "application/octet-stream").ConfigureAwait(false);
    }

    /// <summary>
    /// Logs a Warning for a copy of a call refused as used or too old, at most once a minute for each session: whoever
    /// can copy one valid call could otherwise repeat it for as many log lines as they like. The next line says how many
    /// were refused without one.
    /// </summary>
    private void WarnOfRefusedCopy(HostEncryptedSession session, Web.WebServerRequest request, string what)
    {
        if (!session.TryWarn(Encryption.Ticks(), out int skipped)) return;
        string more = skipped == 0 ? string.Empty : $" ({skipped} more were refused since the last warning for this session.)";
        _logger.Log(LogLevel.Warning, $"{what} for {session.Client.Name} from {request.Remote}.{more}");
    }

    /// <summary>The call inside an encrypted request, checked as a plain request's line, size and headers are.</summary>
    private async Task<RestReply> ServeEncryptedCallAsync(HostedClient client, byte[] plain, Func<long, bool> reserve)
    {
        HostEncryption.Envelope? call = HostEncryption.ReadRequest(plain);
        if (call is null || !Web.HttpRequestHead.TrySplitTarget("/api/v10" + call.Target, out string path, out string query))
            return new RestReply(400, ErrorJson("400: Bad Request", 0), "application/json");
        if (call.Body.Length > Options.MaxRequestBytes) return new RestReply(413, ErrorJson("Request entity too large", 40005), "application/json");
        string? Header(string name) => call.Headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        return await ServeRestAsync(client, call.Method, path["/api/v10".Length..], query, call.Body, Header("Content-Type"), Header("X-Audit-Log-Reason"), reserve).ConfigureAwait(false);
    }

    /// <summary>
    /// 503 with <see cref="HostEncryption.PendingError"/>: the host is still working out client IDs (just started, or
    /// clients just added), so the client waits as <c>Retry-After</c> says and asks again. Unsigned: nothing can be signed
    /// before the client's key is known.
    /// </summary>
    private static Task RespondPendingAsync(Web.WebServerRequest request)
        => request.RespondAsync(503, ErrorJson("503: Service Unavailable", 0), "application/json",
            [new("Retry-After", "1"), new(HostEncryption.ErrorHeader, HostEncryption.PendingError)]);

    private static Task EncryptionErrorAsync(Web.WebServerRequest request, string reason)
        => request.RespondAsync(401, ErrorJson("401: Unauthorized", 0), "application/json", [new(HostEncryption.ErrorHeader, reason)]);

    /// <summary>
    /// Refuses an encrypted call before it is carried out, with the reason in <see cref="HostEncryption.ErrorHeader"/>.
    /// The refusal is signed (<see cref="HostEncryption.RefusalHeader"/>) with the signing key of the session's client,
    /// or of the client named in <see cref="HostEncryption.ClientHeader"/> when the session is unknown, over the status,
    /// the reason and the request as it arrived (session, sequence number, method, length and, once read, the body's
    /// hash). The client then knows the refusal is the host's and is about its call, so this delivery of the call didn't
    /// run; an unsigned one may come from anyone on the way. "replay" and "old" are the exceptions: the host already took
    /// a delivery of the same call (a copy something on the way sent first, say), which may have run, or can no longer
    /// tell whether it did. "busy" and "stopping" are refused before the call is opened and its number taken, so the
    /// signature is the same for a copy as for the call itself: a signed one proves only that the host refused this
    /// delivery, not that no other delivery ran, and the client reads it that way (see HostEncryptionClient). Without a
    /// known client it goes unsigned.
    /// </summary>
    private Task RefuseCallAsync(Web.WebServerRequest request, int status, string reason, HostEncryptedSession? session, byte[]? body)
    {
        List<KeyValuePair<string, string>> headers = [new(HostEncryption.ErrorHeader, reason)];
        byte[]? signingKey = session?.Client.Encryption?.SigningKey ?? Encryption.SigningKeyOf(request.Header(HostEncryption.ClientHeader)?.Trim());
        if (signingKey is not null)
        {
            headers.Add(new(HostEncryption.RefusalHeader, HostEncryption.RefusalSignature(signingKey, status, reason, request.Method,
                request.Header(HostEncryption.SessionHeader)?.Trim() ?? string.Empty, request.Header(HostEncryption.SequenceHeader)?.Trim() ?? string.Empty,
                request.ContentLength ?? -1, body)));
        }
        if (status == 503) headers.Add(new("Retry-After", "1"));
        byte[] json = status switch
        {
            401 => ErrorJson("401: Unauthorized", 0),
            405 => ErrorJson("405: Method Not Allowed", 0),
            413 => ErrorJson("Request entity too large", 40005),
            _ => ErrorJson("503: Service Unavailable", 0),
        };
        return request.RespondAsync(status, json, "application/json", headers);
    }

    /// <summary>
    /// The gateway handshake, right after the upgrade: the client's hello as one binary message, the answer as one. Returns
    /// the encrypting socket, or null after closing with 4004 when the hello is refused or doesn't come in time.
    /// </summary>
    private async Task<WebSocket?> AcceptEncryptedGatewayAsync(WebSocket socket)
    {
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(_stoppingToken);
        limit.CancelAfter(HostEncryption.HandshakeTimeout);
        byte[] hello = new byte[HostEncryption.MaxHelloBytes];
        int length = 0;
        try
        {
            while (true)
            {
                if (length == hello.Length) { await RefuseGatewayAsync(socket, "Handshake too large").ConfigureAwait(false); return null; }
                ValueWebSocketReceiveResult part = await socket.ReceiveAsync(hello.AsMemory(length), limit.Token).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close) return null;
                if (part.MessageType != WebSocketMessageType.Binary) { await RefuseGatewayAsync(socket, "Handshake expected").ConfigureAwait(false); return null; }
                length += part.Count;
                if (part.EndOfMessage) break;
            }
        }
        catch (OperationCanceledException) when (!_stoppingToken.IsCancellationRequested)
        {
            // The client didn't send its hello in time; the receive was cancelled, which aborts the socket
            return null;
        }
        HostEncryptionSessions.Agreed? agreed = Encryption.Accept(hello.AsSpan(0, length), HostEncryption.Gateway, out bool pending);
        if (pending)
        {
            // Still working out client IDs: 1013 (try again later) is retried by the client, unlike 4004
            await RefuseGatewayAsync(socket, "Try again later", (WebSocketCloseStatus)1013).ConfigureAwait(false);
            return null;
        }
        if (agreed is null)
        {
            _logger.Log(LogLevel.Debug, "Refused an encrypted gateway handshake.");
            await RefuseGatewayAsync(socket, "Authentication failed").ConfigureAwait(false);
            return null;
        }
        await socket.SendAsync(agreed.Reply, WebSocketMessageType.Binary, true, limit.Token).ConfigureAwait(false);
        return new EncryptedWebSocket(socket, agreed.HostToClient, agreed.ClientToHost, HostGatewayHandler.MaxMessageBytes, sealsCloses: true);
    }

    /// <summary>
    /// Closes a gateway connection before any session starts, by default with 4004 (authentication failed). Discord's
    /// clients, and this library's on a plain connection, don't retry that. This library's client retries it on an
    /// encrypted connection: these closes come before the encryption handshake ends, so nothing sealed confirms them
    /// (see <see cref="EncryptedWebSocket.SealedCloseStatus"/>).
    /// </summary>
    private async Task RefuseGatewayAsync(WebSocket socket, string reason, WebSocketCloseStatus status = (WebSocketCloseStatus)4004)
    {
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(_stoppingToken);
        limit.CancelAfter(HostConnection.CloseLimit);
        try
        {
            await socket.CloseOutputAsync(status, reason, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The client went away
        }
    }

    /// <summary>The wait given when neither the cap nor Discord said how long.</summary>
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(5);

    /// <summary>The wait given to a server's clients while Discord's refusals of its calls are over the limit.</summary>
    private static readonly TimeSpan InvalidWait = TimeSpan.FromSeconds(60);

    /// <summary>Counts a 401, 403 or 429 from Discord against the server it was for.</summary>
    private void CountRefused(ulong guildId, int status)
    {
        if (status is not (401 or 403 or 429) || guildId == 0 || Options.ClientInvalidRequestLimit == 0 || !HasClients(guildId)) return;
        while (true)
        {
            InvalidReplies counts = _invalid.GetOrAdd(guildId, static _ => new InvalidReplies());
            if (counts.TryAdd(Environment.TickCount64)) return;
            _invalid.TryRemove(new KeyValuePair<ulong, InvalidReplies>(guildId, counts)); // dropped as unused meanwhile
        }
    }

    /// <summary>
    /// Remembers the message a client's call created, from Discord's reply: a message create, a webhook message (sent
    /// with wait=true, or a follow-up), a forum post's first message, or an interaction reply sent with
    /// with_response=true. A click on the message then goes to the client. An edit (PATCH) or a crosspost is of a
    /// message that already exists, so it records nothing: a message the client made is recorded already, and one it
    /// didn't (the bot's own, say) stays with whoever it belongs to. So does any other POST that answers with a message
    /// (ending a poll, say): only the routes that make one are read. The message of a client that was removed while its
    /// call was under way is recorded as nobody's, as removing it did with the rest (see <see cref="ForgetServerLocked"/>),
    /// so it isn't a client's that is added to the server next.
    /// </summary>
    private void RecordClientMessage(HostedClient client, string method, string path, byte[] reply)
    {
        ulong guildId = client.GuildId;
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)) return;
        string? route = HostRouteGuard.Canonical(path)?.ToLowerInvariant();
        if (route is null || !MakesMessage(route.Trim('/').Split('/'))) return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(reply);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            // An interaction reply with with_response=true: {"interaction":{...},"resource":{"type":4,"message":{...}}}.
            // Type 7 (update the clicked message) edits a message that already exists, so it records nothing either
            if (root.TryGetProperty("resource"u8, out JsonElement resource) && resource.ValueKind == JsonValueKind.Object
                && resource.TryGetProperty("message"u8, out JsonElement inner) && inner.ValueKind == JsonValueKind.Object)
            {
                if (resource.TryGetProperty("type"u8, out JsonElement callback) && callback.ValueKind == JsonValueKind.Number
                    && callback.TryGetInt32(out int callbackType) && callbackType == 7) return;
                root = inner;
            }
            // A thread made with its first message (a forum or media post): the channel, with the message inside
            else if (root.TryGetProperty("message"u8, out JsonElement starter) && starter.ValueKind == JsonValueKind.Object)
                root = starter;
            if (!root.TryGetProperty("channel_id"u8, out _) || ReadId(root, "id"u8) is not { } message) return;
            // Under the lock RemoveClient takes, so the message is either recorded before the removal (which releases it) or as released
            lock (_clientsLock)
            {
                Components(guildId).AddMessage(message, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), client.Removed);
            }
        }
        catch (JsonException)
        {
            // Not a message
        }
    }

    /// <summary>
    /// The POST routes that make a message: a channel message, a forum or media post (a thread with its first message),
    /// a webhook message (an interaction follow-up too) and an interaction reply.
    /// </summary>
    private static bool MakesMessage(string[] s) => s switch
    {
        ["channels", _, "messages"] or ["channels", _, "threads"] => true,
        ["webhooks", _, _] => true,
        ["interactions", _, _, "callback"] => true,
        _ => false,
    };

    private HostComponentRecord Components(ulong guildId) => _components.GetOrAdd(guildId, static (_, started) => new HostComponentRecord(started), _startedMs);

    /// <summary>Discord's 429 body: retry_after in seconds, with up to 3 decimals.</summary>
    private static byte[] RateLimitedJson(TimeSpan wait) => HostPayload.Write(json =>
    {
        json.WriteStartObject();
        json.WriteString("message", "You are being rate limited.");
        json.WriteNumber("retry_after", Math.Round(Math.Max(wait.TotalSeconds, 0.001), 3));
        json.WriteBoolean("global", false);
        json.WriteEndObject();
    });

    /// <summary>Retry-After is whole seconds, rounded up so a client never retries before the wait is over.</summary>
    private static KeyValuePair<string, string>[] RateLimitedHeaders(TimeSpan wait) =>
        [new("Retry-After", Math.Max(1, (long)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture)), new("X-RateLimit-Scope", "user")];

    /// <summary>
    /// A call dropped at a cap, or one whose 429 retries ran out (the REST client throws that as an
    /// HttpRequestException with status 429).
    /// </summary>
    private static bool IsRateLimit(Exception ex)
        => ex is Rest.RestCallDroppedException
           || (ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests });

    /// <summary>
    /// A REST call for one server: checked, then answered by the host or sent to Discord for that server, at the route
    /// the guard checked. <paramref name="fromClient"/> is true for a hosted client's call, false for a
    /// <see cref="HostedServer"/>'s (the owner's code, which may use the bot's own button and menu IDs).
    /// <paramref name="client"/> is the client calling, if any: its application answer names its own owner.
    /// <paramref name="discordReply"/>, when given, is told the status of each of Discord's replies to calls made for
    /// this one: the call forwarded, or the calls the host makes to answer it itself (a server list, commands, emojis,
    /// the application and its owner); the caller counts the refusals. Without it a client's refusals are counted here.
    /// A message edit is refused when the host's record shows the message is the bot's own (see <see cref="OwnsMessage"/>).
    /// <paramref name="reserve"/>, for a client's call, takes room among the server's limits on bodies in memory for
    /// reading a JSON body (see <see cref="HostRouteGuard.CheckAsync"/>); when there is none the call fails with
    /// <see cref="HostBusyException"/>, and a JSON body over <see cref="ServerHostingOptions.MaxJsonBodyBytes"/> is answered 413.
    /// </summary>
    internal async Task<RawRestResponse> CallAsync(ulong guildId, string method, string path, string query, ReadOnlyMemory<byte> body, string? contentType, string? reason, CancellationToken ct,
        bool fromClient = false, HostedClient? client = null, Action<int>? discordReply = null, Func<long, bool>? reserve = null)
    {
        method = method.ToUpperInvariant();
        Action<int>? counted = discordReply ?? (fromClient ? status => CountRefused(guildId, status) : null);
        GuardResult check = await _guard.CheckAsync(guildId, method, path, body, contentType, ct, fromClient, reserve).ConfigureAwait(false);
        switch (check.Outcome)
        {
            case GuardOutcome.Deny:
                _logger.Log(LogLevel.Debug, $"Refused {method} {HostRouteGuard.ForLog(path)} for server {guildId}: {check.Reason}");
                return Json(403, ErrorJson($"Missing Access: {check.Reason}", 50001));
            case GuardOutcome.TooLarge:
                _logger.Log(LogLevel.Debug, $"Refused {method} {HostRouteGuard.ForLog(path)} for server {guildId}: {check.Reason}");
                return Json(413, ErrorJson("Request entity too large", 40005));
            case GuardOutcome.Busy:
                throw new HostBusyException();
            case GuardOutcome.Local when check.LocalKind == HostRouteGuard.LocalEmojis:
                return client is null
                    ? Json(403, ErrorJson("Missing Access: a server's emojis are answered for its clients.", 50001))
                    : await _emojis.CallAsync(guildId, client, method, check.Route!, body, contentType, ct, counted).ConfigureAwait(false);
            case GuardOutcome.Local when check.LocalKind == HostRouteGuard.LocalCommands:
                return await _backend.Commands.ClientCallAsync(guildId, method, check.Route!, body, ct, counted,
                    client is not null && fromClient ? () => client.Removed : null).ConfigureAwait(false);
            case GuardOutcome.Local:
                return await AnswerLocallyAsync(guildId, check.LocalKind!, client, ct, counted).ConfigureAwait(false);
            default:
                if (fromClient && method == "PATCH" && !OwnsMessage(guildId, check.Route!))
                {
                    _logger.Log(LogLevel.Debug, $"Refused {method} {HostRouteGuard.ForLog(path)} for server {guildId}: the message is the bot's own.");
                    return Json(403, ErrorJson("Missing Access: that message is the host bot's own, so only the host can edit it.", 50001));
                }
                // A body the guard checked goes as the guard wrote it, so what was checked is what is sent
                RawRestResponse reply = check.Body is { } checkedBody
                    ? await _backend.RestAsync(guildId, new HttpMethod(method), check.Route + query, checkedBody, check.ContentType, reason, ct).ConfigureAwait(false)
                    : await _backend.RestAsync(guildId, new HttpMethod(method), check.Route + query, body, contentType, reason, ct).ConfigureAwait(false);
                counted?.Invoke(reply.StatusCode);
                return reply;
        }
    }

    /// <summary>
    /// False for an edit (PATCH /channels/{channel}/messages/{message}) of a message the host's record shows is the
    /// bot's own: made after the record began and not by the client (see <see cref="HostComponentRecord"/>). The bot can
    /// edit only messages it sent, so in a client's server those are the client's or the owner's. True for every other
    /// route, and when the record can't tell (an older message).
    /// </summary>
    private bool OwnsMessage(ulong guildId, string route)
    {
        string[] s = route.Trim('/').Split('/');
        if (s.Length != 4 || !string.Equals(s[0], "channels", StringComparison.OrdinalIgnoreCase) || !string.Equals(s[2], "messages", StringComparison.OrdinalIgnoreCase)
            || !ulong.TryParse(s[3], NumberStyles.None, CultureInfo.InvariantCulture, out ulong message))
            return true;
        return Components(guildId).OwnerOf(message, 0, webhook: false, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) != ComponentOwner.Bot;
    }

    private async Task<RawRestResponse> AnswerLocallyAsync(ulong guildId, string kind, HostedClient? client, CancellationToken ct, Action<int>? counted)
    {
        switch (kind)
        {
            case HostRouteGuard.LocalGateway:
                return Json(200, HostPayload.Write(json => { json.WriteStartObject(); json.WriteString("url", GatewayAddress); json.WriteEndObject(); }));
            case HostRouteGuard.LocalGatewayBot:
                return Json(200, HostPayload.Write(json =>
                {
                    json.WriteStartObject();
                    json.WriteString("url", GatewayAddress);
                    json.WriteNumber("shards", 1);
                    json.WriteStartObject("session_start_limit");
                    json.WriteNumber("total", DiscordLimits.DailySessionStarts);
                    json.WriteNumber("remaining", DiscordLimits.DailySessionStarts);
                    json.WriteNumber("reset_after", 0);
                    json.WriteNumber("max_concurrency", 1);
                    json.WriteEndObject();
                    json.WriteEndObject();
                }));
            case HostRouteGuard.LocalApplication:
                return await ApplicationAsync(guildId, client?.Owner, ct, counted).ConfigureAwait(false);
            default: // the bot's servers, as the client sees them: only its own
                return await MyGuildsAsync(guildId, ct, counted).ConfigureAwait(false);
        }
    }

    /// <summary>A call the host makes to answer a client's call itself; Discord's reply is told to <paramref name="counted"/>.</summary>
    private async Task<RawRestResponse> LocalRestAsync(ulong guildId, string route, CancellationToken ct, Action<int>? counted)
    {
        RawRestResponse reply = await _backend.RestAsync(guildId, HttpMethod.Get, route, default, null, null, ct).ConfigureAwait(false);
        counted?.Invoke(reply.StatusCode);
        return reply;
    }

    /// <summary>
    /// The application as a client sees it: what client libraries read (ID, name, flags, public key and the like),
    /// without the owner's settings and figures, such as its server count, URLs and install settings. The host's own
    /// owner and team are never in it: the owner and team are the client's <see cref="HostedClientOwner"/>, or left out
    /// when it has none. The shared part is kept 5 minutes; clients of one server asking at once share one call (made under that server's budget, so
    /// another server's client never gets this one's cap refusing it).
    /// </summary>
    private async Task<RawRestResponse> ApplicationAsync(ulong guildId, HostedClientOwner? owner, CancellationToken ct, Action<int>? counted = null)
    {
        RawRestResponse shared;
        if (_application is { } known && known.Expires > Environment.TickCount64) shared = Json(200, known.Body);
        else
        {
            TaskCompletionSource<RawRestResponse>? call;
            while (true)
            {
                _applicationCalls.TryGetValue(guildId, out call);
                if (call is { Task.IsCompleted: false }) break; // one for this server is under way: share it
                // Put in place first and started only by the caller whose one went in, so callers for one server at once make one call
                TaskCompletionSource<RawRestResponse> mine = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (call is null ? _applicationCalls.TryAdd(guildId, mine) : _applicationCalls.TryUpdate(guildId, mine, call))
                {
                    _ = Observed(mine.Task);
                    _ = FetchApplicationAsync(guildId, mine, count: counted is not null);
                    call = mine;
                    break;
                }
            }
            shared = await call.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        if (shared.StatusCode != 200 || owner is null) return shared;

        // The owner and team members as users, each looked up once
        byte[] ownerUser = await OwnerUserAsync(guildId, owner.UserId, ct, counted).ConfigureAwait(false);
        List<byte[]> members = [];
        if (owner.TeamMemberIds is { Count: > 0 } team)
        {
            members.Add(ownerUser);
            foreach (ulong member in team.Distinct())
            {
                if (member != owner.UserId) members.Add(await OwnerUserAsync(guildId, member, ct, counted).ConfigureAwait(false));
            }
        }
        using JsonDocument app = JsonDocument.Parse(shared.Body);
        return Json(200, HostPayload.Write(json =>
        {
            json.WriteStartObject();
            foreach (JsonProperty field in app.RootElement.EnumerateObject()) field.WriteTo(json);
            json.WritePropertyName("owner");
            json.WriteRawValue(ownerUser, skipInputValidation: true);
            if (members.Count > 0)
            {
                // A team as Discord describes one; the client's own owner owns it and every member is an admin
                string teamId = owner.UserId.ToString(CultureInfo.InvariantCulture);
                json.WriteStartObject("team");
                json.WriteString("id", teamId);
                json.WriteString("name", "Owners");
                json.WriteNull("icon");
                json.WriteString("owner_user_id", teamId);
                json.WriteStartArray("members");
                foreach (byte[] member in members)
                {
                    json.WriteStartObject();
                    json.WriteNumber("membership_state", 2);
                    json.WriteString("team_id", teamId);
                    json.WriteString("role", "admin");
                    json.WritePropertyName("user");
                    json.WriteRawValue(member, skipInputValidation: true);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }));
    }

    /// <summary>
    /// A user named as a client's owner, as Discord gives it (GET /users/{id}, with the bot's token), kept while a client
    /// names it. When the lookup fails, just {"id": ...}, and it is tried again next time.
    /// </summary>
    private async Task<byte[]> OwnerUserAsync(ulong guildId, ulong userId, CancellationToken ct, Action<int>? counted)
    {
        if (_ownerUsers.TryGetValue(userId, out byte[]? known)) return known;
        string id = userId.ToString(CultureInfo.InvariantCulture);
        try
        {
            RawRestResponse reply = await LocalRestAsync(guildId, $"/users/{id}", ct, counted).ConfigureAwait(false);
            if (reply.StatusCode == 200)
            {
                using JsonDocument user = JsonDocument.Parse(reply.Body);
                if (user.RootElement.ValueKind == JsonValueKind.Object && JsonIds.Read(user.RootElement, "id"u8) == userId)
                {
                    byte[] body = HostPayload.Write(json => user.RootElement.WriteTo(json));
                    _ownerUsers[userId] = body;
                    return body;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or Rest.RestCallDroppedException)
        {
            _logger.Log(LogLevel.Debug, $"Couldn't look up user {id}, named as a client's owner: {ex.Message}");
        }
        return HostPayload.Write(json => { json.WriteStartObject(); json.WriteString("id", id); json.WriteEndObject(); });
    }

    /// <summary>
    /// The shared application call, completing <paramref name="result"/>. Discord's error reply is passed on as it is; a
    /// good one is cut down and kept. Made under the asking server's budget, and, when <paramref name="count"/> (a
    /// client asked), a refusal is counted for that server, whoever else waits for the answer.
    /// </summary>
    private async Task FetchApplicationAsync(ulong guildId, TaskCompletionSource<RawRestResponse> result, bool count)
    {
        try
        {
            RawRestResponse reply = await _backend.RestAsync(guildId, HttpMethod.Get, "/applications/@me", default, null, null, _stoppingToken).ConfigureAwait(false);
            if (count) CountRefused(guildId, reply.StatusCode);
            if (reply.StatusCode != 200)
            {
                result.SetResult(reply);
                return;
            }
            using JsonDocument app = JsonDocument.Parse(reply.Body);
            byte[] filtered = HostPayload.Write(json =>
            {
                json.WriteStartObject();
                foreach (string field in ApplicationFields)
                {
                    if (app.RootElement.TryGetProperty(field, out JsonElement value)) { json.WritePropertyName(field); value.WriteTo(json); }
                }
                json.WriteEndObject();
            });
            _application = new CachedApplication(filtered, Environment.TickCount64 + LookupKeepMs);
            result.SetResult(Json(200, filtered));
        }
        catch (Exception ex)
        {
            result.SetException(ex);
        }
        finally
        {
            // Done: a later caller starts its own (or reads the kept copy), and nothing is kept per server
            _applicationCalls.TryRemove(new KeyValuePair<ulong, TaskCompletionSource<RawRestResponse>>(guildId, result));
        }
    }

    private async Task<RawRestResponse> MyGuildsAsync(ulong guildId, CancellationToken ct, Action<int>? counted)
    {
        string id = guildId.ToString(CultureInfo.InvariantCulture);
        RawRestResponse guild = await LocalRestAsync(guildId, $"/guilds/{id}", ct, counted).ConfigureAwait(false);
        if (guild.StatusCode != 200) return Json(200, "[]"u8.ToArray());
        RawRestResponse me = await LocalRestAsync(guildId, "/users/@me", ct, counted).ConfigureAwait(false);
        using JsonDocument g = JsonDocument.Parse(guild.Body);
        string? botId = null;
        if (me.StatusCode == 200)
        {
            using JsonDocument user = JsonDocument.Parse(me.Body);
            botId = user.RootElement.TryGetProperty("id", out JsonElement uid) ? uid.GetString() : null;
        }
        RawRestResponse member = botId is null ? me : await LocalRestAsync(guildId, $"/guilds/{id}/members/{botId}", ct, counted).ConfigureAwait(false);
        string permissions = member.StatusCode == 200 && botId is not null ? BotPermissions(guildId, g.RootElement, member.Body, botId) : "0";
        return Json(200, HostPayload.Write(json =>
        {
            json.WriteStartArray();
            json.WriteStartObject();
            foreach (string field in (string[])["id", "name", "icon", "banner", "features", "approximate_member_count", "approximate_presence_count"])
            {
                if (g.RootElement.TryGetProperty(field, out JsonElement value)) { json.WritePropertyName(field); value.WriteTo(json); }
            }
            json.WriteBoolean("owner", botId is not null && g.RootElement.TryGetProperty("owner_id", out JsonElement owner) && owner.GetString() == botId);
            json.WriteString("permissions", permissions);
            json.WriteEndObject();
            json.WriteEndArray();
        }));
    }

    /// <summary>The bot's permissions in the server: @everyone's plus its roles'; all of them if it has Administrator.</summary>
    private static string BotPermissions(ulong guildId, JsonElement guild, byte[] memberJson, string botId)
    {
        using JsonDocument member = JsonDocument.Parse(memberJson);
        HashSet<string> roles = member.RootElement.TryGetProperty("roles", out JsonElement r) ? r.EnumerateArray().Select(static x => x.GetString() ?? "").ToHashSet() : [];
        string everyone = guildId.ToString(CultureInfo.InvariantCulture); // @everyone's role has the server's ID
        ulong total = 0;
        if (guild.TryGetProperty("roles", out JsonElement allRoles))
        {
            foreach (JsonElement role in allRoles.EnumerateArray())
            {
                string? roleId = role.TryGetProperty("id", out JsonElement rid) ? rid.GetString() : null;
                if (roleId is not null && (roleId == everyone || roles.Contains(roleId)) && role.TryGetProperty("permissions", out JsonElement p) && ulong.TryParse(p.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong bits))
                    total |= bits;
            }
        }
        const ulong administrator = 1UL << 3;
        if ((total & administrator) != 0 || (guild.TryGetProperty("owner_id", out JsonElement owner) && owner.GetString() == botId)) total = ulong.MaxValue >> 1;
        return total.ToString(CultureInfo.InvariantCulture);
    }

    private static Task WriteAsync(Web.WebServerRequest request, int status, byte[] body, string? contentType = "application/json")
        => request.RespondAsync(status, body, contentType);

    private static RawRestResponse Json(int status, byte[] body) => new() { StatusCode = status, Body = body, ContentType = "application/json" };

    private static byte[] ErrorJson(string message, int code)
        => HostPayload.Write(json => { json.WriteStartObject(); json.WriteString("message", message); json.WriteNumber("code", code); json.WriteEndObject(); });

    // ----- Lookups the guard uses: which server a channel, webhook, invite or interaction belongs to -----

    private ValueTask<ulong?> ChannelGuildAsync(ulong askingGuild, ulong channelId, CancellationToken ct)
        => LookupAsync(_channelGuilds, channelId, $"/channels/{channelId.ToString(CultureInfo.InvariantCulture)}", askingGuild, static root => ReadId(root, "guild_id"u8), ct);

    /// <summary>
    /// A webhook's server. With the webhook's token (a route that has one), GET /webhooks/{id}/{token}, which needs no
    /// permission in the server; without, GET /webhooks/{id}, which needs Manage Webhooks unless the bot made it. A lookup
    /// with a token that fails isn't kept, so a wrong token can't hide the webhook from callers with the right one.
    /// </summary>
    private ValueTask<ulong?> WebhookGuildAsync(ulong askingGuild, ulong webhookId, string? token, CancellationToken ct)
    {
        string route = $"/webhooks/{webhookId.ToString(CultureInfo.InvariantCulture)}";
        return token is null
            ? LookupAsync(_webhookGuilds, webhookId, route, askingGuild, static root => ReadId(root, "guild_id"u8), ct)
            : LookupAsync(_webhookGuilds, webhookId, route + "/" + token, askingGuild, static root => ReadId(root, "guild_id"u8), ct, keepFailures: false);
    }

    private ValueTask<ulong?> InviteGuildAsync(ulong askingGuild, string code, CancellationToken ct)
        => LookupAsync(_inviteGuilds, code, $"/invites/{Uri.EscapeDataString(code)}", askingGuild,
            static root => root.TryGetProperty("guild"u8, out JsonElement g) && g.ValueKind == JsonValueKind.Object ? ReadId(g, "id"u8) : null, ct);

    /// <summary>
    /// Which server something belongs to, kept for a while. The call is counted for the server that asked, and that
    /// server's callers asking for the same thing at once share one call. <paramref name="keepFailures"/> false keeps
    /// only a found server.
    /// </summary>
    private async ValueTask<ulong?> LookupAsync<TKey>(ConcurrentDictionary<TKey, (ulong? Guild, long Expires)> cache, TKey key, string route, ulong askingGuild,
        Func<JsonElement, ulong?> read, CancellationToken ct, bool keepFailures = true) where TKey : notnull
    {
        if (cache.TryGetValue(key, out (ulong? Guild, long Expires) known) && known.Expires > Environment.TickCount64 && (keepFailures || known.Guild is not null)) return known.Guild;
        TaskCompletionSource<ulong?> mine = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ulong?> shared = _lookupsInFlight.GetOrAdd((askingGuild, route), mine.Task);
        if (shared == mine.Task) _ = RunLookupAsync(mine, cache, key, route, askingGuild, read, keepFailures);
        return await shared.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task RunLookupAsync<TKey>(TaskCompletionSource<ulong?> result, ConcurrentDictionary<TKey, (ulong? Guild, long Expires)> cache, TKey key, string route,
        ulong askingGuild, Func<JsonElement, ulong?> read, bool keepFailures) where TKey : notnull
    {
        _ = Observed(result.Task);
        try
        {
            RawRestResponse reply = await _backend.RestAsync(askingGuild, HttpMethod.Get, route, default, null, null, _stoppingToken).ConfigureAwait(false);
            CountRefused(askingGuild, reply.StatusCode);
            ulong? guild = null;
            if (reply.StatusCode == 200)
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(reply.Body);
                    guild = doc.RootElement.ValueKind == JsonValueKind.Object ? read(doc.RootElement) : null;
                }
                catch (JsonException)
                {
                    // Not known: the call is refused
                }
            }
            // A failed lookup isn't kept long, so a passing error doesn't lock a client out
            if (guild is not null || keepFailures)
                cache[key] = (guild, Environment.TickCount64 + (reply.StatusCode is 200 or 404 ? LookupKeepMs : 5_000));
            result.SetResult(guild);
        }
        catch (Exception ex)
        {
            result.SetException(ex);
        }
        finally
        {
            _lookupsInFlight.TryRemove(new KeyValuePair<(ulong, string), Task<ulong?>>((askingGuild, route), result.Task));
        }
    }

    /// <summary>Marks a shared task's failure as seen, for when every caller stopped waiting before it ended.</summary>
    private static Task<T> Observed<T>(Task<T> task)
    {
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private ulong? InteractionGuild(string token)
        => _interactions.TryGetValue(token, out (ulong Guild, long Expires) known) && known.Expires > Environment.TickCount64 ? known.Guild : null;

    private static ulong? ReadId(JsonElement obj, ReadOnlySpan<byte> property)
        => JsonIds.Read(obj, property) is var id and not 0 ? id : null;

    // ----- Events -----

    /// <summary>The server an event belongs to, or null for events that aren't about one server (DMs, READY).</summary>
    internal static ulong? GuildOf(string name, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return null;
        if (ReadId(data, "guild_id"u8) is { } guild) return guild;
        return name is "GUILD_CREATE" or "GUILD_UPDATE" or "GUILD_DELETE" ? ReadId(data, "id"u8) : null;
    }

    /// <summary>
    /// Called for every dispatch on a connection's receive loop, so it only copies the event for the client of its
    /// server, and returns at once when the server has none.
    /// </summary>
    internal void OnDispatch(string name, JsonElement data)
    {
        if (GuildOf(name, data) is not { } guildId) return;
        bool hasClient = _byGuild.TryGetValue(guildId, out HostedClient? client);
        bool hasScope = _scopes.TryGetValue(guildId, out HostedServer? scope);
        // A removed client's reply may arrive while the server has no client
        if (!hasClient) RememberReply(guildId, name, data);
        if (!hasClient && !hasScope) return;
        if (hasClient && name == "INTERACTION_CREATE")
        {
            // Decided once, here, and kept by ID so the bot's own handling (which runs after this) gets the same answer.
            // The bot's own commands and buttons in this server are answered by the bot, never passed to the client
            bool toClient = IsClientInteraction(guildId, data);
            if (JsonIds.Read(data, "id"u8) is var interactionId and not 0)
                _routed[interactionId] = (toClient, Environment.TickCount64 + RoutedKeepMs);
            if (!toClient) client = null;
        }
        // The bot's own voice credentials go to the client only while it holds the voice connection in its server
        if (client is not null && !_clientVoice.ContainsKey(guildId) && IsBotVoiceCredential(name, data)) client = null;
        if (client is null && !hasScope) return;

        // An interaction's token lets the client reply to it, so only those passed to the client are kept
        if (client is not null || name != "INTERACTION_CREATE") Remember(guildId, name, data);
        if (client is { Removed: true } && name == "INTERACTION_CREATE" && data.TryGetProperty("token"u8, out JsonElement token) && token.ValueKind == JsonValueKind.String)
            _interactions.TryRemove(token.GetString()!, out _); // removed meanwhile: RemoveClient may have cleared the server before this was kept
        if (client is not null) RememberForClients(guildId, name, data);
        // The event's bytes as received: each session copies them once, into the payload it sends and keeps
        ReadOnlySpan<byte> bytes = JsonMarshal.GetRawUtf8Value(data);
        // A server's GUILD_CREATE (after the bot's shard logs in again) lists voice states, the bot's own with its
        // voice session ID among them: that is the bot's voice credential, which the client gets only while it
        // holds the voice connection
        byte[]? withoutBotVoice = client is not null && name == "GUILD_CREATE" && !_clientVoice.ContainsKey(guildId)
            ? WithoutBotVoiceState(data) : null;
        // Store application and a starting session's queueing are one step: a login building the store holds this
        // lock, so no event can slip between the store and the events held for that login.
        if (Options.CacheGuildData && hasClient)
        {
            lock (StoreLock(guildId))
            {
                TrackStoreEvent(guildId, name, data);
                if (client is not null) DispatchToSessions(client, name, bytes, withoutBotVoice);
            }
        }
        else if (client is not null)
        {
            DispatchToSessions(client, name, bytes, withoutBotVoice);
        }
        scope?.Enqueue(name, bytes);
    }

    /// <summary>Sends an event's bytes (or the version without the bot's voice state) to every session of a client.</summary>
    private static void DispatchToSessions(HostedClient client, string name, ReadOnlySpan<byte> bytes, byte[]? withoutBotVoice)
    {
        ReadOnlySpan<byte> forClient = withoutBotVoice is not null ? withoutBotVoice.AsSpan() : bytes;
        foreach (HostSession session in client.Sessions.Values) session.Dispatch(name, forClient);
    }

    /// <summary>
    /// A copy of a GUILD_CREATE without the bot's own entry in voice_states (every entry while the bot's user ID isn't
    /// known yet, as <see cref="IsBotVoiceCredential"/> does), or null when there is nothing to take out.
    /// </summary>
    private byte[]? WithoutBotVoiceState(JsonElement data)
    {
        if (!data.TryGetProperty("voice_states"u8, out JsonElement states) || states.ValueKind != JsonValueKind.Array) return null;
        ulong bot = Volatile.Read(ref _botUserId);
        bool IsBots(JsonElement state) => bot == 0 || JsonIds.Read(state, "user_id"u8) == bot;
        bool any = false;
        foreach (JsonElement state in states.EnumerateArray())
        {
            if (IsBots(state)) { any = true; break; }
        }
        if (!any) return null;
        return HostPayload.Write(json =>
        {
            json.WriteStartObject();
            foreach (JsonProperty property in data.EnumerateObject())
            {
                if (!property.NameEquals("voice_states"u8))
                {
                    property.WriteTo(json);
                    continue;
                }
                json.WriteStartArray("voice_states");
                foreach (JsonElement state in property.Value.EnumerateArray())
                {
                    if (!IsBots(state)) state.WriteTo(json);
                }
                json.WriteEndArray();
            }
            json.WriteEndObject();
        });
    }

    /// <summary>How long a click's routing decision is kept for the bot's own handling to read.</summary>
    private const long RoutedKeepMs = 60_000;

    /// <summary>
    /// VOICE_SERVER_UPDATE (always the bot's: its voice token and endpoint), and a VOICE_STATE_UPDATE of the bot's own
    /// user (its voice session ID). Together they let whoever has them take over the bot's voice connection. While the
    /// bot's user ID isn't known yet, every VOICE_STATE_UPDATE counts as possibly the bot's.
    /// </summary>
    private bool IsBotVoiceCredential(string name, JsonElement data)
    {
        if (name == "VOICE_SERVER_UPDATE") return true;
        if (name != "VOICE_STATE_UPDATE") return false;
        ulong bot = Volatile.Read(ref _botUserId);
        return bot == 0 || JsonIds.Read(data, "user_id"u8) == bot;
    }

    /// <summary>
    /// What the host records about a hosted server's clients from the events it passes to them: the interactions (so
    /// clicks on their replies go to the client), the messages that answer a client's interaction, and whether a
    /// client's voice connection ended.
    /// </summary>
    private void RememberForClients(ulong guildId, string name, JsonElement data)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        switch (name)
        {
            case "INTERACTION_CREATE":
                if (JsonIds.Read(data, "id"u8) is var interaction and not 0) Components(guildId).AddInteraction(interaction, nowMs);
                break;
            case "MESSAGE_CREATE" or "MESSAGE_UPDATE":
                RememberReply(guildId, name, data);
                break;
            case "VOICE_STATE_UPDATE":
                // The bot left voice (or was moved out): the client no longer holds the connection
                if (JsonIds.Read(data, "user_id"u8) == Volatile.Read(ref _botUserId) && data.TryGetProperty("channel_id"u8, out JsonElement channel)
                    && channel.ValueKind == JsonValueKind.Null)
                    _clientVoice.TryRemove(guildId, out _);
                break;
        }
    }

    /// <summary>
    /// Records a message that replies to a client's interaction (sent without with_response, so its ID wasn't in the REST
    /// reply). Nothing for any other event or message.
    /// </summary>
    private void RememberReply(ulong guildId, string name, JsonElement data)
    {
        if (name is not ("MESSAGE_CREATE" or "MESSAGE_UPDATE") || !_components.TryGetValue(guildId, out HostComponentRecord? record)) return;
        if (AnsweredInteraction(data) is var answered and not 0 && ReadId(data, "id"u8) is { } message)
            record.AddReply(answered, message, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>The interaction a message answers: interaction_metadata.id, or the older interaction.id; 0 when none.</summary>
    private static ulong AnsweredInteraction(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object) return 0;
        ulong id = message.TryGetProperty("interaction_metadata"u8, out JsonElement metadata) ? JsonIds.Read(metadata, "id"u8) : 0;
        return id != 0 ? id : message.TryGetProperty("interaction"u8, out JsonElement older) ? JsonIds.Read(older, "id"u8) : 0;
    }

    /// <summary>Keeps what the guard needs: the server's channels and threads, and its interactions' tokens.</summary>
    private void Remember(ulong guildId, string name, JsonElement data)
    {
        long keep = Environment.TickCount64 + LookupKeepMs * 12;
        switch (name)
        {
            case "INTERACTION_CREATE":
                if (data.TryGetProperty("token", out JsonElement token) && token.ValueKind == JsonValueKind.String)
                    _interactions[token.GetString()!] = (guildId, Environment.TickCount64 + (long)InteractionLifetime.TotalMilliseconds);
                break;
            case "CHANNEL_CREATE" or "CHANNEL_UPDATE" or "THREAD_CREATE" or "THREAD_UPDATE":
                if (ReadId(data, "id"u8) is { } channel) _channelGuilds[channel] = (guildId, keep);
                break;
            case "CHANNEL_DELETE" or "THREAD_DELETE":
                if (ReadId(data, "id"u8) is { } gone) _channelGuilds.TryRemove(gone, out _);
                break;
            case "GUILD_CREATE":
                foreach (string list in (string[])["channels", "threads"])
                {
                    if (!data.TryGetProperty(list, out JsonElement items) || items.ValueKind != JsonValueKind.Array) continue;
                    foreach (JsonElement item in items.EnumerateArray())
                    {
                        if (ReadId(item, "id"u8) is { } id) _channelGuilds[id] = (guildId, keep);
                    }
                }
                break;
        }
    }

    // ----- Sessions -----

    /// <summary>
    /// A new session for a client that is logging in, or null if the client was removed meanwhile. It collects its
    /// server's events until <see cref="SendReadyAsync"/> starts it.
    /// </summary>
    internal HostSession? NewSession(HostedClient client, int memberCodec = 0)
    {
        HostSession session = new(client, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), Options.ResumeBufferBytes, Options.MaxWaitingBytes, memberCodec);
        _sessions[session.Id] = session;
        client.Sessions[session.Id] = session;
        if (client.Removed) // removed while it logged in: RemoveClient may have missed this session
        {
            EndSession(session);
            return null;
        }
        // At most MaxSessionsPerClient each: a new login ends the client's oldest session, connected or not, so one
        // client can't pile up sessions (each copies its server's events)
        while (client.Sessions.Count > MaxSessionsPerClient)
        {
            HostSession? oldest = null;
            foreach (HostSession other in client.Sessions.Values)
            {
                if (other != session && (oldest is null || other.CreatedAt < oldest.CreatedAt)) oldest = other;
            }
            if (oldest is null) break;
            _logger.Log(LogLevel.Debug, $"Ended the oldest session of {client.Name}: it has more than {MaxSessionsPerClient}.");
            EndSession(oldest, (WebSocketCloseStatus)4009, "Session timed out");
        }
        return session;
    }

    internal void EndSession(HostSession session) => EndSession(session, WebSocketCloseStatus.NormalClosure, "Session ended");

    private void EndSession(HostSession session, WebSocketCloseStatus status, string reason)
    {
        session.End(status, reason);
        session.Client.Sessions.TryRemove(session.Id, out _);
        _sessions.TryRemove(session.Id, out _);
    }

    internal HostSession? FindSession(string clientKey, string sessionId)
    {
        HostedClient? client = FindClient(clientKey);
        return client is not null && client.Sessions.TryGetValue(sessionId, out HostSession? session) ? session : null;
    }

    internal void OnSessionAttached(HostSession session) => Raise(ClientConnected, new HostedClientEvent { Name = session.Client.Name, GuildId = session.Client.GuildId });

    internal void OnSessionDetached(HostSession session) => Raise(ClientDisconnected, new HostedClientEvent { Name = session.Client.Name, GuildId = session.Client.GuildId, Reason = "Connection closed" });

    private void Raise(EventHandler<HostedClientEvent>? handlers, HostedClientEvent e)
    {
        if (handlers is null) return;
        foreach (EventHandler<HostedClientEvent> handler in handlers.GetInvocationList().Cast<EventHandler<HostedClientEvent>>())
        {
            try { handler(this, e); }
            catch (Exception ex) { _logger.Log(LogLevel.Error, $"A hosting event handler failed: {ex.Message}", ex); }
        }
    }

    /// <summary>
    /// Logs a session in: READY with the client's one server, then that server's GUILD_CREATE, built from REST so it is
    /// current, with the bot's own member, then the server's events that came meanwhile. If the bot can't read the
    /// server, the client sees it as unavailable. False if the session ended meanwhile.
    /// </summary>
    internal async Task<bool> SendReadyAsync(HostSession session, HostConnection connection, CancellationToken ct)
    {
        ulong guildId = session.Client.GuildId;
        string id = guildId.ToString(CultureInfo.InvariantCulture);
        RawRestResponse me = await _backend.RestAsync(guildId, HttpMethod.Get, "/users/@me", default, null, null, ct).ConfigureAwait(false);
        if (me.StatusCode != 200) throw new InvalidOperationException($"The host couldn't read the bot's user ({me.StatusCode}).");
        using JsonDocument user = JsonDocument.Parse(me.Body);
        string botId = user.RootElement.GetProperty("id").GetString()!;
        if (ulong.TryParse(botId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong botUser)) Volatile.Write(ref _botUserId, botUser);

        byte[] ready = HostPayload.Write(json =>
        {
            json.WriteStartObject();
            json.WriteNumber("v", 10);
            json.WritePropertyName("user");
            user.RootElement.WriteTo(json);
            json.WriteStartArray("guilds");
            json.WriteStartObject();
            json.WriteString("id", id);
            json.WriteBoolean("unavailable", true);
            json.WriteEndObject();
            json.WriteEndArray();
            // Discord sends these to bots too, empty; some libraries (Discord.Net) read them without checking
            foreach (string empty in (string[])["private_channels", "relationships", "presences", "guild_join_requests"])
            {
                json.WriteStartArray(empty);
                json.WriteEndArray();
            }
            json.WriteString("session_id", session.Id);
            json.WriteString("resume_gateway_url", GatewayAddress);
            json.WriteStartArray("shard");
            json.WriteNumberValue(0);
            json.WriteNumberValue(1);
            json.WriteEndArray();
            json.WriteStartObject("application");
            json.WriteString("id", _applicationId);
            json.WriteNumber("flags", 0);
            json.WriteEndObject();
            json.WriteEndObject();
        });

        byte[]? guildCreate = null;
        if (Options.CacheGuildData && _guildStores.TryGetValue(guildId, out HostedGuildStore? store))
            guildCreate = await BuildGuildCreateFromStoreAsync(store, guildId, botId, ct).ConfigureAwait(false);
        if (guildCreate is not null)
            Interlocked.Increment(ref CacheCountersFor(guildId).LoginStoreHits);
        else
        {
            guildCreate = await BuildGuildCreateAsync(guildId, botId, ct).ConfigureAwait(false);
            Interlocked.Increment(ref CacheCountersFor(guildId).LoginRestBuilds);
            if (Options.CacheGuildData && guildCreate is not null)
            {
                using JsonDocument built = JsonDocument.Parse(guildCreate);
                lock (StoreLock(guildId))
                {
                    HostedGuildStore created = _guildStores.GetOrAdd(guildId, static id => new HostedGuildStore(id));
                    // A GUILD_CREATE that arrived while this login was built is newer than the REST snapshot: keep it
                    created.BuildIfEmpty(built.RootElement);
                    // Events that arrived before the store existed wait in the session's starting queue: apply them now
                    ReplayStartingEvents(session, guildId);
                    if (!_byGuild.ContainsKey(guildId))
                        _guildStores.TryRemove(new KeyValuePair<ulong, HostedGuildStore>(guildId, created));
                }
            }
        }
        if (guildCreate is not null)
        {
            using JsonDocument doc = JsonDocument.Parse(guildCreate);
            Remember(guildId, "GUILD_CREATE", doc.RootElement);
        }
        return session.Start(connection, ready, guildCreate);
    }

    private async Task<byte[]?> BuildGuildCreateAsync(ulong guildId, string botId, CancellationToken ct)
    {
        string id = guildId.ToString(CultureInfo.InvariantCulture);
        RawRestResponse guild = await _backend.RestAsync(guildId, HttpMethod.Get, $"/guilds/{id}?with_counts=true", default, null, null, ct).ConfigureAwait(false);
        if (guild.StatusCode != 200) return null;
        RawRestResponse channels = await _backend.RestAsync(guildId, HttpMethod.Get, $"/guilds/{id}/channels", default, null, null, ct).ConfigureAwait(false);
        RawRestResponse threads = await _backend.RestAsync(guildId, HttpMethod.Get, $"/guilds/{id}/threads/active", default, null, null, ct).ConfigureAwait(false);
        RawRestResponse member = await _backend.RestAsync(guildId, HttpMethod.Get, $"/guilds/{id}/members/{botId}", default, null, null, ct).ConfigureAwait(false);

        using JsonDocument g = JsonDocument.Parse(guild.Body);
        using JsonDocument? c = channels.StatusCode == 200 ? JsonDocument.Parse(channels.Body) : null;
        using JsonDocument? t = threads.StatusCode == 200 ? JsonDocument.Parse(threads.Body) : null;
        using JsonDocument? m = member.StatusCode == 200 ? JsonDocument.Parse(member.Body) : null;
        return HostPayload.Write(json =>
        {
            json.WriteStartObject();
            foreach (JsonProperty property in g.RootElement.EnumerateObject())
            {
                if (property.Name is "approximate_member_count" or "approximate_presence_count") continue;
                property.WriteTo(json);
            }
            if (g.RootElement.TryGetProperty("approximate_member_count", out JsonElement count))
            {
                json.WritePropertyName("member_count");
                count.WriteTo(json);
                // Only the bot's member is in this build: the roster is complete only when that read succeeded and the
                // bot is the server's only member
                json.WriteBoolean("large", m is null || !count.TryGetInt32(out int n) || n != 1);
            }
            else
            {
                json.WriteBoolean("large", true); // the size is unknown, so the client must ask for the roster
            }
            json.WriteBoolean("unavailable", false);
            if (m is not null && m.RootElement.TryGetProperty("joined_at", out JsonElement joined)) { json.WritePropertyName("joined_at"); joined.WriteTo(json); }
            json.WritePropertyName("channels");
            if (c is not null) c.RootElement.WriteTo(json); else { json.WriteStartArray(); json.WriteEndArray(); }
            json.WritePropertyName("threads");
            if (t is not null && t.RootElement.TryGetProperty("threads", out JsonElement active)) active.WriteTo(json); else { json.WriteStartArray(); json.WriteEndArray(); }
            json.WriteStartArray("members");
            m?.RootElement.WriteTo(json);
            json.WriteEndArray();
            foreach (string empty in (string[])["voice_states", "presences", "stage_instances", "guild_scheduled_events", "soundboard_sounds"])
            {
                json.WriteStartArray(empty);
                json.WriteEndArray();
            }
            json.WriteEndObject();
        });
    }

    /// <summary>
    /// Passes on a client's voice state (op 4), member request (op 8) or soundboard request (op 31), only for its own
    /// server, on the connection that owns the server. Anything aimed elsewhere is dropped. The shard's send budget
    /// goes to the bot's own sends first, then to the servers in turn. A request that can't get a place in it within
    /// 30 seconds, or finds its server's queue full, is dropped, so the client's connection keeps going. A request that
    /// would be over Discord's 4096 bytes once written for the shard is never sent (Discord would close the shard's
    /// connection for it): it is dropped and <paramref name="connection"/>, the client's, is closed with 4002 instead.
    /// A member request's <c>nonce</c> that starts with the library's own prefix (<see cref="LibraryNoncePrefix"/>) is removed before
    /// the request goes out, since the bot tells its own requests' answers apart by it.
    /// </summary>
    internal async Task ForwardGatewayRequestAsync(HostSession session, int opcode, JsonElement data, CancellationToken ct, HostConnection? connection = null)
    {
        // A removed client's connection is closing: nothing more of it goes out
        if (session.Client.Removed) return;
        ulong guildId = session.Client.GuildId;
        string id = guildId.ToString(CultureInfo.InvariantCulture);
        if (opcode == 8) Interlocked.Increment(ref CacheCountersFor(guildId).Op8Requests);
        string field = opcode == 31 ? "guild_ids" : "guild_id";
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(field, out JsonElement target)) return;
        // The server's ID as a string, as Discord documents it, or as a number, as some libraries send it
        bool own = target.ValueKind switch
        {
            JsonValueKind.String or JsonValueKind.Number => opcode != 31 && HostRouteGuard.TryIdValue(target, out ulong named) && named == guildId,
            JsonValueKind.Array => target.GetArrayLength() == 1 && HostRouteGuard.TryIdValue(target[0], out ulong first) && first == guildId,
            _ => false,
        };
        if (!own)
        {
            _logger.Log(LogLevel.Debug, $"Dropped a gateway request (op {opcode}) from {session.Client.Name} for another server.");
            return;
        }

        // Everything up to the first await below runs before the caller goes on, so data is read while it is valid.
        // That includes reading the member request: its answer can await a store read, after which the caller's JSON
        // is gone, so nothing of data may be read below that point.
        byte[] payload;
        bool droppedNonce = false;
        bool fromStore = false;
        string? nonce = null;
        try
        {
            if (opcode == 8 && Options.CacheGuildData && IsWholeServerMemberRequest(data))
            {
                fromStore = true;
                nonce = NonceOf(data);
            }
            payload = HostPayload.Write(json =>
            {
                json.WriteStartObject();
                foreach (JsonProperty property in data.EnumerateObject())
                {
                    if (opcode == 8 && property.NameEquals("nonce"u8) && property.Value.ValueKind == JsonValueKind.String
                        && property.Value.GetString()?.StartsWith(LibraryNoncePrefix, StringComparison.Ordinal) is true)
                    {
                        // The bot's own member requests are told apart by a nonce with this prefix (see DiscordBot.MemberRequestNonce), so a client's can't carry one
                        droppedNonce = true;
                    }
                    else if (!property.NameEquals(field)) property.WriteTo(json);
                    else if (opcode == 31) { json.WriteStartArray(field); json.WriteStringValue(id); json.WriteEndArray(); }
                    else json.WriteString(field, id);
                }
                json.WriteEndObject();
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // Text that isn't valid UTF-8 (parsing lets it through, writing it again doesn't), or half of a surrogate pair
            _logger.Log(LogLevel.Debug, $"Dropped a gateway request (op {opcode}) from {session.Client.Name}: it isn't valid JSON text.");
            connection?.Close((WebSocketCloseStatus)4002, "Decode error");
            return;
        }
        if (droppedNonce) _logger.Log(LogLevel.Debug, $"Dropped the nonce of a gateway request (op {opcode}) from {session.Client.Name}: it starts with the library's own prefix.");
        // Written again it may be longer than the client sent (escapes): checked as the shard would send it, {"op":N,"d":...}
        if (GatewayFrameBytes(opcode, payload.Length) > MaxClientGatewayRequestBytes)
        {
            _logger.Log(LogLevel.Debug, $"Dropped a gateway request (op {opcode}) from {session.Client.Name}: it is over {MaxClientGatewayRequestBytes} bytes.");
            connection?.Close((WebSocketCloseStatus)4002, "Payload too large");
            return;
        }

        // A client's whole-server member request is answered from the store the host keeps, without the shard. Its
        // answer awaits a read; no data of the request is read after this point (see above).
        if (fromStore && await AnswerMemberRequestAsync(session, guildId, nonce).ConfigureAwait(false))
        {
            Interlocked.Increment(ref CacheCountersFor(guildId).Op8StoreAnswers);
            return;
        }
        if (opcode == 8) Interlocked.Increment(ref CacheCountersFor(guildId).Op8Forwarded);

        // A client joining voice holds the bot's voice connection in its server, so it gets the bot's voice credentials
        // (VOICE_SERVER_UPDATE, the bot's VOICE_STATE_UPDATE) until it leaves; see OnDispatch. Marked before the send, so
        // Discord's answer to it can't arrive first, and put back as it was if the send fails
        bool heldVoice = false, joining = false;
        if (opcode == 4)
        {
            heldVoice = _clientVoice.ContainsKey(guildId);
            // A channel ID (string or number) joins; null or none leaves
            joining = data.TryGetProperty("channel_id"u8, out JsonElement channel) && channel.ValueKind is JsonValueKind.String or JsonValueKind.Number;
            if (joining) _clientVoice[guildId] = 0;
            else _clientVoice.TryRemove(guildId, out _);
        }
        bool sent = false;
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(GatewayRequestWait);
        try
        {
            await _backend.GatewayAsync(guildId, opcode, payload, wait.Token).ConfigureAwait(false);
            sent = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.Log(LogLevel.Warning, $"Dropped a gateway request (op {opcode}) from {session.Client.Name}: the shard's send budget stayed full.");
        }
        catch (GatewaySendDroppedException ex)
        {
            _logger.Log(LogLevel.Debug, $"Dropped a gateway request (op {opcode}) from {session.Client.Name}: {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            // The shard refused the message itself (too large, say): the client's request is refused, as the size check above does
            _logger.Log(LogLevel.Debug, $"Dropped a gateway request (op {opcode}) from {session.Client.Name}: {ex.Message}");
            connection?.Close((WebSocketCloseStatus)4002, "Payload too large");
        }
        catch (Exception ex) when (ex is InvalidOperationException or WebSocketException)
        {
            _logger.Log(LogLevel.Warning, $"Couldn't pass on a gateway request from {session.Client.Name}: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            // The client's connection closed while its request waited
        }
        catch (Exception ex)
        {
            // Nothing awaits this (the client's receive loop goes on), so every failure ends here
            _logger.Log(LogLevel.Error, $"Passing on a gateway request from {session.Client.Name} failed: {ex.Message}", ex);
        }
        finally
        {
            // A voice state that didn't go out changed nothing: the client holds the voice connection only if it did before
            if (opcode == 4 && !sent)
            {
                if (heldVoice) _clientVoice[guildId] = 0;
                else _clientVoice.TryRemove(guildId, out _);
            }
            // Removed while this waited: RemoveClient cleared the server's voice hold, which this must not set again, so a
            // client added to the server later doesn't get the bot's voice credentials it never asked for
            if (opcode == 4 && session.Client.Removed) _clientVoice.TryRemove(guildId, out _);
        }
    }

    /// <summary>
    /// True for the member request that asks for every member of a server: the library's own load sends
    /// <c>query: ""</c>, <c>limit: 0</c> and a nonce, and most libraries send the same. A query, named users or
    /// presences ask for something the roster isn't: those are passed on.
    /// </summary>
    private static bool IsWholeServerMemberRequest(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return false;
        if (data.TryGetProperty("query"u8, out JsonElement query) && query.ValueKind != JsonValueKind.Null
            && (query.ValueKind != JsonValueKind.String || query.GetString()!.Length > 0)) return false;
        if (data.TryGetProperty("limit"u8, out JsonElement limit) && limit.ValueKind != JsonValueKind.Null
            && (limit.ValueKind != JsonValueKind.Number || !limit.TryGetInt32(out int count) || count != 0)) return false;
        if (data.TryGetProperty("user_ids"u8, out JsonElement users) && users.ValueKind != JsonValueKind.Null) return false;
        if (data.TryGetProperty("presences"u8, out JsonElement presences)
            && presences.ValueKind is not (JsonValueKind.Null or JsonValueKind.False)) return false;
        return true;
    }

    /// <summary>The nonce the client put on its request, which Discord (and so the host) repeats in every chunk.</summary>
    private static string? NonceOf(JsonElement data)
    {
        if (!data.TryGetProperty("nonce"u8, out JsonElement nonce) || nonce.ValueKind != JsonValueKind.String) return null;
        string? text = nonce.GetString();
        // Discord allows 32 characters and ignores a longer nonce, so its chunks carry none either
        return text is { Length: <= 32 } ? text : null;
    }

    /// <summary>
    /// Answers a client's whole-server member request from the store the host keeps, as the chunks Discord would send,
    /// and says whether it did. False passes the request on: there is no store, or no member read could be made (the bot
    /// lacks the Server Members intent, Discord refused, or the reply wasn't a page), which is what a bot in the same
    /// position does today.
    /// </summary>
    private async Task<bool> AnswerMemberRequestAsync(HostSession session, ulong guildId, string? nonce)
    {
        if (!_guildStores.TryGetValue(guildId, out HostedGuildStore? store)) return false;
        if (!store.MembersComplete)
        {
            // A read that just failed isn't restarted for every client request: the request is passed on meanwhile
            if (_memberReadRetry.TryGetValue(guildId, out long retryAt) && Environment.TickCount64 < retryAt) return false;
            try
            {
                if (!await EnsureMembersAsync(guildId, store).ConfigureAwait(false))
                {
                    _memberReadRetry[guildId] = Environment.TickCount64 + MemberReadRetryMs;
                    return false;
                }
                _memberReadRetry.TryRemove(guildId, out _);
            }
            catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
            {
                return true; // the host is stopping: nothing is sent, and nothing is passed on either
            }
            catch (Exception ex)
            {
                _memberReadRetry[guildId] = Environment.TickCount64 + MemberReadRetryMs;
                _logger.Log(LogLevel.Warning, $"Reading the members of server {guildId} to answer {session.Client.Name} failed: {ex.Message}");
                return false;
            }
        }

        // Build the answer from a snapshot and stream it: holding the store gate while serializing a large roster, or
        // holding the whole answer before sending it, would stall the bot or memory for a slow client. Member events
        // for this session are held by HostSession until the answer ends, so an older chunk can't follow a newer event.
        if (!session.TryBeginMemberAnswer()) return false;
        try
        {
            HostConnection? answerConnection = session.AnswerConnection;
            if (answerConnection is null) return false;
            if (!store.TrySnapshotMembers(out MemberBlock[] blocks, out _)) return false;
            bool binary = session.MemberCodec == ColumnarJson.MemberCodecColumnar;
            if (binary)
            {
                if (EstimateMemberAnswerBytes(blocks) + HostSession.MaxDeferredAnswerBytes > answerConnection.AnswerRoom)
                    return false; // over the answer budget: Discord's own chunks go out on the shard instead

                // One binary message per stored block, unchanged: the client decodes the block as it is
                if (blocks.Length == 0)
                    return session.DispatchAnswerBinary(answerConnection, guildId, 0, 1, 0, nonce, ColumnarJson.Encode(new ColumnTable()));
                for (int index = 0; index < blocks.Length; index++)
                {
                    if (!session.IsAnswerConnection(answerConnection)) return false;
                    MemberBlock block = blocks[index];
                    if (!session.DispatchAnswerBinary(answerConnection, guildId, index, blocks.Length, block.Count, nonce, block.Payload))
                        return false;
                }
                return true;
            }

            return StreamJsonMemberAnswer(session, answerConnection, guildId, blocks, nonce);
        }
        finally
        {
            session.EndMemberAnswer();
        }
    }

    /// <summary>An upper bound of a binary answer's frame bytes, so a huge roster is passed on before any frame is queued.</summary>
    private static long EstimateMemberAnswerBytes(MemberBlock[] blocks)
    {
        long stored = 0;
        foreach (MemberBlock block in blocks) stored += block.Payload.Length;
        // Each frame adds a 31-byte header and up to a 128-byte nonce; 256 is a safe bound.
        return stored + blocks.Length * 256L;
    }

    /// <summary>
    /// Validates and counts, then streams, a snapshot as JSON member chunks. The count pass builds every chunk once
    /// and throws it away, so an answer over the budget is passed on without sending a partial answer; the stream then
    /// decodes one block at a time and holds only one chunk's members. Member events wait behind the answer.
    /// </summary>
    private static bool StreamJsonMemberAnswer(HostSession session, HostConnection connection, ulong guildId, MemberBlock[] blocks, string? nonce)
    {
        string id = guildId.ToString(CultureInfo.InvariantCulture);
        int total = blocks.Sum(block => block.Count);
        int chunkCount = Math.Max(1, (total + MemberChunkMembers - 1) / MemberChunkMembers);

        // Exact count/validation pass: no chunk is sent until the whole answer is known to fit.
        long answerBytes = 0;
        int index = 0;
        List<byte[]> chunk = new(MemberChunkMembers);
        foreach (MemberBlock block in blocks)
        {
            if (!ColumnarJson.TryDecode(block.Payload, out ColumnTable? table)) return false;
            for (int row = 0; row < table.RowCount; row++)
            {
                chunk.Add(HostPayload.Write(json => ColumnarJson.WriteObject(json, table, row)));
                if (chunk.Count < MemberChunkMembers) continue;
                answerBytes += MemberChunkPayload(id, chunk, index, chunkCount, nonce).Length + MemberChunkFrameOverhead;
                index++;
                chunk.Clear();
            }
        }
        if (chunk.Count > 0 || index == 0)
            answerBytes += MemberChunkPayload(id, chunk, index, chunkCount, nonce).Length + MemberChunkFrameOverhead;
        if (answerBytes + HostSession.MaxDeferredAnswerBytes > connection.AnswerRoom) return false;
        if (!session.IsAnswerConnection(connection)) return false; // disconnected or replaced while counting

        // Send pass: one decoded block and one chunk's members at a time.
        index = 0;
        chunk.Clear();
        foreach (MemberBlock block in blocks)
        {
            if (!session.IsAnswerConnection(connection)) return false;
            if (!ColumnarJson.TryDecode(block.Payload, out ColumnTable? table)) return false; // validated above
            for (int row = 0; row < table.RowCount; row++)
            {
                chunk.Add(HostPayload.Write(json => ColumnarJson.WriteObject(json, table, row)));
                if (chunk.Count < MemberChunkMembers) continue;
                if (!session.DispatchAnswer(connection, "GUILD_MEMBERS_CHUNK", MemberChunkPayload(id, chunk, index, chunkCount, nonce)))
                    return false;
                index++;
                chunk.Clear();
            }
        }
        if (chunk.Count > 0 || index == 0)
        {
            if (!session.DispatchAnswer(connection, "GUILD_MEMBERS_CHUNK", MemberChunkPayload(id, chunk, index, chunkCount, nonce)))
                return false;
        }
        return true;
    }

    /// <summary>One GUILD_MEMBERS_CHUNK data object for a list of member JSON objects.</summary>
    private static byte[] MemberChunkPayload(string id, List<byte[]> members, int chunkIndex, int chunkCount, string? nonce)
        => HostPayload.Write(json =>
        {
            json.WriteStartObject();
            json.WriteString("guild_id", id);
            json.WriteStartArray("members");
            foreach (byte[] member in members) json.WriteRawValue(member);
            json.WriteEndArray();
            json.WriteNumber("chunk_index", chunkIndex);
            json.WriteNumber("chunk_count", chunkCount);
            // Discord repeats the request's nonce in every chunk; the client tells its own load's chunks apart by it
            if (nonce is not null) json.WriteString("nonce", nonce);
            json.WriteEndObject();
        });

    /// <summary>
    /// One full member read per server, shared by the sessions that ask meanwhile. It runs under the host's stopping
    /// token, so a client that disconnects can't cancel it for the others.
    /// </summary>
    private async Task<bool> EnsureMembersAsync(ulong guildId, HostedGuildStore store)
    {
        if (store.MembersComplete) return true;
        Lazy<Task<bool>> reading = _memberReads.GetOrAdd(guildId,
            _ => new Lazy<Task<bool>>(() => ReadMembersAsync(guildId, store), LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return await reading.Value.ConfigureAwait(false);
        }
        finally
        {
            _memberReads.TryRemove(new KeyValuePair<ulong, Lazy<Task<bool>>>(guildId, reading));
        }
    }

    /// <summary>
    /// Reads every member of a server, page by page, into its store. False when Discord refuses a page or sends
    /// something that isn't one; the blocks keep what they had and the request goes to Discord.
    /// </summary>
    private async Task<bool> ReadMembersAsync(ulong guildId, HostedGuildStore store)
    {
        if (!store.TryBeginMemberRead()) return store.MembersComplete;
        CacheCounters counters = CacheCountersFor(guildId);
        Interlocked.Increment(ref counters.MemberReadAttempts);
        string id = guildId.ToString(CultureInfo.InvariantCulture);
        string? after = null;
        bool complete = false;
        ulong previousPageLast = 0;
        try
        {
            for (int page = 0; page < MemberMaxPages; page++)
            {
                string route = $"/guilds/{id}/members?limit={MemberPageSize}" + (after is null ? string.Empty : $"&after={after}");
                RawRestResponse reply = await _backend.RestAsync(guildId, HttpMethod.Get, route, default, null, null, _stoppingToken).ConfigureAwait(false);
                if (reply.StatusCode != 200)
                {
                    WarnStore(guildId, reply.StatusCode);
                    store.FailMemberRead(); Interlocked.Increment(ref counters.MemberReadFailures);
                    return false;
                }
                using JsonDocument doc = JsonDocument.Parse(reply.Body);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    WarnStore(guildId, 0);
                    store.FailMemberRead(); Interlocked.Increment(ref counters.MemberReadFailures);
                    return false;
                }
                List<(ulong Id, byte[] Member)> pageMembers = new(MemberPageSize);
                ulong last = previousPageLast;
                foreach (JsonElement member in doc.RootElement.EnumerateArray())
                {
                    if (!member.TryGetProperty("user"u8, out JsonElement user)) continue;
                    ulong userId = JsonIds.Read(user, "id"u8);
                    if (userId == 0) continue;
                    if (userId <= last)
                    {
                        _logger.Log(LogLevel.Warning, $"Reading the members of server {guildId} stopped: a page was not sorted by user ID.");
                        store.FailMemberRead(); Interlocked.Increment(ref counters.MemberReadFailures);
                        return false;
                    }
                    pageMembers.Add((userId, JsonMarshal.GetRawUtf8Value(member).ToArray()));
                    last = userId;
                }
                if (pageMembers.Count > 0 && !store.AppendMemberReadPage(pageMembers))
                {
                    // A GUILD_CREATE rebuilt the store: the pages are older; the read's held events are applied by Fail
                    store.FailMemberRead(); Interlocked.Increment(ref counters.MemberReadFailures);
                    return false;
                }
                previousPageLast = last;
                // Discord's list ends at a page with fewer than the limit (an exactly full last page is followed by none)
                if (pageMembers.Count < MemberPageSize)
                {
                    complete = true;
                    break;
                }
                string cursor = last.ToString(CultureInfo.InvariantCulture);
                if (last == 0 || (after is not null && cursor == after))
                {
                    _logger.Log(LogLevel.Warning, $"Reading the members of server {guildId} stopped: a page didn't move on from the one before.");
                    store.FailMemberRead(); Interlocked.Increment(ref counters.MemberReadFailures);
                    return false;
                }
                after = cursor;
            }
        }
        catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
        {
            store.FailMemberRead(); Interlocked.Increment(ref counters.MemberReadFailures);
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            WarnStore(guildId, 0);
            store.FailMemberRead(); Interlocked.Increment(ref counters.MemberReadFailures);
            return false;
        }
        catch
        {
            // Any other failure (a timeout, a socket error) leaves the store able to try again later
            store.FailMemberRead(); Interlocked.Increment(ref counters.MemberReadFailures);
            throw;
        }
        if (!complete)
        {
            // Every page was full: the cap, not Discord's list, ended the read. Its members are only part of the server.
            _logger.Log(LogLevel.Warning, $"Reading the members of server {guildId} stopped: more than {MemberMaxPages * MemberPageSize} members.");
            store.FailMemberRead(); Interlocked.Increment(ref counters.MemberReadFailures);
            return false;
        }
        store.CompleteMemberReadPages();
        Volatile.Write(ref counters.LastMemberReadUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return store.MembersComplete;
    }

    /// <summary>The lock that orders store application with a login's store build for one server.</summary>
    private Lock StoreLock(ulong guildId) => _storeLocks[(int)(guildId % (ulong)_storeLocks.Length)];

    /// <summary>
    /// Builds the store from a raw bot's GUILD_CREATE for a served server, replaces it on a later GUILD_CREATE, and
    /// applies every other dispatch to its area. A GUILD_DELETE that isn't unavailable drops the store.
    /// </summary>
    private void TrackStoreEvent(ulong guildId, string name, JsonElement data)
    {
        CacheCounters counters = CacheCountersFor(guildId);
        Interlocked.Increment(ref counters.EventsApplied);
        Volatile.Write(ref counters.LastEventUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (name == "GUILD_DELETE")
        {
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("unavailable"u8, out JsonElement unavailable)
                && unavailable.ValueKind == JsonValueKind.True)
            {
                // The server is temporarily down: keep the data, but don't serve it as a current GUILD_CREATE
                if (_guildStores.TryGetValue(guildId, out HostedGuildStore? stale)) stale.MarkUnavailable();
                return;
            }
            _guildStores.TryRemove(guildId, out _);
            return;
        }

        if (!_byGuild.ContainsKey(guildId)) return; // a scoped server alone needs no copy

        if (name == "GUILD_CREATE")
        {
            if (_guildStores.TryGetValue(guildId, out HostedGuildStore? existing))
            {
                existing.Build(data);
                return;
            }
            HostedGuildStore created = new(guildId);
            if (created.Build(data)) SetStore(guildId, created);
            return;
        }

        if (_guildStores.TryGetValue(guildId, out HostedGuildStore? store)) store.Apply(name, data);
    }

    /// <summary>
    /// Applies the dispatches a starting session queued before the store was built, in their order, so a later login
    /// sees them. The caller holds the server's store lock, so OnDispatch can't add one between the build and this.
    /// </summary>
    private void ReplayStartingEvents(HostSession session, ulong guildId)
    {
        foreach ((string name, byte[] data) in session.CopyStartingEvents())
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(data);
                TrackStoreEvent(guildId, name, document.RootElement);
            }
            catch (JsonException)
            {
                // The event was parsed once when it arrived; one that can't be read again is skipped
            }
        }
    }

    /// <summary>Adds a store, unless the client was removed while it was built (then its entry is dropped again).</summary>
    private void SetStore(ulong guildId, HostedGuildStore store)
    {
        _guildStores[guildId] = store;
        if (!_byGuild.ContainsKey(guildId))
            _guildStores.TryRemove(new KeyValuePair<ulong, HostedGuildStore>(guildId, store));
    }

    /// <summary>Logs a failed member read, once per server per ten minutes: a bot without the intent would otherwise flood.</summary>
    private void WarnStore(ulong guildId, int status)
    {
        long now = Environment.TickCount64;
        if (_storeWarned.TryGetValue(guildId, out long until) && now < until) return;
        _storeWarned[guildId] = now + StoreWarnMs;
        _logger.Log(LogLevel.Warning, status switch
        {
            403 => $"Couldn't read the members of server {guildId} to answer a client: Discord refused the member read (403). The bot needs the Server Members intent. The request is passed to Discord as before.",
            429 or 500 or 502 or 503 or 504 => $"Couldn't read the members of server {guildId} to answer a client: Discord answered {status}. The request is passed to Discord as before.",
            _ => $"Couldn't read the members of server {guildId} to answer a client: Discord's answer wasn't a member page. The request is passed to Discord as before.",
        });
    }

    /// <summary>
    /// Builds a client's GUILD_CREATE from the store, without Discord REST calls. Small servers whose member list is
    /// complete include every member; otherwise only the bot's member goes in and the client's op 8 gets the rest.
    /// </summary>
    private async Task<byte[]?> BuildGuildCreateFromStoreAsync(HostedGuildStore store, ulong guildId, string botId, CancellationToken ct)
    {
        GuildSnapshot snapshot = store.Snapshot();
        if (snapshot.Unavailable) return null; // Discord says the server is down: let the REST build (or no guild) handle it
        if (snapshot.Info is null || !ColumnarJson.TryDecode(snapshot.Info, out ColumnTable? info) || info.RowCount == 0)
            return null;
        if (!AreasReadable(snapshot)) return null;
        long? memberCount = null;
        if (info.TryGetInt64("member_count", 0, out long declared) && declared >= 0) memberCount = declared;

        byte[]? botMember = null;
        ulong botUserId = ulong.TryParse(botId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed) ? parsed : 0;
        if (botUserId != 0 && store.TryGetMember(botUserId, out byte[] inStore))
        {
            botMember = inStore;
        }
        else
        {
            string id = guildId.ToString(CultureInfo.InvariantCulture);
            RawRestResponse reply = await _backend.RestAsync(guildId, HttpMethod.Get, $"/guilds/{id}/members/{botId}", default, null, null, ct).ConfigureAwait(false);
            if (reply.StatusCode == 200) botMember = reply.Body;
        }

        string? joinedAt = null;
        if (botMember is not null)
        {
            using JsonDocument member = JsonDocument.Parse(botMember);
            if (member.RootElement.ValueKind == JsonValueKind.Object
                && member.RootElement.TryGetProperty("joined_at"u8, out JsonElement joined)
                && joined.ValueKind == JsonValueKind.String)
                joinedAt = joined.GetString();
        }
        bool includeAll = snapshot.MembersComplete && memberCount is long total && total <= 250;
        List<ColumnTable>? allMembers = null;
        if (includeAll)
        {
            allMembers = new List<ColumnTable>(snapshot.Members.Length);
            foreach (MemberBlock block in snapshot.Members)
            {
                if (!ColumnarJson.TryDecode(block.Payload, out ColumnTable? members)) return null;
                allMembers.Add(members);
            }
        }
        // Clients read large=false as "this is every member": it is only true when every member is in the array above
        bool large = allMembers is null;

        return HostPayload.Write(json =>
        {
            json.WriteStartObject();
            ColumnarJson.WriteObjectProperties(json, info, 0);
            json.WriteBoolean("unavailable", false);
            json.WriteBoolean("large", large);
            if (joinedAt is not null) json.WriteString("joined_at", joinedAt);
            WriteArea(json, "channels", snapshot.Channels);
            WriteArea(json, "threads", snapshot.Threads);
            WriteArea(json, "roles", snapshot.Roles);
            WriteArea(json, "emojis", snapshot.Emojis);
            WriteArea(json, "stickers", snapshot.Stickers);
            WriteArea(json, "guild_scheduled_events", snapshot.ScheduledEvents);
            WriteArea(json, "soundboard_sounds", snapshot.SoundboardSounds);
            WriteArea(json, "stage_instances", snapshot.StageInstances);
            json.WriteStartArray("members");
            if (allMembers is not null)
            {
                foreach (ColumnTable members in allMembers) ColumnarJson.WriteRows(json, members);
            }
            else if (botMember is not null)
            {
                json.WriteRawValue(botMember, true);
            }
            json.WriteEndArray();
            json.WriteStartArray("voice_states");
            json.WriteEndArray();
            json.WriteStartArray("presences");
            json.WriteEndArray();
            json.WriteEndObject();
        });
    }

    /// <summary>True when every stored area blob can be read; a damaged one falls back to the REST build.</summary>
    private static bool AreasReadable(GuildSnapshot snapshot)
    {
        byte[]?[] areas =
        [
            snapshot.Channels, snapshot.Threads, snapshot.Roles, snapshot.Emojis,
            snapshot.Stickers, snapshot.ScheduledEvents, snapshot.SoundboardSounds, snapshot.StageInstances
        ];
        foreach (byte[]? blob in areas)
        {
            if (blob is not null && !ColumnarJson.TryDecode(blob, out _)) return false;
        }
        return true;
    }

    /// <summary>Writes an area's rows into an array property, or an empty array when the store has none.</summary>
    private static void WriteArea(Utf8JsonWriter json, string name, byte[]? blob)
    {
        json.WriteStartArray(name);
        if (blob is not null) ColumnarJson.TryWriteArrayElements(json, blob);
        json.WriteEndArray();
    }

    /// <summary>
    /// The most bytes Discord takes in one gateway message from a bot (it closes the connection with 4002 for more). A
    /// client's voice state, member or soundboard request goes out on the shard's connection, so it is held to this.
    /// </summary>
    internal const int MaxClientGatewayRequestBytes = Gateway.GatewayClient.MaxSendBytes;

    /// <summary>The start of every nonce the library puts on its own member requests (DiscordBot.MemberRequestNonce).</summary>
    internal const string LibraryNoncePrefix = "sdn-";

    /// <summary>The bytes of {"op":opcode,"d":data} for data of <paramref name="dataBytes"/> bytes.</summary>
    private static int GatewayFrameBytes(int opcode, int dataBytes)
        => "{\"op\":,\"d\":}".Length + opcode.ToString(CultureInfo.InvariantCulture).Length + dataBytes;

    /// <summary>
    /// Ends sessions past the resume window and forgets ended lookups, every 10 seconds until the host stops. A pass that
    /// fails is logged and the next one runs, so one bad entry can't stop the clean-up for good.
    /// </summary>
    private async Task PruneAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), stopping).ConfigureAwait(false);
                PruneOnce();
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return; // stopping
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"The host's clean-up failed: {ex.Message}", ex);
            }
        }
    }

    private void PruneOnce()
    {
        long now = Environment.TickCount64;
        long window = (long)Options.ResumeWindow.TotalMilliseconds;
        foreach ((string id, HostSession session) in _sessions)
        {
            // Checked and ended under the session's lock, so a resume can't attach to a session being removed
            if (session.TryExpire(now, window) && _sessions.TryRemove(id, out _))
                session.Client.Sessions.TryRemove(id, out _);
        }
        Encryption.Prune();
        foreach ((string token, (ulong _, long expires)) in _interactions)
        {
            if (expires <= now) _interactions.TryRemove(token, out _);
        }
        Prune(_channelGuilds, now);
        Prune(_webhookGuilds, now);
        foreach ((string code, (ulong? _, long expires)) in _inviteGuilds)
        {
            if (expires <= now) _inviteGuilds.TryRemove(code, out _);
        }
        foreach ((ulong interaction, (bool _, long expires)) in _routed)
        {
            if (expires <= now) _routed.TryRemove(interaction, out _);
        }
        foreach ((ulong guild, InvalidReplies counts) in _invalid)
        {
            // Retired first, under its lock, so a call can't take a place on a record being dropped
            if (counts.TryRetire(now)) _invalid.TryRemove(new KeyValuePair<ulong, InvalidReplies>(guild, counts));
        }
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach ((ulong guild, HostComponentRecord record) in _components)
        {
            // Under the lock clients are added and their messages recorded with, so a record in use isn't dropped
            lock (_clientsLock)
            {
                if (record.Prune(nowMs) && !HasClients(guild)) _components.TryRemove(guild, out _);
            }
        }
        if (!_ownerUsers.IsEmpty)
        {
            HashSet<ulong> named = [];
            foreach (HostedClient client in _byKey.Values)
            {
                if (client.Owner is not { } owner) continue;
                named.Add(owner.UserId);
                if (owner.TeamMemberIds is { } team) named.UnionWith(team);
            }
            foreach (ulong user in _ownerUsers.Keys)
            {
                if (!named.Contains(user)) _ownerUsers.TryRemove(user, out _);
            }
        }
    }

    private static void Prune(ConcurrentDictionary<ulong, (ulong? Guild, long Expires)> cache, long now)
    {
        foreach ((ulong id, (ulong? _, long expires)) in cache)
        {
            if (expires <= now) cache.TryRemove(id, out _);
        }
    }
}

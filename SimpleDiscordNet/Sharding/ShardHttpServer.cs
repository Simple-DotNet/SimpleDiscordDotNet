using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Web;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// One request received by <see cref="ShardHttpServer"/>, after its signature was checked.
/// </summary>
internal sealed class ClusterRequest(WebServerRequest request, byte[] body, string nonce, ClusterSession? session)
{
    public WebServerRequest Request { get; } = request;

    /// <summary>The body, decrypted.</summary>
    public byte[] Body { get; } = body;
    public string Nonce { get; } = nonce;

    /// <summary>The session the request came on; the reply is encrypted with it.</summary>
    public ClusterSession? Session { get; } = session;
}

/// <summary>
/// Thrown by a handler when the request's body can't be used. The server answers 400.
/// </summary>
internal sealed class ClusterBadRequestException(string message) : Exception(message);

/// <summary>
/// The server for the coordinator and worker endpoints, on the library's own <see cref="WebServer"/>. It listens on
/// plain http: the bodies are encrypted by the cluster's own sessions, so no certificate is needed.
/// Every request must be signed with the cluster key (see <see cref="ClusterAuth"/>), including health checks.
/// The signature is checked from the headers alone, before anything else: the time, the one-off number, the session,
/// the Content-Length and the body's hash. A request that fails it gets an unsigned 401 and its body is never read or
/// given room. Only then are the session (every route except the key exchange, <see cref="ClusterCrypto.HelloPath"/>,
/// needs an agreed one), the length (at most 1 MB, 8 KB for the key exchange) and the room for the body checked, and
/// those answers are signed. The body is then read and must match the signed hash. Bodies both ways are encrypted with
/// the session (see <see cref="ClusterCrypto"/>), and every reply to a request that passed the signature check is signed.
/// A body must come with a Content-Length; a body sent in chunks is refused.
/// Each address (an IPv6 /64 counts as one address) may start at most <see cref="HelloBurst"/> signed key exchanges at
/// once, then one every <see cref="HelloRefillMs"/> ms; past that it gets a signed 429. Only key exchanges that passed the
/// signature check count, so a caller without the key behind the same address can't use them up. Every unsigned answer closes the connection after
/// it, and connections get short header and idle times (<see cref="HeaderTimeout"/>, <see cref="IdleTimeout"/>), so a
/// caller without the key can't hold connection slots. Limits on connections per address are the web server's.
/// Refused requests are logged once a minute at most, with a count.
/// Routes can be added and removed while running, so a worker can host a coordinator.
/// Example: var server = new ShardHttpServer("http://+:8080/", clusterSecret); server.Map("GET", "/health", HandleHealthAsync); server.Start();
/// </summary>
[UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "ShardHttpServer uses JsonSerializerOptions configured with source-generated DiscordJsonContext for all sharding models.")]
[UnconditionalSuppressMessage("AOT", "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.", Justification = "ShardHttpServer uses JsonSerializerOptions configured with source-generated DiscordJsonContext for all sharding models.")]
internal sealed class ShardHttpServer : IDisposable
{
    public const int MaxBodyBytes = 1024 * 1024;

    /// <summary>Largest key exchange body: a public key and a little JSON.</summary>
    public const int MaxHelloBytes = 8 * 1024;

    /// <summary>
    /// The most body bytes all signed requests together may be reading and handling at once. Requests past it get 503
    /// and their body isn't read.
    /// </summary>
    public const long MaxBodyBytesInFlight = 32L * 1024 * 1024;

    /// <summary>Key exchanges one address may start at once.</summary>
    public const int HelloBurst = 32;

    /// <summary>After <see cref="HelloBurst"/>, one more key exchange per address every this many milliseconds.</summary>
    public const int HelloRefillMs = 1000;

    /// <summary>Time for a request's headers to arrive, from its first byte, or on a new connection from when it opened.</summary>
    public static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a kept-alive connection may wait for its next request. Longer than <see cref="ShardHttpClient"/> keeps an
    /// unused connection, so a caller never sends on one this side is closing.
    /// </summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);

    private readonly HelloLimit _helloLimit = new();

    /// <summary>The cap in use; <see cref="MaxBodyBytesInFlight"/> unless a test sets a smaller one.</summary>
    internal long BodyBudget { get; init; } = MaxBodyBytesInFlight;

    /// <summary>How long <see cref="Dispose"/> waits for the requests still being handled to end before it goes on.</summary>
    internal TimeSpan DrainWait { get; init; } = TimeSpan.FromSeconds(5);
    private long _bodyBytes;

    private readonly WebServer _server;
    private readonly JsonSerializerOptions _json;
    private readonly NativeLogger? _logger;
    private readonly byte[] _key;
    private readonly NonceCache _nonces = new();
    private readonly ClusterSessionStore _sessions = new();
    private readonly RefusalLog _refusals = new();
    private readonly ConcurrentDictionary<(string Method, string Path), Func<ClusterRequest, Task>> _routes = new();
    private volatile bool _disposed;
    private int _handling; // requests being handled; the session keys are wiped only once none is (see Dispose)

    public ShardHttpServer(string prefix, string clusterSecret, NativeLogger? logger = null)
    {
        if (prefix.TrimStart().StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Cluster addresses use http:// ('{prefix}' doesn't): cluster traffic is signed and encrypted by the cluster itself, so no certificate is needed.", nameof(prefix));
        // Checked before the web server is made, so a refusal leaves nothing to dispose
        ClusterCrypto.ThrowIfUnsupported();
        _key = ClusterAuth.KeyFromSecret(clusterSecret);
        _logger = logger;
        _json = new JsonSerializerOptions(Serialization.DiscordJsonContext.Default.Options)
        {
            TypeInfoResolver = Serialization.DiscordJsonContext.Default
        };
        // One process keeps only a few connections to a peer (its heartbeat loop, probes, an unregister), so 64 from one
        // address leaves room for a dozen processes behind one NAT address while one address can't take every slot.
        // Cluster calls are small and sent at once, so a connection gets little time for its headers and little time idle:
        // a caller without the key can't hold slots open for long by connecting and sending nothing.
        _server = new WebServer(ShardUrl.Normalize(prefix) + "/", null, HandleRequestAsync, logger,
            new WebServerLimits { MaxConnections = 1_000, MaxConnectionsPerAddress = 64, HeaderTimeout = HeaderTimeout, IdleTimeout = IdleTimeout, UnauthenticatedIdleTimeout = HeaderTimeout });
    }

    /// <summary>
    /// Adds or replaces the handler for a method and path.
    /// Example: server.Map("POST", "/heartbeat", HandleHeartbeatAsync);
    /// </summary>
    public void Map(string method, string path, Func<ClusterRequest, Task> handler)
        => _routes[(method.ToUpperInvariant(), path)] = handler;

    /// <summary>
    /// Removes a handler. Requests to that path then get 404.
    /// </summary>
    public void Unmap(string method, string path)
        => _routes.TryRemove((method.ToUpperInvariant(), path), out _);

    /// <summary>
    /// Starts listening. Throws if the port can't be used.
    /// Example: server.Start();
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _server.Start();
    }

    /// <summary>The port listened on (the one the system chose for port 0).</summary>
    public int Port => _server.Port;

    private async Task HandleRequestAsync(WebServerRequest request, CancellationToken stopping)
    {
        Interlocked.Increment(ref _handling);
        try
        {
            await HandleCountedAsync(request).ConfigureAwait(false);
        }
        finally
        {
            // The last request to finish after Dispose wipes the session keys Dispose left for it
            if (Interlocked.Decrement(ref _handling) == 0 && _disposed) _sessions.Clear();
        }
    }

    private async Task HandleCountedAsync(WebServerRequest request)
    {
        string nonce = request.Header(ClusterAuth.NonceHeader) ?? string.Empty;
        bool authenticated = false;
        try
        {
            string method = request.Method.ToUpperInvariant();
            string path = request.Path;
            bool hello = method == "POST" && path == ClusterCrypto.HelloPath;
            string? sessionId = request.Header(ClusterCrypto.SessionHeader);

            // The signature first, from the headers alone: nothing is read from, or kept for, a caller without the key
            if (!HeadersPlausible(request, nonce, sessionId, out long timeMs, out string bodyHash))
            {
                await RefuseAsync(request, "unsigned or stale").ConfigureAwait(false);
                return;
            }
            if (request.HasBody && request.ContentLength is null)
            {
                await RespondUnsignedAsync(request, 400, "A body needs a Content-Length").ConfigureAwait(false);
                return;
            }
            long length = request.ContentLength ?? 0;
            if (!IsAuthentic(request, nonce, sessionId, timeMs, length, bodyHash))
            {
                await RefuseAsync(request, "wrongly signed or repeated").ConfigureAwait(false);
                return;
            }

            // From here the caller holds the cluster key, so the answers are signed
            authenticated = true;
            request.MarkAuthenticated(); // from here the connection gets the normal idle time

            // Charged only once the signature passed, so a caller without the key (one behind the same address or /64)
            // can't use up a member's key exchanges
            if (hello && !_helloLimit.TryTake(WebServer.AddressOf(request.Remote), Environment.TickCount64))
            {
                await RespondAsync(request, nonce, 429, new HttpErrorResponse { error = "Too many key exchanges from this address" }).ConfigureAwait(false);
                return;
            }

            ClusterSession? session = hello ? null : _sessions.Get(sessionId);
            if (!hello && session is null)
            {
                // 401 tells the caller to agree a new session. The body isn't read, so the connection closes after.
                await RespondAsync(request, nonce, 401, new HttpErrorResponse { error = "Unknown or ended session" }).ConfigureAwait(false);
                return;
            }

            int limit = hello ? MaxHelloBytes : MaxBodyBytes;
            if (length > limit)
            {
                await RespondAsync(request, nonce, 413, new HttpErrorResponse { error = "Body too large" }, session).ConfigureAwait(false);
                return;
            }

            // Room for the body is reserved before it is read
            if (Interlocked.Add(ref _bodyBytes, length) > BodyBudget)
            {
                Interlocked.Add(ref _bodyBytes, -length);
                await RespondAsync(request, nonce, 503, new HttpErrorResponse { error = "Busy" }, session).ConfigureAwait(false);
                return;
            }
            try
            {
                await HandleBodyAsync(request, method, path, nonce, bodyHash, session, timeMs, limit).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Add(ref _bodyBytes, -length);
            }
        }
        catch (Exception) when (_disposed)
        {
            // Shutting down: nobody is waiting for this reply
        }
        catch (RequestBodyRefusedException) when (!request.Responded)
        {
            // A malformed body (400), or one over the web server's body budget or too slow to arrive (503): the web
            // server answers with that status and closes the connection
            throw;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The caller went away or was too slow
        }
        catch (Exception ex) when (!request.Responded)
        {
            _logger?.Log(LogLevel.Error, $"ShardHttpServer request handling error for {request.PathForLog}: {ex.Message}", ex);
            if (authenticated)
                await RespondAsync(request, nonce, 500, new HttpErrorResponse { error = "Internal server error" }).ConfigureAwait(false);
            else
                await RespondUnsignedAsync(request, 500, "Internal server error").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads the body, checks it against the signed hash, then answers a key exchange or decrypts the body and runs the route.
    /// </summary>
    private async Task HandleBodyAsync(WebServerRequest request, string method, string path, string nonce, string bodyHash,
        ClusterSession? session, long timeMs, int limit)
    {
        byte[]? body = await request.ReadBodyAsync(limit).ConfigureAwait(false);
        if (body is null)
        {
            await RespondAsync(request, nonce, 413, new HttpErrorResponse { error = "Body too large" }, session).ConfigureAwait(false);
            return;
        }
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(ClusterAuth.BodyHash(body)), Convert.FromHexString(bodyHash)))
        {
            // Changed on the way: not answered with a signature, so the caller can't take it for the server's answer
            await RefuseAsync(request, "body doesn't match its signature").ConfigureAwait(false);
            return;
        }

        // Without a session this is the key exchange: every other route was refused before its body was read
        if (session is null)
        {
            await HelloAsync(request, nonce, body).ConfigureAwait(false);
            return;
        }

        byte[]? plain = ClusterCrypto.Decrypt(session.ReceiveKey, body, ClusterCrypto.RequestContext(method, request.Target, timeMs, nonce));
        if (plain is null)
        {
            await WriteAsync(request, nonce, 400, ReadOnlyMemory<byte>.Empty, null, session).ConfigureAwait(false);
            return;
        }

        if (!_routes.TryGetValue((method, path), out Func<ClusterRequest, Task>? handler))
        {
            await RespondAsync(request, nonce, 404, new HttpErrorResponse { error = "Not Found" }, session).ConfigureAwait(false);
            return;
        }

        try
        {
            await handler(new ClusterRequest(request, plain, nonce, session)).ConfigureAwait(false);
        }
        catch (Exception ex) when (!request.Responded && ex is JsonException or ClusterBadRequestException)
        {
            await RespondAsync(request, nonce, 400, new HttpErrorResponse { error = $"Invalid request: {ex.Message}" }, session).ConfigureAwait(false);
        }
    }

    /// <summary>Refuses a request that didn't pass the signature check, with an unsigned 401.</summary>
    private Task RefuseAsync(WebServerRequest request, string why)
    {
        if (_refusals.Count(Environment.TickCount64, out long earlier))
        {
            string others = earlier > 0 ? $" ({earlier} more refused since the last warning)" : string.Empty;
            _logger?.Log(LogLevel.Warning, $"Rejected a cluster request from {request.Remote}, {why}{others}. Further refusals are counted and logged at most once a minute.");
        }
        return RespondUnsignedAsync(request, 401, "Unauthorized");
    }

    /// <summary>
    /// Answers without a signature: for requests that didn't pass the signature check, so a caller without the key never
    /// gets a signed reply for a one-off number it chose. The connection is closed after the reply, so such a caller
    /// can't keep it open for more requests.
    /// </summary>
    private Task RespondUnsignedAsync(WebServerRequest request, int status, string error)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, new HttpErrorResponse { error = error }, _json);
        }
        request.KeepAlive = false;
        return request.RespondAsync(status, buffer.WrittenMemory, "application/json");
    }

    /// <summary>
    /// Counts key exchanges per address (an IPv6 /64 counts as one address, as the web server counts it): <see cref="HelloBurst"/> at once, then one every <see cref="HelloRefillMs"/>.
    /// Only key exchanges that passed the signature check are counted, so only cluster members fill the table. When it
    /// holds <see cref="MaxAddresses"/> addresses, the ones whose allowance is full again are forgotten, at most once per
    /// <see cref="SweepIntervalMs"/> (the time an allowance takes to fill), and a new address that finds it still full is
    /// refused (429) until a sweep makes room. A sweep walks the table in place, without copying it.
    /// </summary>
    internal sealed class HelloLimit
    {
        internal const int MaxAddresses = 10_000;
        internal const long SweepIntervalMs = (long)HelloBurst * HelloRefillMs;
        private readonly object _lock = new();
        private readonly Dictionary<System.Net.IPAddress, (double Tokens, long AtMs)> _addresses = [];
        private long _lastSweepMs = long.MinValue;

        /// <summary>The addresses counted now (tests).</summary>
        internal int Count { get { lock (_lock) return _addresses.Count; } }

        public bool TryTake(System.Net.IPAddress? address, long nowMs)
        {
            if (address is null) return true;
            lock (_lock)
            {
                if (!_addresses.TryGetValue(address, out (double Tokens, long AtMs) bucket))
                {
                    if (_addresses.Count >= MaxAddresses)
                    {
                        if (_lastSweepMs == long.MinValue || nowMs - _lastSweepMs >= SweepIntervalMs)
                        {
                            _lastSweepMs = nowMs;
                            // Removing while walking a Dictionary is allowed and doesn't disturb the walk
                            foreach ((System.Net.IPAddress key, (double tokens, long at)) in _addresses)
                                if (Refill(tokens, at, nowMs) >= HelloBurst) _addresses.Remove(key);
                        }
                        if (_addresses.Count >= MaxAddresses) return false;
                    }
                    bucket = (HelloBurst, nowMs);
                }

                double available = Refill(bucket.Tokens, bucket.AtMs, nowMs);
                if (available < 1)
                {
                    _addresses[address] = (available, nowMs);
                    return false;
                }
                _addresses[address] = (available - 1, nowMs);
                return true;
            }
        }

        private static double Refill(double tokens, long atMs, long nowMs)
            => Math.Min(HelloBurst, tokens + Math.Max(0, nowMs - atMs) / (double)HelloRefillMs);
    }

    /// <summary>
    /// Keeps refused requests from flooding the log: the first is logged at once, the rest are counted and logged with
    /// the next one after <see cref="IntervalMs"/>.
    /// </summary>
    private sealed class RefusalLog
    {
        public const long IntervalMs = 60_000;
        private readonly object _lock = new();
        private long _lastLogged = long.MinValue;
        private long _unlogged;

        /// <summary>True when this refusal should be logged; <paramref name="earlier"/> is how many were not.</summary>
        public bool Count(long nowMs, out long earlier)
        {
            lock (_lock)
            {
                if (_lastLogged != long.MinValue && nowMs - _lastLogged < IntervalMs)
                {
                    _unlogged++;
                    earlier = 0;
                    return false;
                }
                earlier = _unlogged;
                _unlogged = 0;
                _lastLogged = nowMs;
                return true;
            }
        }
    }

    /// <summary>
    /// Agrees a session with a caller that holds the cluster key: makes a key pair for this exchange only, derives the
    /// two session keys from it and the caller's public key, and answers with its own public key. The signed request
    /// and signed reply stop anyone in the middle from swapping keys.
    /// </summary>
    private async Task HelloAsync(WebServerRequest context, string nonce, byte[] body)
    {
        ClusterHello hello;
        byte[] clientKey;
        try
        {
            hello = JsonSerializer.Deserialize<ClusterHello>(body, _json) ?? throw new JsonException("empty body");
            // "key": null passes the required check; it is refused like any unreadable hello
            clientKey = Convert.FromBase64String(hello.key ?? throw new JsonException("missing key"));
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            await RespondAsync(context, nonce, 400, new HttpErrorResponse { error = "Invalid hello" }).ConfigureAwait(false);
            return;
        }

        using ECDiffieHellman own = ClusterCrypto.NewKeyPair();
        byte[] serverKey = own.ExportSubjectPublicKeyInfo();
        string id = ClusterCrypto.NewSessionId();
        byte[] toServer, toClient;
        try
        {
            (toServer, toClient) = ClusterCrypto.DeriveKeys(own, clientKey, clientKey, serverKey, id);
        }
        catch (CryptographicException)
        {
            await RespondAsync(context, nonce, 400, new HttpErrorResponse { error = "Invalid key" }).ConfigureAwait(false);
            return;
        }

        long expires = Environment.TickCount64 + (long)(ClusterCrypto.SessionLifetime + ClusterCrypto.SessionGrace).TotalMilliseconds;
        ClusterSession session = new(id, toClient, toServer, expires);
        if (!_sessions.TryAdd(session))
        {
            session.Wipe();
            await RespondAsync(context, nonce, 503, new HttpErrorResponse { error = "Too many sessions" }).ConfigureAwait(false);
            return;
        }

        await RespondAsync(context, nonce, 200, new ClusterHelloReply
        {
            session = id,
            key = Convert.ToBase64String(serverKey),
            lifetime_seconds = (int)ClusterCrypto.SessionLifetime.TotalSeconds,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The cheap checks before the signature: a nonce, a fresh time, a signature header, sane lengths, and a body hash
    /// (which a request without a body may leave out).
    /// </summary>
    private static bool HeadersPlausible(WebServerRequest request, string nonce, string? sessionId, out long timeMs, out string bodyHash)
    {
        timeMs = 0;
        bodyHash = request.Header(ClusterAuth.BodyHashHeader) ?? (request.HasBody ? string.Empty : ClusterAuth.EmptyBodyHash);
        if (!ClusterAuth.IsBodyHash(bodyHash)) return false;
        if (nonce.Length == 0 || nonce.Length > 64 || sessionId is { Length: > 64 }) return false;
        if (request.Header(ClusterAuth.SignatureHeader) is not { Length: > 0 and <= 256 }) return false;
        return ClusterAuth.TryParseTime(request.Header(ClusterAuth.TimeHeader), out timeMs) && ClusterAuth.IsFresh(timeMs);
    }

    /// <summary>Checks the signature from the headers: method, target, time, nonce, session, Content-Length and body hash.</summary>
    private bool IsAuthentic(WebServerRequest request, string nonce, string? sessionId, long timeMs, long contentLength, string bodyHash)
    {
        string expected = ClusterAuth.SignRequestHead(_key, request.Method, request.Target, timeMs, nonce, sessionId, contentLength, bodyHash);
        if (!ClusterAuth.SignatureMatches(request.Header(ClusterAuth.SignatureHeader), expected)) return false;

        // Checked last, so an unsigned request can't use up a number a real one needs
        return _nonces.TryUse(nonce, timeMs);
    }

    /// <summary>
    /// Reads the request body as JSON. A missing or malformed body is answered with 400.
    /// Example: var heartbeat = server.ReadJson<WorkerHeartbeat>(request);
    /// </summary>
    public T ReadJson<T>(ClusterRequest request) where T : class
        => JsonSerializer.Deserialize<T>(request.Body, _json) ?? throw new ClusterBadRequestException("empty body");

    /// <summary>
    /// Sends a signed JSON response.
    /// Example: await server.RespondAsync(request, 200, reply);
    /// </summary>
    public Task RespondAsync<T>(ClusterRequest request, int statusCode, T data)
        => RespondAsync(request.Request, request.Nonce, statusCode, data, request.Session);

    /// <summary>
    /// Sends a signed response with no body.
    /// </summary>
    public Task RespondAsync(ClusterRequest request, int statusCode)
        => WriteAsync(request.Request, request.Nonce, statusCode, ReadOnlyMemory<byte>.Empty, null, request.Session);

    private Task RespondAsync<T>(WebServerRequest context, string nonce, int statusCode, T data, ClusterSession? session = null)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, data, _json);
        }
        return WriteAsync(context, nonce, statusCode, buffer.WrittenMemory, "application/json", session);
    }

    /// <summary>Signs and sends a reply. On a session the body is encrypted first, and the signature covers the encrypted body.</summary>
    private Task WriteAsync(WebServerRequest context, string nonce, int statusCode, ReadOnlyMemory<byte> body, string? contentType, ClusterSession? session)
    {
        long timeMs = ClusterAuth.NowMs();
        if (session is not null)
        {
            body = ClusterCrypto.Encrypt(session.SendKey, body.Span, ClusterCrypto.ResponseContext(statusCode, nonce, timeMs));
            contentType = "application/octet-stream";
        }
        List<KeyValuePair<string, string>> headers =
        [
            new(ClusterAuth.TimeHeader, timeMs.ToString(CultureInfo.InvariantCulture)),
            new(ClusterAuth.SignatureHeader, ClusterAuth.SignResponse(_key, statusCode, nonce, timeMs, body.Span)),
        ];
        return context.RespondAsync(statusCode, body, contentType, headers);
    }

    /// <summary>
    /// Stops listening and wipes the session keys. A request still being handled keeps its session's keys until it ends:
    /// the last one to finish wipes them, so a reply is never sealed with a key wiped under it.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _server.DisposeAsync().AsTask().Wait(DrainWait);
        }
        catch
        {
            // Timeout or task fault is acceptable during shutdown
        }

        // Otherwise the last request to finish clears them (see HandleRequestAsync); Clear may run twice, which is harmless.
        // Read with a full fence, after _disposed was set: either this sees the count a request left, or that request's
        // decrement (also a full fence) is followed by its read of _disposed, which then sees it set.
        if (Interlocked.CompareExchange(ref _handling, 0, 0) == 0) _sessions.Clear();
    }
}

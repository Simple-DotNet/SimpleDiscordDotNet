using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleDiscordNet.Logging;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// One request received by <see cref="ShardHttpServer"/>, after its signature was checked.
/// </summary>
internal sealed class ClusterRequest(HttpListenerContext context, byte[] body, string nonce, ClusterSession? session)
{
    public HttpListenerContext Context { get; } = context;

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
/// HttpListener-based server for the coordinator and worker endpoints.
/// Every request must be signed with the cluster key (see <see cref="ClusterAuth"/>), including health
/// checks, and every response is signed back. Every route except the key exchange (<see cref="ClusterCrypto.HelloPath"/>)
/// needs an agreed session, and bodies both ways are encrypted with it (see <see cref="ClusterCrypto"/>).
/// Bodies over 1 MB are refused.
/// Routes can be added and removed while running, so a worker can host a coordinator.
/// Example: var server = new ShardHttpServer("http://+:8080/", clusterSecret); server.Map("GET", "/health", HandleHealthAsync); server.Start();
/// </summary>
[UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "ShardHttpServer uses JsonSerializerOptions configured with source-generated DiscordJsonContext for all sharding models.")]
[UnconditionalSuppressMessage("AOT", "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.", Justification = "ShardHttpServer uses JsonSerializerOptions configured with source-generated DiscordJsonContext for all sharding models.")]
internal sealed class ShardHttpServer : IDisposable
{
    public const int MaxBodyBytes = 1024 * 1024;

    private readonly HttpListener _listener;
    private readonly JsonSerializerOptions _json;
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _stopping; // read once, so handlers still running after Dispose don't touch the disposed source
    private readonly NativeLogger? _logger;
    private readonly byte[] _key;
    private readonly NonceCache _nonces = new();
    private readonly ClusterSessionStore _sessions = new();
    private readonly ConcurrentDictionary<(string Method, string Path), Func<ClusterRequest, Task>> _routes = new();
    private Task? _listenerTask;
    private volatile bool _disposed;

    public ShardHttpServer(string prefix, string clusterSecret, NativeLogger? logger = null)
    {
        _listener = new HttpListener();
        _listener.Prefixes.Add(ShardUrl.ToListenerPrefix(prefix));
        ClusterCrypto.ThrowIfUnsupported();
        _key = ClusterAuth.KeyFromSecret(clusterSecret);
        _stopping = _cts.Token;
        _logger = logger;
        _json = new JsonSerializerOptions(Serialization.DiscordJsonContext.Default.Options)
        {
            TypeInfoResolver = Serialization.DiscordJsonContext.Default
        };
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
    /// Starts the HTTP listener and begins processing requests.
    /// Example: server.Start();
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _listener.Start();
        _listenerTask = Task.Run(ListenLoop, _stopping);
    }

    private async Task ListenLoop()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                HttpListenerContext context = await _listener.GetContextAsync().ConfigureAwait(false);
                _ = Task.Run(() => HandleRequestAsync(context), _stopping);
            }
            catch (Exception) when (_stopping.IsCancellationRequested || _disposed)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.Log(LogLevel.Warning, $"ShardHttpServer listener error: {ex.Message}", ex);
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        string nonce = context.Request.Headers[ClusterAuth.NonceHeader] ?? string.Empty;
        try
        {
            byte[]? body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
            if (body is null)
            {
                await RespondAsync(context, nonce, 413, new HttpErrorResponse { error = "Body too large" }).ConfigureAwait(false);
                return;
            }

            string? sessionId = context.Request.Headers[ClusterCrypto.SessionHeader];
            if (!IsAuthentic(context.Request, body, nonce, sessionId, out long timeMs))
            {
                _logger?.Log(LogLevel.Warning, $"Rejected an unsigned, stale or repeated cluster request from {context.Request.RemoteEndPoint}");
                await RespondAsync(context, nonce, 401, new HttpErrorResponse { error = "Unauthorized" }).ConfigureAwait(false);
                return;
            }

            string method = context.Request.HttpMethod.ToUpperInvariant();
            string path = context.Request.Url?.AbsolutePath ?? string.Empty;
            if (method == "POST" && path == ClusterCrypto.HelloPath)
            {
                await HelloAsync(context, nonce, body).ConfigureAwait(false);
                return;
            }

            // Everything else must come encrypted on an agreed session. 401 tells the caller to agree a new one.
            ClusterSession? session = _sessions.Get(sessionId);
            if (session is null)
            {
                await RespondAsync(context, nonce, 401, new HttpErrorResponse { error = "Unknown or ended session" }).ConfigureAwait(false);
                return;
            }
            byte[]? plain = ClusterCrypto.Decrypt(session.ReceiveKey, body,
                ClusterCrypto.RequestContext(method, context.Request.Url?.PathAndQuery ?? string.Empty, timeMs, nonce));
            if (plain is null)
            {
                await WriteAsync(context, nonce, 400, ReadOnlyMemory<byte>.Empty, null, session).ConfigureAwait(false);
                return;
            }

            if (!_routes.TryGetValue((method, path), out Func<ClusterRequest, Task>? handler))
            {
                await RespondAsync(context, nonce, 404, new HttpErrorResponse { error = "Not Found" }, session).ConfigureAwait(false);
                return;
            }

            try
            {
                await handler(new ClusterRequest(context, plain, nonce, session)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or ClusterBadRequestException)
            {
                await RespondAsync(context, nonce, 400, new HttpErrorResponse { error = $"Invalid request: {ex.Message}" }, session).ConfigureAwait(false);
            }
        }
        catch (Exception) when (_disposed)
        {
            // Shutting down: the listener is closed and nobody is waiting for this reply
        }
        catch (Exception ex)
        {
            _logger?.Log(LogLevel.Error, $"ShardHttpServer request handling error for {context.Request.Url}: {ex.Message}", ex);
            try
            {
                await RespondAsync(context, nonce, 500, new HttpErrorResponse { error = "Internal server error" }).ConfigureAwait(false);
            }
            catch { /* Best effort */ }
        }
    }

    /// <summary>
    /// Agrees a session with a caller that holds the cluster key: makes a key pair for this exchange only, derives the
    /// two session keys from it and the caller's public key, and answers with its own public key. The signed request
    /// and signed reply stop anyone in the middle from swapping keys.
    /// </summary>
    private async Task HelloAsync(HttpListenerContext context, string nonce, byte[] body)
    {
        ClusterHello hello;
        byte[] clientKey;
        try
        {
            hello = JsonSerializer.Deserialize<ClusterHello>(body, _json) ?? throw new JsonException("empty body");
            clientKey = Convert.FromBase64String(hello.key);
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

    private bool IsAuthentic(HttpListenerRequest request, byte[] body, string nonce, string? sessionId, out long timeMs)
    {
        timeMs = 0;
        if (nonce.Length == 0 || nonce.Length > 64 || sessionId is { Length: > 64 }) return false;
        if (!ClusterAuth.TryParseTime(request.Headers[ClusterAuth.TimeHeader], out timeMs) || !ClusterAuth.IsFresh(timeMs)) return false;

        string path = request.Url?.PathAndQuery ?? string.Empty;
        string expected = ClusterAuth.SignRequest(_key, request.HttpMethod, path, timeMs, nonce, body, sessionId);
        if (!ClusterAuth.SignatureMatches(request.Headers[ClusterAuth.SignatureHeader], expected)) return false;

        // Checked last, so an unsigned request can't use up a number a real one needs
        return _nonces.TryUse(nonce);
    }

    /// <summary>
    /// Reads the whole body, or returns null when it is over <see cref="MaxBodyBytes"/>.
    /// </summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpListenerRequest request)
    {
        if (!request.HasEntityBody) return [];
        if (request.ContentLength64 > MaxBodyBytes) return null;

        using MemoryStream buffer = new();
        byte[] chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await request.InputStream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxBodyBytes) return null;
                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
        return buffer.ToArray();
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
        => RespondAsync(request.Context, request.Nonce, statusCode, data, request.Session);

    /// <summary>
    /// Sends a signed response with no body.
    /// </summary>
    public Task RespondAsync(ClusterRequest request, int statusCode)
        => WriteAsync(request.Context, request.Nonce, statusCode, ReadOnlyMemory<byte>.Empty, null, request.Session);

    private Task RespondAsync<T>(HttpListenerContext context, string nonce, int statusCode, T data, ClusterSession? session = null)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, data, _json);
        }
        return WriteAsync(context, nonce, statusCode, buffer.WrittenMemory, "application/json", session);
    }

    /// <summary>Signs and sends a reply. On a session the body is encrypted first, and the signature covers the encrypted body.</summary>
    private async Task WriteAsync(HttpListenerContext context, string nonce, int statusCode, ReadOnlyMemory<byte> body, string? contentType, ClusterSession? session)
    {
        long timeMs = ClusterAuth.NowMs();
        if (session is not null)
        {
            body = ClusterCrypto.Encrypt(session.SendKey, body.Span, ClusterCrypto.ResponseContext(statusCode, nonce, timeMs));
            contentType = "application/octet-stream";
        }
        HttpListenerResponse response = context.Response;
        response.StatusCode = statusCode;
        if (contentType is not null) response.ContentType = contentType;
        response.Headers[ClusterAuth.TimeHeader] = timeMs.ToString(CultureInfo.InvariantCulture);
        response.Headers[ClusterAuth.SignatureHeader] = ClusterAuth.SignResponse(_key, statusCode, nonce, timeMs, body.Span);
        response.ContentLength64 = body.Length;
        if (body.Length > 0)
            await response.OutputStream.WriteAsync(body, _stopping).ConfigureAwait(false);
        response.Close();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cts.Cancel();
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch (ObjectDisposedException)
        {
            // Never started
        }

        try
        {
            _listenerTask?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Timeout or task fault is acceptable during shutdown
        }

        _cts.Dispose();
        _sessions.Clear();
    }
}

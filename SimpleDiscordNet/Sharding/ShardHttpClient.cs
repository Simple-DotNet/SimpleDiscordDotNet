using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// A cluster call that got an answer other than success. <see cref="StatusCode"/> says which.
/// </summary>
internal sealed class ClusterHttpException(HttpStatusCode statusCode, string message, string? detail = null) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>
    /// The reason the other side gave in its signed error reply, cleaned and cut to <see cref="ShardHttpClient.MaxDetailLength"/>
    /// characters, or null when the reply gave none that could be read. Already part of <see cref="Exception.Message"/>.
    /// </summary>
    public string? Detail { get; } = detail;
}

/// <summary>
/// HTTP client for calls between coordinators and workers. Signs every request and checks the
/// signature of every response (see <see cref="ClusterAuth"/>), so a response can't be forged.
/// Agrees a session key with each address first and encrypts bodies both ways (see <see cref="ClusterCrypto"/>).
/// Example: var client = new ShardHttpClient(clusterSecret); var reply = await client.PostAsync<WorkerHeartbeat, HeartbeatReply>(url, heartbeat, timeout, ct);
/// </summary>
[UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "ShardHttpClient uses JsonSerializerOptions configured with source-generated DiscordJsonContext for all sharding models.")]
[UnconditionalSuppressMessage("AOT", "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.", Justification = "ShardHttpClient uses JsonSerializerOptions configured with source-generated DiscordJsonContext for all sharding models.")]
internal sealed class ShardHttpClient : IDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long an unused connection is kept: shorter than <see cref="ShardHttpServer.IdleTimeout"/>.</summary>
    internal static readonly TimeSpan PooledIdle = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly SocketsHttpHandler _handler;
    private readonly JsonSerializerOptions _json;
    private readonly byte[] _key;
    private readonly ConcurrentDictionary<string, Lazy<Task<ClusterSession>>> _sessions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The handler every call goes through, so a test can read its settings (such as <see cref="SocketsHttpHandler.UseProxy"/>).</summary>
    internal SocketsHttpHandler HandlerForTests => _handler;

    public ShardHttpClient(string clusterSecret)
    {
        ClusterCrypto.ThrowIfUnsupported();
        // Each call sets its own timeout. Redirects aren't followed: a reply that isn't from the address called is an
        // error, so no one can steer a signed call to another address. An unused connection is let go before the other
        // side's idle time (ShardHttpServer.IdleTimeout) ends, so a call isn't sent on one that side is closing.
        // The cluster's own machines are called by their listen addresses, never through a proxy: a system proxy would not
        // reach them, and would carry the cluster's signed calls
        _handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, PooledConnectionIdleTimeout = PooledIdle };
        _http = new HttpClient(_handler) { Timeout = Timeout.InfiniteTimeSpan };
        _key = ClusterAuth.KeyFromSecret(clusterSecret);
        _json = new JsonSerializerOptions(Serialization.DiscordJsonContext.Default.Options)
        {
            TypeInfoResolver = Serialization.DiscordJsonContext.Default
        };
    }

    /// <summary>
    /// Sends a POST request with a JSON body and returns the JSON response.
    /// Example: var reply = await client.PostAsync<WorkerHeartbeat, HeartbeatReply>("http://host/heartbeat", heartbeat);
    /// </summary>
    public async Task<TResponse?> PostAsync<TRequest, TResponse>(string url, TRequest payload, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        byte[] body = await SendAsync(HttpMethod.Post, url, Serialize(payload), timeout, ct).ConfigureAwait(false);
        return body.Length == 0 ? default : JsonSerializer.Deserialize<TResponse>(body, _json);
    }

    /// <summary>
    /// Sends a POST request with a JSON body and ignores the response body.
    /// Example: await client.PostAsync("http://host/unregister", request);
    /// </summary>
    public Task PostAsync<TRequest>(string url, TRequest payload, TimeSpan? timeout = null, CancellationToken ct = default)
        => SendAsync(HttpMethod.Post, url, Serialize(payload), timeout, ct);

    /// <summary>
    /// Sends a GET request and returns the JSON response.
    /// Example: var state = await client.GetAsync<ClusterState>("http://host/cluster");
    /// </summary>
    public async Task<TResponse?> GetAsync<TResponse>(string url, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        byte[] body = await SendAsync(HttpMethod.Get, url, ReadOnlyMemory<byte>.Empty, timeout, ct).ConfigureAwait(false);
        return body.Length == 0 ? default : JsonSerializer.Deserialize<TResponse>(body, _json);
    }

    private ReadOnlyMemory<byte> Serialize<T>(T payload)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, payload, _json);
        }
        return buffer.WrittenMemory;
    }

    private async Task<byte[]> SendAsync(HttpMethod method, string url, ReadOnlyMemory<byte> body, TimeSpan? timeout, CancellationToken ct)
    {
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout ?? DefaultTimeout);
        Uri uri = new(url);
        string authority = uri.GetLeftPart(UriPartial.Authority);

        // A 401 on a session means the other side forgot it (it restarted, or the session ended): agree a new one once
        for (int attempt = 0; ; attempt++)
        {
            ClusterSession session = await GetSessionAsync(authority, limit.Token).ConfigureAwait(false);
            (HttpStatusCode status, byte[] reply, long timeMs, string nonce) = await SendSignedAsync(method, uri, body, session, limit.Token).ConfigureAwait(false);
            if (status == HttpStatusCode.Unauthorized && attempt == 0)
            {
                ForgetSession(authority, session);
                continue;
            }

            if ((int)status is < 200 or > 299)
            {
                string? detail = ErrorDetail(session, status, reply, timeMs, nonce);
                throw new ClusterHttpException(status, $"{method} {uri.GetLeftPart(UriPartial.Path)} returned {(int)status}{(detail is null ? string.Empty : $": {detail}")}", detail);
            }

            return ClusterCrypto.Decrypt(session.ReceiveKey, reply, ClusterCrypto.ResponseContext((int)status, nonce, timeMs))
                ?? throw new ClusterHttpException(status, $"Response from {uri.GetLeftPart(UriPartial.Path)} couldn't be decrypted with the session key");
        }
    }

    /// <summary>The most characters of an error reply's reason kept in a <see cref="ClusterHttpException"/>.</summary>
    internal const int MaxDetailLength = 200;

    /// <summary>
    /// The "error" text of a refused call's reply, so the caller can say why. The reply's signature was checked before this
    /// (see IsAuthentic), so the text is the other side's own. A reply sent on the session is decrypted first; one the
    /// other side had no session for (an unknown session, a failed key exchange) is plain JSON. Control characters, the
    /// line and paragraph separators (U+2028, U+2029) and invisible formatting characters are dropped (see <see cref="CleanDetail"/>) and the text is cut to
    /// <see cref="MaxDetailLength"/> characters. Null when there is no readable text.
    /// </summary>
    private string? ErrorDetail(ClusterSession session, HttpStatusCode status, byte[] reply, long timeMs, string nonce)
    {
        try
        {
            byte[] plain = ClusterCrypto.Decrypt(session.ReceiveKey, reply, ClusterCrypto.ResponseContext((int)status, nonce, timeMs)) ?? reply;
            string? text = JsonSerializer.Deserialize<HttpErrorResponse>(plain, _json)?.error;
            if (string.IsNullOrWhiteSpace(text)) return null;

            return CleanDetail(text);
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or ArgumentException or FormatException)
        {
            return null; // a reply that isn't the usual error body: the status says enough
        }
    }

    /// <summary>
    /// The text of a reply's reason as kept: control characters, the line and paragraph separators (U+2028, U+2029),
    /// invisible formatting characters and unpaired surrogates dropped, judged per character (rune), so a formatting
    /// character above U+FFFF (a tag character such as U+E0041) goes as well, cut to <see cref="MaxDetailLength"/> UTF-16
    /// characters with "..." after it. Null when nothing is left.
    /// </summary>
    internal static string? CleanDetail(string text)
    {
        StringBuilder clean = new();
        for (int i = 0; i < text.Length;)
        {
            bool valid = Rune.DecodeFromUtf16(text.AsSpan(i), out Rune rune, out int consumed) == System.Buffers.OperationStatus.Done;
            consumed = Math.Max(1, consumed);
            int start = i;
            i += consumed;
            if (!valid || ClusterId.IsInvisible(rune) || rune.Value is 0x2028 or 0x2029) continue;
            if (clean.Length + consumed > MaxDetailLength)
            {
                clean.Append("...");
                break;
            }
            clean.Append(text, start, consumed);
        }
        return clean.Length == 0 ? null : clean.ToString();
    }

    /// <summary>
    /// The session for an address, agreeing one when there is none or it is due for renewal. Callers share one exchange.
    /// An exchange that failed after the caller that started it stopped waiting is dropped here, so the next call
    /// agrees a new one rather than getting the old failure.
    /// </summary>
    private async Task<ClusterSession> GetSessionAsync(string authority, CancellationToken ct)
    {
        while (true)
        {
            Lazy<Task<ClusterSession>> entry = _sessions.GetOrAdd(authority, a => new Lazy<Task<ClusterSession>>(() => HelloAsync(a)));
            Task<ClusterSession> task = entry.Value;
            if (task.IsFaulted || task.IsCanceled)
            {
                _sessions.TryRemove(KeyValuePair.Create(authority, entry));
                entry = _sessions.GetOrAdd(authority, a => new Lazy<Task<ClusterSession>>(() => HelloAsync(a)));
                task = entry.Value;
            }
            ClusterSession session;
            try
            {
                session = await task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A failed exchange isn't kept, so the next call tries again
                _sessions.TryRemove(KeyValuePair.Create(authority, entry));
                throw;
            }

            if (!session.IsExpired(Environment.TickCount64)) return session;
            // Not wiped: another call may still be using it. Keys are wiped at Dispose.
            _sessions.TryRemove(KeyValuePair.Create(authority, entry));
        }
    }

    private void ForgetSession(string authority, ClusterSession session)
    {
        // Only the session that failed, not a newer one another call already agreed; not wiped, as another call may hold it
        if (_sessions.TryGetValue(authority, out Lazy<Task<ClusterSession>>? entry)
            && entry.IsValueCreated && entry.Value.IsCompletedSuccessfully && ReferenceEquals(entry.Value.Result, session))
        {
            _sessions.TryRemove(KeyValuePair.Create(authority, entry));
        }
    }

    /// <summary>
    /// Agrees a session with an address: sends a public key made for this exchange only, signed with the cluster key,
    /// and derives the two session keys from the signed reply. Runs on its own timeout, not one caller's, because
    /// other callers may be waiting for it.
    /// </summary>
    private async Task<ClusterSession> HelloAsync(string authority)
    {
        using CancellationTokenSource limit = new(DefaultTimeout);
        using ECDiffieHellman own = ClusterCrypto.NewKeyPair();
        byte[] clientKey = own.ExportSubjectPublicKeyInfo();
        Uri uri = new(authority + ClusterCrypto.HelloPath);

        (HttpStatusCode status, byte[] reply, _, _) = await SendSignedAsync(HttpMethod.Post, uri,
            Serialize(new ClusterHello { key = Convert.ToBase64String(clientKey) }), session: null, limit.Token).ConfigureAwait(false);
        if ((int)status is < 200 or > 299)
            throw new ClusterHttpException(status, $"Couldn't agree a session key with {authority}: it returned {(int)status}");

        ClusterHelloReply hello;
        byte[] serverKey;
        try
        {
            hello = JsonSerializer.Deserialize<ClusterHelloReply>(reply, _json) ?? throw new JsonException("empty reply");
            // "key": null or "session": null pass the required check; they are refused here like any unreadable reply
            if (hello.key is null || !ClusterCrypto.IsSessionId(hello.session)) throw new JsonException("missing key or session");
            serverKey = Convert.FromBase64String(hello.key);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            throw new ClusterHttpException(status, $"Couldn't agree a session key with {authority}: its reply can't be read");
        }

        (byte[] toServer, byte[] toClient) = ClusterCrypto.DeriveKeys(own, serverKey, clientKey, serverKey, hello.session);
        // Renewed at 90% of the lifetime the other side gave, capped at ours, so calls never land on an ended session
        int seconds = Math.Clamp(hello.lifetime_seconds, 60, (int)ClusterCrypto.SessionLifetime.TotalSeconds);
        return new ClusterSession(hello.session, toServer, toClient, Environment.TickCount64 + seconds * 900L);
    }

    /// <summary>Sends one signed request, encrypting the body on a session, and checks the reply's signature.</summary>
    private async Task<(HttpStatusCode Status, byte[] Body, long TimeMs, string Nonce)> SendSignedAsync(HttpMethod method, Uri uri, ReadOnlyMemory<byte> body, ClusterSession? session, CancellationToken ct)
    {
        string nonce = ClusterAuth.NewNonce();
        long timeMs = ClusterAuth.NowMs();
        ReadOnlyMemory<byte> sent = session is null
            ? body
            : ClusterCrypto.Encrypt(session.SendKey, body.Span, ClusterCrypto.RequestContext(method.Method, uri.PathAndQuery, timeMs, nonce));

        using HttpRequestMessage request = new(method, uri);
        request.Headers.Add(ClusterAuth.TimeHeader, timeMs.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(ClusterAuth.NonceHeader, nonce);
        if (session is not null) request.Headers.Add(ClusterCrypto.SessionHeader, session.Id);
        // The length and the body's hash are signed with the headers, so the receiver checks them before it reads the body
        request.Headers.Add(ClusterAuth.BodyHashHeader, ClusterAuth.BodyHash(sent.Span));
        request.Headers.Add(ClusterAuth.SignatureHeader, ClusterAuth.SignRequest(_key, method.Method, uri.PathAndQuery, timeMs, nonce, sent.Span, session?.Id));
        if (method != HttpMethod.Get || !sent.IsEmpty)
        {
            request.Content = new ReadOnlyMemoryContent(sent);
            request.Content.Headers.ContentLength = sent.Length;
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(session is null ? "application/json" : "application/octet-stream");
        }

        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > ShardHttpServer.MaxBodyBytes)
            throw new ClusterHttpException(response.StatusCode, $"Response from {uri.GetLeftPart(UriPartial.Path)} is too large");

        byte[] responseBody = await ReadLimitedAsync(response.Content, ct).ConfigureAwait(false)
            ?? throw new ClusterHttpException(response.StatusCode, $"Response from {uri.GetLeftPart(UriPartial.Path)} is too large");
        if (!IsAuthentic(response, nonce, responseBody, out long replyTimeMs))
            throw new ClusterHttpException(response.StatusCode, $"Response from {uri.GetLeftPart(UriPartial.Path)} isn't signed with the cluster key, or is stale");

        return (response.StatusCode, responseBody, replyTimeMs, nonce);
    }

    /// <summary>
    /// Reads the body, or returns null once it passes <see cref="ShardHttpServer.MaxBodyBytes"/>. A reply
    /// without a length header is read in pieces, so an unsigned sender can't make this buffer without limit.
    /// </summary>
    private static async Task<byte[]?> ReadLimitedAsync(HttpContent content, CancellationToken ct)
    {
        await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using MemoryStream buffer = new();
        byte[] chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > ShardHttpServer.MaxBodyBytes) return null;
                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
        return buffer.ToArray();
    }

    private bool IsAuthentic(HttpResponseMessage response, string nonce, byte[] body, out long timeMs)
    {
        string? time = response.Headers.TryGetValues(ClusterAuth.TimeHeader, out IEnumerable<string>? times) ? times.FirstOrDefault() : null;
        string? signature = response.Headers.TryGetValues(ClusterAuth.SignatureHeader, out IEnumerable<string>? signatures) ? signatures.FirstOrDefault() : null;
        if (!ClusterAuth.TryParseTime(time, out timeMs) || !ClusterAuth.IsFresh(timeMs)) return false;

        string expected = ClusterAuth.SignResponse(_key, (int)response.StatusCode, nonce, timeMs, body);
        return ClusterAuth.SignatureMatches(signature, expected);
    }

    public void Dispose()
    {
        _http.Dispose();
        foreach ((string authority, Lazy<Task<ClusterSession>> entry) in _sessions)
        {
            if (_sessions.TryRemove(KeyValuePair.Create(authority, entry)) && entry.IsValueCreated && entry.Value.IsCompletedSuccessfully)
                entry.Value.Result.Wipe();
        }
    }
}

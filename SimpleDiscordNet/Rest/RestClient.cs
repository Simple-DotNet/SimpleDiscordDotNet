using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Models.Requests;
using SimpleDiscordNet.Entities;

namespace SimpleDiscordNet.Rest;

[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "RestClient uses JsonSerializerOptions configured with source-generated DiscordJsonContext for all known types.")]
[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "RestClient uses JsonSerializerOptions configured with source-generated DiscordJsonContext for all known types.")]
internal sealed class RestClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly JsonSerializerOptions _json;
    private readonly NativeLogger _logger;
    private readonly RateLimiter _rateLimiter;

    private const int MaxRetries = 5;
    private readonly string _baseUrl;

    /// <summary>Told about every call when it ends, for the bot's statistics. Null when nothing listens.</summary>
    internal IRestObserver? Observer { get; set; }

    private readonly ProtectedToken _token;

    /// <summary>Decides each call's server and priority, and holds it at a cap. Null sends every call as Normal.</summary>
    internal ITrafficPolicy? Traffic { get; set; }

    /// <summary>
    /// The bot the entities in replies are bound to, so their helpers act through it. Null leaves them unbound (they
    /// then use DiscordContext.Operations).
    /// </summary>
    internal Context.DiscordContextOperations? Binder { get; set; }

    private T? Bind<T>(T? value) => Binder is { } binder ? binder.Bind(value) : value;

    /// <param name="baseUrl">The prefix for every route, from <see cref="DiscordAddresses"/>. Discord's own by default.</param>
    public RestClient(HttpClient http, ProtectedToken token, JsonSerializerOptions json, NativeLogger logger, RateLimiter limiter, string baseUrl = DiscordAddresses.DefaultRest)
    {
        _token = token;
        _http = http;
        _json = json;
        _logger = logger;
        _rateLimiter = limiter;
        _baseUrl = (baseUrl ?? DiscordAddresses.DefaultRest).TrimEnd('/');

        // The token isn't put in the client's default headers, where it would sit in plain text; each call adds it
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(LibraryInfo.UserAgent);
    }

    /// <summary>
    /// Attempts to read the response body for error logging. Returns null if reading fails.
    /// </summary>
    private async Task<string?> TryReadErrorBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Debug, $"Failed to read error response body: {ex.Message}");
            return null;
        }
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, object? payload, CancellationToken ct, string? auditReason = null)
    {
        if (payload is null)
        {
            return SendCoreAsync(method, route, static () => null, auditReason, ct);
        }

        // Serialize once so a retry doesn't repeat the work
        System.Buffers.ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, payload, _json);
        }

        return SendCoreAsync(method, route, () =>
        {
            ReadOnlyMemoryContent content = new(buffer.WrittenMemory);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return content;
        }, auditReason, ct);
    }

    private Task<HttpResponseMessage> SendMultipartAsync(HttpMethod method, string route, Func<MultipartFormDataContent> contentFactory, CancellationToken ct)
        => SendCoreAsync(method, route, contentFactory, null, ct);

    /// <summary>
    /// The largest reply body a call reads, 16 MiB, counted after decompression. Discord's largest replies (a page of
    /// 1000 members, 100 messages with embeds, a full command list) are a few MiB at most. A bigger one (from a custom
    /// address, for example) throws HttpRequestException rather than being read into memory whole.
    /// </summary>
    internal const int MaxResponseBytes = 16 * 1024 * 1024;

    /// <summary>
    /// The part of an error reply's body a typed call reads, 64 KiB: it is only logged, so a longer one is cut there.
    /// Discord's error bodies are a few KiB. A raw call reads error bodies like any other, up to <see cref="MaxResponseBytes"/>.
    /// </summary>
    internal const int MaxErrorBodyBytes = 64 * 1024;

    /// <summary>
    /// Sends a request and retries 429s. Server errors are retried too, except on POST:
    /// a POST that failed with a 5xx may already have taken effect, and retrying could post a duplicate.
    /// The reply returned has its body read already, through <see cref="ReadBodyAsync"/>: within the size caps, and
    /// within the HttpClient's timeout again (HttpClient's own ends once the headers arrive).
    /// </summary>
    private async Task<HttpResponseMessage> SendCoreAsync(HttpMethod method, string route, Func<HttpContent?> contentFactory, string? auditReason, CancellationToken ct, bool raw = false)
    {
        // The address a call is sent to removes "." and ".." segments, so the route Discord got would differ from the
        // one the rate limits, the caps and the log redaction read. Every call is checked here, not only the raw ones
        if (HasDotSegment(route))
            throw new ArgumentException("The route has a \".\" or \"..\" segment, which the request address would remove.", nameof(route));
        string loggableRoute = LoggableRoute(route);
        int retryCount = 0;
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        bool noted = false;
        // Once per call, not per retry; a call dropped at its cap throws here and is not counted as sent
        RestTicket ticket = Traffic is { } traffic ? await traffic.AdmitAsync(route, ct).ConfigureAwait(false) : RestTicket.ForRoute(route);
        try
        {
            while (true)
            {
                // Acquire rate limit slot
                RateLimitHandle handle = await _rateLimiter.AcquireAsync(method, route, ticket, ct).ConfigureAwait(false);
                HttpResponseMessage res;
                try
                {
                    using HttpContent? content = contentFactory();
                    using HttpRequestMessage req = new(method, _baseUrl + route);
                    req.Headers.TryAddWithoutValidation("Authorization", _token.AuthorizationHeader());
                    req.Content = content;
                    if (auditReason is not null)
                    {
                        req.Headers.TryAddWithoutValidation("X-Audit-Log-Reason", Uri.EscapeDataString(auditReason));
                    }

                    res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                    // Update rate limit info from response headers
                    try
                    {
                        await _rateLimiter.UpdateFromResponseAsync(method, route, res).ConfigureAwait(false);
                    }
                    catch
                    {
                        res.Dispose();
                        throw;
                    }
                }
                finally
                {
                    // Released as soon as the reply's limits were read (or the call failed), not after the body or a
                    // retry's wait: for the first call to a new route, the calls waiting for its reply go from here
                    handle.Dispose();
                }

                // Handle 429 (Too Many Requests)
                if ((int)res.StatusCode == 429)
                {
                    retryCount++;

                    // Every 429 is counted and tells the limiter to wait, the last one too (the next call waits for it).
                    // The response is released even when this is cancelled or throws, so its connection goes back to the pool.
                    TimeSpan retryAfter;
                    try
                    {
                        Observer?.RateLimited(route, res.Headers.TryGetValues("X-RateLimit-Scope", out IEnumerable<string>? scope) && scope.Contains("shared"));
                        await _rateLimiter.Handle429Async(method, route, res, ct).ConfigureAwait(false);
                        retryAfter = RateLimitBucket.GetRetryAfter(res);
                    }
                    finally
                    {
                        res.Dispose();
                    }

                    if (retryCount > MaxRetries)
                    {
                        _logger.Log(LogLevel.Error, $"Rate limit retry exhausted for {loggableRoute} after {MaxRetries} attempts");
                        Observer?.Completed(route, 429, startedAt);
                        noted = true;
                        throw new RestRateLimitedException($"Rate limit retry exhausted for {loggableRoute} after {MaxRetries} attempts", retryAfter);
                    }

                    _logger.Log(LogLevel.Warning, $"Rate limited on {loggableRoute}. Retry {retryCount}/{MaxRetries} after {retryAfter.TotalSeconds:F1}s");
                    await Task.Delay(retryAfter, ct).ConfigureAwait(false);

                    // Retry the request
                    continue;
                }

                // Handle 5xx server errors with exponential backoff
                if ((int)res.StatusCode >= 500 && (int)res.StatusCode < 600 && method != HttpMethod.Post)
                {
                    retryCount++;

                    if (retryCount > MaxRetries)
                    {
                        _logger.Log(LogLevel.Error, $"Server error retry exhausted for {loggableRoute} after {MaxRetries} attempts");
                        Observer?.Completed(route, (int)res.StatusCode, startedAt);
                        noted = true;
                        return await ReadBodyAsync(res, raw, ct).ConfigureAwait(false);
                    }

                    TimeSpan backoff = TimeSpan.FromSeconds(Math.Pow(2, retryCount - 1)); // Exponential backoff: 1s, 2s, 4s, 8s, 16s
                    _logger.Log(LogLevel.Warning, $"Server error {res.StatusCode} on {loggableRoute}. Retry {retryCount}/{MaxRetries} after {backoff.TotalSeconds}s");

                    res.Dispose();
                    await Task.Delay(backoff, ct).ConfigureAwait(false);
                    continue;
                }

                Observer?.Completed(route, (int)res.StatusCode, startedAt);
                noted = true;
                return await ReadBodyAsync(res, raw, ct).ConfigureAwait(false);
            }
        }
        // Records the failure without catching it; status 0 means no answer from Discord
        catch (Exception) when (!noted && Observer is { } observer && !ct.IsCancellationRequested && Note(observer, route, startedAt))
        {
            throw;
        }
    }

    private static bool Note(IRestObserver observer, string route, long startedAt)
    {
        observer.Completed(route, 0, startedAt);
        return false;
    }

    /// <summary>
    /// Reads a route and deserializes the reply. A reply that isn't a success is logged at Error and throws
    /// HttpRequestException. With <paramref name="notFoundExpected"/> a 404 is the caller's normal "there is none" (it
    /// catches the exception and answers), so it is logged at Debug instead; every other failure stays at Error.
    /// </summary>
    public async Task<T?> GetAsync<T>(string route, CancellationToken ct, bool notFoundExpected = false)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Get, route, null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            LogLevel level = notFoundExpected && res.StatusCode == System.Net.HttpStatusCode.NotFound ? LogLevel.Debug : LogLevel.Error;
            _logger.Log(level, $"HTTP {((int)res.StatusCode)} on GET {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task PutAsync(string route, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Put, route, payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PUT {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task PostAsync(string route, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, route, payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task<T?> PatchAsync<T>(string route, object payload, CancellationToken ct, string? reason = null)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, route, payload, ct, reason).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task DeleteAsync(string route, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, route, null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task<T?> PostAsync<T>(string route, object payload, CancellationToken ct, string? reason = null)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, route, payload, ct, reason).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task PatchAsync(string route, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, route, payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// A PATCH whose JSON body the caller wrote already, for a body the serializer options can't write, such as a
    /// property that must be sent as null in one entry and left out in another.
    /// </summary>
    public async Task PatchJsonAsync(string route, ReadOnlyMemory<byte> json, CancellationToken ct, string? reason = null)
    {
        using HttpResponseMessage res = await SendCoreAsync(HttpMethod.Patch, route, () =>
        {
            ReadOnlyMemoryContent content = new(json);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return content;
        }, reason, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task PostMultipartAsync(string route, object payload, (string fileName, ReadOnlyMemory<byte> data) file, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendMultipartAsync(HttpMethod.Post, route, () => BuildMultipartContent(payload, file), ct).ConfigureAwait(false);

        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST (multipart) {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task<T?> PostMultipartAsync<T>(string route, object payload, (string fileName, ReadOnlyMemory<byte> data) file, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendMultipartAsync(HttpMethod.Post, route, () => BuildMultipartContent(payload, file), ct).ConfigureAwait(false);

        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST (multipart) {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task<T?> PostMultipartAsync<T>(string route, object payload, List<(string fileName, ReadOnlyMemory<byte> data)> files, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendMultipartAsync(HttpMethod.Post, route, () => BuildMultipartContent(payload, files), ct).ConfigureAwait(false);

        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST (multipart) {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task<T?> PatchMultipartAsync<T>(string route, object payload, List<(string fileName, ReadOnlyMemory<byte> data)> files, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendMultipartAsync(HttpMethod.Patch, route, () => BuildMultipartContent(payload, files), ct).ConfigureAwait(false);

        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH (multipart) {LoggableRoute(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    private MultipartFormDataContent BuildMultipartContent(object payload, (string fileName, ReadOnlyMemory<byte> data) file)
    {
        MultipartFormDataContent content = new();
        System.Buffers.ArrayBufferWriter<byte> jsonBuffer = new();
        using (Utf8JsonWriter writer = new(jsonBuffer))
        {
            JsonSerializer.Serialize(writer, payload, _json);
        }
        ReadOnlyMemoryContent jsonContent = new(jsonBuffer.WrittenMemory);
        jsonContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        content.Add(jsonContent, "payload_json");

        ReadOnlyMemoryContent bytesContent = new(file.data);
        bytesContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        content.Add(bytesContent, "files[0]", file.fileName);
        return content;
    }

    private MultipartFormDataContent BuildMultipartContent(object payload, List<(string fileName, ReadOnlyMemory<byte> data)> files)
    {
        MultipartFormDataContent content = new();
        System.Buffers.ArrayBufferWriter<byte> jsonBuffer = new();
        using (Utf8JsonWriter writer = new(jsonBuffer))
        {
            JsonSerializer.Serialize(writer, payload, _json);
        }
        ReadOnlyMemoryContent jsonContent = new(jsonBuffer.WrittenMemory);
        jsonContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        content.Add(jsonContent, "payload_json");

        for (int i = 0; i < files.Count; i++)
        {
            ReadOnlyMemoryContent bytesContent = new(files[i].data);
            bytesContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            content.Add(bytesContent, $"files[{i}]", files[i].fileName);
        }
        return content;
    }

    // ---- Convenience helpers for interactions & commands ----

    public Task<ApplicationInfo?> GetApplicationAsync(CancellationToken ct)
        => GetAsync<ApplicationInfo>("/oauth2/applications/@me", ct);

    // Every ID below goes through RestRoute.CheckId (digits only, not 0) before it is put in a route, so a value
    // such as "1/../2" or "1?x" can't reach another route. Interaction and webhook tokens and emoji are not IDs and
    // aren't checked here: tokens come from Discord or the app, and emoji are escaped by the caller.

    public Task PutGuildCommandsAsync(string applicationId, string guildId, ApplicationCommandDefinition[] commands, CancellationToken ct)
        => PutAsync($"/applications/{RestRoute.CheckId(applicationId)}/guilds/{RestRoute.CheckId(guildId)}/commands", commands, ct);

    public Task PostInteractionCallbackAsync(string interactionId, string token, object response, CancellationToken ct)
        => PostAsync($"/interactions/{RestRoute.CheckId(interactionId)}/{RestRoute.CheckToken(token)}/callback", response, ct);

    public Task PostWebhookFollowupAsync(string applicationId, string token, object payload, CancellationToken ct)
        => PostAsync($"/webhooks/{RestRoute.CheckId(applicationId)}/{RestRoute.CheckToken(token)}", payload, ct);

    public Task PatchWebhookOriginalAsync(string applicationId, string token, object payload, CancellationToken ct)
        => PatchAsync($"/webhooks/{RestRoute.CheckId(applicationId)}/{RestRoute.CheckToken(token)}/messages/@original", payload, ct);

    // ---- Permission management ----

    /// <summary>
    /// Edit channel permission overwrites for a user or role.
    /// </summary>
    public Task PutChannelPermissionAsync(string channelId, string overwriteId, object payload, CancellationToken ct)
        => PutAsync($"/channels/{RestRoute.CheckId(channelId)}/permissions/{RestRoute.CheckId(overwriteId)}", payload, ct);

    /// <summary>
    /// Delete a channel permission overwrite for a user or role.
    /// </summary>
    public async Task DeleteChannelPermissionAsync(string channelId, string overwriteId, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(overwriteId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/channels/{channelId}/permissions/{overwriteId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /channels/{channelId}/permissions/{overwriteId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Create a new role in a guild.
    /// </summary>
    public async Task<T?> PostGuildRoleAsync<T>(string guildId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/roles", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/roles. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Modify a role in a guild.
    /// </summary>
    public async Task<T?> PatchGuildRoleAsync<T>(string guildId, string roleId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(roleId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/roles/{roleId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/roles/{roleId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Delete a role from a guild.
    /// </summary>
    public async Task DeleteGuildRoleAsync(string guildId, string roleId, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(roleId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/guilds/{guildId}/roles/{roleId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /guilds/{guildId}/roles/{roleId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Channel management ----

    /// <summary>
    /// Create a new channel in a guild.
    /// </summary>
    public async Task<T?> PostGuildChannelAsync<T>(string guildId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/channels", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/channels. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Modify a channel.
    /// </summary>
    public async Task<T?> PatchChannelAsync<T>(string channelId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/channels/{channelId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /channels/{channelId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Delete a channel.
    /// </summary>
    public async Task DeleteChannelAsync(string channelId, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/channels/{channelId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /channels/{channelId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Message management ----

    /// <summary>
    /// Get a specific message from a channel.
    /// </summary>
    public Task<T?> GetChannelMessageAsync<T>(string channelId, string messageId, CancellationToken ct)
        => GetAsync<T>($"/channels/{RestRoute.CheckId(channelId)}/messages/{RestRoute.CheckId(messageId)}", ct);

    /// <summary>
    /// Get multiple messages from a channel. <paramref name="before"/> and <paramref name="after"/> are message IDs.
    /// </summary>
    public Task<T?> GetChannelMessagesAsync<T>(string channelId, int limit, string? before, string? after, CancellationToken ct)
    {
        string query = $"?limit={limit}";
        if (before != null) query += $"&before={RestRoute.CheckCursor(before)}";
        if (after != null) query += $"&after={RestRoute.CheckCursor(after)}";
        return GetAsync<T>($"/channels/{RestRoute.CheckId(channelId)}/messages{query}", ct);
    }

    /// <summary>
    /// Edit a message.
    /// </summary>
    public async Task<T?> PatchMessageAsync<T>(string channelId, string messageId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(messageId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/channels/{channelId}/messages/{messageId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /channels/{channelId}/messages/{messageId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    /// <summary>The largest reply body a raw call reads, 16 MiB: the same cap as every call (<see cref="MaxResponseBytes"/>).</summary>
    internal const int MaxRawResponseBytes = MaxResponseBytes;

    /// <summary>
    /// Reads a reply's body into memory and puts it back as the reply's content, so the caller reads it from there.
    /// Every reply goes through here. A success body (or any body of a raw call) of more than
    /// <see cref="MaxResponseBytes"/> throws HttpRequestException; an error body of a typed call is cut at
    /// <see cref="MaxErrorBodyBytes"/>, since it is only logged. The bytes are counted as read, after decompression,
    /// and Content-Length is checked first. The read must end within the HttpClient's timeout: a body that stalls
    /// throws TaskCanceledException (with a TimeoutException inside), as HttpClient does for headers; for an error body
    /// of a typed call, the body is left empty instead, so the call still fails with its status. The reply is disposed
    /// when this throws.
    /// </summary>
    private async Task<HttpResponseMessage> ReadBodyAsync(HttpResponseMessage res, bool raw, CancellationToken ct)
    {
        bool cut = !raw && !res.IsSuccessStatusCode;
        int max = cut ? MaxErrorBodyBytes : MaxResponseBytes;
        TimeSpan deadline = _http.Timeout;
        try
        {
            byte[] body;
            using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(deadline);
                try
                {
                    body = await ReadCappedAsync(res.Content, max, cut, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception) when (cut && !ct.IsCancellationRequested)
                {
                    body = []; // an error body that stalls or breaks: the call still fails with its status
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TaskCanceledException($"The reply's body wasn't read within {deadline.TotalSeconds:F0} seconds.",
                        new TimeoutException("The reply's body stopped arriving."));
                }
            }

            ByteArrayContent content = new(body);
            foreach (KeyValuePair<string, IEnumerable<string>> header in res.Content.Headers)
            {
                // The length is the buffered body's own; every other header (the type, for one) is kept
                if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            res.Content.Dispose();
            res.Content = content;
            return res;
        }
        catch
        {
            res.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads a body of at most <paramref name="max"/> bytes. A longer one throws HttpRequestException, or with
    /// <paramref name="cut"/> is cut to its first <paramref name="max"/> bytes.
    /// </summary>
    private static async Task<byte[]> ReadCappedAsync(HttpContent content, int max, bool cut, CancellationToken ct)
    {
        string tooLarge = $"The reply is larger than the {max / (1024 * 1024)} MiB a call reads.";
        if (!cut && content.Headers.ContentLength is long length && length > max)
            throw new HttpRequestException(tooLarge);

        await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[Math.Min(81920, max + 1)];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > max)
            {
                if (!cut) throw new HttpRequestException(tooLarge);
                buffer.Write(chunk, 0, max - (int)buffer.Length);
                break;
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// A route as it is written to a log line or an error message: tokens hidden, and line breaks and other control
    /// characters made spaces (<see cref="LogText.Body"/>), so a route the app built from outside text can't add lines to the log.
    /// </summary>
    internal static string LoggableRoute(string route) => LogText.Body(RestRoute.Redact(route));

    /// <summary>
    /// True when the route's path (before any '?') has an empty segment, such as "//". Discord's routes never do, and
    /// one would move the parts the route checks and the log redaction read.
    /// </summary>
    internal static bool HasEmptySegment(string route)
    {
        int query = route.IndexOf('?');
        return (query >= 0 ? route.AsSpan(0, query) : route.AsSpan()).Contains("//", StringComparison.Ordinal);
    }

    /// <summary>
    /// True when the route's path (before any '?') has a "." or ".." segment, written plainly or with "%2e"/"%2E" for
    /// the dots. The address the call is sent to removes such segments, so the route Discord gets would differ from the
    /// one the rate limits, the caps and the log redaction read; Discord's routes never have one.
    /// </summary>
    internal static bool HasDotSegment(string route)
    {
        int query = route.IndexOf('?');
        ReadOnlySpan<char> path = query >= 0 ? route.AsSpan(0, query) : route.AsSpan();
        foreach (Range part in path.Split('/'))
        {
            ReadOnlySpan<char> segment = path[part];
            int dots = 0;
            bool other = false;
            for (int i = 0; i < segment.Length && !other; i++)
            {
                if (segment[i] == '.') dots++;
                else if (segment[i] == '%' && i + 2 < segment.Length && segment[i + 1] == '2' && (segment[i + 2] | 0x20) == 'e') { dots++; i += 2; }
                else other = true;
            }
            if (!other && dots is 1 or 2) return true;
        }
        return false;
    }

    /// <summary>
    /// Sends a request the caller built, through the same rate limiter and retries as every other call.
    /// The route is the part after the base address and must start with '/', with no '\' and no '#' anywhere (a '#'
    /// starts a fragment, which the request address drops, so the route Discord got would differ from the one the rate
    /// limits, the caps and the log redaction read; write it as %23 if it is part of a value). Its path (the part
    /// before any '?') may have no empty segment ("//"), no "." or ".." segment (also not written as "%2e") and no
    /// "://"; the query may hold an address such as https://example.com. Error statuses are returned.
    /// The reply body is read up to <see cref="MaxRawResponseBytes"/> (16 MiB); a larger one throws HttpRequestException.
    /// A body that stops arriving ends the call within the HttpClient's timeout (TaskCanceledException).
    /// </summary>
    public Task<SimpleDiscordNet.Entities.RawRestResponse> SendRawAsync(HttpMethod method, string route, ReadOnlyMemory<byte> jsonBody, string? auditReason, CancellationToken ct)
        => SendRawAsync(method, route, jsonBody, "application/json", auditReason, ct);

    /// <summary>A raw call with a body of any type, such as a multipart upload a hosted client sent. The type is passed on as given.</summary>
    public async Task<SimpleDiscordNet.Entities.RawRestResponse> SendRawAsync(HttpMethod method, string route, ReadOnlyMemory<byte> requestBody, string? contentType, string? auditReason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (string.IsNullOrEmpty(route) || route[0] != '/' || route.Contains('\\') || route.Contains('#') || HasEmptySegment(route) || HasDotSegment(route))
            throw new ArgumentException("The route must be a path that starts with '/', with no empty segment (\"//\"), no \".\" or \"..\" segment, no '\\' and no '#' (write it as %23), for example /channels/123/messages.", nameof(route));

        using HttpResponseMessage res = await SendCoreAsync(method, route, () =>
        {
            if (requestBody.IsEmpty) return null;
            ReadOnlyMemoryContent content = new(requestBody);
            // Parsed, so a multipart boundary is kept; a type that can't be parsed falls back to JSON
            content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType ?? "application/json", out System.Net.Http.Headers.MediaTypeHeaderValue? type)
                ? type
                : new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return content;
        }, auditReason, ct, raw: true).ConfigureAwait(false);

        // Already read within the cap and the time limit; this copies it out of memory
        byte[] body = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return new SimpleDiscordNet.Entities.RawRestResponse
        {
            StatusCode = (int)res.StatusCode,
            Body = body,
            ContentType = res.Content.Headers.ContentType?.MediaType
        };
    }

    /// <summary>
    /// Reads Discord's recommended shard count and the token's session-start limit (GET /gateway/bot).
    /// </summary>
    public Task<SimpleDiscordNet.Sharding.GatewayBotResponse?> GetGatewayBotAsync(CancellationToken ct)
        => GetAsync<SimpleDiscordNet.Sharding.GatewayBotResponse>("/gateway/bot", ct);

    /// <summary>
    /// Delete a message.
    /// </summary>
    public async Task DeleteMessageAsync(string channelId, string messageId, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(messageId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/channels/{channelId}/messages/{messageId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /channels/{channelId}/messages/{messageId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Bulk delete messages (2-100 messages, not older than 14 days).
    /// </summary>
    public async Task BulkDeleteMessagesAsync(string channelId, string[] messageIds, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        BulkDeleteMessagesRequest payload = new() { messages = messageIds };
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/channels/{channelId}/messages/bulk-delete", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /channels/{channelId}/messages/bulk-delete. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Reaction management ----

    /// <summary>
    /// Add a reaction to a message.
    /// </summary>
    public async Task AddReactionAsync(string channelId, string messageId, string emoji, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(messageId);
        RestRoute.CheckEmoji(emoji);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Put, $"/channels/{channelId}/messages/{messageId}/reactions/{emoji}/@me", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PUT /channels/{channelId}/messages/{messageId}/reactions/{emoji}/@me. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Remove own reaction from a message.
    /// </summary>
    public async Task RemoveOwnReactionAsync(string channelId, string messageId, string emoji, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(messageId);
        RestRoute.CheckEmoji(emoji);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/channels/{channelId}/messages/{messageId}/reactions/{emoji}/@me", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /channels/{channelId}/messages/{messageId}/reactions/{emoji}/@me. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Remove a user's reaction from a message.
    /// </summary>
    public async Task RemoveUserReactionAsync(string channelId, string messageId, string emoji, string userId, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(messageId);
        RestRoute.CheckEmoji(emoji);
        RestRoute.CheckId(userId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/channels/{channelId}/messages/{messageId}/reactions/{emoji}/{userId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /channels/{channelId}/messages/{messageId}/reactions/{emoji}/{userId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Get users who reacted with a specific emoji.
    /// </summary>
    public Task<T?> GetReactionsAsync<T>(string channelId, string messageId, string emoji, int limit, CancellationToken ct)
        => GetAsync<T>($"/channels/{RestRoute.CheckId(channelId)}/messages/{RestRoute.CheckId(messageId)}/reactions/{RestRoute.CheckEmoji(emoji)}?limit={limit}", ct);

    /// <summary>
    /// Remove all reactions from a message.
    /// </summary>
    public async Task RemoveAllReactionsAsync(string channelId, string messageId, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(messageId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/channels/{channelId}/messages/{messageId}/reactions", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /channels/{channelId}/messages/{messageId}/reactions. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Remove all reactions for a specific emoji from a message.
    /// </summary>
    public async Task RemoveAllReactionsForEmojiAsync(string channelId, string messageId, string emoji, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(messageId);
        RestRoute.CheckEmoji(emoji);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/channels/{channelId}/messages/{messageId}/reactions/{emoji}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /channels/{channelId}/messages/{messageId}/reactions/{emoji}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Pin management ----

    /// <summary>
    /// Pin a message in a channel.
    /// </summary>
    public async Task PinMessageAsync(string channelId, string messageId, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(messageId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Put, $"/channels/{channelId}/messages/pins/{messageId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PUT /channels/{channelId}/messages/pins/{messageId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Unpin a message in a channel.
    /// </summary>
    public async Task UnpinMessageAsync(string channelId, string messageId, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(messageId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/channels/{channelId}/messages/pins/{messageId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /channels/{channelId}/messages/pins/{messageId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>The most pages of pins read for one channel: 1000 pages of 50, far more than a channel can hold.</summary>
    internal const int MaxPinPages = 1000;

    /// <summary>
    /// Gets every pinned message in a channel, following Discord's pages. Reading stops at a page whose cursor (the
    /// last pin's time) is the one the page was asked with, which a well-behaved server never sends, at a page whose
    /// last pin has no time (there is no cursor to go on from), and after <see cref="MaxPinPages"/> pages; what was
    /// read until then is returned. Entries without a message are skipped.
    /// </summary>
    public async Task<DiscordMessage[]> GetPinnedMessagesAsync(string channelId, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        List<DiscordMessage> all = [];
        string? before = null;
        for (int pages = 0; pages < MaxPinPages; pages++)
        {
            string route = $"/channels/{channelId}/messages/pins?limit=50" + (before is null ? string.Empty : $"&before={Uri.EscapeDataString(before)}");
            ChannelPinsResponse? page = await GetAsync<ChannelPinsResponse>(route, ct).ConfigureAwait(false);
            // The serializer doesn't enforce the model's non-null fields, so a reply's nulls are checked here
            if (page?.items is not { Length: > 0 } items) return all.ToArray();

            // A page that ends on the cursor it was asked with repeats what was read, and so would every page after it
            string? next = items[^1]?.pinned_at;
            if (before is not null && next is not null && SamePinCursor(before, next))
            {
                _logger.Log(LogLevel.Warning, $"Pinned messages of channel {channelId}: the reply's page didn't move on from the last one, so reading stopped.");
                return all.ToArray();
            }

            foreach (ChannelPinEntry? entry in items)
            {
                if (entry?.message is { } message) all.Add(Bind(message)!);
            }

            if (!page.has_more) return all.ToArray();
            if (string.IsNullOrWhiteSpace(next))
            {
                _logger.Log(LogLevel.Warning, $"Pinned messages of channel {channelId}: the reply's last pin had no time to go on from, so reading stopped.");
                return all.ToArray();
            }
            before = next;
        }
        _logger.Log(LogLevel.Warning, $"Pinned messages of channel {channelId}: stopped after {MaxPinPages} pages.");
        return all.ToArray();
    }

    /// <summary>True when two pin cursors are the same time (or the same text, when either isn't a time).</summary>
    private static bool SamePinCursor(string current, string next)
        => DateTimeOffset.TryParse(current, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset was)
           && DateTimeOffset.TryParse(next, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset now)
            ? now == was
            : string.Equals(current, next, StringComparison.Ordinal);

    // ---- User & Member retrieval ----

    /// <summary>
    /// Get a user by their ID.
    /// </summary>
    public Task<T?> GetUserAsync<T>(string userId, CancellationToken ct)
        => GetAsync<T>($"/users/{RestRoute.CheckId(userId)}", ct);

    /// <summary>
    /// Get a guild member by guild ID and user ID.
    /// </summary>
    public Task<T?> GetGuildMemberAsync<T>(string guildId, string userId, CancellationToken ct)
        => GetAsync<T>($"/guilds/{RestRoute.CheckId(guildId)}/members/{RestRoute.CheckId(userId)}", ct);

    /// <summary>
    /// Get a user by their ID (non-generic convenience wrapper).
    /// </summary>
    public Task<DiscordUser?> GetUserAsync(string userId, CancellationToken ct = default)
        => GetUserAsync<DiscordUser>(userId, ct);

    /// <summary>
    /// Get a guild member by guild ID and user ID (non-generic convenience wrapper).
    /// </summary>
    public Task<DiscordMember?> GetGuildMemberAsync(string guildId, string userId, CancellationToken ct = default)
        => GetGuildMemberAsync<DiscordMember>(guildId, userId, ct);

    /// <summary>
    /// Modify a guild member (non-generic convenience wrapper).
    /// </summary>
    public Task<DiscordMember?> ModifyGuildMemberAsync(string guildId, string userId, ModifyGuildMemberRequest request, CancellationToken ct = default)
        => PatchGuildMemberAsync<DiscordMember>(guildId, userId, request, ct);

    // ---- Member moderation ----

    /// <summary>
    /// Kick a member from a guild (remove guild member).
    /// </summary>
    public async Task KickMemberAsync(string guildId, string userId, CancellationToken ct, string? reason = null)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(userId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/guilds/{guildId}/members/{userId}", null, ct, reason).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /guilds/{guildId}/members/{userId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Modify a guild member (nick, roles, mute, deaf, timeout, etc).
    /// </summary>
    public async Task<T?> PatchGuildMemberAsync<T>(string guildId, string userId, object payload, CancellationToken ct, string? reason = null)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(userId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/members/{userId}", payload, ct, reason).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/members/{userId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Ban a member from a guild.
    /// </summary>
    public async Task BanMemberAsync(string guildId, string userId, int? deleteMessageDays, CancellationToken ct, string? reason = null)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(userId);
        BanMemberRequest payload = new() { delete_message_days = deleteMessageDays };
        using HttpResponseMessage res = await SendAsync(HttpMethod.Put, $"/guilds/{guildId}/bans/{userId}", payload, ct, reason).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PUT /guilds/{guildId}/bans/{userId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Gets a list of banned users in a guild.
    /// </summary>
    public Task<IEnumerable<DiscordBan>> GetGuildBansAsync(string guildId, CancellationToken ct = default)
        => GetAsync<IEnumerable<DiscordBan>>($"/guilds/{RestRoute.CheckId(guildId)}/bans", ct)!;

    /// <summary>
    /// Gets a specific ban by user ID.
    /// </summary>
    public Task<DiscordBan?> GetGuildBanAsync(string guildId, string userId, CancellationToken ct = default)
        => GetAsync<DiscordBan>($"/guilds/{RestRoute.CheckId(guildId)}/bans/{RestRoute.CheckId(userId)}", ct);

    /// <summary>
    /// Unban a user from a guild.
    /// </summary>
    public async Task UnbanMemberAsync(string guildId, string userId, CancellationToken ct, string? reason = null)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(userId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/guilds/{guildId}/bans/{userId}", null, ct, reason).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /guilds/{guildId}/bans/{userId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Gets the audit log for a guild.
    /// </summary>
    public Task<DiscordAuditLog?> GetAuditLogAsync(string guildId, ulong? userId = null, int? actionType = null, ulong? before = null, ulong? after = null, int limit = 50, CancellationToken ct = default)
    {
        var queryParams = new List<string> { $"limit={limit}" };
        if (userId.HasValue) queryParams.Add($"user_id={userId.Value}");
        if (actionType.HasValue) queryParams.Add($"action_type={actionType.Value}");
        if (before.HasValue) queryParams.Add($"before={before.Value}");
        if (after.HasValue) queryParams.Add($"after={after.Value}");

        string query = string.Join("&", queryParams);
        return GetAsync<DiscordAuditLog>($"/guilds/{RestRoute.CheckId(guildId)}/audit-logs?{query}", ct);
    }

    // ---- Role assignment ----

    /// <summary>
    /// Add a role to a guild member.
    /// </summary>
    public async Task AddMemberRoleAsync(string guildId, string userId, string roleId, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(userId);
        RestRoute.CheckId(roleId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Put, $"/guilds/{guildId}/members/{userId}/roles/{roleId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PUT /guilds/{guildId}/members/{userId}/roles/{roleId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Remove a role from a guild member.
    /// </summary>
    public async Task RemoveMemberRoleAsync(string guildId, string userId, string roleId, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(userId);
        RestRoute.CheckId(roleId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/guilds/{guildId}/members/{userId}/roles/{roleId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /guilds/{guildId}/members/{userId}/roles/{roleId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Typing indicator ----

    /// <summary>
    /// Trigger the typing indicator in a channel (lasts 10 seconds or until a message is sent).
    /// </summary>
    public async Task TriggerTypingIndicatorAsync(string channelId, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/channels/{channelId}/typing", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /channels/{channelId}/typing. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Thread operations ----

    /// <summary>
    /// Join a thread.
    /// </summary>
    public async Task JoinThreadAsync(string threadId, CancellationToken ct)
    {
        RestRoute.CheckId(threadId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Put, $"/channels/{threadId}/thread-members/@me", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PUT /channels/{threadId}/thread-members/@me. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Leave a thread.
    /// </summary>
    public async Task LeaveThreadAsync(string threadId, CancellationToken ct)
    {
        RestRoute.CheckId(threadId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/channels/{threadId}/thread-members/@me", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /channels/{threadId}/thread-members/@me. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Add a member to a thread.
    /// </summary>
    public async Task AddThreadMemberAsync(string threadId, string userId, CancellationToken ct)
    {
        RestRoute.CheckId(threadId);
        RestRoute.CheckId(userId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Put, $"/channels/{threadId}/thread-members/{userId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PUT /channels/{threadId}/thread-members/{userId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Remove a member from a thread.
    /// </summary>
    public async Task RemoveThreadMemberAsync(string threadId, string userId, CancellationToken ct)
    {
        RestRoute.CheckId(threadId);
        RestRoute.CheckId(userId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/channels/{threadId}/thread-members/{userId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /channels/{threadId}/thread-members/{userId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Global commands ----

    public Task PutGlobalCommandsAsync(string applicationId, ApplicationCommandDefinition[] commands, CancellationToken ct)
        => PutAsync($"/applications/{RestRoute.CheckId(applicationId)}/commands", commands, ct);

    // ---- Guild management ----

    public async Task<T?> PatchGuildAsync<T>(string guildId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task<T?> PostGuildPruneAsync<T>(string guildId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/prune", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/prune. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task<T?> GetGuildPruneCountAsync<T>(string guildId, int days, string[]? includeRoles, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        string query = $"?days={days}";
        if (includeRoles is not null && includeRoles.Length > 0)
        {
            foreach (string roleId in includeRoles) RestRoute.CheckId(roleId, nameof(includeRoles));
            query += "&include_roles=" + string.Join(",", includeRoles);
        }
        using HttpResponseMessage res = await SendAsync(HttpMethod.Get, $"/guilds/{guildId}/prune{query}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on GET /guilds/{guildId}/prune. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task DeleteGuildAsync(string guildId, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/users/@me/guilds/{guildId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /users/@me/guilds/{guildId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Webhook management ----

    public async Task<T?> PostChannelWebhookAsync<T>(string channelId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/channels/{channelId}/webhooks", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /channels/{channelId}/webhooks. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public Task<T?> GetChannelWebhooksAsync<T>(string channelId, CancellationToken ct)
        => GetAsync<T>($"/channels/{RestRoute.CheckId(channelId)}/webhooks", ct);

    public Task<T?> GetGuildWebhooksAsync<T>(string guildId, CancellationToken ct)
        => GetAsync<T>($"/guilds/{RestRoute.CheckId(guildId)}/webhooks", ct);

    public async Task<T?> PatchWebhookAsync<T>(string webhookId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(webhookId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/webhooks/{webhookId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /webhooks/{webhookId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task DeleteWebhookAsync(string webhookId, CancellationToken ct)
    {
        RestRoute.CheckId(webhookId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/webhooks/{webhookId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /webhooks/{webhookId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Emoji management ----

    public async Task<T?> PostGuildEmojiAsync<T>(string guildId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/emojis", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/emojis. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task<T?> PatchGuildEmojiAsync<T>(string guildId, string emojiId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(emojiId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/emojis/{emojiId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/emojis/{emojiId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task DeleteGuildEmojiAsync(string guildId, string emojiId, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(emojiId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/guilds/{guildId}/emojis/{emojiId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /guilds/{guildId}/emojis/{emojiId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Invite management ----

    public async Task<T?> PostChannelInviteAsync<T>(string channelId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/channels/{channelId}/invites", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /channels/{channelId}/invites. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public Task<T?> GetChannelInvitesAsync<T>(string channelId, CancellationToken ct)
        => GetAsync<T>($"/channels/{RestRoute.CheckId(channelId)}/invites", ct);

    public Task<T?> GetGuildInvitesAsync<T>(string guildId, CancellationToken ct)
        => GetAsync<T>($"/guilds/{RestRoute.CheckId(guildId)}/invites", ct);

    // ---- Current user management ----

    public async Task<T?> PatchCurrentUserAsync<T>(object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, "/users/@me", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /users/@me. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    // ---- Webhook message management (followup editing) ----

    public Task<T?> GetWebhookMessageAsync<T>(string webhookId, string webhookToken, string messageId, CancellationToken ct)
        => GetAsync<T>($"/webhooks/{RestRoute.CheckId(webhookId)}/{RestRoute.CheckToken(webhookToken)}/messages/{RestRoute.CheckMessageId(messageId)}", ct);

    public async Task<T?> PatchWebhookMessageAsync<T>(string webhookId, string webhookToken, string messageId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(webhookId);
        RestRoute.CheckMessageId(messageId);
        RestRoute.CheckToken(webhookToken);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/webhooks/{webhookId}/{webhookToken}/messages/{messageId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /webhooks/{webhookId}/***/messages/{messageId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task DeleteWebhookMessageAsync(string webhookId, string webhookToken, string messageId, CancellationToken ct)
    {
        RestRoute.CheckId(webhookId);
        RestRoute.CheckMessageId(messageId);
        RestRoute.CheckToken(webhookToken);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/webhooks/{webhookId}/{webhookToken}/messages/{messageId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /webhooks/{webhookId}/***/messages/{messageId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Sticker management ----

    public Task<T?> GetGuildStickersAsync<T>(string guildId, CancellationToken ct)
        => GetAsync<T>($"/guilds/{RestRoute.CheckId(guildId)}/stickers", ct);

    /// <summary>
    /// Create Guild Sticker. Discord takes this as multipart/form-data: the text fields "name", "description" and "tags",
    /// and the sticker file in the field "file" (PNG, APNG, GIF or Lottie JSON, at most 512 KiB). It doesn't take JSON.
    /// </summary>
    public async Task<T?> PostGuildStickerAsync<T>(string guildId, string name, string description, string tags, ReadOnlyMemory<byte> file, string fileName, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        using HttpResponseMessage res = await SendMultipartAsync(HttpMethod.Post, $"/guilds/{guildId}/stickers", () => BuildStickerContent(name, description, tags, file, fileName), ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/stickers. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    private static MultipartFormDataContent BuildStickerContent(string name, string description, string tags, ReadOnlyMemory<byte> file, string fileName)
    {
        MultipartFormDataContent content = new();
        content.Add(new StringContent(name), "name");
        content.Add(new StringContent(description), "description");
        content.Add(new StringContent(tags), "tags");
        ReadOnlyMemoryContent bytes = new(file);
        string extension = Path.GetExtension(fileName);
        bytes.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
            extension.Equals(".gif", StringComparison.OrdinalIgnoreCase) ? "image/gif"
            : extension.Equals(".json", StringComparison.OrdinalIgnoreCase) ? "application/json"
            : "image/png"); // .png and .apng
        content.Add(bytes, "file", fileName);
        return content;
    }

    public async Task<T?> PatchGuildStickerAsync<T>(string guildId, string stickerId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(stickerId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/stickers/{stickerId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/stickers/{stickerId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task DeleteGuildStickerAsync(string guildId, string stickerId, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(stickerId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/guilds/{guildId}/stickers/{stickerId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /guilds/{guildId}/stickers/{stickerId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Auto moderation rule management ----

    public Task<T?> GetGuildAutoModerationRulesAsync<T>(string guildId, CancellationToken ct)
        => GetAsync<T>($"/guilds/{RestRoute.CheckId(guildId)}/auto-moderation/rules", ct);

    public async Task<T?> PostGuildAutoModerationRuleAsync<T>(string guildId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/auto-moderation/rules", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/auto-moderation/rules. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task<T?> PatchGuildAutoModerationRuleAsync<T>(string guildId, string ruleId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(ruleId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/auto-moderation/rules/{ruleId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/auto-moderation/rules/{ruleId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task DeleteGuildAutoModerationRuleAsync(string guildId, string ruleId, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(ruleId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/guilds/{guildId}/auto-moderation/rules/{ruleId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /guilds/{guildId}/auto-moderation/rules/{ruleId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Stage instance management ----

    public async Task<T?> PostStageInstanceAsync<T>(object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, "/stage-instances", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /stage-instances. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task<T?> PatchStageInstanceAsync<T>(string channelId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/stage-instances/{channelId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /stage-instances/{channelId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task DeleteStageInstanceAsync(string channelId, CancellationToken ct)
    {
        RestRoute.CheckId(channelId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/stage-instances/{channelId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /stage-instances/{channelId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    // ---- Scheduled event management ----

    public async Task<T?> PostGuildScheduledEventAsync<T>(string guildId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/scheduled-events", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/scheduled-events. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task<T?> PatchGuildScheduledEventAsync<T>(string guildId, string eventId, object payload, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(eventId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/scheduled-events/{eventId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/scheduled-events/{eventId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Bind(await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false));
    }

    public async Task DeleteGuildScheduledEventAsync(string guildId, string eventId, CancellationToken ct)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(eventId);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/guilds/{guildId}/scheduled-events/{eventId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /guilds/{guildId}/scheduled-events/{eventId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    public IReadOnlyList<RateLimitBucketInfo> GetRateLimitStats() => _rateLimiter.GetAllBuckets();

    /// <summary>
    /// Get rate limit statistics for a specific bucket.
    /// </summary>
    public RateLimitBucketInfo? GetBucketStats(string bucketId) => _rateLimiter.GetBucket(bucketId);

    public void Dispose()
    {
        _rateLimiter.Dispose();
    }
}

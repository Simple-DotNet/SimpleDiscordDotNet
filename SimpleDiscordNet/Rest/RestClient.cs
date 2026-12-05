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
    /// Sends a request and retries 429s. Server errors are retried too, except on POST:
    /// a POST that failed with a 5xx may already have taken effect, and retrying could post a duplicate.
    /// </summary>
    private async Task<HttpResponseMessage> SendCoreAsync(HttpMethod method, string route, Func<HttpContent?> contentFactory, string? auditReason, CancellationToken ct)
    {
        string loggableRoute = RestRoute.Redact(route);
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
                using RateLimitHandle handle = await _rateLimiter.AcquireAsync(method, route, ticket, ct).ConfigureAwait(false);

                using HttpContent? content = contentFactory();
                using HttpRequestMessage req = new(method, _baseUrl + route);
                req.Headers.TryAddWithoutValidation("Authorization", _token.AuthorizationHeader());
                req.Content = content;
                if (auditReason is not null)
                {
                    req.Headers.TryAddWithoutValidation("X-Audit-Log-Reason", Uri.EscapeDataString(auditReason));
                }

                HttpResponseMessage res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                // Update rate limit info from response headers
                await _rateLimiter.UpdateFromResponseAsync(method, route, res).ConfigureAwait(false);

                // Handle 429 (Too Many Requests)
                if ((int)res.StatusCode == 429)
                {
                    retryCount++;

                    if (retryCount > MaxRetries)
                    {
                        _logger.Log(LogLevel.Error, $"Rate limit retry exhausted for {loggableRoute} after {MaxRetries} attempts");
                        Observer?.Completed(route, 429, startedAt);
                        noted = true;
                        res.Dispose();
                        throw new HttpRequestException($"Rate limit retry exhausted for {loggableRoute} after {MaxRetries} attempts");
                    }

                    // Update bucket with 429 information and wait
                    Observer?.RateLimited(route, res.Headers.TryGetValues("X-RateLimit-Scope", out IEnumerable<string>? scope) && scope.Contains("shared"));
                    await _rateLimiter.Handle429Async(method, route, res, ct).ConfigureAwait(false);

                    TimeSpan retryAfter = RateLimitBucket.GetRetryAfter(res);
                    _logger.Log(LogLevel.Warning, $"Rate limited on {loggableRoute}. Retry {retryCount}/{MaxRetries} after {retryAfter.TotalSeconds:F1}s");

                    res.Dispose();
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
                        return res;
                    }

                    TimeSpan backoff = TimeSpan.FromSeconds(Math.Pow(2, retryCount - 1)); // Exponential backoff: 1s, 2s, 4s, 8s, 16s
                    _logger.Log(LogLevel.Warning, $"Server error {res.StatusCode} on {loggableRoute}. Retry {retryCount}/{MaxRetries} after {backoff.TotalSeconds}s");

                    res.Dispose();
                    await Task.Delay(backoff, ct).ConfigureAwait(false);
                    continue;
                }

                Observer?.Completed(route, (int)res.StatusCode, startedAt);
                return res;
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

    public async Task<T?> GetAsync<T>(string route, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Get, route, null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on GET {RestRoute.Redact(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task PutAsync(string route, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Put, route, payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PUT {RestRoute.Redact(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task PostAsync(string route, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, route, payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST {RestRoute.Redact(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task<T?> PatchAsync<T>(string route, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, route, payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH {RestRoute.Redact(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string route, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, route, null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE {RestRoute.Redact(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task<T?> PostAsync<T>(string route, object payload, CancellationToken ct, string? reason = null)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, route, payload, ct, reason).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST {RestRoute.Redact(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task PatchAsync(string route, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, route, payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH {RestRoute.Redact(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task PostMultipartAsync(string route, object payload, (string fileName, ReadOnlyMemory<byte> data) file, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendMultipartAsync(HttpMethod.Post, route, () => BuildMultipartContent(payload, file), ct).ConfigureAwait(false);

        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST (multipart) {RestRoute.Redact(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    public async Task<T?> PostMultipartAsync<T>(string route, object payload, (string fileName, ReadOnlyMemory<byte> data) file, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendMultipartAsync(HttpMethod.Post, route, () => BuildMultipartContent(payload, file), ct).ConfigureAwait(false);

        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST (multipart) {RestRoute.Redact(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task<T?> PostMultipartAsync<T>(string route, object payload, List<(string fileName, ReadOnlyMemory<byte> data)> files, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendMultipartAsync(HttpMethod.Post, route, () => BuildMultipartContent(payload, files), ct).ConfigureAwait(false);

        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST (multipart) {RestRoute.Redact(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task<T?> PatchMultipartAsync<T>(string route, object payload, List<(string fileName, ReadOnlyMemory<byte> data)> files, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendMultipartAsync(HttpMethod.Patch, route, () => BuildMultipartContent(payload, files), ct).ConfigureAwait(false);

        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH (multipart) {RestRoute.Redact(route)}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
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

    public Task PutGuildCommandsAsync(string applicationId, string guildId, ApplicationCommandDefinition[] commands, CancellationToken ct)
        => PutAsync($"/applications/{applicationId}/guilds/{guildId}/commands", commands, ct);

    public Task PostInteractionCallbackAsync(string interactionId, string token, object response, CancellationToken ct)
        => PostAsync($"/interactions/{interactionId}/{token}/callback", response, ct);

    public Task PostWebhookFollowupAsync(string applicationId, string token, object payload, CancellationToken ct)
        => PostAsync($"/webhooks/{applicationId}/{token}", payload, ct);

    public Task PatchWebhookOriginalAsync(string applicationId, string token, object payload, CancellationToken ct)
        => PatchAsync($"/webhooks/{applicationId}/{token}/messages/@original", payload, ct);

    // ---- Permission management ----

    /// <summary>
    /// Edit channel permission overwrites for a user or role.
    /// </summary>
    public Task PutChannelPermissionAsync(string channelId, string overwriteId, object payload, CancellationToken ct)
        => PutAsync($"/channels/{channelId}/permissions/{overwriteId}", payload, ct);

    /// <summary>
    /// Delete a channel permission overwrite for a user or role.
    /// </summary>
    public async Task DeleteChannelPermissionAsync(string channelId, string overwriteId, CancellationToken ct)
    {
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
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/roles", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/roles. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Modify a role in a guild.
    /// </summary>
    public async Task<T?> PatchGuildRoleAsync<T>(string guildId, string roleId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/roles/{roleId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/roles/{roleId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Delete a role from a guild.
    /// </summary>
    public async Task DeleteGuildRoleAsync(string guildId, string roleId, CancellationToken ct)
    {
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
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/channels", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/channels. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Modify a channel.
    /// </summary>
    public async Task<T?> PatchChannelAsync<T>(string channelId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/channels/{channelId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /channels/{channelId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Delete a channel.
    /// </summary>
    public async Task DeleteChannelAsync(string channelId, CancellationToken ct)
    {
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
        => GetAsync<T>($"/channels/{channelId}/messages/{messageId}", ct);

    /// <summary>
    /// Get multiple messages from a channel.
    /// </summary>
    public Task<T?> GetChannelMessagesAsync<T>(string channelId, int limit, string? before, string? after, CancellationToken ct)
    {
        string query = $"?limit={limit}";
        if (before != null) query += $"&before={before}";
        if (after != null) query += $"&after={after}";
        return GetAsync<T>($"/channels/{channelId}/messages{query}", ct);
    }

    /// <summary>
    /// Edit a message.
    /// </summary>
    public async Task<T?> PatchMessageAsync<T>(string channelId, string messageId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/channels/{channelId}/messages/{messageId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /channels/{channelId}/messages/{messageId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a request the caller built, through the same rate limiter and retries as every other call.
    /// The route is the part after the base address and must start with '/'. Error statuses are returned.
    /// </summary>
    public Task<SimpleDiscordNet.Entities.RawRestResponse> SendRawAsync(HttpMethod method, string route, ReadOnlyMemory<byte> jsonBody, string? auditReason, CancellationToken ct)
        => SendRawAsync(method, route, jsonBody, "application/json", auditReason, ct);

    /// <summary>A raw call with a body of any type, such as a multipart upload a hosted client sent. The type is passed on as given.</summary>
    public async Task<SimpleDiscordNet.Entities.RawRestResponse> SendRawAsync(HttpMethod method, string route, ReadOnlyMemory<byte> requestBody, string? contentType, string? auditReason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (string.IsNullOrEmpty(route) || route[0] != '/' || route.Contains('\\') || route.Contains("://", StringComparison.Ordinal))
            throw new ArgumentException("The route must be a path that starts with '/', for example /channels/123/messages.", nameof(route));

        using HttpResponseMessage res = await SendCoreAsync(method, route, () =>
        {
            if (requestBody.IsEmpty) return null;
            ReadOnlyMemoryContent content = new(requestBody);
            // Parsed, so a multipart boundary is kept; a type that can't be parsed falls back to JSON
            content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType ?? "application/json", out System.Net.Http.Headers.MediaTypeHeaderValue? type)
                ? type
                : new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return content;
        }, auditReason, ct).ConfigureAwait(false);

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
        => GetAsync<T>($"/channels/{channelId}/messages/{messageId}/reactions/{emoji}?limit={limit}", ct);

    /// <summary>
    /// Remove all reactions from a message.
    /// </summary>
    public async Task RemoveAllReactionsAsync(string channelId, string messageId, CancellationToken ct)
    {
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
        using HttpResponseMessage res = await SendAsync(HttpMethod.Delete, $"/channels/{channelId}/messages/pins/{messageId}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on DELETE /channels/{channelId}/messages/pins/{messageId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Gets every pinned message in a channel, following Discord's pages.
    /// </summary>
    public async Task<DiscordMessage[]> GetPinnedMessagesAsync(string channelId, CancellationToken ct)
    {
        List<DiscordMessage> all = [];
        string? before = null;
        while (true)
        {
            string route = $"/channels/{channelId}/messages/pins?limit=50" + (before is null ? string.Empty : $"&before={Uri.EscapeDataString(before)}");
            ChannelPinsResponse? page = await GetAsync<ChannelPinsResponse>(route, ct).ConfigureAwait(false);
            if (page is null || page.items.Length == 0) return all.ToArray();

            foreach (ChannelPinEntry entry in page.items)
                all.Add(entry.message);

            if (!page.has_more) return all.ToArray();
            before = page.items[^1].pinned_at;
        }
    }

    // ---- User & Member retrieval ----

    /// <summary>
    /// Get a user by their ID.
    /// </summary>
    public Task<T?> GetUserAsync<T>(string userId, CancellationToken ct)
        => GetAsync<T>($"/users/{userId}", ct);

    /// <summary>
    /// Get a guild member by guild ID and user ID.
    /// </summary>
    public Task<T?> GetGuildMemberAsync<T>(string guildId, string userId, CancellationToken ct)
        => GetAsync<T>($"/guilds/{guildId}/members/{userId}", ct);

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
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/members/{userId}", payload, ct, reason).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/members/{userId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Ban a member from a guild.
    /// </summary>
    public async Task BanMemberAsync(string guildId, string userId, int? deleteMessageDays, CancellationToken ct, string? reason = null)
    {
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
        => GetAsync<IEnumerable<DiscordBan>>($"/guilds/{guildId}/bans", ct)!;

    /// <summary>
    /// Gets a specific ban by user ID.
    /// </summary>
    public Task<DiscordBan?> GetGuildBanAsync(string guildId, string userId, CancellationToken ct = default)
        => GetAsync<DiscordBan>($"/guilds/{guildId}/bans/{userId}", ct);

    /// <summary>
    /// Unban a user from a guild.
    /// </summary>
    public async Task UnbanMemberAsync(string guildId, string userId, CancellationToken ct, string? reason = null)
    {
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
        return GetAsync<DiscordAuditLog>($"/guilds/{guildId}/audit-logs?{query}", ct);
    }

    // ---- Role assignment ----

    /// <summary>
    /// Add a role to a guild member.
    /// </summary>
    public async Task AddMemberRoleAsync(string guildId, string userId, string roleId, CancellationToken ct)
    {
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
        => PutAsync($"/applications/{applicationId}/commands", commands, ct);

    // ---- Guild management ----

    public async Task<T?> PatchGuildAsync<T>(string guildId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task<T?> PostGuildPruneAsync<T>(string guildId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/prune", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/prune. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task<T?> GetGuildPruneCountAsync<T>(string guildId, int days, string[]? includeRoles, CancellationToken ct)
    {
        string query = $"?days={days}";
        if (includeRoles is not null && includeRoles.Length > 0)
            query += "&include_roles=" + string.Join(",", includeRoles);
        using HttpResponseMessage res = await SendAsync(HttpMethod.Get, $"/guilds/{guildId}/prune{query}", null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on GET /guilds/{guildId}/prune. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task DeleteGuildAsync(string guildId, CancellationToken ct)
    {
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
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/channels/{channelId}/webhooks", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /channels/{channelId}/webhooks. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public Task<T?> GetChannelWebhooksAsync<T>(string channelId, CancellationToken ct)
        => GetAsync<T>($"/channels/{channelId}/webhooks", ct);

    public Task<T?> GetGuildWebhooksAsync<T>(string guildId, CancellationToken ct)
        => GetAsync<T>($"/guilds/{guildId}/webhooks", ct);

    public async Task<T?> PatchWebhookAsync<T>(string webhookId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/webhooks/{webhookId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /webhooks/{webhookId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task DeleteWebhookAsync(string webhookId, CancellationToken ct)
    {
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
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/emojis", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/emojis. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task<T?> PatchGuildEmojiAsync<T>(string guildId, string emojiId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/emojis/{emojiId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/emojis/{emojiId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task DeleteGuildEmojiAsync(string guildId, string emojiId, CancellationToken ct)
    {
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
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/channels/{channelId}/invites", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /channels/{channelId}/invites. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public Task<T?> GetChannelInvitesAsync<T>(string channelId, CancellationToken ct)
        => GetAsync<T>($"/channels/{channelId}/invites", ct);

    public Task<T?> GetGuildInvitesAsync<T>(string guildId, CancellationToken ct)
        => GetAsync<T>($"/guilds/{guildId}/invites", ct);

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
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    // ---- Webhook message management (followup editing) ----

    public Task<T?> GetWebhookMessageAsync<T>(string webhookId, string webhookToken, string messageId, CancellationToken ct)
        => GetAsync<T>($"/webhooks/{webhookId}/{webhookToken}/messages/{messageId}", ct);

    public async Task<T?> PatchWebhookMessageAsync<T>(string webhookId, string webhookToken, string messageId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/webhooks/{webhookId}/{webhookToken}/messages/{messageId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /webhooks/{webhookId}/***/messages/{messageId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task DeleteWebhookMessageAsync(string webhookId, string webhookToken, string messageId, CancellationToken ct)
    {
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
        => GetAsync<T>($"/guilds/{guildId}/stickers", ct);

    public async Task<T?> PostGuildStickerAsync<T>(string guildId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/stickers", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/stickers. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task<T?> PatchGuildStickerAsync<T>(string guildId, string stickerId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/stickers/{stickerId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/stickers/{stickerId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task DeleteGuildStickerAsync(string guildId, string stickerId, CancellationToken ct)
    {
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
        => GetAsync<T>($"/guilds/{guildId}/auto-moderation/rules", ct);

    public async Task<T?> PostGuildAutoModerationRuleAsync<T>(string guildId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/auto-moderation/rules", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/auto-moderation/rules. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task<T?> PatchGuildAutoModerationRuleAsync<T>(string guildId, string ruleId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/auto-moderation/rules/{ruleId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/auto-moderation/rules/{ruleId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task DeleteGuildAutoModerationRuleAsync(string guildId, string ruleId, CancellationToken ct)
    {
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
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task<T?> PatchStageInstanceAsync<T>(string channelId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/stage-instances/{channelId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /stage-instances/{channelId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task DeleteStageInstanceAsync(string channelId, CancellationToken ct)
    {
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
        using HttpResponseMessage res = await SendAsync(HttpMethod.Post, $"/guilds/{guildId}/scheduled-events", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on POST /guilds/{guildId}/scheduled-events. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task<T?> PatchGuildScheduledEventAsync<T>(string guildId, string eventId, object payload, CancellationToken ct)
    {
        using HttpResponseMessage res = await SendAsync(HttpMethod.Patch, $"/guilds/{guildId}/scheduled-events/{eventId}", payload, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? body = await TryReadErrorBodyAsync(res, ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Error, $"HTTP {((int)res.StatusCode)} on PATCH /guilds/{guildId}/scheduled-events/{eventId}. Body: {LogText.Body(body)}");
        }
        res.EnsureSuccessStatusCode();
        await using Stream s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, _json, ct).ConfigureAwait(false);
    }

    public async Task DeleteGuildScheduledEventAsync(string guildId, string eventId, CancellationToken ct)
    {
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

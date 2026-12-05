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
}

/// <summary>A client the owner added: its name, the hash of its key, its server and its sessions.</summary>
internal sealed class HostedClient(string name, string keyHash, ulong guildId)
{
    public string Name { get; } = name;
    public string KeyHash { get; } = keyHash;
    public ulong GuildId { get; } = guildId;
    public ConcurrentDictionary<string, HostSession> Sessions { get; } = new(StringComparer.Ordinal);
    public volatile bool Removed;
}

/// <summary>
/// The built-in host: other bots (clients) connect to it as if it were Discord and run through this bot, each
/// seeing and acting on only its own server. The library does the work: it logs each client in with only its
/// server, forwards only that server's events, checks every REST call against the server, makes the client's
/// commands its server's commands (they update at once), passes its interactions through, and counts its calls
/// for that server, so caps and the fair share apply. Developers who build their own host instead point their
/// clients at it with custom addresses.
/// <example>
/// <code>
/// var bot = DiscordBot.NewBuilder().WithToken(token).WithRawMode()
///     .WithServerHosting(new ServerHostingOptions { ListenAddress = "https://+:9443/" })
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
    private readonly object _clientsLock = new();
    private readonly Dictionary<string, HostedClient> _byKey = new(StringComparer.Ordinal);
    private volatile Dictionary<ulong, HostedClient[]> _byGuild = [];
    private readonly ConcurrentDictionary<string, HostSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ulong, HostedServer> _scopes = new();
    private readonly ConcurrentDictionary<ulong, (ulong? Guild, long Expires)> _channelGuilds = new();
    private readonly ConcurrentDictionary<ulong, (ulong? Guild, long Expires)> _webhookGuilds = new();
    private readonly ConcurrentDictionary<string, (ulong? Guild, long Expires)> _inviteGuilds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (ulong Guild, long Expires)> _interactions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private HttpListener? _listener;
    private Task _listenLoop = Task.CompletedTask;
    private Task _pruneLoop = Task.CompletedTask;
    private string? _applicationId;
    private ulong _applicationIdValue;

    internal ServerHosting(ServerHostingOptions options, IHostBackend backend, NativeLogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Options = options;
        _backend = backend;
        _logger = logger;
        _guard = new HostRouteGuard(() => Volatile.Read(ref _applicationIdValue), ChannelGuildAsync, WebhookGuildAsync, InviteGuildAsync, InteractionGuild);
        _gateway = new HostGatewayHandler(this, logger);
    }

    /// <summary>The host's settings.</summary>
    public ServerHostingOptions Options { get; }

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
    /// only its hash. Several clients may share a server.
    /// Example: bot.Hosting!.AddClient(key, guildId, "Customer 42");
    /// </summary>
    public void AddClient(string clientKey, ulong guildId, string? name = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientKey);
        if (clientKey.Length < 32) throw new ArgumentException("A client key must be at least 32 characters; use ServerHosting.NewClientKey().", nameof(clientKey));
        if (guildId == 0) throw new ArgumentOutOfRangeException(nameof(guildId), "A server ID can't be 0.");
        string hash = Hash(clientKey);
        HostedClient client = new(name ?? $"Client for server {guildId}", hash, guildId);
        lock (_clientsLock)
        {
            if (!_byKey.TryAdd(hash, client)) throw new InvalidOperationException("That client key is already used.");
            RebuildGuildIndex();
        }
    }

    /// <summary>Removes a client and closes its connections. False if no client has that key.</summary>
    public bool RemoveClient(string clientKey)
    {
        ArgumentNullException.ThrowIfNull(clientKey);
        HostedClient? client;
        lock (_clientsLock)
        {
            if (!_byKey.Remove(Hash(clientKey), out client)) return false;
            client.Removed = true;
            RebuildGuildIndex();
        }
        foreach ((string id, HostSession session) in client.Sessions)
        {
            _sessions.TryRemove(id, out _);
            session.Close((WebSocketCloseStatus)4004, "Authentication failed");
        }
        if (!HasClients(client.GuildId)) _backend.Commands.RemoveClient(client.GuildId); // its commands leave the server too
        return true;
    }

    /// <summary>The clients, without their keys.</summary>
    public IReadOnlyList<HostedClientInfo> Clients
    {
        get
        {
            lock (_clientsLock)
                return _byKey.Values.Select(static c => new HostedClientInfo(c.Name, c.GuildId, c.Sessions.Values.Count(static s => s.IsConnected))).ToArray();
        }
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

    /// <summary>True if a client runs in the server.</summary>
    internal bool HasClients(ulong guildId) => _byGuild.ContainsKey(guildId);

    /// <summary>
    /// True if an interaction in the server is a hosted client's, so it goes to the client and the bot leaves it alone.
    /// Commands are the client's when it registered them; buttons, menus and modals are the client's unless the bot
    /// itself handles their ID. Everything else in a server without clients is the bot's.
    /// </summary>
    internal bool IsClientInteraction(ulong guildId, int type, ulong commandId, string? customId)
    {
        if (!HasClients(guildId)) return false;
        return type switch
        {
            2 or 4 => _backend.Commands.IsClientCommand(guildId, commandId),
            3 or 5 => customId is not null && !_backend.OwnerHandlesComponent(guildId, customId),
            _ => false,
        };
    }

    private bool IsClientInteraction(ulong guildId, JsonElement interaction)
    {
        int type = interaction.TryGetProperty("type"u8, out JsonElement t) && t.TryGetInt32(out int n) ? n : 0;
        JsonElement data = interaction.TryGetProperty("data"u8, out JsonElement d) ? d : default;
        ulong commandId = type is 2 or 4 ? JsonIds.Read(data, "id"u8) : 0;
        string? customId = type is 3 or 5 && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("custom_id"u8, out JsonElement c) ? c.GetString() : null;
        return IsClientInteraction(guildId, type, commandId, customId);
    }

    private void RebuildGuildIndex()
        => _byGuild = _byKey.Values.GroupBy(static c => c.GuildId).ToDictionary(static g => g.Key, static g => g.ToArray());

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    internal HostedClient? FindClient(string clientKey)
    {
        string hash = Hash(clientKey);
        lock (_clientsLock) return _byKey.GetValueOrDefault(hash);
    }

    // ----- Starting and stopping -----

    internal async Task StartAsync(CancellationToken ct)
    {
        _applicationId = await _backend.ApplicationIdAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _applicationIdValue, ulong.Parse(_applicationId, NumberStyles.None, CultureInfo.InvariantCulture));

        _listener = new HttpListener();
        _listener.Prefixes.Add(Sharding.ShardUrl.ToListenerPrefix(Options.ListenAddress));
        _listener.Start();
        _listenLoop = Task.Run(ListenAsync);
        _pruneLoop = Task.Run(PruneAsync);
        _logger.Log(LogLevel.Information, $"Hosting clients at {RestAddress} and {GatewayAddress}.");
    }

    /// <summary>Stops listening and closes every client connection. Clients reconnect and start new sessions when the host is back.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        foreach (HostSession session in _sessions.Values) session.Close(WebSocketCloseStatus.EndpointUnavailable, "Host stopping");
        try { _listener?.Stop(); _listener?.Close(); }
        catch (ObjectDisposedException) { }
        try { await Task.WhenAll(_listenLoop, _pruneLoop).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        foreach (HostedServer scope in _scopes.Values) scope.Stop();
    }

    private async Task ListenAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener!.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is HttpListenerException or InvalidOperationException)
            {
                _logger.Log(LogLevel.Warning, $"The host's listener failed: {ex.Message}");
                continue;
            }
            _ = Task.Run(() => HandleContextAsync(context));
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context)
    {
        string path = context.Request.Url?.AbsolutePath ?? "/";
        try
        {
            if (path.TrimEnd('/') == "/gateway" && context.Request.IsWebSocketRequest)
            {
                HttpListenerWebSocketContext socket = await context.AcceptWebSocketAsync(subProtocol: null).ConfigureAwait(false);
                await _gateway.RunAsync(socket.WebSocket, _cts.Token).ConfigureAwait(false);
                return;
            }
            if (path.StartsWith("/api/v10/", StringComparison.Ordinal))
            {
                await HandleRestAsync(context, path["/api/v10".Length..]).ConfigureAwait(false);
                return;
            }
            await WriteAsync(context.Response, 404, ErrorJson("404: Not Found", 0)).ConfigureAwait(false);
        }
        catch (Exception ex) when (_cts.IsCancellationRequested || ex is HttpListenerException or ObjectDisposedException)
        {
            // The client went away or the host is stopping
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, $"The host failed on {HostRouteGuard.ForLog(path)}: {ex.Message}", ex);
            try { await WriteAsync(context.Response, 500, ErrorJson("500: Internal Server Error", 0)).ConfigureAwait(false); }
            catch { /* Best effort */ }
        }
    }

    // ----- REST -----

    private async Task HandleRestAsync(HttpListenerContext context, string path)
    {
        HttpListenerRequest request = context.Request;
        string? auth = request.Headers["Authorization"];
        HostedClient? client = auth is not null && auth.StartsWith("Bot ", StringComparison.Ordinal) ? FindClient(auth[4..].Trim()) : null;
        if (client is null)
        {
            await WriteAsync(context.Response, 401, ErrorJson("401: Unauthorized", 0)).ConfigureAwait(false);
            return;
        }

        byte[]? body = await ReadBodyAsync(request).ConfigureAwait(false);
        if (body is null)
        {
            await WriteAsync(context.Response, 413, ErrorJson("Request entity too large", 40005)).ConfigureAwait(false);
            return;
        }

        string? reason = request.Headers["X-Audit-Log-Reason"] is { } escaped ? Uri.UnescapeDataString(escaped) : null;
        RawRestResponse reply = await CallAsync(client.GuildId, request.HttpMethod, path, request.Url?.Query ?? string.Empty, body, request.ContentType, reason, _cts.Token).ConfigureAwait(false);
        await WriteAsync(context.Response, reply.StatusCode, reply.Body, reply.ContentType).ConfigureAwait(false);
    }

    /// <summary>A REST call for one server: checked, then answered by the host or sent to Discord for that server.</summary>
    internal async Task<RawRestResponse> CallAsync(ulong guildId, string method, string path, string query, ReadOnlyMemory<byte> body, string? contentType, string? reason, CancellationToken ct)
    {
        method = method.ToUpperInvariant();
        GuardResult check = await _guard.CheckAsync(guildId, method, path, body, contentType, ct).ConfigureAwait(false);
        switch (check.Outcome)
        {
            case GuardOutcome.Deny:
                _logger.Log(LogLevel.Debug, $"Refused {method} {HostRouteGuard.ForLog(path)} for server {guildId}: {check.Reason}");
                return Json(403, ErrorJson($"Missing Access: {check.Reason}", 50001));
            case GuardOutcome.Local when check.LocalKind == HostRouteGuard.LocalCommands:
                return await _backend.Commands.ClientCallAsync(guildId, method, check.Route!, body, ct).ConfigureAwait(false);
            case GuardOutcome.Local:
                return await AnswerLocallyAsync(guildId, check.LocalKind!, ct).ConfigureAwait(false);
            default:
                return await _backend.RestAsync(guildId, new HttpMethod(method), check.Route + query, body, contentType, reason, ct).ConfigureAwait(false);
        }
    }

    private async Task<RawRestResponse> AnswerLocallyAsync(ulong guildId, string kind, CancellationToken ct)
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
            default: // the bot's servers, as the client sees them: only its own
                return await MyGuildsAsync(guildId, ct).ConfigureAwait(false);
        }
    }

    private async Task<RawRestResponse> MyGuildsAsync(ulong guildId, CancellationToken ct)
    {
        string id = guildId.ToString(CultureInfo.InvariantCulture);
        RawRestResponse guild = await _backend.RestAsync(guildId, HttpMethod.Get, $"/guilds/{id}", default, null, null, ct).ConfigureAwait(false);
        if (guild.StatusCode != 200) return Json(200, "[]"u8.ToArray());
        RawRestResponse me = await _backend.RestAsync(guildId, HttpMethod.Get, "/users/@me", default, null, null, ct).ConfigureAwait(false);
        using JsonDocument g = JsonDocument.Parse(guild.Body);
        string? botId = null;
        if (me.StatusCode == 200)
        {
            using JsonDocument user = JsonDocument.Parse(me.Body);
            botId = user.RootElement.TryGetProperty("id", out JsonElement uid) ? uid.GetString() : null;
        }
        RawRestResponse member = botId is null ? me : await _backend.RestAsync(guildId, HttpMethod.Get, $"/guilds/{id}/members/{botId}", default, null, null, ct).ConfigureAwait(false);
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

    private async Task<byte[]?> ReadBodyAsync(HttpListenerRequest request)
    {
        if (!request.HasEntityBody) return [];
        if (request.ContentLength64 > Options.MaxRequestBytes) return null;
        Stream input = request.InputStream;
        if (request.ContentLength64 >= 0)
        {
            // The usual case: one exact-size array
            byte[] body = new byte[request.ContentLength64];
            await input.ReadExactlyAsync(body, _cts.Token).ConfigureAwait(false);
            return body;
        }

        // Chunked: grow a pooled buffer, then copy out once
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        int length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (length >= Options.MaxRequestBytes) return null;
                    byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Min(length * 2, Options.MaxRequestBytes + 1));
                    buffer.AsSpan(0, length).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                int read = await input.ReadAsync(buffer.AsMemory(length), _cts.Token).ConfigureAwait(false);
                if (read == 0) break;
                length += read;
                if (length > Options.MaxRequestBytes) return null;
            }
            return buffer.AsSpan(0, length).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task WriteAsync(HttpListenerResponse response, int status, byte[] body, string? contentType = "application/json")
    {
        response.StatusCode = status;
        if (contentType is not null) response.ContentType = contentType;
        response.ContentLength64 = body.Length;
        if (body.Length > 0) await response.OutputStream.WriteAsync(body).ConfigureAwait(false);
        response.Close();
    }

    private static RawRestResponse Json(int status, byte[] body) => new() { StatusCode = status, Body = body, ContentType = "application/json" };

    private static byte[] ErrorJson(string message, int code)
        => HostPayload.Write(json => { json.WriteStartObject(); json.WriteString("message", message); json.WriteNumber("code", code); json.WriteEndObject(); });

    // ----- Lookups the guard uses: which server a channel, webhook, invite or interaction belongs to -----

    private ValueTask<ulong?> ChannelGuildAsync(ulong channelId, CancellationToken ct)
        => LookupAsync(_channelGuilds, channelId, $"/channels/{channelId.ToString(CultureInfo.InvariantCulture)}", ct);

    private ValueTask<ulong?> WebhookGuildAsync(ulong webhookId, CancellationToken ct)
        => LookupAsync(_webhookGuilds, webhookId, $"/webhooks/{webhookId.ToString(CultureInfo.InvariantCulture)}", ct);

    private async ValueTask<ulong?> InviteGuildAsync(string code, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        if (_inviteGuilds.TryGetValue(code, out (ulong? Guild, long Expires) known) && known.Expires > now) return known.Guild;
        RawRestResponse reply = await _backend.RestAsync(0, HttpMethod.Get, $"/invites/{Uri.EscapeDataString(code)}", default, null, null, ct).ConfigureAwait(false);
        ulong? guild = null;
        if (reply.StatusCode == 200)
        {
            using JsonDocument doc = JsonDocument.Parse(reply.Body);
            if (doc.RootElement.TryGetProperty("guild", out JsonElement g) && g.ValueKind == JsonValueKind.Object) guild = ReadId(g, "id"u8);
        }
        _inviteGuilds[code] = (guild, now + LookupKeepMs);
        return guild;
    }

    private async ValueTask<ulong?> LookupAsync(ConcurrentDictionary<ulong, (ulong? Guild, long Expires)> cache, ulong id, string route, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        if (cache.TryGetValue(id, out (ulong? Guild, long Expires) known) && known.Expires > now) return known.Guild;
        RawRestResponse reply = await _backend.RestAsync(0, HttpMethod.Get, route, default, null, null, ct).ConfigureAwait(false);
        ulong? guild = null;
        if (reply.StatusCode == 200)
        {
            using JsonDocument doc = JsonDocument.Parse(reply.Body);
            guild = ReadId(doc.RootElement, "guild_id"u8);
        }
        // A failed lookup isn't kept long, so a passing error doesn't lock a client out
        cache[id] = (guild, now + (reply.StatusCode is 200 or 404 ? LookupKeepMs : 5_000));
        return guild;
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
    /// Called for every dispatch on a connection's receive loop, so it only copies the event for the clients of its
    /// server, and returns at once when the server has none.
    /// </summary>
    internal void OnDispatch(string name, JsonElement data)
    {
        if (GuildOf(name, data) is not { } guildId) return;
        bool hasClients = _byGuild.TryGetValue(guildId, out HostedClient[]? clients);
        bool hasScope = _scopes.TryGetValue(guildId, out HostedServer? scope);
        if (!hasClients && !hasScope) return;
        // The bot's own commands and buttons in this server are answered by the bot, never passed to a client
        if (hasClients && name == "INTERACTION_CREATE" && !IsClientInteraction(guildId, data)) clients = null;
        if (clients is null && !hasScope) return;

        // An interaction's token lets a client reply to it, so only those passed to a client are kept
        if (clients is not null || name != "INTERACTION_CREATE") Remember(guildId, name, data);
        // The event's bytes as received: each session copies them once, into the payload it sends and keeps
        ReadOnlySpan<byte> bytes = JsonMarshal.GetRawUtf8Value(data);
        if (clients is not null)
        {
            foreach (HostedClient client in clients)
            {
                foreach (HostSession session in client.Sessions.Values) session.Dispatch(name, bytes);
            }
        }
        scope?.Enqueue(name, bytes);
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

    /// <summary>A new session for a client that just logged in, or null if the client was removed meanwhile.</summary>
    internal HostSession? NewSession(HostedClient client)
    {
        HostSession session = new(client, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), Options.ResumeBufferBytes);
        _sessions[session.Id] = session;
        client.Sessions[session.Id] = session;
        if (client.Removed) // removed while it logged in: RemoveClient may have missed this session
        {
            EndSession(session);
            return null;
        }
        return session;
    }

    internal void EndSession(HostSession session)
    {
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
    /// current, with the bot's own member. If the bot can't read the server, the client sees it as unavailable.
    /// </summary>
    internal async Task SendReadyAsync(HostSession session, CancellationToken ct)
    {
        ulong guildId = session.Client.GuildId;
        string id = guildId.ToString(CultureInfo.InvariantCulture);
        RawRestResponse me = await _backend.RestAsync(guildId, HttpMethod.Get, "/users/@me", default, null, null, ct).ConfigureAwait(false);
        if (me.StatusCode != 200) throw new InvalidOperationException($"The host couldn't read the bot's user ({me.StatusCode}).");
        using JsonDocument user = JsonDocument.Parse(me.Body);
        string botId = user.RootElement.GetProperty("id").GetString()!;

        session.Dispatch("READY", HostPayload.Write(json =>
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
        }));

        byte[]? guildCreate = await BuildGuildCreateAsync(guildId, botId, ct).ConfigureAwait(false);
        if (guildCreate is not null)
        {
            using (JsonDocument doc = JsonDocument.Parse(guildCreate)) Remember(guildId, "GUILD_CREATE", doc.RootElement);
            session.Dispatch("GUILD_CREATE", guildCreate);
        }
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
                json.WriteBoolean("large", count.TryGetInt32(out int n) && n > 250);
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
    /// Passes on a client's member request (op 8) or voice state (op 4), only for its own server, on the connection
    /// that owns the server. Anything aimed elsewhere is dropped.
    /// </summary>
    internal async Task ForwardGatewayRequestAsync(HostSession session, int opcode, JsonElement data, CancellationToken ct)
    {
        ulong guildId = session.Client.GuildId;
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("guild_id", out JsonElement target)) return;
        bool own = target.ValueKind switch
        {
            JsonValueKind.String => target.GetString() == guildId.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.Array => target.GetArrayLength() == 1 && target[0].GetString() == guildId.ToString(CultureInfo.InvariantCulture),
            _ => false,
        };
        if (!own)
        {
            _logger.Log(LogLevel.Debug, $"Dropped a gateway request (op {opcode}) from {session.Client.Name} for another server.");
            return;
        }

        byte[] payload = HostPayload.Write(json =>
        {
            json.WriteStartObject();
            foreach (JsonProperty property in data.EnumerateObject())
            {
                if (property.Name == "guild_id") json.WriteString("guild_id", guildId.ToString(CultureInfo.InvariantCulture));
                else property.WriteTo(json);
            }
            json.WriteEndObject();
        });
        try
        {
            await _backend.GatewayAsync(guildId, opcode, payload, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or WebSocketException)
        {
            _logger.Log(LogLevel.Warning, $"Couldn't pass on a gateway request from {session.Client.Name}: {ex.Message}");
        }
    }

    /// <summary>Ends sessions past the resume window and forgets ended lookups.</summary>
    private async Task PruneAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), _cts.Token).ConfigureAwait(false);
                long now = Environment.TickCount64;
                long window = (long)Options.ResumeWindow.TotalMilliseconds;
                foreach ((string id, HostSession session) in _sessions)
                {
                    if (session.DisconnectedAt != 0 && now - session.DisconnectedAt > window && _sessions.TryRemove(id, out _))
                        session.Client.Sessions.TryRemove(id, out _);
                }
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
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping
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

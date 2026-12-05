using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Serialization;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// Every server's command list: the bot's commands registered in that server (PerServer, [ServerList], ForServer),
/// merged with a hosted client's commands there. On a name clash with the bot's commands, server or global, the
/// bot's command wins and the client's is refused. Each server's list is sent in one bulk call, and not sent again
/// while it hasn't changed, so reconnects cost nothing.
/// </summary>
internal sealed class GuildCommandRegistry
{
    internal delegate Task<RawRestResponse> RestCall(ulong guildId, HttpMethod method, string route, ReadOnlyMemory<byte> body, CancellationToken ct);

    /// <summary>The fields a command is created with; the rest of what Discord returns (id, version...) isn't sent back.</summary>
    private static readonly string[] CreateFields =
        ["type", "name", "name_localizations", "description", "description_localizations", "options", "default_member_permissions", "default_permission", "nsfw"];

    private sealed class GuildState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public volatile bool Sent;
        public int LastHash;
        /// <summary>Commands the program set for this server (SetGuildCommandsAsync); null: the attribute commands.</summary>
        public ApplicationCommandDefinition[]? Custom;
        public bool CustomIncludesGenerated;
        /// <summary>The hosted client's commands, as create objects; null when not known yet.</summary>
        public List<JsonElement>? Client;
        /// <summary>The client's commands as Discord last returned them, for its reads.</summary>
        public volatile JsonElement[] ClientFull = [];
        public volatile HashSet<ulong> ClientIds = [];
        /// <summary>Client commands left out at the last send because the bot has one with the same name.</summary>
        public List<string>? Clashes;
        /// <summary>
        /// True while <see cref="Client"/> holds commands read back from Discord after a restart that the client hasn't
        /// sent again yet. They may include the bot's own commands that a new version removed, so they're kept only
        /// until the client sends its full list, or until the claim window ends.
        /// </summary>
        public bool Unclaimed;
    }

    private readonly ConcurrentDictionary<ulong, GuildState> _guilds = new();
    private readonly Func<ulong, ApplicationCommandDefinition[]> _generatedFor;
    private readonly Func<ApplicationCommandDefinition[]> _global;
    private readonly Func<ulong, bool> _isHosted;
    private readonly RestCall _rest;
    private readonly Func<CancellationToken, Task<string>> _applicationId;
    private readonly Func<IDisposable> _lowPriority;
    private readonly NativeLogger _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _claimWindow;
    private readonly Channel<ulong> _queue = Channel.CreateUnbounded<ulong>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<ulong, byte> _queued = new();

    /// <param name="generatedFor">The attribute commands for a server, already filtered to it and made server commands.</param>
    /// <param name="global">The bot's global commands, which show in every server too, so a client can't take their names.</param>
    /// <param name="isHosted">True if a hosted client runs in the server.</param>
    /// <param name="claimWindow">How long after start a hosted client has to send its list again before the commands
    /// read back from its server are removed (ServerHostingOptions.ClaimWindow).</param>
    public GuildCommandRegistry(Func<ulong, ApplicationCommandDefinition[]> generatedFor, Func<ApplicationCommandDefinition[]> global, Func<ulong, bool> isHosted, RestCall rest,
        Func<CancellationToken, Task<string>> applicationId, Func<IDisposable> lowPriority, NativeLogger logger, TimeProvider? time = null, TimeSpan? claimWindow = null)
    {
        _time = time ?? TimeProvider.System;
        _claimWindow = claimWindow ?? TimeSpan.FromMinutes(10);
        _generatedFor = generatedFor;
        _global = global;
        _isHosted = isHosted;
        _rest = rest;
        _applicationId = applicationId;
        _lowPriority = lowPriority;
        _logger = logger;
    }

    private GuildState State(ulong guildId) => _guilds.GetOrAdd(guildId, static _ => new GuildState());

    /// <summary>Queues a server's list to be sent in the background, at low priority. Repeats while queued are merged.</summary>
    public void Enqueue(ulong guildId)
    {
        if (guildId != 0 && _queued.TryAdd(guildId, 0)) _queue.Writer.TryWrite(guildId);
    }

    /// <summary>Queues every server sent before: the bot's commands changed (code added or removed while running).</summary>
    public void EnqueueKnown()
    {
        foreach (ulong guildId in _guilds.Keys) Enqueue(guildId);
    }

    /// <summary>Queues a server only if its commands were sent before, so a list change never targets a server the bot isn't in.</summary>
    public void EnqueueIfKnown(ulong guildId)
    {
        if (_guilds.ContainsKey(guildId)) Enqueue(guildId);
    }

    /// <summary>
    /// The end of the claim window: commands read back after a restart are adopted as the client's only before this.
    /// Unset (no limit) until <see cref="RunAsync"/> starts.
    /// </summary>
    internal DateTimeOffset ClaimDeadline { get; set; } = DateTimeOffset.MaxValue;

    /// <summary>
    /// The connection logged in fresh, so whoever it talks to may have restarted: the server's list is sent again even
    /// if unchanged. A client of a host uses this to claim its commands after the host restarts.
    /// </summary>
    public void SendAgain(ulong guildId)
    {
        if (_guilds.TryGetValue(guildId, out GuildState? state)) state.Sent = false;
        Enqueue(guildId);
    }

    /// <summary>The server left: its state is dropped.</summary>
    public void Forget(ulong guildId) => _guilds.TryRemove(guildId, out _);

    /// <summary>Sends queued servers one at a time, until stopped.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        ClaimDeadline = _time.GetUtcNow() + _claimWindow;
        _ = ExpireUnclaimedLaterAsync(ct);
        try
        {
            await foreach (ulong guildId in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                _queued.TryRemove(guildId, out _);
                try
                {
                    using IDisposable priority = _lowPriority();
                    RawRestResponse reply = await SyncAsync(guildId, force: false, ct).ConfigureAwait(false);
                    if (reply.StatusCode is not (200 or 204))
                        _logger.Log(LogLevel.Warning, $"Couldn't register commands in server {guildId} ({reply.StatusCode}): {LogText.Body(Encoding.UTF8.GetString(reply.Body))}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Log(LogLevel.Warning, $"Couldn't register commands in server {guildId}: {ex.Message}", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping
        }
    }

    private async Task ExpireUnclaimedLaterAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(_claimWindow, _time, ct).ConfigureAwait(false);
            await ExpireUnclaimedAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Warning, $"Couldn't remove unclaimed client commands: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The claim window ended: commands read back after a restart that no client sent again are removed (queued at
    /// low priority). They include any of the bot's own that a new version removed; a client that comes back later
    /// sends its commands again and they return at once.
    /// </summary>
    internal async Task ExpireUnclaimedAsync(CancellationToken ct)
    {
        foreach ((ulong guildId, GuildState state) in _guilds)
        {
            bool expired;
            await state.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                expired = state.Unclaimed;
                if (expired)
                {
                    state.Client = [];
                    state.Unclaimed = false;
                }
            }
            finally
            {
                state.Gate.Release();
            }
            if (expired) Enqueue(guildId);
        }
    }

    /// <summary>The program's own list for a server (SetGuildCommandsAsync), sent now.</summary>
    public async Task SetCustomAsync(ulong guildId, ApplicationCommandDefinition[] commands, bool includeGenerated, CancellationToken ct)
    {
        GuildState state = State(guildId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            state.Custom = commands;
            state.CustomIncludesGenerated = includeGenerated;
            RawRestResponse reply = await SendLockedAsync(guildId, state, force: true, ct).ConfigureAwait(false);
            if (reply.StatusCode != 200)
                throw new HttpRequestException($"Discord refused the commands for server {guildId} ({reply.StatusCode}): {LogText.Body(Encoding.UTF8.GetString(reply.Body))}", null, (System.Net.HttpStatusCode)reply.StatusCode);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    /// <summary>Sends a server's merged list if it changed since it was last sent (or always, with force).</summary>
    public async Task<RawRestResponse> SyncAsync(ulong guildId, bool force, CancellationToken ct)
    {
        GuildState state = State(guildId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SendLockedAsync(guildId, state, force, ct).ConfigureAwait(false);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    /// <summary>True if the command ID is a hosted client's command in that server.</summary>
    public bool IsClientCommand(ulong guildId, ulong commandId)
        => commandId != 0 && _guilds.TryGetValue(guildId, out GuildState? state) && state.ClientIds.Contains(commandId);

    /// <summary>The server's client was removed: its commands are taken out of the server.</summary>
    public void RemoveClient(ulong guildId)
    {
        if (!_guilds.TryGetValue(guildId, out GuildState? state)) return;
        _ = Task.Run(async () =>
        {
            await state.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                state.Client = [];
                state.ClientFull = [];
                state.ClientIds = [];
            }
            finally
            {
                state.Gate.Release();
            }
            Enqueue(guildId);
        });
    }

    // ----- A hosted client's command calls, for its own server -----

    /// <summary>
    /// A hosted client's call to its commands, already limited to its server. <paramref name="rest"/> is what follows
    /// /commands: empty for the list, or /{id}. The client sees only its own commands.
    /// </summary>
    public async Task<RawRestResponse> ClientCallAsync(ulong guildId, string method, string rest, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        string[] parts = rest.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1) return Error(403, "Command permissions aren't available through the host.", 50001);
        ulong commandId = 0;
        if (parts.Length == 1 && !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out commandId))
            return Error(404, "Unknown application command", 10063);

        GuildState state = State(guildId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await LoadClientLockedAsync(guildId, state, ct).ConfigureAwait(false)) Enqueue(guildId); // leftovers to remove
            switch (method)
            {
                case "GET" when parts.Length == 0:
                    return Json(200, WriteArray(state.ClientFull));
                case "GET":
                    return FindFull(state, commandId) is { } one ? Json(200, Bytes(one)) : Error(404, "Unknown application command", 10063);
                case "PUT" when parts.Length == 0:
                    return await ReplaceAllLockedAsync(guildId, state, body, ct).ConfigureAwait(false);
                case "POST" when parts.Length == 0:
                    return await UpsertLockedAsync(guildId, state, body, null, ct).ConfigureAwait(false);
                case "PATCH" when parts.Length == 1:
                    return FindFull(state, commandId) is { } patched
                        ? await UpsertLockedAsync(guildId, state, body, patched, ct).ConfigureAwait(false)
                        : Error(404, "Unknown application command", 10063);
                case "DELETE" when parts.Length == 1:
                    if (FindFull(state, commandId) is not { } removed) return Error(404, "Unknown application command", 10063);
                    state.Client!.RemoveAll(c => SameCommand(c, removed));
                    RawRestResponse deleted = await SendLockedAsync(guildId, state, force: true, ct).ConfigureAwait(false);
                    return deleted.StatusCode == 200 ? new RawRestResponse { StatusCode = 204, Body = [] } : deleted;
                default:
                    return Error(405, "405: Method Not Allowed", 0);
            }
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task<RawRestResponse> ReplaceAllLockedAsync(ulong guildId, GuildState state, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        List<JsonElement>? items = ParseCommands(body);
        if (items is null) return Error(400, "Invalid Form Body", 50035);
        state.Client = items; // the client's full list: what it sent is its own, anything left from before the restart goes
        state.Unclaimed = false;
        RawRestResponse reply = await SendLockedAsync(guildId, state, force: true, ct).ConfigureAwait(false);
        return reply.StatusCode == 200 ? ClientReply(state, 200, WriteArray(state.ClientFull)) : reply;
    }

    /// <summary>Creates or changes one command (Discord's POST replaces a command with the same name and type).</summary>
    private async Task<RawRestResponse> UpsertLockedAsync(ulong guildId, GuildState state, ReadOnlyMemory<byte> body, JsonElement? existing, CancellationToken ct)
    {
        JsonElement command;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return Error(400, "Invalid Form Body", 50035);
            command = existing is { } old ? Patch(old, doc.RootElement) : CreateObject(doc.RootElement);
        }
        catch (JsonException)
        {
            return Error(400, "Invalid Form Body", 50035);
        }
        if (Key(command) is not { } key) return Error(400, "Invalid Form Body", 50035);
        if (OwnerKeys(guildId, state).Contains(key))
            return Error(400, $"The command '{key.Name}' is used by the host bot in this server; rename it.", 50035);

        if (existing is { } replaced) state.Client!.RemoveAll(c => SameCommand(c, replaced));
        state.Client!.RemoveAll(c => Key(c) == key);
        state.Client.Add(command);
        RawRestResponse reply = await SendLockedAsync(guildId, state, force: true, ct).ConfigureAwait(false);
        if (reply.StatusCode != 200) return reply;
        JsonElement? saved = state.ClientFull.Cast<JsonElement?>().FirstOrDefault(c => Key(c!.Value) == key);
        return saved is { } s ? Json(existing is null ? 201 : 200, Bytes(s)) : Error(500, "500: Internal Server Error", 0);
    }

    /// <summary>
    /// Before the first change after a restart the client's commands aren't known: they are read from the server, as
    /// every command there that isn't the bot's own, and kept as unclaimed: they keep working and go to the client
    /// until it sends its full list (which replaces them) or the claim window ends (which removes them). Read after
    /// the window, they are removed at once.
    /// </summary>
    /// <returns>True if commands were found after the window, so the server's list must be sent to remove them.</returns>
    private async Task<bool> LoadClientLockedAsync(ulong guildId, GuildState state, CancellationToken ct)
    {
        if (state.Client is not null) return false;
        string app = await _applicationId(ct).ConfigureAwait(false);
        RawRestResponse current = await _rest(guildId, HttpMethod.Get, Route(app, guildId), default, ct).ConfigureAwait(false);
        if (current.StatusCode != 200)
            throw new HttpRequestException($"Couldn't read the commands of server {guildId} ({current.StatusCode}).", null, (System.Net.HttpStatusCode)current.StatusCode);

        HashSet<(string, int)> owner = OwnerKeys(guildId, state);
        List<JsonElement> client = [];
        List<JsonElement> full = [];
        using (JsonDocument doc = JsonDocument.Parse(current.Body))
        {
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (Key(item) is not { } key || owner.Contains(key)) continue;
                client.Add(CreateObject(item));
                full.Add(item.Clone());
            }
        }
        if (_time.GetUtcNow() >= ClaimDeadline)
        {
            state.Client = [];
            SetClientFull(state, []);
            return client.Count > 0;
        }
        state.Client = client;
        state.Unclaimed = client.Count > 0;
        SetClientFull(state, full);
        return false;
    }

    // ----- Building and sending a server's list -----

    private ApplicationCommandDefinition[] OwnerCommands(ulong guildId, GuildState state)
        => state.Custom is null ? _generatedFor(guildId)
            : state.CustomIncludesGenerated ? [.. _generatedFor(guildId), .. state.Custom]
            : state.Custom;

    /// <summary>The names the bot uses in this server: its commands there and its global ones.</summary>
    private HashSet<(string, int)> OwnerKeys(ulong guildId, GuildState state)
        => OwnerCommands(guildId, state).Concat(_global()).Select(static c => (c.name, c.type == 0 ? 1 : c.type)).ToHashSet();

    private async Task<RawRestResponse> SendLockedAsync(ulong guildId, GuildState state, bool force, CancellationToken ct)
    {
        if (_isHosted(guildId)) await LoadClientLockedAsync(guildId, state, ct).ConfigureAwait(false);

        ApplicationCommandDefinition[] owner = OwnerCommands(guildId, state);
        HashSet<(string, int)> ownerKeys = OwnerKeys(guildId, state);
        List<string>? clashes = null;

        ArrayBufferWriter<byte> buffer = new(4096);
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartArray();
            foreach (ApplicationCommandDefinition command in owner)
                JsonSerializer.Serialize(json, command, DiscordJsonContext.Default.ApplicationCommandDefinition);
            foreach (JsonElement command in state.Client ?? [])
            {
                if (Key(command) is { } key && ownerKeys.Contains(key)) { (clashes ??= []).Add(key.Item1); continue; } // the bot wins
                command.WriteTo(json);
            }
            json.WriteEndArray();
        }

        int hash = HashOf(buffer.WrittenSpan);
        if (!force && state.Sent && hash == state.LastHash) return new RawRestResponse { StatusCode = 204, Body = [] };

        string app = await _applicationId(ct).ConfigureAwait(false);
        RawRestResponse reply = await _rest(guildId, HttpMethod.Put, Route(app, guildId), buffer.WrittenMemory, ct).ConfigureAwait(false);
        if (reply.StatusCode != 200) return reply;
        state.Sent = true;
        state.LastHash = hash;

        // Discord returns the server's whole list: everything not the bot's is the client's
        List<JsonElement> full = [];
        using (JsonDocument doc = JsonDocument.Parse(reply.Body))
        {
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (Key(item) is { } key && !ownerKeys.Contains(key)) full.Add(item.Clone());
            }
        }
        SetClientFull(state, full);
        state.Clashes = clashes;
        return reply;
    }

    private static void SetClientFull(GuildState state, List<JsonElement> full)
    {
        HashSet<ulong> ids = [];
        foreach (JsonElement item in full)
        {
            if (JsonIds.Read(item, "id"u8) is var id and not 0) ids.Add(id);
        }
        state.ClientFull = [.. full];
        state.ClientIds = ids;
    }

    /// <summary>The reply to a client's change: an error naming any of its commands the bot's own won over.</summary>
    private static RawRestResponse ClientReply(GuildState state, int status, byte[] body)
        => state.Clashes is { Count: > 0 } clashes
            ? Error(400, $"These commands are used by the host bot in this server and weren't added; rename them: {string.Join(", ", clashes)}. The others were added.", 50035)
            : Json(status, body);

    private static int HashOf(ReadOnlySpan<byte> bytes)
    {
        HashCode hash = new();
        hash.AddBytes(bytes);
        return hash.ToHashCode();
    }

    private static string Route(string app, ulong guildId) => $"/applications/{app}/guilds/{guildId.ToString(CultureInfo.InvariantCulture)}/commands";

    // ----- JSON helpers -----

    private static (string Name, int Type)? Key(JsonElement command)
    {
        if (command.ValueKind != JsonValueKind.Object || !command.TryGetProperty("name"u8, out JsonElement name) || name.ValueKind != JsonValueKind.String) return null;
        int type = command.TryGetProperty("type"u8, out JsonElement t) && t.TryGetInt32(out int n) ? n : 1;
        return (name.GetString()!, type);
    }

    private static bool SameCommand(JsonElement a, JsonElement b) => Key(a) == Key(b);

    private static JsonElement? FindFull(GuildState state, ulong commandId)
    {
        foreach (JsonElement item in state.ClientFull)
        {
            if (JsonIds.Read(item, "id"u8) == commandId) return item;
        }
        return null;
    }

    private static List<JsonElement>? ParseCommands(ReadOnlyMemory<byte> body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            List<JsonElement> items = [];
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (Key(item) is null) return null;
                items.Add(CreateObject(item));
            }
            return items;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Only the fields a server command is created with, so nothing else is passed on.</summary>
    private static JsonElement CreateObject(JsonElement command)
    {
        ArrayBufferWriter<byte> buffer = new(512);
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartObject();
            foreach (string field in CreateFields)
            {
                if (command.TryGetProperty(field, out JsonElement value)) { json.WritePropertyName(field); value.WriteTo(json); }
            }
            json.WriteEndObject();
        }
        using JsonDocument doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    /// <summary>A PATCH: the existing command with the sent fields replaced.</summary>
    private static JsonElement Patch(JsonElement existing, JsonElement changes)
    {
        ArrayBufferWriter<byte> buffer = new(512);
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartObject();
            foreach (string field in CreateFields)
            {
                if (changes.TryGetProperty(field, out JsonElement value) || existing.TryGetProperty(field, out value))
                {
                    json.WritePropertyName(field);
                    value.WriteTo(json);
                }
            }
            json.WriteEndObject();
        }
        using JsonDocument doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static byte[] WriteArray(JsonElement[] items)
    {
        ArrayBufferWriter<byte> buffer = new(1024);
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartArray();
            foreach (JsonElement item in items) item.WriteTo(json);
            json.WriteEndArray();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] Bytes(JsonElement item) => Encoding.UTF8.GetBytes(item.GetRawText());

    private static RawRestResponse Json(int status, byte[] body) => new() { StatusCode = status, Body = body, ContentType = "application/json" };

    private static RawRestResponse Error(int status, string message, int code)
    {
        ArrayBufferWriter<byte> buffer = new(128);
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartObject();
            json.WriteString("message", message);
            json.WriteNumber("code", code);
            json.WriteEndObject();
        }
        return Json(status, buffer.WrittenSpan.ToArray());
    }
}

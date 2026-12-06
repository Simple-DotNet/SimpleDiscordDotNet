using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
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
        public byte[]? LastHash; // SHA-256 of the last list Discord accepted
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
        /// The commands in <see cref="Client"/> read back from Discord after a restart that the client hasn't sent
        /// again yet (name and type); null when there are none. They may include the bot's own commands that a new
        /// version removed, so they're kept only until the client sends its full list or sends them one by one, or
        /// until the claim window ends. A command the client creates after the restart is never in this set.
        /// </summary>
        public HashSet<(string Name, int Type)>? Unclaimed;
        /// <summary>1 from <see cref="RemoveClient"/> until the removed client's commands are taken out under the gate.</summary>
        public int ClearPending;
    }

    /// <summary>A failed send (timeout, network error, Discord's 5xx) is tried again this many times, with longer waits.</summary>
    internal const int MaxRetries = 8;
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(10);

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
    /// <summary>Failed sends in a row, per server, for the wait before the next try.</summary>
    private readonly ConcurrentDictionary<ulong, int> _failures = new();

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

    /// <summary>
    /// Queues a server's list to be sent in the background, at low priority. Repeats while queued are merged. The server
    /// is remembered from now on; one forgotten (<see cref="Forget"/>) before its turn comes is skipped.
    /// </summary>
    public void Enqueue(ulong guildId)
    {
        if (guildId == 0) return;
        State(guildId);
        if (_queued.TryAdd(guildId, 0)) _queue.Writer.TryWrite(guildId);
    }

    /// <summary>
    /// A server arrived while the bot has nothing to send there (no attribute commands yet). It is remembered, so
    /// commands added later (<see cref="EnqueueKnown"/>) reach it. A server with a hosted client is queued at once, so
    /// the client's commands are read back and its interactions go to it.
    /// </summary>
    public void Arrived(ulong guildId)
    {
        if (guildId == 0) return;
        State(guildId);
        if (_isHosted(guildId)) Enqueue(guildId);
    }

    /// <summary>Queues every server sent before or seen arriving: the bot's commands changed (code added or removed while running).</summary>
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
    public void Forget(ulong guildId)
    {
        _guilds.TryRemove(guildId, out _);
        _failures.TryRemove(guildId, out _);
    }

    /// <summary>
    /// Sends queued servers one at a time, until stopped. A send that fails on the way (a timeout, a network error,
    /// Discord's 5xx) is tried again later; only stopping ends the loop.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        ClaimDeadline = _time.GetUtcNow() + _claimWindow;
        _ = ExpireUnclaimedLaterAsync(ct);
        try
        {
            await foreach (ulong guildId in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                _queued.TryRemove(guildId, out _);
                // Forgotten while queued (the bot left the server): nothing to send, and its state isn't made again
                if (!_guilds.TryGetValue(guildId, out GuildState? state)) continue;
                bool retry;
                try
                {
                    using IDisposable priority = _lowPriority();
                    RawRestResponse reply = await SyncAsync(guildId, state, force: false, ct).ConfigureAwait(false);
                    retry = reply.StatusCode >= 500;
                    if (reply.StatusCode is not (200 or 204))
                        _logger.Log(LogLevel.Warning, $"Couldn't register commands in server {guildId} ({reply.StatusCode}): {LogText.Body(Encoding.UTF8.GetString(reply.Body))}");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // An HttpClient timeout is a TaskCanceledException too: a failed send, not a stop
                    retry = true;
                    _logger.Log(LogLevel.Warning, $"Couldn't register commands in server {guildId}: {ex.Message}", ex);
                }
                if (retry) RetryLater(guildId, ct);
                else _failures.TryRemove(guildId, out _);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping
        }
    }

    /// <summary>Wait before try number <paramref name="attempt"/> (1 for the first retry): 30 s, doubling, at most 10 min.</summary>
    internal static TimeSpan RetryDelay(int attempt)
    {
        TimeSpan delay = FirstRetry;
        for (int i = 1; i < attempt && delay < LongestRetry; i++) delay += delay;
        return delay < LongestRetry ? delay : LongestRetry;
    }

    private void RetryLater(ulong guildId, CancellationToken ct)
    {
        int attempt = _failures.AddOrUpdate(guildId, 1, static (_, n) => n + 1);
        if (attempt > MaxRetries)
        {
            _failures.TryRemove(guildId, out _);
            _logger.Log(LogLevel.Warning, $"Gave up registering commands in server {guildId} after {MaxRetries} retries. They are sent again when the server arrives again or the bot's commands change.");
            return;
        }
        _ = EnqueueLaterAsync(guildId, RetryDelay(attempt), ct);
    }

    private async Task EnqueueLaterAsync(ulong guildId, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            if (_guilds.ContainsKey(guildId)) Enqueue(guildId); // not if the bot left the server meanwhile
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
    /// sends its commands again and they return at once. Commands a client created or sent since the restart stay.
    /// </summary>
    internal async Task ExpireUnclaimedAsync(CancellationToken ct)
    {
        foreach ((ulong guildId, GuildState state) in _guilds)
        {
            bool expired;
            await state.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                expired = state.Unclaimed is { Count: > 0 };
                if (expired)
                {
                    HashSet<(string, int)> unclaimed = state.Unclaimed!;
                    state.Client?.RemoveAll(c => Key(c) is { } key && unclaimed.Contains(key));
                }
                state.Unclaimed = null;
            }
            finally
            {
                state.Gate.Release();
            }
            if (expired) Enqueue(guildId);
        }
    }

    /// <summary>
    /// The program's own list for a server (SetGuildCommandsAsync), sent now. It is kept only if Discord accepts it:
    /// a refused list leaves the server's list as it was, so it isn't sent again with later changes.
    /// </summary>
    public async Task SetCustomAsync(ulong guildId, ApplicationCommandDefinition[] commands, bool includeGenerated, CancellationToken ct)
    {
        GuildState state = State(guildId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ListChange change = new() { SetsCustom = true, Custom = commands, CustomIncludesGenerated = includeGenerated };
            RawRestResponse reply = await SendLockedAsync(guildId, state, force: true, ct, change).ConfigureAwait(false);
            if (reply.StatusCode != 200)
                throw new HttpRequestException($"Discord refused the commands for server {guildId} ({reply.StatusCode}): {LogText.Body(Encoding.UTF8.GetString(reply.Body))}", null, (System.Net.HttpStatusCode)reply.StatusCode);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    /// <summary>Sends a server's merged list if it changed since it was last sent (or always, with force).</summary>
    public Task<RawRestResponse> SyncAsync(ulong guildId, bool force, CancellationToken ct) => SyncAsync(guildId, State(guildId), force, ct);

    private async Task<RawRestResponse> SyncAsync(ulong guildId, GuildState state, bool force, CancellationToken ct)
    {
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

    /// <summary>True if the command ID is a hosted client's command in that server. See the overload with the name.</summary>
    public bool IsClientCommand(ulong guildId, ulong commandId) => IsClientCommand(guildId, commandId, null, 1);

    /// <summary>
    /// True if the command is a hosted client's command in that server. Once the server's commands are known, by ID.
    /// Before that (just after a restart, until the server's list is read), by name: a command that isn't the bot's
    /// own there (server or global, <paramref name="name"/> and <paramref name="type"/> from the interaction) is the
    /// client's, the same rule that reading the list back applies. The server is queued, so its list is read soon.
    /// </summary>
    public bool IsClientCommand(ulong guildId, ulong commandId, string? name, int type)
    {
        if (commandId == 0) return false;
        _guilds.TryGetValue(guildId, out GuildState? state);
        if (state is not null && Volatile.Read(ref state.Client) is not null) return state.ClientIds.Contains(commandId);
        Enqueue(guildId);
        return name is not null && !OwnerKeys(guildId, state).Contains((name, type == 0 ? 1 : type));
    }

    /// <summary>The server's client was removed: its commands are taken out of the server.</summary>
    public void RemoveClient(ulong guildId) => _ = RemoveClientAsync(guildId);

    /// <summary>
    /// <see cref="RemoveClient"/>, with the background part to wait on. The removal is marked before this returns, so
    /// any later call for the server (a new client sending its list) takes the old commands out first, and the
    /// background part, if it runs after that call, finds nothing left to clear.
    /// </summary>
    internal Task RemoveClientAsync(ulong guildId)
    {
        if (!_guilds.TryGetValue(guildId, out GuildState? state)) return Task.CompletedTask;
        Volatile.Write(ref state.ClearPending, 1);
        return Task.Run(async () =>
        {
            await state.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                ClearRemovedClientLocked(state);
            }
            finally
            {
                state.Gate.Release();
            }
            Enqueue(guildId);
        });
    }

    /// <summary>Takes a removed client's commands out of the state, once, if <see cref="RemoveClient"/> marked it. Call with the gate held.</summary>
    private static void ClearRemovedClientLocked(GuildState state)
    {
        if (Interlocked.Exchange(ref state.ClearPending, 0) == 0) return;
        state.Unclaimed = null;
        SetClientFull(state, []);
        Volatile.Write(ref state.Client, []);
    }

    // ----- A hosted client's command calls, for its own server -----

    /// <summary>
    /// A hosted client's call to its commands, already limited to its server. <paramref name="rest"/> is what follows
    /// /commands: empty for the list, or /{id}; /permissions, /{id}/permissions and any longer route are answered 403.
    /// The client sees only its own commands. <paramref name="discordReply"/>,
    /// when given, is told the status of each of Discord's replies to the calls made for it (reading the server's list,
    /// sending it), so the host can count refusals against the client. <paramref name="clientRemoved"/>, when given, says
    /// whether the calling client has been removed: asked once the call has its turn on the server (a removal may come
    /// while it waits), and a call from a removed client is answered 401 and sends nothing, so it can't put a command
    /// back into a server the removal just cleared.
    /// </summary>
    public async Task<RawRestResponse> ClientCallAsync(ulong guildId, string method, string rest, ReadOnlyMemory<byte> body, CancellationToken ct, Action<int>? discordReply = null,
        Func<bool>? clientRemoved = null)
    {
        string[] parts = rest.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        // /permissions (the server's permissions for every command) and /{id}/permissions (one command's) get the same answer
        if (parts.Length > 1 || (parts.Length == 1 && string.Equals(parts[0], "permissions", StringComparison.Ordinal)))
            return Error(403, "Command permissions aren't available through the host.", 50001);
        ulong commandId = 0;
        if (parts.Length == 1 && !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out commandId))
            return Error(404, "Unknown application command", 10063);

        GuildState state = State(guildId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (clientRemoved?.Invoke() == true) return Error(401, "401: Unauthorized", 0);
            ClearRemovedClientLocked(state); // a client removed before this call: its commands go first
            if (await LoadClientLockedAsync(guildId, state, ct, discordReply).ConfigureAwait(false)) Enqueue(guildId); // leftovers to remove
            switch (method)
            {
                case "GET" when parts.Length == 0:
                    return Json(200, WriteArray(state.ClientFull));
                case "GET":
                    return FindFull(state, commandId) is { } one ? Json(200, Bytes(one)) : Error(404, "Unknown application command", 10063);
                case "PUT" when parts.Length == 0:
                    return await ReplaceAllLockedAsync(guildId, state, body, ct, discordReply).ConfigureAwait(false);
                case "POST" when parts.Length == 0:
                    return await UpsertLockedAsync(guildId, state, body, null, ct, discordReply).ConfigureAwait(false);
                case "PATCH" when parts.Length == 1:
                    return FindFull(state, commandId) is { } patched
                        ? await UpsertLockedAsync(guildId, state, body, patched, ct, discordReply).ConfigureAwait(false)
                        : Error(404, "Unknown application command", 10063);
                case "DELETE" when parts.Length == 1:
                    if (FindFull(state, commandId) is not { } removed) return Error(404, "Unknown application command", 10063);
                    ListChange deletion = ClientChange(state);
                    deletion.Client!.RemoveAll(c => SameCommand(c, removed));
                    Claim(ref deletion.Unclaimed, Key(removed));
                    RawRestResponse deleted = await SendLockedAsync(guildId, state, force: true, ct, deletion, discordReply).ConfigureAwait(false);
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

    private async Task<RawRestResponse> ReplaceAllLockedAsync(ulong guildId, GuildState state, ReadOnlyMemory<byte> body, CancellationToken ct, Action<int>? discordReply)
    {
        List<JsonElement>? items = ParseCommands(body);
        if (items is null) return Error(400, "Invalid Form Body", 50035);
        // The client's full list: what it sent is its own, anything left from before the restart goes. Kept only if
        // Discord accepts it, so a refused list doesn't stay in later sends
        ListChange change = new() { SetsClient = true, Client = items, Unclaimed = null, FromClient = true };
        RawRestResponse reply = await SendLockedAsync(guildId, state, force: true, ct, change, discordReply).ConfigureAwait(false);
        return reply.StatusCode == 200 ? ClientReply(state, 200, WriteArray(state.ClientFull)) : reply;
    }

    /// <summary>A change to the client's commands, starting from copies of its current list and unclaimed set.</summary>
    private static ListChange ClientChange(GuildState state) => new()
    {
        SetsClient = true,
        Client = [.. state.Client ?? []],
        Unclaimed = state.Unclaimed is { } unclaimed ? [.. unclaimed] : null,
        FromClient = true
    };

    /// <summary>
    /// Creates or changes one command. Discord's POST replaces a command with the same name and type, and answers 200
    /// when it did, 201 when the command is new; so does this. A PATCH that renames a command onto the name and type of
    /// another command of the client's is answered 400 (50035) and changes nothing.
    /// </summary>
    private async Task<RawRestResponse> UpsertLockedAsync(ulong guildId, GuildState state, ReadOnlyMemory<byte> body, JsonElement? existing, CancellationToken ct, Action<int>? discordReply)
    {
        // JSON is UTF-8: text that isn't is refused whole (parsing lets it through, and copying a command would write a replacement character in its place)
        if (!System.Text.Unicode.Utf8.IsValid(body.Span)) return Error(400, "Invalid Form Body", 50035);
        JsonElement command;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return Error(400, "Invalid Form Body", 50035);
            command = existing is { } old ? Patch(old, doc.RootElement) : CreateObject(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // Not JSON, or text that isn't valid UTF-8 or has half of a surrogate pair: what Discord answers 400 to
            return Error(400, "Invalid Form Body", 50035);
        }
        if (Key(command) is not { } key) return Error(400, "Invalid Form Body", 50035);
        if (OwnerKeys(guildId, state).Contains(key))
            return Error(400, $"The command '{key.Name}' is used by the host bot in this server; rename it.", 50035);

        // A POST over a command of the client's with the same name and type replaces it, as Discord's does
        bool overwrites = existing is not null || state.ClientFull.Any(c => Key(c) == key);
        // Made on copies, kept only if Discord accepts the list, so a refused command doesn't stay in later sends
        ListChange change = ClientChange(state);
        if (existing is { } replaced)
        {
            change.Client!.RemoveAll(c => SameCommand(c, replaced));
            Claim(ref change.Unclaimed, Key(replaced)); // a PATCH may rename: the old name's command is gone from the list
            // A PATCH renaming onto another command of the client's: Discord's names are unique, so it is refused
            // (a POST replaces a command of that name; a PATCH doesn't delete another one)
            if (change.Client.Any(c => Key(c) == key)) return Error(400, "Invalid Form Body", 50035);
        }
        change.Client!.RemoveAll(c => Key(c) == key);
        change.Client.Add(command);
        Claim(ref change.Unclaimed, key); // the client sent it since the restart: its own, so the claim window doesn't remove it
        RawRestResponse reply = await SendLockedAsync(guildId, state, force: true, ct, change, discordReply).ConfigureAwait(false);
        if (reply.StatusCode != 200) return reply;
        JsonElement? saved = state.ClientFull.Cast<JsonElement?>().FirstOrDefault(c => Key(c!.Value) == key);
        return saved is { } s ? Json(overwrites ? 200 : 201, Bytes(s)) : Error(500, "500: Internal Server Error", 0);
    }

    /// <summary>
    /// Before the first change after a restart the client's commands aren't known: they are read from the server, as
    /// every command there that isn't the bot's own, and kept as unclaimed: they keep working and go to the client
    /// until it sends its full list (which replaces them) or the claim window ends (which removes them). Read after
    /// the window, they are removed at once.
    /// </summary>
    /// <returns>True if commands were found after the window, so the server's list must be sent to remove them.</returns>
    private async Task<bool> LoadClientLockedAsync(ulong guildId, GuildState state, CancellationToken ct, Action<int>? discordReply = null)
    {
        if (state.Client is not null) return false;
        string app = await _applicationId(ct).ConfigureAwait(false);
        RawRestResponse current = await _rest(guildId, HttpMethod.Get, Route(app, guildId), default, ct).ConfigureAwait(false);
        discordReply?.Invoke(current.StatusCode);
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
        // The IDs are set before Client, which IsClientCommand reads without the lock to know the list is loaded
        if (_time.GetUtcNow() >= ClaimDeadline)
        {
            SetClientFull(state, []);
            state.Unclaimed = null;
            Volatile.Write(ref state.Client, []);
            return client.Count > 0;
        }
        SetClientFull(state, full);
        state.Unclaimed = client.Count > 0 ? [.. client.Select(static c => Key(c)!.Value)] : null;
        Volatile.Write(ref state.Client, client);
        return false;
    }

    /// <summary>The client sent this command since the restart, so it is no longer one read back and unclaimed.</summary>
    private static void Claim(ref HashSet<(string Name, int Type)>? unclaimed, (string, int)? key)
    {
        if (key is { } k && unclaimed is { } set && set.Remove(k) && set.Count == 0) unclaimed = null;
    }

    // ----- Building and sending a server's list -----

    /// <summary>
    /// A change to a server's list that is kept only once Discord accepts the list (200). A refused list leaves the
    /// state as it was, so a refused command isn't sent again with every later change.
    /// </summary>
    private sealed class ListChange
    {
        public bool SetsCustom;
        public ApplicationCommandDefinition[]? Custom;
        public bool CustomIncludesGenerated;
        public bool SetsClient;
        public List<JsonElement>? Client;
        public HashSet<(string Name, int Type)>? Unclaimed;
        /// <summary>A hosted client's own change: refused before sending if the list would be longer than Discord allows.</summary>
        public bool FromClient;
    }

    /// <summary>Discord's limits on a server's commands: 100 slash, 15 user-menu and 15 message-menu commands.</summary>
    private static int? LimitFor(int type) => type switch
    {
        1 => 100,
        2 or 3 => 15,
        _ => null
    };

    private ApplicationCommandDefinition[] OwnerCommands(ulong guildId, GuildState? state)
        => OwnerCommands(guildId, state?.Custom, state?.CustomIncludesGenerated ?? false);

    private ApplicationCommandDefinition[] OwnerCommands(ulong guildId, ApplicationCommandDefinition[]? custom, bool includesGenerated)
        => custom is null ? _generatedFor(guildId)
            : includesGenerated ? [.. _generatedFor(guildId), .. custom]
            : custom;

    /// <summary>The names the bot uses in this server: its commands there and its global ones.</summary>
    private HashSet<(string, int)> OwnerKeys(ulong guildId, GuildState? state) => OwnerKeys(OwnerCommands(guildId, state));

    private HashSet<(string, int)> OwnerKeys(ApplicationCommandDefinition[] owner)
        => owner.Concat(_global()).Select(static c => (c.name, c.type == 0 ? 1 : c.type)).ToHashSet();

    private async Task<RawRestResponse> SendLockedAsync(ulong guildId, GuildState state, bool force, CancellationToken ct, ListChange? change = null, Action<int>? discordReply = null)
    {
        ClearRemovedClientLocked(state); // a removed client's commands aren't sent again
        if (_isHosted(guildId)) await LoadClientLockedAsync(guildId, state, ct, discordReply).ConfigureAwait(false);

        // The list as it would be with the change; the state changes only once Discord accepts it
        ApplicationCommandDefinition[]? custom = change is { SetsCustom: true } ? change.Custom : state.Custom;
        bool includesGenerated = change is { SetsCustom: true } ? change.CustomIncludesGenerated : state.CustomIncludesGenerated;
        List<JsonElement>? client = change is { SetsClient: true } ? change.Client : state.Client;

        ApplicationCommandDefinition[] owner = OwnerCommands(guildId, custom, includesGenerated);
        HashSet<(string, int)> ownerKeys = OwnerKeys(owner);
        List<string>? clashes = null;
        List<string>? overflow = null;
        Dictionary<int, int> counts = [];
        foreach (ApplicationCommandDefinition command in owner)
        {
            int type = command.type == 0 ? 1 : command.type;
            counts[type] = counts.GetValueOrDefault(type) + 1;
        }

        ArrayBufferWriter<byte> buffer = new(4096);
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartArray();
            foreach (ApplicationCommandDefinition command in owner)
                JsonSerializer.Serialize(json, command, DiscordJsonContext.Default.ApplicationCommandDefinition);
            foreach (JsonElement command in client ?? [])
            {
                if (Key(command) is not { } key) continue;
                if (ownerKeys.Contains(key)) { (clashes ??= []).Add(key.Item1); continue; } // the bot wins
                // Past Discord's limit the whole list would be refused, the bot's own commands with it: the bot wins
                int count = counts.GetValueOrDefault(key.Type);
                if (LimitFor(key.Type) is { } limit && count >= limit) { (overflow ??= []).Add(key.Name); continue; }
                counts[key.Type] = count + 1;
                command.WriteTo(json);
            }
            json.WriteEndArray();
        }

        if (overflow is not null)
        {
            if (change is { FromClient: true })
                return Error(400, $"With the host bot's commands, the server would have more commands than Discord allows (100 slash, 15 user and 15 message commands), so nothing was changed. Too many: {string.Join(", ", overflow)}.", 30032);
            _logger.Log(LogLevel.Warning, $"Left out {overflow.Count} hosted client command(s) in server {guildId}: with the bot's own, the server would have more commands than Discord allows.");
        }

        byte[] hash = SHA256.HashData(buffer.WrittenSpan);
        if (!force && change is null && state.Sent && state.LastHash is { } last && hash.AsSpan().SequenceEqual(last)) return new RawRestResponse { StatusCode = 204, Body = [] };

        string app = await _applicationId(ct).ConfigureAwait(false);
        RawRestResponse reply = await _rest(guildId, HttpMethod.Put, Route(app, guildId), buffer.WrittenMemory, ct).ConfigureAwait(false);
        discordReply?.Invoke(reply.StatusCode);
        if (reply.StatusCode != 200) return reply;
        if (change is { SetsCustom: true })
        {
            state.Custom = custom;
            state.CustomIncludesGenerated = includesGenerated;
        }
        if (change is { SetsClient: true })
        {
            Volatile.Write(ref state.Client, client);
            state.Unclaimed = change.Unclaimed;
        }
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

    private static string Route(string app, ulong guildId) => $"/applications/{app}/guilds/{guildId.ToString(CultureInfo.InvariantCulture)}/commands";

    // ----- JSON helpers -----

    private static (string Name, int Type)? Key(JsonElement command)
    {
        if (command.ValueKind != JsonValueKind.Object || !command.TryGetProperty("name"u8, out JsonElement name) || name.ValueKind != JsonValueKind.String) return null;
        // A type that isn't an integer (a string, null, an object, 1.5) is a malformed command, answered 400; no type is a slash command
        int type = 1;
        if (command.TryGetProperty("type"u8, out JsonElement t) && (t.ValueKind != JsonValueKind.Number || !t.TryGetInt32(out type))) return null;
        try
        {
            return (name.GetString()!, type);
        }
        catch (InvalidOperationException)
        {
            return null; // a name that isn't valid UTF-8: JSON parsing lets it through, reading it as text doesn't
        }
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
        if (!System.Text.Unicode.Utf8.IsValid(body.Span)) return null; // see UpsertLockedAsync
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
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return null; // not JSON, or text that isn't valid UTF-8 or has half of a surrogate pair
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

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Events;

namespace SimpleDiscordNet.Gateway;

[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "GatewayClient uses JsonSerializerOptions configured with source-generated DiscordJsonContext for all gateway payload types.")]
[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "GatewayClient uses JsonSerializerOptions configured with source-generated DiscordJsonContext for all gateway payload types.")]
internal sealed partial class GatewayClient(
    ProtectedToken token,
    DiscordIntents intents,
    JsonSerializerOptions json,
    int? shardId = null,
    int? totalShards = null,
    Action<string>? debugLog = null,
    Uri? gatewayUri = null,
    Func<int, CancellationToken, Task>? identifyGate = null,
    bool followResumeUrl = true,
    bool rawMode = false,
    bool useProxy = true,
    Core.HostCertificateTrust? hostTrust = null,
    Core.HostEncryptionClient? hostEncryption = null,
    Action<int>? identifySent = null,
    bool offerMemberCodec = false)
    : IDisposable
{
    // A ClientWebSocket, or the encrypting socket over one when this library's encryption is on (Core.HostEncryptionClient)
    private volatile WebSocket _ws = new ClientWebSocket();

    // True when _ws is this library's encrypting socket. Its close frames are not sealed, so a close code is only known
    // to come from the host when the host's sealed close notice before it gave the same code
    // (EncryptedWebSocket.SealedCloseStatus). That confirmation is required for the stop-for-good codes only (see
    // HandleCloseFrameAsync). Set for each new socket in ConnectSocketAsync and read by the receive loop, the only
    // code that changes the socket after the start.
    private volatile bool _encryptedSocket;

    /// <summary>
    /// Raised once a fresh login (Identify) has been sent; a send that failed doesn't raise it. Resumes don't raise it.
    /// </summary>
    public event Action? Identifying;

    /// <summary>
    /// Raised on the receive loop for every dispatch, with its name, data and sequence number. The data is only
    /// valid during the call: a handler that keeps it must Clone() it. Handlers must return quickly.
    /// </summary>
    public event Action<string, JsonElement, long?>? RawDispatch;

    /// <summary>True when only raw dispatches are raised: typed events are neither parsed nor raised.</summary>
    public bool RawMode => rawMode;
    private int _disposed; // 1 once Dispose has started
    private readonly CancellationTokenSource _internalCts = new();

    /// <summary>
    /// The token that ends when the connection stops (DisconnectAsync, a fatal close, Dispose). A cancelled token once
    /// Dispose has freed the source: reading <c>Token</c> of a disposed source throws ObjectDisposedException, which
    /// would reach a send, a login or a heartbeat that starts as Dispose runs, as an error instead of a clean stop.
    /// </summary>
    private CancellationToken StopToken
    {
        get
        {
            try { return _internalCts.Token; }
            catch (ObjectDisposedException) { return new CancellationToken(true); }
        }
    }

    /// <summary>Ends <see cref="StopToken"/>; nothing to do once Dispose has freed the source (it cancelled it first).</summary>
    private async Task StopAsync()
    {
        try { await _internalCts.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { /* Dispose already ended it */ }
    }
    private Task? _loopTask;
    private long _seq;
    private volatile string? _sessionId;
    private volatile string? _resumeGatewayUrl;
    private int _heartbeatIntervalMs;
    private long _heartbeatAcks; // heartbeat acks received, for the heartbeat loop to see whether one came since its last beat
    private int _reconnectAttempt;
    private volatile bool _sessionExpired;
    private volatile bool _autoReconnect = true;
    private int _isReady;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private CancellationTokenSource? _ctsHeartbeat;
    private readonly object _heartbeatLock = new();
    private int _started; // 1 while ConnectAsync runs and once it has started the receive loop

    // The receive loop of the code running now, if any: Dispose called from it (by a handler) can't wait for it to end.
    // It also flows into the tasks the loop starts (the heartbeat, a login waiting for its turn), which then don't wait.
    private static readonly AsyncLocal<GatewayClient?> s_receiveLoop = new();

    /// <summary>
    /// The longest Dispose waits for the receive loop to end. Not used when Dispose is called from the receive loop
    /// itself (an event handler), which can't end while it waits, or from a task the loop started; Dispose then
    /// returns without waiting. Settable for tests.
    /// </summary>
    internal TimeSpan LoopStopWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>For tests: wraps each new socket once it is connected, so a test can make its sends fail or stall.</summary>
    internal Func<WebSocket, WebSocket>? WrapSocket { get; set; }

    /// <summary>For tests: whether the receive loop ran and has ended, so nothing reconnects from here on.</summary>
    internal bool LoopEnded => _loopTask is { IsCompleted: true };

    internal int? ShardId { get; } = shardId;
    internal int? TotalShards { get; } = totalShards;

    internal bool IsReady => Volatile.Read(ref _isReady) == 1;

    private void LogGatewaySend(int opcode, ReadOnlySpan<byte> payload)
    {
        if (debugLog is null) return;

        // Identify and Resume carry the bot token, so their contents are never logged
        debugLog(opcode is 2 or 6
            ? $"[GW SEND op={opcode}] (payload hidden: contains the bot token)"
            : $"[GW SEND op={opcode}] {Encoding.UTF8.GetString(payload)}");
    }

    public event EventHandler? Connected;
    public event EventHandler? SessionResumed;
    public event EventHandler<Exception?>? Disconnected;

    /// <summary>
    /// Raised on the receive loop whenever a session ends and the next connection logs in fresh: close 4007 or 4009,
    /// a second 4003 in a row, or an INVALID_SESSION that can't be resumed. What was cached from the old session is
    /// stale from here on; the new session's READY and GUILD_CREATEs follow.
    /// </summary>
    public event EventHandler? SessionReset;
    public event EventHandler<Exception>? Error;
    public event EventHandler<MessageCreateEventRaw>? MessageCreate;
    public event EventHandler<InteractionCreateEvent>? InteractionCreate;

    /// <summary>
    /// Raises Error, each handler on its own. A handler that throws is ignored, so the receive loop, the heartbeat and
    /// the sends that report through it carry on.
    /// </summary>
    private void RaiseError(Exception ex)
    {
        foreach (EventHandler<Exception> handler in Delegate.EnumerateInvocationList(Error))
        {
            try { handler(this, ex); }
            catch { /* An Error handler that fails has nowhere left to report to */ }
        }
    }

    /// <summary>
    /// Raises Connected, SessionResumed or SessionReset, each handler on its own. One that throws is raised through
    /// Error: it can't end the receive loop (and with it every reconnect) or keep the handlers after it from running.
    /// </summary>
    private void RaiseConnectionEvent(EventHandler? handlers)
    {
        foreach (EventHandler handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception ex) { RaiseError(ex); }
        }
    }

    /// <summary>Raises Disconnected, each handler on its own, as <see cref="RaiseConnectionEvent"/> does.</summary>
    private void RaiseDisconnected(Exception? reason)
    {
        foreach (EventHandler<Exception?> handler in Delegate.EnumerateInvocationList(Disconnected))
        {
            try { handler(this, reason); }
            catch (Exception ex) { RaiseError(ex); }
        }
    }

    // Domain events (internal) to be surfaced by DiscordBot
    public event EventHandler<GuildCreateEvent>? GuildCreate;
    public event EventHandler<DiscordGuild>? GuildUpdate;
    public event EventHandler<ulong>? GuildDelete; // guild id
    public event EventHandler<GuildEmojisUpdateEvent>? GuildEmojisUpdate;
    public event EventHandler<VoiceStateUpdateEvent>? VoiceStateUpdate;
    public event EventHandler<PresenceUpdateEvent>? PresenceUpdate;
    public event EventHandler<TypingStartEvent>? TypingStart;
    public event EventHandler<WebhooksUpdateEvent>? WebhooksUpdate;
    public event EventHandler<InviteCreateEvent>? InviteCreate;
    public event EventHandler<InviteDeleteEvent>? InviteDelete;
    public event EventHandler<GuildIntegrationsUpdateEvent>? GuildIntegrationsUpdate;

    public event EventHandler<AutoModerationRuleCreatedEvent>? AutoModerationRuleCreated;
    public event EventHandler<AutoModerationRuleUpdatedEvent>? AutoModerationRuleUpdated;
    public event EventHandler<AutoModerationRuleDeletedEvent>? AutoModerationRuleDeleted;
    public event EventHandler<AutoModerationActionExecutionEvent>? AutoModerationActionExecution;
    public event EventHandler<StageInstanceCreatedEvent>? StageInstanceCreated;
    public event EventHandler<StageInstanceUpdatedEvent>? StageInstanceUpdated;
    public event EventHandler<StageInstanceDeletedEvent>? StageInstanceDeleted;
    public event EventHandler<GuildScheduledEventCreatedEvent>? GuildScheduledEventCreated;
    public event EventHandler<GuildScheduledEventUpdatedEvent>? GuildScheduledEventUpdated;
    public event EventHandler<GuildScheduledEventDeletedEvent>? GuildScheduledEventDeleted;
    public event EventHandler<GuildScheduledEventUserAddedEvent>? GuildScheduledEventUserAdded;
    public event EventHandler<GuildScheduledEventUserRemovedEvent>? GuildScheduledEventUserRemoved;
    public event EventHandler<IntegrationCreatedEvent>? IntegrationCreated;
    public event EventHandler<IntegrationUpdatedEvent>? IntegrationUpdated;
    public event EventHandler<IntegrationDeletedEvent>? IntegrationDeleted;
    public event EventHandler<VoiceServerUpdateEvent>? VoiceServerUpdate;
    public event EventHandler<GuildJoinRequestCreatedEvent>? GuildJoinRequestCreated;
    public event EventHandler<GuildJoinRequestUpdatedEvent>? GuildJoinRequestUpdated;
    public event EventHandler<GuildJoinRequestDeletedEvent>? GuildJoinRequestDeleted;
    public event EventHandler<PollVoteAddedEvent>? PollVoteAdded;
    public event EventHandler<PollVoteRemovedEvent>? PollVoteRemoved;

    public event EventHandler<DiscordChannel>? ChannelCreate;
    public event EventHandler<DiscordChannel>? ChannelUpdate;
    public event EventHandler<DiscordChannel>? ChannelDelete;

    public event EventHandler<GatewayRoleEvent>? GuildRoleCreate;
    public event EventHandler<GatewayRoleEvent>? GuildRoleUpdate;
    public event EventHandler<GatewayRoleEvent>? GuildRoleDelete;

    public event EventHandler<DiscordChannel>? ThreadCreate;
    public event EventHandler<DiscordChannel>? ThreadUpdate;
    public event EventHandler<DiscordChannel>? ThreadDelete;

    public event EventHandler<GatewayMemberEvent>? GuildMemberAdd;
    public event EventHandler<GatewayMemberEvent>? GuildMemberUpdate;
    public event EventHandler<GatewayMemberEvent>? GuildMemberRemove; // Member user-only on remove
    public event EventHandler<GuildMembersChunkEvent>? GuildMembersChunk;

    public event EventHandler<GatewayUserEvent>? GuildBanAdd;
    public event EventHandler<GatewayUserEvent>? GuildBanRemove;

    public event EventHandler<DiscordUser>? UserUpdate; // Bot user

    public event EventHandler<GatewayAuditLogEvent>? GuildAuditLogEntryCreate;

    public event EventHandler<MessageUpdateEvent>? MessageUpdate;
    public event EventHandler<MessageEvent>? MessageDelete;
    public event EventHandler<MessageEvent>? MessageDeleteBulk;

    public event EventHandler<ReactionEvent>? MessageReactionAdd;
    public event EventHandler<ReactionEvent>? MessageReactionRemove;
    public event EventHandler<MessageEvent>? MessageReactionRemoveAll;
    public event EventHandler<ReactionEvent>? MessageReactionRemoveEmoji;

    /// <summary>
    /// Opens the connection and starts the receive loop, which owns it from then on. Throws InvalidOperationException
    /// when the client was already started, and OperationCanceledException when <paramref name="cancellationToken"/> is
    /// cancelled before the loop starts, and TimeoutException when the connection does not open within
    /// <see cref="ConnectTimeout"/>; the socket is then closed and the client may be started again. When
    /// <see cref="DisconnectAsync"/> ran while the socket was opening, the socket is closed and no loop starts (the
    /// client is stopped for good); this returns normally.
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            throw new InvalidOperationException("This gateway client has already been started.");
        try
        {
            await ConnectSocketAsync(cancellationToken).ConfigureAwait(false);
            // Cancelled after the socket opened: no loop would read it, so it is closed below instead of left open
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            try { _ws.Abort(); } catch { /* Abort can throw on a disposed socket, safe to ignore */ }
            Volatile.Write(ref _started, 0);
            throw;
        }
        if (!_autoReconnect)
        {
            // DisconnectAsync ran while the socket was opening and could only see the old socket: this one is closed
            // here, cleanly, instead of staying open with nothing reading it until Dispose
            await CloseStoppedSocketAsync().ConfigureAwait(false);
            return;
        }
        // Not the caller's token: once the socket is open the loop must run, or nothing would read or close it
        _loopTask = Task.Run(() => ReceiveLoop(StopToken), CancellationToken.None);
    }

    public async Task DisconnectAsync()
    {
        try
        {
            _autoReconnect = false;
            StopHeartbeat();

            // A clean shutdown closes with 1000, which tells Discord the session is finished. It is sent before the
            // receive loop is cancelled: cancelling a pending receive aborts the socket, and no close frame would go out.
            WebSocket ws = _ws;
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using CancellationTokenSource timeout = new(CloseTimeout);
                try
                {
                    await _writeLock.WaitAsync(timeout.Token).ConfigureAwait(false);
                    try
                    {
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "shutdown", timeout.Token).ConfigureAwait(false);
                    }
                    finally { _writeLock.Release(); }

                    // Discord answers with its own close frame, which ends the receive loop. Not waited for when this runs
                    // on that loop (from an event handler): it can't end while this waits, so the wait would only run
                    // out the timeout. The cancel below then ends it once the handler returns.
                    if (_loopTask is { } loop && !ReferenceEquals(s_receiveLoop.Value, this))
                        await loop.WaitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    // No answer in time: the cancel below aborts the socket
                }
                catch (Exception ex)
                {
                    // The close failed (the connection was just reset, say): reported, and the stop below still runs, so
                    // a send waiting for the session is failed as stopped instead of waiting out its limit
                    RaiseError(ex);
                }
            }
            await StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RaiseError(ex);
        }
        finally
        {
            RaiseDisconnected(null);
        }
    }

    internal void HandleDispatch(string? eventName, JsonElement data, long? sequence = null)
    {
        CountDispatch(eventName);
        if (eventName is not null && RawDispatch is { } raw)
        {
            try { raw(eventName, data, sequence); }
            catch (Exception ex) { RaiseError(ex); }
        }

        if (rawMode)
        {
            HandleRawModeDispatch(eventName, data);
            return;
        }

        try
        {
            switch (eventName)
            {
                case "READY":
                    HandleReady(data);
                    break;
                case "RESUMED":
                    _sessionExpired = false;
                    Interlocked.Exchange(ref _reconnectAttempt, 0);
                    RecordResume();
                    RaiseConnectionEvent(SessionResumed);
                    break;

                case "MESSAGE_CREATE":
                    HandleMessageCreate(data);
                    break;

                // Guild events
                case "GUILD_CREATE":
                    TrackGuildAdded(data);
                    // An unavailable guild object ({"id", "unavailable": true}) has no name or other fields, so there is
                    // nothing to announce; the full GUILD_CREATE follows when the guild is back.
                    if (GetBoolOrNull(data, "unavailable") != true)
                        HandleGuildCreate(data);
                    break;
                case "GUILD_UPDATE":
                    GuildUpdate?.Invoke(this, ParseGuild(data));
                    break;
                case "GUILD_DELETE":
                    // "unavailable" means an outage, not that the bot left, so keep the cached guild
                    if (GetBoolOrNull(data, "unavailable") != true)
                    {
                        ulong deletedGuildId = data.GetProperty("id").GetDiscordId();
                        TrackGuildRemoved(deletedGuildId);
                        GuildDelete?.Invoke(this, deletedGuildId);
                    }
                    break;
                case "GUILD_EMOJIS_UPDATE":
                    GuildEmojisUpdate?.Invoke(this, new GuildEmojisUpdateEvent
                    {
                        GuildId = data.GetProperty("guild_id").GetDiscordId(),
                        Emojis = ParseEmojis(data) ?? []
                    });
                    break;

                // Channel events
                case "CHANNEL_CREATE":
                    TryEmitChannelEvent(data, ChannelCreate);
                    break;
                case "CHANNEL_UPDATE":
                    TryEmitChannelEvent(data, ChannelUpdate);
                    break;
                case "CHANNEL_DELETE":
                    TryEmitChannelEvent(data, ChannelDelete);
                    break;

                // Role events
                case "GUILD_ROLE_CREATE":
                    TryEmitRoleEvent(data, GuildRoleCreate);
                    break;
                case "GUILD_ROLE_UPDATE":
                    TryEmitRoleEvent(data, GuildRoleUpdate);
                    break;
                case "GUILD_ROLE_DELETE":
                    TryEmitRoleDeleteEvent(data, GuildRoleDelete);
                    break;

                // Thread events
                case "THREAD_CREATE":
                    TryEmitChannelEvent(data, ThreadCreate);
                    break;
                case "THREAD_UPDATE":
                    TryEmitChannelEvent(data, ThreadUpdate);
                    break;
                case "THREAD_DELETE":
                    TryEmitChannelEvent(data, ThreadDelete);
                    break;
                case "THREAD_MEMBER_UPDATE":
                    TryEmitThreadMemberUpdate(data);
                    break;
                case "THREAD_MEMBERS_UPDATE":
                    TryEmitThreadMembersUpdate(data);
                    break;
                case "THREAD_LIST_SYNC":
                    TryEmitThreadListSync(data);
                    break;
                case "CHANNEL_PINS_UPDATE":
                    TryEmitChannelPinsUpdate(data);
                    break;
                case "RATE_LIMITED":
                    TryEmitGatewayRateLimited(data);
                    break;

                // Member events
                case "GUILD_MEMBER_ADD":
                    TryEmitMemberEvent(data, GuildMemberAdd);
                    break;
                case "GUILD_MEMBER_UPDATE":
                    TryEmitMemberEvent(data, GuildMemberUpdate);
                    break;
                case "GUILD_MEMBER_REMOVE":
                    TryEmitMemberRemoveEvent(data, GuildMemberRemove);
                    break;
                case "GUILD_MEMBERS_CHUNK":
                    HandleGuildMembersChunk(data);
                    break;

                // Ban events
                case "GUILD_BAN_ADD":
                    TryEmitBanEvent(data, GuildBanAdd);
                    break;
                case "GUILD_BAN_REMOVE":
                    TryEmitBanEvent(data, GuildBanRemove);
                    break;

                // Bot user update
                case "USER_UPDATE":
                    UserUpdate?.Invoke(this, ParseUser(data));
                    break;

                // Audit log events
                case "GUILD_AUDIT_LOG_ENTRY_CREATE":
                    GuildAuditLogEntryCreate?.Invoke(this, new GatewayAuditLogEvent
                    {
                        GuildId = data.GetProperty("guild_id").GetDiscordId(),
                        Entry = data.Deserialize<DiscordAuditLogEntry>(json) ?? throw new JsonException("Audit log entry was null.")
                    });
                    break;

                // Message events
                case "MESSAGE_UPDATE":
                    TryEmitMessageUpdateEvent(data, MessageUpdate);
                    break;
                case "MESSAGE_DELETE":
                    TryEmitMessageDeleteEvent(data, MessageDelete);
                    break;
                case "MESSAGE_DELETE_BULK":
                    TryEmitMessageDeleteBulkEvent(data, MessageDeleteBulk);
                    break;

                // Reaction events
                case "MESSAGE_REACTION_ADD":
                    TryEmitReactionEvent(data, MessageReactionAdd);
                    break;
                case "MESSAGE_REACTION_REMOVE":
                    TryEmitReactionEvent(data, MessageReactionRemove);
                    break;
                case "MESSAGE_REACTION_REMOVE_ALL":
                    TryEmitReactionRemoveAllEvent(data, MessageReactionRemoveAll);
                    break;
                case "MESSAGE_REACTION_REMOVE_EMOJI":
                    TryEmitReactionRemoveEmojiEvent(data, MessageReactionRemoveEmoji);
                    break;

                // Interactions (slash commands, components, modals)
                case "INTERACTION_CREATE":
                    HandleInteractionCreate(data);
                    break;

                // Voice events
                case "VOICE_STATE_UPDATE":
                    TryEmitVoiceStateUpdateEvent(data, VoiceStateUpdate);
                    break;
                case "VOICE_SERVER_UPDATE":
                    TryEmitVoiceServerUpdateEvent(data, VoiceServerUpdate);
                    break;

                // Presence, typing, webhook and invite events
                case "PRESENCE_UPDATE":
                    TryEmitPresenceUpdateEvent(data, PresenceUpdate);
                    break;
                case "TYPING_START":
                    TryEmitTypingStartEvent(data, TypingStart);
                    break;
                case "WEBHOOKS_UPDATE":
                    TryEmitWebhooksUpdateEvent(data, WebhooksUpdate);
                    break;
                case "INVITE_CREATE":
                    TryEmitInviteCreateEvent(data, InviteCreate);
                    break;
                case "INVITE_DELETE":
                    TryEmitInviteDeleteEvent(data, InviteDelete);
                    break;
                case "GUILD_INTEGRATIONS_UPDATE":
                    TryEmitGuildIntegrationsUpdateEvent(data, GuildIntegrationsUpdate);
                    break;

                // Auto Moderation events
                case "AUTO_MODERATION_RULE_CREATE":
                    TryEmitAutoModerationRuleCreatedEvent(data, AutoModerationRuleCreated);
                    break;
                case "AUTO_MODERATION_RULE_UPDATE":
                    TryEmitAutoModerationRuleUpdatedEvent(data, AutoModerationRuleUpdated);
                    break;
                case "AUTO_MODERATION_RULE_DELETE":
                    TryEmitAutoModerationRuleDeletedEvent(data, AutoModerationRuleDeleted);
                    break;
                case "AUTO_MODERATION_ACTION_EXECUTION":
                    TryEmitAutoModerationActionExecutionEvent(data, AutoModerationActionExecution);
                    break;

                // Stage Instance events
                case "STAGE_INSTANCE_CREATE":
                    TryEmitStageInstanceCreatedEvent(data, StageInstanceCreated);
                    break;
                case "STAGE_INSTANCE_UPDATE":
                    TryEmitStageInstanceUpdatedEvent(data, StageInstanceUpdated);
                    break;
                case "STAGE_INSTANCE_DELETE":
                    TryEmitStageInstanceDeletedEvent(data, StageInstanceDeleted);
                    break;

                // Guild Scheduled Event events
                case "GUILD_SCHEDULED_EVENT_CREATE":
                    TryEmitGuildScheduledEventCreatedEvent(data, GuildScheduledEventCreated);
                    break;
                case "GUILD_SCHEDULED_EVENT_UPDATE":
                    TryEmitGuildScheduledEventUpdatedEvent(data, GuildScheduledEventUpdated);
                    break;
                case "GUILD_SCHEDULED_EVENT_DELETE":
                    TryEmitGuildScheduledEventDeletedEvent(data, GuildScheduledEventDeleted);
                    break;
                case "GUILD_SCHEDULED_EVENT_USER_ADD":
                    TryEmitGuildScheduledEventUserAddedEvent(data, GuildScheduledEventUserAdded);
                    break;
                case "GUILD_SCHEDULED_EVENT_USER_REMOVE":
                    TryEmitGuildScheduledEventUserRemovedEvent(data, GuildScheduledEventUserRemoved);
                    break;

                // Integration events
                case "INTEGRATION_CREATE":
                    TryEmitIntegrationCreatedEvent(data, IntegrationCreated);
                    break;
                case "INTEGRATION_UPDATE":
                    TryEmitIntegrationUpdatedEvent(data, IntegrationUpdated);
                    break;
                case "INTEGRATION_DELETE":
                    TryEmitIntegrationDeletedEvent(data, IntegrationDeleted);
                    break;

                // Guild Join Request events
                case "GUILD_JOIN_REQUEST_CREATE":
                    TryEmitGuildJoinRequestCreatedEvent(data, GuildJoinRequestCreated);
                    break;
                case "GUILD_JOIN_REQUEST_UPDATE":
                    TryEmitGuildJoinRequestUpdatedEvent(data, GuildJoinRequestUpdated);
                    break;
                case "GUILD_JOIN_REQUEST_DELETE":
                    TryEmitGuildJoinRequestDeletedEvent(data, GuildJoinRequestDeleted);
                    break;

                // Poll Vote events
                case "MESSAGE_POLL_VOTE_ADD":
                    TryEmitPollVoteAddedEvent(data, PollVoteAdded);
                    break;
                case "MESSAGE_POLL_VOTE_REMOVE":
                    TryEmitPollVoteRemovedEvent(data, PollVoteRemoved);
                    break;
            }
        }
        catch (Exception ex)
        {
            // One bad payload must never take the receive loop down
            RaiseError(ex);
        }
    }

    /// <summary>
    /// Raw mode handles only what the connection itself needs: the session (READY, RESUMED) and the shard's
    /// guild list for its statistics, plus interactions, so command, button and modal handlers run. Nothing else is parsed.
    /// </summary>
    private void HandleRawModeDispatch(string? eventName, JsonElement data)
    {
        try
        {
            switch (eventName)
            {
                case "READY":
                    HandleReady(data);
                    break;
                case "INTERACTION_CREATE":
                    HandleInteractionCreate(data);
                    break;
                case "RESUMED":
                    _sessionExpired = false;
                    Interlocked.Exchange(ref _reconnectAttempt, 0);
                    RecordResume();
                    RaiseConnectionEvent(SessionResumed);
                    break;
                case "GUILD_CREATE":
                    TrackGuildAdded(data);
                    break;
                case "GUILD_DELETE":
                    if (GetBoolOrNull(data, "unavailable") != true)
                        TrackGuildRemoved(data.GetProperty("id").GetDiscordId());
                    break;
            }
        }
        catch (Exception ex)
        {
            RaiseError(ex);
        }
    }

    private void HandleReady(JsonElement data)
    {
        _sessionId = GetStringOrNull(data, "session_id");
        _resumeGatewayUrl = GetStringOrNull(data, "resume_gateway_url");
        TrackReadyGuilds(data);

        // Extract bot user information from READY event
        if (data.TryGetProperty("user", out JsonElement userObj))
        {
            UserUpdate?.Invoke(this, ParseUser(userObj));
        }

        _sessionExpired = false;
        Interlocked.Exchange(ref _reconnectAttempt, 0);

        // The presence was too long to go in the login: it follows now that the session is ready
        if (Interlocked.Exchange(ref _resendPresence, 0) == 1)
            _ = ResendPresenceAsync();

        if (Interlocked.CompareExchange(ref _isReady, 1, 0) == 0)
        {
            RaiseConnectionEvent(Connected);
        }
    }

    private void HandleMessageCreate(JsonElement data)
    {
        Author author;
        DiscordUser? authorUser = null;
        if (data.TryGetProperty("author", out JsonElement authorObj))
        {
            authorUser = ParseUser(authorObj);
            author = new Author { Id = authorUser.Id, Username = authorUser.Username, Bot = authorUser.Bot };
        }
        else
        {
            author = new Author { Id = 0, Username = "Unknown" };
        }

        MessageCreate?.Invoke(this, new MessageCreateEventRaw
        {
            Id = data.GetProperty("id").GetString()!,
            ChannelId = data.GetProperty("channel_id").GetString()!,
            GuildId = GetStringOrNull(data, "guild_id"),
            Content = GetStringOrNull(data, "content") ?? string.Empty,
            Author = author,
            AuthorUser = authorUser
        });
    }

    private void HandleGuildCreate(JsonElement data)
    {
        DiscordGuild guild = ParseGuild(data);

        GuildCreate?.Invoke(this, new GuildCreateEvent
        {
            Guild = guild,
            Channels = ParseChannels(data, "channels", guild.Id),
            Members = ParseMembers(data, guild),
            Threads = ParseChannels(data, "threads", guild.Id)
        });
    }

    private void HandleGuildMembersChunk(JsonElement data)
    {
        ulong guildId = data.GetProperty("guild_id").GetDiscordId();

        // Placeholder guild, replaced with the cached guild when the members are stored
        DiscordGuild guild = new() { Id = guildId, Name = string.Empty };

        GuildMembersChunk?.Invoke(this, new GuildMembersChunkEvent
        {
            GuildId = guildId,
            Members = ParseMembers(data, guild),
            ChunkIndex = GetIntOrNull(data, "chunk_index") ?? 0,
            ChunkCount = GetIntOrNull(data, "chunk_count") ?? 1,
            Nonce = GetStringOrNull(data, "nonce")
        });
    }

    private void HandleInteractionCreate(JsonElement data)
    {
        int type = data.GetProperty("type").GetInt32(); // 2=command, 3=component, 4=autocomplete, 5=modal submit
        string? guildId = GetStringOrNull(data, "guild_id");
        ulong parsedGuildId = guildId != null ? ulong.Parse(guildId, CultureInfo.InvariantCulture) : 0;

        Author? author = null;
        DiscordMember? member = null;

        if (data.TryGetProperty("member", out JsonElement memberObj))
        {
            if (memberObj.TryGetProperty("user", out JsonElement memberUser))
            {
                DiscordUser user = ParseUser(memberUser);
                author = new Author { Id = user.Id, Username = user.Username, Bot = user.Bot };

                // Placeholder guild, replaced with the cached guild by DiscordBot
                member = ParseMember(memberObj, user, new DiscordGuild { Id = parsedGuildId, Name = string.Empty });
            }
        }
        else if (data.TryGetProperty("user", out JsonElement userObj))
        {
            DiscordUser user = ParseUser(userObj);
            author = new Author { Id = user.Id, Username = user.Username, Bot = user.Bot };
        }

        InteractionCreateEvent evt = new()
        {
            Id = data.GetProperty("id").GetString()!,
            Token = data.GetProperty("token").GetString()!,
            ApplicationId = data.GetProperty("application_id").GetString()!,
            GuildId = guildId,
            ChannelId = GetStringOrNull(data, "channel_id"),
            Author = author,
            Member = member,
            Guild = null, // Will be populated by DiscordBot from cache
            ShardId = ShardId,
            AppPermissions = GetIdOrNull(data, "app_permissions")
        };

        JsonElement interactionData = data.TryGetProperty("data", out JsonElement d) ? d : default;
        switch (type)
        {
            case 2:
                InteractionCreate?.Invoke(this, evt with
                {
                    Type = InteractionType.ApplicationCommand,
                    Data = ParseCommandData(interactionData, parsedGuildId)
                });
                break;

            case 3:
                string[]? values = null;
                if (interactionData.TryGetProperty("values", out JsonElement valuesEl) && valuesEl.ValueKind == JsonValueKind.Array)
                {
                    values = valuesEl.EnumerateArray().Select(static x => x.GetString()!).ToArray();
                }
                string? messageId = data.TryGetProperty("message", out JsonElement messageEl) ? GetStringOrNull(messageEl, "id") : null;

                InteractionCreate?.Invoke(this, evt with
                {
                    Type = InteractionType.MessageComponent,
                    Component = new MessageComponentData
                    {
                        CustomId = interactionData.GetProperty("custom_id").GetString()!,
                        ComponentType = GetIntOrNull(interactionData, "component_type") ?? 0,
                        Values = values,
                        MessageId = messageId,
                        Resolved = ParseResolved(interactionData, parsedGuildId)
                    }
                });
                break;

            case 4:
                InteractionCreate?.Invoke(this, evt with
                {
                    Type = InteractionType.ApplicationCommandAutocomplete,
                    Data = ParseCommandData(interactionData, parsedGuildId)
                });
                break;

            case 5:
                List<TextInputValue> inputs = [];
                CollectModalInputs(interactionData, inputs);
                // A modal opened from a component carries the message that component was on
                string? modalMessageId = data.TryGetProperty("message", out JsonElement modalMessageEl) ? GetStringOrNull(modalMessageEl, "id") : null;

                InteractionCreate?.Invoke(this, evt with
                {
                    Type = InteractionType.ModalSubmit,
                    Modal = new ModalSubmitData
                    {
                        CustomId = interactionData.GetProperty("custom_id").GetString()!,
                        Inputs = inputs,
                        Resolved = ParseResolved(interactionData, parsedGuildId),
                        MessageId = modalMessageId
                    }
                });
                break;
        }
    }

    public void Dispose()
    {
        // Full fence: a connect finishing now either sees this, or stored its socket where the code below disposes it
        Interlocked.Exchange(ref _disposed, 1);
        _autoReconnect = false;
        try { _internalCts.Cancel(); } catch { /* Cancellation may throw, safe to ignore during cleanup */ }
        CancelPendingLogIn();
        // Sends waiting for room fail now with ObjectDisposedException
        _sendBudget.Dispose();
        StopHeartbeat();
        WebSocket ws = _ws;
        try { ws.Abort(); } catch { /* Abort can throw on a disposed socket, safe to ignore during cleanup */ }
        // Called from the receive loop (a handler), the loop can't end while this waits: it ends once this returns
        if (_loopTask != null && !ReferenceEquals(s_receiveLoop.Value, this))
        {
            try { _loopTask.Wait(LoopStopWait); } catch { /* Task may fault or timeout, safe to ignore */ }
            try { _loopTask.Dispose(); } catch { /* Task disposal can throw, safe to ignore */ }
        }
        try { _ws.Dispose(); } catch { /* WebSocket disposal can throw, safe to ignore during cleanup */ }
        try { _internalCts.Dispose(); } catch { /* CTS disposal can throw, safe to ignore during cleanup */ }
        // _writeLock is not disposed: a send that holds it may still be finishing, and its Release would then throw
        // ObjectDisposedException out of a call that reports its failures through Error. Without a wait handle
        // (AvailableWaitHandle is never read) a SemaphoreSlim holds nothing that needs disposing.
    }
}

using System.Globalization;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SimpleDiscordNet.Serialization;

namespace SimpleDiscordNet.Gateway;

internal sealed partial class GatewayClient
{
    // Discord allows 120 sends per 60 seconds on a connection. Staying under it leaves room for
    // heartbeats, which skip this limit because a late heartbeat would drop the connection.
    private const int MaxOutboundEventsPerWindow = DiscordLimits.GatewaySendsUsedPerMinute;
    private static readonly TimeSpan OutboundWindow = TimeSpan.FromSeconds(60);

    // A minute of the whole connection's budget: a server with more waiting would wait over a minute even with the
    // connection to itself
    private const int MaxWaitingSendsPerServer = DiscordLimits.GatewaySendsUsedPerMinute;

    // Handed out in turn per server, the bot's own sends first. Heartbeat, identify and resume don't use it: they
    // only take the write lock, which a waiting send doesn't hold.
    private readonly GatewaySendBudget _sendBudget = new(MaxOutboundEventsPerWindow, OutboundWindow, MaxWaitingSendsPerServer);

    // Opcodes a client may send (Discord's opcode table), less heartbeat, identify and resume (1, 2, 6),
    // which the connection sends itself: presence 3, voice state 4, member request 8, soundboard sounds 31,
    // channel info 43. Anything else is a receive-only opcode or unknown, and Discord would close the connection.
    private static bool IsRawSendableOpcode(int opcode) => opcode is 3 or 4 or 8 or 31 or 43;

    /// <summary>
    /// The largest message a client may send on the gateway, in bytes: the whole <c>{"op": ..., "d": ...}</c> payload
    /// as UTF-8. Discord closes the connection with 4002 (decode error) for a longer one.
    /// </summary>
    internal const int MaxSendBytes = 4096;

    private static ArgumentException TooBig(int opcode, int bytes) => new(
        $"The opcode {opcode} payload is {bytes} bytes; Discord allows at most {MaxSendBytes} bytes for a gateway message and closes the connection for a longer one.",
        "data");

    // Completed once Discord has accepted this connection's Identify or Resume (the first dispatch on it), and
    // replaced with a pending one whenever the connection or session changes. Sends before that would be closed
    // with 4003 (not authenticated). Only the receive loop completes or replaces it.
    private TaskCompletionSource _sessionReady = NewReadySignal();

    // The socket the ready session belongs to. A send checks it, so it can't go out on a newer socket that hasn't logged in yet.
    private WebSocket? _readySocket;

    private static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// The longest a send waits for the session to be ready (logged in or resumed) before it fails. Settable for tests.
    /// </summary>
    internal TimeSpan ReadyWaitLimit { get; set; } = TimeSpan.FromSeconds(60);

    private static TaskCompletionSource NewReadySignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Discord accepted the login or resume on the current socket: sends may go out.</summary>
    private void MarkSessionReady()
    {
        Volatile.Write(ref _readySocket, _ws);
        Volatile.Read(ref _sessionReady).TrySetResult();
    }

    /// <summary>The socket or session changed: sends wait until Discord accepts the next login or resume.</summary>
    private void MarkSessionNotReady()
    {
        Volatile.Write(ref _readySocket, null);
        TaskCompletionSource current = Volatile.Read(ref _sessionReady);
        // A pending signal is kept, so sends already waiting on it are woken by the next ready
        if (current.Task.IsCompleted)
            Interlocked.CompareExchange(ref _sessionReady, NewReadySignal(), current);
    }

    /// <summary>
    /// Waits until the session is ready, then takes the write lock and returns the socket to send on. The caller
    /// releases the lock. Throws InvalidOperationException when the connection isn't running, stops while waiting,
    /// or isn't ready within ReadyWaitLimit; ObjectDisposedException (also an InvalidOperationException) after Dispose;
    /// OperationCanceledException when ct is cancelled.
    /// </summary>
    private async Task<WebSocket> LockReadySocketAsync(string what, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        if (_loopTask is null || !_autoReconnect)
            throw new InvalidOperationException($"Can't send {what}: the gateway connection isn't running.");

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct, StopToken);
        stop.CancelAfter(ReadyWaitLimit);
        try
        {
            while (true)
            {
                await Volatile.Read(ref _sessionReady).Task.WaitAsync(stop.Token).ConfigureAwait(false);
                await _writeLock.WaitAsync(stop.Token).ConfigureAwait(false);
                WebSocket ws = _ws;
                if (ws.State == WebSocketState.Open && ReferenceEquals(ws, Volatile.Read(ref _readySocket)))
                    return ws;
                _writeLock.Release();

                // The ready socket dropped; the receive loop will notice, reconnect and log in again
                await Task.Delay(ReadyPollInterval, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
            throw new InvalidOperationException(_internalCts.IsCancellationRequested || !_autoReconnect
                ? $"Can't send {what}: the gateway connection stopped."
                : $"Can't send {what}: the gateway session wasn't ready within {ReadyWaitLimit.TotalSeconds:0.#} seconds.");
        }
    }

    private void ResetSendWindow() => _sendBudget.Reset();

    /// <summary>
    /// Rate-limited sends in the last 60 seconds on this connection (with room held for sends given room that haven't
    /// gone out yet), and the most allowed.
    /// </summary>
    internal (int Used, int Limit) GetSendWindow() => (_sendBudget.Used, _sendBudget.Limit);

    /// <summary>
    /// Sends a fresh login (Identify). With <paramref name="takeTurn"/> it first waits for this shard's turn in the
    /// identify gate (Discord's max_concurrency pacing); without it the connection already had its turn, or there is
    /// no gate. A turn that ends after <paramref name="ct"/> was cancelled sends nothing.
    /// Once the login is written, the identifySent callback (if any) is called with this shard's ID, so the gate can
    /// space the next turn from when the login really went out (a slow connect sends it late after its turn).
    /// </summary>
    private async Task IdentifyAsync(bool takeTurn, CancellationToken ct)
    {
        if (takeTurn && identifyGate is not null && ShardId is { } shard)
        {
            await identifyGate(shard, ct).ConfigureAwait(false);
            // A gate may return normally once cancelled: the connection stopped or was replaced, so no login goes out
            ct.ThrowIfCancellationRequested();
        }

        // The new session starts with the last presence the bot asked for, so a fresh login doesn't reset it
        StrongBox<JsonElement>? presence = _presence;
        Identify identify = new()
        {
            d = new IdentifyPayload
            {
                token = token.Reveal(),
                intents = (int)intents,
                properties = new IdentifyConnectionProperties(),
                shard = ShardId.HasValue && TotalShards.HasValue ? [ShardId.Value, TotalShards.Value] : null,
                presence = presence?.Value,
                // Only a custom gateway can answer it, and a raw-only client has no typed event to read the binary
                // chunks with, so neither Discord nor raw mode is offered the codec
                sdn = offerMemberCodec && !rawMode ? new IdentifySdn { memberCodec = ColumnarJson.MemberCodecColumnar } : null
            }
        };
        System.Buffers.ArrayBufferWriter<byte> buffer = WriteIdentify(identify);
        bool resendPresence = false;
        if (buffer.WrittenCount > MaxSendBytes && presence is not null)
        {
            // With the presence the login would pass Discord's 4096 bytes: it goes without, and the presence is sent
            // on its own once Discord accepts the login
            identify.d.presence = null;
            buffer = WriteIdentify(identify);
            resendPresence = true;
        }
        LogGatewaySend(2, buffer.WrittenSpan);
        CancellationToken stopping = StopToken;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Stopped while this waited (DisconnectAsync): a login now would start a session on a connection being closed
            if (!_autoReconnect) return;
            // Written on every login, so one that went without the presence and then failed before READY can't make a
            // later login (which carried it) send it a second time
            Volatile.Write(ref _resendPresence, resendPresence ? 1 : 0);
            // The send itself only stops with the connection: cancelling a ClientWebSocket send aborts the socket
            WebSocket ws = _ws;
            await ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, stopping).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }

        // The gate's next turn for this shard's bucket is spaced from now; a send that failed didn't go out
        if (identifySent is not null && ShardId is { } sent)
        {
            try { identifySent(sent); } catch { /* Pacing must not stop the login */ }
        }

        // A fresh login uses one of the token's session starts; a resume doesn't. Counted once it went out:
        // a send that failed didn't reach Discord and used none.
        try { Identifying?.Invoke(); } catch { /* A counter must not stop the login */ }
    }

    private System.Buffers.ArrayBufferWriter<byte> WriteIdentify(Identify identify)
    {
        System.Buffers.ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, identify, json);
        }
        return buffer;
    }

    // The "d" of the last presence (opcode 3) the bot asked for on this connection, put in every fresh login; null
    // until one is asked for. A resume keeps the session's presence, so it needs none.
    private volatile StrongBox<JsonElement>? _presence;

    // 1 when the last login written went without the presence (it didn't fit): READY sends it on its own. Set by every login
    private int _resendPresence;

    // The nesting a message may have when it is read here: the "d" was already checked as one JSON value with the reader's
    // default depth (64), and the message around it adds one level. Read with room to spare, never with the default, so a
    // message that passed that check is never refused here.
    private const int MaxPresenceMessageDepth = 128;

    /// <summary>
    /// The "d" of a whole opcode 3 message (<c>{"op":3,"d":{...}}</c>) the bot is sending, as a value that outlives the
    /// message, to be kept for the next fresh login; null when it isn't an object. It is kept once the message is accepted
    /// for sending, so a presence asked for while the connection is down still applies when it comes back. Throws
    /// JsonException for a message that isn't JSON. Called before any send room is taken.
    /// </summary>
    private static StrongBox<JsonElement>? ReadPresence(ReadOnlyMemory<byte> message)
    {
        using JsonDocument document = JsonDocument.Parse(message, new JsonDocumentOptions { MaxDepth = MaxPresenceMessageDepth });
        return document.RootElement.TryGetProperty("d", out JsonElement d) && d.ValueKind == JsonValueKind.Object
            ? new StrongBox<JsonElement>(d.Clone())
            : null;
    }

    // False before ConnectAsync has opened a socket and once DisconnectAsync has begun: no login is coming that a send could follow
    private bool IsRunning => _loopTask is not null && _autoReconnect;

    /// <summary>Sends the kept presence on its own, for a login it didn't fit in. A failure goes to Error.</summary>
    private async Task ResendPresenceAsync()
    {
        if (_presence is not { } presence) return;
        System.Buffers.ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("op", 3);
            writer.WritePropertyName("d");
            presence.Value.WriteTo(writer);
            writer.WriteEndObject();
        }
        try
        {
            await SendReportingErrorsAsync(3, "the presence", buffer, GatewayTicket.Own(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RaiseError(ex);
        }
    }

    private async Task ResumeAsync(CancellationToken ct)
    {
        Resume resume = new()
        {
            d = new ResumePayload
            {
                token = token.Reveal(),
                session_id = _sessionId!,
                seq = Interlocked.Read(ref _seq)
            }
        };
        System.Buffers.ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, resume, json);
        }
        LogGatewaySend(6, buffer.WrittenSpan);
        CancellationToken stopping = StopToken;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Stopped while this waited (DisconnectAsync): nothing more goes out on this connection
            if (!_autoReconnect) return;
            WebSocket ws = _ws;
            await ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, stopping).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>
    /// Request all members for a guild via gateway. Discord will respond with GUILD_MEMBERS_CHUNK events.
    /// Requires GuildMembers intent. Waits until the session is ready (see SendRawAsync); a failure is reported
    /// through Error, not thrown. It is one of the bot's own sends, counted for the guild in the send budget's turns.
    /// Returns true when the request went out on the connection, false when it didn't (the failure is in Error).
    /// </summary>
    public Task<bool> RequestGuildMembersAsync(string guildId, CancellationToken ct = default)
        => RequestGuildMembersAsync(guildId, null, ct);

    /// <summary>
    /// As the overload without a nonce, and the request carries <paramref name="nonce"/> (Discord allows up to 32 bytes
    /// and ignores an invalid one): Discord repeats it in every GUILD_MEMBERS_CHUNK it answers with, so the chunks of this
    /// request can be told from those of another request for the same server. Returns whether the request went out, as the
    /// overload without a nonce does.
    /// </summary>
    public async Task<bool> RequestGuildMembersAsync(string guildId, string? nonce, CancellationToken ct = default)
    {
        GatewayTicket ticket = GatewayTicket.Own(ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? id : 0);
        RequestGuildMembers request = new()
        {
            d = new RequestGuildMembersPayload
            {
                guild_id = guildId,
                query = string.Empty, // empty = all members
                limit = 0, // 0 = no limit
                nonce = nonce
            }
        };
        System.Buffers.ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, request, json);
        }
        return await SendReportingErrorsAsync(RequestGuildMembersOpcode, "a guild member request", buffer, ticket, ct).ConfigureAwait(false);
    }

    /// <summary>Sends a gateway message as one of the bot's own sends, for no server. See the overload with a ticket.</summary>
    public Task SendRawAsync(int opcode, ReadOnlyMemory<byte> data, CancellationToken ct = default)
        => SendRawAsync(opcode, data, GatewayTicket.Own(), ct);

    /// <summary>
    /// Sends a gateway message built by the caller: <c>{"op": opcode, "d": data}</c>. Only opcodes a client may
    /// send are allowed: 3 (presence), 4 (voice state), 8 (guild members), 31 (soundboard sounds) and 43 (channel
    /// info). Heartbeat, identify and resume (1, 2, 6) are sent by the connection itself. It waits for room in
    /// Discord's send limit of 120 per 60 seconds (the bot's own sends first, then the servers in turn; see
    /// GatewaySendBudget), then until Discord has accepted the login or resume on the current connection (a send
    /// before that would be closed with 4003), for at most a minute. Once the send has started, <paramref name="ct"/>
    /// no longer stops it: cancelling a send in progress would abort the connection for every server on it.
    /// A presence (opcode 3) the bot sends is also kept and put in every later fresh login on this connection, so a
    /// new session doesn't reset it.
    /// Throws ArgumentException for an opcode that isn't allowed, data that isn't one JSON value in valid UTF-8, or a whole message
    /// over <see cref="MaxSendBytes"/> (4096) bytes, which Discord would close the connection for;
    /// GatewaySendDroppedException (an InvalidOperationException) when the ticket's server already has the most
    /// sends waiting; InvalidOperationException when the connection isn't running, isn't ready in time, or stops or
    /// fails before or during the send, also when it is found dead while a send is in progress
    /// (ObjectDisposedException, a kind of InvalidOperationException, after Dispose); OperationCanceledException when
    /// ct is cancelled before the send starts.
    /// </summary>
    /// <param name="data">The "d" value as UTF-8 JSON, for example a presence object. Empty sends null.</param>
    /// <param name="ticket">Who the send is for: its server, and whether it is the bot's own or a hosted client's.</param>
    public async Task SendRawAsync(int opcode, ReadOnlyMemory<byte> data, GatewayTicket ticket, CancellationToken ct = default)
    {
        if (opcode is 1 or 2 or 6)
            throw new ArgumentException($"Opcode {opcode} (heartbeat, identify or resume) is sent by the connection itself.", nameof(opcode));
        if (!IsRawSendableOpcode(opcode))
            throw new ArgumentException($"Opcode {opcode} isn't one a client may send. Allowed: 3, 4, 8, 31 and 43.", nameof(opcode));

        // The JSON check below reads the structure, not the text inside strings; a text frame that isn't UTF-8 is a protocol error that drops the connection for every server on it
        if (!System.Text.Unicode.Utf8.IsValid(data.Span)) throw new ArgumentException("The data isn't valid UTF-8.", nameof(data));
        System.Buffers.ArrayBufferWriter<byte> buffer = new(data.Length + 16);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("op", opcode);
            writer.WritePropertyName("d");
            if (data.IsEmpty) writer.WriteNullValue();
            else
            {
                try { writer.WriteRawValue(data.Span, skipInputValidation: false); }
                catch (JsonException ex) { throw new ArgumentException("The data isn't one valid JSON value.", nameof(data), ex); }
            }
            writer.WriteEndObject();
        }
        if (buffer.WrittenCount > MaxSendBytes) throw TooBig(opcode, buffer.WrittenCount);

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        CancellationToken stopping = StopToken;
        // The bot's own presence carries into the next fresh login (see IdentifyAsync). Read before any room is taken,
        // so a message that can't be read fails here with nothing held
        StrongBox<JsonElement>? presence = opcode == 3 && ticket.Priority == GatewayPriority.Own ? ReadPresence(buffer.WrittenMemory) : null;
        await _sendBudget.ReserveAsync(ticket, ct).ConfigureAwait(false);
        // Kept once the message is accepted for sending (not dropped or cancelled in the budget), and before the
        // readiness wait, so a presence sent while the connection is down still applies when it comes back
        if (presence is not null) _presence = presence;
        WebSocket ws;
        try
        {
            ws = await LockReadySocketAsync($"opcode {opcode}", ct).ConfigureAwait(false);
        }
        catch
        {
            // Nothing went out: the room goes to the sends waiting for it
            _sendBudget.GiveBack();
            throw;
        }
        try
        {
            LogGatewaySend(opcode, buffer.WrittenSpan);
            // Not the caller's token: cancelling a ClientWebSocket send in progress aborts the socket, and with it
            // the connection of every server on this shard. The send stops only when the connection does.
            await ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, stopping).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            throw new InvalidOperationException($"Can't send opcode {opcode}: the gateway connection failed.", ex);
        }
        catch (ObjectDisposedException ex) when (Volatile.Read(ref _disposed) == 0)
        {
            // The socket was replaced and disposed during the send, which only happens once it was aborted
            throw new InvalidOperationException($"Can't send opcode {opcode}: the gateway connection failed.", ex);
        }
        catch (OperationCanceledException ex)
        {
            // Never the caller's token, which doesn't reach a send in progress: the connection stopped (DisconnectAsync,
            // Dispose), or the socket was aborted (the heartbeat found the connection dead), during the send
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
            throw new InvalidOperationException(stopping.IsCancellationRequested
                ? $"Can't send opcode {opcode}: the gateway connection stopped."
                : $"Can't send opcode {opcode}: the gateway connection failed.", ex);
        }
        finally
        {
            // Counted from now, as it went out on this connection; also when the send failed, as part of it may have
            _sendBudget.Sent();
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Update the bot's presence/status via gateway. Waits until the session is ready (see SendRawAsync); a
    /// failure is reported through Error, not thrown. The presence is kept and put in every later fresh login on this
    /// connection, so a new session doesn't reset it. On a connection that isn't running (not started yet, or stopping)
    /// there is nothing to wait for: the presence is only kept, for the next login, and no error is raised.
    /// </summary>
    public async Task UpdatePresenceAsync(string status, BotActivity[]? activities, long? since = null, bool afk = false, CancellationToken ct = default)
    {
        UpdatePresence presence = new()
        {
            d = new UpdatePresencePayload
            {
                since = since,
                activities = activities ?? [],
                status = status,
                afk = afk
            }
        };
        System.Buffers.ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, presence, json);
        }
        // Kept once the send budget accepted it (a message that is too long, dropped or cancelled isn't kept)
        await SendReportingErrorsAsync(3, "a presence update", buffer, GatewayTicket.Own(), ct, keepAsPresence: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a payload the library built once the session is ready. Failures go to Error; only cancellation of
    /// ct while waiting for room in the send budget or for the session is thrown, as before. Room taken for a send
    /// that never goes out is given back. A payload over <see cref="MaxSendBytes"/> bytes isn't sent: an
    /// ArgumentException goes to Error. Once the send has started, ct no longer stops it (see SendRawAsync).
    /// Returns true when the payload was written to the connection, false when a failure went to Error instead, or
    /// (a presence only) the connection isn't running and the presence was just kept for its next login.
    /// </summary>
    private async Task<bool> SendReportingErrorsAsync(int opcode, string what, System.Buffers.ArrayBufferWriter<byte> buffer, GatewayTicket ticket, CancellationToken ct, bool keepAsPresence = false)
    {
        CancellationToken stopping;
        try
        {
            if (buffer.WrittenCount > MaxSendBytes) throw TooBig(opcode, buffer.WrittenCount);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
            stopping = StopToken;
            // Read before any room is taken, so a message that can't be read fails here with nothing held
            StrongBox<JsonElement>? presence = keepAsPresence ? ReadPresence(buffer.WrittenMemory) : null;
            if (keepAsPresence && !IsRunning)
            {
                // Not started, or stopping: nothing can be sent, and that is no error. The presence is kept for the next
                // login, which carries it, and takes no room. Cancelled calls keep nothing, as when the room is waited for.
                ct.ThrowIfCancellationRequested();
                if (presence is not null) _presence = presence;
                // Started while this was kept: the login may already have been built without it, so it is sent as usual
                if (!IsRunning) return false;
            }
            await _sendBudget.ReserveAsync(ticket, ct).ConfigureAwait(false);
            // Accepted for sending, so kept for the next fresh login (see IdentifyAsync) even when the connection is down
            if (presence is not null) _presence = presence;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RaiseError(ex);
            return false;
        }

        WebSocket ws;
        try
        {
            ws = await LockReadySocketAsync(what, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Nothing went out: the room goes to the sends waiting for it
            _sendBudget.GiveBack();
            if (ex is OperationCanceledException) throw;
            RaiseError(ex);
            return false;
        }

        try
        {
            LogGatewaySend(opcode, buffer.WrittenSpan);
            await ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, stopping).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            RaiseError(ex);
            return false;
        }
        finally
        {
            // Counted from now, as it went out on this connection; also when the send failed, as part of it may have
            _sendBudget.Sent();
            _writeLock.Release();
        }
    }
}

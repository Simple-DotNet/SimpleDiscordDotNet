using System.Net.WebSockets;
using System.Text.Json;

namespace SimpleDiscordNet.Gateway;

internal sealed partial class GatewayClient
{
    // Discord allows 120 sends per 60 seconds on a connection. Staying under it leaves room for
    // heartbeats, which skip this limit because a late heartbeat would drop the connection.
    private const int MaxOutboundEventsPerWindow = DiscordLimits.GatewaySendsUsedPerMinute;
    private static readonly TimeSpan OutboundWindow = TimeSpan.FromSeconds(60);

    private readonly Queue<long> _recentSends = new();

    private void ResetSendWindow()
    {
        lock (_recentSends)
        {
            _recentSends.Clear();
        }
    }

    /// <summary>
    /// Waits until another rate-limited event can be sent on this connection.
    /// </summary>
    // A ValueTask: under Discord's send limit it finishes at once, so no task object is created per send
    private async ValueTask WaitForSendSlotAsync(CancellationToken ct)
    {
        while (true)
        {
            long waitMs;
            lock (_recentSends)
            {
                long now = Environment.TickCount64;
                long windowMs = (long)OutboundWindow.TotalMilliseconds;
                while (_recentSends.Count > 0 && now - _recentSends.Peek() >= windowMs)
                {
                    _recentSends.Dequeue();
                }

                if (_recentSends.Count < MaxOutboundEventsPerWindow)
                {
                    _recentSends.Enqueue(now);
                    return;
                }

                waitMs = windowMs - (now - _recentSends.Peek());
            }

            // Only the slow path counts as waiting, so the usual send stays one lock and no atomic adds
            Interlocked.Increment(ref _sendsWaiting);
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, waitMs)), ct).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _sendsWaiting);
            }
        }
    }

    /// <summary>Rate-limited sends in the last 60 seconds on this connection, and the most allowed.</summary>
    internal (int Used, int Limit) GetSendWindow()
    {
        lock (_recentSends)
        {
            long now = Environment.TickCount64;
            long windowMs = (long)OutboundWindow.TotalMilliseconds;
            int used = 0;
            foreach (long sentAt in _recentSends)
            {
                if (now - sentAt < windowMs) used++;
            }
            return (used, MaxOutboundEventsPerWindow);
        }
    }

    private async Task IdentifyAsync(CancellationToken ct)
    {
        if (identifyGate is not null && ShardId is { } shard)
        {
            await identifyGate(shard, ct).ConfigureAwait(false);
        }

        // A fresh login uses one of the token's session starts; a resume doesn't
        try { Identifying?.Invoke(); } catch { /* A counter must not stop the login */ }

        Identify identify = new()
        {
            d = new IdentifyPayload
            {
                token = token.Reveal(),
                intents = (int)intents,
                properties = new IdentifyConnectionProperties(),
                shard = ShardId.HasValue && TotalShards.HasValue ? [ShardId.Value, TotalShards.Value] : null
            }
        };
        System.Buffers.ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, identify, json);
        }
        LogGatewaySend(2, buffer.WrittenSpan);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClientWebSocket ws = _ws;
            await ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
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
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClientWebSocket ws = _ws;
            await ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>
    /// Request all members for a guild via gateway. Discord will respond with GUILD_MEMBERS_CHUNK events.
    /// Requires GuildMembers intent.
    /// </summary>
    public async Task RequestGuildMembersAsync(string guildId, CancellationToken ct = default)
    {
        RequestGuildMembers request = new()
        {
            d = new RequestGuildMembersPayload
            {
                guild_id = guildId,
                query = string.Empty, // empty = all members
                limit = 0 // 0 = no limit
            }
        };
        System.Buffers.ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, request, json);
        }
        LogGatewaySend(8, buffer.WrittenSpan);
        await WaitForSendSlotAsync(ct).ConfigureAwait(false);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClientWebSocket ws = _ws;
            if (ws.State != WebSocketState.Open)
            {
                Error?.Invoke(this, new InvalidOperationException("Cannot request guild members: WebSocket is not open."));
                return;
            }
            await ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Error?.Invoke(this, ex);
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>
    /// Sends a gateway message built by the caller: <c>{"op": opcode, "d": data}</c>. Login, resume and heartbeat
    /// (opcodes 1, 2 and 6) are refused, because the connection sends those itself. It waits for a slot in
    /// Discord's send limit of 120 per 60 seconds, and throws if the connection isn't open.
    /// </summary>
    /// <param name="data">The "d" value as UTF-8 JSON, for example a presence object.</param>
    public async Task SendRawAsync(int opcode, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (opcode is 1 or 2 or 6)
            throw new ArgumentException($"Opcode {opcode} (heartbeat, identify or resume) is sent by the connection itself.", nameof(opcode));
        ArgumentOutOfRangeException.ThrowIfNegative(opcode);

        System.Buffers.ArrayBufferWriter<byte> buffer = new(data.Length + 16);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("op", opcode);
            writer.WritePropertyName("d");
            if (data.IsEmpty) writer.WriteNullValue();
            else writer.WriteRawValue(data.Span, skipInputValidation: false);
            writer.WriteEndObject();
        }
        LogGatewaySend(opcode, buffer.WrittenSpan);
        await WaitForSendSlotAsync(ct).ConfigureAwait(false);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClientWebSocket ws = _ws;
            if (ws.State != WebSocketState.Open)
                throw new InvalidOperationException($"Can't send opcode {opcode}: the gateway connection isn't open.");
            await ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>
    /// Update the bot's presence/status via gateway.
    /// </summary>
    public async Task UpdatePresenceAsync(string status, BotActivity[]? activities, long? since = null, bool afk = false, CancellationToken ct = default)
    {
        UpdatePresence presence = new()
        {
            d = new UpdatePresencePayload
            {
                since = since,
                activities = activities,
                status = status,
                afk = afk
            }
        };
        System.Buffers.ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, presence, json);
        }
        LogGatewaySend(3, buffer.WrittenSpan);
        await WaitForSendSlotAsync(ct).ConfigureAwait(false);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClientWebSocket ws = _ws;
            if (ws.State != WebSocketState.Open)
            {
                Error?.Invoke(this, new InvalidOperationException("Cannot update presence: WebSocket is not open."));
                return;
            }
            await ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Error?.Invoke(this, ex);
        }
        finally { _writeLock.Release(); }
    }
}

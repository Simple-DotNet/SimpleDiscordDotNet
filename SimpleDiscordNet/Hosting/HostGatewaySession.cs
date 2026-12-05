using System.Buffers;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SimpleDiscordNet.Logging;

namespace SimpleDiscordNet.Hosting;

/// <summary>
/// One client session on the host's gateway: the events sent to it, numbered, with the ones the client hasn't confirmed
/// kept so it can resume. A heartbeat confirms everything up to its sequence number, so in steady use only the events
/// since the last heartbeat are kept. A session outlives its connection by the resume window.
/// </summary>
internal sealed class HostSession
{
    private readonly Lock _lock = new();
    private readonly Queue<(long Seq, byte[] Payload)> _recent = new();
    private readonly int _keepBytes;
    private int _recentBytes;
    private long _seq;
    private HostConnection? _connection;

    public HostSession(HostedClient client, string id, int keepBytes)
    {
        Client = client;
        Id = id;
        _keepBytes = keepBytes;
    }

    public HostedClient Client { get; }
    public string Id { get; }

    /// <summary>When the session's connection ended (Environment.TickCount64), or 0 while connected.</summary>
    public long DisconnectedAt { get; private set; }

    public bool IsConnected
    {
        get { lock (_lock) return _connection is not null; }
    }

    /// <summary>Numbers a dispatch, keeps it for resuming and sends it if connected. Never blocks; one allocation.</summary>
    public void Dispatch(string name, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            long seq = ++_seq;
            byte[] payload = HostPayload.Dispatch(name, seq, data);
            if (_keepBytes > 0)
            {
                _recent.Enqueue((seq, payload));
                _recentBytes += payload.Length;
                while (_recentBytes > _keepBytes && _recent.Count > 0) _recentBytes -= _recent.Dequeue().Payload.Length;
            }
            _connection?.Send(payload);
        }
    }

    /// <summary>The client confirmed it has every event up to <paramref name="seq"/> (its heartbeat): those aren't needed to resume.</summary>
    public void Acknowledge(long seq)
    {
        lock (_lock)
        {
            if (seq > _seq) return;
            while (_recent.Count > 0 && _recent.Peek().Seq <= seq) _recentBytes -= _recent.Dequeue().Payload.Length;
        }
    }

    /// <summary>Attaches a connection, sending what it missed after <paramref name="fromSeq"/>. False if those events are gone.</summary>
    public bool Attach(HostConnection connection, long? fromSeq)
    {
        lock (_lock)
        {
            if (fromSeq is { } from)
            {
                if (from < 0 || from > _seq) return false;
                long oldestKept = _recent.Count > 0 ? _recent.Peek().Seq : _seq + 1;
                if (from + 1 < oldestKept) return false; // some it missed are gone
                foreach ((long seq, byte[] payload) in _recent)
                {
                    if (seq > from) connection.Send(payload);
                }
            }
            _connection?.Close(WebSocketCloseStatus.PolicyViolation, "Replaced by a new connection");
            _connection = connection;
            DisconnectedAt = 0;
            return true;
        }
    }

    public void Detach(HostConnection connection)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_connection, connection)) return;
            _connection = null;
            DisconnectedAt = Environment.TickCount64;
        }
    }

    /// <summary>Ends the connection now, for example when the client is removed.</summary>
    public void Close(WebSocketCloseStatus status, string reason)
    {
        lock (_lock) _connection?.Close(status, reason);
    }

    public long Sequence
    {
        get { lock (_lock) return _seq; }
    }
}

/// <summary>One WebSocket connection of a client: a queue of payloads to send and a task that sends them.</summary>
internal sealed class HostConnection
{
    private readonly WebSocket _socket;
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts;
    private readonly long _maxWaitingBytes;
    private long _waitingBytes;
    private sealed record CloseReason(WebSocketCloseStatus Status, string Reason);
    private CloseReason? _closeWith;

    public HostConnection(WebSocket socket, long maxWaitingBytes, CancellationToken stopping)
    {
        _socket = socket;
        _maxWaitingBytes = maxWaitingBytes;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    }

    public CancellationToken Token => _cts.Token;

    /// <summary>
    /// Queues a payload. A client with more than the limit waiting is disconnected, so a slow client can't hold up the
    /// bot or fill its memory; it resumes and gets what it missed.
    /// </summary>
    public void Send(byte[] payload)
    {
        if (Interlocked.Add(ref _waitingBytes, payload.Length) > _maxWaitingBytes || !_outgoing.Writer.TryWrite(payload))
        {
            Interlocked.Add(ref _waitingBytes, -payload.Length);
            Close((WebSocketCloseStatus)4000, "Too far behind");
        }
    }

    public void Close(WebSocketCloseStatus status, string reason)
    {
        Interlocked.CompareExchange(ref _closeWith, new CloseReason(status, reason), null);
        _outgoing.Writer.TryComplete();
    }

    public async Task RunSenderAsync()
    {
        try
        {
            await foreach (byte[] payload in _outgoing.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                await _socket.SendAsync(payload, WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false);
                Interlocked.Add(ref _waitingBytes, -payload.Length);
            }

            // CloseReceived: the client closed first and waits for the host's close in reply
            if (Volatile.Read(ref _closeWith) is { } close && _socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using CancellationTokenSource limit = new(TimeSpan.FromSeconds(5));
                await _socket.CloseOutputAsync(close.Status, close.Reason, limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // The connection ended
        }
        finally
        {
            _cts.Cancel();
        }
    }

    public void Abort()
    {
        _outgoing.Writer.TryComplete();
        _cts.Cancel();
    }
}

/// <summary>Gateway payloads the host writes, as UTF-8 JSON.</summary>
internal static class HostPayload
{
    /// <summary>
    /// {"op":0,"s":seq,"t":"NAME","d":data}, written around the event's bytes so they aren't parsed or copied again:
    /// one exact-size array and nothing else.
    /// </summary>
    public static byte[] Dispatch(string name, long seq, ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> start = "{\"op\":0,\"s\":"u8, middle = ",\"t\":\""u8, end = "\",\"d\":"u8;
        Span<byte> number = stackalloc byte[20];
        seq.TryFormat(number, out int digits, default, CultureInfo.InvariantCulture);

        // Discord's event names are A-Z, 0-9 and _, which need no escaping; anything else is escaped
        bool plain = name.AsSpan().IndexOfAnyExcept(EventNameChars) < 0;
        JsonEncodedText escaped = plain ? default : JsonEncodedText.Encode(name);
        int nameLength = plain ? name.Length : escaped.EncodedUtf8Bytes.Length;

        byte[] payload = new byte[start.Length + digits + middle.Length + nameLength + end.Length + data.Length + 1];
        Span<byte> w = payload;
        start.CopyTo(w); w = w[start.Length..];
        number[..digits].CopyTo(w); w = w[digits..];
        middle.CopyTo(w); w = w[middle.Length..];
        if (plain) Encoding.ASCII.GetBytes(name, w); else escaped.EncodedUtf8Bytes.CopyTo(w);
        w = w[nameLength..];
        end.CopyTo(w); w = w[end.Length..];
        data.CopyTo(w);
        payload[^1] = (byte)'}';
        return payload;
    }

    private static readonly SearchValues<char> EventNameChars = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_");

    public static byte[] Hello(int heartbeatMs) => Encoding.UTF8.GetBytes($"{{\"op\":10,\"d\":{{\"heartbeat_interval\":{heartbeatMs.ToString(CultureInfo.InvariantCulture)}}}}}");

    // Shared: payloads are only read once queued
    public static readonly byte[] HeartbeatAck = "{\"op\":11}"u8.ToArray();

    public static readonly byte[] Heartbeat = "{\"op\":1,\"d\":null}"u8.ToArray();

    public static readonly byte[] InvalidSession = "{\"op\":9,\"d\":false}"u8.ToArray();

    /// <summary>Writes a JSON object with a writer and returns its bytes.</summary>
    public static byte[] Write(Action<Utf8JsonWriter> write)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter json = new(buffer)) write(json);
        return buffer.WrittenSpan.ToArray();
    }
}

/// <summary>
/// Runs one client connection: HELLO, then IDENTIFY or RESUME, then heartbeats and the few client messages the host
/// accepts. Events reach the client through its <see cref="HostSession"/>.
/// </summary>
internal sealed class HostGatewayHandler(ServerHosting host, NativeLogger logger)
{
    // Discord's close codes, as clients expect them
    private const WebSocketCloseStatus UnknownOpcode = (WebSocketCloseStatus)4001;
    private const WebSocketCloseStatus DecodeError = (WebSocketCloseStatus)4002;
    private const WebSocketCloseStatus NotAuthenticated = (WebSocketCloseStatus)4003;
    private const WebSocketCloseStatus AuthenticationFailed = (WebSocketCloseStatus)4004;
    private const WebSocketCloseStatus AlreadyAuthenticated = (WebSocketCloseStatus)4005;
    private const WebSocketCloseStatus RateLimited = (WebSocketCloseStatus)4008;
    private const WebSocketCloseStatus SessionTimedOut = (WebSocketCloseStatus)4009;
    private const int MaxMessageBytes = 64 * 1024;

    public async Task RunAsync(WebSocket socket, CancellationToken stopping)
    {
        HostConnection connection = new(socket, host.Options.MaxWaitingBytes, stopping);
        Task sender = connection.RunSenderAsync();
        HostSession? session = null;
        int heartbeatMs = (int)host.Options.HeartbeatInterval.TotalMilliseconds;
        Queue<long> recentSends = new();
        try
        {
            connection.Send(HostPayload.Hello(heartbeatMs));
            byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxMessageBytes);
            try
            {
                while (!connection.Token.IsCancellationRequested)
                {
                    // A client that stops heartbeating is a zombie; Discord closes those too
                    using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                    wait.CancelAfter(heartbeatMs * 3 / 2 + 5000);
                    int length;
                    try
                    {
                        length = await ReadMessageAsync(socket, buffer, wait.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!connection.Token.IsCancellationRequested)
                    {
                        connection.Close(SessionTimedOut, "No heartbeat");
                        break;
                    }
                    if (length < 0) break;
                    if (length == 0) { connection.Close(DecodeError, "Message too large"); break; }

                    // The same 120 messages per minute Discord allows
                    long now = Environment.TickCount64;
                    recentSends.Enqueue(now);
                    while (recentSends.Count > 0 && now - recentSends.Peek() > 60_000) recentSends.Dequeue();
                    if (recentSends.Count > DiscordLimits.GatewaySendsPerMinute) { connection.Close(RateLimited, "Rate limited"); break; }

                    session = await HandleAsync(connection, session, buffer.AsMemory(0, length)).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            // The client went away
        }
        catch (Exception ex)
        {
            logger.Log(LogLevel.Warning, $"A hosted client's connection failed: {ex.Message}", ex);
        }
        finally
        {
            connection.Close(WebSocketCloseStatus.NormalClosure, "Closing");
            if (session is not null)
            {
                session.Detach(connection);
                host.OnSessionDetached(session);
            }
            await sender.ConfigureAwait(false);
            connection.Abort();
        }
    }

    /// <summary>Reads one message, returning its length, -1 when the socket closed, or 0 when it was too large.</summary>
    private static async Task<int> ReadMessageAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        int length = 0;
        while (true)
        {
            if (length == buffer.Length) return 0;
            ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return -1;
            length += result.Count;
            if (result.EndOfMessage) return length;
        }
    }

    private async Task<HostSession?> HandleAsync(HostConnection connection, HostSession? session, ReadOnlyMemory<byte> message)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(message);
        }
        catch (JsonException)
        {
            connection.Close(DecodeError, "Decode error");
            return session;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("op", out JsonElement opValue) || !opValue.TryGetInt32(out int op))
            {
                connection.Close(DecodeError, "Decode error");
                return session;
            }
            root.TryGetProperty("d", out JsonElement d);

            switch (op)
            {
                case 1: // Heartbeat, carrying the last event the client has
                    if (session is not null && d.ValueKind == JsonValueKind.Number && d.TryGetInt64(out long confirmed)) session.Acknowledge(confirmed);
                    connection.Send(HostPayload.HeartbeatAck);
                    return session;

                case 2: // Identify
                    if (session is not null) { connection.Close(AlreadyAuthenticated, "Already authenticated"); return session; }
                    HostedClient? client = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("token", out JsonElement token) && token.ValueKind == JsonValueKind.String
                        ? host.FindClient(token.GetString()!) : null;
                    if (client is null) { connection.Close(AuthenticationFailed, "Authentication failed"); return null; }
                    HostSession? created = host.NewSession(client);
                    if (created is null) { connection.Close(AuthenticationFailed, "Authentication failed"); return null; }
                    created.Attach(connection, fromSeq: null);
                    try
                    {
                        await host.SendReadyAsync(created, connection.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The client reconnects and logs in again, as it would after a Discord outage
                        logger.Log(LogLevel.Warning, $"Couldn't log {client.Name} in: {ex.Message}");
                        host.EndSession(created);
                        connection.Close((WebSocketCloseStatus)4000, "Unknown error");
                        return null;
                    }
                    host.OnSessionAttached(created);
                    return created;

                case 6: // Resume
                    if (session is not null) { connection.Close(AlreadyAuthenticated, "Already authenticated"); return session; }
                    if (d.ValueKind != JsonValueKind.Object
                        || !d.TryGetProperty("token", out JsonElement resumeToken) || resumeToken.ValueKind != JsonValueKind.String
                        || !d.TryGetProperty("session_id", out JsonElement sessionId) || sessionId.ValueKind != JsonValueKind.String
                        || !d.TryGetProperty("seq", out JsonElement seqValue) || !seqValue.TryGetInt64(out long seq))
                    {
                        connection.Send(HostPayload.InvalidSession);
                        return null;
                    }
                    HostSession? resumed = host.FindSession(resumeToken.GetString()!, sessionId.GetString()!);
                    if (resumed is null || !resumed.Attach(connection, seq))
                    {
                        connection.Send(HostPayload.InvalidSession);
                        return null;
                    }
                    resumed.Dispatch("RESUMED", "{}"u8);
                    host.OnSessionAttached(resumed);
                    return resumed;

                case 3: // Presence: one shared bot can't have a status per server, so it is accepted and ignored
                    if (session is null) connection.Close(NotAuthenticated, "Not authenticated");
                    return session;

                case 4: // Voice state
                case 8: // Request guild members
                    if (session is null) { connection.Close(NotAuthenticated, "Not authenticated"); return session; }
                    await host.ForwardGatewayRequestAsync(session, op, d, connection.Token).ConfigureAwait(false);
                    return session;

                default:
                    if (session is null) connection.Close(NotAuthenticated, "Not authenticated");
                    else connection.Close(UnknownOpcode, "Unknown opcode");
                    return session;
            }
        }
    }
}

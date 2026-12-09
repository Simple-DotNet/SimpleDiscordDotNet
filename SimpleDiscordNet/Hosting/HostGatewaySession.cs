using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Serialization;

namespace SimpleDiscordNet.Hosting;

/// <summary>
/// One client session on the host's gateway: the events sent to it, numbered, with the ones the client hasn't confirmed
/// kept so it can resume. A heartbeat confirms everything up to its sequence number, so in steady use only the events
/// since the last heartbeat are kept. A session outlives its connection by the resume window.
/// A new session collects its server's events while its READY and GUILD_CREATE are built, and sends them after those,
/// so the client never gets an event before it knows its server.
/// </summary>
internal sealed class HostSession
{
    private readonly Lock _lock = new();
    private readonly Queue<(long Seq, byte[] Payload, bool Binary)> _recent = new();
    private readonly int _keepBytes;
    private readonly int _startingLimit;
    private List<StartingEvent>? _starting = [];
    private int _startingBytes;
    private bool _ended;
    private int _recentBytes;
    private long _seq;
    private HostConnection? _connection;
    private bool _answeringMembers;
    private HostConnection? _answerConnection;
    private List<(string Name, byte[] Data)>? _deferredAnswer;
    private long _deferredBytes;

    /// <summary>Bytes of events that may be held while a store member answer is being sent.</summary>
    internal const long MaxDeferredAnswerBytes = 1024 * 1024;

    /// <summary>One event held while the session starts; binary chunks carry the member block instead of JSON.</summary>
    private sealed record StartingEvent(string Name, byte[] Data, ulong GuildId, int ChunkIndex, int ChunkCount, int MemberCount, string? Nonce, bool Binary);

    /// <param name="keepBytes">Bytes of events kept for resuming.</param>
    /// <param name="startingLimit">Bytes of events that may wait while the session starts; more ends the session.</param>
    /// <param name="memberCodec">The member chunk codec the client asked for in IDENTIFY, or 0 for JSON only.</param>
    public HostSession(HostedClient client, string id, int keepBytes, int startingLimit, int memberCodec = 0)
    {
        Client = client;
        Id = id;
        _keepBytes = keepBytes;
        _startingLimit = startingLimit;
        MemberCodec = memberCodec;
    }

    public HostedClient Client { get; }
    public string Id { get; }

    /// <summary>1 when the client asked for binary columnar member chunks; 0 (or anything else) for JSON chunks.</summary>
    public int MemberCodec { get; }

    /// <summary>When the session's connection ended (Environment.TickCount64), or 0 while connected or starting.</summary>
    public long DisconnectedAt { get; private set; }

    public bool IsConnected
    {
        get { lock (_lock) return _connection is { Closing: false }; }
    }

    /// <summary>Numbers a dispatch, keeps it for resuming and sends it if connected. Never blocks; one allocation.</summary>
    public void Dispatch(string name, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (_ended) return;
            if (_answeringMembers && !IsAnswerCritical(name))
            {
                byte[] copy = data.ToArray();
                _deferredBytes += copy.Length + 128; // a generous frame overhead for any event name
                if (_deferredBytes > MaxDeferredAnswerBytes)
                {
                    _ended = true;
                    _connection?.Close((WebSocketCloseStatus)4000, "Too far behind");
                    return;
                }
                _deferredAnswer ??= [];
                _deferredAnswer.Add((name, copy));
                return;
            }
            if (_starting is not null)
            {
                _startingBytes += data.Length;
                if (_startingBytes > _startingLimit) _ended = true; // too busy to start: the client logs in again
                else _starting.Add(new StartingEvent(name, data.ToArray(), 0, 0, 0, 0, null, false));
                return;
            }
            Send(name, data);
        }
    }

    /// <summary>True for an event that must not wait behind a member answer: an interaction's 3-second window and
    /// voice credentials.</summary>
    private static bool IsAnswerCritical(string name) => name is
        "INTERACTION_CREATE" or "VOICE_STATE_UPDATE" or "VOICE_SERVER_UPDATE";

    /// <summary>
    /// Starts a store member answer on the session's current connection, or false when the session is ended,
    /// disconnected or already answering. While it runs, events that can wait are held and sent after the answer, so
    /// an older chunk can't follow a newer event.
    /// </summary>
    public bool TryBeginMemberAnswer()
    {
        lock (_lock)
        {
            if (_ended || _answeringMembers || _connection is not { Closing: false } connection) return false;
            _answeringMembers = true;
            _answerConnection = connection;
            return true;
        }
    }

    /// <summary>The connection the current answer started on, or null when none is running.</summary>
    public HostConnection? AnswerConnection
    {
        get { lock (_lock) return _answerConnection; }
    }

    /// <summary>True while an answer's original connection is still the session's and open.</summary>
    public bool IsAnswerConnection(HostConnection connection)
    {
        lock (_lock) return !_ended && !connection.Closing && ReferenceEquals(_connection, connection);
    }

    /// <summary>Bytes an answer may still queue on this session's connection.</summary>
    public long AnswerRoom
    {
        get { lock (_lock) return _connection is { Closing: false } connection ? connection.AnswerRoom : 0; }
    }

    /// <summary>Ends a store member answer and sends the events it held back, in order.</summary>
    public void EndMemberAnswer()
    {
        lock (_lock)
        {
            _answeringMembers = false;
            _answerConnection = null;
            if (_ended || _deferredAnswer is not { Count: > 0 } deferred)
            {
                _deferredAnswer = null;
                _deferredBytes = 0;
                return;
            }
            foreach ((string name, byte[] data) in deferred) Send(name, data, answer: true);
            _deferredAnswer = null;
            _deferredBytes = 0;
        }
    }

    /// <summary>Sends one JSON chunk on the connection the answer started on; false if it is no longer that one.</summary>
    public bool DispatchAnswer(HostConnection connection, string name, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (_ended || !ReferenceEquals(_connection, connection) || connection.Closing) return false;
            Send(name, data, answer: true);
            return true;
        }
    }

    /// <summary>Sends one binary block on the connection the answer started on; false if it is no longer that one.</summary>
    public bool DispatchAnswerBinary(HostConnection connection, ulong guildId, int chunkIndex, int chunkCount, int memberCount, string? nonce, ReadOnlySpan<byte> block)
    {
        lock (_lock)
        {
            if (_ended || !ReferenceEquals(_connection, connection) || connection.Closing) return false;
            SendBinary(guildId, chunkIndex, chunkCount, memberCount, nonce, block, answer: true);
            return true;
        }
    }

    /// <summary>
    /// Numbers a binary member chunk, keeps it for resuming and sends it if connected. The client must have asked for
    /// the columnar member codec in IDENTIFY.
    /// </summary>
    public void DispatchBinary(ulong guildId, int chunkIndex, int chunkCount, int memberCount, string? nonce, ReadOnlySpan<byte> block)
    {
        lock (_lock)
        {
            if (_ended) return;
            if (_starting is not null)
            {
                byte[] copy = block.ToArray();
                int size = copy.Length + (nonce?.Length ?? 0);
                _startingBytes += size;
                if (_startingBytes > _startingLimit) _ended = true;
                else _starting.Add(new StartingEvent(string.Empty, copy, guildId, chunkIndex, chunkCount, memberCount, nonce, true));
                return;
            }
            SendBinary(guildId, chunkIndex, chunkCount, memberCount, nonce, block);
        }
    }

    /// <summary>Copies the dispatches held while the session starts, so a store built meanwhile can apply them.</summary>
    public List<(string Name, byte[] Data)> CopyStartingEvents()
    {
        lock (_lock)
        {
            if (_starting is null) return [];
            List<(string Name, byte[] Data)> events = [];
            foreach (StartingEvent held in _starting)
                if (!held.Binary) events.Add((held.Name, held.Data));
            return events;
        }
    }

    private void Send(string name, ReadOnlySpan<byte> data, bool always = false, bool answer = false)
    {
        long seq = ++_seq;
        byte[] payload = HostPayload.Dispatch(name, seq, data);
        Keep(seq, payload, binary: false, always, answer);
    }

    private void SendBinary(ulong guildId, int chunkIndex, int chunkCount, int memberCount, string? nonce, ReadOnlySpan<byte> block, bool always = false, bool answer = false)
    {
        long seq = ++_seq;
        byte[] payload = HostPayload.MemberChunk(seq, guildId, chunkIndex, chunkCount, memberCount, nonce, block);
        Keep(seq, payload, binary: true, always, answer);
    }

    private void Keep(long seq, byte[] payload, bool binary, bool always, bool answer = false)
    {
        if (_keepBytes > 0)
        {
            _recent.Enqueue((seq, payload, binary));
            _recentBytes += payload.Length;
            // The newest is always kept, even alone over the limit, so a client can resume after one large event
            while (_recentBytes > _keepBytes && _recent.Count > 1) _recentBytes -= _recent.Dequeue().Payload.Length;
        }
        _connection?.Send(payload, binary, always, answer);
    }

    /// <summary>
    /// Starts a new session on its connection: READY, then GUILD_CREATE (when the server could be read), then the events
    /// that came while they were built. READY and GUILD_CREATE go whatever their size, as one large event does: a big
    /// server's login must not close the connection it is made on. False if the session was ended meanwhile.
    /// </summary>
    public bool Start(HostConnection connection, byte[] ready, byte[]? guildCreate)
    {
        lock (_lock)
        {
            if (_ended || _starting is not { } waiting) return false;
            _starting = null;
            _connection = connection;
            DisconnectedAt = 0;
            Send("READY", ready, always: true);
            if (guildCreate is not null) Send("GUILD_CREATE", guildCreate, always: true);
            foreach (StartingEvent waitingEvent in waiting)
            {
                if (waitingEvent.Binary)
                    SendBinary(waitingEvent.GuildId, waitingEvent.ChunkIndex, waitingEvent.ChunkCount, waitingEvent.MemberCount,
                        waitingEvent.Nonce, waitingEvent.Data);
                else
                    Send(waitingEvent.Name, waitingEvent.Data);
            }
            return true;
        }
    }

    private static long s_made;

    /// <summary>The order sessions were made in (rising), so a client's oldest can be ended first.</summary>
    public long CreatedAt { get; } = Interlocked.Increment(ref s_made);

    /// <summary>The client confirmed it has every event up to <paramref name="seq"/> (its heartbeat): those aren't needed to resume.</summary>
    public void Acknowledge(long seq)
    {
        lock (_lock)
        {
            if (seq > _seq) return;
            while (_recent.Count > 0 && _recent.Peek().Seq <= seq) _recentBytes -= _recent.Dequeue().Payload.Length;
        }
    }

    /// <summary>
    /// Attaches a resuming connection, sending what it missed after <paramref name="fromSeq"/> and then RESUMED, all
    /// under the session's lock, so no live event can come between them. False if those events are gone, the session
    /// has ended or never started, or resuming is off (no events are kept). What it missed goes whatever its size: it is
    /// at most the resume buffer and one large event.
    /// </summary>
    public bool Resume(HostConnection connection, long fromSeq)
    {
        lock (_lock)
        {
            if (_ended || _starting is not null || _keepBytes == 0) return false;
            if (fromSeq < 0 || fromSeq > _seq) return false;
            long oldestKept = _recent.Count > 0 ? _recent.Peek().Seq : _seq + 1;
            if (fromSeq + 1 < oldestKept) return false; // some it missed are gone
            foreach ((long seq, byte[] payload, bool binary) in _recent)
            {
                if (seq > fromSeq) connection.Send(payload, binary, always: true);
            }
            _connection?.Close(WebSocketCloseStatus.PolicyViolation, "Replaced by a new connection");
            _connection = connection;
            DisconnectedAt = 0;
            // Discord sends RESUMED once the missed events are replayed, before anything new
            Send("RESUMED", "{}"u8, always: true);
            return true;
        }
    }

    /// <summary>Lets go of the connection if it is still this session's. False when another connection has taken the session (a resume).</summary>
    public bool Detach(HostConnection connection)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_connection, connection)) return false;
            _connection = null;
            DisconnectedAt = Environment.TickCount64;
            return true;
        }
    }

    /// <summary>
    /// Ends the session for good, closing its connection with <paramref name="status"/> if it has one. It can't be
    /// started or resumed after this.
    /// </summary>
    public void End(WebSocketCloseStatus status, string reason)
    {
        lock (_lock)
        {
            _ended = true;
            _starting = null;
            _connection?.Close(status, reason);
        }
    }

    /// <summary>Ends the session if it has been without a connection for longer than <paramref name="windowMs"/>. True if it ended.</summary>
    public bool TryExpire(long now, long windowMs)
    {
        lock (_lock)
        {
            if (_ended) return true;
            if (_connection is not null || DisconnectedAt == 0 || now - DisconnectedAt <= windowMs) return false;
            _ended = true;
            return true;
        }
    }

    public long Sequence
    {
        get { lock (_lock) return _seq; }
    }
}

/// <summary>One WebSocket connection of a client: a queue of payloads to send and a task that sends them.</summary>
internal sealed class HostConnection : IDisposable
{
    /// <summary>How long a closing connection may take to send what is queued; after that it is cut.</summary>
    internal static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(5);

    private readonly WebSocket _socket;
    private readonly Channel<Outgoing> _outgoing = Channel.CreateUnbounded<Outgoing>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts;
    private readonly long _maxWaitingBytes;
    private readonly long _maxAnswerBytes;
    // Bytes of ordinary payloads waiting, which the limit applies to
    private long _waitingBytes;
    // Bytes of member-answer payloads waiting, which the answer budget applies to
    private long _answerBytes;
    // 1 while a lone payload over the limit is waiting (see Send)
    private int _largeWaiting;
    private sealed record CloseReason(WebSocketCloseStatus Status, string Reason);
    private CloseReason? _closeWith;

    /// <summary>How a waiting payload counts: towards the limit, not at all (the host bounds it), or as the one large payload.</summary>
    private enum Kind
    {
        Counted,
        Always,
        Large,
        Answer,
    }

    private readonly record struct Outgoing(byte[] Payload, Kind Kind, bool Binary);

    public HostConnection(WebSocket socket, long maxWaitingBytes, long maxAnswerBytes, CancellationToken stopping)
    {
        _socket = socket;
        _maxWaitingBytes = maxWaitingBytes;
        _maxAnswerBytes = maxAnswerBytes;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    }

    public CancellationToken Token => _cts.Token;

    /// <summary>
    /// True once an IDENTIFY or RESUME on this connection was accepted (a known key, and the login allowed to start),
    /// so the time limit for logging in no longer applies, even while the READY is still being built.
    /// </summary>
    public bool LoggedIn { get => Volatile.Read(ref _loggedIn); set => Volatile.Write(ref _loggedIn, value); }
    private bool _loggedIn;

    /// <summary>
    /// Queues a payload. A client with more than the limit of ordinary payloads waiting is disconnected, so a slow client
    /// can't hold up the bot or fill its memory; it resumes and gets what it missed. One payload over the limit is still
    /// sent when no other ordinary payload and no other such large one is waiting, so a large event (a big server's
    /// GUILD_CREATE) doesn't disconnect every client; it doesn't count towards the limit while it waits, so the events
    /// after it don't disconnect the client either. <paramref name="always"/> queues it whatever is waiting, without
    /// counting it: for a login's READY and GUILD_CREATE and a resume's missed events, whose size the host bounds itself.
    /// <paramref name="answer"/> charges it to the member-answer budget instead: a large answer may queue without
    /// disconnecting a slow client, up to <see cref="AnswerRoom"/>.
    /// </summary>
    public void Send(byte[] payload, bool binary = false, bool always = false, bool answer = false)
    {
        Kind kind;
        if (answer)
        {
            if (_maxAnswerBytes <= 0)
            {
                Close((WebSocketCloseStatus)4000, "Too far behind");
                return;
            }
            long queued = Interlocked.Add(ref _answerBytes, payload.Length);
            if (queued > _maxAnswerBytes)
            {
                Interlocked.Add(ref _answerBytes, -payload.Length);
                Close((WebSocketCloseStatus)4000, "Too far behind");
                return;
            }
            kind = Kind.Answer;
        }
        else if (always)
        {
            kind = Kind.Always;
        }
        else
        {
            kind = Kind.Counted;
            long waiting = Interlocked.Add(ref _waitingBytes, payload.Length);
            if (waiting > _maxWaitingBytes)
            {
                Interlocked.Add(ref _waitingBytes, -payload.Length);
                // Alone over the limit: it goes, as the one large payload, if nothing ordinary and no other large one waits
                if (waiting != payload.Length || Interlocked.CompareExchange(ref _largeWaiting, 1, 0) != 0)
                {
                    Close((WebSocketCloseStatus)4000, "Too far behind");
                    return;
                }
                kind = Kind.Large;
            }
        }
        if (!_outgoing.Writer.TryWrite(new Outgoing(payload, kind, binary)))
        {
            Sent(new Outgoing(payload, kind, binary));
            Close((WebSocketCloseStatus)4000, "Too far behind");
        }
    }

    /// <summary>Bytes of member answer that may still be queued on this connection.</summary>
    public long AnswerRoom => _maxAnswerBytes <= 0 ? 0 : Math.Max(0, _maxAnswerBytes - Interlocked.Read(ref _answerBytes));

    /// <summary>The close status a close was requested with, or null (tests and diagnostics).</summary>
    internal WebSocketCloseStatus? CloseRequested => Volatile.Read(ref _closeWith)?.Status;

    /// <summary>True once a close was requested; queued payloads may still drain.</summary>
    public bool Closing => Volatile.Read(ref _closeWith) is not null;

    /// <summary>A payload left the queue (sent, or never queued): it no longer counts.</summary>
    private void Sent(Outgoing outgoing)
    {
        if (outgoing.Kind == Kind.Counted) Interlocked.Add(ref _waitingBytes, -outgoing.Payload.Length);
        else if (outgoing.Kind == Kind.Answer) Interlocked.Add(ref _answerBytes, -outgoing.Payload.Length);
        else if (outgoing.Kind == Kind.Large) Volatile.Write(ref _largeWaiting, 0);
    }

    /// <summary>Sends what is queued and then a close frame, within <see cref="CloseLimit"/>; the first close wins.</summary>
    public void Close(WebSocketCloseStatus status, string reason)
    {
        if (Interlocked.CompareExchange(ref _closeWith, new CloseReason(status, reason), null) is not null) return;
        _outgoing.Writer.TryComplete();
        try
        {
            _cts.CancelAfter(CloseLimit);
        }
        catch (ObjectDisposedException)
        {
            // The connection already ended
        }
    }

    public async Task RunSenderAsync()
    {
        try
        {
            await foreach (Outgoing outgoing in _outgoing.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                await _socket.SendAsync(outgoing.Payload,
                    outgoing.Binary ? WebSocketMessageType.Binary : WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false);
                Sent(outgoing);
            }

            // CloseReceived: the client closed first and waits for the host's close in reply
            if (Volatile.Read(ref _closeWith) is { } close && _socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using CancellationTokenSource limit = new(CloseLimit);
                await _socket.CloseOutputAsync(close.Status, close.Reason, limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException or IOException)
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

    public void Dispose() => _cts.Dispose();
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

    /// <summary>
    /// A binary member chunk: the framing the host sends for one stored member block. The block keeps its own codec
    /// header and is not decoded or re-encoded on the way.
    /// </summary>
    public static byte[] MemberChunk(long seq, ulong guildId, int chunkIndex, int chunkCount, int memberCount, string? nonce, ReadOnlySpan<byte> block)
    {
        byte codec = block.Length > 0 ? block[0] : ColumnarJson.CodecRaw;
        byte version = block.Length > 1 ? block[1] : ColumnarJson.Version;
        int nonceLength = nonce is null ? 0 : Encoding.UTF8.GetByteCount(nonce);
        if (nonceLength > 255) nonceLength = 0;
        byte[] payload = new byte[4 + 8 + 8 + 4 + 4 + 2 + 1 + nonceLength + block.Length];
        Span<byte> span = payload;
        span[0] = ColumnarJson.MemberChunkKind;
        span[1] = codec;
        span[2] = version;
        span[3] = 0; // flags
        int offset = 4;
        BinaryPrimitives.WriteUInt64LittleEndian(span[offset..], (ulong)seq);
        offset += 8;
        BinaryPrimitives.WriteUInt64LittleEndian(span[offset..], guildId);
        offset += 8;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], (uint)chunkIndex);
        offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], (uint)chunkCount);
        offset += 4;
        BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], (ushort)Math.Clamp(memberCount, 0, ushort.MaxValue));
        offset += 2;
        span[offset++] = (byte)nonceLength;
        if (nonceLength > 0)
        {
            Encoding.UTF8.GetBytes(nonce!, span.Slice(offset, nonceLength));
            offset += nonceLength;
        }
        block.CopyTo(span[offset..]);
        return payload;
    }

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
    internal const int MaxMessageBytes = 64 * 1024;

    /// <summary>How long <see cref="DrainAsync"/> waits for the client to answer the host's close.</summary>
    private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(2);

    /// <summary>The most <see cref="DrainAsync"/> reads and drops.</summary>
    private const long DrainBytes = 64L * 1024 * 1024;

    /// <summary>
    /// After the host sent its close frame (the socket is in CloseSent): reads and drops what the client still sends, until
    /// it answers with its close, goes away, or <see cref="DrainLimit"/> or <see cref="DrainBytes"/> is reached. Closing a
    /// connection that still has unread data makes the system reset it, and the client may then lose the close frame it
    /// was sent; a message the host stopped reading (one over <see cref="MaxMessageBytes"/>) leaves exactly that. Like
    /// the web server's linger after an HTTP reply (see WebConnection). Nothing is thrown: this is on the way out.
    /// </summary>
    internal static async Task DrainAsync(WebSocket socket, CancellationToken stopping)
    {
        if (socket.State != WebSocketState.CloseSent) return;
        byte[] scratch = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            limit.CancelAfter(DrainLimit);
            long dropped = 0;
            while (socket.State == WebSocketState.CloseSent && dropped < DrainBytes)
            {
                ValueWebSocketReceiveResult part = await socket.ReceiveAsync(scratch.AsMemory(), limit.Token).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close) break;
                dropped += part.Count;
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException or InvalidOperationException)
        {
            // The client went away, or the time is up: the connection closes now
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }


    /// <summary>
    /// Bytes each connection keeps for reading: enough for heartbeats and most messages. A larger message (an IDENTIFY
    /// with a long presence, say) borrows a <see cref="MaxMessageBytes"/> buffer only while it is read and handled, so
    /// an idle connection doesn't hold one.
    /// </summary>
    private const int SmallMessageBytes = 1024;

    /// <summary>
    /// What one connection has: its session once logged in, and the login being built (its READY and GUILD_CREATE take
    /// REST calls, which run beside the read loop so heartbeats are still answered meanwhile).
    /// </summary>
    private sealed class ConnectionState
    {
        private HostSession? _session;

        /// <summary>Set by the login when it started, or by a resume; read by the read loop.</summary>
        public HostSession? Session { get => Volatile.Read(ref _session); set => Volatile.Write(ref _session, value); }

        /// <summary>The login being built, or done; only the read loop sets it.</summary>
        public Task? Login { get; set; }

        private readonly Lock _queueGate = new();
        private List<(int Op, byte[] Message)>? _waiting = [];

        /// <summary>
        /// Keeps a request (op 4, 8 or 31) the client sent while its login was being built, to be sent once it is done.
        /// False when the login is already done (the caller handles the request now) or when too many already wait.
        /// </summary>
        /// <param name="full">True when the request wasn't kept because too many wait.</param>
        public bool TryQueue(int op, byte[] message, out bool full)
        {
            lock (_queueGate)
            {
                full = false;
                if (_waiting is null) return false;
                if (_waiting.Count >= MaxWaitingRequests) { full = true; return false; }
                _waiting.Add((op, message));
                return true;
            }
        }

        /// <summary>Ends the queue: the requests kept so far (none for a login that failed), and later ones aren't kept.</summary>
        public List<(int Op, byte[] Message)> TakeQueue(bool keep)
        {
            lock (_queueGate)
            {
                List<(int Op, byte[] Message)> taken = keep && _waiting is not null ? _waiting : [];
                _waiting = null;
                return taken;
            }
        }
    }

    /// <summary>How many voice, member and soundboard requests a connection may send before its login ends (see <see cref="ConnectionState.TryQueue"/>); a real client sends none.</summary>
    private const int MaxWaitingRequests = 16;

    public async Task RunAsync(WebSocket socket, CancellationToken stopping)
    {
        using HostConnection connection = new(socket, host.Options.MaxWaitingBytes, host.Options.MaxMemberAnswerBytes, stopping);
        Task sender = connection.RunSenderAsync();
        ConnectionState state = new();
        // HeartbeatInterval is at most an hour (see its Validate), so this fits
        int heartbeatMs = (int)host.Options.HeartbeatInterval.TotalMilliseconds;
        TimeSpan silentLimit = TimeSpan.FromMilliseconds(heartbeatMs * 1.5 + 5000);
        Queue<long> recentSends = new();
        host.Track(connection);
        try
        {
            connection.Send(HostPayload.Hello(heartbeatMs));
            // One that hasn't logged in gets only a short time to do so, so a connection without a key can't hold a
            // place. Closed from a timer rather than by ending the read, so the close (4003) still reaches the client.
            // An accepted IDENTIFY or RESUME stops it at once (HostConnection.LoggedIn), before the READY is built
            // Not linked to the connection's token: the callback does nothing once the connection is ending anyway
            using CancellationTokenSource identifyWait = new(host.Options.IdentifyTimeout, host.GatewayTime);
            using CancellationTokenRegistration notLoggedIn = identifyWait.Token.Register(() =>
            {
                if (!connection.LoggedIn && !connection.Token.IsCancellationRequested) connection.Close(NotAuthenticated, "Not authenticated");
            });
            // A client that stops sending (no heartbeat) is a zombie; Discord closes those too. Closed from a timer as
            // well: cancelling the read would cut the socket, and the close (4009) would never reach the client
            using CancellationTokenSource silence = new(silentLimit, host.GatewayTime);
            using CancellationTokenRegistration silent = silence.Token.Register(() =>
            {
                if (!connection.Token.IsCancellationRequested) connection.Close(SessionTimedOut, "No heartbeat");
            });
            byte[] small = new byte[SmallMessageBytes];
            while (!connection.Token.IsCancellationRequested)
            {
                Message message = await ReadMessageAsync(socket, small, connection.Token).ConfigureAwait(false);
                try
                {
                    // Anything the client sends shows it is there: its time starts again (CancelAfter moves the timer;
                    // TryReset would also drop the registration above). Already up: it is being closed
                    if (silence.IsCancellationRequested) break;
                    silence.CancelAfter(silentLimit);
                    if (message.Length == TooLarge) { connection.Close(DecodeError, "Message too large"); break; }
                    if (message.Length < 0) break; // the client closed
                    if (message.Length == 0) { connection.Close(DecodeError, "Decode error"); break; } // an empty message is no JSON

                    // The same 120 messages per minute Discord allows
                    long now = Environment.TickCount64;
                    recentSends.Enqueue(now);
                    while (recentSends.Count > 0 && now - recentSends.Peek() > 60_000) recentSends.Dequeue();
                    if (recentSends.Count > DiscordLimits.GatewaySendsPerMinute) { connection.Close(RateLimited, "Rate limited"); break; }

                    await HandleAsync(connection, state, message.Buffer.AsMemory(0, message.Length)).ConfigureAwait(false);
                }
                finally
                {
                    if (message.Rented) ArrayPool<byte>.Shared.Return(message.Buffer);
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException)
        {
            // The client went away, or the connection was closed or cut
        }
        catch (Exception ex)
        {
            logger.Log(LogLevel.Warning, $"A hosted client's connection failed: {ex.Message}", ex);
        }
        finally
        {
            connection.Close(WebSocketCloseStatus.NormalClosure, "Closing");
            if (state.Login is { IsCompleted: false } login)
            {
                // The sender ends the connection's token once the close is out, which ends the login's REST calls;
                // the session the login may still set is let go of after it
                await sender.ConfigureAwait(false);
                await login.ConfigureAwait(false);
            }
            // Raised only when this connection still had the session: after a resume on another connection, the
            // client is still connected
            if (state.Session is { } session && session.Detach(connection)) host.OnSessionDetached(session);
            await sender.ConfigureAwait(false);
            connection.Abort();
            host.Untrack(connection);
        }
    }

    /// <param name="Buffer">Where the message is: the connection's small buffer, or one borrowed from the pool.</param>
    /// <param name="Length">Its length (0 for an empty message), -1 when the socket closed, or <see cref="TooLarge"/>.</param>
    /// <param name="Rented">True when <paramref name="Buffer"/> goes back to the pool after the message is handled.</param>
    private readonly record struct Message(byte[] Buffer, int Length, bool Rented);

    /// <summary>The <see cref="Message.Length"/> of a message that didn't fit in <see cref="MaxMessageBytes"/>.</summary>
    private const int TooLarge = -2;

    /// <summary>
    /// Reads one message into <paramref name="small"/>, moving to a borrowed buffer of <see cref="MaxMessageBytes"/>
    /// when it doesn't fit.
    /// </summary>
    private static async Task<Message> ReadMessageAsync(WebSocket socket, byte[] small, CancellationToken ct)
    {
        byte[] buffer = small;
        bool rented = false;
        int length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (rented) return new Message(buffer, TooLarge, true);
                    byte[] large = ArrayPool<byte>.Shared.Rent(MaxMessageBytes);
                    small.AsSpan(0, length).CopyTo(large);
                    buffer = large;
                    rented = true;
                }
                int room = (rented ? MaxMessageBytes : buffer.Length) - length;
                if (room <= 0) return new Message(buffer, TooLarge, rented);
                ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(length, room), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return new Message(buffer, -1, rented);
                length += result.Count;
                if (result.EndOfMessage) return new Message(buffer, length, rented);
            }
        }
        catch
        {
            if (rented) ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    /// <summary>The member chunk codec the client advertised in IDENTIFY, or 0 for JSON chunks.</summary>
    private static int MemberCodecOf(JsonElement identify)
    {
        if (identify.ValueKind != JsonValueKind.Object
            || !identify.TryGetProperty("sdn"u8, out JsonElement sdn) || sdn.ValueKind != JsonValueKind.Object
            || !sdn.TryGetProperty("memberCodec"u8, out JsonElement codec) || codec.ValueKind != JsonValueKind.Number
            || !codec.TryGetInt32(out int value)) return 0;
        return value == ColumnarJson.MemberCodecColumnar ? value : 0;
    }

    private async Task HandleAsync(HostConnection connection, ConnectionState state, ReadOnlyMemory<byte> message)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(message);
        }
        catch (JsonException)
        {
            connection.Close(DecodeError, "Decode error");
            return;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("op", out JsonElement opValue) || opValue.ValueKind != JsonValueKind.Number || !opValue.TryGetInt32(out int op))
            {
                connection.Close(DecodeError, "Decode error");
                return;
            }
            root.TryGetProperty("d", out JsonElement d);
            HostSession? session = state.Session;
            // An IDENTIFY was accepted and its READY is still being built
            bool loggingIn = session is null && state.Login is not null;

            switch (op)
            {
                case 1: // Heartbeat, carrying the last event the client has; answered while a login is built too
                    if (session is not null && d.ValueKind == JsonValueKind.Number && d.TryGetInt64(out long confirmed)) session.Acknowledge(confirmed);
                    connection.Send(HostPayload.HeartbeatAck);
                    return;

                case 2: // Identify
                    if (session is not null || loggingIn) { connection.Close(AlreadyAuthenticated, "Already authenticated"); return; }
                    // A token that isn't valid UTF-8 is read as no token (TextOrNull), not left to throw
                    HostedClient? client = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("token", out JsonElement token) && token.ValueKind == JsonValueKind.String
                        && HostRouteGuard.TextOrNull(token) is { } tokenText
                        ? host.FindClient(tokenText) : null;
                    if (client is null) { connection.Close(AuthenticationFailed, "Authentication failed"); return; }
                    // One login per client every 5 seconds, as Discord's max_concurrency 1: each costs the bot REST calls
                    if (!client.TryStartLogin(Environment.TickCount64, host.Options.ClientLoginInterval))
                    {
                        connection.Send(HostPayload.InvalidSession);
                        return;
                    }
                    HostSession? created = host.NewSession(client, MemberCodecOf(d));
                    if (created is null) { connection.Close(AuthenticationFailed, "Authentication failed"); return; }
                    // Accepted: building the READY takes REST calls, which may outlast the time limit for logging in.
                    // They run beside this loop, so the client's heartbeats are still answered meanwhile
                    connection.LoggedIn = true;
                    state.Login = LoginAsync(connection, state, created);
                    return;

                case 6: // Resume
                    if (session is not null || loggingIn) { connection.Close(AlreadyAuthenticated, "Already authenticated"); return; }
                    if (d.ValueKind != JsonValueKind.Object
                        || !d.TryGetProperty("token", out JsonElement resumeToken) || resumeToken.ValueKind != JsonValueKind.String
                        || !d.TryGetProperty("session_id", out JsonElement sessionId) || sessionId.ValueKind != JsonValueKind.String
                        || !d.TryGetProperty("seq", out JsonElement seqValue) || seqValue.ValueKind != JsonValueKind.Number || !seqValue.TryGetInt64(out long seq))
                    {
                        connection.Send(HostPayload.InvalidSession);
                        return;
                    }
                    // A token or session ID that isn't valid UTF-8 names no session
                    HostSession? resumed = HostRouteGuard.TextOrNull(resumeToken) is { } resumeText && HostRouteGuard.TextOrNull(sessionId) is { } sessionText
                        ? host.FindSession(resumeText, sessionText) : null;
                    // Resume sends what was missed and RESUMED itself, before any new event
                    if (resumed is null || !resumed.Resume(connection, seq))
                    {
                        connection.Send(HostPayload.InvalidSession);
                        return;
                    }
                    connection.LoggedIn = true;
                    state.Session = resumed;
                    host.OnSessionAttached(resumed);
                    return;

                case 3: // Presence: one shared bot can't have a status per server, so it is accepted and ignored
                    if (session is null && !loggingIn) connection.Close(NotAuthenticated, "Not authenticated");
                    return;

                case 4: // Voice state
                case 8: // Request guild members
                case 31: // Request soundboard sounds
                    if (loggingIn)
                    {
                        // Sent before its READY arrived: kept (not waited for here, so the heartbeats after it are still
                        // answered) and passed on when the login ends, as it would be after it. Too large a message is
                        // refused now, as it is after the login
                        if (message.Length > ServerHosting.MaxClientGatewayRequestBytes)
                        {
                            connection.Close(DecodeError, "Payload too large");
                            return;
                        }
                        if (state.TryQueue(op, message.ToArray(), out bool full)) return;
                        if (full) { connection.Close(RateLimited, "Rate limited"); return; }
                        // The login ended just now: it is handled as one after it
                        session = state.Session;
                        if (session is null) return; // the login failed, and the connection is being closed
                    }
                    if (session is null) { connection.Close(NotAuthenticated, "Not authenticated"); return; }
                    PassOnRequest(connection, session, op, message, d);
                    return;

                default:
                    if (session is null && !loggingIn) connection.Close(NotAuthenticated, "Not authenticated");
                    else connection.Close(UnknownOpcode, "Unknown opcode");
                    return;
            }
        }
    }

    /// <summary>
    /// Passes a client's voice state (op 4), member request (op 8) or soundboard request (op 31) on, after the checks
    /// that apply to every one.
    /// </summary>
    private void PassOnRequest(HostConnection connection, HostSession session, int op, ReadOnlyMemory<byte> message, JsonElement d)
    {
        // A removed client's connection is closing: nothing more of it goes to Discord
        if (session.Client.Removed) return;
        // These go out on the shard's connection, which Discord closes (4002) for a message over 4096 bytes:
        // one that large closes the client's connection instead, and nothing is sent
        if (message.Length > ServerHosting.MaxClientGatewayRequestBytes)
        {
            connection.Close(DecodeError, "Payload too large");
            return;
        }
        if (!session.Client.TryGatewayRequest(Environment.TickCount64, host.Options.ClientGatewayRequestsPerMinute))
        {
            connection.Close(RateLimited, "Rate limited");
            return;
        }
        // Not awaited: a send waiting for its turn on the shard must not hold up this client's heartbeat
        // replies. The request's data is copied (and its size checked) before the forward first waits, so d
        // may go away after.
        _ = host.ForwardGatewayRequestAsync(session, op, d, connection.Token, connection);
    }

    /// <summary>Passes on the requests a client sent while its login was built, in the order it sent them.</summary>
    private void PassOnWaiting(HostConnection connection, HostSession session, List<(int Op, byte[] Message)> waiting)
    {
        foreach ((int op, byte[] message) in waiting)
        {
            if (connection.Token.IsCancellationRequested) return;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(message);
                doc.RootElement.TryGetProperty("d", out JsonElement d);
                PassOnRequest(connection, session, op, message, d);
            }
            catch (JsonException)
            {
                // Parsed once when it arrived: not expected again
            }
        }
    }

    /// <summary>
    /// Builds and sends a login's READY and GUILD_CREATE, then sets the connection's session and passes on the requests
    /// the client sent meanwhile. Never throws: a failed login ends the session and closes the connection, so the client
    /// logs in again.
    /// </summary>
    private async Task LoginAsync(HostConnection connection, ConnectionState state, HostSession created)
    {
        bool started;
        try
        {
            started = await host.SendReadyAsync(created, connection, connection.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The connection ended while the login was built
            state.TakeQueue(keep: false);
            host.EndSession(created);
            return;
        }
        catch (Exception ex)
        {
            // The client reconnects and logs in again, as it would after a Discord outage
            state.TakeQueue(keep: false);
            logger.Log(LogLevel.Warning, $"Couldn't log {created.Client.Name} in: {ex.Message}");
            host.EndSession(created);
            connection.Close((WebSocketCloseStatus)4000, "Unknown error");
            return;
        }
        if (!started)
        {
            // Removed while it logged in, or too many events came meanwhile
            state.TakeQueue(keep: false);
            host.EndSession(created);
            connection.Close(created.Client.Removed ? AuthenticationFailed : (WebSocketCloseStatus)4000, created.Client.Removed ? "Authentication failed" : "Unknown error");
            return;
        }
        state.Session = created;
        host.OnSessionAttached(created);
        PassOnWaiting(connection, created, state.TakeQueue(keep: true));
    }
}

using System.Net.WebSockets;
using System.Text.Json;
using SimpleDiscordNet.Logging;

namespace SimpleDiscordNet.Gateway;

internal sealed partial class GatewayClient
{
    // Discord's "do not reconnect" close codes: bad token, invalid shard, sharding required,
    // invalid API version, invalid intents, and disallowed (privileged) intents.
    private static bool IsFatalCloseCode(int closeCode) => closeCode is 4004 or 4010 or 4011 or 4012 or 4013 or 4014;

    // These close codes mean the session can't be resumed, so the next connection identifies.
    private static bool IsSessionEndingCloseCode(int closeCode) => closeCode is 4007 or 4009;

    private static readonly TimeSpan InvalidSessionCloseDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The largest gateway message accepted: 16 MiB. Discord documents a size only for what a client sends (4096
    /// bytes), none for what it receives, so the cap is set far above what one event normally needs (a large server's
    /// GUILD_CREATE is the biggest) and low enough that a broken or hostile custom gateway can't grow the buffer until
    /// the process runs out of memory. A longer message closes the connection with 1009 (message too big) and the
    /// connection is opened again with a resume.
    /// </summary>
    internal const int MaxMessageBytes = 16 * 1024 * 1024;

    // The receive buffer goes back to its first size once a message past this has been handled, so one large
    // GUILD_CREATE doesn't keep its memory for the life of the connection
    private const int ReceiveBufferBytes = 65536;
    private const int RetainedBufferBytes = 1024 * 1024;

    /// <summary>
    /// The heartbeat intervals a HELLO may ask for, in milliseconds. Discord sends about 41 seconds. Below 100 ms the
    /// heartbeat would be a busy loop; above 5 minutes a dead connection would go unnoticed that long (0 or less is
    /// no interval at all). A HELLO outside the range is reported through Error and the connection is opened again.
    /// </summary>
    internal const int MinHeartbeatIntervalMs = 100;
    internal const int MaxHeartbeatIntervalMs = 300_000;

    // True when the current connection's turn in the identify gate was taken before its socket opened. Only the
    // receive loop reads and writes it (ConnectAsync sets it before the loop starts).
    private bool _identifyTurnTaken;

    // A login waiting for its identify turn off the receive loop, cancelled when the connection is replaced or stops
    private CancellationTokenSource? _pendingLogIn;

    /// <summary>
    /// The longest a new connection may wait for the gateway's HELLO before it is dropped and opened again. Discord
    /// sends it at once on a new connection; a server that accepts the socket and says nothing would otherwise leave
    /// the client waiting until the operating system or a proxy ended the connection. Settable for tests.
    /// </summary>
    internal TimeSpan HelloTimeout { get; set; } = TimeSpan.FromSeconds(30);

    // The socket that has delivered its HELLO. Only the receive loop reads and writes it.
    private WebSocket? _helloSocket;

    /// <summary>
    /// Owns the connection for its whole lifetime. All reconnects happen here, so no other code
    /// path can race it. The heartbeat loop only aborts the socket, which lands in the catch below.
    /// </summary>
    private async Task ReceiveLoop(CancellationToken ct)
    {
        // Flows into every handler this loop calls, so Dispose called from one knows it can't wait for the loop
        s_receiveLoop.Value = this;
        byte[] buffer = new byte[ReceiveBufferBytes];
        using var memoryStream = new MemoryStream(ReceiveBufferBytes);
        ArraySegment<byte> seg = buffer;
        // The deadline for the HELLO of the socket being watched; a new one is started for each new socket
        CancellationTokenSource? helloWait = null;
        WebSocket? helloWatched = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    WebSocket ws = _ws;
                    if (ws.State != WebSocketState.Open)
                    {
                        await ReconnectAsync(null, null, ct).ConfigureAwait(false);
                        continue;
                    }

                    // Until this socket has delivered its HELLO, each read also ends at the HELLO deadline
                    CancellationToken receiveToken = ct;
                    if (ReferenceEquals(_helloSocket, ws))
                    {
                        // Its HELLO came: the deadline is over
                        if (helloWait is not null)
                        {
                            helloWait.Dispose();
                            helloWait = null;
                            helloWatched = null;
                        }
                    }
                    else
                    {
                        if (!ReferenceEquals(helloWatched, ws))
                        {
                            helloWait?.Dispose();
                            helloWait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            helloWait.CancelAfter(HelloTimeout);
                            helloWatched = ws;
                        }
                        receiveToken = helloWait!.Token;
                    }

                    memoryStream.SetLength(0);
                    if (memoryStream.Capacity > RetainedBufferBytes) memoryStream.Capacity = ReceiveBufferBytes;
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(seg, receiveToken).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        if (memoryStream.Length + result.Count > MaxMessageBytes)
                        {
                            await CloseTooBigAsync(ws).ConfigureAwait(false);
                            throw new InvalidDataException(
                                $"The gateway sent a message larger than {MaxMessageBytes / (1024 * 1024)} MiB. The connection was closed with 1009 (message too big) and is opened again.");
                        }
                        memoryStream.Write(buffer.AsSpan(0, result.Count));
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        // DisconnectAsync sent our close and this is Discord's answer: the connection is done
                        if (!_autoReconnect) break;
                        await HandleCloseFrameAsync(result, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        // The host's columnar member chunk, negotiated in IDENTIFY; everything else is JSON text
                        HandleMemberChunk(memoryStream.GetBuffer().AsSpan(0, (int)memoryStream.Length));
                        continue;
                    }

                    ReadOnlySpan<byte> jsonBytes = memoryStream.GetBuffer().AsSpan(0, (int)memoryStream.Length);
                    GatewayPayload? payload = JsonSerializer.Deserialize<GatewayPayload>(jsonBytes, json);
                    if (payload == null) continue;
                    if (payload.s.HasValue) Interlocked.Exchange(ref _seq, payload.s.Value);

                    await HandlePayloadAsync(payload, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // The read ended at the HELLO deadline (the deadline fired, the loop wasn't stopped, and the socket
                    // being watched is still the current one and never delivered a HELLO)
                    if (helloWait is { IsCancellationRequested: true } && !ct.IsCancellationRequested
                        && ReferenceEquals(helloWatched, _ws) && !ReferenceEquals(_helloSocket, helloWatched))
                    {
                        ex = new TimeoutException(
                            $"The gateway sent no HELLO within {HelloTimeout.TotalSeconds:0.#} seconds of the connection opening. The connection was dropped and is opened again.", ex);
                    }

                    RaiseError(ex);
                    if (!_autoReconnect) return;

                    try
                    {
                        await ReconnectAsync(ex, null, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            helloWait?.Dispose();
            // Stopped: nothing reads this socket any more. Also covers a stop that came between the socket opening and
            // the loop starting, which no close was sent for
            if (ct.IsCancellationRequested) { try { _ws.Abort(); } catch { /* Abort can throw on a disposed socket, safe to ignore */ } }
        }
    }

    private async Task HandlePayloadAsync(GatewayPayload payload, CancellationToken ct)
    {
        switch (payload.op)
        {
            case 0: // Dispatch
                // Discord only dispatches to a session it accepted: READY after Identify, or the replayed events
                // and RESUMED after Resume. From here sends may go out on this connection.
                MarkSessionReady();
                HandleDispatch(payload.t, payload.d, payload.s);
                break;

            case 1: // Heartbeat request: Discord wants one now, without waiting for the interval
                // No time limit on the write lock here: a send stuck holding it is ended by the heartbeat loop, which aborts the socket
                await SendHeartbeatAsync(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                break;

            case 7: // RECONNECT
                await ReconnectAsync(null, null, ct).ConfigureAwait(false);
                break;

            case 9: // INVALID_SESSION
                // Discord: disconnect, then open a new connection that resumes when d is true (and there is a session),
                // and otherwise logs in fresh, after a random 1-5 s wait. A fresh login ends the old session first.
                if (!(payload.d.ValueKind == JsonValueKind.True && CanResume))
                    EndSession();
                await ReconnectAsync(null, TimeSpan.FromMilliseconds(InvalidSessionDelayMs()), ct).ConfigureAwait(false);
                break;

            case 10: // Hello
                _helloSocket = _ws;
                // DisconnectAsync ran while this connection was opening: nothing more is sent on it
                if (!_autoReconnect) break;
                int interval = payload.d.GetProperty("heartbeat_interval").GetInt32();
                if (interval is < MinHeartbeatIntervalMs or > MaxHeartbeatIntervalMs)
                {
                    // The receive loop reports it and opens the connection again; nothing was sent on this one
                    throw new InvalidDataException(
                        $"The gateway's HELLO asked for a heartbeat every {interval} ms; only {MinHeartbeatIntervalMs} to {MaxHeartbeatIntervalMs} ms is accepted.");
                }
                _heartbeatIntervalMs = interval;
                StartHeartbeat();
                if (CanResume)
                {
                    await ResumeAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await LogInAsync(ct).ConfigureAwait(false);
                }
                break;

            case 11: // Heartbeat ACK
                RecordHeartbeatAck();
                Interlocked.Increment(ref _heartbeatAcks);
                break;
        }
    }

    /// <summary>
    /// The wait after an INVALID_SESSION before the connection is opened again, in milliseconds: 1 to 5 seconds, as
    /// Discord suggests (the usual reconnect backoff follows). Settable for tests.
    /// </summary>
    internal Func<int> InvalidSessionDelayMs { get; set; } = static () => Random.Shared.Next(1000, 5000);

    /// <summary>
    /// Sends a fresh login on the current connection, after its HELLO. It goes out at once when the connection already
    /// had its turn in the identify gate (taken before the socket opened, see ReconnectAsync) or there is no gate.
    /// Otherwise the wait for the turn runs off the receive loop, so heartbeat acks are still read while it waits:
    /// unread, a missing ack would make the heartbeat abort the connection as dead and the login would never go out.
    /// Only the receive loop calls this.
    /// </summary>
    private Task LogInAsync(CancellationToken ct)
    {
        bool turnTaken = _identifyTurnTaken;
        _identifyTurnTaken = false;
        if (turnTaken || identifyGate is null || ShardId is null)
            return IdentifyAsync(takeTurn: false, ct);

        CancelPendingLogIn();
        CancellationTokenSource pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Interlocked.Exchange(ref _pendingLogIn, pending);
        _ = LogInAfterTurnAsync(_ws, pending);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Waits for the identify turn, then logs in. Cancelled by <see cref="CancelPendingLogIn"/> when the connection
    /// is replaced (also after the heartbeat aborted it) or stops, so a dead attempt doesn't use a turn.
    /// </summary>
    private async Task LogInAfterTurnAsync(WebSocket socket, CancellationTokenSource pending)
    {
        try
        {
            await IdentifyAsync(takeTurn: true, pending.Token).ConfigureAwait(false);
        }
        catch (Exception) when (pending.IsCancellationRequested)
        {
            // The connection was replaced or stopped while this waited; a new connection logs in by itself
        }
        catch (Exception ex)
        {
            // The receive loop doesn't wait for this, so the failed login is reported here and the socket aborted:
            // the receive loop sees it fail and opens the connection again, as it would after its own failed login
            RaiseError(ex);
            try { socket.Abort(); } catch { /* Abort can throw on a disposed socket, safe to ignore */ }
        }
    }

    /// <summary>
    /// Cancels a login still waiting for its identify turn, and frees its token source (only here, so a cancel never
    /// meets a disposed source). Called before the connection is replaced and on Dispose.
    /// </summary>
    private void CancelPendingLogIn()
    {
        CancellationTokenSource? pending = Interlocked.Exchange(ref _pendingLogIn, null);
        if (pending is null) return;
        try { pending.Cancel(); } catch { /* A token callback failing must not stop the reconnect */ }
        pending.Dispose();
    }

    private async Task HandleCloseFrameAsync(WebSocketReceiveResult result, CancellationToken ct)
    {
        MarkSessionNotReady();
        int closeCode = (int)(result.CloseStatus ?? WebSocketCloseStatus.Empty);
        RecordClose(closeCode);
        string description = closeCode == 4011
            ? "Discord requires more shards for this bot (sharding required). Use WithShards() to run the count Discord recommends, or RestartWithShardCountAsync to change it while running."
            : result.CloseStatusDescription ?? string.Empty;

        // On this library's encrypted connection close frames aren't sealed, so anyone on the plain ws:// path could have
        // sent this one. The rule covers the stop-for-good ("don't reconnect") codes only: one is trusted only when the
        // host's sealed close notice gave the same code, and its reason is then the sealed one; otherwise it is retried.
        // Other codes (4003, 4007, 4009 and the rest) are acted on without that confirmation: at most they make the
        // connection resume or log in again, which anyone able to drop the plain connection can cause anyway.
        bool fatal = IsFatalCloseCode(closeCode);
        if (fatal && _encryptedSocket)
        {
            Hosting.EncryptedWebSocket? sealedSocket = _ws as Hosting.EncryptedWebSocket;
            if (sealedSocket?.SealedCloseStatus != closeCode)
            {
                fatal = false;
                description += " (not trusted: the host's sealed close notice didn't confirm it on the encrypted connection, so the connection is opened again)";
            }
            else if (closeCode != 4011)
            {
                // The plain frame's reason could have been changed on the way; the sealed notice's couldn't
                description = sealedSocket.SealedCloseDescription ?? string.Empty;
            }
        }

        // The reason comes from the other end (123 bytes at most): a gateway that isn't Discord, or someone on a plain
        // ws:// path, could put line breaks, direction controls or a token in it, and the message reaches the log
        WebSocketException closeError = new(closeCode, $"Close: {closeCode} - {LogText.Body(description)}");
        RaiseError(closeError);

        if (fatal)
        {
            _autoReconnect = false;
            StopHeartbeat();
            RaiseDisconnected(closeError);
            await StopAsync().ConfigureAwait(false);
            return;
        }

        // 4002, Discord couldn't read something sent: if that was the kept presence, putting it in every later login
        // would get each one closed the same way, so it is forgotten
        if (closeCode == 4002) _presence = null;

        TimeSpan? delay = null;
        if (IsSessionEndingCloseCode(closeCode))
        {
            EndSession();
        }
        else if (closeCode == 4003)
        {
            delay = InvalidSessionCloseDelay;

            // First try to resume. If that session is rejected as well, start clean.
            if (_sessionExpired)
            {
                EndSession();
            }
            else
            {
                _sessionExpired = true;
            }
        }

        await ReconnectAsync(closeError, delay, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells the other side its message was too big (1009). Not 1000 or 1001, so Discord keeps the session for a
    /// resume. The reconnect that follows aborts the socket whether or not this got out.
    /// </summary>
    private async Task CloseTooBigAsync(WebSocket ws)
    {
        try
        {
            using CancellationTokenSource timeout = new(CloseTimeout);
            await _writeLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                await ws.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "message too big", timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch
        {
            // The socket may already be closing or dead; the reconnect aborts it either way
        }
    }
}

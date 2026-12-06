using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;

namespace SimpleDiscordNet.Gateway;

internal sealed partial class GatewayClient
{
    private void StartHeartbeat()
    {
        lock (_heartbeatLock)
        {
            StopHeartbeatLocked();
            // A stop (DisconnectAsync, Dispose, a close code that ends the connection) clears this before it stops the
            // heartbeat under this lock, so a HELLO handled while it stops can't start a heartbeat nothing would stop
            if (!_autoReconnect) return;
            _ctsHeartbeat = new CancellationTokenSource();
            _ = HeartbeatLoopAsync(_ws, _ctsHeartbeat.Token);
        }
    }

    private void StopHeartbeat()
    {
        lock (_heartbeatLock)
        {
            StopHeartbeatLocked();
        }
    }

    private void StopHeartbeatLocked()
    {
        if (_ctsHeartbeat == null) return;
        try { _ctsHeartbeat.Cancel(); } catch { /* ignored */ }
        try { _ctsHeartbeat.Dispose(); } catch { /* ignored */ }
        _ctsHeartbeat = null;
    }

    /// <summary>The part of the heartbeat interval (0 to 1) the first beat of a connection waits. Random, so reconnecting clients
    /// don't all beat together; a test sets it to a fixed value so the connection's own beat can't land inside the test.</summary>
    internal Func<double> FirstHeartbeatFraction { get; set; } = static () => Random.Shared.NextDouble();

    /// <summary>
    /// Beats every interval on the socket whose HELLO started it, and aborts that socket as dead (the receive loop then
    /// reconnects and resumes) in two cases. No ack came between this loop's last heartbeat and the next one: Discord
    /// says such a connection has failed and must be closed at once. Or the heartbeat couldn't take the write lock for a
    /// whole interval: a send holding it is stuck on a peer that stopped reading, and only aborting the socket ends it.
    /// The watchdog never waits on the lock without a limit, so a stuck send can't stop it.
    /// </summary>
    private async Task HeartbeatLoopAsync(WebSocket socket, CancellationToken ct)
    {
        try
        {
            // Discord asks for a random first delay, so reconnecting clients don't all beat together
            await Task.Delay((int)(_heartbeatIntervalMs * FirstHeartbeatFraction()), ct).ConfigureAwait(false);

            TimeSpan lockWait = TimeSpan.FromMilliseconds(_heartbeatIntervalMs);
            long? acksAtLastBeat = null; // acks counted when this loop last beat; null before its first beat
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    long acks = Interlocked.Read(ref _heartbeatAcks);
                    // Acks are counted rather than flagged, so an extra heartbeat Discord asked for (op 1) just before
                    // this beat, not answered yet, doesn't make a live connection look dead
                    if (acksAtLastBeat == acks)
                    {
                        AbortDeadSocket(socket);
                        return;
                    }

                    if (!await SendHeartbeatAsync(lockWait, ct).ConfigureAwait(false))
                    {
                        AbortDeadSocket(socket);
                        return;
                    }
                    acksAtLastBeat = acks;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    RaiseError(ex);
                }

                await Task.Delay(_heartbeatIntervalMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Heartbeat stopped
        }
    }

    // Aborting fails the pending receive (and a send stuck in progress), and the receive loop reconnects
    private static void AbortDeadSocket(WebSocket socket)
    {
        try { socket.Abort(); } catch { /* Abort can throw on a disposed socket, safe to ignore */ }
    }

    /// <summary>
    /// Sends one heartbeat. Returns false, sending nothing, when the write lock wasn't free within
    /// <paramref name="lockWait"/>; true otherwise (also when the socket was no longer open, so nothing went out).
    /// </summary>
    internal async Task<bool> SendHeartbeatAsync(TimeSpan lockWait, CancellationToken ct)
    {
        long seq = Interlocked.Read(ref _seq);
        Heartbeat hb = new() { d = seq > 0 ? seq : null };
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, hb, json);
        }
        LogGatewaySend(1, buffer.WrittenSpan);
        CancellationToken stopping = StopToken;
        if (!await _writeLock.WaitAsync(lockWait, ct).ConfigureAwait(false)) return false;
        try
        {
            WebSocket ws = _ws;
            if (ws.State != WebSocketState.Open) return true;

            // Recorded first: the ack can be handled by the receive loop before SendAsync returns here
            RecordHeartbeatSent();
            // Stopping the heartbeat mustn't abort a send in progress (a clean close may follow): only the connection stopping does
            await ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, stopping).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
        return true;
    }
}

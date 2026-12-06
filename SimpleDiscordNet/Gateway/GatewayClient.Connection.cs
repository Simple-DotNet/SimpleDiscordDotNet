using System.Net.WebSockets;
using SimpleDiscordNet.Core;

namespace SimpleDiscordNet.Gateway;

internal sealed partial class GatewayClient
{
    private const string GatewayQuery = DiscordAddresses.GatewayQuery;

    // Closing with 1000 or 1001 ends the session on Discord's side, so reconnects use a 4000-range code
    private const WebSocketCloseStatus ResumableCloseStatus = (WebSocketCloseStatus)4000;

    private static readonly Uri DefaultGatewayUri = DiscordAddresses.Default.Gateway;

    /// <summary>
    /// How long a close waits for the other side before the socket is aborted instead. Settable for tests.
    /// </summary>
    internal TimeSpan CloseTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The longest opening a connection may take, from the first connect to the end of the WebSocket upgrade (the
    /// encrypted handshake of a hosted connection has its own limit, and the wait for HELLO starts after this). A peer
    /// or middlebox that accepts the connection and never answers the upgrade would otherwise leave a connect, or the
    /// receive loop's reconnect, waiting until the caller stops it. When it runs out, the attempt fails with a
    /// TimeoutException: a reconnect goes on to the next attempt, <see cref="ConnectAsync"/> throws it. Settable for tests.
    /// </summary>
    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private readonly Uri _gatewayUri = gatewayUri ?? DefaultGatewayUri;

    /// <summary>
    /// The connect URI for a custom gateway URL, with the same query Discord's gateway gets.
    /// </summary>
    internal static Uri CreateGatewayUri(string gatewayUrl) => new(gatewayUrl.TrimEnd('/') + "/" + GatewayQuery);

    private bool CanResume =>!string.IsNullOrEmpty(_sessionId) && Interlocked.Read(ref _seq) > 0;

    /// <summary>
    /// Resumes go to Discord's resume_gateway_url, unless the developer set a gateway address (a proxy):
    /// then every connection goes to that address, or the first reconnect would skip the proxy.
    /// </summary>
    private Uri GetConnectUri()
    {
        string? resumeUrl = _resumeGatewayUrl;
        return followResumeUrl && CanResume && !string.IsNullOrEmpty(resumeUrl)
            ? new Uri(resumeUrl.TrimEnd('/') + "/" + GatewayQuery)
            : _gatewayUri;
    }

    private async Task ConnectSocketAsync(CancellationToken ct)
    {
        // Before the socket changes, so no send can see the new socket as logged in
        MarkSessionNotReady();
        _identifyTurnTaken = false;
        WebSocket old = _ws;
        try { old.Dispose(); } catch { /* WebSocket disposal can throw, safe to ignore */ }

        Uri target = GetConnectUri();
        ClientWebSocket connection = new();
        if (!useProxy) connection.Options.Proxy = null;
        // Only a connection to a custom address the trust covers; any other keeps the system's validation
        if (hostTrust is not null && hostTrust.AppliesTo(target)) connection.Options.RemoteCertificateValidationCallback = hostTrust.Validate;
        // Only a custom ws:// address; there is no fall back to an unencrypted connection
        bool encrypt = hostEncryption is not null && hostEncryption.AppliesToGateway(target);
        WebSocket ws = connection;
        try
        {
            connection.Options.SetRequestHeader("User-Agent", LibraryInfo.UserAgent);
            if (encrypt) connection.Options.SetRequestHeader(Hosting.HostEncryption.GatewayHeader, Hosting.HostEncryption.Version);
            await OpenWithinDeadlineAsync(connection, target, ct).ConfigureAwait(false);
            if (encrypt) ws = await hostEncryption!.SecureGatewayAsync(connection, token, ct).ConfigureAwait(false);
            if (WrapSocket is { } wrap) ws = wrap(ws);
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        // Dispose may have run while connecting. The exchange is a full fence, so either Dispose sees this
        // socket, or this sees Dispose and closes the socket itself.
        Interlocked.Exchange(ref _ws, ws);
        if (Volatile.Read(ref _disposed) == 1)
        {
            try { ws.Abort(); ws.Dispose(); } catch { /* Closing a socket nobody will use, safe to ignore */ }
            throw new ObjectDisposedException(nameof(GatewayClient));
        }
        _encryptedSocket = encrypt;
        ResetHeartbeatLatency();
        ResetSendWindow();
    }

    /// <summary>
    /// Opens the socket, ending the attempt at <see cref="ConnectTimeout"/> with a TimeoutException. A cancel by the caller
    /// or a stop still ends it as the cancellation it is: only the deadline's own cancel is turned into the timeout.
    /// </summary>
    private async Task OpenWithinDeadlineAsync(ClientWebSocket connection, Uri target, CancellationToken ct)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ConnectTimeout);
        try
        {
            await connection.ConnectAsync(target, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The gateway connection to {target.Host} did not open within {ConnectTimeout.TotalSeconds:0.#} seconds. The attempt was dropped.");
        }
    }

    private int GetBackoffDelayMs()
    {
        // Exponential backoff capped at 30s with jitter
        int baseMs = (int)Math.Min(30000, 1000 * Math.Pow(2, Math.Min(8, Volatile.Read(ref _reconnectAttempt))));
        return baseMs + Random.Shared.Next(0, 500);
    }

    /// <summary>
    /// Forgets the session so the next connection identifies instead of resuming, and lets
    /// Connected fire again on the READY that follows.
    /// </summary>
    private void ClearSession()
    {
        _sessionId = null;
        _resumeGatewayUrl = null;
        Interlocked.Exchange(ref _seq, 0);
        Interlocked.Exchange(ref _isReady, 0);
    }

    /// <summary>
    /// The session is over and the next connection logs in fresh: forgets it and raises SessionReset, so what was
    /// kept from the old session (the cache of its guilds, channels and members) is dropped. A new session's READY
    /// and GUILD_CREATEs only add and update, so a guild left or a channel deleted during the gap would otherwise stay.
    /// </summary>
    private void EndSession()
    {
        ClearSession();
        RaiseConnectionEvent(SessionReset);
    }

    /// <summary>
    /// Replaces the connection and keeps retrying until one is established. Only the receive
    /// loop calls this, which makes it the single owner of reconnecting.
    /// </summary>
    private async Task ReconnectAsync(Exception? reason, TimeSpan? delay, CancellationToken ct)
    {
        // A login still waiting for its identify turn belongs to the connection being replaced
        CancelPendingLogIn();
        if (!_autoReconnect)
        {
            await StopAsync().ConfigureAwait(false);
            return;
        }

        MarkSessionNotReady();
        StopHeartbeat();
        RaiseDisconnected(reason);
        await CloseSocketForReconnectAsync().ConfigureAwait(false);

        if (delay is { } wait)
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(GetBackoffDelayMs(), ct).ConfigureAwait(false);
            Interlocked.Increment(ref _reconnectAttempt);

            try
            {
                // A connection that will log in fresh waits for its identify turn before its socket opens: waiting
                // on an open socket keeps it idle for as long as the queue is, and a turn taken there is lost if
                // the connection drops meanwhile. Its login then goes out as soon as HELLO arrives.
                bool turnTaken = false;
                if (!CanResume && identifyGate is not null && ShardId is { } shard)
                {
                    await identifyGate(shard, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    turnTaken = true;
                }
                await ConnectSocketAsync(ct).ConfigureAwait(false);
                if (!_autoReconnect)
                {
                    // DisconnectAsync ran while this socket was opening and may have closed the old one only: this one
                    // is closed here too, cleanly, so it isn't left open with nothing reading it
                    await CloseStoppedSocketAsync().ConfigureAwait(false);
                    return;
                }
                _identifyTurnTaken = turnTaken;
                // Counted once the connection is open again, so failed attempts don't count
                RecordReconnect();
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Also a refused encryption handshake (Core.HostEncryptionRefusedException), even a 4004 close: that
                // close comes before any message sealed with the session's keys, so anyone on the plain ws:// path
                // could have sent it, and stopping for good on it would let them keep the bot off. It is retried.
                RaiseError(ex);
            }
        }
    }

    /// <summary>
    /// Closes without ending the session, then aborts. A dead connection never answers a close
    /// frame, so this can't wait for the other side.
    /// </summary>
    private async Task CloseSocketForReconnectAsync()
    {
        WebSocket ws = _ws;
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using CancellationTokenSource timeout = new(CloseTimeout);
                await _writeLock.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    await ws.CloseOutputAsync(ResumableCloseStatus, "reconnect", timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
        }
        catch
        {
            // The socket may already be dead, which is why we're reconnecting
        }

        try { ws.Abort(); } catch { /* Abort can throw on a disposed socket, safe to ignore */ }
    }

    /// <summary>
    /// Closes a socket opened after the connection was told to stop, with 1000 as DisconnectAsync does (nothing was
    /// sent on it, so no session is ended by it), waits briefly for the other side's close, then aborts it and stops
    /// the receive loop. Only the receive loop, or ConnectAsync before any loop exists, calls this, so nothing else reads
    /// the socket meanwhile.
    /// </summary>
    private async Task CloseStoppedSocketAsync()
    {
        WebSocket ws = _ws;
        try
        {
            using CancellationTokenSource timeout = new(CloseTimeout);
            await _writeLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "shutdown", timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            // Aborting at once could reset the connection before the other side has read the close
            byte[] discard = new byte[1024];
            while (ws.State == WebSocketState.CloseSent)
            {
                if ((await ws.ReceiveAsync(discard, timeout.Token).ConfigureAwait(false)).MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch
        {
            // DisconnectAsync may have closed it already, or it may be dead; it is aborted either way
        }

        try { ws.Abort(); } catch { /* Abort can throw on a disposed socket, safe to ignore */ }
        await StopAsync().ConfigureAwait(false);
    }
}

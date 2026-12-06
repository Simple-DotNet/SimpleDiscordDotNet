using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// A loopback peer that accepts the TCP connection and never answers the HTTP upgrade, as a half-open connection or a
/// middlebox does. It counts the connections and keeps them open until it is disposed.
/// </summary>
internal sealed class SilentUpgradePeer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentQueue<TcpClient> _clients = new();
    private int _accepted;
    private bool _disposed;

    public SilentUpgradePeer()
    {
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public Uri Uri => new($"ws://127.0.0.1:{Port}/?v=10&encoding=json");
    public string BaseUrl => $"ws://127.0.0.1:{Port}";

    /// <summary>Connections accepted so far.</summary>
    public int Accepted => Volatile.Read(ref _accepted);

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                _clients.Enqueue(await _listener.AcceptTcpClientAsync());
                Interlocked.Increment(ref _accepted);
                // A client accepted while Dispose was draining the queue would stay open: Dispose sets the flag before
                // it drains, so either its drain sees this client or this check does
                if (Volatile.Read(ref _disposed)) DisposeClients();
            }
        }
        catch (Exception)
        {
            // Stopped
        }
    }

    public void Dispose()
    {
        Volatile.Write(ref _disposed, true);
        _listener.Stop();
        DisposeClients();
    }

    private void DisposeClients()
    {
        while (_clients.TryDequeue(out TcpClient? client)) client.Dispose();
    }
}

/// <summary>Fixes from the 2026-12-06 round-4 stage-1 review of the gateway connection, and the Linux full-run failures.</summary>
public sealed class Stage5GatewayFixTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    // ----- C4-1: a deadline for the WebSocket upgrade -----

    [Fact]
    public async Task A_connect_the_peer_never_answers_fails_with_a_timeout_and_the_client_can_be_started_again()
    {
        using SilentUpgradePeer peer = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: peer.Uri, useProxy: false)
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(300)
        };

        TimeoutException first = await Assert.ThrowsAsync<TimeoutException>(() => gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit));
        TimeoutException second = await Assert.ThrowsAsync<TimeoutException>(() => gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit));

        // The client's own timeout, not the test's wait running out
        Assert.Contains("did not open within", first.Message);
        Assert.Contains("did not open within", second.Message);
        // The peer's accept loop counts a connection on its own thread, a moment after the client gave up on it
        await Cluster.WaitUntilAsync(() => peer.Accepted >= 2, Limit, () => "The peer didn't count both connections.");
        Assert.Equal(2, peer.Accepted);
    }

    [Fact]
    public async Task A_cancelled_connect_is_still_a_cancellation_and_not_a_timeout()
    {
        using SilentUpgradePeer peer = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: peer.Uri, useProxy: false)
        {
            ConnectTimeout = TimeSpan.FromMinutes(5)
        };
        using CancellationTokenSource cancel = new();

        Task connect = gateway.ConnectAsync(cancel.Token);
        await Cluster.WaitUntilAsync(() => peer.Accepted > 0, Limit, () => "The peer never accepted the connection.");
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Limit));
    }

    [Fact]
    public async Task A_reconnect_the_peer_never_answers_fails_with_a_timeout_and_is_tried_again()
    {
        using SilentUpgradePeer silent = new();
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        TaskCompletionSource<Exception> timedOut = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Error += (_, ex) =>
        {
            if (ex is TimeoutException && ex.Message.Contains("did not open within", StringComparison.Ordinal)) timedOut.TrySetResult(ex);
        };

        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        // The short limit is for the reconnect to the silent peer only: the first connection was a real one (it may be
        // slow to open, the first time the server's code runs), so it is set once that has opened
        gateway.ConnectTimeout = TimeSpan.FromMilliseconds(300);
        FakeConnection first = await server.NextConnectionAsync();
        await first.HelloAsync();
        await first.ReceiveOpAsync(2);
        // The resume address is the silent peer: the reconnect after the close goes there
        await first.ReadyAsync("session-1", silent.BaseUrl, seq: 5);
        await first.CloseAsync(4000);

        // Waits for the event, not for a time: the reconnect starts after its own backoff of a second or more
        await timedOut.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The peer's accept loop counts on its own thread, a moment after the client gave up on the connection
        await Cluster.WaitUntilAsync(() => silent.Accepted >= 1, Limit, () => "The silent peer didn't count the reconnect.");
        Assert.True(silent.Accepted >= 1);
        Assert.True(gateway.WillReconnect);
    }

    // ----- C4-2: DisconnectAsync stops the connection even when the close fails -----

    [Fact]
    public async Task DisconnectAsync_stops_the_connection_when_the_close_throws_and_a_send_waiting_for_the_session_fails_as_stopped()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false)
        {
            WrapSocket = ws => new GatewaySocketScript(ws) { CloseFailure = new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "A scripted close failure.") }
        };
        ConcurrentQueue<Exception> errors = new();
        gateway.Error += (_, ex) => errors.Enqueue(ex);
        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        FakeConnection connection = await server.NextConnectionAsync();
        await connection.HelloAsync();
        await connection.ReceiveOpAsync(2); // logged in, but no READY: a send waits for the session

        Task send = gateway.SendRawAsync(3, """{"since":null,"activities":[],"status":"idle","afk":false}"""u8.ToArray());
        await gateway.DisconnectAsync();

        // Before the fix the stop never happened: the send waited out its 60 second limit
        InvalidOperationException stopped = await Assert.ThrowsAsync<InvalidOperationException>(() => send.WaitAsync(Limit));
        Assert.Contains("stopped", stopped.Message);
        Assert.Contains(errors, e => e.Message.Contains("A scripted close failure.", StringComparison.Ordinal));
    }

    // ----- C4-3: the Arabic letter mark and the other format characters in log text -----

    [Fact]
    public void Log_text_turns_the_Arabic_letter_mark_and_the_deprecated_formatting_controls_into_spaces()
    {
        string text = LogText.Body("a\u061Cb\u206Ac\u206Dd\u206Fe");

        Assert.Equal("a b c d e", text);
    }

    [Fact]
    public void Log_text_keeps_the_joiners_and_zero_width_spaces_that_names_and_emoji_need()
    {
        // A family emoji is joined with U+200D; U+200C is part of Persian and Indic words; the rest only separate
        string name = "a\u200Bb\u200Cc\u200Dd\u2060e\uFEFFf \U0001F468\u200D\U0001F469\u200D\U0001F467";

        Assert.Equal(name, LogText.Body(name));
    }

    // ----- M-1: Linux full runs failed tests that pass alone -----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task AcceptAndForgetAsync(FakeGateway server)
    {
        // What a test does that only needs the server to have accepted: the connection is not kept
        _ = await server.NextConnectionAsync();
    }

    // On Windows HttpListener is http.sys, which has no such finalizer: without the harness fix this test passes there as
    // well (checked by removing the fix), so it is skipped there and never reported as passed without having run
    [LinuxFact]
    public async Task A_connection_a_test_did_not_keep_is_not_broken_by_a_garbage_collection()
    {
        using FakeGateway server = new();
        using ClientWebSocket client = new();
        client.Options.Proxy = null;
        using (CancellationTokenSource connectLimit = new(Limit))
            await client.ConnectAsync(server.Uri, connectLimit.Token);
        await AcceptAndForgetAsync(server);

        // HttpListener's server-side WebSocket has a finalizer that writes the HTTP response a second time onto the
        // connection. The fake gateway keeps what it accepted, so nothing is finalized and the client sees nothing.
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        byte[] buffer = new byte[1024];
        using CancellationTokenSource wait = new(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await client.ReceiveAsync(buffer, wait.Token));
    }

    [Fact]
    public void A_port_held_on_the_IPv4_loopback_is_not_a_free_port()
    {
        using TcpListener held = new(IPAddress.Loopback, 0);
        held.Start();

        Assert.False(Cluster.IsFreeOnLoopbacks(((IPEndPoint)held.LocalEndpoint).Port));
    }

    [IPv6LoopbackFact]
    public void A_port_held_on_the_IPv6_loopback_only_is_not_a_free_port()
    {
        // The probe used to look at 127.0.0.1 alone: a port another test's listener holds on ::1 looked free, a server on
        // localhost then bound 127.0.0.1 and skipped the ::1 it couldn't have, and a client resolving localhost tried ::1
        // first and reached the other test's listener
        using TcpListener held = new(IPAddress.IPv6Loopback, 0);
        held.Start();

        Assert.False(Cluster.IsFreeOnLoopbacks(((IPEndPoint)held.LocalEndpoint).Port));
    }

    [Fact]
    public void A_free_url_names_a_port_that_is_free_on_both_loopbacks()
    {
        // Another test binding port 0 can take the port between the pick and the check; that is not a fault of the pick
        // (and is why code that binds a port goes through OnFreePort), so a few picks are tried
        bool free = false;
        for (int attempt = 0; attempt < 5 && !free; attempt++)
        {
            Uri url = new(Cluster.FreeUrl());
            Assert.Equal("localhost", url.Host);
            free = Cluster.IsFreeOnLoopbacks(url.Port);
        }
        Assert.True(free);
    }
}

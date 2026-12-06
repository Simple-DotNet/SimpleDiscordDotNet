using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Messaging;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Statistics;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Wraps the client's socket (GatewayClient.WrapSocket) so a test can hold or fail the sends of chosen opcodes. A held
/// send waits until <see cref="Release"/> is completed, or ends with OperationCanceledException when its token is
/// cancelled or the socket is aborted, as a real send in progress does. Everything else goes to the real socket.
/// </summary>
internal sealed class GatewaySocketScript(WebSocket inner) : WebSocket
{
    private readonly CancellationTokenSource _aborted = new();
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Sends of these opcodes wait for <see cref="Release"/>.</summary>
    public Func<int, bool> Hold { get; set; } = static _ => false;

    /// <summary>Sends of these opcodes throw WebSocketException, nothing cancelled, and nothing goes out.</summary>
    public Func<int, bool> Fail { get; set; } = static _ => false;

    /// <summary>When set, a close (CloseAsync or CloseOutputAsync) throws it and nothing goes out; the socket stays as it was.</summary>
    public Exception? CloseFailure { get; set; }

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completed once a send is being held.</summary>
    public Task SendHeld => _held.Task;

    public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
    public override string? CloseStatusDescription => inner.CloseStatusDescription;
    public override WebSocketState State => inner.State;
    public override string? SubProtocol => inner.SubProtocol;

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        int op = OpOf(buffer.Span);
        if (Fail(op)) throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "A scripted send failure.");
        if (Hold(op))
        {
            _held.TrySetResult();
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _aborted.Token);
            await Release.Task.WaitAsync(stop.Token).ConfigureAwait(false);
        }
        await inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken).ConfigureAwait(false);
    }

    public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, WebSocketMessageFlags messageFlags, CancellationToken cancellationToken)
        => SendAsync(buffer, messageType, messageFlags.HasFlag(WebSocketMessageFlags.EndOfMessage), cancellationToken);

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        => SendAsync(buffer.AsMemory(), messageType, endOfMessage, cancellationToken).AsTask();

    public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        => inner.ReceiveAsync(buffer, cancellationToken);

    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        => inner.ReceiveAsync(buffer, cancellationToken);

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        => CloseFailure is { } failure ? Task.FromException(failure) : inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        => CloseFailure is { } failure ? Task.FromException(failure) : inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

    public override void Abort()
    {
        try { _aborted.Cancel(); } catch (ObjectDisposedException) { /* already disposed */ }
        inner.Abort();
    }

    public override void Dispose()
    {
        inner.Dispose();
        _aborted.Dispose();
    }

    private static int OpOf(ReadOnlySpan<byte> json)
    {
        try
        {
            Utf8JsonReader reader = new(json);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals("op"u8))
                {
                    reader.Read();
                    return reader.GetInt32();
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: no opcode
        }
        return -1;
    }
}

/// <summary>
/// A raw loopback gateway with a 4 KiB receive buffer. Its first connection answers HELLO (2 s heartbeat), the login
/// (READY), and heartbeats until the login, then stops reading and answering: TCP stays up and nothing is read, as
/// with a peer that stalled. Later connections are only counted.
/// </summary>
internal sealed class StallingGatewayPeer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly List<TcpClient> _clients = [];

    public StallingGatewayPeer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Server.ReceiveBufferSize = 4096;
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    public TaskCompletionSource SecondConnection { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Uri Uri => new($"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/?v=10&encoding=json");

    private async Task AcceptLoopAsync()
    {
        int accepted = 0;
        try
        {
            while (true)
            {
                TcpClient tcp = await _listener.AcceptTcpClientAsync();
                lock (_clients) _clients.Add(tcp);
                if (++accepted >= 2)
                {
                    SecondConnection.TrySetResult();
                    continue;
                }
                _ = ServeFirstAsync(tcp);
            }
        }
        catch (Exception)
        {
            // Stopping
        }
    }

    private static async Task ServeFirstAsync(TcpClient tcp)
    {
        try
        {
            tcp.ReceiveBufferSize = 4096;
            NetworkStream stream = tcp.GetStream();
            // The upgrade request is read byte by byte, so nothing after it is consumed
            StringBuilder head = new();
            byte[] one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one) == 0) return;
                head.Append((char)one[0]);
            }
            string key = head.ToString().Split("\r\n").First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))["Sec-WebSocket-Key:".Length..].Trim();
            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
            WebSocket ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = Timeout.InfiniteTimeSpan });

            await SendAsync(ws, """{"op":10,"d":{"heartbeat_interval":2000},"s":null,"t":null}""");
            byte[] buffer = new byte[16384];
            while (true)
            {
                using MemoryStream message = new();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);
                string text = Encoding.UTF8.GetString(message.ToArray());
                if (text.Contains("\"op\":2", StringComparison.Ordinal))
                {
                    await SendAsync(ws, """{"op":0,"s":1,"t":"READY","d":{"session_id":"s1","user":{"id":"1","username":"bot"},"guilds":[]}}""");
                    return; // stalls: never reads again, never answers a heartbeat
                }
                if (text.Contains("\"op\":1", StringComparison.Ordinal))
                    await SendAsync(ws, """{"op":11}""");
            }
        }
        catch (Exception)
        {
            // The client went away
        }
    }

    private static Task SendAsync(WebSocket ws, string json)
        => ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    public void Dispose()
    {
        _listener.Stop();
        lock (_clients)
        {
            foreach (TcpClient client in _clients) client.Dispose();
        }
    }
}

/// <summary>Fixes from the 2026-12-05 round-3 (deep review) of the gateway, the statistics and the message queues.</summary>
public sealed class Stage3GatewayFixTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("The condition wasn't met in time.");
            await Task.Delay(20);
        }
    }

    private static async Task<AckingPeer> ReadyAsync(FakeGateway server, GatewayClient gateway)
    {
        await gateway.ConnectAsync(CancellationToken.None);
        AckingPeer peer = AckingPeer.Start(await server.NextConnectionAsync());
        await peer.HelloAsync();
        await peer.NextOpAsync(2);
        await peer.ReadyAsync();
        await WaitUntilAsync(() => gateway.IsReady);
        return peer;
    }

    private static readonly byte[] VoiceState = """{"guild_id":"1","channel_id":null,"self_mute":false,"self_deaf":false}"""u8.ToArray();

    // A presence whose whole op 3 message is about 4 KB: within Discord's 4096 bytes alone, too long beside a login
    private static byte[] LongPresence()
        => Encoding.UTF8.GetBytes("{\"since\":null,\"activities\":[{\"name\":\"" + new string('x', 3900) + "\",\"type\":0}],\"status\":\"online\",\"afk\":false}");

    // ----- G-1: a send stuck on a stalled peer no longer hides the dead connection -----

    [Fact]
    public async Task A_stalled_peer_is_found_dead_while_a_gateway_send_is_stuck_and_the_connection_is_opened_again()
    {
        using StallingGatewayPeer server = new();
        // The first socket holds a presence send (op 3) until it is aborted, so a send is stuck holding the write lock
        // on every system, whatever its socket buffers take; the peer stalls on top of it, as a real one would
        GatewaySocketScript? scripted = null;
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false)
        {
            WrapSocket = ws => scripted is null ? scripted = new GatewaySocketScript(ws) { Hold = op => op == 3 } : ws
        };
        await gateway.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => gateway.IsReady);

        Task send = Task.Run(() => gateway.SendRawAsync(3, LongPresence()));
        await scripted!.SendHeld.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(send.IsCompleted); // stuck: only the connection ending can end it, as nothing completes Release

        // Only the heartbeat watchdog can end a send that is stuck, and it opens the connection again
        await server.SecondConnection.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The stuck send ended with the connection it was stuck on, as a failed connection, not a stopped one (a stop
        // is DisconnectAsync or Dispose, which this test never calls)
        InvalidOperationException failed = await Assert.ThrowsAsync<InvalidOperationException>(() => send.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("Can't send opcode 3: the gateway connection failed.", failed.Message);
        Assert.IsAssignableFrom<OperationCanceledException>(failed.InnerException);
    }

    // ----- L13: no ack between two heartbeats ends the connection at the second -----

    [Fact]
    public async Task A_connection_with_no_heartbeat_ack_is_dropped_after_one_heartbeat_and_opened_again()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        await gateway.ConnectAsync(CancellationToken.None);
        FakeConnection first = await server.NextConnectionAsync();
        await first.HelloAsync(300);

        int heartbeats = 0;
        try
        {
            while (true)
            {
                (int op, _, _) = await first.ReceiveAsync();
                if (op == -1) break;
                if (op == 1) heartbeats++;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The client aborted the socket
        }

        await server.NextConnectionAsync();
        Assert.Equal(1, heartbeats);
    }

    // ----- G-2: a send in progress when the connection stops -----

    private static async Task<(GatewayClient Gateway, Func<GatewaySocketScript> Socket)> ReadyScriptedAsync(FakeGateway server)
    {
        GatewaySocketScript? scripted = null;
        GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false)
        {
            WrapSocket = ws => scripted = new GatewaySocketScript(ws)
        };
        try
        {
            await ReadyAsync(server, gateway);
        }
        catch
        {
            gateway.Dispose(); // the caller never gets it, so it can't
            throw;
        }
        return (gateway, () => scripted!);
    }

    [Fact]
    public async Task A_send_in_progress_when_the_connection_stops_throws_InvalidOperationException()
    {
        using FakeGateway server = new();
        (GatewayClient gateway, Func<GatewaySocketScript> socket) = await ReadyScriptedAsync(server);
        using (gateway)
        {
            socket().Hold = op => op == 4;
            Task send = gateway.SendRawAsync(4, VoiceState);
            await socket().SendHeld.WaitAsync(TimeSpan.FromSeconds(10));

            await gateway.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(10));

            InvalidOperationException stopped = await Assert.ThrowsAsync<InvalidOperationException>(() => send.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("stopped", stopped.Message);
            Assert.IsAssignableFrom<OperationCanceledException>(stopped.InnerException);
        }
    }

    [Fact]
    public async Task A_send_in_progress_when_the_client_is_disposed_throws_ObjectDisposedException()
    {
        using FakeGateway server = new();
        (GatewayClient gateway, Func<GatewaySocketScript> socket) = await ReadyScriptedAsync(server);
        try
        {
            socket().Hold = op => op == 4;
            Task send = gateway.SendRawAsync(4, VoiceState);
            await socket().SendHeld.WaitAsync(TimeSpan.FromSeconds(10));

            gateway.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => send.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            gateway.Dispose(); // already disposed on the normal path; this covers a failed wait or assert before it
        }
    }

    // ----- M3 and L14: a new session raises SessionReset; INVALID_SESSION opens a new connection -----

    [Fact]
    public async Task A_session_ended_by_close_4009_raises_SessionReset_before_the_next_login()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        int resets = 0, openedAtReset = -1;
        // The handler runs on the receive loop, which opens the next connection only after it: the connections open when it
        // ran show whether it came before the next connection (and so before its login), not only before the test looked
        gateway.SessionReset += (_, _) =>
        {
            Interlocked.Increment(ref resets);
            Volatile.Write(ref openedAtReset, server.AcceptedCount);
        };
        AckingPeer first = await ReadyAsync(server, gateway);

        await first.CloseAsync(4009);

        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        await second.NextOpAsync(2);
        Assert.Equal(1, Volatile.Read(ref resets));
        Assert.Equal(1, Volatile.Read(ref openedAtReset)); // only the ended session's connection was open
    }

    [Fact]
    public async Task An_INVALID_SESSION_that_cannot_be_resumed_raises_SessionReset_and_logs_in_on_a_new_connection()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        gateway.InvalidSessionDelayMs = static () => 0;
        int resets = 0, openedAtReset = -1;
        // Raised on the receive loop before the new connection is opened (see the 4009 test)
        gateway.SessionReset += (_, _) =>
        {
            Interlocked.Increment(ref resets);
            Volatile.Write(ref openedAtReset, server.AcceptedCount);
        };
        AckingPeer first = await ReadyAsync(server, gateway);

        await first.SendAsync("""{"op":9,"d":false,"s":null,"t":null}""");

        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await first.Closed.WaitAsync(TimeSpan.FromSeconds(10));
        await second.HelloAsync();
        await second.NextOpAsync(2);
        Assert.Equal(1, Volatile.Read(ref resets));
        Assert.Equal(1, Volatile.Read(ref openedAtReset));
        Assert.Equal([2], first.SeenOps()); // only the first login went out on the old connection
    }

    [Fact]
    public async Task An_INVALID_SESSION_that_can_be_resumed_resumes_on_a_new_connection_without_a_reset()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        gateway.InvalidSessionDelayMs = static () => 0;
        int resets = 0;
        gateway.SessionReset += (_, _) => Interlocked.Increment(ref resets);
        AckingPeer first = await ReadyAsync(server, gateway);

        await first.SendAsync("""{"op":9,"d":true,"s":null,"t":null}""");

        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await first.Closed.WaitAsync(TimeSpan.FromSeconds(10));
        await second.HelloAsync();
        JsonElement resume = await second.NextOpAsync(6);
        Assert.Equal("session-1", resume.GetProperty("d").GetProperty("session_id").GetString());
        Assert.Equal(0, Volatile.Read(ref resets)); // raised before any reconnect, so it would be counted by now
        Assert.Equal([2], first.SeenOps());
    }

    // ----- A cancelled ConnectAsync; DisconnectAsync during a reconnect; Dispose from a handler -----

    [Fact]
    public async Task A_ConnectAsync_cancelled_once_the_socket_is_open_closes_it_and_the_client_can_connect_again()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        using CancellationTokenSource cancel = new();
        gateway.WrapSocket = ws =>
        {
            cancel.Cancel();
            return ws;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gateway.ConnectAsync(cancel.Token));
        GatewayFrameLog firstLog = GatewayFrameLog.Start(await server.NextConnectionAsync());
        Assert.Null(await firstLog.Closed.WaitAsync(TimeSpan.FromSeconds(10))); // aborted, nothing sent on it

        gateway.WrapSocket = null;
        await gateway.ConnectAsync(CancellationToken.None);
        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        await second.NextOpAsync(2);
        Assert.Empty(firstLog.SeenOps());
    }

    [Fact]
    public async Task DisconnectAsync_while_a_reconnect_opens_its_socket_closes_that_socket_with_1000_and_sends_nothing_on_it()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        AckingPeer first = await ReadyAsync(server, gateway);
        Task? disconnect = null;
        gateway.WrapSocket = ws =>
        {
            disconnect ??= gateway.DisconnectAsync();
            return ws;
        };

        await first.CloseAsync(4000);

        FakeConnection second = await server.NextConnectionAsync();
        await second.HelloAsync(); // a HELLO on it must not start a login
        GatewayFrameLog secondLog = GatewayFrameLog.Start(second);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, await secondLog.Closed.WaitAsync(TimeSpan.FromSeconds(10)));
        await second.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        await WaitUntilAsync(() => gateway.LoopEnded);

        Assert.NotNull(disconnect);
        await disconnect.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(secondLog.SeenOps());
        Assert.False(gateway.WillReconnect);
    }

    [Fact]
    public async Task Dispose_called_from_a_Connected_handler_returns_without_waiting_for_the_receive_loop()
    {
        using FakeGateway server = new();
        GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false)
        {
            // Finite and longer than the 10 s wait below: a regression that makes Dispose wait for its own loop fails the
            // test at that wait, and the Dispose in the finally still returns
            LoopStopWait = TimeSpan.FromSeconds(30)
        };
        TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Connected += (_, _) =>
        {
            gateway.Dispose();
            disposed.TrySetResult();
        };

        try
        {
            await gateway.ConnectAsync(CancellationToken.None);
            AckingPeer peer = AckingPeer.Start(await server.NextConnectionAsync());
            await peer.HelloAsync();
            await peer.NextOpAsync(2);
            await peer.ReadyAsync();

            await disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => gateway.LoopEnded);
        }
        finally
        {
            gateway.Dispose(); // the handler disposes it on the normal path; this covers a failure before that
        }
    }

    // ----- L15: the bot's presence carries into fresh logins -----

    [Fact]
    public async Task The_last_presence_goes_into_the_next_fresh_login()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        await gateway.ConnectAsync(CancellationToken.None);
        AckingPeer first = AckingPeer.Start(await server.NextConnectionAsync());
        await first.HelloAsync();
        JsonElement firstLogin = await first.NextOpAsync(2);
        Assert.False(firstLogin.GetProperty("d").TryGetProperty("presence", out _)); // none asked for yet
        await first.ReadyAsync();

        await gateway.UpdatePresenceAsync("idle", null);
        await first.NextOpAsync(3);
        await first.CloseAsync(4009);

        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        JsonElement login = await second.NextOpAsync(2);
        Assert.Equal("idle", login.GetProperty("d").GetProperty("presence").GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_presence_too_long_for_the_login_is_sent_on_its_own_once_the_session_is_ready()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        AckingPeer first = await ReadyAsync(server, gateway);
        await gateway.SendRawAsync(3, LongPresence());
        await first.NextOpAsync(3);
        await first.CloseAsync(4009);

        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        JsonElement login = await second.NextOpAsync(2);
        Assert.False(login.GetProperty("d").TryGetProperty("presence", out _));
        await second.ReadyAsync();

        JsonElement presence = await second.NextOpAsync(3);
        Assert.Equal(new string('x', 3900), presence.GetProperty("d").GetProperty("activities")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_kept_presence_is_forgotten_after_a_4002_decode_error_close()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        gateway.InvalidSessionDelayMs = static () => 0;
        AckingPeer first = await ReadyAsync(server, gateway);
        await gateway.UpdatePresenceAsync("idle", null);
        await first.NextOpAsync(3);
        await first.CloseAsync(4002);

        // 4002 keeps the session: the next connection resumes; an INVALID_SESSION there makes the one after log in
        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        await second.NextOpAsync(6);
        await second.SendAsync("""{"op":9,"d":false,"s":null,"t":null}""");

        AckingPeer third = AckingPeer.Start(await server.NextConnectionAsync());
        await third.HelloAsync();
        JsonElement login = await third.NextOpAsync(2);
        Assert.False(login.GetProperty("d").TryGetProperty("presence", out _));
    }

    // ----- Event parse failures reach every Error handler, also after one that throws -----

    [Theory]
    [InlineData("THREAD_MEMBER_UPDATE")]
    [InlineData("CHANNEL_PINS_UPDATE")]
    [InlineData("GUILD_BAN_ADD")]
    [InlineData("INVITE_DELETE")]
    public void A_parse_failure_reaches_the_Error_handlers_after_one_that_throws(string eventName)
    {
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options);
        List<Exception> reported = [];
        gateway.Error += (_, _) => throw new InvalidOperationException("handler bug");
        gateway.Error += (_, ex) => reported.Add(ex);
        // Each of these events gets a handler, so it is parsed; the empty object has none of its required fields
        gateway.ThreadMemberUpdate += (_, _) => { };
        gateway.ChannelPinsUpdate += (_, _) => { };
        gateway.GuildBanAdd += (_, _) => { };
        gateway.InviteDelete += (_, _) => { };

        gateway.HandleDispatch(eventName, Json.Parse("{}"));

        Assert.Single(reported);
    }

    // ----- G-4: only a reply Discord accepted answers an interaction -----

    private static ulong Interaction(StatisticsCollector stats, ulong id = 9000)
    {
        stats.OnDispatch("INTERACTION_CREATE", Json.Parse($$"""{"id":"{{id}}","guild_id":"7","type":2}"""));
        return id;
    }

    [Fact]
    public void A_refused_first_reply_does_not_answer_an_interaction_and_it_counts_as_missed()
    {
        GatewayTestClock clock = new();
        StatisticsCollector stats = new(_ => null, rawMode: false, clock);
        ulong id = Interaction(stats);

        stats.Completed($"/interactions/{id}/token/callback", 404, Stopwatch.GetTimestamp());
        clock.Advance(TimeSpan.FromSeconds(3.5));
        stats.Tick(1.0, []);

        ServerStatistics server = stats.GetServer(7, 0, 0)!;
        Assert.Equal(0, server.InteractionsAnswered);
        Assert.Equal(1, server.MissedInteractions);
    }

    [Fact]
    public void A_reply_accepted_after_a_refused_one_answers_the_interaction_timed_from_its_arrival()
    {
        GatewayTestClock clock = new();
        StatisticsCollector stats = new(_ => null, rawMode: false, clock);
        ulong id = Interaction(stats);

        stats.Completed($"/interactions/{id}/token/callback", 400, Stopwatch.GetTimestamp());
        clock.Advance(TimeSpan.FromSeconds(2.6));
        stats.Completed($"/interactions/{id}/token/callback", 204, Stopwatch.GetTimestamp());
        clock.Advance(TimeSpan.FromSeconds(5));
        stats.Tick(1.0, []);

        ServerStatistics server = stats.GetServer(7, 0, 0)!;
        Assert.Equal(1, server.InteractionsAnswered);
        Assert.Equal(1, server.SlowReplies); // 2.6 s on the collector's clock
        Assert.Equal(0, server.MissedInteractions);
    }

    // ----- G-3: a failing traffic check is logged, at most once a minute -----

    [Fact]
    public void A_failing_traffic_check_is_logged_at_most_once_a_minute()
    {
        GatewayTestClock clock = new();
        StatisticsCollector stats = new(_ => null, rawMode: false, clock);
        int failures = 0;
        List<Exception> logged = [];
        void Log(string message, Exception? error)
        {
            // Traffic control's own notices (no exception) fail, which makes its check throw
            if (error is null)
            {
                failures++;
                throw new InvalidOperationException("log broke");
            }
            logged.Add(error);
        }
        using RateLimiter firstLimiter = new();
        stats.Traffic = new TrafficControl(firstLimiter, _ => 0, null) { Log = Log };

        // 5,000 refused calls change the REST limit, and the notice of it fails
        for (int i = 0; i < 5000; i++) stats.Completed("/users/@me", 401, Stopwatch.GetTimestamp());
        stats.Tick(1.0, []);
        Assert.Equal(1, failures);
        Assert.Equal("log broke", Assert.Single(logged).Message);

        // 8,000 change it again: fails again within the minute, not logged
        for (int i = 0; i < 3000; i++) stats.Completed("/users/@me", 401, Stopwatch.GetTimestamp());
        stats.Tick(1.0, []);
        Assert.Equal(2, failures);
        Assert.Single(logged);

        // A minute later a failure is logged again
        clock.Advance(TimeSpan.FromSeconds(61));
        using RateLimiter secondLimiter = new();
        stats.Traffic = new TrafficControl(secondLimiter, _ => 0, null) { Log = Log };
        stats.Tick(1.0, []);
        Assert.Equal(3, failures);
        Assert.Equal(2, logged.Count);
    }

    // ----- Message queues: AtCapAction.Merge, and a queue still sending after it left the list -----

    private static MessageQueues Queues(Func<string, Task> send, Channel<string> sent, MessageQueueSettings settings)
        => new(async (_, text, _, _) =>
        {
            await send(text);
            sent.Writer.TryWrite(text);
        }, _ => null, _ => false, new NativeLogger(), settings);

    private static async Task<string> NextAsync(Channel<string> sent)
        => await sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lines_that_pile_up_during_a_send_are_merged_into_one_message_only_where_the_cap_merges(bool merges)
    {
        TaskCompletionSource firstSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<string> sent = Channel.CreateUnbounded<string>();
        int sends = 0;
        MessageQueues queues = Queues(async _ =>
        {
            if (Interlocked.Increment(ref sends) != 1) return;
            firstSend.TrySetResult();
            await release.Task; // stands in for the wait at the cap
        }, sent, new MessageQueueSettings { MaxLines = 1, FlushAfter = TimeSpan.FromMinutes(1) });
        queues.MergesAtCap = (channel, _) => merges && channel == 9;

        queues.Enqueue(9, "a", null);
        await firstSend.Task.WaitAsync(TimeSpan.FromSeconds(10));
        queues.Enqueue(9, "b", null);
        queues.Enqueue(9, "c", null);
        queues.Enqueue(9, "d", null);
        release.SetResult();

        string[] expected = merges ? ["a", "b\nc\nd"] : ["a", "b", "c", "d"];
        List<string> texts = [];
        foreach (string _ in expected) texts.Add(await NextAsync(sent));
        // StopAsync returns once every queued line was sent, so anything more would be in the channel by then
        await queues.StopAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(expected, texts);
        Assert.Equal(0, sent.Reader.Count);
    }

    [Fact]
    public async Task StopAsync_waits_for_a_queue_that_left_the_list_while_it_was_still_sending()
    {
        TaskCompletionSource sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<string> sent = Channel.CreateUnbounded<string>();
        List<string> order = [];
        MessageQueues queues = Queues(async _ =>
        {
            sending.TrySetResult();
            await release.Task;
            lock (order) order.Add("sent");
        }, sent, new MessageQueueSettings { MaxLines = 1, FlushAfter = TimeSpan.Zero });

        queues.Enqueue(9, "a", null);
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // What the idle path does to a queue (it leaves the list and finishes what it holds)
        object all = typeof(MessageQueues).GetField("_queues", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(queues)!;
        all.GetType().GetMethod("Clear")!.Invoke(all, null);

        Task stopCall = queues.StopAsync(TimeSpan.FromSeconds(10));
        Task stop = stopCall.ContinueWith(_ =>
        {
            lock (order) order.Add("stopped");
        }, TaskScheduler.Default);
        // StopAsync must be waiting for the send that is still held, not already finished. This catches a StopAsync that
        // returns without waiting at all (the ordering below alone depends on which thread runs first); a StopAsync that
        // gives up a moment later and not at once is not caught here.
        Assert.False(stopCall.IsCompleted);
        release.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(10));

        lock (order) Assert.Equal(["sent", "stopped"], order);
        Assert.Equal("a", await NextAsync(sent));
    }
}

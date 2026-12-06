using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Statistics;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// The gateway's side of a fake connection that answers every heartbeat at once, as Discord does, and keeps the other
/// frames for the test. Every send goes through one lock, so the test's sends and the acks never overlap.
/// </summary>
internal sealed class AckingPeer
{
    private readonly FakeConnection _connection;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Channel<(int Op, JsonElement Payload)> _frames = Channel.CreateUnbounded<(int, JsonElement)>();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<int> _seen = [];
    private int _heartbeats;

    private AckingPeer(FakeConnection connection)
    {
        _connection = connection;
        _ = ReadAsync();
    }

    public static AckingPeer Start(FakeConnection connection) => new(connection);

    /// <summary>Completed when the client closed or dropped the connection.</summary>
    public Task Closed => _closed.Task;

    public int Heartbeats => Volatile.Read(ref _heartbeats);

    /// <summary>Opcodes received so far, heartbeats left out.</summary>
    public int[] SeenOps()
    {
        lock (_seen) return [.. _seen];
    }

    public async Task SendAsync(string json)
    {
        await _send.WaitAsync();
        try { await _connection.SendAsync(json); }
        finally { _send.Release(); }
    }

    public Task HelloAsync(int heartbeatIntervalMs = 60000)
        => SendAsync($$"""{"op":10,"d":{"heartbeat_interval":{{heartbeatIntervalMs.ToString(System.Globalization.CultureInfo.InvariantCulture)}}},"s":null,"t":null}""");

    public Task ReadyAsync(int seq = 1)
        => SendAsync("{\"op\":0,\"s\":" + seq.ToString(System.Globalization.CultureInfo.InvariantCulture) + ""","t":"READY","d":{"session_id":"session-1","user":{"id":"1","username":"bot"}}}""");

    public async Task CloseAsync(int code)
    {
        await _send.WaitAsync();
        try { await _connection.CloseAsync(code); }
        finally { _send.Release(); }
    }

    /// <summary>Waits for the next frame with this opcode, skipping others. Throws when the connection ends first.</summary>
    public async Task<JsonElement> NextOpAsync(int op, int timeoutMs = 10000)
    {
        using CancellationTokenSource timeout = new(timeoutMs);
        while (true)
        {
            (int received, JsonElement payload) = await _frames.Reader.ReadAsync(timeout.Token);
            if (received == op) return payload;
        }
    }

    private async Task ReadAsync()
    {
        byte[] buffer = new byte[16384];
        using MemoryStream message = new();
        try
        {
            while (true)
            {
                WebSocketReceiveResult result = await _connection.Socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                // Deeper than the default 64 levels: a message that carries a value nested 64 deep is 65 or more
                using JsonDocument document = JsonDocument.Parse(message.ToArray(), new JsonDocumentOptions { MaxDepth = 256 });
                JsonElement root = document.RootElement.Clone();
                message.SetLength(0);
                int op = root.GetProperty("op").GetInt32();
                if (op == 1)
                {
                    Interlocked.Increment(ref _heartbeats);
                    await SendAsync("""{"op":11,"d":null,"s":null,"t":null}""");
                    continue;
                }
                lock (_seen) _seen.Add(op);
                _frames.Writer.TryWrite((op, root));
            }
        }
        catch (Exception)
        {
            // The connection broke
        }
        finally
        {
            _closed.TrySetResult();
            _frames.Writer.TryComplete();
        }
    }
}

/// <summary>Fixes from the 2026-12-05 round-2 review of the gateway, its events and the statistics.</summary>
public sealed class Stage2GatewayFixTests
{
    // The longest any wait on the fake gateway may take, so a step that never completes fails the test instead of hanging the run
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("The condition wasn't met in time.");
            await Task.Delay(20);
        }
    }

    // ----- C-1: a login waiting for its identify turn -----

    [Fact]
    public async Task A_login_waiting_for_its_identify_turn_keeps_its_connection_while_heartbeats_are_answered()
    {
        using FakeGateway server = new();
        // Stands in for many shards ahead in a max_concurrency 1 queue: the turn comes only once the test has seen
        // three 200 ms heartbeats answered, so the wait lasts as long as it takes and no longer
        TaskCompletionSource turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, shardId: 30, totalShards: 40, gatewayUri: server.Uri, useProxy: false,
            identifyGate: (_, ct) => turn.Task.WaitAsync(ct));

        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer peer = AckingPeer.Start(await server.NextConnectionAsync());
        await peer.HelloAsync(200);

        await WaitUntilAsync(() => peer.Heartbeats >= 3);
        Assert.DoesNotContain(2, peer.SeenOps()); // still waiting for its turn, and the connection is still open
        Assert.False(peer.Closed.IsCompleted);
        turn.SetResult();
        await peer.NextOpAsync(2); // the login, on this same connection
        Assert.False(peer.Closed.IsCompleted);
    }

    [Fact]
    public async Task A_fresh_login_after_a_drop_waits_for_its_turn_before_the_socket_opens()
    {
        using FakeGateway server = new();
        ConcurrentQueue<string> order = new();
        int turns = 0;
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, shardId: 0, totalShards: 1, gatewayUri: server.Uri, useProxy: false,
            identifyGate: (_, _) =>
            {
                order.Enqueue($"turn {Interlocked.Increment(ref turns)}");
                return Task.CompletedTask;
            });

        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer first = AckingPeer.Start(await server.NextConnectionAsync());
        order.Enqueue("connection 1");
        await first.HelloAsync();
        await first.NextOpAsync(2);

        // No READY, so there is no session to resume: the next connection logs in fresh
        await first.CloseAsync(4000);
        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        order.Enqueue("connection 2");
        await second.HelloAsync();
        await second.NextOpAsync(2);

        Assert.Equal(["connection 1", "turn 1", "turn 2", "connection 2"], order.ToArray());
        Assert.Equal(2, Volatile.Read(ref turns)); // the turn taken before the socket opened is the one the login used
    }

    [Fact]
    public async Task A_login_after_INVALID_SESSION_goes_on_a_new_connection_that_took_its_turn_first()
    {
        using FakeGateway server = new();
        int turns = 0;
        ConcurrentQueue<string> order = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, shardId: 30, totalShards: 40, gatewayUri: server.Uri, useProxy: false,
            identifyGate: async (_, ct) =>
            {
                if (Interlocked.Increment(ref turns) == 1) return;
                order.Enqueue("turn 2 asked");
                await Task.Delay(1500, ct);
                order.Enqueue("turn 2 taken");
            });
        gateway.InvalidSessionDelayMs = static () => 0;

        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer first = AckingPeer.Start(await server.NextConnectionAsync());
        await first.HelloAsync(200);
        await first.NextOpAsync(2);
        await first.ReadyAsync();

        await first.SendAsync("""{"op":9,"d":false,"s":null,"t":null}""");

        // Discord: disconnect, then log in again on a new connection; its turn is taken before the socket opens
        await first.Closed.WaitAsync(TimeSpan.FromSeconds(10));
        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        order.Enqueue("connection 2");
        await second.HelloAsync(200);
        await second.NextOpAsync(2);
        Assert.Equal([2], first.SeenOps());
        Assert.Equal(2, Volatile.Read(ref turns));
        // The turn was taken, as the name says, before the new socket opened. The test sees the connection only after it
        // was accepted, so a socket opened first would put "connection 2" before "turn 2 taken"
        Assert.Equal(["turn 2 asked", "turn 2 taken", "connection 2"], order.ToArray());
    }

    [Fact]
    public async Task A_login_waiting_for_its_turn_on_a_connection_that_drops_gives_the_turn_up()
    {
        using FakeGateway server = new();
        int turns = 0;
        TaskCompletionSource firstTurnCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, shardId: 0, totalShards: 1, gatewayUri: server.Uri, useProxy: false,
            identifyGate: async (_, ct) =>
            {
                if (Interlocked.Increment(ref turns) != 1) return;
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException)
                {
                    firstTurnCancelled.TrySetResult();
                    throw;
                }
            });

        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer first = AckingPeer.Start(await server.NextConnectionAsync());
        await first.HelloAsync();

        await first.CloseAsync(4000); // while the login waits for its turn

        await firstTurnCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        await second.NextOpAsync(2);
        Assert.DoesNotContain(2, first.SeenOps());
        Assert.Equal(2, Volatile.Read(ref turns));
    }

    // ----- C-2: Discord's 4096-byte limit on what a client sends -----

    private static async Task<(GatewayClient Gateway, AckingPeer Peer)> ReadyAsync(FakeGateway server)
    {
        GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        try
        {
            await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
            AckingPeer peer = AckingPeer.Start(await server.NextConnectionAsync());
            await peer.HelloAsync();
            await peer.NextOpAsync(2);
            await peer.ReadyAsync();
            return (gateway, peer);
        }
        catch
        {
            // The caller never gets the client, so a setup that fails frees it here
            gateway.Dispose();
            throw;
        }
    }

    // The "d" of an op 4 message whose whole {"op":4,"d":{"x":"xx..."}} is messageBytes long: 21 bytes are not x's
    private static byte[] VoiceData(int messageBytes)
        => Encoding.UTF8.GetBytes("{\"x\":\"" + new string('x', messageBytes - 21) + "\"}");

    [Fact]
    public async Task SendRawAsync_refuses_a_message_over_4096_bytes_and_sends_nothing()
    {
        using FakeGateway server = new();
        (GatewayClient gateway, AckingPeer peer) = await ReadyAsync(server);
        using (gateway)
        {
            ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(() => gateway.SendRawAsync(4, VoiceData(4097)));
            Assert.Equal("data", refused.ParamName);

            await gateway.SendRawAsync(4, VoiceData(4096));

            JsonElement sent = await peer.NextOpAsync(4);
            Assert.Equal(4096, Encoding.UTF8.GetByteCount(sent.GetRawText()));
        }
    }

    [Fact]
    public async Task A_library_built_message_over_4096_bytes_goes_to_Error_and_is_not_sent()
    {
        using FakeGateway server = new();
        (GatewayClient gateway, AckingPeer peer) = await ReadyAsync(server);
        using (gateway)
        {
            ConcurrentQueue<Exception> errors = new();
            gateway.Error += (_, ex) => errors.Enqueue(ex);

            await gateway.UpdatePresenceAsync("online", [BotActivity.Game(new string('a', 5000))]);
            await gateway.SendRawAsync(3, """{"since":null,"activities":[],"status":"idle","afk":false}"""u8.ToArray());

            JsonElement sent = await peer.NextOpAsync(3);
            Assert.Equal("idle", sent.GetProperty("d").GetProperty("status").GetString());
            Assert.Contains(errors, e => e is ArgumentException);
        }
    }

    // ----- C-4: a confirmed stop-for-good close on the encrypted connection reports the sealed reason -----

    private const string ClientKey = "stage2-client-key";

    /// <summary>Passes everything through, but writes another reason into the plain close frame.</summary>
    private sealed class ReasonRewritingSocket(WebSocket inner, string plainReason) : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
        public override string? CloseStatusDescription => inner.CloseStatusDescription;
        public override WebSocketState State => inner.State;
        public override string? SubProtocol => inner.SubProtocol;
        public override void Abort() => inner.Abort();
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => inner.CloseAsync(closeStatus, plainReason, cancellationToken);
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => inner.CloseOutputAsync(closeStatus, plainReason, cancellationToken);
        public override void Dispose() => inner.Dispose();
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => inner.ReceiveAsync(buffer, cancellationToken);
        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            => inner.ReceiveAsync(buffer, cancellationToken);
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
    }

    [Fact]
    public async Task A_confirmed_4004_on_the_encrypted_gateway_reports_the_sealed_reason_not_the_plain_one()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new(ClientKey, DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false, followResumeUrl: false,
            hostEncryption: HostEncryptionClient.Create(true, null, server.Uri));
        ConcurrentQueue<Exception> errors = new();
        gateway.Error += (_, ex) => errors.Enqueue(ex);

        Task connect = gateway.ConnectAsync(CancellationToken.None);
        WebSocket? host = null;
        try
        {
            FakeConnection connection = await server.NextConnectionAsync();
            host = await AcceptEncryptedAsync(connection, new ReasonRewritingSocket(connection.Socket, "forged reason"));
            await connect.WaitAsync(Limit);
            await HelloAndIdentifyAsync(host);

            await host.CloseOutputAsync((WebSocketCloseStatus)4004, "Authentication failed", CancellationToken.None);

            await WaitUntilAsync(() => !gateway.WillReconnect);
            WebSocketException close = Assert.Single(errors.OfType<WebSocketException>(), e => e.Message.StartsWith("Close: 4004", StringComparison.Ordinal));
            Assert.Contains("Authentication failed", close.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("forged", close.Message, StringComparison.Ordinal);
        }
        finally
        {
            // A failed step above leaves the connect (and the host's socket) open: both end here, so the failure that
            // shows is the test's own. The connect's outcome is only observed, the test already failed or passed on it.
            host?.Dispose();
            gateway.Dispose();
            try { await connect.WaitAsync(Limit); } catch (Exception) { /* its own failure was reported above, or it was stopped */ }
        }
    }

    /// <summary>The host's side of the encryption handshake on a fake connection; the encrypting socket sends over <paramref name="over"/>.</summary>
    private static async Task<WebSocket> AcceptEncryptedAsync(FakeConnection connection, WebSocket over)
    {
        byte[] hello = await ReadHelloAsync(connection);
        HostEncryption.Hello read = HostEncryption.ReadHello(hello)!;
        (_, byte[] signingKey) = HostEncryption.ClientCredentials(ClientKey);
        using ECDiffieHellman own = ClusterCrypto.NewKeyPair();
        byte[] hostKey = own.PublicKey.ExportSubjectPublicKeyInfo();
        string session = ClusterCrypto.NewSessionId();
        (byte[] toHost, byte[] toClient) = HostEncryption.DeriveKeys(own, read.PublicKey, read.PublicKey, hostKey, signingKey, session);
        await connection.Socket.SendAsync(HostEncryption.WriteReply(session, hostKey, 0, read, signingKey), WebSocketMessageType.Binary, true, CancellationToken.None);
        return new EncryptedWebSocket(over, toClient, toHost, 1024 * 1024, sealsCloses: true);
    }

    private static async Task<byte[]> ReadHelloAsync(FakeConnection connection)
    {
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
        byte[] buffer = new byte[HostEncryption.MaxHelloBytes];
        int length = 0;
        while (true)
        {
            ValueWebSocketReceiveResult part = await connection.Socket.ReceiveAsync(buffer.AsMemory(length), limit.Token);
            length += part.Count;
            if (part.EndOfMessage) return buffer[..length];
        }
    }

    /// <summary>Sends the fake host's HELLO, sealed, and waits for the client's sealed IDENTIFY (a heartbeat may come first).</summary>
    private static async Task HelloAndIdentifyAsync(WebSocket sealedSocket)
    {
        await sealedSocket.SendAsync("""{"op":10,"d":{"heartbeat_interval":60000}}"""u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
        byte[] buffer = new byte[16384];
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
        while (true)
        {
            ValueWebSocketReceiveResult frame = await sealedSocket.ReceiveAsync(buffer.AsMemory(), limit.Token);
            if (Encoding.UTF8.GetString(buffer, 0, frame.Count).Contains("\"op\":2", StringComparison.Ordinal)) return;
        }
    }

    // ----- S3-3: RATE_LIMITED retry_after kept in range -----

    [Theory]
    [InlineData("1e300", 3600)]   // would overflow TimeSpan: cut to an hour
    [InlineData("1e400", 0)]      // not a finite number: missing
    [InlineData("-5", 0)]         // negative: missing
    [InlineData("2.5", 2.5)]
    public void A_RATE_LIMITED_wait_is_kept_between_zero_and_an_hour(string retryAfter, double expectedSeconds)
    {
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options);
        GatewayRateLimitedEvent? seen = null;
        gateway.GatewayRateLimited += (_, e) => seen = e;

        gateway.HandleDispatch("RATE_LIMITED", Json.Parse($$$"""{"opcode":8,"retry_after":{{{retryAfter}}},"meta":{"guild_id":"5"}}"""));

        Assert.NotNull(seen);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), seen.RetryAfter);
        Assert.Equal(5UL, seen.GuildId);
    }

    // ----- C-5: per-shard REST totals -----

    [Fact]
    public void A_shard_s_REST_totals_keep_the_calls_of_a_server_whose_statistics_were_dropped()
    {
        StatisticsCollector stats = new(_ => null, rawMode: false) { ShardOf = guild => (int)(guild % 2) };
        stats.Completed("/guilds/10/members", 200, Stopwatch.GetTimestamp());
        stats.RateLimited("/guilds/10/members", shared: false);
        stats.Completed("/guilds/11/roles", 200, Stopwatch.GetTimestamp());

        stats.OnDispatch("GUILD_DELETE", Json.Parse("""{"id":"10"}""")); // the bot left server 10
        Assert.Null(stats.GetServer(10, 0, 0));

        Assert.Equal((1L, 1L), stats.GetShardRest(0));
        Assert.Equal((1L, 0L), stats.GetShardRest(1));
    }

    [Fact]
    public void REST_calls_made_while_the_shard_count_is_unknown_are_not_counted_for_a_shard()
    {
        StatisticsCollector stats = new(_ => null, rawMode: false) { ShardOf = _ => null };
        stats.Completed("/guilds/10/members", 200, Stopwatch.GetTimestamp());
        Assert.Equal((0L, 0L), stats.GetShardRest(0));
        Assert.Equal(1, stats.GetServer(10, 0, 0)!.RestCalls);
    }
}

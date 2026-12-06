using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Statistics;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Fixes from the 2026-12-05 stage-1 review of the gateway, its events, the send budget, log text and statistics.
/// </summary>
public sealed class Stage1GatewayFixTests
{
    private static readonly byte[] Presence = Encoding.UTF8.GetBytes("""{"since":null,"activities":[],"status":"idle","afk":false}""");

    private static async Task<FakeConnection> ConnectAsync(FakeGateway server, GatewayClient gateway)
    {
        await gateway.ConnectAsync(CancellationToken.None);
        return await server.NextConnectionAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        using CancellationTokenSource limit = new(timeoutMs);
        while (!condition())
            await Task.Delay(20, limit.Token);
    }

    // ----- C-M1: a Disconnected handler that throws -----

    [Fact]
    public async Task A_throwing_Disconnected_handler_neither_stops_reconnecting_nor_skips_the_handlers_after_it()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        ConcurrentQueue<Exception> errors = new();
        int later = 0;
        gateway.Error += (_, ex) => errors.Enqueue(ex);
        gateway.Disconnected += (_, _) => throw new InvalidOperationException("app handler bug");
        gateway.Disconnected += (_, _) => Interlocked.Increment(ref later);

        FakeConnection first = await ConnectAsync(server, gateway);
        await first.HelloAsync();
        await first.ReceiveOpAsync(2);
        await first.ReadyAsync("session-1", server.ResumeUrl, seq: 3);
        await first.CloseAsync(4000);

        FakeConnection second = await server.NextConnectionAsync(8000);

        Assert.NotNull(second);
        Assert.True(gateway.WillReconnect);
        Assert.Equal(1, Volatile.Read(ref later));
        Assert.Contains(errors, e => e.Message == "app handler bug");
    }

    // ----- C-L3 (gateway side): a Connected handler that throws -----

    [Fact]
    public async Task A_throwing_Connected_handler_does_not_skip_the_handlers_after_it()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        ConcurrentQueue<Exception> errors = new();
        TaskCompletionSource later = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Error += (_, ex) => errors.Enqueue(ex);
        gateway.Connected += (_, _) => throw new InvalidOperationException("connected handler bug");
        gateway.Connected += (_, _) => later.TrySetResult();

        FakeConnection connection = await ConnectAsync(server, gateway);
        await connection.HelloAsync();
        await connection.ReceiveOpAsync(2);
        await connection.ReadyAsync("session-1", server.ResumeUrl);

        await later.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(errors, e => e.Message == "connected handler bug");
    }

    // ----- C-M2 and C-L1: the send budget -----

    [Fact]
    public async Task Sends_given_room_before_a_reconnect_and_after_it_never_pass_the_limit_on_the_new_connection()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Disconnected += (_, _) => disconnected.TrySetResult();
        // The client's own first heartbeat waits the whole interval of the second connection (the longest it accepts)
        gateway.FirstHeartbeatFraction = static () => 1.0;
        FakeConnection first = await ConnectAsync(server, gateway);
        GatewayFrameLog firstLog = GatewayFrameLog.Start(first);
        await first.HelloAsync();
        await firstLog.NextOpAsync(2);
        await first.ReadyAsync("session-1", server.ResumeUrl, seq: 3);
        await gateway.SendRawAsync(3, Presence).WaitAsync(TimeSpan.FromSeconds(10));
        await firstLog.NextOpAsync(3);

        await first.CloseAsync(4000);
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the client has handled the close and starts its backoff (at least 1 s)

        // Sent while the connection is down: some get room now and wait for the new login, the rest wait for room
        const int Sends = 200;
        List<Task> sends = [];
        for (int i = 0; i < Sends; i++)
            sends.Add(gateway.SendRawAsync(3, Presence, GatewayTicket.Own((ulong)(i % 4) + 1), CancellationToken.None));

        FakeConnection second = await server.NextConnectionAsync();
        GatewayFrameLog secondLog = GatewayFrameLog.Start(second);
        // The longest interval the client accepts; its own first heartbeat waits all of it, so the one waited for below
        // is the one asked for
        await second.HelloAsync(GatewayClient.MaxHeartbeatIntervalMs);
        await secondLog.NextOpAsync(6);
        await second.SendAsync("""{"op":0,"s":4,"t":"RESUMED","d":{}}""");

        int limit = DiscordLimits.GatewaySendsUsedPerMinute;
        // Every send past the limit is still waiting for room: one that got past it would be missing from the waiting count
        await WaitUntilAsync(() => secondLog.SeenOps().Count(op => op == 3) >= limit && gateway.SendsWaiting == Sends - limit);
        // A heartbeat asked for now comes after every frame already written, so the log is complete once it arrives
        await second.SendAsync("""{"op":1,"d":null,"s":null,"t":null}""");
        await secondLog.NextOpAsync(1);

        Assert.Equal(limit, secondLog.SeenOps().Count(op => op == 3));
        Assert.Equal(limit, gateway.GetSendWindow().Used);
        Assert.Equal(Sends - limit, sends.Count(t => !t.IsCompleted));
    }

    [Fact]
    public async Task Room_for_a_send_that_never_goes_out_is_given_back()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        gateway.ReadyWaitLimit = TimeSpan.FromMilliseconds(300);
        FakeConnection connection = await ConnectAsync(server, gateway);
        await connection.HelloAsync();
        await connection.ReceiveOpAsync(2); // no READY: the session never becomes ready

        await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.SendRawAsync(3, Presence));
        List<Exception> errors = [];
        gateway.Error += (_, ex) => { lock (errors) errors.Add(ex); };
        await gateway.UpdatePresenceAsync("idle", null);

        Assert.Equal(0, gateway.GetSendWindow().Used);
        lock (errors) Assert.Single(errors);
    }

    [Fact]
    public async Task Held_room_counts_from_when_the_send_went_out_and_given_back_room_goes_to_a_waiting_send()
    {
        GatewayTestClock clock = new();
        using GatewaySendBudget budget = new(1, TimeSpan.FromSeconds(60), 10, clock);
        GatewayTicket ticket = GatewayTicket.Own(1);

        // Held for 59 seconds before it goes out: it counts for 60 seconds from then, not from when it got room
        Assert.True(budget.ReserveAsync(ticket, CancellationToken.None).IsCompletedSuccessfully);
        clock.Advance(TimeSpan.FromSeconds(59));
        Task waiting = budget.ReserveAsync(ticket, CancellationToken.None).AsTask();
        budget.Sent();
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, budget.Used);
        clock.Advance(TimeSpan.FromSeconds(58));
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));

        // That one never goes out: its room goes straight to the next
        Task next = budget.ReserveAsync(ticket, CancellationToken.None).AsTask();
        Assert.False(next.IsCompleted);
        budget.GiveBack();
        await next.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, budget.Used);
    }

    [Fact]
    public void A_new_connection_keeps_the_room_held_for_sends_that_have_not_gone_out()
    {
        GatewayTestClock clock = new();
        using GatewaySendBudget budget = new(2, TimeSpan.FromSeconds(60), 10, clock);
        GatewayTicket ticket = GatewayTicket.Own(1);
        Assert.True(budget.ReserveAsync(ticket, CancellationToken.None).IsCompletedSuccessfully);
        Assert.True(budget.ReserveAsync(ticket, CancellationToken.None).IsCompletedSuccessfully);
        budget.Sent(); // one went out on the old connection; the other still waits for the new login

        budget.Reset();

        Assert.Equal(1, budget.Used);
        Assert.True(budget.ReserveAsync(ticket, CancellationToken.None).IsCompletedSuccessfully);
        Assert.False(budget.ReserveAsync(ticket, CancellationToken.None).IsCompleted);
    }

    // ----- C-N1: log text -----

    [Theory]
    [InlineData(0x0085)] // next line
    [InlineData(0x2028)] // line separator
    [InlineData(0x2029)] // paragraph separator
    [InlineData(0x007F)] // DEL
    [InlineData(0x009B)] // a C1 control
    [InlineData(0x202E)] // right-to-left override
    [InlineData(0x2066)] // left-to-right isolate
    [InlineData(0x000A)] // line feed
    public void Log_text_turns_every_line_breaking_or_reordering_character_into_a_space(int code)
    {
        string body = "first" + (char)code + "second";
        Assert.Equal("first second", LogText.Body(body));
    }

    [Fact]
    public void Log_text_is_never_cut_inside_a_surrogate_pair()
    {
        // The pair starts at the last place that fits, so a plain cut would keep only its first half
        string body = new string('!', LogText.MaxBodyLength - 1) + "\U0001F600" + new string('?', 50);

        string text = LogText.Body(body);
        string kept = text[..text.IndexOf("... (more", StringComparison.Ordinal)];

        Assert.False(char.IsHighSurrogate(kept[^1]));
        Assert.Equal(LogText.MaxBodyLength - 1, kept.Length);
    }

    // ----- S3-2: the largest gateway message -----

    [Fact]
    public async Task A_gateway_message_over_the_cap_closes_with_1009_and_reconnects()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        ConcurrentQueue<Exception> errors = new();
        gateway.Error += (_, ex) => errors.Enqueue(ex);
        FakeConnection first = await ConnectAsync(server, gateway);
        GatewayFrameLog log = GatewayFrameLog.Start(first);
        await first.HelloAsync();
        await log.NextOpAsync(2);
        await first.ReadyAsync("session-1", server.ResumeUrl, seq: 3);

        // A valid heartbeat ACK, padded past the cap
        string padded = """{"op":11,"d":null,"pad":""" + "\"" + new string('x', GatewayClient.MaxMessageBytes) + "\"}";
        // Its failure (the client closes the socket on it) is expected and not the test's concern
        Task paddedSend = first.SendAsync(padded);
        _ = paddedSend.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        WebSocketCloseStatus? close = await log.Closed.WaitAsync(TimeSpan.FromSeconds(20));
        FakeConnection second = await server.NextConnectionAsync(8000);

        Assert.Equal(WebSocketCloseStatus.MessageTooBig, close);
        Assert.NotNull(second);
        Assert.Contains(errors, e => e is InvalidDataException && e.Message.Contains("1009"));
    }

    // ----- S3-13: HELLO's heartbeat interval -----

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(GatewayClient.MaxHeartbeatIntervalMs + 1)]
    public async Task A_HELLO_with_a_heartbeat_interval_out_of_range_is_refused_and_the_connection_opened_again(int interval)
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        ConcurrentQueue<Exception> errors = new();
        gateway.Error += (_, ex) => errors.Enqueue(ex);
        FakeConnection first = await ConnectAsync(server, gateway);
        GatewayFrameLog log = GatewayFrameLog.Start(first);
        await first.HelloAsync(interval);

        FakeConnection second = await server.NextConnectionAsync(8000);
        // The refused connection has ended, so the log has read every frame it will ever get before the check below
        await log.Closed.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(second);
        Assert.DoesNotContain(2, log.SeenOps()); // nothing was sent on the refused connection
        Assert.Contains(errors, e => e is InvalidDataException && e.Message.Contains("heartbeat"));
    }

    // ----- S3-4: bounded maps -----

    [Fact]
    public void Event_names_from_the_server_are_counted_in_a_bounded_map()
    {
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, rawMode: true);
        JsonElement data = Json.Parse("{}");
        for (int i = 0; i < GatewayClient.MaxEventTypes + 100; i++)
            gateway.HandleDispatch($"MADE_UP_{i}", data);
        gateway.HandleDispatch(new string('Y', GatewayClient.MaxEventNameLength + 1), data);

        Dictionary<string, long> counts = gateway.GetEventsByType();

        Assert.True(counts.Count <= GatewayClient.MaxEventTypes + 1, $"{counts.Count} names");
        Assert.Equal(GatewayClient.MaxEventTypes + 101, counts.Values.Sum());
        Assert.Equal(101, counts[GatewayClient.OtherEvents]);
    }

    [Fact]
    public void A_server_no_connection_has_is_dropped_from_the_statistics_once_idle_and_one_on_a_connection_is_kept()
    {
        StatisticsCollector stats = new(_ => null, rawMode: false);
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, rawMode: true);
        gateway.HandleDispatch("GUILD_CREATE", Json.Parse("""{"id":"20"}"""));
        stats.OnDispatch("TYPING_START", Json.Parse("""{"guild_id":"10"}"""));
        stats.OnDispatch("TYPING_START", Json.Parse("""{"guild_id":"20"}"""));
        (int, GatewayClient)[] shards = [(0, gateway)];

        stats.Tick(1, shards);
        Assert.Equal(2, stats.ServerCount);

        // Idle, but not yet for the whole limit
        stats.Tick(StatisticsCollector.IdleServerLimit.TotalSeconds - 1, shards);
        Assert.Equal(2, stats.ServerCount);

        stats.Tick(StatisticsCollector.IdleCheckSeconds, shards);
        Assert.Equal(1, stats.ServerCount);
        Assert.Null(stats.GetServer(10, 0, 0));
        Assert.NotNull(stats.GetServer(20, 0, 0));
    }

    // ----- S1-9: close codes on the encrypted gateway -----

    private const string ClientKey = "stage1-client-key";

    private static GatewayClient EncryptedGateway(FakeGateway server)
        => new(ClientKey, DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false, followResumeUrl: false,
            hostEncryption: HostEncryptionClient.Create(true, null, server.Uri));

    /// <summary>The host's side of the encryption handshake on a fake connection: the encrypting socket over it.</summary>
    private static async Task<WebSocket> AcceptEncryptedAsync(FakeConnection connection)
    {
        byte[] hello = await ReadHelloAsync(connection);
        HostEncryption.Hello read = HostEncryption.ReadHello(hello)!;
        (_, byte[] signingKey) = HostEncryption.ClientCredentials(ClientKey);
        using ECDiffieHellman own = ClusterCrypto.NewKeyPair();
        byte[] hostKey = own.PublicKey.ExportSubjectPublicKeyInfo();
        string session = ClusterCrypto.NewSessionId();
        (byte[] toHost, byte[] toClient) = HostEncryption.DeriveKeys(own, read.PublicKey, read.PublicKey, hostKey, signingKey, session);
        await connection.Socket.SendAsync(HostEncryption.WriteReply(session, hostKey, 0, read, signingKey), WebSocketMessageType.Binary, true, CancellationToken.None);
        return new EncryptedWebSocket(connection.Socket, toClient, toHost, 1024 * 1024, sealsCloses: true);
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

    /// <summary>Connects, with the fake host answering the encryption handshake of the first connection.</summary>
    private static async Task<(FakeConnection Connection, WebSocket Sealed)> ConnectEncryptedAsync(FakeGateway server, GatewayClient gateway)
    {
        Task connect = gateway.ConnectAsync(CancellationToken.None);
        FakeConnection connection = await server.NextConnectionAsync();
        WebSocket sealedSocket = await AcceptEncryptedAsync(connection);
        await connect.WaitAsync(TimeSpan.FromSeconds(10));
        return (connection, sealedSocket);
    }

    [Fact]
    public async Task A_4004_close_before_any_sealed_message_on_the_encrypted_gateway_is_retried()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = EncryptedGateway(server);
        (FakeConnection first, _) = await ConnectEncryptedAsync(server, gateway);

        await first.CloseAsync(4004); // unsealed, before the host's HELLO: anyone on the path could have sent it

        FakeConnection second = await server.NextConnectionAsync(8000);
        Assert.NotNull(second);
        Assert.True(gateway.WillReconnect);
    }

    [Fact]
    public async Task A_4004_close_in_the_encryption_handshake_of_a_reconnect_is_retried()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = EncryptedGateway(server);
        (FakeConnection first, WebSocket sealedFirst) = await ConnectEncryptedAsync(server, gateway);
        await sealedFirst.SendAsync("""{"op":10,"d":{"heartbeat_interval":60000}}"""u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
        await first.CloseAsync(4000);

        FakeConnection second = await server.NextConnectionAsync(8000);
        await ReadHelloAsync(second);
        await second.CloseAsync(4004); // refuses the handshake

        FakeConnection third = await server.NextConnectionAsync(10000);
        Assert.NotNull(third);
        Assert.True(gateway.WillReconnect);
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

    [Fact]
    public async Task A_4004_close_the_host_confirms_with_a_sealed_close_notice_stops()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = EncryptedGateway(server);
        (_, WebSocket sealedFirst) = await ConnectEncryptedAsync(server, gateway);
        await HelloAndIdentifyAsync(sealedFirst);

        await sealedFirst.CloseOutputAsync((WebSocketCloseStatus)4004, "Authentication failed", CancellationToken.None);

        // The receive loop ends instead of reconnecting: once it has ended, nothing can open a connection again
        await WaitUntilAsync(() => !gateway.WillReconnect && gateway.LoopEnded);
        Assert.Equal(0, gateway.Reconnects);
        Assert.Equal(4004, gateway.LastCloseCode);
    }

    [Fact]
    public async Task An_unsealed_4004_close_after_sealed_messages_on_the_encrypted_gateway_is_retried()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = EncryptedGateway(server);
        (FakeConnection first, WebSocket sealedFirst) = await ConnectEncryptedAsync(server, gateway);
        await HelloAndIdentifyAsync(sealedFirst);

        await first.CloseAsync(4004); // a plain close frame: anyone on the ws:// path could have sent it

        FakeConnection second = await server.NextConnectionAsync(8000);
        Assert.NotNull(second);
        Assert.True(gateway.WillReconnect);
    }

    [Fact]
    public async Task A_sealed_close_notice_is_kept_by_the_receiver_and_not_passed_on_as_a_message()
    {
        using FakeGateway server = new();
        using ClientWebSocket plain = new();
        plain.Options.Proxy = null;
        using (CancellationTokenSource connectLimit = new(TimeSpan.FromSeconds(10)))
            await plain.ConnectAsync(server.Uri, connectLimit.Token);
        FakeConnection connection = await server.NextConnectionAsync();
        byte[] toClient = RandomNumberGenerator.GetBytes(32), toHost = RandomNumberGenerator.GetBytes(32);
        using EncryptedWebSocket host = new(connection.Socket, (byte[])toClient.Clone(), (byte[])toHost.Clone(), 1024, sealsCloses: true);
        using EncryptedWebSocket client = new(plain, toHost, toClient, 1024);

        await host.SendAsync("hi"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
        await host.CloseOutputAsync((WebSocketCloseStatus)4004, "Authentication failed", CancellationToken.None);

        byte[] buffer = new byte[64];
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
        ValueWebSocketReceiveResult message = await client.ReceiveAsync(buffer.AsMemory(), limit.Token);
        Assert.Equal(WebSocketMessageType.Text, message.MessageType);
        Assert.Equal("hi", Encoding.UTF8.GetString(buffer, 0, message.Count));
        Assert.Null(client.SealedCloseStatus); // nothing about the close yet

        ValueWebSocketReceiveResult close = await client.ReceiveAsync(buffer.AsMemory(), limit.Token);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType); // the notice itself was not handed out
        Assert.Equal((WebSocketCloseStatus)4004, client.CloseStatus);
        Assert.Equal(4004, client.SealedCloseStatus);
        Assert.Equal("Authentication failed", client.SealedCloseDescription);
    }
}

/// <summary>DiscordEvents handlers that throw: each runs on its own and the failure goes to Error.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage1DiscordEventsFixTests
{
    [Fact]
    public void A_throwing_DiscordEvents_handler_does_not_stop_the_ones_after_it_or_the_caller_and_goes_to_Error()
    {
        List<Exception> errors = [];
        int disconnectedLater = 0, connectedLater = 0, messageLater = 0;
        EventHandler<Exception?> throwingDisconnected = (_, _) => throw new InvalidOperationException("disconnected bug");
        EventHandler<Exception?> laterDisconnected = (_, _) => disconnectedLater++;
        EventHandler throwingConnected = (_, _) => throw new InvalidOperationException("connected bug");
        EventHandler laterConnected = (_, _) => connectedLater++;
        EventHandler<string> throwingRemoved = (_, _) => throw new InvalidOperationException("removed bug");
        EventHandler<string> laterRemoved = (_, _) => messageLater++;
        EventHandler<Exception> error = (_, ex) => errors.Add(ex);

        DiscordEvents.Error += error;
        DiscordEvents.Disconnected += throwingDisconnected;
        DiscordEvents.Disconnected += laterDisconnected;
        DiscordEvents.Connected += throwingConnected;
        DiscordEvents.Connected += laterConnected;
        DiscordEvents.GuildRemoved += throwingRemoved;
        DiscordEvents.GuildRemoved += laterRemoved;
        try
        {
            DiscordEvents.RaiseDisconnected(null, null);
            DiscordEvents.RaiseConnected(null);
            DiscordEvents.RaiseGuildRemoved(null, "1");
        }
        finally
        {
            DiscordEvents.Error -= error;
            DiscordEvents.Disconnected -= throwingDisconnected;
            DiscordEvents.Disconnected -= laterDisconnected;
            DiscordEvents.Connected -= throwingConnected;
            DiscordEvents.Connected -= laterConnected;
            DiscordEvents.GuildRemoved -= throwingRemoved;
            DiscordEvents.GuildRemoved -= laterRemoved;
        }

        Assert.Equal((1, 1, 1), (disconnectedLater, connectedLater, messageLater));
        Assert.Equal(["disconnected bug", "connected bug", "removed bug"], errors.Select(e => e.Message));
    }
}

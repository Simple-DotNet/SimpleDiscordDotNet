using System.Buffers;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Primitives;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Fixes from the 2026-12-06 round-9 stage-1 review of the gateway: the presence read before a send takes room, and a presence set before the connection runs.</summary>
public sealed class Stage10GatewayFixTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>An object nested <paramref name="depth"/> levels deep: {"a":{"a":...1...}}.</summary>
    private static byte[] Nested(int depth)
    {
        StringBuilder text = new();
        for (int i = 0; i < depth; i++) text.Append("{\"a\":");
        text.Append('1');
        text.Append('}', depth);
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static async Task<(GatewayClient Gateway, AckingPeer Peer)> ReadyAsync(FakeGateway server, List<Exception>? errors = null)
    {
        GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        if (errors is not null) gateway.Error += (_, ex) => { lock (errors) errors.Add(ex); };
        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer peer = AckingPeer.Start(await server.NextConnectionAsync());
        await peer.HelloAsync();
        await peer.NextOpAsync(2);
        await peer.ReadyAsync();
        return (gateway, peer);
    }

    // ----- G-1: an opcode 3 whose "d" is nested as deep as is allowed is sent, and nothing leaves room held -----

    [Theory]
    [InlineData(10)]
    [InlineData(63)]
    [InlineData(64)]
    public async Task A_presence_nested_up_to_the_limit_is_sent_and_kept_for_the_next_login(int depth)
    {
        using FakeGateway server = new();
        (GatewayClient gateway, AckingPeer first) = await ReadyAsync(server);
        using GatewayClient owned = gateway;
        byte[] data = Nested(depth);

        // 64 levels pass the check of the value on its own, and the message around it is 65 levels deep: it is neither
        // refused by a depth limit of the reader that keeps the presence nor does it keep the room it took
        await gateway.SendRawAsync(3, data, CancellationToken.None).WaitAsync(Limit);

        Assert.Equal(Encoding.UTF8.GetString(data), (await first.NextOpAsync(3)).GetProperty("d").GetRawText());
        Assert.Equal(1, gateway.GetSendWindow().Used);
        await first.CloseAsync(4009);
        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        JsonElement login = (await second.NextOpAsync(2)).GetProperty("d");
        Assert.Equal(Encoding.UTF8.GetString(data), login.GetProperty("presence").GetRawText());
    }

    [Fact]
    public async Task A_presence_nested_past_the_limit_is_an_ArgumentException_and_takes_no_room()
    {
        using FakeGateway server = new();
        (GatewayClient gateway, _) = await ReadyAsync(server);
        using GatewayClient owned = gateway;

        await Assert.ThrowsAsync<ArgumentException>(() => gateway.SendRawAsync(3, Nested(65), CancellationToken.None));

        Assert.Equal(0, gateway.GetSendWindow().Used);
        Assert.Equal(0, gateway.SendsWaiting);
    }

    [Fact]
    public async Task Calls_with_a_presence_nested_to_the_limit_do_not_use_up_the_send_budget()
    {
        using FakeGateway server = new();
        (GatewayClient gateway, AckingPeer peer) = await ReadyAsync(server);
        using GatewayClient owned = gateway;
        byte[] data = Nested(64);

        // As many calls as the budget lets the library use in a minute: all go out. A call that threw after taking its
        // room (the old behaviour) held it for good, so the 110 would have used up the whole budget with nothing sent
        int limit = DiscordLimits.GatewaySendsUsedPerMinute;
        for (int i = 0; i < limit; i++)
            await gateway.SendRawAsync(3, data, CancellationToken.None).WaitAsync(Limit);
        Assert.Equal(limit, gateway.GetSendWindow().Used);
        Assert.Equal(0, gateway.SendsWaiting);
        for (int i = 0; i < limit; i++)
            await peer.NextOpAsync(3);
    }

    [Fact]
    public async Task A_typed_presence_message_that_cannot_be_read_raises_Error_and_takes_no_room()
    {
        using FakeGateway server = new();
        List<Exception> errors = [];
        (GatewayClient gateway, _) = await ReadyAsync(server, errors);
        using GatewayClient owned = gateway;
        // The library's own presence message is always shallow, so this reaches the kept-presence path of
        // SendReportingErrorsAsync with a message nested past what is read (128 levels)
        ArrayBufferWriter<byte> message = new();
        message.Write("""{"op":3,"d":"""u8);
        message.Write(Nested(200));
        message.Write("}"u8);
        MethodInfo send = typeof(GatewayClient).GetMethod("SendReportingErrorsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        bool sent = await (Task<bool>)send.Invoke(gateway, [3, "a presence update", message, GatewayTicket.Own(), CancellationToken.None, true])!;

        Assert.False(sent);
        lock (errors) Assert.IsAssignableFrom<JsonException>(Assert.Single(errors));
        Assert.Equal(0, gateway.GetSendWindow().Used);
    }

    // ----- G-2: a presence set while the connection isn't running is kept for the login, with no error -----

    [Fact]
    public async Task A_presence_set_before_the_connection_starts_raises_no_error_takes_no_room_and_goes_in_the_login()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        List<Exception> errors = [];
        gateway.Error += (_, ex) => { lock (errors) errors.Add(ex); };

        await gateway.UpdatePresenceAsync("dnd", [BotActivity.Game("hidden")]).WaitAsync(Limit);

        lock (errors) Assert.Empty(errors.Select(e => e.GetType().Name + ": " + e.Message));
        Assert.Equal(0, gateway.GetSendWindow().Used);
        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer peer = AckingPeer.Start(await server.NextConnectionAsync());
        await peer.HelloAsync();
        JsonElement presence = (await peer.NextOpAsync(2)).GetProperty("d").GetProperty("presence");
        Assert.Equal("dnd", presence.GetProperty("status").GetString());
        Assert.Equal("hidden", presence.GetProperty("activities")[0].GetProperty("name").GetString());
        await peer.ReadyAsync();
        lock (errors) Assert.Empty(errors);
    }

    [Fact]
    public async Task A_presence_set_after_the_connection_was_stopped_raises_no_error_and_sends_nothing()
    {
        using FakeGateway server = new();
        List<Exception> errors = [];
        (GatewayClient gateway, AckingPeer peer) = await ReadyAsync(server, errors);
        using GatewayClient owned = gateway;
        await gateway.DisconnectAsync().WaitAsync(Limit);

        await gateway.UpdatePresenceAsync("idle", null).WaitAsync(Limit);

        lock (errors) Assert.Empty(errors.Select(e => e.GetType().Name + ": " + e.Message));
        Assert.Equal(0, gateway.GetSendWindow().Used);
        Assert.DoesNotContain(3, peer.SeenOps());
    }

    [Fact]
    public async Task A_presence_set_before_the_connection_starts_and_cancelled_is_not_kept()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gateway.UpdatePresenceAsync("dnd", null, ct: cancelled.Token));

        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer peer = AckingPeer.Start(await server.NextConnectionAsync());
        await peer.HelloAsync();
        Assert.False((await peer.NextOpAsync(2)).GetProperty("d").TryGetProperty("presence", out _), "A cancelled presence was kept.");
    }

    [Fact]
    public async Task A_presence_set_while_a_started_connection_reconnects_still_waits_for_the_new_session()
    {
        using FakeGateway server = new();
        (GatewayClient gateway, AckingPeer first) = await ReadyAsync(server);
        using GatewayClient owned = gateway;
        await first.CloseAsync(4000);
        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        await second.NextOpAsync(6);

        Task update = gateway.UpdatePresenceAsync("idle", null);
        // It took room and waits for the session: it was not only kept
        await WaitUntilAsync(() => gateway.GetSendWindow().Used == 1);
        Assert.False(update.IsCompleted);
        Assert.DoesNotContain(3, second.SeenOps());

        await second.SendAsync("""{"op":0,"s":2,"t":"RESUMED","d":{}}""");
        await update.WaitAsync(Limit);
        Assert.Equal("idle", (await second.NextOpAsync(3)).GetProperty("d").GetProperty("status").GetString());
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource timeout = new(Limit);
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }
}

/// <summary>A presence set on a bot before its connection exists (a shard that starts later, the single gateway before StartAsync).</summary>
[Collection(nameof(StaticEventsCollection))] // subscribes to the static DiscordEvents.Error
public sealed class Stage10BotPresenceFixTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private void Respond()
        => _rest.Handler.Respond = request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/gateway/bot", StringComparison.Ordinal)
                ? """{"url":"wss://gateway.discord.gg","shards":1,"session_start_limit":{"total":1000,"remaining":1000,"reset_after":60000,"max_concurrency":1}}"""
                : "[]"),
        };

    private static async Task<JsonElement> LoginAsync(FakeGateway server)
    {
        FakeConnection connection = await server.NextConnectionAsync();
        await connection.HelloAsync();
        JsonElement login = await connection.ReceiveOpAsync(2);
        await connection.ReadyAsync("session-1", server.ResumeUrl);
        return login;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_presence_set_before_start_raises_no_Error_and_the_first_login_carries_it(bool shards)
    {
        using FakeGateway server = new();
        Respond();
        DiscordBot.Builder builder = DiscordBot.NewBuilder().WithToken("x").WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false);
        if (shards) builder = builder.WithShards();
        DiscordBot bot = builder.Build();
        CoreReflection.UseStubRest(bot, _rest);
        List<string> errors = [];
        EventHandler<Exception> handler = (_, ex) => { lock (errors) errors.Add(ex.GetType().Name + ": " + ex.Message); };
        DiscordEvents.Error += handler;
        try
        {
            await bot.SetPresenceAsync("dnd", [BotActivity.Game("hidden")]).WaitAsync(Limit);
            await bot.StartAsync().WaitAsync(Limit);

            JsonElement login = (await LoginAsync(server)).GetProperty("d");

            Assert.Equal("dnd", login.GetProperty("presence").GetProperty("status").GetString());
            // Stopping waits for the presence of a new shard (a background task of the bot), so any error it raised is in by now
            await bot.StopAsync().WaitAsync(Limit);
            lock (errors) Assert.True(errors.Count == 0, string.Join(" | ", errors));
        }
        finally
        {
            DiscordEvents.Error -= handler;
            await Record.ExceptionAsync(() => bot.StopAsync().WaitAsync(Limit));
            // StopAsync is DisposeAsync (DiscordBot.StopAsync); named here so the test visibly owns the bot, as the other bot tests do
            await Record.ExceptionAsync(() => bot.DisposeAsync().AsTask().WaitAsync(Limit));
        }
    }
}

using System.Reflection;
using System.Text.Json;
using SimpleDiscordNet.Gateway;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Fixes from the 2026-12-06 round-10 stage-1 review of the gateway: the flag that sends a presence on its own after READY.</summary>
public sealed class Stage11GatewayFixTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static readonly FieldInfo ResendFlag = typeof(GatewayClient).GetField("_resendPresence", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo KeptPresence = typeof(GatewayClient).GetField("_presence", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource timeout = new(Limit);
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    // ----- G-1: every login says whether READY has to send the presence on its own -----

    [Fact]
    public async Task A_login_that_carries_the_presence_clears_the_resend_a_failed_login_left_behind()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        gateway.FirstHeartbeatFraction = static () => 1.0;
        // A presence that fits a message of its own (4096 bytes) but not a login with the token and properties around it
        string longName = new('x', 3900);
        List<Exception> errors = [];
        gateway.Error += (_, ex) => { lock (errors) errors.Add(ex); };
        await gateway.UpdatePresenceAsync("online", [BotActivity.Game(longName)]).WaitAsync(Limit);

        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer first = AckingPeer.Start(await server.NextConnectionAsync());
        await first.HelloAsync();
        JsonElement firstLogin = (await first.NextOpAsync(2)).GetProperty("d");
        // The first login went without the presence, and READY would send it on its own
        Assert.False(firstLogin.TryGetProperty("presence", out _), "The presence fitted in the login; make it longer.");
        Assert.Equal(1, (int)ResendFlag.GetValue(gateway)!);

        // The login fails before READY, and the presence the next one carries is a short one
        JsonElement shortPresence = JsonDocument.Parse("""{"since":null,"activities":[],"status":"idle","afk":false}""").RootElement.Clone();
        KeptPresence.SetValue(gateway, new System.Runtime.CompilerServices.StrongBox<JsonElement>(shortPresence));
        await first.CloseAsync(4000);
        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        JsonElement secondLogin = (await second.NextOpAsync(2)).GetProperty("d");

        Assert.Equal("idle", secondLogin.GetProperty("presence").GetProperty("status").GetString());
        Assert.Equal(0, (int)ResendFlag.GetValue(gateway)!);
        // READY with the flag left at 1 would send the presence a second time: a heartbeat request asked after it is
        // answered after the message READY started
        await second.ReadyAsync();
        await second.SendAsync("""{"op":1,"d":null,"s":null,"t":null}""");
        await WaitUntilAsync(() => second.Heartbeats >= 1);
        Assert.DoesNotContain(3, second.SeenOps());
        // The only error is the close the test itself sent as the failed login; the presence was never refused
        lock (errors) Assert.All(errors, e => Assert.IsType<System.Net.WebSockets.WebSocketException>(e));
    }

    [Fact]
    public async Task A_login_that_went_without_the_presence_still_has_it_sent_after_READY()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        gateway.FirstHeartbeatFraction = static () => 1.0;
        await gateway.UpdatePresenceAsync("online", [BotActivity.Game(new string('x', 3900))]).WaitAsync(Limit);

        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer peer = AckingPeer.Start(await server.NextConnectionAsync());
        await peer.HelloAsync();
        Assert.False((await peer.NextOpAsync(2)).GetProperty("d").TryGetProperty("presence", out _));
        await peer.ReadyAsync();

        JsonElement sent = (await peer.NextOpAsync(3)).GetProperty("d");
        Assert.Equal("online", sent.GetProperty("status").GetString());
        Assert.Equal(new string('x', 3900), sent.GetProperty("activities")[0].GetProperty("name").GetString());
    }
}

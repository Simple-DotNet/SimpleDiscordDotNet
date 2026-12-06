using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Fixes from the 2026-12-06 round-8 stage-1 review of the gateway events.</summary>
public sealed class Stage9GatewayFixTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private readonly GatewayClient _gateway = new("token", DiscordIntents.Guilds, Json.Options, useProxy: false);
    private readonly List<Exception> _errors = [];

    public Stage9GatewayFixTests() => _gateway.Error += (_, ex) => _errors.Add(ex);

    public void Dispose() => _gateway.Dispose();

    // ----- G-1: GUILD_EMOJIS_UPDATE keeps every field of an emoji -----

    [Fact]
    public void An_emoji_update_keeps_the_roles_creator_and_flags_of_each_emoji()
    {
        GuildEmojisUpdateEvent? got = null;
        _gateway.GuildEmojisUpdate += (_, e) => got = e;

        _gateway.HandleDispatch("GUILD_EMOJIS_UPDATE", Json.Parse(
            """{"guild_id":"3","emojis":[{"id":"10","name":"vip","roles":["41","42"],"user":{"id":"5","username":"maker"},"require_colons":true,"managed":true,"animated":true,"available":false},{"id":"11","name":"plain"}]}"""));

        Assert.Empty(_errors.Select(e => e.GetType().Name + ": " + e.Message));
        Assert.Equal(3UL, got!.GuildId);
        Assert.Equal(2, got.Emojis.Length);
        Entities.DiscordEmoji vip = got.Emojis[0];
        Assert.Equal("10", vip.Id);
        Assert.Equal("vip", vip.Name);
        Assert.Equal(["41", "42"], vip.Roles!);
        Assert.Equal("maker", vip.User!.Username);
        Assert.Equal(true, vip.Require_Colons);
        Assert.Equal(true, vip.Managed);
        Assert.Equal(true, vip.Animated);
        Assert.Equal(false, vip.Available);
        // A field Discord left out stays unknown (null), not false
        Entities.DiscordEmoji plain = got.Emojis[1];
        Assert.Equal("plain", plain.Name);
        Assert.Null(plain.Roles);
        Assert.Null(plain.Animated); // the old parser gave false here
        Assert.Null(plain.Managed);
        Assert.Null(plain.Available);
    }

    // ----- G-4: PRESENCE_UPDATE has no "since" -----

    [Fact]
    public void A_presence_update_event_has_no_since_property()
    {
        // Discord's PRESENCE_UPDATE lists user, guild_id, status, activities and client_status only
        Assert.Null(typeof(PresenceUpdateEvent).GetProperty("Since"));
    }

    // ----- G-3: a presence with no activities writes an empty list -----

    [Fact]
    public async Task A_presence_without_activities_is_sent_with_an_empty_activities_list_also_in_the_next_login()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer first = AckingPeer.Start(await server.NextConnectionAsync());
        await first.HelloAsync();
        await first.NextOpAsync(2);
        await first.ReadyAsync();

        await gateway.UpdatePresenceAsync("dnd", null).WaitAsync(Limit);
        JsonElement sent = (await first.NextOpAsync(3)).GetProperty("d");
        await first.CloseAsync(4009);

        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        JsonElement login = (await second.NextOpAsync(2)).GetProperty("d").GetProperty("presence");

        foreach (JsonElement presence in new[] { sent, login })
        {
            Assert.Equal("dnd", presence.GetProperty("status").GetString());
            JsonElement activities = presence.GetProperty("activities");
            Assert.Equal(JsonValueKind.Array, activities.ValueKind);
            Assert.Equal(0, activities.GetArrayLength());
        }
    }

    // ----- G-2: a presence is kept only once its send was accepted -----

    [Fact]
    public async Task A_presence_send_cancelled_before_it_was_accepted_is_not_put_in_the_next_login()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer first = AckingPeer.Start(await server.NextConnectionAsync());
        await first.HelloAsync();
        await first.NextOpAsync(2);
        await first.ReadyAsync();
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();
        byte[] presence = Encoding.UTF8.GetBytes("""{"since":null,"activities":[],"status":"idle","afk":false}""");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gateway.SendRawAsync(3, presence, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gateway.UpdatePresenceAsync("idle", null, ct: cancelled.Token));
        await first.CloseAsync(4009);

        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        JsonElement login = (await second.NextOpAsync(2)).GetProperty("d");

        Assert.False(login.TryGetProperty("presence", out _), "A presence that was never accepted for sending was kept.");
        Assert.DoesNotContain(3, first.SeenOps());
    }

    [Fact]
    public async Task A_presence_accepted_for_sending_is_kept_for_the_next_login_through_both_send_paths()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        AckingPeer first = AckingPeer.Start(await server.NextConnectionAsync());
        await first.HelloAsync();
        await first.NextOpAsync(2);
        await first.ReadyAsync();

        await gateway.SendRawAsync(3, Encoding.UTF8.GetBytes("""{"since":null,"activities":[],"status":"idle","afk":false}"""), CancellationToken.None).WaitAsync(Limit);
        await first.NextOpAsync(3);
        await first.CloseAsync(4009);
        AckingPeer second = AckingPeer.Start(await server.NextConnectionAsync());
        await second.HelloAsync();
        JsonElement rawLogin = (await second.NextOpAsync(2)).GetProperty("d");
        await second.ReadyAsync();
        Assert.Equal("idle", rawLogin.GetProperty("presence").GetProperty("status").GetString());

        await gateway.UpdatePresenceAsync("online", null).WaitAsync(Limit);
        await second.NextOpAsync(3);
        await second.CloseAsync(4009);
        AckingPeer third = AckingPeer.Start(await server.NextConnectionAsync());
        await third.HelloAsync();
        JsonElement updateLogin = (await third.NextOpAsync(2)).GetProperty("d");
        Assert.Equal("online", updateLogin.GetProperty("presence").GetProperty("status").GetString());
    }
}

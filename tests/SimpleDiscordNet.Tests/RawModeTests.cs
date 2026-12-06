using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Rest;
using Xunit;

namespace SimpleDiscordNet.Tests;

public class RawModeGatewayTests : IDisposable
{
    private readonly GatewayClient _gateway = new("token", DiscordIntents.Guilds, Json.Options, shardId: 0, totalShards: 1, rawMode: true);

    public void Dispose() => _gateway.Dispose();

    [Fact]
    public void Dispatches_are_raised_raw_and_typed_events_are_not()
    {
        List<(string Name, string Data, long? Seq)> raw = [];
        bool typed = false;
        _gateway.RawDispatch += (name, data, seq) => raw.Add((name, data.GetRawText(), seq));
        _gateway.MessageCreate += (_, _) => typed = true;

        _gateway.HandleDispatch("MESSAGE_CREATE", Json.Parse("""{"id":"1","channel_id":"2","content":"hi"}"""), 42);

        (string name, string data, long? seq) = Assert.Single(raw);
        Assert.Equal("MESSAGE_CREATE", name);
        Assert.Contains("\"content\":\"hi\"", data);
        Assert.Equal(42, seq);
        Assert.False(typed);
    }

    [Fact]
    public void The_shards_guild_list_is_still_kept()
    {
        _gateway.HandleDispatch("GUILD_CREATE", Json.Parse("""{"id":"7","name":"a"}"""));
        _gateway.HandleDispatch("GUILD_CREATE", Json.Parse("""{"id":"8","name":"b"}"""));
        _gateway.HandleDispatch("GUILD_DELETE", Json.Parse("""{"id":"8"}"""));
        _gateway.HandleDispatch("GUILD_DELETE", Json.Parse("""{"id":"7","unavailable":true}"""));

        Assert.Equal(new ulong[] { 7 }, _gateway.GetGuildIds());
    }

    [Fact]
    public async Task Login_resume_and_heartbeat_can_not_be_sent_raw_and_a_closed_connection_throws()
    {
        byte[] data = Encoding.UTF8.GetBytes("""{"status":"online"}""");

        await Assert.ThrowsAsync<ArgumentException>(() => _gateway.SendRawAsync(2, data));
        await Assert.ThrowsAsync<ArgumentException>(() => _gateway.SendRawAsync(6, data));
        await Assert.ThrowsAsync<ArgumentException>(() => _gateway.SendRawAsync(1, data));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _gateway.SendRawAsync(3, data));
    }
}

[Collection(nameof(StaticEventsCollection))] // one test subscribes to the static DiscordEvents.Error
public class RawModeBotTests
{
    private static object? Field(object owner, string name)
        => (owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(owner.GetType().Name, name)).GetValue(owner);

    /// <summary>Where raw mode lands in a bot: the bot's flag, its cache, and the gateway or shard manager it made.</summary>
    private static (bool Bot, bool CacheOff, bool Connections) RawModeOf(DiscordBot bot)
    {
        bool connections = Field(bot, "_gateway") is GatewayClient gateway
            ? gateway.RawMode
            : (bool)Field(Field(bot, "_shardManager") ?? throw new InvalidOperationException("The bot has neither a gateway nor a shard manager."), "_rawMode")!;
        return ((bool)Field(bot, "_rawMode")!, ((EntityCache)Field(bot, "_cache")!).Disabled, connections);
    }

    [Fact]
    public void A_disabled_cache_stores_nothing()
    {
        EntityCache cache = new() { Disabled = true };

        cache.UpsertGuild(new DiscordGuild { Id = 1, Name = "a" });
        cache.UpsertUser(new DiscordUser { Id = 2, Username = "u" });

        Assert.Empty(cache.SnapshotGuilds());
        Assert.False(cache.TryGetUser(2, out _));
    }

    [Fact]
    public void Raw_mode_builds_from_the_builder_and_from_options()
    {
        using DiscordBot built = DiscordBot.NewBuilder().WithToken("x").WithShards(2).WithRawMode().Build();
        using DiscordBot fromOptions = DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", RawMode = true });
        using DiscordBot normalSharded = DiscordBot.NewBuilder().WithToken("x").WithShards(2).Build();
        using DiscordBot normal = DiscordBot.FromOptions(new DiscordBotOptions { Token = "x" });

        Assert.Empty(built.Shards);
        Assert.Single(fromOptions.Shards);
        // Raw mode reaches the bot, its cache and the connections it makes: the shard manager from the builder, the
        // single gateway from options. Bots without it, built the same ways, have none of it.
        Assert.Equal((true, true, true), RawModeOf(built));
        Assert.Equal((true, true, true), RawModeOf(fromOptions));
        Assert.Equal((false, false, false), RawModeOf(normalSharded));
        Assert.Equal((false, false, false), RawModeOf(normal));
    }

    [Fact]
    public async Task Raw_sends_to_a_shard_this_process_does_not_run_throw()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithRawMode().Build();

        // Refused for that reason: not because the one connection it has (shard 0) isn't running
        InvalidOperationException send = await Assert.ThrowsAsync<InvalidOperationException>(() => bot.SendRawToShardAsync(1, 3, "{}"u8.ToArray()));
        Assert.Equal("This process doesn't run shard 1.", send.Message);

        InvalidOperationException presence = await Assert.ThrowsAsync<InvalidOperationException>(() => bot.SetShardPresenceAsync(1, "online"));
        Assert.Equal("This process doesn't run shard 1.", presence.Message);
    }

    [Fact]
    public void A_raw_event_handler_that_throws_does_not_stop_the_others()
    {
        int second = 0;
        Exception? reported = null;
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        bot.RawEventReceived += (_, _) => throw new InvalidOperationException("boom");
        bot.RawEventReceived += (_, _) => second++;
        EventHandler<Exception> onError = (_, ex) => reported = ex;
        DiscordEvents.Error += onError;
        try
        {
            bot.RaiseOwnerEvent(bot.RawEventReceivedHandlers, new RawGatewayEvent { Name = "X", Data = Json.Parse("{}"), ShardId = 0 });
        }
        finally
        {
            DiscordEvents.Error -= onError;
        }

        Assert.Equal(1, second);
        Assert.Equal("boom", reported?.Message);
    }
}

public class RawRestTests
{
    [Fact]
    public async Task An_error_status_is_returned_with_its_body()
    {
        using RestFixture fixture = new();
        fixture.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Unknown Channel","code":10003}""", Encoding.UTF8, "application/json") };

        RawRestResponse reply = await fixture.Rest.SendRawAsync(HttpMethod.Post, "/channels/1/messages", Encoding.UTF8.GetBytes("""{"content":"hi"}"""), null, CancellationToken.None);

        Assert.Equal(404, reply.StatusCode);
        Assert.Equal("application/json", reply.ContentType);
        Assert.Contains("10003", Encoding.UTF8.GetString(reply.Body));
        Assert.Equal("""{"content":"hi"}""", fixture.Handler.LastBody);
    }

    [Theory]
    [InlineData("channels/1")]
    [InlineData("")]
    [InlineData("/x/https://evil.example")]
    [InlineData("/x\\y")]
    public async Task A_route_that_is_not_a_path_is_refused(string route)
    {
        using RestFixture fixture = new();

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Rest.SendRawAsync(HttpMethod.Get, route, default, null, CancellationToken.None));
    }
}

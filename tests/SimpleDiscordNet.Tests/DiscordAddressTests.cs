using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Sharding;
using Xunit;

namespace SimpleDiscordNet.Tests;

public class DiscordAddressTests
{
    [Fact]
    public void Without_settings_the_addresses_are_discords()
    {
        DiscordAddresses addresses = DiscordAddresses.Resolve(null, null);

        Assert.Equal("https://discord.com/api/v10", addresses.Rest);
        Assert.Equal("wss://gateway.discord.gg/?v=10&encoding=json", addresses.Gateway.ToString());
        Assert.False(addresses.CustomGateway);
        Assert.True(addresses.UseProxy);
    }

    [Fact]
    public void Custom_addresses_keep_their_path_and_lose_a_trailing_slash()
    {
        DiscordAddresses addresses = DiscordAddresses.Resolve("https://proxy.example/discord/api/v10/", "wss://proxy.example/gw/");

        Assert.Equal("https://proxy.example/discord/api/v10", addresses.Rest);
        Assert.Equal("wss://proxy.example/gw/?v=10&encoding=json", addresses.Gateway.ToString());
        Assert.True(addresses.CustomGateway);
    }

    [Theory]
    [InlineData("http://proxy.example/api/v10", null)]
    [InlineData("http://localhost:5000/api/v10", null)]
    [InlineData(null, "ws://proxy.example/gw")]
    [InlineData(null, "ws://127.0.0.1:5000/gw")]
    public void Plain_http_and_ws_are_allowed_to_any_host(string? rest, string? gateway)
    {
        DiscordAddresses addresses = DiscordAddresses.Resolve(rest, gateway);

        if (rest is not null) Assert.Equal(rest, addresses.Rest);
        if (gateway is not null) Assert.Equal(gateway + "/?v=10&encoding=json", addresses.Gateway.ToString());
    }

    [Theory]
    [InlineData("wss://proxy.example/api", null)]
    [InlineData(null, "https://proxy.example/gw")]
    [InlineData("proxy.example/api/v10", null)]
    [InlineData("https://proxy.example/api/v10?x=1", null)]
    [InlineData(null, "wss://proxy.example/gw#top")]
    [InlineData("https://user:pass@proxy.example/api/v10", null)]
    public void Wrong_schemes_and_malformed_addresses_are_refused(string? rest, string? gateway)
    {
        Assert.Throws<ArgumentException>(() => DiscordAddresses.Resolve(rest, gateway));
    }

    [Fact]
    public void Building_a_bot_checks_the_addresses()
    {
        Assert.Throws<ArgumentException>(() => DiscordBot.NewBuilder().WithToken("x").WithApiBaseUrl("ftp://proxy.example/api/v10").Build());
        Assert.Throws<ArgumentException>(() => DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", GatewayUrl = "https://proxy.example/gw" }));
        using DiscordBot plain = DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", ApiBaseUrl = "http://proxy.example/api/v10", GatewayUrl = "ws://proxy.example/gw", UseProxy = false });
    }

    [Fact]
    public void The_proxy_setting_travels_with_the_addresses()
    {
        Assert.False(DiscordAddresses.Resolve(null, null, useProxy: false).UseProxy);
        Assert.False(DiscordAddresses.Resolve("https://proxy.example/api/v10", null, useProxy: false).UseProxy);
        Assert.True(DiscordAddresses.Resolve(null, "wss://proxy.example/gw").UseProxy);
    }

    [Fact]
    public async Task Rest_calls_go_to_the_custom_address()
    {
        StubHandler handler = new() { Respond = _ => new HttpResponseMessage(HttpStatusCode.NoContent) };
        using RestClient rest = new(new HttpClient(handler), "t", Json.Options, new Logging.NativeLogger(), new RateLimiter(), "https://proxy.example/discord/api/v10");

        await rest.DeleteMessageAsync("1", "2", CancellationToken.None);

        Assert.Equal("https://proxy.example/discord/api/v10/channels/1/messages/2", handler.Requests[^1].RequestUri!.ToString());
    }
}

/// <summary>
/// With a gateway address set (a proxy), reconnects must not follow Discord's resume_gateway_url.
/// </summary>
public class CustomGatewayResumeTests : IDisposable
{
    private readonly FakeGateway _server = new();
    private readonly GatewayClient _gateway;

    public CustomGatewayResumeTests()
    {
        _gateway = new GatewayClient("token", DiscordIntents.Guilds, Json.Options, gatewayUri: _server.Uri, followResumeUrl: false, useProxy: false);
    }

    public void Dispose()
    {
        _gateway.Dispose();
        _server.Dispose();
    }

    [Fact]
    public async Task A_resume_goes_back_to_the_custom_address()
    {
        await _gateway.ConnectAsync(CancellationToken.None);
        FakeConnection first = await _server.NextConnectionAsync();
        await first.HelloAsync(60000);
        await first.ReceiveOpAsync(2);
        await first.ReadyAsync("session-1", _server.ResumeUrl, seq: 7);
        await first.SendAsync("""{"op":7,"d":null,"s":null,"t":null}""");

        WebSocketCloseStatus? close = await first.ReceiveCloseAsync();
        FakeConnection second = await _server.NextConnectionAsync();
        await second.HelloAsync();
        JsonElement resume = await second.ReceiveOpAsync(6);

        Assert.Equal((WebSocketCloseStatus)4000, close);
        Assert.Equal("/", second.Path);
        Assert.Equal("session-1", resume.GetProperty("d").GetProperty("session_id").GetString());
    }
}

public class SessionStartTrackerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Fresh_logins_count_down_and_a_warning_comes_once()
    {
        SessionStartTracker tracker = new();
        List<SessionStartLimit> warnings = [];
        tracker.Low += warnings.Add;
        tracker.Update(new SessionStartLimitResponse { Total = 100, Remaining = 7, ResetAfter = 60_000, MaxConcurrency = 1 }, Now);

        tracker.RecordLogin(Now);
        tracker.RecordLogin(Now);
        tracker.RecordLogin(Now);

        Assert.Equal(4, tracker.Snapshot(Now)!.Remaining);
        SessionStartLimit warning = Assert.Single(warnings);
        Assert.Equal(5, warning.Remaining);
    }

    [Fact]
    public void After_the_reset_the_count_is_full_and_logins_are_not_counted_against_the_old_period()
    {
        SessionStartTracker tracker = new();
        tracker.Update(new SessionStartLimitResponse { Total = 1000, Remaining = 10, ResetAfter = 1_000, MaxConcurrency = 16 }, Now);

        tracker.RecordLogin(Now.AddSeconds(2));
        SessionStartLimit after = tracker.Snapshot(Now.AddSeconds(2))!;

        Assert.Equal(1000, after.Remaining);
        Assert.Equal(16, after.MaxConcurrency);
        Assert.Equal(Now.AddSeconds(1), after.ResetsAt);
    }

    [Fact]
    public void Nothing_is_known_before_the_first_read()
    {
        SessionStartTracker tracker = new();
        tracker.RecordLogin(Now);

        Assert.Null(tracker.Snapshot(Now));
    }
}

public class AllShardsTests
{
    [Fact]
    public async Task Resharding_needs_a_bot_built_with_WithShards_and_started()
    {
        using DiscordBot single = DiscordBot.NewBuilder().WithToken("x").Build();
        using DiscordBot all = DiscordBot.NewBuilder().WithToken("x").WithShards().Build();

        await Assert.ThrowsAsync<InvalidOperationException>(() => single.RestartWithShardCountAsync(2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => all.RestartWithShardCountAsync(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.NewBuilder().WithShards(0));
    }

    [Fact]
    public async Task A_started_bot_restarts_every_shard_with_the_new_count_and_checks_the_logins_left_first()
    {
        using FakeGateway server = new();
        using RestFixture rest = new();
        int remaining = 1000;
        rest.Handler.Respond = request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/gateway/bot", StringComparison.Ordinal)
                ? $$$"""{"url":"wss://gateway.discord.gg","shards":2,"session_start_limit":{"total":1000,"remaining":{{{Volatile.Read(ref remaining)}}},"reset_after":60000,"max_concurrency":16}}"""
                : "[]"),
        };
        DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false).Build();
        CoreReflection.UseStubRest(bot, rest);
        ShardManager manager = (ShardManager)CoreReflection.Field(bot, "_shardManager")!;
        int GatewayBotReads() => rest.Handler.Requests.ToArray().Count(r => r.RequestUri!.AbsolutePath.EndsWith("/gateway/bot", StringComparison.Ordinal));
        try
        {
            await bot.StartAsync(); // Discord recommends 2
            FakeConnection[] before = [await server.NextConnectionAsync(), await server.NextConnectionAsync()];
            Assert.Equal(2, manager.ShardCount);
            int readsAtStart = GatewayBotReads();

            // Too few logins left: refused before anything stops
            Volatile.Write(ref remaining, 2);
            InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => bot.RestartWithShardCountAsync(3));
            Assert.Contains("only 2 are left", refused.Message, StringComparison.Ordinal);
            Assert.Equal(2, manager.ShardCount);
            Assert.Equal([2, 2], new[] { manager.GetShard(0)!.Total, manager.GetShard(1)!.Total });

            Volatile.Write(ref remaining, 1000);
            await bot.RestartWithShardCountAsync(3);

            // The old connections were closed (or dropped), and three new ones opened for the new count
            foreach (FakeConnection old in before)
            {
                try
                {
                    await old.ReceiveCloseAsync();
                }
                catch (WebSocketException)
                {
                    // Dropped rather than closed: gone either way
                }
            }
            FakeConnection[] after = [await server.NextConnectionAsync(), await server.NextConnectionAsync(), await server.NextConnectionAsync()];
            Assert.Equal(3, after.Length);
            Assert.Equal(3, manager.ShardCount);
            Assert.All(Enumerable.Range(0, 3), id => Assert.Equal(3, manager.GetShard(id)!.Total));
            Assert.Equal(3, bot.Shards.Count);
            Assert.Equal(readsAtStart + 2, GatewayBotReads()); // read again for each restart, the refused one too
        }
        finally
        {
            await bot.StopAsync();
        }
    }

    [Fact]
    public void A_bot_with_all_shards_runs_none_before_it_starts()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithShards(4).Build();

        Assert.Empty(bot.Shards);
        Assert.Null(bot.GetShardForGuild(123UL << 22));
        Assert.Null(bot.SessionStarts);
    }

    [Fact]
    public void An_unsharded_bot_maps_every_guild_to_shard_0()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();

        Assert.Equal(0, bot.GetShardForGuild(987654321UL << 22)!.Id);
    }
}

public class IdentifyCountTests : IDisposable
{
    private readonly FakeGateway _server = new();
    private readonly GatewayClient _gateway;
    private int _identifies;

    public IdentifyCountTests()
    {
        _gateway = new GatewayClient("token", DiscordIntents.Guilds, Json.Options, gatewayUri: _server.Uri, useProxy: false);
        _gateway.Identifying += () => Interlocked.Increment(ref _identifies);
    }

    public void Dispose()
    {
        _gateway.Dispose();
        _server.Dispose();
    }

    [Fact]
    public async Task A_fresh_login_is_counted_and_a_resume_is_not()
    {
        await _gateway.ConnectAsync(CancellationToken.None);
        FakeConnection first = await _server.NextConnectionAsync();
        await first.HelloAsync(60000);
        await first.ReceiveOpAsync(2);
        await first.ReadyAsync("session-1", _server.ResumeUrl, seq: 7);
        await first.SendAsync("""{"op":7,"d":null,"s":null,"t":null}""");
        await first.ReceiveCloseAsync();
        FakeConnection second = await _server.NextConnectionAsync();
        await second.HelloAsync();
        await second.ReceiveOpAsync(6);

        // A later mark, so a resume counted wrongly has landed before the check: the receive loop handles this
        // dispatch only after the resume's own handling ended, and a heartbeat carrying its number comes after that
        await second.SendAsync("""{"op":0,"s":42,"t":"RESUMED","d":{}}""");
        await second.SendAsync("""{"op":1,"d":null}""");
        while ((await second.ReceiveOpAsync(1)).GetProperty("d") is not { ValueKind: JsonValueKind.Number } seq || seq.GetInt64() != 42) { }

        Assert.Equal(1, Volatile.Read(ref _identifies));
    }
}

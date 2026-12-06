using System.Diagnostics;
using SimpleDiscordNet.Statistics;
using Xunit;

namespace SimpleDiscordNet.Tests;

public class StatisticsCollectorTests
{
    private readonly Dictionary<ulong, ulong> _channels = new() { [40] = 7 };
    private readonly StatisticsCollector _stats;

    public StatisticsCollectorTests() => _stats = new StatisticsCollector(id => _channels.TryGetValue(id, out ulong g) ? g : null, rawMode: false);

    // A snowflake made now, so the event delay is about 0
    private static ulong NowId() => AgoId(TimeSpan.Zero);

    // A snowflake made this long ago, so the event delay is at least that
    private static ulong AgoId(TimeSpan ago) => (ulong)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - (long)ago.TotalMilliseconds - 1420070400000) << 22;

    [Fact]
    public void Events_are_counted_for_their_server_and_rates_come_from_the_loop()
    {
        // Made 2 seconds ago: the delay is at least 2000 ms, so a delay that was never recorded (0) fails
        _stats.OnDispatch("MESSAGE_CREATE", Json.Parse($$"""{"id":"{{AgoId(TimeSpan.FromSeconds(2))}}","guild_id":"7","channel_id":"40"}"""));
        _stats.OnDispatch("GUILD_UPDATE", Json.Parse("""{"id":"7","name":"x"}"""));
        _stats.OnDispatch("TYPING_START", Json.Parse("""{"channel_id":"1"}"""));

        _stats.Tick(1.0, []);
        ServerStatistics server = _stats.GetServer(7, 0, 0)!;

        Assert.Equal(2, server.Events);
        Assert.Equal(2, server.EventsPerSecond);
        Assert.InRange(server.EventDelayMs, 2000, 600_000);
        Assert.Equal(1, _stats.ServerCount);
    }

    [Fact]
    public void Leaving_a_server_forgets_it_but_an_outage_does_not()
    {
        _stats.OnDispatch("GUILD_CREATE", Json.Parse("""{"id":"7"}"""));
        _stats.OnDispatch("GUILD_DELETE", Json.Parse("""{"id":"7","unavailable":true}"""));
        Assert.NotNull(_stats.GetServer(7, 0, 0));

        _stats.OnDispatch("GUILD_DELETE", Json.Parse("""{"id":"7"}"""));
        Assert.Null(_stats.GetServer(7, 0, 0));
    }

    [Fact]
    public void Rest_calls_count_for_the_server_in_the_route_or_of_the_channel()
    {
        long start = Stopwatch.GetTimestamp();
        _stats.Completed("/guilds/7/members/1", 200, start);
        _stats.Completed("/channels/40/messages", 404, start);
        _stats.Completed("/channels/99/messages", 200, start);
        _stats.RateLimited("/guilds/7/roles", shared: false);

        ServerStatistics server = _stats.GetServer(7, 0, 0)!;
        Assert.Equal(2, server.RestCalls);
        Assert.Equal(1, server.RestErrors);
        Assert.Equal(1, server.Rest429s);
        Assert.Equal(3, _stats.RestCalls);
        Assert.Equal(1, _stats.InvalidRequestsLast10Minutes);
    }

    [Fact]
    public async Task A_handlers_calls_count_for_its_server()
    {
        await Task.Run(() =>
        {
            StatisticsCollector.CurrentGuild.Value = 8;
            _stats.Completed("/webhooks/1/token", 200, Stopwatch.GetTimestamp());
        });
        _stats.Completed("/webhooks/1/token", 200, Stopwatch.GetTimestamp());

        Assert.Equal(1, _stats.GetServer(8, 0, 0)!.RestCalls);
    }

    [Fact]
    public void The_first_reply_to_an_interaction_records_the_reply_time()
    {
        // The reply time is read from the collector's clock, so the test moves a clock by hand
        GatewayTestClock clock = new();
        StatisticsCollector stats = new(_ => null, rawMode: false, clock);
        ulong id = NowId();
        stats.OnDispatch("INTERACTION_CREATE", Json.Parse($$"""{"id":"{{id}}","guild_id":"7","type":2}"""));

        clock.Advance(TimeSpan.FromMilliseconds(1500));
        stats.Completed($"/interactions/{id}/token/callback", 204, Stopwatch.GetTimestamp());
        clock.Advance(TimeSpan.FromMilliseconds(500));
        stats.Completed($"/interactions/{id}/token/callback", 400, Stopwatch.GetTimestamp());
        stats.Tick(1.0, []);

        ServerStatistics server = stats.GetServer(7, 0, 0)!;
        Assert.Equal(1, server.InteractionsAnswered);
        Assert.Equal(1500, server.InteractionReplyMs); // the first reply's time; the second one isn't counted
        Assert.Equal(0, server.MissedInteractions);
    }

    [Fact]
    public void A_warning_is_raised_once_a_minute_per_server_and_kind()
    {
        GatewayTestClock clock = new();
        StatisticsCollector stats = new(_ => null, rawMode: false, clock);
        List<StatisticsWarning> warnings = [];
        stats.Warning += warnings.Add;

        stats.RateLimited("/guilds/7/roles", shared: false);
        stats.RateLimited("/guilds/7/roles", shared: false);
        stats.RateLimited("/guilds/8/roles", shared: false);
        stats.Tick(1.0, []);

        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.Equal(StatisticsWarningKind.RestRateLimited, w.Kind));
        Assert.Equal(new[] { 7UL, 8UL }, warnings.Select(w => w.GuildId!.Value).Order());

        // Within the minute: the same server and kind is held back
        clock.Advance(TimeSpan.FromSeconds(59));
        stats.RateLimited("/guilds/7/roles", shared: false);
        stats.Tick(1.0, []);
        Assert.Equal(2, warnings.Count);

        // Once the minute has passed it is raised again
        clock.Advance(TimeSpan.FromSeconds(2));
        stats.RateLimited("/guilds/7/roles", shared: false);
        stats.Tick(1.0, []);
        Assert.Equal(3, warnings.Count);
        Assert.Equal(7UL, warnings[2].GuildId);
    }

    [Fact]
    public void A_warning_handler_that_throws_does_not_stop_the_next()
    {
        int reached = 0;
        _stats.Warning += _ => throw new InvalidOperationException("boom");
        _stats.Warning += _ => reached++;

        _stats.RateLimited("/guilds/7/roles", shared: false);
        _stats.Tick(1.0, []);

        Assert.Equal(1, reached);
    }
}

public class BotStatisticsTests
{
    [Fact]
    public void An_unstarted_bot_reports_its_single_shard_and_no_servers()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();

        BotStatistics stats = bot.GetStatistics();

        ShardStatistics shard = Assert.Single(stats.Shards);
        Assert.Equal(0, shard.Id);
        Assert.Equal(110, shard.GatewaySendLimit);
        Assert.Equal(0, stats.ServerCount);
        Assert.Null(bot.GetServerStatistics(7));
        Assert.Empty(bot.GetAllServerStatistics());
    }
}

public class ServerIndexTests
{
    private readonly ServerIndex _index = new();
    private static int Shard(ulong id) => (int)(id % 3);

    [Fact]
    public void Servers_are_kept_from_events_and_found_by_name_as_a_list()
    {
        _index.OnDispatch("GUILD_CREATE", Json.Parse("""{"id":"10","name":"Gaming"}"""));
        _index.OnDispatch("GUILD_CREATE", Json.Parse("""{"id":"11","name":"gaming"}"""));
        _index.OnDispatch("GUILD_UPDATE", Json.Parse("""{"id":"12","name":"Other"}"""));
        _index.OnDispatch("GUILD_UPDATE", Json.Parse("""{"id":"12","name":"Renamed"}"""));

        Assert.Equal(2, _index.FindByName("GAMING", ignoreCase: true, Shard).Count);
        Assert.Single(_index.FindByName("Gaming", ignoreCase: false, Shard));
        Assert.Equal(new IndexedServer(12, "Renamed", 0, null), _index.Get(12, Shard));
        Assert.Empty(_index.FindByName("Other", true, Shard));
    }

    [Fact]
    public void Labels_are_unique_and_go_when_the_bot_leaves_but_not_in_an_outage()
    {
        _index.OnDispatch("GUILD_CREATE", Json.Parse("""{"id":"10","name":"a"}"""));
        _index.SetLabel(10, "client-1");
        _index.SetLabel(20, "client-2"); // before Discord sends the server

        Assert.Throws<InvalidOperationException>(() => _index.SetLabel(20, "client-1"));
        Assert.Equal(10UL, _index.FindByLabel("client-1", Shard)!.GuildId);
        Assert.Equal(20UL, _index.FindByLabel("client-2", Shard)!.GuildId);

        _index.SetLabel(10, "client-9");
        Assert.Null(_index.FindByLabel("client-1", Shard));

        _index.OnDispatch("GUILD_DELETE", Json.Parse("""{"id":"10","unavailable":true}"""));
        Assert.NotNull(_index.FindByLabel("client-9", Shard));
        _index.OnDispatch("GUILD_DELETE", Json.Parse("""{"id":"10"}"""));
        Assert.Null(_index.FindByLabel("client-9", Shard));
        Assert.Null(_index.Get(10, Shard));
        Assert.Throws<ArgumentException>(() => _index.SetLabel(20, " "));
    }
}

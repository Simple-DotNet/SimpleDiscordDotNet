using System.Runtime.CompilerServices;
using System.Text;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Round-6 fixes in the entity cache and the bot's constructor.</summary>
public sealed class Stage6CoreFixTests : IDisposable
{
    private const int GuildTextType = 0;
    private const int PublicThreadType = 11;
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private static DiscordChannel Channel(ulong id, int type = GuildTextType) => new() { Id = id, Type = type };

    // ---- D-1: a channel list read from REST doesn't drop the server's cached threads ----

    [Fact]
    public void Setting_the_channels_of_a_server_keeps_its_cached_threads()
    {
        EntityCache cache = new();
        cache.UpsertGuild(new DiscordGuild { Id = 1, Name = "g" }); // a server's channels are kept only once the server is cached
        cache.SetChannels(1, [Channel(10), Channel(11)]);
        cache.UpsertChannel(1, Channel(20, PublicThreadType));
        cache.UpsertChannel(1, Channel(21, 10));
        cache.UpsertChannel(1, Channel(22, 12));

        // Discord's "Get Guild Channels" doesn't include threads: its list holds the channels only, and one channel is gone
        cache.SetChannels(1, [Channel(10), Channel(12)]);

        Assert.Equal([10UL, 12UL, 20UL, 21UL, 22UL], cache.GetLiveChannels(1)!.ToArray().Select(c => c.Id).OrderBy(id => id));
        Assert.True(cache.TryGetChannel(20, out _));
        Assert.True(cache.TryGetChannel(12, out _));
        Assert.False(cache.TryGetChannel(11, out _)); // a channel that isn't in the list any more is still dropped
    }

    [Fact]
    public void A_thread_in_the_new_list_replaces_the_cached_one_and_is_not_kept_twice()
    {
        EntityCache cache = new();
        cache.UpsertGuild(new DiscordGuild { Id = 1, Name = "g" }); // a server's channels are kept only once the server is cached
        DiscordChannel old = Channel(20, PublicThreadType);
        cache.UpsertChannel(1, old);
        DiscordChannel fresh = Channel(20, PublicThreadType);

        cache.SetChannels(1, [Channel(10), fresh]);

        DiscordChannel[] cached = cache.GetLiveChannels(1)!.ToArray();
        Assert.Equal(2, cached.Length);
        Assert.Same(fresh, cached.Single(c => c.Id == 20));
        Assert.True(cache.TryGetChannel(20, out DiscordChannel found));
        Assert.Same(fresh, found);
    }

    [Fact]
    public void The_servers_own_live_list_can_be_set_again_with_its_threads_and_nothing_doubles()
    {
        EntityCache cache = new();
        cache.UpsertGuild(new DiscordGuild { Id = 1, Name = "g" }); // a server's channels are kept only once the server is cached
        cache.SetChannels(1, [Channel(10)]);
        cache.UpsertChannel(1, Channel(20, PublicThreadType));

        cache.SetChannels(1, cache.GetLiveChannels(1)!);

        Assert.Equal([10UL, 20UL], cache.GetLiveChannels(1)!.ToArray().Select(c => c.Id).OrderBy(id => id));
    }

    [Fact]
    public void A_caller_that_stores_the_threads_itself_can_ask_for_the_old_ones_to_go()
    {
        EntityCache cache = new();
        cache.UpsertGuild(new DiscordGuild { Id = 1, Name = "g" }); // a server's channels are kept only once the server is cached
        cache.SetChannels(1, [Channel(10)]);
        cache.UpsertChannel(1, Channel(20, PublicThreadType));

        cache.SetChannels(1, [Channel(10)], keepThreads: false);

        Assert.Equal([10UL], cache.GetLiveChannels(1)!.ToArray().Select(c => c.Id));
        Assert.False(cache.TryGetChannel(20, out _));
    }

    [Fact]
    public async Task A_guild_channels_fetch_that_skips_the_cache_keeps_the_cached_threads()
    {
        using DiscordBot bot = Bot();
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(new DiscordGuild { Id = 1, Name = "g" });
        cache.UpsertChannel(1, Channel(20, PublicThreadType));
        _rest.Handler.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""[{"id":"10","guild_id":"1","type":0,"name":"general"}]""", Encoding.UTF8, "application/json"),
        };

        IEnumerable<DiscordChannel> fetched = await bot.GetGuildChannelsAsync(1UL, useCache: false);

        Assert.Equal([10UL], fetched.Select(c => c.Id));
        Assert.Equal([10UL, 20UL], cache.GetLiveChannels(1)!.ToArray().Select(c => c.Id).OrderBy(id => id));
        Assert.True(cache.TryGetChannel(20, out _));
    }

    [Fact]
    public void A_GUILD_CREATE_stores_the_threads_it_carries_and_forgets_the_ones_that_ended_while_the_bot_was_away()
    {
        using DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithAutoLoadFullGuildData(false));
        EntityCache cache = bot.CacheForTests;
        DiscordGuild guild = new() { Id = 1, Name = "g" };

        bot.OnGuildCreate(null, new GuildCreateEvent { Guild = guild, Channels = [Channel(10)], Threads = [Channel(20, PublicThreadType)] });
        Assert.Equal([10UL, 20UL], cache.GetLiveChannels(1)!.ToArray().Select(c => c.Id).OrderBy(id => id));

        // The bot reconnects: thread 20 ended meanwhile, thread 21 is new
        bot.OnGuildCreate(null, new GuildCreateEvent { Guild = guild, Channels = [Channel(10)], Threads = [Channel(21, PublicThreadType)] });

        Assert.Equal([10UL, 21UL], cache.GetLiveChannels(1)!.ToArray().Select(c => c.Id).OrderBy(id => id));
        Assert.False(cache.TryGetChannel(20, out _));
    }

    private DiscordBot Bot(DiscordBot.Builder? builder = null)
    {
        DiscordBot bot = (builder ?? DiscordBot.NewBuilder().WithToken("x")).Build();
        CoreReflection.UseStubRest(bot, _rest);
        return bot;
    }

    // ---- D-2: a bot whose constructor throws leaves nothing running ----

    /// <summary>A clock nothing else holds: it stays reachable only through what the bot made with it.</summary>
    private sealed class MarkerClock : TimeProvider;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference BuildAFailingBot()
    {
        MarkerClock clock = new();
        // The worker's listen address passes the builder's checks, and the worker refuses it when the bot is constructed
        DiscordBot.Builder builder = DiscordBot.NewBuilder().WithToken("x").WithTimeProvider(clock)
            .WithDistributedWorker("http://127.0.0.1:1/", "this is not an address", "worker-1");
        // The worker's constructor refuses the address (after the bot made its rate limiter), not something else in Build
        ArgumentException refused = Assert.Throws<ArgumentException>(() => builder.Build());
        Assert.Equal("workerUrl", refused.ParamName);
        return new WeakReference(clock);
    }

    [Fact]
    public async Task A_bot_whose_constructor_throws_disposes_its_rate_limiter()
    {
        // Only the rate limiter is observed here: the HttpClient's connection pool has no seam a test can see
        WeakReference clock = BuildAFailingBot();

        // The rate limiter's timers keep it, and the clock it holds, alive for as long as they run
        bool collected = false;
        for (int attempt = 0; attempt < 50 && !collected; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            collected = !clock.IsAlive;
            if (!collected) await Task.Delay(20);
        }

        Assert.True(collected, "The constructor's rate limiter is still running after it threw.");
    }
}

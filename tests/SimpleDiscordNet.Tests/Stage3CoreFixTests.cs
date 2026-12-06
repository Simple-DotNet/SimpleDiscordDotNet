using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Context;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Statistics;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>REST client fixes of the third round: raw routes, the last 429 of a retry, pins with no cursor.</summary>
public sealed class Stage3RestFixTests : IDisposable
{
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    // ---- R-1: "." and ".." segments, also percent-encoded, are refused; "://" in the query is not ----

    [Theory]
    [InlineData("/channels/1/../webhooks/2/token")]
    [InlineData("/channels/1/./messages")]
    [InlineData("/channels/1/%2e%2e/webhooks/2/token")]
    [InlineData("/channels/1/%2E./webhooks/2/token")]
    [InlineData("/channels/1/.%2E/webhooks/2/token")]
    [InlineData("/channels/1/%2e")]
    [InlineData("/channels/1/..")]
    [InlineData("/channels/1/..?limit=1")]
    public async Task A_raw_route_with_a_dot_segment_is_refused_and_nothing_is_sent(string route)
    {
        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(
            () => _rest.Rest.SendRawAsync(HttpMethod.Get, route, ReadOnlyMemory<byte>.Empty, null, CancellationToken.None));

        Assert.Equal("route", refused.ParamName);
        Assert.Empty(_rest.Handler.Requests);
    }

    [Theory]
    [InlineData("/channels/1/messages?around=http://example.com/x")]
    [InlineData("/channels/1/messages.json")]
    [InlineData("/channels/1/...")]
    public async Task A_raw_route_with_an_address_in_its_query_or_dots_inside_a_segment_is_sent(string route)
    {
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };

        await _rest.Rest.SendRawAsync(HttpMethod.Get, route, ReadOnlyMemory<byte>.Empty, null, CancellationToken.None);

        Assert.Single(_rest.Handler.Requests);
    }

    [Fact]
    public async Task A_raw_route_with_an_address_in_its_path_is_refused_because_its_path_has_an_empty_segment()
    {
        // The "//" of "http://" is an empty segment: that is what refuses the route (there is no separate test for "://")
        await Assert.ThrowsAsync<ArgumentException>(
            () => _rest.Rest.SendRawAsync(HttpMethod.Get, "/channels/http://example.com/x", ReadOnlyMemory<byte>.Empty, null, CancellationToken.None));
        Assert.Empty(_rest.Handler.Requests);
    }

    // ---- The last 429 of a retry that ran out is counted, like the others ----

    private sealed class Observer : IRestObserver
    {
        public int RateLimitedCount;
        public readonly List<int> Completed = [];

        void IRestObserver.Completed(string route, int status, long startedAt)
        {
            lock (Completed) Completed.Add(status);
        }

        void IRestObserver.RateLimited(string route, bool shared) => Interlocked.Increment(ref RateLimitedCount);
    }

    [Fact]
    public async Task Every_429_of_a_retry_that_ran_out_is_counted_the_last_one_too()
    {
        using RateLimiter limiter = new();
        using HttpClient http = new(_rest.Handler, disposeHandler: false);
        using RestClient rest = new(http, "test-token", Json.Options, _rest.Logger, limiter);
        Observer observer = new();
        rest.Observer = observer;
        _rest.Handler.Respond = _ =>
        {
            HttpResponseMessage limited = new((HttpStatusCode)429) { Content = new StringContent("{}") };
            limited.Headers.Add("Retry-After", "0");
            limited.Headers.Add("X-RateLimit-Bucket", "hash");
            return limited;
        };

        await Assert.ThrowsAsync<RestRateLimitedException>(() => rest.GetAsync<DiscordUser>("/users/1", CancellationToken.None));

        // 1 call and 5 retries, each answered 429
        Assert.Equal(6, _rest.Handler.Requests.Count);
        Assert.Equal(6, limiter.GetTotal429Count());
        Assert.Equal(6, observer.RateLimitedCount);
        Assert.Equal([429], observer.Completed);
    }

    // ---- R-3: a pin without a time to go on from ends the reading ----

    [Fact]
    public async Task Pins_whose_last_entry_has_no_time_are_read_once_not_again_and_again()
    {
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"items":[{"pinned_at":"2026-01-01T00:00:00Z","message":null},null,{"pinned_at":null,"message":{"id":"10","channel_id":"1","author":{"id":"5","username":"sam"},"content":"a"}}],"has_more":true}""")
        };

        DiscordMessage[] pins = await _rest.Rest.GetPinnedMessagesAsync("1", CancellationToken.None);

        Assert.Equal(10UL, Assert.Single(pins).Id);
        Assert.Single(_rest.Handler.Requests);
    }

    [Fact]
    public async Task Pins_whose_reply_has_no_list_are_none()
    {
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"items":null,"has_more":true}""") };

        Assert.Empty(await _rest.Rest.GetPinnedMessagesAsync("1", CancellationToken.None));
        Assert.Single(_rest.Handler.Requests);
    }
}

/// <summary>Rate limiter fixes of the third round: the global limit's exemption, a new route's first call, eviction.</summary>
public sealed class Stage3RateLimitFixTests
{
    private static HttpResponseMessage Limited(double retryAfter, bool global)
    {
        HttpResponseMessage limited = new((HttpStatusCode)429);
        limited.Headers.Add("Retry-After", retryAfter.ToString(CultureInfo.InvariantCulture));
        limited.Headers.Add("X-RateLimit-Bucket", "hash");
        if (global) limited.Headers.Add("X-RateLimit-Global", "true");
        return limited;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until) await Task.Delay(10);
    }

    // ---- L16: only interaction replies skip the global limit, not every webhook ----

    [Theory]
    [InlineData("/interactions/1/token/callback", 9UL, true)]
    [InlineData("/webhooks/9/token", 9UL, true)]
    [InlineData("/webhooks/9/token/messages/@original", 9UL, true)]
    [InlineData("/webhooks/5/token", 9UL, false)]
    [InlineData("/webhooks/5/token", 0UL, true)] // the application isn't known yet: as before
    [InlineData("/channels/1/messages", 9UL, false)]
    public void Only_interaction_routes_are_interaction_routes(string route, ulong applicationId, bool expected)
        => Assert.Equal(expected, RestRoute.IsInteractionRoute(route, applicationId));

    [Fact]
    public async Task A_webhook_that_is_not_the_bots_own_waits_for_the_global_limit_and_an_interaction_reply_does_not()
    {
        using RateLimiter limiter = new() { ApplicationId = 9 };
        await limiter.Handle429Async(HttpMethod.Post, "/channels/1/messages", Limited(30, global: true), CancellationToken.None);

        using (RateLimitHandle reply = await limiter.AcquireAsync(HttpMethod.Post, "/webhooks/9/token", CancellationToken.None)) { }

        using CancellationTokenSource cancel = new();
        Task other = limiter.AcquireAsync(HttpMethod.Post, "/webhooks/5/token", cancel.Token).AsTask();
        await WaitUntilAsync(() => limiter.GlobalWaiting == 1);
        Assert.Equal(1, limiter.GlobalWaiting);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---- L17: a new route sends one call until a reply says what its limit is ----

    [Fact]
    public async Task A_second_call_to_a_new_route_waits_for_the_first_and_goes_once_it_ends()
    {
        using RateLimiter limiter = new();
        RateLimitHandle first = await limiter.AcquireAsync(HttpMethod.Post, "/channels/1/messages", CancellationToken.None);

        Task<RateLimitHandle> second = limiter.AcquireAsync(HttpMethod.Post, "/channels/1/messages", CancellationToken.None).AsTask();
        Assert.False(second.IsCompleted); // waits for the first, which nothing else can end

        first.Dispose(); // the first call ended without a reply: the second becomes the first
        using RateLimitHandle next = await second.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Calls_to_a_route_a_reply_reached_go_together()
    {
        using RateLimiter limiter = new();
        using (await limiter.AcquireAsync(HttpMethod.Post, "/channels/1/messages", CancellationToken.None))
        {
            HttpResponseMessage reply = new(HttpStatusCode.OK);
            reply.Headers.Add("X-RateLimit-Bucket", "hash");
            reply.Headers.Add("X-RateLimit-Limit", "5");
            reply.Headers.Add("X-RateLimit-Remaining", "4");
            reply.Headers.Add("X-RateLimit-Reset-After", "5");
            await limiter.UpdateFromResponseAsync(HttpMethod.Post, "/channels/1/messages", reply);
        }

        using RateLimitHandle a = await limiter.AcquireAsync(HttpMethod.Post, "/channels/1/messages", CancellationToken.None);
        ValueTask<RateLimitHandle> b = limiter.AcquireAsync(HttpMethod.Post, "/channels/1/messages", CancellationToken.None);
        Assert.True(b.IsCompleted);
        (await b).Dispose();
    }

    [Fact]
    public async Task A_cancelled_call_waiting_for_the_first_one_doesnt_hold_up_the_next()
    {
        using RateLimiter limiter = new();
        RateLimitHandle first = await limiter.AcquireAsync(HttpMethod.Post, "/channels/1/messages", CancellationToken.None);
        using CancellationTokenSource cancel = new();
        Task waiting = limiter.AcquireAsync(HttpMethod.Post, "/channels/1/messages", cancel.Token).AsTask();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        first.Dispose();

        using RateLimitHandle next = await limiter.AcquireAsync(HttpMethod.Post, "/channels/1/messages", CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_first_call_cancelled_while_it_waits_for_a_global_slot_lets_the_next_one_go()
    {
        ManualClock clock = new();
        using RateLimiter limiter = new(clock);
        limiter.SetGlobalLimitScale(0.02); // 1 call a second
        using (await limiter.AcquireAsync(HttpMethod.Get, "/guilds/1", CancellationToken.None)) { } // this second's one global slot

        // No reply has reached this route's bucket yet, so the first call to it is "the first one": the others wait for it
        using CancellationTokenSource cancelFirst = new();
        Task first = limiter.AcquireAsync(HttpMethod.Post, "/channels/1/messages", cancelFirst.Token).AsTask();
        Assert.Equal(1, limiter.GlobalWaiting); // the first call waits for the global slot
        Task<RateLimitHandle> next = limiter.AcquireAsync(HttpMethod.Post, "/channels/1/messages", CancellationToken.None).AsTask();
        Assert.False(next.IsCompleted);
        Assert.Equal(1, limiter.GlobalWaiting); // the next one waits for the first call, not yet for a global slot

        await cancelFirst.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(10)));

        // The next call took the first call's place and waits for the global slot in its turn
        await Cluster.WaitUntilAsync(() => limiter.GlobalWaiting == 1, TimeSpan.FromSeconds(10), () => $"{limiter.GlobalWaiting} waiting");
        clock.Advance(TimeSpan.FromSeconds(1));
        limiter.RunTimersForTests();
        using RateLimitHandle handle = await next.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_bucket_still_waiting_out_a_long_429_is_not_evicted()
    {
        ManualClock clock = new();
        using RateLimiter limiter = new(clock);
        await limiter.Handle429Async(HttpMethod.Post, "/channels/1/messages", Limited(3600, global: false), CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(11)); // unused for longer than the eviction age, but its limit still holds
        limiter.CleanupForTests();
        Assert.Contains(limiter.GetAllBuckets(), b => b.Total429s == 1);

        clock.Advance(TimeSpan.FromMinutes(50)); // the limit has ended: now it goes
        limiter.CleanupForTests();
        Assert.DoesNotContain(limiter.GetAllBuckets(), b => b.Total429s == 1);
    }
}

/// <summary>Traffic control fixes of the third round: events off the lock, reset against a check, finite settings.</summary>
public sealed class Stage3TrafficFixTests : IDisposable
{
    private readonly RateLimiter _limiter = new();
    private readonly ServerCounters _heavy = new();
    private readonly List<KeyValuePair<ulong, ServerCounters>> _servers;
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

    public Stage3TrafficFixTests()
    {
        _servers = [new(7, _heavy)];
        // 99 quiet servers that each made one call, so the fair share is 50 / 100 = 0.5 calls a second
        for (ulong id = 100; id < 199; id++)
        {
            ServerCounters quiet = new();
            Interlocked.Increment(ref quiet.RestCalls);
            quiet.Sample(1);
            _servers.Add(new(id, quiet));
        }
    }

    public void Dispose() => _limiter.Dispose();

    private void Second(TrafficControl traffic, int calls, int messages = 0)
    {
        Interlocked.Add(ref _heavy.RestCalls, calls);
        for (int i = 0; i < messages; i++) _heavy.CountMessage(1);
        _heavy.Sample(1);
        _now += TimeSpan.FromSeconds(1);
        traffic.Evaluate(_servers, 0, _now);
    }

    // ---- R-2: StageChanged runs off the slow-mode lock even when the work ends at once ----

    [Fact]
    public async Task StageChanged_for_slow_mode_work_that_ends_at_once_runs_outside_the_slow_mode_lock()
    {
        // No ReadSlowMode or WriteSlowMode: turning slow mode on changes nothing and ends without waiting
        TrafficControl traffic = new(_limiter, _ => 0, null)
        {
            HeavyServers = new HeavyServerSettings { SlowModeEnabled = true, SlowModeChannels = 2, SlowModeSeconds = 10, CalmPeriod = TimeSpan.FromSeconds(30) }
        };
        object slowModeWork = typeof(TrafficControl).GetField("_slowModeWork", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(traffic)!;
        TaskCompletionSource<bool> heldTheLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        traffic.StageChanged += (_, e) =>
        {
            if (e.To == ServerStage.SlowMode) heldTheLock.TrySetResult(Monitor.IsEntered(slowModeWork));
        };

        Second(traffic, 100);
        Second(traffic, 100);
        Second(traffic, 100, 60);

        Assert.False(await heldTheLock.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---- R-5: a reset made while a check works out the next stage isn't undone by it ----

    [Fact]
    public void A_reset_made_while_a_check_decides_wins_over_the_check()
    {
        TrafficControl traffic = new(_limiter, _ => 0, new HeavyServerSettings { CalmPeriod = TimeSpan.FromSeconds(30) });
        List<ServerStageChangedEvent> changes = [];
        traffic.StageChanged += (_, e) => { lock (changes) changes.Add(e); };
        Second(traffic, 100);
        Assert.Equal(ServerStage.Watched, traffic.GetStage(7));

        bool reset = false;
        traffic.Decided = guildId =>
        {
            if (guildId != 7 || reset) return;
            reset = true;
            traffic.ResetStage(7); // the program resets the server after the check read Watched and decided HeldBack
        };
        Second(traffic, 100);

        Assert.True(reset);
        Assert.Equal(ServerStage.Normal, traffic.GetStage(7));
        lock (changes)
        {
            Assert.Equal([ServerStage.Watched, ServerStage.Normal], changes.Select(c => c.To));
        }
    }

    [Fact]
    public void Resetting_a_server_that_is_already_Normal_raises_nothing()
    {
        TrafficControl traffic = new(_limiter, _ => 0, null);
        int raised = 0;
        traffic.StageChanged += (_, _) => Interlocked.Increment(ref raised);

        traffic.ResetStage(7);

        Assert.Equal(0, raised);
    }

    // ---- R-4 and S3928: NaN and infinity are refused, under the caller's parameter name ----

    public static TheoryData<HeavyServerSettings> NotFinite() => new()
    {
        new HeavyServerSettings { WatchAt = double.NaN },
        new HeavyServerSettings { HoldBackAt = double.NaN },
        new HeavyServerSettings { HoldBackAt = double.PositiveInfinity },
        new HeavyServerSettings { MinimumCallsPerSecond = double.NaN },
        new HeavyServerSettings { MinimumCallsPerSecond = double.PositiveInfinity },
        new HeavyServerSettings { SlowModeMessagesPerSecond = double.NaN },
        new HeavyServerSettings { SlowModeMessagesPerSecond = double.PositiveInfinity },
    };

    [Theory]
    [MemberData(nameof(NotFinite))]
    public void Settings_that_are_not_finite_numbers_are_refused(HeavyServerSettings settings)
    {
        TrafficControl traffic = new(_limiter, _ => 0, null);

        Assert.Equal("value", Assert.Throws<ArgumentOutOfRangeException>(() => traffic.HeavyServers = settings).ParamName);
        Assert.Equal("settings", Assert.Throws<ArgumentOutOfRangeException>(() => new TrafficControl(_limiter, _ => 0, settings)).ParamName);
        Assert.Equal("options", Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", HeavyServers = settings })).ParamName);
        Assert.Equal("settings", Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.NewBuilder().WithHeavyServers(settings)).ParamName);
    }

    [Fact]
    public void A_HoldBackAt_below_WatchAt_names_the_callers_parameter()
    {
        TrafficControl traffic = new(_limiter, _ => 0, null);
        ArgumentException refused = Assert.Throws<ArgumentException>(() => traffic.HeavyServers = new HeavyServerSettings { WatchAt = 5, HoldBackAt = 2 });
        Assert.Equal("value", refused.ParamName);
        Assert.Contains("HoldBackAt", refused.Message, StringComparison.Ordinal);
    }
}

/// <summary>R-6: taking a label off never leaves an empty server in the index.</summary>
public sealed class Stage3ServerIndexFixTests
{
    private static int Shard(ulong _) => 0;

    [Fact]
    public void Removing_the_label_of_a_server_not_in_the_index_adds_nothing()
    {
        ServerIndex index = new();

        index.SetLabel(5, null);

        Assert.Equal(0, index.Count);
        Assert.Null(index.Get(5, Shard));
    }

    [Fact]
    public void A_server_only_the_program_labelled_goes_when_its_label_does()
    {
        ServerIndex index = new();
        index.SetLabel(5, "client-5");
        Assert.Equal(1, index.Count);

        index.SetLabel(5, null);

        Assert.Equal(0, index.Count);
        Assert.Null(index.FindByLabel("client-5", Shard));
    }

    [Fact]
    public void A_server_Discord_sent_stays_when_its_label_goes()
    {
        ServerIndex index = new();
        index.OnDispatch("GUILD_CREATE", Json.Parse("""{"id":"6","name":"Six"}"""));
        index.SetLabel(6, "client-6");

        index.SetLabel(6, null);

        IndexedServer server = Assert.IsType<IndexedServer>(index.Get(6, Shard));
        Assert.Equal("Six", server.Name);
        Assert.Null(server.Label);
    }

    [Fact]
    public void A_server_labelled_up_front_and_then_sent_by_Discord_stays_when_its_label_goes()
    {
        ServerIndex index = new();
        index.SetLabel(7, "client-7");
        index.OnDispatch("GUILD_CREATE", Json.Parse("""{"id":"7","name":"Seven"}"""));

        index.SetLabel(7, null);

        Assert.Equal("Seven", index.Get(7, Shard)?.Name);
    }
}

/// <summary>DiscordBot fixes of the third round. Touches DiscordEvents, OwnerEventRegistry and DiscordContext statics.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage3CoreBotFixTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private DiscordBot Bot(DiscordBot.Builder? builder = null)
    {
        DiscordBot bot = (builder ?? DiscordBot.NewBuilder().WithToken("x")).Build();
        CoreReflection.UseStubRest(bot, _rest);
        return bot;
    }

    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    private static int Tracked(DiscordBot bot) => Field<ConcurrentDictionary<Task, byte>>(bot, "_fireAndForgetTasks").Count;

    // ---- M1: a stop while StartAsync runs cancels it, waits for it, and leaves nothing it was starting running ----

    [Fact]
    public async Task A_stop_while_the_bot_starts_cancels_the_start_and_no_shard_starts()
    {
        using FakeGateway server = new();
        DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        ShardManager manager = Field<ShardManager>(bot, "_shardManager");
        SemaphoreSlim reshard = Field<SemaphoreSlim>(bot, "_reshardLock");
        await reshard.WaitAsync(); // the start waits here, as it would behind a slow shard start
        bool held = true;
        Task stop = Task.CompletedTask;
        try
        {
            Task start = bot.StartAsync();
            Assert.False(start.IsCompleted); // nothing but the lock this test holds can let it go on

            stop = bot.DisposeAsync().AsTask();

            // The stop cancels the start, which ends saying the bot was stopped, while this test still holds the lock
            await Assert.ThrowsAsync<ObjectDisposedException>(() => start.WaitAsync(TimeSpan.FromSeconds(10)));
            reshard.Release();
            held = false;
            await stop.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(0, manager.ShardCount);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => bot.StartAsync());
        }
        finally
        {
            if (held) reshard.Release();
            // Bounded, and its failure not thrown from here: it would replace the failure of the test body
            await Record.ExceptionAsync(() => stop.WaitAsync(TimeSpan.FromSeconds(30)));
            await bot.DisposeAsync();
        }
    }

    // ---- L19: stopping the bot cancels a shard-count change that waits to start shards ----

    [Fact]
    public async Task A_stop_cancels_a_shard_count_change_that_is_waiting()
    {
        DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithShards());
        typeof(DiscordBot).GetField("_started", Private)!.SetValue(bot, 1); // as after StartAsync
        ShardManager manager = Field<ShardManager>(bot, "_shardManager");
        SemaphoreSlim reshard = Field<SemaphoreSlim>(bot, "_reshardLock");
        await reshard.WaitAsync(); // a shard start in progress
        bool held = true;
        Task stop = Task.CompletedTask;
        try
        {
            Task restart = bot.RestartWithShardCountAsync(2);
            Assert.False(restart.IsCompleted);

            stop = bot.DisposeAsync().AsTask();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restart.WaitAsync(TimeSpan.FromSeconds(10)));
            reshard.Release();
            held = false;
            await stop.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, manager.ShardCount);
        }
        finally
        {
            if (held) reshard.Release();
            await Record.ExceptionAsync(() => stop.WaitAsync(TimeSpan.FromSeconds(30)));
            await bot.DisposeAsync();
        }
    }

    // ---- Untracked preload: stopping waits for the cache preload, and a preload cut short logs no error ----

    [Fact]
    public async Task Stopping_waits_for_the_cache_preload_and_a_cancelled_preload_logs_no_error()
    {
        using FakeGateway server = new();
        using ManualResetEventSlim release = new();
        TaskCompletionSource preloading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int preloadEnded = 0, endedWhenTheStopCompleted = -1;
        _rest.Handler.Respond = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/users/@me/guilds", StringComparison.Ordinal))
            {
                preloading.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(30));
                Volatile.Write(ref preloadEnded, 1);
                throw new OperationCanceledException("the stop cancelled it"); // as HttpClient does for a cancelled call
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        };
        DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithPreloadOnStart(guilds: true, channels: false).WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        List<LogMessage> logs = [];
        Field<NativeLogger>(bot, "_logger").Logged += (_, m) => { lock (logs) logs.Add(m); };
        Task stop = Task.CompletedTask, closing = Task.CompletedTask;
        // Set when the stop is about to wait for the preload: the preload is let go only then, so a stop that doesn't wait
        // can't finish "after" it by being slow
        TaskCompletionSource stopWaits = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bot.StopWaitingForHandlersHookForTests = () => stopWaits.TrySetResult();
        try
        {
            await bot.StartAsync();
            // The gateway connection answers the bot's close at once, so the stop's other steps are quick
            FakeConnection connection = await server.NextConnectionAsync();
            closing = Task.Run(async () =>
            {
                await connection.ReceiveCloseAsync(30_000);
                await connection.CloseAsync(1000);
            });
            await preloading.Task.WaitAsync(TimeSpan.FromSeconds(10));
            CancellationTokenSource botToken = Field<CancellationTokenSource>(bot, "_cts");

            stop = bot.DisposeAsync().AsTask();
            // Notes whether the preload had ended when the stop completed: a stop that doesn't wait for it completes first
            _ = stop.ContinueWith(_ => Volatile.Write(ref endedWhenTheStopCompleted, Volatile.Read(ref preloadEnded)),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            await CoreReflection.WaitUntilAsync(() => botToken.IsCancellationRequested);
            Assert.True(botToken.IsCancellationRequested);
            // The stop reaches its wait for running work with the preload still held. A stop that doesn't wait finishes
            // without ever getting there (the hook runs inside that wait), and fails here at once
            Task first = await Task.WhenAny(stopWaits.Task, stop).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Same(stopWaits.Task, first);
            Assert.False(stop.IsCompleted);

            release.Set();
            await stop.WaitAsync(TimeSpan.FromSeconds(30));
            await CoreReflection.WaitUntilAsync(() => Volatile.Read(ref endedWhenTheStopCompleted) >= 0);
            Assert.Equal(1, Volatile.Read(ref endedWhenTheStopCompleted)); // the stop waited for the preload to end
        }
        finally
        {
            release.Set();
            await Record.ExceptionAsync(() => stop.WaitAsync(TimeSpan.FromSeconds(30)));
            await bot.DisposeAsync();
            await Record.ExceptionAsync(() => closing.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        lock (logs)
        {
            Assert.DoesNotContain(logs, m => m.Message.Contains("Cache preload failed", StringComparison.Ordinal));
        }
    }

    // ---- M2: only the library's own member request is sent again after a gateway rate limit ----

    [Fact]
    public void A_rate_limited_member_request_the_library_did_not_send_is_not_sent_again()
    {
        using DiscordBot bot = Bot();
        GatewayClient gateway = Field<GatewayClient>(bot, "_gateway");

        CoreReflection.Call(bot, "OnGatewayRateLimited", gateway, new GatewayRateLimitedEvent { Opcode = 8, GuildId = 5, RetryAfter = TimeSpan.FromHours(1) });

        Assert.Equal(0, Tracked(bot)); // no retry was queued
    }

    [Fact]
    public void A_rate_limited_member_request_the_library_sent_is_sent_again()
    {
        using DiscordBot bot = Bot();
        GatewayClient gateway = Field<GatewayClient>(bot, "_gateway");
        Field<ConcurrentDictionary<ulong, int>>(bot, "_pendingMemberChunks")[5] = 1; // the guild's member list is being loaded

        CoreReflection.Call(bot, "OnGatewayRateLimited", gateway, new GatewayRateLimitedEvent { Opcode = 8, GuildId = 5, RetryAfter = TimeSpan.FromHours(1) });

        Assert.Equal(1, Tracked(bot)); // the retry waits out the hour; stopping cancels it
    }

    // ---- L18: only a 4004 the connection gives up on is reported as a rejected token ----

    [Fact]
    public void Only_a_final_4004_is_logged_as_a_rejected_token()
    {
        using DiscordBot bot = Bot();
        GatewayClient gateway = Field<GatewayClient>(bot, "_gateway");
        List<LogMessage> logs = [];
        Field<NativeLogger>(bot, "_logger").Logged += (_, m) => { lock (logs) logs.Add(m); };
        int Rejected()
        {
            lock (logs) return logs.Count(m => m.Message.Contains("Authentication rejected", StringComparison.Ordinal));
        }

        CoreReflection.Call(bot, "OnDisconnected", gateway, new WebSocketException(4003, "Close: 4003 - Not authenticated."));
        Assert.Equal(0, Rejected()); // a different fault, retried

        CoreReflection.Call(bot, "OnDisconnected", gateway, new WebSocketException(4004, "Close: 4004 - Authentication failed. (not trusted: ...)"));
        Assert.Equal(0, Rejected()); // the connection goes on: not reported

        typeof(GatewayClient).GetField("_autoReconnect", Private)!.SetValue(gateway, false); // as after a final close code
        CoreReflection.Call(bot, "OnDisconnected", gateway, new WebSocketException(4004, "Close: 4004 - Authentication failed."));
        Assert.Equal(1, Rejected());
    }

    // ---- L20: raw mode keeps the bot's own user ----

    [Fact]
    public void A_raw_mode_bot_knows_its_own_user_from_READY_and_USER_UPDATE()
    {
        using DiscordBot bot = DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", RawMode = true });
        GatewayClient gateway = Field<GatewayClient>(bot, "_gateway");

        gateway.HandleDispatch("READY", Json.Parse("""{"v":10,"session_id":"s","resume_gateway_url":"ws://localhost/","user":{"id":"1","username":"bot","bot":true},"guilds":[]}"""));
        Assert.Equal(1UL, bot.BotUser?.Id);

        gateway.HandleDispatch("USER_UPDATE", Json.Parse("""{"id":"1","username":"renamed","bot":true}"""));
        Assert.Equal("renamed", bot.BotUser?.Username);
    }

    // ---- L21: an assembly loaded while the bot runs can be trusted then ----

    [Fact]
    public void An_assembly_trusted_while_the_bot_runs_gets_its_owner_handlers_connected()
    {
        (Assembly plugin, Type[] types) = CommandsReviewFixTests.EmitProviders(1);
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        try
        {
            OwnerEventRegistry.Register(CommandsReviewFixTests.Provider(types[0],
                new OwnerEventDefinition(OwnerEventKind.RawEvent, "TRUST_TEST", static (_, _) => ValueTask.CompletedTask)));
            Assert.False(bot.WantsOwnerRaw("TRUST_TEST")); // not trusted: not connected

            Assert.Equal(1, bot.TrustAssembly(plugin));

            Assert.True(bot.WantsOwnerRaw("TRUST_TEST"));
            Assert.Equal(0, bot.TrustAssembly(plugin)); // already trusted and connected
        }
        finally
        {
            OwnerEventRegistry.Forget(plugin);
        }
    }

    [Fact]
    public void A_stopped_bot_refuses_to_trust_an_assembly()
    {
        DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        bot.Dispose();
        Assert.Throws<ObjectDisposedException>(() => bot.TrustAssembly(typeof(Stage3CoreBotFixTests).Assembly));
    }

    // ---- L22: a channel can be taken out of its category, and moves take an audit-log reason ----

    [Fact]
    public async Task A_channel_is_taken_out_of_its_category_with_parent_id_null_and_the_reason_is_sent()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.NoContent);

        await bot.ModifyChannelPositionsAsync(3, [new ChannelPosition(1, Position: 0), new ChannelPosition(2, ParentId: ChannelPosition.NoCategory)], reason: "tidy up");

        HttpRequestMessage sent = Assert.Single(_rest.Handler.Requests);
        Assert.Equal(HttpMethod.Patch, sent.Method);
        Assert.EndsWith("/guilds/3/channels", sent.RequestUri!.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("""[{"id":"1","position":0},{"id":"2","parent_id":null}]""", _rest.Handler.LastBody);
        Assert.Equal("tidy%20up", Assert.Single(sent.Headers.GetValues("X-Audit-Log-Reason")));
        Assert.Equal("application/json", sent.Content!.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Channel_positions_keep_their_fields_and_refuse_two_category_changes()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.NoContent);

        await bot.ModifyChannelPositionsAsync(3, [new ChannelPosition(1, Position: 0), new ChannelPosition(2, 1, true, 3)]);
        Assert.Equal("""[{"id":"1","position":0},{"id":"2","position":1,"lock_permissions":true,"parent_id":"3"}]""", _rest.Handler.LastBody);
        Assert.False(_rest.Handler.Requests[^1].Headers.Contains("X-Audit-Log-Reason"));

        await Assert.ThrowsAsync<ArgumentException>(() => bot.ModifyChannelPositionsAsync(3, [new ChannelPosition(1, ParentId: 0), new ChannelPosition(2, ParentId: 3)]));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.ModifyChannelPositionsAsync(3, []));
        Assert.Single(_rest.Handler.Requests);
    }

    [Fact]
    public async Task Role_positions_send_the_reason()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"id":"4","name":"mod","position":5}]""") };

        await bot.ModifyRolePositionsAsync(3, [new RolePosition(4, 5)], reason: "promote");

        Assert.Equal("promote", Assert.Single(Assert.Single(_rest.Handler.Requests).Headers.GetValues("X-Audit-Log-Reason")));
    }

    // ---- R-3: replies with a null list or null entries ----

    [Fact]
    public async Task Poll_voters_with_no_list_or_null_entries_are_read_without_failing()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"users":null}""") };
        Assert.Empty(await bot.GetPollVotersAsync(1UL, 2UL, 1));

        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"users":[{"id":"7","username":"a"},null]}""") };
        DiscordUser voter = Assert.Single(await bot.GetPollVotersAsync(1UL, 2UL, 1));
        Assert.Equal(7UL, voter.Id);
    }

    [Fact]
    public async Task Threads_and_search_hits_with_no_list_or_null_entries_are_read_without_failing()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"threads":null}""") };
        Assert.Empty(await bot.GetActiveThreadsAsync(1UL));

        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"threads":[null,{"id":"8","type":11,"name":"t"}]}""") };
        Assert.Equal(8UL, Assert.Single(await bot.GetArchivedThreadsAsync(1UL)).Id);

        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"messages":[null,[],[null],[{"id":"9","channel_id":"1","author":{"id":"5","username":"sam"},"content":"x"}]],"total_results":1}""") };
        Assert.Equal(9UL, Assert.Single(await bot.SearchMessagesAsync(1UL, "x")).Id);
    }

    // ---- FromOptions checks the worker ID as the builder does ----

    [Theory]
    [InlineData("coordinator")]
    [InlineData("Coordinator")]
    [InlineData("has space")]
    [InlineData("")]
    public void FromOptions_refuses_a_worker_ID_the_cluster_would_refuse(string workerId)
    {
        ArgumentException refused = Assert.Throws<ArgumentException>(() => DiscordBot.FromOptions(new DiscordBotOptions
        {
            Token = "x",
            ShardMode = ShardMode.Distributed,
            CoordinatorUrl = "http://127.0.0.1:1/",
            WorkerListenUrl = "http://127.0.0.1:2/",
            WorkerId = workerId,
        }));
        Assert.Equal("options", refused.ParamName);
    }

    // ---- DiscordContext goes back to a bot still running when the last-started one stops ----

    [Fact]
    public void The_context_goes_back_to_the_bot_started_before_when_the_last_one_stops()
    {
        using DiscordBot a = DiscordBot.NewBuilder().WithToken("x").Build();
        using DiscordBot b = DiscordBot.NewBuilder().WithToken("y").Build();
        DiscordUser userA = new() { Id = 1, Username = "a" }, userB = new() { Id = 2, Username = "b" };
        DiscordContext.SetProvider(a, userA, Field<EntityCache>(a, "_cache"));
        DiscordContext.SetProvider(b, userB, Field<EntityCache>(b, "_cache"));
        try
        {
            Assert.Same(b.ContextOperations, DiscordContext.Operations);

            DiscordUser renamedA = new() { Id = 1, Username = "a2" };
            DiscordContext.UpdateBotUser(a, renamedA);
            Assert.Same(userB, DiscordContext.BotUser); // a isn't the one read now

            Assert.True(DiscordContext.ClearProvider(b));

            Assert.Same(a.ContextOperations, DiscordContext.Operations);
            Assert.Same(renamedA, DiscordContext.BotUser);
        }
        finally
        {
            DiscordContext.ClearProvider(b);
            DiscordContext.ClearProvider(a);
        }
        // Neither of these two is the context any more. What else it answers for isn't this test's to say: a bot an
        // earlier test left started would still be there, so the check doesn't need the context to be empty
        Exception? left = Record.Exception(() => DiscordContext.Operations);
        if (left is null)
        {
            Assert.NotSame(a.ContextOperations, DiscordContext.Operations);
            Assert.NotSame(b.ContextOperations, DiscordContext.Operations);
        }
        else
        {
            Assert.IsType<InvalidOperationException>(left);
        }
    }
}

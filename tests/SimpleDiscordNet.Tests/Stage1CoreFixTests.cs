using System.Globalization;
using System.Net;
using System.Reflection;
using SimpleDiscordNet.Context;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Statistics;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Stage-1 core and REST fixes. Stub HTTP handlers, no network, no window. The limiters run on a clock the tests move;
/// real time is used only to bound a wait (a 3 s limit in the limiter-disposal test, a 10 s limit on cancelled calls)
/// and, in A_priority_outside_the_enum_is_refused_or_waits_as_normal, as the cancel that ends a call the fake clock
/// would never release (300 ms), and for a message ID made from the current time.
/// </summary>
public class Stage1CoreFixTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static ulong RecentMessageId()
        => (ulong)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1420070400000L) << 22;

    // ---- S3-1 / S5-F1: IDs that go into routes must be Discord IDs ----

    [Fact]
    public async Task A_user_id_that_climbs_to_another_server_is_refused_before_any_request()
    {
        using BotFixture fx = new();
        fx.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.NoContent);

        ArgumentException ban = await Assert.ThrowsAsync<ArgumentException>(() => fx.Bot.BanMemberAsync("111", "../../222/bans/333"));
        ArgumentException kick = await Assert.ThrowsAsync<ArgumentException>(() => fx.Bot.KickMemberAsync("111", "333?x=1#frag"));

        Assert.Equal("userId", ban.ParamName);
        Assert.Equal("userId", kick.ParamName);
        Assert.Empty(fx.Handler.Requests);

        // A real ID still goes where it should
        await fx.Bot.BanMemberAsync("111", "333");
        Assert.Equal("/guilds/111/bans/333", fx.LastRoute);
    }

    [Fact]
    public async Task A_bulk_delete_channel_id_with_a_path_is_refused()
    {
        using BotFixture fx = new();
        ulong recent = RecentMessageId();

        ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            fx.Bot.BulkDeleteMessagesAsync("1/../999", [recent.ToString(CultureInfo.InvariantCulture), (recent + 1).ToString(CultureInfo.InvariantCulture)]));

        Assert.Equal("channelId", ex.ParamName);
        Assert.Empty(fx.Handler.Requests);
    }

    [Fact]
    public async Task A_guild_id_that_points_at_another_endpoint_is_refused_and_nothing_is_cached()
    {
        using BotFixture fx = new();
        fx.RespondWith("""{"id":"999","name":"Not a guild"}""");

        ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(async () => await fx.Bot.GetGuildAsync("1/../../applications/@me"));

        Assert.Equal("guildId", ex.ParamName);
        Assert.Empty(fx.Handler.Requests);
        Assert.False(fx.Bot.CacheForTests.TryGetGuild(999, out _));
    }

    [Fact]
    public async Task Query_ids_before_and_after_are_checked()
    {
        using BotFixture fx = new();
        fx.RespondWith("[]");

        ArgumentException before = await Assert.ThrowsAsync<ArgumentException>(() => fx.Bot.GetMessagesAsync("10", before: "2&limit=100"));
        ArgumentException after = await Assert.ThrowsAsync<ArgumentException>(() => fx.Bot.GetMessagesAsync("10", after: "2#x"));
        ArgumentException members = await Assert.ThrowsAsync<ArgumentException>(() => fx.Bot.ListGuildMembersAsync("10", after: "-1"));

        Assert.Equal("before", before.ParamName);
        Assert.Equal("after", after.ParamName);
        Assert.Equal("after", members.ParamName);
        Assert.Empty(fx.Handler.Requests);

        await fx.Bot.GetMessagesAsync("10", before: "20");
        Assert.Equal("/channels/10/messages?limit=50&before=20", fx.LastRoute);
    }

    [Fact]
    public async Task Feature_methods_and_the_rest_client_check_their_ids()
    {
        using BotFixture fx = new();
        using RestFixture rest = new();

        await Assert.ThrowsAsync<ArgumentException>(() => fx.Bot.CreateThreadAsync("1/../2", "x"));
        await Assert.ThrowsAsync<ArgumentException>(() => fx.Bot.SearchMembersAsync("1?", "q"));
        await Assert.ThrowsAsync<ArgumentException>(() => fx.Bot.EndPollAsync("1", "2/../3"));
        await Assert.ThrowsAsync<ArgumentException>(() => fx.Bot.ForwardMessageAsync("1", "2", "3/x"));
        ArgumentException fromRest = await Assert.ThrowsAsync<ArgumentException>(() => rest.Rest.DeleteMessageAsync("1", "2/../3", None));

        Assert.Equal("messageId", fromRest.ParamName);
        Assert.Empty(fx.Handler.Requests);
        Assert.Empty(rest.Handler.Requests);
    }

    [Theory]
    [InlineData("123456789012345678", true)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("", false)]
    [InlineData(" 1", false)]
    [InlineData("1 ", false)]
    [InlineData("+1", false)]
    [InlineData("-1", false)]
    [InlineData("1e3", false)]
    [InlineData("１", false)] // a full-width digit one
    [InlineData("18446744073709551616", false)] // past ulong
    [InlineData("@me", false)]
    public void Only_digits_that_make_a_nonzero_ulong_are_ids(string id, bool valid)
    {
        Assert.Equal(valid, RestRoute.IsId(id));
        if (valid) Assert.Equal(id, RestRoute.CheckId(id));
        else Assert.Throws<ArgumentException>(() => RestRoute.CheckId(id));
    }

    [Fact]
    public void A_webhook_message_id_may_be_original()
    {
        Assert.Equal("@original", RestRoute.CheckMessageId("@original"));
        Assert.Throws<ArgumentException>(() => RestRoute.CheckMessageId("@me"));
    }

    // ---- D-1: disposing the limiter ends the calls waiting for a global slot ----

    [Fact]
    public async Task Disposing_the_limiter_fails_waiting_and_later_calls()
    {
        // Disposed by the test itself below; the using covers a failed assert before that (Dispose can run twice)
        using RateLimiter limiter = new(new ManualClock());
        limiter.SetGlobalLimitScale(0.02); // 1 a second; the fake clock never refills it
        using (await limiter.AcquireAsync(HttpMethod.Get, "/guilds/1", new RestTicket(1, RestPriority.Normal), None)) { }

        Task waiting = limiter.AcquireAsync(HttpMethod.Get, "/guilds/2", new RestTicket(2, RestPriority.Normal), None).AsTask();
        Assert.False(waiting.IsCompleted);
        limiter.Dispose();

        await Task.WhenAny(waiting, Task.Delay(3000));
        Assert.True(waiting.IsFaulted, $"The waiting call is {waiting.Status} after dispose.");
        Assert.IsType<ObjectDisposedException>(waiting.Exception!.InnerException);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await limiter.AcquireAsync(HttpMethod.Get, "/guilds/3", new RestTicket(3, RestPriority.Normal), None));
    }

    // ---- D-12: a cancelled call leaves the global queue at once ----

    [Fact]
    public async Task A_cancelled_global_waiter_is_taken_out_at_once()
    {
        using RateLimiter limiter = new(new ManualClock());
        limiter.SetGlobalLimitScale(0.02);
        using (await limiter.AcquireAsync(HttpMethod.Get, "/guilds/1", new RestTicket(1, RestPriority.Normal), None)) { }

        using CancellationTokenSource cts = new();
        Task waiting = limiter.AcquireAsync(HttpMethod.Get, "/guilds/2", new RestTicket(2, RestPriority.Normal), cts.Token).AsTask();
        Assert.Equal(1, limiter.GlobalWaiting);

        cts.Cancel();

        Assert.Equal(0, limiter.GlobalWaiting);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---- D-4: a priority outside the enum ----

    [Fact]
    public async Task A_priority_outside_the_enum_is_refused_or_waits_as_normal()
    {
        using RateLimiter limiter = new(new ManualClock());
        TrafficControl traffic = new(limiter, _ => 0, null);

        Assert.Throws<ArgumentOutOfRangeException>(() => traffic.UsePriority((RestPriority)7));
        Assert.Throws<ArgumentOutOfRangeException>(() => traffic.SetServerRule(1, new TrafficRule { Priority = (RestPriority)7 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => traffic.SetChannelRule(1, new TrafficRule { Priority = (RestPriority)(-1) }));

        // The limiter itself, given one anyway under load, queues it rather than failing
        limiter.SetGlobalLimitScale(0.02);
        using (await limiter.AcquireAsync(HttpMethod.Get, "/guilds/1", new RestTicket(1, RestPriority.Normal), None)) { }
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(300));
        Exception? ex = await Record.ExceptionAsync(async () =>
            await limiter.AcquireAsync(HttpMethod.Get, "/users/@me", new RestTicket(0, (RestPriority)7), cts.Token));
        Assert.IsAssignableFrom<OperationCanceledException>(ex);
    }

    // ---- D-2 / D-13: slow mode during stop ----

    private sealed class SlowModeRig
    {
        public readonly TrafficControl Traffic;
        public readonly List<(ulong Channel, int Seconds)> Writes = [];
        public readonly TaskCompletionSource SlowOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ServerCounters _heavy = new();
        private readonly List<KeyValuePair<ulong, ServerCounters>> _servers;
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public SlowModeRig(RateLimiter limiter, Func<string, ulong> guildOf, HeavyServerSettings settings)
        {
            Traffic = new TrafficControl(limiter, guildOf, null) { HeavyServers = settings };
            Traffic.WriteSlowMode = (c, s, _) => { lock (Writes) Writes.Add((c, s)); return Task.CompletedTask; };
            Traffic.StageChanged += (_, e) => { if (e.To == ServerStage.SlowMode) SlowOn.TrySetResult(); };
            _servers = [new(7, _heavy)];
            for (ulong id = 100; id < 199; id++)
            {
                ServerCounters quiet = new();
                Interlocked.Increment(ref quiet.RestCalls);
                quiet.Sample(1);
                _servers.Add(new(id, quiet));
            }
        }

        public void Second(int calls, int messages)
        {
            Interlocked.Add(ref _heavy.RestCalls, calls);
            for (int i = 0; i < messages; i++) _heavy.CountMessage(1);
            _heavy.Sample(1);
            _now += TimeSpan.FromSeconds(1);
            Traffic.Evaluate(_servers, 0, _now);
        }

        // Server 7 floods calls, then messages in channel 1: it reaches SlowMode
        public void DriveToSlowMode()
        {
            Second(100, 0);
            Second(100, 0);
            Second(100, 60);
        }
    }

    [Fact]
    public async Task Slow_mode_being_turned_on_while_the_bot_stops_is_not_left_on()
    {
        using RateLimiter limiter = new();
        SlowModeRig rig = new(limiter, r => r.StartsWith("/guilds/7", StringComparison.Ordinal) ? 7UL : 0UL,
            new HeavyServerSettings { SlowModeEnabled = true, SlowModeChannels = 1, SlowModeSeconds = 10, CalmPeriod = TimeSpan.FromSeconds(30) });
        TaskCompletionSource<int?> readGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource readEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Traffic.ReadSlowMode = (_, _) =>
        {
            readEntered.TrySetResult();
            return readGate.Task;
        };

        rig.DriveToSlowMode(); // turning slow mode on now waits on the read
        await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)); // the apply step has passed its checks and is parked in the read

        Task restore = rig.Traffic.RestoreAllAsync(); // the bot's stop step
        readGate.SetResult(0);                         // the read finishes while it runs
        await restore.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.SlowOn.Task.WaitAsync(TimeSpan.FromSeconds(5)); // the apply step has finished

        lock (rig.Writes)
        {
            // The check after the read sees the stop and leaves the channel alone: not turned on and put back, never turned on
            Assert.DoesNotContain(rig.Writes, w => w.Channel == 1);
        }
        Assert.Equal(ServerStage.Normal, rig.Traffic.GetStage(7));

        // Stopped: nothing changes stage any more
        rig.Second(100, 60);
        Assert.Equal(ServerStage.Normal, rig.Traffic.GetStage(7));
    }

    [Fact]
    public async Task Restoring_puts_every_server_back_to_normal()
    {
        using RateLimiter limiter = new();
        SlowModeRig rig = new(limiter, _ => 0,
            new HeavyServerSettings { SlowModeEnabled = true, SlowModeChannels = 1, SlowModeSeconds = 10, CalmPeriod = TimeSpan.FromSeconds(30) });
        rig.Traffic.ReadSlowMode = (_, _) => Task.FromResult<int?>(2);

        rig.DriveToSlowMode();
        await rig.SlowOn.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ServerStage.SlowMode, rig.Traffic.GetStage(7));

        await rig.Traffic.RestoreAllAsync();

        Assert.Equal(ServerStage.Normal, rig.Traffic.GetStage(7));
        lock (rig.Writes) Assert.Equal([(1UL, 10), (1UL, 2)], rig.Writes);
    }

    // ---- D-5: the library's own slow-mode calls don't wait in the held-back server's cap ----

    [Fact]
    public async Task Slow_mode_reads_and_writes_skip_the_held_back_cap()
    {
        using RateLimiter limiter = new();
        SlowModeRig rig = new(limiter, _ => 7,
            new HeavyServerSettings { SlowModeEnabled = true, SlowModeChannels = 1, SlowModeSeconds = 10, HeldBackCallsPerMinute = 1, CalmPeriod = TimeSpan.FromSeconds(30) });
        ITrafficPolicy policy = rig.Traffic;
        bool? readAtOnce = null, writeAtOnce = null;
        rig.Traffic.ReadSlowMode = (_, ct) =>
        {
            readAtOnce = policy.AdmitAsync("/channels/1", ct).IsCompleted;
            return Task.FromResult<int?>(0);
        };
        rig.Traffic.WriteSlowMode = (c, s, ct) =>
        {
            writeAtOnce = policy.AdmitAsync("/channels/1", ct).IsCompleted;
            lock (rig.Writes) rig.Writes.Add((c, s));
            return Task.CompletedTask;
        };

        // Server 7 is held back with one call a minute, and it is used up. A stage change on the way to SlowMode
        // starts the cap afresh, so without the bypass the read may get the one call and the write then waits.
        rig.Traffic.SetServerRule(7, new TrafficRule { AlwaysHeldBack = true });
        Assert.True(policy.AdmitAsync("/guilds/7/roles", None).IsCompleted);
        using CancellationTokenSource stuck = new();
        ValueTask<RestTicket> other = policy.AdmitAsync("/guilds/7/roles", stuck.Token);
        Assert.False(other.IsCompleted);

        rig.DriveToSlowMode();
        await rig.SlowOn.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stuck.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other.AsTask().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(readAtOnce, "The slow-mode read waited in the server's cap.");
        Assert.True(writeAtOnce, "The slow-mode write waited in the server's cap.");
    }

    // ---- D-6: caps taken by a call whose wait is cancelled are given back ----

    [Fact]
    public async Task A_cancelled_cap_wait_gives_back_the_caps_it_took()
    {
        using RateLimiter limiter = new();
        TrafficControl traffic = new(limiter, _ => 7, null);
        ITrafficPolicy policy = traffic;
        traffic.SetServerRule(7, new TrafficRule { CallsPerMinute = 1 });
        traffic.SetChannelRule(5, new TrafficRule { CallsPerMinute = 1 });

        Assert.True(policy.AdmitAsync("/guilds/7/roles", None).IsCompleted); // the server's one call

        // Takes the channel's one call, then waits for the server's; cancelled, it never goes
        using CancellationTokenSource first = new();
        ValueTask<RestTicket> waiting = policy.AdmitAsync("/channels/5/messages", first.Token);
        Assert.False(waiting.IsCompleted);
        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(10)));

        // With the server's cap gone, the channel's cap still has its call
        traffic.RemoveServerRule(7);
        using CancellationTokenSource second = new();
        ValueTask<RestTicket> next = policy.AdmitAsync("/channels/5/messages", second.Token);
        bool atOnce = next.IsCompleted;
        second.Cancel();
        Exception? ended = await Record.ExceptionAsync(() => next.AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(ended is TimeoutException, "The cancelled second wait never ended.");
        Assert.True(atOnce, "The cancelled call's channel cap was not given back.");
    }

    // ---- D-7: this process's share of the global limit ----

    [Fact]
    public async Task The_global_share_lowers_the_limit_and_combines_with_the_scale()
    {
        ManualClock clock = new();
        using RateLimiter limiter = new(clock);

        limiter.SetGlobalShare(0.2);
        Assert.Equal(10, limiter.EffectiveGlobalLimit);
        limiter.SetGlobalLimitScale(0.5);
        Assert.Equal(5, limiter.EffectiveGlobalLimit);
        limiter.SetGlobalShare(1);
        Assert.Equal(25, limiter.EffectiveGlobalLimit);
        limiter.SetGlobalLimitScale(1);
        limiter.SetGlobalShare(0.001);
        Assert.Equal(1, limiter.EffectiveGlobalLimit); // never below 1 a second

        foreach (double refused in new[] { 0, -0.1, double.NegativeInfinity, double.NaN })
            Assert.Throws<ArgumentOutOfRangeException>(() => limiter.SetGlobalShare(refused));
        Assert.Equal(1, limiter.EffectiveGlobalLimit); // a refused value changes nothing

        // More than the whole limit counts as the whole limit
        limiter.SetGlobalShare(1.5);
        Assert.Equal(50, limiter.EffectiveGlobalLimit);
        limiter.SetGlobalShare(double.PositiveInfinity);
        Assert.Equal(50, limiter.EffectiveGlobalLimit);

        // At a share of 0.1, 5 calls go in one second and the 6th waits for the next. A raised share takes effect
        // from the next second, so the clock moves on first.
        limiter.SetGlobalShare(0.1);
        clock.Advance(TimeSpan.FromSeconds(1));
        // The refill for the new second is done by hand, now: a real one-second timer firing later in the test finds
        // the second already refilled and does nothing, so it can't give the sixth call a slot
        limiter.RunTimersForTests();
        for (int i = 0; i < 5; i++)
        {
            ValueTask<RateLimitHandle> call = limiter.AcquireAsync(HttpMethod.Get, $"/guilds/{i + 1}", new RestTicket((ulong)i + 1, RestPriority.Normal), None);
            Assert.True(call.IsCompletedSuccessfully, $"Call {i + 1} waited.");
            (await call).Dispose();
        }
        Task sixth = limiter.AcquireAsync(HttpMethod.Get, "/guilds/6", new RestTicket(6, RestPriority.Normal), None).AsTask();
        Assert.False(sixth.IsCompleted);
        Assert.Equal(1, limiter.GlobalWaiting);

        clock.Advance(TimeSpan.FromSeconds(1));
        limiter.RunTimersForTests(); // the clock is the only time source: the one-second timers are run by hand
        await sixth.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ---- S3-3: rate limit headers are kept in range ----

    private static HttpResponseMessage WithHeader(string name, string value)
    {
        HttpResponseMessage response = new((HttpStatusCode)429);
        response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    [Theory]
    [InlineData("NaN", 1)]
    [InlineData("Infinity", 1)]
    [InlineData("-5", 0)]
    [InlineData("1e12", 3600)]
    [InlineData("2.5", 2.5)]
    public void Retry_after_is_kept_between_0_and_an_hour(string header, double seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), RateLimitBucket.GetRetryAfter(WithHeader("Retry-After", header)));
    }

    [Fact]
    public async Task A_huge_reset_after_does_not_throw_or_stall_past_an_hour()
    {
        ManualClock clock = new();
        using RateLimiter limiter = new(clock);
        HttpResponseMessage response = new(HttpStatusCode.OK);
        response.Headers.Add("X-RateLimit-Bucket", "h");
        response.Headers.Add("X-RateLimit-Remaining", "0");
        response.Headers.Add("X-RateLimit-Reset-After", "1e12");

        await limiter.UpdateFromResponseAsync(HttpMethod.Get, "/guilds/1", response);

        RateLimitBucketInfo bucket = Assert.Single(limiter.GetAllBuckets());
        Assert.True(bucket.ResetAt <= clock.GetUtcNow().AddHours(1), $"Reset at {bucket.ResetAt:O}.");
    }

    // ---- S3-4: the limiter's learned routes and the DM channel cache are bounded ----

    [Fact]
    public async Task Learned_routes_go_with_their_buckets()
    {
        ManualClock clock = new();
        using RateLimiter limiter = new(clock);
        HttpResponseMessage response = new(HttpStatusCode.OK);
        response.Headers.Add("X-RateLimit-Bucket", "h");
        response.Headers.Add("X-RateLimit-Remaining", "4");
        response.Headers.Add("X-RateLimit-Reset-After", "1");
        await limiter.UpdateFromResponseAsync(HttpMethod.Get, "/guilds/1/roles", response);
        Assert.Equal(1, limiter.LearnedRoutes);

        limiter.CleanupForTests();
        Assert.Equal(1, limiter.LearnedRoutes); // its bucket is still in use

        clock.Advance(TimeSpan.FromMinutes(11));
        limiter.CleanupForTests();
        Assert.Empty(limiter.GetAllBuckets());
        Assert.Equal(0, limiter.LearnedRoutes);
    }

    [Fact]
    public void The_dm_channel_cache_forgets_the_oldest_past_its_cap()
    {
        EntityCache cache = new();
        int total = EntityCache.MaxDmChannels + 5;
        for (int i = 1; i <= total; i++)
            cache.UpsertDmChannel(new DiscordChannel { Id = (ulong)i, Name = string.Empty, Type = 1 });

        Assert.Equal(EntityCache.MaxDmChannels, cache.DmChannelCount);
        Assert.False(cache.TryGetChannel(1, out _));
        Assert.False(cache.TryGetChannel(5, out _));
        Assert.True(cache.TryGetChannel(6, out _));
        Assert.True(cache.TryGetChannel((ulong)total, out _));
    }

    // ---- S3-5: raw replies are read up to 16 MiB ----

    private sealed class UnknownLengthContent(int size) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(new byte[size]).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task A_raw_reply_over_16_MiB_throws()
    {
        using RestFixture rest = new();
        const int over = 16 * 1024 * 1024 + 1;

        rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[over]) };
        await Assert.ThrowsAsync<HttpRequestException>(() => rest.Rest.SendRawAsync(HttpMethod.Get, "/users/@me", default, null, None));

        rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent(over) };
        await Assert.ThrowsAsync<HttpRequestException>(() => rest.Rest.SendRawAsync(HttpMethod.Get, "/users/@me", default, null, None));

        rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent(1024) };
        RawRestResponse small = await rest.Rest.SendRawAsync(HttpMethod.Get, "/users/@me", default, null, None);
        Assert.Equal(1024, small.Body.Length);
    }

    // ---- S3-6: a plain address on another machine is warned about ----

    private static List<LogMessage> BuildAndCollect(string apiBaseUrl)
    {
        NativeLogger logger = new();
        List<LogMessage> logs = [];
        logger.Logged += (_, m) => { lock (logs) logs.Add(m); };
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithLogger(logger).WithApiBaseUrl(apiBaseUrl).Build();
        lock (logs) return [.. logs];
    }

    [Fact]
    public void A_plain_remote_address_logs_one_warning_and_a_local_one_none()
    {
        List<LogMessage> remote = BuildAndCollect("http://proxy.example/api/v10");
        List<LogMessage> local = BuildAndCollect("http://127.0.0.1:5000/api/v10");
        List<LogMessage> encrypted = BuildAndCollect("https://proxy.example/api/v10");

        LogMessage warning = Assert.Single(remote, m => m.Message.Contains("unencrypted", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("http://proxy.example", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(local, m => m.Message.Contains("unencrypted", StringComparison.Ordinal));
        Assert.DoesNotContain(encrypted, m => m.Message.Contains("unencrypted", StringComparison.Ordinal));
    }

    // ---- S3-9: an address's password isn't repeated in the error ----

    [Theory]
    [InlineData("https://user:secret@proxy.example/api/v10")]
    [InlineData("ftp://user:secret@proxy.example/api/v10")]
    [InlineData("https://user:secret@proxy.example/api/v10?x=1")]
    public void An_address_error_does_not_repeat_the_password(string address)
    {
        ArgumentException ex = Assert.Throws<ArgumentException>(() => DiscordAddresses.Resolve(address, null));
        Assert.DoesNotContain("secret", ex.Message, StringComparison.Ordinal);
    }

    // ---- S4-F3: the command type the host and the bot both use ----

    [Theory]
    [InlineData(0, null, false, 1)]
    [InlineData(0, "5", false, 2)]
    [InlineData(0, "5", true, 3)]
    [InlineData(2, null, false, 2)]
    [InlineData(1, "5", true, 1)]
    public void The_command_type_comes_from_discord_or_from_the_target(int sent, string? targetId, bool targetIsMessage, int expected)
    {
        ApplicationCommandData data = new()
        {
            Name = "x",
            Type = sent,
            TargetId = targetId,
            Resolved = targetIsMessage
                ? new ResolvedData { Messages = new Dictionary<string, DiscordMessage> { ["5"] = new() { Id = 5, ChannelId = 1, Content = string.Empty, Author = new DiscordUser { Id = 2, Username = "u" } } } }
                : null,
        };

        Assert.Equal(expected, data.CommandType);
    }
}

/// <summary>Entities act through the bot that produced them (D-8 / S5-F2). Touches DiscordContext's statics.</summary>
[Collection(nameof(StaticEventsCollection))]
public class Stage1CoreContextFixTests
{
    private static readonly MethodInfo SetProvider = typeof(DiscordContext).GetMethod("SetProvider", BindingFlags.Static | BindingFlags.NonPublic)!;
    private const string BanReply = """{"banned_users":["5"],"failed_users":[]}""";

    // What StartAsync does for each bot
    private static void Register(DiscordBot bot) => SetProvider.Invoke(null, [bot, null, bot.CacheForTests]);

    private static EntityCache CacheOf(DiscordBot bot) => bot.CacheForTests;

    [Fact]
    public async Task A_cached_guild_acts_through_its_own_bot_after_another_registers_and_stops()
    {
        using BotFixture a = new();
        using BotFixture b = new();
        a.RespondWith(BanReply);
        b.RespondWith(BanReply);
        Register(a.Bot);
        Register(b.Bot);

        DiscordGuild guildFromA = CacheOf(a.Bot).UpsertGuild(new DiscordGuild { Id = 1, Name = "A's server" });
        await guildFromA.BulkBanAsync([5UL], reason: "raid");

        Assert.Single(a.Handler.Requests);
        Assert.Empty(b.Handler.Requests);

        // Bot B, the registered one, stops: A's entities keep working
        b.Bot.Dispose();
        Exception? ex = await Record.ExceptionAsync(() => guildFromA.BulkBanAsync([6UL]));
        Assert.Null(ex);
        Assert.Equal(2, a.Handler.Requests.Count);
    }

    [Fact]
    public void Stopping_a_bot_that_is_not_registered_leaves_the_context_alone()
    {
        using BotFixture a = new();
        using BotFixture b = new();
        Register(a.Bot);
        Register(b.Bot);
        // b registered last, so the context is b's (what was registered before this test doesn't matter)
        Assert.Same(b.Bot.ContextOperations, DiscordContext.Operations);

        a.Bot.Dispose();

        // a wasn't the current one: the context is still b's
        Assert.Same(b.Bot.ContextOperations, DiscordContext.Operations);
        b.Bot.Dispose();
        // b's registration is gone: the context is no longer b's, and was never a's again (it is whatever was registered
        // before the test, or nothing)
        Exception? after = Record.Exception(() => DiscordContext.Operations);
        Assert.True(after is InvalidOperationException || (!ReferenceEquals(DiscordContext.Operations, b.Bot.ContextOperations) && !ReferenceEquals(DiscordContext.Operations, a.Bot.ContextOperations)));
    }

    [Fact]
    public void An_interactions_member_and_resolved_entities_act_through_the_receiving_bot()
    {
        using BotFixture a = new();
        DiscordMember member = new() { User = new DiscordUser { Id = 55, Username = "sam" } };
        DiscordUser target = new() { Id = 66, Username = "kim" };
        InteractionCreateEvent e = new()
        {
            Id = "1",
            Token = "t",
            ApplicationId = "2",
            Type = InteractionType.Ping, // no handler runs for it
            Member = member,
            Data = new ApplicationCommandData { Name = "x", Resolved = new ResolvedData { Users = new() { ["66"] = target } } },
        };

        a.Bot.OnInteractionCreate(null, e);

        Assert.Same(a.Bot.ContextOperations, member.Origin);
        Assert.Same(a.Bot.ContextOperations, member.User.Origin);
        Assert.Same(a.Bot.ContextOperations, target.Origin);
    }

    [Fact]
    public async Task A_message_fetched_by_a_bot_acts_through_that_bot()
    {
        using BotFixture a = new();
        using BotFixture b = new();
        // The fixture swaps in a REST client; give it the bot's binder as the bot gives its own
        RestClient restA = a.Bot.RestForTests;
        restA.Binder = a.Bot.ContextOperations;
        a.RespondWith("[" + Json.Message + "]");
        Register(a.Bot);
        Register(b.Bot);

        DiscordMessage message = Assert.Single(await a.Bot.GetMessagesAsync("290926798999357250"));
        a.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.NoContent);
        await message.DeleteAsync();

        Assert.Equal(2, a.Handler.Requests.Count);
        Assert.Empty(b.Handler.Requests);
        Assert.Equal("/channels/290926798999357250/messages/334385199974967042", a.LastRoute);
    }
}

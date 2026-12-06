using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Primitives;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Sharding;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round-9 fixes in the bot's REST members, the entity cache, the rate limit bucket and the command registry
/// (no test here waits on real time: the bucket tests use a clock the test moves, the rest answer from a stub).
/// </summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage9CoreFixTests : IDisposable
{
    private const string UserId = "80351110224678912";
    private const string RoleId = "41771983423143936";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    // 1 << 22: shard (id >> 22) % 2 = 1 of 2, a shard the process built with WithSharding(0, 2) doesn't run; server 1 is shard 0
    private const ulong Foreign = 4194304;
    private const ulong Own = 1;

    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private DiscordBot Bot(DiscordBot.Builder builder)
    {
        DiscordBot bot = builder.Build();
        CoreReflection.UseStubRest(bot, _rest);
        return bot;
    }

    private static DiscordBot.Builder Builder() => DiscordBot.NewBuilder().WithToken("x");

    private static DiscordBot.Builder Sharded() => Builder().WithSharding(0, 2);

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private int Requests(string pathEnd) => _rest.Handler.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith(pathEnd, StringComparison.Ordinal));

    private static string GuildJson(ulong id, string name) => $"{{\"id\":\"{id}\",\"name\":\"{name}\"}}";

    // ---- R-1: a server whose shard another process runs is not kept from REST ----

    [Fact]
    public async Task A_server_of_another_shard_is_read_from_discord_every_time_and_never_kept()
    {
        using DiscordBot bot = Bot(Sharded());
        string name = "old";
        _rest.Handler.Respond = _ => Ok(GuildJson(Foreign, name));

        DiscordGuild? first = await bot.GetGuildAsync(Foreign);
        name = "renamed"; // no GUILD_UPDATE reaches this process: shard 1 runs elsewhere
        DiscordGuild? second = await bot.GetGuildAsync(Foreign);

        Assert.Equal("old", first!.Name);
        Assert.Equal("renamed", second!.Name);
        Assert.Equal(2, _rest.Handler.Requests.Count);
        Assert.False(bot.CacheForTests.TryGetGuild(Foreign, out _));
        Assert.Empty(bot.CacheForTests.LiveGuilds);
        Assert.Same(bot.ContextOperations, first.Origin); // returned, and still the bot's own
    }

    [Fact]
    public async Task The_channels_and_roles_of_a_server_of_another_shard_are_read_every_time_and_never_kept()
    {
        using DiscordBot bot = Bot(Sharded());
        string channelName = "general", roleName = "Mods";
        _rest.Handler.Respond = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/channels", StringComparison.Ordinal)) return Ok($"[{{\"id\":\"10\",\"guild_id\":\"{Foreign}\",\"type\":0,\"name\":\"{channelName}\"}}]");
            if (path.EndsWith("/roles", StringComparison.Ordinal)) return Ok(Json.Role.Replace("\"Mods\"", $"\"{roleName}\"", StringComparison.Ordinal).Insert(0, "[") + "]");
            return Ok($"{{\"id\":\"{Foreign}\",\"name\":\"g\",\"roles\":[{Json.Role}]}}");
        };

        await bot.GetGuildAsync(Foreign);
        IEnumerable<DiscordChannel> firstChannels = await bot.GetGuildChannelsAsync(Foreign);
        channelName = "renamed";
        IEnumerable<DiscordChannel> secondChannels = await bot.GetGuildChannelsAsync(Foreign);
        IEnumerable<DiscordRole> firstRoles = await bot.GetGuildRolesAsync(Foreign);
        roleName = "Admins";
        IEnumerable<DiscordRole> secondRoles = await bot.GetGuildRolesAsync(Foreign);

        Assert.Equal("general", firstChannels.Single().Name);
        Assert.Equal("renamed", secondChannels.Single().Name);
        Assert.Equal("Mods", firstRoles.Single().Name);
        Assert.Equal("Admins", secondRoles.Single().Name);
        Assert.Equal(2, Requests("/channels"));
        Assert.Equal(2, Requests("/roles"));
        Assert.Empty(bot.CacheForTests.LiveGuilds);
        Assert.Null(bot.CacheForTests.GetLiveChannels(Foreign));
        Assert.False(bot.CacheForTests.TryGetChannel(10, out _));
        Assert.False(bot.CacheForTests.TryGetRole(ulong.Parse(RoleId), out _));
    }

    [Fact]
    public async Task Changing_a_server_of_another_shard_keeps_nothing()
    {
        using DiscordBot bot = Bot(Sharded());
        _rest.Handler.Respond = _ => Ok(GuildJson(Foreign, "new name"));

        DiscordGuild? changed = await bot.ModifyGuildAsync(Foreign, name: "new name");

        Assert.Equal("new name", changed!.Name);
        Assert.Empty(bot.CacheForTests.LiveGuilds);
    }

    [Fact]
    public async Task A_server_of_this_shard_is_kept_from_a_read_and_served_from_the_cache()
    {
        using DiscordBot bot = Bot(Sharded());
        _rest.Handler.Respond = _ => Ok(GuildJson(Own, "mine"));

        DiscordGuild? first = await bot.GetGuildAsync(Own);
        DiscordGuild? second = await bot.GetGuildAsync(Own);
        DiscordGuild? modified = await bot.ModifyGuildAsync(Own, name: "mine");

        Assert.Same(first, second);
        Assert.Same(first, modified); // merged into the cached instance
        Assert.Equal(2, _rest.Handler.Requests.Count); // the first read, and the change
        Assert.True(bot.CacheForTests.TryGetGuild(Own, out _));
    }

    [Fact]
    public async Task While_the_shard_count_is_not_known_a_read_is_kept_as_before()
    {
        // An all-shards bot that has not started doesn't know its shard count yet
        using DiscordBot bot = Bot(Builder().WithShards());
        _rest.Handler.Respond = _ => Ok(GuildJson(Foreign, "g"));

        DiscordGuild? first = await bot.GetGuildAsync(Foreign);
        DiscordGuild? second = await bot.GetGuildAsync(Foreign);

        Assert.Same(first, second);
        Assert.Single(_rest.Handler.Requests);
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("reset")]
    [InlineData("shard")]
    public async Task A_server_removed_while_its_read_was_on_the_way_is_not_brought_back(string how)
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(new DiscordGuild { Id = 5, Name = "g" });
        _rest.Handler.Respond = _ =>
        {
            // The server is removed while the call is on its way: GUILD_DELETE, a session reset, a stopped shard
            switch (how)
            {
                case "remove": cache.RemoveGuild(5); break;
                case "reset": cache.ResetAll(); break;
                default: cache.RemoveGuildsForShard(0, 1); break;
            }
            return Ok(GuildJson(5, "g"));
        };

        DiscordGuild? read = await bot.GetGuildAsync(5UL, useCache: false);

        Assert.NotNull(read); // the caller still gets the answer
        Assert.False(cache.TryGetGuild(5, out _));
    }

    [Fact]
    public async Task A_change_that_comes_back_after_the_server_was_removed_does_not_bring_it_back()
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(new DiscordGuild { Id = 5, Name = "g" });
        _rest.Handler.Respond = _ =>
        {
            cache.RemoveGuild(5);
            return Ok(GuildJson(5, "changed"));
        };

        DiscordGuild? changed = await bot.ModifyGuildAsync(5UL, name: "changed");

        Assert.Equal("changed", changed!.Name);
        Assert.False(cache.TryGetGuild(5, out _));
    }

    [Fact]
    public async Task The_preload_keeps_only_the_servers_this_process_runs_and_reads_nothing_for_the_others()
    {
        using DiscordBot bot = Bot(Sharded().WithPreloadOnStart(guilds: true, channels: true, members: false));
        _rest.Handler.Respond = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/users/@me/guilds", StringComparison.Ordinal)) return Ok($"[{GuildJson(Own, "mine")},{GuildJson(Foreign, "theirs")}]");
            return Ok($"[{{\"id\":\"10\",\"guild_id\":\"1\",\"type\":0,\"name\":\"general\"}}]");
        };

        await (Task)typeof(DiscordBot).GetMethod("PreloadAsync", Private)!.Invoke(bot, [CancellationToken.None])!;

        EntityCache cache = bot.CacheForTests;
        Assert.True(cache.TryGetGuild(Own, out _));
        Assert.False(cache.TryGetGuild(Foreign, out _));
        Assert.Single(cache.GetLiveChannels(Own)!);
        Assert.Equal(1, Requests("/guilds/1/channels"));
        Assert.Equal(0, Requests($"/guilds/{Foreign}/channels"));
    }

    // ---- R-2: a server from the bot's server list is added only where the cache has none ----

    [Fact]
    public void A_listed_server_does_not_replace_the_fuller_one_a_GUILD_CREATE_stored()
    {
        EntityCache cache = new();
        cache.UpsertGuild(new DiscordGuild { Id = 5, Name = "full", Description = "has a description" });

        bool added = cache.TryAddGuild(new DiscordGuild { Id = 5, Name = "partial" }, cache.RemovalStamp);

        Assert.False(added);
        Assert.True(cache.TryGetGuild(5, out DiscordGuild cached));
        Assert.Equal("full", cached.Name);
        Assert.Equal("has a description", cached.Description);
    }

    [Fact]
    public void A_listed_server_is_added_when_the_cache_has_none_and_nothing_was_removed_meanwhile()
    {
        EntityCache cache = new();
        long before = cache.RemovalStamp;

        Assert.True(cache.TryAddGuild(new DiscordGuild { Id = 5, Name = "a" }, before));
        cache.RemoveGuild(6); // another server went: that doesn't keep a server that was not removed out (round 11)
        Assert.True(cache.TryAddGuild(new DiscordGuild { Id = 7, Name = "b" }, before));
        Assert.False(cache.TryAddGuild(new DiscordGuild { Id = 6, Name = "c" }, before)); // the removed server itself stays out
        Assert.True(cache.TryAddGuild(new DiscordGuild { Id = 6, Name = "c" }, cache.RemovalStamp));

        Assert.True(cache.TryGetGuild(5, out _));
        Assert.True(cache.TryGetGuild(7, out _));
    }

    [Fact]
    public void A_read_server_is_stored_unless_a_server_was_removed_since_the_stamp()
    {
        EntityCache cache = new();
        long before = cache.RemovalStamp;
        long changesBefore = cache.ChangeStamp(5);
        DiscordGuild first = new() { Id = 5, Name = "a" };

        Assert.Same(first, cache.UpsertRestGuild(first, before, changesBefore));
        Assert.True(cache.TryGetGuild(5, out _));

        cache.RemoveGuild(5);
        DiscordGuild late = new() { Id = 5, Name = "late" };

        Assert.Same(late, cache.UpsertRestGuild(late, before, changesBefore)); // returned as it is
        Assert.False(cache.TryGetGuild(5, out _));
    }

    [Fact]
    public void A_raw_mode_cache_stores_no_listed_or_read_server()
    {
        EntityCache cache = new() { Disabled = true };

        Assert.False(cache.TryAddGuild(new DiscordGuild { Id = 5, Name = "a" }, cache.RemovalStamp));
        cache.UpsertRestGuild(new DiscordGuild { Id = 5, Name = "a" }, cache.RemovalStamp, cache.ChangeStamp(5));

        Assert.False(cache.TryGetGuild(5, out _));
    }

    // ---- R-3: Discord's 404 for "not a member" is not an Error in the log ----

    private List<LogMessage> CollectRestLogs()
    {
        List<LogMessage> logs = [];
        _rest.Logger.Logged += (_, message) => { lock (logs) logs.Add(message); };
        return logs;
    }

    private static HttpResponseMessage Status(HttpStatusCode code) => new(code) { Content = new StringContent("""{"code":10007,"message":"Unknown Member"}""", Encoding.UTF8, "application/json") };

    [Fact]
    public async Task A_member_check_for_someone_who_is_not_in_the_server_logs_no_error()
    {
        List<LogMessage> logs = CollectRestLogs();
        using DiscordBot bot = Bot(Builder());
        _rest.Handler.Respond = _ => Status(HttpStatusCode.NotFound);

        bool has = await bot.MemberHasRoleAsync("1", UserId, RoleId);

        Assert.False(has);
        lock (logs)
        {
            Assert.DoesNotContain(logs, m => m.Level >= LogLevel.Information);
            Assert.Contains(logs, m => m.Level == LogLevel.Debug && m.Message.Contains("HTTP 404 on GET", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Other_failures_and_other_callers_still_log_an_error()
    {
        List<LogMessage> logs = CollectRestLogs();
        using DiscordBot bot = Bot(Builder());

        // A 404 for a caller that doesn't take it as an answer is still an error
        _rest.Handler.Respond = _ => Status(HttpStatusCode.NotFound);
        await Assert.ThrowsAsync<HttpRequestException>(async () => await bot.GetMemberAsync("1", UserId));
        lock (logs) Assert.Single(logs, m => m.Level == LogLevel.Error && m.Message.Contains("HTTP 404 on GET", StringComparison.Ordinal));

        // A 403 for the member check is one too
        _rest.Handler.Respond = _ => Status(HttpStatusCode.Forbidden);
        await Assert.ThrowsAsync<HttpRequestException>(() => bot.MemberHasRoleAsync("1", UserId, RoleId));
        lock (logs) Assert.Single(logs, m => m.Level == LogLevel.Error && m.Message.Contains("HTTP 403 on GET", StringComparison.Ordinal));
    }

    // ---- R-4: a server left while offline also leaves the command registry ----

    private static bool Known(object registry, ulong guildId) => ((System.Collections.IDictionary)registry.GetType().GetField("_guilds", Private)!.GetValue(registry)!).Contains(guildId);

    private static void EndSession(GatewayClient gateway) => typeof(GatewayClient).GetMethod("EndSession", Private)!.Invoke(gateway, null);

    private static void Arrive(DiscordBot bot)
    {
        CoreReflection.Dispatch(bot, "GUILD_CREATE", Json.Parse("""{"id":"5","name":"five"}"""));
        CoreReflection.Dispatch(bot, "GUILD_CREATE", Json.Parse("""{"id":"6","name":"six"}"""));
        Assert.True(Known(CoreReflection.Field(bot, "_commandRegistry")!, 5));
        Assert.Equal(2, bot.IndexedServerCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_new_session_of_the_single_gateway_forgets_its_servers_in_the_command_registry(bool raw)
    {
        using DiscordBot bot = Bot(raw ? Builder().WithRawMode() : Builder());
        Arrive(bot);

        EndSession((GatewayClient)CoreReflection.Field(bot, "_gateway")!);

        object registry = CoreReflection.Field(bot, "_commandRegistry")!;
        Assert.False(Known(registry, 5));
        Assert.False(Known(registry, 6));
        Assert.Equal(0, bot.IndexedServerCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_session_of_a_shard_forgets_its_servers_in_the_command_registry(bool raw)
    {
        using FakeGateway server = new();
        _rest.Handler.Respond = request => Ok(request.RequestUri!.AbsolutePath.EndsWith("/gateway/bot", StringComparison.Ordinal)
            ? """{"url":"wss://gateway.discord.gg","shards":1,"session_start_limit":{"total":1000,"remaining":1000,"reset_after":60000,"max_concurrency":16}}"""
            : "[]");
        DiscordBot.Builder builder = Builder().WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false);
        DiscordBot bot = Bot(raw ? builder.WithRawMode() : builder);
        try
        {
            await bot.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
            _ = await server.NextConnectionAsync();
            Arrive(bot);

            EndSession(((ShardManager)CoreReflection.Field(bot, "_shardManager")!).GetShard(0)!.Gateway);

            object registry = CoreReflection.Field(bot, "_commandRegistry")!;
            Assert.False(Known(registry, 5));
            Assert.False(Known(registry, 6));
            Assert.Equal(0, bot.IndexedServerCount);
        }
        finally
        {
            await Record.ExceptionAsync(() => bot.StopAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            await bot.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_reshard_forgets_the_servers_in_the_command_registry()
    {
        using FakeGateway server = new();
        _rest.Handler.Respond = request => Ok(request.RequestUri!.AbsolutePath.EndsWith("/gateway/bot", StringComparison.Ordinal)
            ? """{"url":"wss://gateway.discord.gg","shards":1,"session_start_limit":{"total":1000,"remaining":1000,"reset_after":60000,"max_concurrency":16}}"""
            : "[]");
        DiscordBot bot = Bot(Builder().WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        try
        {
            await bot.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
            _ = await server.NextConnectionAsync();
            Arrive(bot);

            await bot.RestartWithShardCountAsync(2, force: true).WaitAsync(TimeSpan.FromSeconds(30));

            object registry = CoreReflection.Field(bot, "_commandRegistry")!;
            Assert.False(Known(registry, 5));
            Assert.False(Known(registry, 6));
        }
        finally
        {
            await Record.ExceptionAsync(() => bot.StopAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            await bot.DisposeAsync();
        }
    }

    // ---- R-5: a role read for a server that isn't cached is bound to this bot, and has no stand-in in raw mode ----

    [Fact]
    public async Task A_role_of_a_server_that_is_not_cached_gets_a_stand_in_server_bound_to_this_bot()
    {
        using DiscordBot bot = Bot(Builder());
        _rest.Handler.Respond = _ => Ok(Json.Role);

        DiscordRole? role = await bot.CreateRoleAsync(5UL, "Mods");

        Assert.Equal(5UL, role!.Guild.Id);
        Assert.Same(bot.ContextOperations, role.Guild.Origin);
        Assert.False(bot.CacheForTests.TryGetRole(role.Id, out _)); // no cached server: nothing kept
    }

    [Fact]
    public async Task A_role_of_a_cached_server_has_that_server_and_is_kept()
    {
        using DiscordBot bot = Bot(Builder());
        bot.CacheForTests.UpsertGuild(new DiscordGuild { Id = 5, Name = "g" });
        _rest.Handler.Respond = _ => Ok(Json.Role);

        DiscordRole? role = await bot.CreateRoleAsync(5UL, "Mods");

        Assert.True(bot.CacheForTests.TryGetGuild(5, out DiscordGuild guild));
        Assert.Same(guild, role!.Guild);
        Assert.True(bot.CacheForTests.TryGetRole(role.Id, out _));
    }

    [Fact]
    public async Task In_raw_mode_a_role_has_no_stand_in_server_and_nothing_is_kept()
    {
        using DiscordBot bot = Bot(Builder().WithRawMode());
        _rest.Handler.Respond = _ => Ok(Json.Role);

        DiscordRole? created = await bot.CreateRoleAsync(5UL, "Mods");
        DiscordRole? modified = await bot.ModifyRoleAsync("5", RoleId, name: "Mods");

        Assert.NotNull(created);
        Assert.Null(created.Guild); // as every other entity in raw mode: no server to act through
        Assert.Null(modified!.Guild);
    }

    [Fact]
    public async Task A_role_of_a_server_of_another_shard_is_not_kept()
    {
        using DiscordBot bot = Bot(Sharded());
        _rest.Handler.Respond = _ => Ok(Json.Role);

        DiscordRole? role = await bot.CreateRoleAsync(Foreign, "Mods");

        Assert.Equal(Foreign, role!.Guild.Id);
        Assert.Same(bot.ContextOperations, role.Guild.Origin);
        Assert.False(bot.CacheForTests.TryGetRole(role.Id, out _));
        Assert.Empty(bot.CacheForTests.LiveGuilds);
    }

    // ---- R-7: a late reply from the window before doesn't move the end of the current window ----

    private static HttpResponseMessage Limits(int limit, int remaining, double resetAfter)
    {
        HttpResponseMessage response = new(HttpStatusCode.OK);
        response.Headers.Add("X-RateLimit-Limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        response.Headers.Add("X-RateLimit-Remaining", remaining.ToString(System.Globalization.CultureInfo.InvariantCulture));
        response.Headers.Add("X-RateLimit-Reset-After", resetAfter.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }

    [Fact]
    public async Task A_late_reply_from_the_window_before_does_not_let_the_next_window_pass_more_than_its_limit()
    {
        // Discord's windows: W1 = [0, 5), W2 = [5, 10), limit 5
        ShardingTestClock clock = new();
        RateLimitBucket bucket = new("b", "/channels/:major/messages", clock);
        await bucket.UpdateFromHeadersAsync(Limits(5, 4, 5)); // call 1, answered at once
        for (int i = 0; i < 4; i++) await bucket.AcquireSlotAsync(CancellationToken.None); // calls 2 to 5, counted here
        clock.Advance(TimeSpan.FromSeconds(5));
        await bucket.AcquireSlotAsync(CancellationToken.None); // call 6 starts W2, which ends at 10

        // Call 5 was sent at 4.95; its reply, which says 0 left and 0.05 s to the reset, is read at 5.05
        clock.Advance(TimeSpan.FromSeconds(0.05));
        await bucket.UpdateFromHeadersAsync(Limits(5, 0, 0.05));

        Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(4.95), bucket.GetInfo().ResetAt);

        // Past the reply's own reset, still inside W2: the slots left must not be a fresh set of five
        clock.Advance(TimeSpan.FromSeconds(0.06));
        using CancellationTokenSource stop = new();
        int throughAtOnce = 0;
        List<Task> parked = [];
        for (int i = 0; i < 10; i++)
        {
            ValueTask<(DateTimeOffset WindowEnd, bool Waited)> slot = bucket.AcquireSlotAsync(stop.Token);
            if (!slot.IsCompleted)
            {
                parked.Add(slot.AsTask()); // waiting for the end of W2, on the clock the test holds
                break;
            }
            throughAtOnce++;
        }

        Assert.True(throughAtOnce + 1 <= 5, $"{throughAtOnce + 1} calls in one window of limit 5.");
        stop.Cancel();
        foreach (Task waiting in parked) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_reply_from_the_current_window_still_moves_its_end_a_little()
    {
        ShardingTestClock clock = new();
        RateLimitBucket bucket = new("b", "/channels/:major/messages", clock);
        await bucket.UpdateFromHeadersAsync(Limits(5, 4, 5));
        clock.Advance(TimeSpan.FromSeconds(5));
        await bucket.AcquireSlotAsync(CancellationToken.None); // W2: ends at 10
        clock.Advance(TimeSpan.FromSeconds(0.5));

        // Discord says this window ends 0.05 s before this bucket thought: that is the same window, and is taken
        await bucket.UpdateFromHeadersAsync(Limits(5, 3, 4.45));

        Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(4.45), bucket.GetInfo().ResetAt);
    }

    // ---- R-8: the members of a chunk are bound to the bot and have its server when a handler sees them ----

    private sealed class ChunkWatch : IDisposable
    {
        public readonly List<(DiscordGuild? EventGuild, DiscordGuild MemberGuild, object? MemberOrigin)> Seen = [];
        private readonly EventHandler<GuildMembersChunkEvent> _handler;

        public ChunkWatch()
        {
            _handler = (_, e) =>
            {
                lock (Seen)
                {
                    foreach (DiscordMember member in e.Members) Seen.Add((e.Guild, member.Guild, member.Origin));
                }
            };
            DiscordEvents.GuildMembersChunk += _handler;
        }

        public void Dispose() => DiscordEvents.GuildMembersChunk -= _handler;
    }

    private static GuildMembersChunkEvent Chunk(ulong guildId)
        => new() { GuildId = guildId, Members = [JsonSerializer.Deserialize<DiscordMember>(Json.Member, Json.Options)!], ChunkIndex = 0, ChunkCount = 2 };

    [Fact]
    public void A_chunk_handler_sees_members_of_this_bots_cached_server_bound_to_this_bot()
    {
        using ChunkWatch watch = new();
        using DiscordBot bot = Bot(Builder());
        bot.CacheForTests.UpsertGuild(new DiscordGuild { Id = 5, Name = "five" });

        CoreReflection.Call(bot, "OnGuildMembersChunk", null, Chunk(5));

        lock (watch.Seen)
        {
            (DiscordGuild? eventGuild, DiscordGuild memberGuild, object? origin) = Assert.Single(watch.Seen);
            Assert.True(bot.CacheForTests.TryGetGuild(5, out DiscordGuild cached));
            Assert.Same(cached, memberGuild);
            Assert.Same(cached, eventGuild);
            Assert.Equal("five", memberGuild.Name);
            Assert.Same(bot.ContextOperations, origin);
        }
    }

    [Fact]
    public void A_chunk_handler_sees_members_of_a_server_that_is_not_cached_bound_to_this_bot_with_a_server_of_this_bot()
    {
        using ChunkWatch watch = new();
        using DiscordBot bot = Bot(Builder());

        CoreReflection.Call(bot, "OnGuildMembersChunk", null, Chunk(5));

        lock (watch.Seen)
        {
            (DiscordGuild? eventGuild, DiscordGuild memberGuild, object? origin) = Assert.Single(watch.Seen);
            Assert.Same(bot.ContextOperations, origin);
            Assert.NotNull(eventGuild);
            Assert.Equal(5UL, eventGuild.Id);
            Assert.Same(bot.ContextOperations, eventGuild.Origin);
            // The members have the event's stand-in as their Guild, as GuildMembersChunkEvent.Guild says, not the gateway's unbound placeholder
            Assert.Same(eventGuild, memberGuild);
        }
    }
}

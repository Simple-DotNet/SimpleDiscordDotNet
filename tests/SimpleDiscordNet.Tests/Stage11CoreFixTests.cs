using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Primitives;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Statistics;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round-11 fixes in the bot's REST members, the entity cache and the interaction handler. No test here waits on real time:
/// the stubs answer at once, an event "arrives while the call is on its way" from inside the stub's answer, and the few
/// waits are on signals or on the tasks the bot tracks, with a 30 s limit so a failure ends the test rather than hanging it.
/// </summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage11CoreFixTests : IDisposable
{
    private const string RoleId = "41771983423143936";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    // 1 << 22: shard (id >> 22) % 2 = 1 of 2, a shard a process built with WithSharding(0, 2) doesn't run; server 1 is shard 0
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

    private static string GuildJson(ulong id, string name, bool withRole = false)
        => $"{{\"id\":\"{id}\",\"name\":\"{name}\"" + (withRole ? $",\"roles\":[{Json.Role}]" : string.Empty) + "}";

    private static string ChannelJson(ulong id, ulong guild, string name = "general") => $"{{\"id\":\"{id}\",\"guild_id\":\"{guild}\",\"type\":0,\"name\":\"{name}\"}}";

    private static DiscordChannel Channel(ulong id, ulong guild) => JsonSerializer.Deserialize<DiscordChannel>(ChannelJson(id, guild), Json.Options)!;

    private static DiscordRole Role() => JsonSerializer.Deserialize<DiscordRole>(Json.Role, Json.Options)!;

    private static DiscordGuild Guild(ulong id, string name = "g", params DiscordRole[] roles) => new() { Id = id, Name = name, Roles = roles.Length == 0 ? null : roles };

    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    // ---- R-1: the roles of a server that is returned and not kept name that server ----

    [Theory]
    [InlineData("read", true)]
    [InlineData("read", false)]
    [InlineData("changed", true)]
    [InlineData("changed", false)]
    public async Task The_roles_of_a_server_this_process_does_not_run_name_the_returned_server_and_it_is_bound(string call, bool foreignShard)
    {
        // A foreign shard keeps nothing; the second case is an own-shard server that was removed while the read was on the way
        using DiscordBot bot = Bot(Sharded());
        ulong id = foreignShard ? Foreign : Own;
        _rest.Handler.Respond = _ =>
        {
            if (!foreignShard) bot.CacheForTests.RemoveGuild(777); // GUILD_DELETE of a server: the answer isn't stored
            return Ok(GuildJson(id, "g", withRole: true));
        };

        DiscordGuild? guild = call == "read"
            ? await bot.GetGuildAsync(id)
            : await bot.ModifyGuildAsync(id, name: "g");

        Assert.False(bot.CacheForTests.TryGetGuild(id, out _));
        DiscordRole role = Assert.Single(guild!.Roles!);
        Assert.Same(guild, role.Guild);
        Assert.Same(bot.ContextOperations, guild.Origin);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task In_raw_mode_the_roles_of_a_returned_server_have_no_Guild(bool foreignShard)
    {
        using DiscordBot bot = Bot(Sharded().WithRawMode());
        ulong id = foreignShard ? Foreign : Own;
        _rest.Handler.Respond = _ => Ok(GuildJson(id, "g", withRole: true));

        DiscordGuild? guild = await bot.GetGuildAsync(id);

        Assert.Null(Assert.Single(guild!.Roles!).Guild);
    }

    [Fact]
    public async Task The_roles_of_a_kept_server_still_name_the_cached_server()
    {
        using DiscordBot bot = Bot(Builder());
        _rest.Handler.Respond = _ => Ok(GuildJson(Own, "g", withRole: true));

        DiscordGuild? guild = await bot.GetGuildAsync(Own);

        Assert.True(bot.CacheForTests.TryGetGuild(Own, out DiscordGuild cached));
        Assert.Same(cached, guild);
        Assert.Same(cached, Assert.Single(guild!.Roles!).Guild);
    }

    // ---- R-2: a server read from Discord is not stored over an event of that server that came during the read ----

    [Theory]
    [InlineData("read")]
    [InlineData("changed")]
    public async Task A_server_read_before_a_GUILD_UPDATE_does_not_put_the_old_name_back(string call)
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(Own, "old"));
        _rest.Handler.Respond = _ =>
        {
            cache.UpsertGuild(Guild(Own, "renamed")); // GUILD_UPDATE
            return Ok(GuildJson(Own, "old"));
        };

        DiscordGuild? result = call == "read"
            ? await bot.GetGuildAsync(Own, useCache: false)
            : await bot.ModifyGuildAsync(Own, description: "d");

        Assert.True(cache.TryGetGuild(Own, out DiscordGuild cached));
        Assert.Equal("renamed", cached.Name);
        Assert.Same(cached, result); // the caller gets the cached server, which is newer than the answer
    }

    [Theory]
    [InlineData("read")]
    [InlineData("changed")]
    public async Task A_server_read_before_a_role_delete_does_not_bring_the_role_back(string call)
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(Own, "g", Role()));
        _rest.Handler.Respond = _ =>
        {
            cache.RemoveRole(Own, ulong.Parse(RoleId)); // GUILD_ROLE_DELETE
            return Ok(GuildJson(Own, "g", withRole: true));
        };

        if (call == "read") await bot.GetGuildAsync(Own, useCache: false);
        else await bot.ModifyGuildAsync(Own, description: "d");

        Assert.False(cache.TryGetRole(ulong.Parse(RoleId), out _));
        Assert.True(cache.TryGetGuild(Own, out DiscordGuild cached));
        Assert.DoesNotContain(cached.Roles ?? [], r => r.Id == ulong.Parse(RoleId));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("changed")]
    public async Task A_server_read_before_a_role_create_does_not_drop_the_new_role(string call)
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(Own, "g", new DiscordRole { Id = 100, Name = "a" }));
        _rest.Handler.Respond = _ =>
        {
            cache.UpsertRole(Own, new DiscordRole { Id = 101, Name = "b" }); // GUILD_ROLE_CREATE
            return Ok($"{{\"id\":\"{Own}\",\"name\":\"g\",\"roles\":[{{\"id\":\"100\",\"name\":\"a\"}}]}}");
        };

        if (call == "read") await bot.GetGuildAsync(Own, useCache: false);
        else await bot.ModifyGuildAsync(Own, description: "d");

        Assert.True(cache.TryGetGuild(Own, out DiscordGuild cached));
        Assert.Contains(cached.Roles!, r => r.Id == 101);
        Assert.True(cache.TryGetRole(101, out _));
    }

    [Fact]
    public async Task A_server_that_was_not_cached_and_whose_GUILD_CREATE_came_during_the_read_is_not_replaced_by_the_answer()
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        _rest.Handler.Respond = _ =>
        {
            cache.UpsertGuild(Guild(Own, "from the event"));
            return Ok(GuildJson(Own, "from the read"));
        };

        DiscordGuild? result = await bot.GetGuildAsync(Own);

        Assert.True(cache.TryGetGuild(Own, out DiscordGuild cached));
        Assert.Equal("from the event", cached.Name);
        Assert.Same(cached, result);
    }

    [Fact]
    public async Task A_server_read_with_no_event_meanwhile_is_stored_and_merged()
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(Own, "old"));
        _rest.Handler.Respond = _ => Ok(GuildJson(Own, "fresh"));

        DiscordGuild? result = await bot.GetGuildAsync(Own, useCache: false);

        Assert.True(cache.TryGetGuild(Own, out DiscordGuild cached));
        Assert.Equal("fresh", cached.Name);
        Assert.Same(cached, result);
    }

    [Fact]
    public void An_answer_for_a_server_that_an_event_changed_is_returned_as_read_when_the_cache_has_no_such_server()
    {
        EntityCache cache = new();
        long removals = cache.RemovalStamp;
        long changes = cache.ChangeStamp(5);
        cache.UpsertGuild(Guild(5, "g"));
        cache.RemoveGuild(5); // the server went again
        DiscordGuild read = new() { Id = 5, Name = "read", Roles = [new DiscordRole { Id = 100, Name = "a" }] };

        DiscordGuild result = cache.UpsertRestGuild(read, cache.RemovalStamp, changes);

        Assert.Same(read, result);
        Assert.False(cache.TryGetGuild(5, out _));
        Assert.Same(read, read.Roles![0].Guild);
        Assert.Equal(removals + 1, cache.RemovalStamp);
    }

    // ---- R-3: a channel the cache didn't hold, deleted while it was read, is not stored ----

    [Fact]
    public async Task A_channel_the_cache_did_not_hold_that_an_event_deleted_during_its_read_is_not_stored()
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(5));
        _rest.Handler.Respond = _ =>
        {
            cache.RemoveChannel(5, 10); // CHANNEL_DELETE, which found nothing to remove
            return Ok(ChannelJson(10, 5));
        };

        DiscordChannel? read = await bot.GetChannelAsync(10UL);

        Assert.NotNull(read); // the caller still gets what Discord said
        Assert.False(cache.TryGetChannel(10, out _));
        Assert.Empty(cache.GetLiveChannels(5) ?? []);
    }

    [Fact]
    public async Task A_thread_the_cache_did_not_hold_that_a_thread_delete_removed_during_its_read_is_not_stored()
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(5));
        _rest.Handler.Respond = _ =>
        {
            cache.RemoveChannel(5, 11);
            return Ok(ChannelJson(11, 5, "a thread"));
        };

        await bot.GetChannelAsync(11UL);

        Assert.False(cache.TryGetChannel(11, out _));
    }

    [Fact]
    public async Task A_channel_the_cache_did_not_hold_is_not_stored_when_anything_in_the_cache_changed_meanwhile()
    {
        // The price of not knowing the server before the call: a change of any server in the cache keeps the answer out
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(5));
        cache.UpsertGuild(Guild(6));
        _rest.Handler.Respond = _ =>
        {
            cache.UpsertChannel(6, Channel(60, 6));
            return Ok(ChannelJson(10, 5));
        };

        DiscordChannel? read = await bot.GetChannelAsync(10UL);

        Assert.NotNull(read);
        Assert.False(cache.TryGetChannel(10, out _));
    }

    [Fact]
    public void The_change_figure_of_the_whole_cache_moves_with_every_server_stamp_and_with_a_reset()
    {
        EntityCache cache = new();
        long start = cache.AnyChangeStamp;
        cache.UpsertGuild(Guild(5));
        long afterGuild = cache.AnyChangeStamp;
        cache.UpsertChannel(5, Channel(10, 5));
        long afterChannel = cache.AnyChangeStamp;
        cache.ResetAll();

        Assert.True(afterGuild > start);
        Assert.True(afterChannel > afterGuild);
        Assert.True(cache.AnyChangeStamp > afterChannel);
        // A read of it, or a REST write, doesn't move it
        long before = cache.AnyChangeStamp;
        cache.UpsertGuild(Guild(5));
        long stored = cache.AnyChangeStamp;
        Assert.False(cache.UpsertRestChannelUnlessChanged(5, Channel(10, 5), before)); // the guild upsert moved it
        Assert.True(cache.UpsertRestChannelUnlessChanged(5, Channel(10, 5), stored));
        Assert.Equal(stored, cache.AnyChangeStamp);
    }

    // ---- R-4: the preload and a server removed while the list was read ----

    [Fact]
    public async Task A_removal_of_another_server_while_the_list_is_read_does_not_stop_the_preload_keeping_the_others()
    {
        using DiscordBot bot = Bot(Builder().WithPreloadOnStart(guilds: true, channels: false, members: false));
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(99, "gone"));
        _rest.Handler.Respond = _ =>
        {
            cache.RemoveGuild(99); // GUILD_DELETE of a server that isn't listed
            return Ok($"[{GuildJson(7, "a")},{GuildJson(8, "b")}]");
        };

        await Preload(bot);

        Assert.True(cache.TryGetGuild(7, out _));
        Assert.True(cache.TryGetGuild(8, out _));
    }

    [Fact]
    public async Task A_listed_server_that_was_removed_while_the_list_was_read_stays_out_and_its_channels_are_not_read()
    {
        List<LogMessage> logs = [];
        using DiscordBot bot = Bot(Builder().WithPreloadOnStart(guilds: true, channels: true, members: false));
        Field<NativeLogger>(bot, "_logger").Logged += (_, m) => { lock (logs) logs.Add(m); };
        EntityCache cache = bot.CacheForTests;
        _rest.Handler.Respond = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/users/@me/guilds", StringComparison.Ordinal))
            {
                cache.RemoveGuild(8); // GUILD_DELETE of a listed server: the list may be older than it
                return Ok($"[{GuildJson(7, "a")},{GuildJson(8, "b")},{GuildJson(9, "c")}]");
            }
            return Ok(path.EndsWith("/channels", StringComparison.Ordinal) ? "[]" : "{}");
        };

        await Preload(bot);

        Assert.True(cache.TryGetGuild(7, out _));
        Assert.False(cache.TryGetGuild(8, out _)); // the removed server itself stays out
        Assert.True(cache.TryGetGuild(9, out _));
        Assert.Equal(1, Requests("/guilds/7/channels"));
        Assert.Equal(0, Requests("/guilds/8/channels"));
        Assert.Equal(1, Requests("/guilds/9/channels"));
        lock (logs) Assert.Single(logs, m => m.Level == LogLevel.Information && m.Message.Contains("preload", StringComparison.OrdinalIgnoreCase) && m.Message.Contains('1', StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_cache_reset_while_the_list_is_read_keeps_every_listed_server_out()
    {
        using DiscordBot bot = Bot(Builder().WithPreloadOnStart(guilds: true, channels: false, members: false));
        EntityCache cache = bot.CacheForTests;
        _rest.Handler.Respond = _ =>
        {
            cache.ResetAll(); // a session reset
            return Ok($"[{GuildJson(7, "a")},{GuildJson(8, "b")}]");
        };

        await Preload(bot);

        Assert.False(cache.TryGetGuild(7, out _));
        Assert.False(cache.TryGetGuild(8, out _));
    }

    [Fact]
    public void A_server_is_removed_since_a_stamp_only_when_it_or_the_whole_cache_was()
    {
        EntityCache cache = new();
        long stamp = cache.RemovalStamp;

        cache.RemoveGuild(6);

        Assert.True(cache.WasRemovedSince(6, stamp));
        Assert.False(cache.WasRemovedSince(7, stamp));
        Assert.False(cache.WasRemovedSince(6, cache.RemovalStamp)); // read after its removal

        cache.ResetAll();

        Assert.True(cache.WasRemovedSince(7, stamp));
        Assert.True(cache.WasRemovedSince(6, stamp));
        Assert.False(cache.WasRemovedSince(7, cache.RemovalStamp));
    }

    private static async Task Preload(DiscordBot bot)
        => await (Task)typeof(DiscordBot).GetMethod("PreloadAsync", Private)!.Invoke(bot, [CancellationToken.None])!;

    // ---- R-5: an interaction in a server the cache doesn't hold ----

    private const string ResolvedMember = "{\"nick\":\"Nick\",\"roles\":[\"" + RoleId + "\"],\"joined_at\":\"2015-04-26T06:26:56.936000+00:00\"}";

    private static string InteractionJson()
        => "{\"id\":\"1\",\"token\":\"t\",\"application_id\":\"2\",\"type\":2,\"guild_id\":\"3\",\"channel_id\":\"4\",\"member\":" + Json.Member
         + ",\"data\":{\"name\":\"x\",\"type\":1,\"resolved\":{\"users\":{\"80351110224678912\":" + Json.User + "},"
         + "\"members\":{\"80351110224678912\":" + ResolvedMember + "},\"roles\":{\"" + RoleId + "\":" + Json.Role + "}}}}";

    /// <summary>The interaction as the gateway parses it, as a ping so that no command handler runs, and what the bot does to it.</summary>
    private static InteractionCreateEvent Interaction(DiscordBot bot)
    {
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options);
        InteractionCreateEvent? received = null;
        gateway.InteractionCreate += (_, e) => received = e;
        gateway.HandleDispatch("INTERACTION_CREATE", Json.Parse(InteractionJson()));
        InteractionCreateEvent ping = Assert.IsType<InteractionCreateEvent>(received) with { Type = InteractionType.Ping };
        bot.OnInteractionCreate(null, ping);
        return ping;
    }

    [Fact]
    public void An_interaction_in_a_server_the_cache_does_not_hold_gives_its_member_and_resolved_entities_one_stand_in_bound_to_the_bot()
    {
        using DiscordBot bot = Bot(Builder());

        InteractionCreateEvent e = Interaction(bot);

        DiscordGuild standIn = e.Member!.Guild;
        Assert.Equal(3UL, standIn.Id);
        Assert.Same(bot.ContextOperations, standIn.Origin);
        Assert.Same(standIn, e.Data!.Resolved!.Members!.Values.Single().Guild);
        Assert.Same(standIn, e.Data.Resolved.Roles!.Values.Single().Guild);
        Assert.False(bot.CacheForTests.TryGetGuild(3, out _)); // nothing was cached for it
    }

    [Fact]
    public void An_interaction_in_a_cached_server_gives_its_member_and_resolved_entities_that_server()
    {
        using DiscordBot bot = Bot(Builder());
        bot.CacheForTests.UpsertGuild(Guild(3));

        InteractionCreateEvent e = Interaction(bot);

        Assert.True(bot.CacheForTests.TryGetGuild(3, out DiscordGuild cached));
        Assert.Same(cached, e.Member!.Guild);
        Assert.Same(cached, e.Data!.Resolved!.Members!.Values.Single().Guild);
        Assert.Same(cached, e.Data.Resolved.Roles!.Values.Single().Guild);
    }

    [Fact]
    public void In_raw_mode_the_roles_an_interaction_names_have_no_Guild_and_its_members_carry_an_unbound_stand_in()
    {
        using DiscordBot bot = Bot(Builder().WithRawMode());

        InteractionCreateEvent e = Interaction(bot);

        Assert.Null(e.Data!.Resolved!.Roles!.Values.Single().Guild);
        Assert.Equal(3UL, e.Member!.Guild.Id);
        Assert.Null(e.Member.Guild.Origin);
        Assert.Same(bot.ContextOperations, e.Member.Origin); // the member's own helpers still act through this bot
    }

    // ---- R-6: a shard that is wired while the presence changes ends on the newer presence ----

    /// <summary>
    /// Holds what is posted to it until the test runs it, so that the order of two steps that race in real life is fixed.
    /// Once it has been run, whatever is posted to it later goes to the thread pool, as it would with no context at all.
    /// </summary>
    private sealed class QueueContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        private bool _released;

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_queue)
            {
                if (!_released)
                {
                    _queue.Enqueue((d, state));
                    return;
                }
            }
            ThreadPool.QueueUserWorkItem(static s => s.Callback(s.State), (Callback: d, State: state), preferLocal: false);
        }

        public void RunQueued()
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) item;
                lock (_queue)
                {
                    if (!_queue.TryDequeue(out item))
                    {
                        _released = true;
                        return;
                    }
                }
                item.Callback(item.State);
            }
        }
    }

    [Fact]
    public async Task A_shard_wired_while_the_presence_changes_logs_in_with_the_newer_presence()
    {
        using FakeGateway server = new();
        DiscordBot bot = Bot(Builder().WithShards(1).WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        try
        {
            await bot.SetPresenceAsync("dnd", [BotActivity.Game("older")]).WaitAsync(Limit);
            ShardManager shards = Field<ShardManager>(bot, "_shardManager");
            // Added after the bot's own handler: it runs once the shard is wired, before the presence task the wiring started
            Task? newer = null;
            shards.ShardCreated += _ => newer = bot.SetPresenceAsync("idle", [BotActivity.Game("newer")]);

            // The shard is created, wired and given the newer presence on this thread, and the presence task the wiring
            // started (it first yields to the context it was started in) runs only after that, as the case that went wrong
            QueueContext context = new();
            Task starting;
            SynchronizationContext? before = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                starting = shards.StartShardAsync(0, 1);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(before);
            }
            Assert.NotNull(newer);
            await newer.WaitAsync(Limit);
            context.RunQueued();
            // The presence task is one of the tasks the bot tracks
            await Task.WhenAll(Field<ConcurrentDictionary<Task, byte>>(bot, "_fireAndForgetTasks").Keys.ToArray()).WaitAsync(Limit);

            FakeConnection connection = await server.NextConnectionAsync();
            await connection.HelloAsync();
            JsonElement login = (await connection.ReceiveOpAsync(2)).GetProperty("d");

            Assert.Equal("idle", login.GetProperty("presence").GetProperty("status").GetString());
            await connection.ReadyAsync("session-1", server.ResumeUrl);
            await starting.WaitAsync(Limit);
        }
        finally
        {
            await Record.ExceptionAsync(() => bot.StopAsync().WaitAsync(Limit));
            await bot.DisposeAsync();
        }
    }

    // ---- R-7: the shard of a server while the shard count is not known ----

    [Fact]
    public void While_the_shard_count_is_not_known_a_server_has_ShardId_minus_one_as_GetShardForGuild_has_none()
    {
        // An all-shards bot that has not started doesn't know its count
        using DiscordBot bot = Bot(Builder().WithShards());
        bot.SetServerLabel(Foreign, "client-1");
        Field<StatisticsCollector>(bot, "_stats").OnGatewaySend(Foreign);

        Assert.Null(bot.GetShardForGuild(Foreign));
        Assert.Equal(-1, bot.GetIndexedServer(Foreign)!.ShardId);
        Assert.Equal(-1, bot.GetServerStatistics(Foreign)!.ShardId);
        Assert.Equal(-1, Assert.Single(bot.GetAllServerStatistics()).ShardId);
    }

    [Fact]
    public void When_the_shard_count_is_known_the_server_has_its_shard()
    {
        using DiscordBot bot = Bot(Sharded());
        bot.SetServerLabel(Foreign, "client-1");
        Field<StatisticsCollector>(bot, "_stats").OnGatewaySend(Foreign);

        Assert.Equal(1, bot.GetIndexedServer(Foreign)!.ShardId);
        Assert.Equal(1, bot.GetServerStatistics(Foreign)!.ShardId);
    }
}

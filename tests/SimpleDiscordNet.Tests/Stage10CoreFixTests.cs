using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Primitives;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Sharding;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round-10 fixes in the bot's REST members, the entity cache, the rate limit bucket and the REST client's log lines.
/// No test here waits on real time: the bucket tests use a clock the test moves, the rest answer from a stub or wait on
/// a signal (the tasks the bot tracks), with a 30 s limit so a failure ends the test rather than hanging it.
/// </summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage10CoreFixTests : IDisposable
{
    private const string UserId = "80351110224678912";
    private const string RoleId = "41771983423143936";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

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

    private static DiscordBot.Builder WithMembers() => Builder().WithIntents(DiscordIntents.Guilds | DiscordIntents.GuildMembers);

    private static DiscordBot.Builder Sharded() => Builder().WithSharding(0, 2);

    private static DiscordBot.Builder Coordinator() => Builder().WithDistributedCoordinator("http://127.0.0.1:2/");

    private static DiscordBot.Builder Worker() => Builder().WithDistributedWorker("http://127.0.0.1:1/", "http://127.0.0.1:2/", "worker-1");

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private int Requests(string pathEnd) => _rest.Handler.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith(pathEnd, StringComparison.Ordinal));

    private static string GuildJson(ulong id, string name) => $"{{\"id\":\"{id}\",\"name\":\"{name}\"}}";

    private static string ChannelJson(ulong id, ulong guild, string name = "general") => $"{{\"id\":\"{id}\",\"guild_id\":\"{guild}\",\"type\":0,\"name\":\"{name}\"}}";

    private static DiscordChannel Channel(ulong id, ulong guild, string name = "general") => JsonSerializer.Deserialize<DiscordChannel>(ChannelJson(id, guild, name), Json.Options)!;

    private static DiscordMember Member() => JsonSerializer.Deserialize<DiscordMember>(Json.Member, Json.Options)!;

    private static DiscordRole Role() => JsonSerializer.Deserialize<DiscordRole>(Json.Role, Json.Options)!;

    private static DiscordGuild Guild(ulong id, params DiscordRole[] roles) => new() { Id = id, Name = "g", Roles = roles.Length == 0 ? null : roles };

    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    /// <summary>Waits for every background task the bot tracks (a preload, say) to end.</summary>
    private static Task SettleAsync(DiscordBot bot)
        => Task.WhenAll(Field<ConcurrentDictionary<Task, byte>>(bot, "_fireAndForgetTasks").Keys.ToArray()).WaitAsync(Limit);

    private static async Task StopQuietlyAsync(DiscordBot bot)
    {
        await Record.ExceptionAsync(() => bot.StopAsync().WaitAsync(Limit));
        await bot.DisposeAsync();
    }

    private static void StartLoops(DiscordBot bot) => CoreReflection.Call(bot, "StartLoops");

    // ---- R-1: a coordinator and a worker without a shard run no shard, so they keep no server from REST ----

    [Theory]
    [InlineData("coordinator")]
    [InlineData("worker")]
    public async Task A_node_that_runs_no_shard_reads_servers_channels_and_roles_from_discord_every_time_and_keeps_none(string kind)
    {
        using DiscordBot bot = Bot(kind == "coordinator" ? Coordinator() : Worker());
        string guildName = "old", channelName = "general";
        _rest.Handler.Respond = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/channels", StringComparison.Ordinal)) return Ok($"[{ChannelJson(10, Own, channelName)}]");
            if (path.EndsWith("/roles", StringComparison.Ordinal)) return Ok(request.Method == HttpMethod.Post ? Json.Role : $"[{Json.Role}]");
            return Ok(GuildJson(Own, guildName));
        };

        DiscordGuild? first = await bot.GetGuildAsync(Own);
        guildName = "renamed";
        DiscordGuild? second = await bot.GetGuildAsync(Own);
        IEnumerable<DiscordChannel> firstChannels = await bot.GetGuildChannelsAsync(Own);
        channelName = "renamed";
        IEnumerable<DiscordChannel> secondChannels = await bot.GetGuildChannelsAsync(Own);
        await bot.GetGuildRolesAsync(Own);
        await bot.GetGuildRolesAsync(Own);
        DiscordRole? created = await bot.CreateRoleAsync(Own, "Mods");

        Assert.Equal("old", first!.Name);
        Assert.Equal("renamed", second!.Name);
        Assert.Equal("general", firstChannels.Single().Name);
        Assert.Equal("renamed", secondChannels.Single().Name);
        Assert.Equal(2, Requests($"/guilds/{Own}"));
        Assert.Equal(2, Requests("/channels"));
        Assert.Equal(3, Requests("/roles")); // two reads, and the call that created a role
        Assert.Empty(bot.CacheForTests.LiveGuilds);
        Assert.Null(bot.CacheForTests.GetLiveChannels(Own));
        Assert.False(bot.CacheForTests.TryGetChannel(10, out _));
        Assert.False(bot.CacheForTests.TryGetRole(ulong.Parse(RoleId), out _));
        Assert.Equal(Own, created!.Guild.Id); // a stand-in bound to this bot
    }

    [Fact]
    public void A_distributed_coordinator_and_an_unstarted_worker_run_no_shard_and_the_other_kinds_run_theirs()
    {
        using DiscordBot coordinator = Bot(Coordinator());
        using DiscordBot worker = Bot(Worker());
        using DiscordBot single = Bot(Builder());
        using DiscordBot own = Bot(Sharded());
        using DiscordBot all = Bot(Builder().WithShards());

        Assert.False(RunsShardOf(coordinator, Own));
        Assert.False(RunsShardOf(worker, Own));
        Assert.True(RunsShardOf(single, Own));
        Assert.True(RunsShardOf(own, Own));
        Assert.False(RunsShardOf(own, Foreign)); // another WithSharding process's shard
        Assert.True(RunsShardOf(all, Foreign)); // an all-shards bot runs every shard, before it has read its count too
    }

    /// <summary>The bot's answer, which must be a definite true or false (the old code answered "not known" with null).</summary>
    private static bool RunsShardOf(DiscordBot bot, ulong guildId) => Assert.IsType<bool>(CoreReflection.Call(bot, "RunsShardOf", guildId));

    [Theory]
    [InlineData("other shard")]
    [InlineData("worker without a shard")]
    [InlineData("coordinator")]
    public async Task With_the_members_intent_a_member_of_a_cached_server_this_process_does_not_run_is_read_every_time(string kind)
    {
        // A server of the other shard of a WithSharding(0, 2) process, or any server for a node that runs no shard, that the
        // cache holds anyway (a REST read cached it before, say): its member events don't reach this process
        ulong server = kind == "other shard" ? Foreign : Own;
        using DiscordBot bot = Bot((kind switch { "other shard" => Sharded(), "coordinator" => Coordinator(), _ => Worker() }).WithIntents(DiscordIntents.Guilds | DiscordIntents.GuildMembers));
        bot.CacheForTests.UpsertGuild(Guild(server));
        string current = Json.Member;
        string without = Json.Member.Replace("\"roles\":[\"" + RoleId + "\"]", "\"roles\":[]", StringComparison.Ordinal);
        _rest.Handler.Respond = request => request.RequestUri!.AbsolutePath.Contains("/members/", StringComparison.Ordinal) ? Ok(current) : Ok(GuildJson(server, "g"));

        bool first = await bot.MemberHasRoleAsync(server.ToString(), UserId, RoleId);
        current = without;
        bool second = await bot.MemberHasRoleAsync(server.ToString(), UserId, RoleId);

        Assert.True(first);
        Assert.False(second); // read again, not served from a cache that nothing refreshes
        Assert.False(bot.CacheForTests.TryGetMember(server, ulong.Parse(UserId), out _));
    }

    [Fact]
    public async Task An_all_shards_bot_with_its_count_known_and_no_gateway_yet_keeps_servers_of_every_shard()
    {
        using DiscordBot bot = Bot(Builder().WithShards(4));
        typeof(DiscordBot).GetField("_runningTotal", Private)!.SetValue(bot, 4); // the count the shards will run with is known
        _rest.Handler.Respond = _ => Ok(GuildJson(Foreign, "g"));

        DiscordGuild? first = await bot.GetGuildAsync(Foreign);
        DiscordGuild? second = await bot.GetGuildAsync(Foreign);

        Assert.Same(first, second);
        Assert.Single(_rest.Handler.Requests);
        Assert.Null(bot.GetShardForGuild(Foreign)); // no gateway exists yet, though the bot counts as running the shard
    }

    [Fact]
    public async Task A_server_of_another_shard_that_is_cached_is_not_served_from_the_cache_and_nothing_is_written_to_it()
    {
        using DiscordBot bot = Bot(Sharded());
        EntityCache cache = bot.CacheForTests;
        DiscordRole cachedRole = Role();
        cache.UpsertGuild(Guild(Foreign, cachedRole));
        cache.SetChannels(Foreign, [Channel(10, Foreign, "cached")]);
        _rest.Handler.Respond = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/channels", StringComparison.Ordinal)) return Ok($"[{ChannelJson(11, Foreign, "fresh")}]");
            if (path.EndsWith("/roles", StringComparison.Ordinal))
            {
                string role = Json.Role.Replace("\"Mods\"", "\"Fresh\"", StringComparison.Ordinal);
                return Ok(request.Method == HttpMethod.Post ? role : $"[{role}]");
            }
            return Ok(GuildJson(Foreign, "fresh"));
        };

        DiscordGuild? guild = await bot.GetGuildAsync(Foreign);
        IEnumerable<DiscordChannel> channels = await bot.GetGuildChannelsAsync(Foreign);
        IEnumerable<DiscordRole> roles = await bot.GetGuildRolesAsync(Foreign);
        DiscordRole? created = await bot.CreateRoleAsync(Foreign, "Fresh");

        // Read from Discord, not from the copy the cache happens to hold
        Assert.Equal("fresh", guild!.Name);
        Assert.Equal("fresh", channels.Single().Name);
        Assert.Equal("Fresh", roles.Single().Name);
        Assert.Equal(1, Requests($"/guilds/{Foreign}"));
        Assert.Equal(1, Requests("/channels"));
        // And nothing of it was written into the cache
        Assert.True(cache.TryGetGuild(Foreign, out DiscordGuild cached));
        Assert.Equal("g", cached.Name);
        Assert.Same(cachedRole, Assert.Single(cached.Roles!));
        Assert.Equal("cached", Assert.Single(cache.GetLiveChannels(Foreign)!).Name);
        Assert.False(cache.TryGetChannel(11, out _));
        Assert.Equal(Foreign, created!.Guild.Id);
    }

    [Fact]
    public async Task A_coordinator_does_not_preload_and_says_so_once()
    {
        List<LogMessage> logs = [];
        using DiscordBot bot = Bot(Coordinator().WithPreloadOnStart(guilds: true, channels: true, members: true));
        Field<NativeLogger>(bot, "_logger").Logged += (_, m) => { lock (logs) logs.Add(m); };
        _rest.Handler.Respond = request => Ok(request.RequestUri!.AbsolutePath.EndsWith("/users/@me/guilds", StringComparison.Ordinal) ? $"[{GuildJson(Own, "mine")}]" : "[]");

        StartLoops(bot);
        await SettleAsync(bot); // a preload that was started has ended after this

        Assert.Equal(0, Requests("/users/@me/guilds"));
        Assert.Empty(bot.CacheForTests.LiveGuilds);
        lock (logs) Assert.Single(logs, m => m.Level == LogLevel.Information && m.Message.Contains("preload", StringComparison.Ordinal) && m.Message.Contains("coordinator", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_worker_does_not_preload_when_it_starts_but_once_when_its_first_shard_exists()
    {
        using FakeGateway server = new();
        _rest.Handler.Respond = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/users/@me/guilds", StringComparison.Ordinal)) return Ok($"[{GuildJson(Own, "mine")},{GuildJson(Foreign, "theirs")}]");
            if (path.EndsWith("/channels", StringComparison.Ordinal)) return Ok($"[{ChannelJson(10, Own)}]");
            return Ok("{}");
        };
        DiscordBot bot = Bot(Worker().WithPreloadOnStart(guilds: true, channels: true, members: false).WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        try
        {
            StartLoops(bot);
            await SettleAsync(bot);
            Assert.Equal(0, Requests("/users/@me/guilds")); // no shard yet: nothing it could keep

            ShardManager shards = Field<ShardManager>(bot, "_workerShards");
            await shards.StartShardAsync(0, 2).WaitAsync(Limit); // the coordinator gave it shard 0 of 2
            await SettleAsync(bot);

            Assert.Equal(1, Requests("/users/@me/guilds"));
            EntityCache cache = bot.CacheForTests;
            Assert.True(cache.TryGetGuild(Own, out _)); // shard 0's server
            Assert.False(cache.TryGetGuild(Foreign, out _)); // shard 1 belongs to another worker
            Assert.Single(cache.GetLiveChannels(Own)!);
            Assert.Equal(1, Requests($"/guilds/{Own}/channels"));
            Assert.Equal(0, Requests($"/guilds/{Foreign}/channels"));

            await shards.StartShardAsync(1, 2).WaitAsync(Limit); // a second shard doesn't start a second preload
            await SettleAsync(bot);
            Assert.Equal(1, Requests("/users/@me/guilds"));
        }
        finally
        {
            await StopQuietlyAsync(bot);
        }
    }

    [Fact]
    public async Task The_preload_adds_no_listed_server_that_was_removed_while_the_list_was_read()
    {
        using DiscordBot bot = Bot(Builder().WithPreloadOnStart(guilds: true, channels: false, members: false));
        EntityCache cache = bot.CacheForTests;
        _rest.Handler.Respond = request =>
        {
            // The stamp was taken before the list was asked for, so this removal (GUILD_DELETE of a listed server) is seen. Since
            // round 11 only that server stays out; the removal of an unlisted or another server doesn't matter (Stage11CoreFixTests).
            if (request.RequestUri!.AbsolutePath.EndsWith("/users/@me/guilds", StringComparison.Ordinal)) cache.RemoveGuild(Own);
            return Ok($"[{GuildJson(Own, "mine")}]");
        };

        await (Task)typeof(DiscordBot).GetMethod("PreloadAsync", Private)!.Invoke(bot, [CancellationToken.None])!;

        Assert.False(cache.TryGetGuild(Own, out _)); // left to its GUILD_CREATE
    }

    // ---- R-2: a REST snapshot is not stored over an event that arrived while the call was on its way ----

    [Fact]
    public async Task A_channel_deleted_while_its_read_was_on_the_way_is_not_brought_back()
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(5));
        cache.UpsertChannel(5, Channel(10, 5));
        _rest.Handler.Respond = _ =>
        {
            cache.RemoveChannel(5, 10); // CHANNEL_DELETE
            return Ok(ChannelJson(10, 5));
        };

        DiscordChannel? read = await bot.GetChannelAsync(10UL, useCache: false);

        Assert.NotNull(read); // the caller still gets what Discord said
        Assert.False(cache.TryGetChannel(10, out _));
        Assert.Empty(cache.GetLiveChannels(5)!);
    }

    [Fact]
    public async Task A_channel_read_with_no_event_meanwhile_is_stored()
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(5));
        _rest.Handler.Respond = _ => Ok(ChannelJson(10, 5));

        await bot.GetChannelAsync(10UL);

        Assert.True(cache.TryGetChannel(10, out DiscordChannel stored));
        Assert.Equal(5UL, stored.Guild!.Id);
    }

    [Fact]
    public async Task A_channel_list_read_while_a_channel_was_created_keeps_the_new_channel()
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(5));
        cache.UpsertChannel(5, Channel(10, 5));
        _rest.Handler.Respond = _ =>
        {
            cache.UpsertChannel(5, Channel(11, 5, "new")); // CHANNEL_CREATE
            return Ok($"[{ChannelJson(10, 5)}]"); // the list was made before it
        };

        IEnumerable<DiscordChannel> read = await bot.GetGuildChannelsAsync(5UL, useCache: false);

        Assert.Equal(10UL, read.Single().Id); // the caller gets the list as Discord made it
        Assert.Equal([10UL, 11UL], cache.GetLiveChannels(5)!.ToArray().Select(c => c.Id).Order());
        Assert.True(cache.TryGetChannel(11, out _));
    }

    [Fact]
    public async Task A_channel_list_read_while_the_server_was_removed_and_created_again_does_not_replace_the_new_channels()
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(5));
        _rest.Handler.Respond = _ =>
        {
            // GUILD_DELETE, then GUILD_CREATE with its channels, while the older list is on the way
            cache.RemoveGuild(5);
            cache.UpsertGuild(Guild(5));
            cache.SetChannels(5, [Channel(12, 5, "fresh")], keepThreads: false);
            return Ok($"[{ChannelJson(10, 5, "stale")}]");
        };

        await bot.GetGuildChannelsAsync(5UL, useCache: false);

        Assert.Equal("fresh", Assert.Single(cache.GetLiveChannels(5)!.ToArray()).Name);
        Assert.False(cache.TryGetChannel(10, out _));
    }

    [Fact]
    public async Task A_member_removed_while_its_read_was_on_the_way_is_not_brought_back()
    {
        using DiscordBot bot = Bot(WithMembers());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(1));
        _rest.Handler.Respond = request =>
        {
            if (!request.RequestUri!.AbsolutePath.Contains("/members/", StringComparison.Ordinal)) return Ok(GuildJson(1, "g"));
            cache.RemoveMember(1, ulong.Parse(UserId)); // GUILD_MEMBER_REMOVE
            return Ok(Json.Member);
        };

        DiscordMember? read = await bot.GetMemberAsync("1", UserId, useCache: false);

        Assert.NotNull(read);
        Assert.False(cache.TryGetMember(1, ulong.Parse(UserId), out _));
    }

    [Fact]
    public async Task A_member_read_with_no_event_meanwhile_is_stored()
    {
        using DiscordBot bot = Bot(WithMembers());
        EntityCache cache = bot.CacheForTests;
        cache.UpsertGuild(Guild(1));
        _rest.Handler.Respond = _ => Ok(Json.Member);

        await bot.GetMemberAsync("1", UserId, useCache: false);

        Assert.True(cache.TryGetMember(1, ulong.Parse(UserId), out _));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("create")]
    [InlineData("modify")]
    [InlineData("positions")]
    public async Task A_role_deleted_while_its_read_or_change_was_on_the_way_is_not_added_back(string call)
    {
        using DiscordBot bot = Bot(Builder());
        EntityCache cache = bot.CacheForTests;
        ulong roleId = ulong.Parse(RoleId);
        cache.UpsertGuild(Guild(5, Role()));
        _rest.Handler.Respond = _ =>
        {
            cache.RemoveRole(5, roleId); // GUILD_ROLE_DELETE
            return Ok(call is "list" or "positions" ? $"[{Json.Role}]" : Json.Role);
        };

        switch (call)
        {
            case "list": await bot.GetGuildRolesAsync(5UL, useCache: false); break;
            case "create": await bot.CreateRoleAsync(5UL, "Mods"); break;
            case "modify": await bot.ModifyRoleAsync("5", RoleId, name: "Mods"); break;
            default: await bot.ModifyRolePositionsAsync(5, [new RolePosition(roleId, 1)]); break;
        }

        Assert.False(cache.TryGetRole(roleId, out _));
        Assert.True(cache.TryGetGuild(5, out DiscordGuild guild));
        Assert.Empty(guild.Roles ?? []);
    }

    [Fact]
    public async Task A_role_read_with_no_event_meanwhile_is_stored()
    {
        using DiscordBot bot = Bot(Builder());
        bot.CacheForTests.UpsertGuild(Guild(5));
        _rest.Handler.Respond = _ => Ok($"[{Json.Role}]");

        await bot.GetGuildRolesAsync(5UL);

        Assert.True(bot.CacheForTests.TryGetRole(ulong.Parse(RoleId), out _));
    }

    // The stamp itself, on the cache

    [Fact]
    public void An_event_write_or_removal_of_a_servers_channels_roles_or_members_moves_its_stamp_and_no_other_servers()
    {
        EntityCache cache = new();
        cache.UpsertGuild(Guild(5));
        cache.UpsertGuild(Guild(6));
        (string Name, Action Act)[] changes =
        [
            ("UpsertChannel", () => cache.UpsertChannel(5, Channel(10, 5))),
            ("RemoveChannel", () => cache.RemoveChannel(5, 10)),
            ("SetChannels", () => cache.SetChannels(5, [Channel(11, 5)])),
            ("UpsertMember", () => cache.UpsertMember(5, Member())),
            ("UpsertMembers", () => cache.UpsertMembers(5, [Member()])),
            ("RemoveMember", () => cache.RemoveMember(5, ulong.Parse(UserId))),
            ("SetMembers", () => cache.SetMembers(5, [Member()])),
            ("UpsertRole", () => cache.UpsertRole(5, Role())),
            ("RemoveRole", () => cache.RemoveRole(5, ulong.Parse(RoleId))),
            ("RemoveRole of a role it doesn't hold", () => cache.RemoveRole(5, 99)),
            ("UpsertGuild (GUILD_UPDATE)", () => cache.UpsertGuild(Guild(5))),
            ("RemoveGuild", () => cache.RemoveGuild(5)),
        ];

        foreach ((string name, Action act) in changes)
        {
            long before5 = cache.ChangeStamp(5), before6 = cache.ChangeStamp(6);
            act();
            Assert.True(cache.ChangeStamp(5) != before5, $"{name} didn't move the server's stamp.");
            Assert.True(cache.ChangeStamp(6) == before6, $"{name} moved another server's stamp.");
            if (name == "RemoveGuild") cache.UpsertGuild(Guild(5)); // for what follows
        }
    }

    [Fact]
    public void Resetting_the_cache_moves_every_servers_stamp()
    {
        EntityCache cache = new();
        cache.UpsertGuild(Guild(5));
        cache.UpsertGuild(Guild(6));
        long before5 = cache.ChangeStamp(5), before6 = cache.ChangeStamp(6);

        cache.ResetAll();

        Assert.NotEqual(before5, cache.ChangeStamp(5));
        Assert.NotEqual(before6, cache.ChangeStamp(6));
    }

    [Fact]
    public void A_snapshot_read_before_an_event_is_not_stored_and_one_read_after_it_is()
    {
        EntityCache cache = new();
        cache.UpsertGuild(Guild(5));
        long stamp = cache.ChangeStamp(5);
        cache.UpsertChannel(5, Channel(10, 5)); // an event

        Assert.False(cache.SetChannelsFromRest(5, [Channel(11, 5)], stamp));
        Assert.False(cache.UpsertRestChannel(5, Channel(11, 5), stamp));
        Assert.False(cache.UpsertRestMember(5, Member(), stamp));
        Assert.False(cache.UpsertRestRole(5, Role(), stamp));
        Assert.Equal(10UL, Assert.Single(cache.GetLiveChannels(5)!.ToArray()).Id);
        Assert.False(cache.TryGetMember(5, ulong.Parse(UserId), out _));
        Assert.False(cache.TryGetRole(ulong.Parse(RoleId), out _));

        long after = cache.ChangeStamp(5);
        Assert.True(cache.SetChannelsFromRest(5, [Channel(11, 5)], after));
        Assert.True(cache.UpsertRestMember(5, Member(), after));
        Assert.True(cache.UpsertRestRole(5, Role(), after));
        Assert.Equal(11UL, Assert.Single(cache.GetLiveChannels(5)!.ToArray()).Id);
    }

    [Fact]
    public void Reading_and_storing_snapshots_does_not_move_the_stamp_so_snapshots_read_together_are_all_stored()
    {
        EntityCache cache = new();
        cache.UpsertGuild(Guild(5));
        long stamp = cache.ChangeStamp(5);

        Assert.True(cache.SetChannelsFromRest(5, [Channel(10, 5)], stamp));
        Assert.True(cache.UpsertRestChannel(5, Channel(11, 5), stamp));
        Assert.True(cache.UpsertRestMember(5, Member(), stamp));
        Assert.True(cache.UpsertRestRole(5, Role(), stamp));
        cache.UpsertRestGuild(Guild(5), cache.RemovalStamp, stamp);
        cache.MergeMembers(5, [Member()]);
        Assert.True(cache.TryAddGuild(Guild(7), cache.RemovalStamp));

        Assert.Equal(stamp, cache.ChangeStamp(5));
        Assert.Equal(2, cache.GetLiveChannels(5)!.Count);
    }

    [Fact]
    public void A_snapshot_of_a_server_that_is_not_cached_or_in_a_raw_mode_cache_is_not_stored()
    {
        EntityCache cache = new();
        Assert.False(cache.SetChannelsFromRest(5, [Channel(10, 5)], cache.ChangeStamp(5)));
        Assert.False(cache.UpsertRestChannel(5, Channel(10, 5), cache.ChangeStamp(5)));
        Assert.False(cache.UpsertRestMember(5, Member(), cache.ChangeStamp(5)));
        Assert.False(cache.UpsertRestRole(5, Role(), cache.ChangeStamp(5)));

        EntityCache raw = new() { Disabled = true };
        Assert.False(raw.SetChannelsFromRest(5, [Channel(10, 5)], 0));
        Assert.False(raw.UpsertRestChannel(5, Channel(10, 5), 0));
        Assert.False(raw.UpsertRestMember(5, Member(), 0));
        Assert.False(raw.UpsertRestRole(5, Role(), 0));
    }

    // ---- R-3: the last shard-mode call wins completely, and options that don't apply to the mode are refused ----

    private static int? Shard(DiscordBot bot) => (int?)CoreReflection.Field(bot, "_shardId");

    private static int? Total(DiscordBot bot) => (int?)CoreReflection.Field(bot, "_totalShards");

    private static int CurrentTotal(DiscordBot bot) => (int)typeof(DiscordBot).GetProperty("CurrentTotalShards", Private)!.GetValue(bot)!;

    [Fact]
    public void A_worker_built_after_WithSharding_has_no_shard_id_and_no_count_of_its_own()
    {
        using DiscordBot bot = Builder().WithSharding(1, 4).WithDistributedWorker("http://127.0.0.1:1/", "http://127.0.0.1:2/", "worker-1").Build();

        Assert.Null(Shard(bot));
        Assert.Null(Total(bot));
        Assert.Equal(0, CurrentTotal(bot)); // until the coordinator gives it a shard
        Assert.Null(bot.GetShardForGuild(Own));
        Assert.NotNull(CoreReflection.Field(bot, "_worker"));
    }

    [Fact]
    public void A_coordinator_built_after_WithShards_runs_no_shards()
    {
        using DiscordBot bot = Builder().WithShards(4).WithDistributedCoordinator("http://127.0.0.1:2/").Build();

        Assert.False((bool)CoreReflection.Field(bot, "_allShards")!);
        Assert.Null(Total(bot));
        Assert.Equal(0, CurrentTotal(bot));
        Assert.NotNull(CoreReflection.Field(bot, "_coordinator"));
        Assert.Null(CoreReflection.Field(bot, "_shardManager"));
    }

    [Fact]
    public void A_coordinator_built_after_WithDistributedWorker_is_a_coordinator_not_a_worker()
    {
        using DiscordBot bot = Builder().WithDistributedWorker("http://127.0.0.1:1/", "http://127.0.0.1:2/", "worker-1").WithDistributedCoordinator("http://127.0.0.1:3/").Build();

        Assert.NotNull(CoreReflection.Field(bot, "_coordinator"));
        Assert.Null(CoreReflection.Field(bot, "_worker"));
    }

    [Fact]
    public void A_sharded_bot_built_after_the_distributed_calls_is_single_process()
    {
        using DiscordBot sharded = Builder().WithDistributedCoordinator("http://127.0.0.1:2/").WithSharding(0, 2).Build();
        using DiscordBot all = Builder().WithDistributedWorker("http://127.0.0.1:1/", "http://127.0.0.1:2/", "worker-1").WithShards(3).Build();

        Assert.Null(CoreReflection.Field(sharded, "_coordinator"));
        Assert.NotNull(CoreReflection.Field(sharded, "_shardManager"));
        Assert.Equal(0, Shard(sharded));
        Assert.Equal(2, Total(sharded));
        Assert.Null(CoreReflection.Field(all, "_worker"));
        Assert.NotNull(CoreReflection.Field(all, "_shardManager"));
        Assert.Equal(3, Total(all));
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData(1, null)]
    [InlineData(1, 4)]
    public void Options_for_a_distributed_node_with_a_shard_id_or_count_are_refused(int? shardId, int? totalShards)
    {
        DiscordBotOptions options = new() { Token = "x", ShardMode = ShardMode.Distributed, CoordinatorUrl = "http://127.0.0.1:1/", WorkerListenUrl = "http://127.0.0.1:2/", ShardId = shardId, TotalShards = totalShards };

        ArgumentException ex = Assert.Throws<ArgumentException>(() => DiscordBot.FromOptions(options));

        Assert.Equal("options", ex.ParamName);
    }

    [Fact]
    public void Options_for_a_distributed_node_without_a_shard_id_or_count_build_and_a_single_process_ones_still_do()
    {
        using DiscordBot worker = DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", ShardMode = ShardMode.Distributed, CoordinatorUrl = "http://127.0.0.1:1/", WorkerListenUrl = "http://127.0.0.1:2/" });
        using DiscordBot sharded = DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", ShardId = 1, TotalShards = 4 });

        Assert.NotNull(CoreReflection.Field(worker, "_worker"));
        Assert.Equal(1, Shard(sharded));
        Assert.Equal(4, Total(sharded));
    }

    [Fact]
    public void Options_with_a_shard_mode_that_is_not_defined_are_refused()
    {
        DiscordBotOptions options = new() { Token = "x", ShardMode = (ShardMode)7 };

        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.FromOptions(options));
    }

    // ---- R-5: a reply from the window before changes neither the end of the window nor its count ----

    private static HttpResponseMessage Limits(int limit, int remaining, double resetAfter)
    {
        HttpResponseMessage response = new(HttpStatusCode.OK);
        response.Headers.Add("X-RateLimit-Limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        response.Headers.Add("X-RateLimit-Remaining", remaining.ToString(System.Globalization.CultureInfo.InvariantCulture));
        response.Headers.Add("X-RateLimit-Reset-After", resetAfter.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }

    /// <summary>A bucket in its second window: W1 = [0, 5) is over, W2 = [5, 10) has begun with one call taken.</summary>
    private static async Task<(RateLimitBucket Bucket, ShardingTestClock Clock)> InSecondWindowAsync()
    {
        ShardingTestClock clock = new();
        RateLimitBucket bucket = new("b", "/channels/:major/messages", clock);
        await bucket.UpdateFromHeadersAsync(Limits(5, 4, 5));
        for (int i = 0; i < 4; i++) await bucket.AcquireSlotAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(5));
        await bucket.AcquireSlotAsync(CancellationToken.None); // W2 begins: 4 left
        clock.Advance(TimeSpan.FromSeconds(0.05));
        return (bucket, clock);
    }

    [Fact]
    public async Task A_late_reply_from_the_window_before_that_says_none_are_left_leaves_the_new_windows_count()
    {
        (RateLimitBucket bucket, _) = await InSecondWindowAsync();
        RateLimitBucketInfo before = bucket.GetInfo();
        Assert.Equal(4, before.Remaining);

        // Sent in W1, read in W2: it says 0 left and 0.05 s to its own reset
        await bucket.UpdateFromHeadersAsync(Limits(5, 0, 0.05));

        RateLimitBucketInfo after = bucket.GetInfo();
        Assert.Equal(4, after.Remaining);
        Assert.Equal(before.ResetAt, after.ResetAt);
    }

    [Fact]
    public async Task A_reply_from_the_current_window_still_lowers_the_count()
    {
        (RateLimitBucket bucket, ShardingTestClock clock) = await InSecondWindowAsync();
        clock.Advance(TimeSpan.FromSeconds(0.5));

        await bucket.UpdateFromHeadersAsync(Limits(5, 2, 4.45)); // W2's own reset: the same window

        Assert.Equal(2, bucket.GetInfo().Remaining);
    }

    // ---- R-6: the event that was never raised is gone ----

    [Fact]
    public void The_request_queued_event_that_was_never_raised_is_gone_and_the_global_wait_event_stays()
    {
        Assert.Null(typeof(RateLimitEventManager).GetEvent("RequestQueued"));
        Assert.Null(typeof(RateLimitEventManager).Assembly.GetType("SimpleDiscordNet.Rest.RateLimitRequestQueuedEvent"));
        Assert.NotNull(typeof(RateLimitEventManager).GetEvent("PreEmptiveWait"));
    }

    // ---- R-7: a route in a log line is one line, and a token written with an encoded slash is hidden ----

    [Fact]
    public async Task A_route_with_line_breaks_is_one_line_in_the_log()
    {
        List<LogMessage> logs = [];
        _rest.Logger.Logged += (_, m) => { lock (logs) logs.Add(m); };
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"code":10004,"message":"Unknown Guild"}""", Encoding.UTF8, "application/json") };

        await Assert.ThrowsAsync<HttpRequestException>(() => _rest.Rest.GetAsync<DiscordGuild>("/guilds/1?x=a\r\n[Error] a forged line\u0085and more", CancellationToken.None));

        lock (logs)
        {
            LogMessage line = Assert.Single(logs, m => m.Level == LogLevel.Error && m.Message.Contains("on GET", StringComparison.Ordinal));
            Assert.DoesNotContain('\r', line.Message);
            Assert.DoesNotContain('\n', line.Message);
            Assert.DoesNotContain('\u0085', line.Message);
            Assert.Contains("a forged line", line.Message); // still readable, on the one line
        }
    }

    [Theory]
    [InlineData("/webhooks/123%2Fsecrettoken123/messages/@original")]
    [InlineData("/webhooks/123%2fsecrettoken123/messages/@original")]
    [InlineData("/interactions/123%2Fsecrettoken123/callback")]
    [InlineData("/webhooks%2F123/secrettoken123/messages")]
    public void A_token_written_with_an_encoded_slash_is_redacted(string route)
    {
        string redacted = RestRoute.Redact(route);

        Assert.DoesNotContain("secrettoken123", redacted);
    }

    [Theory]
    [InlineData("/channels/1/messages?after=%2Fx")]
    [InlineData("/channels/1/messages/%2F")]
    [InlineData("/guilds/1/members?x=%2Fwebhooks%2F1%2Ftoken")]
    public void A_route_that_holds_no_token_is_logged_as_it_is_whatever_encoded_slashes_it_has(string route)
    {
        Assert.Equal(route, RestRoute.Redact(route));
    }
}

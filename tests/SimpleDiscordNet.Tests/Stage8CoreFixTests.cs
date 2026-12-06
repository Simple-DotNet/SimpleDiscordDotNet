using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Primitives;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Round-8 fixes in the bot's REST members, the entity cache and the start (no test here waits on real time).</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage8CoreFixTests : IDisposable
{
    private const string UserId = "80351110224678912";
    private const string RoleId = "41771983423143936";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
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

    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>Answers the member read with <paramref name="current"/>'s value, and the server read with a server.</summary>
    private void ServeMember(Func<string> current)
    {
        _rest.Handler.Respond = request => request.RequestUri!.AbsolutePath.Contains("/members/", StringComparison.Ordinal)
            ? Ok(current())
            : Ok("""{"id":"1","name":"g"}""");
    }

    private int MemberReads() => _rest.Handler.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/members/", StringComparison.Ordinal));

    private static readonly string WithRole = Json.Member;
    private static readonly string WithoutRole = Json.Member.Replace("\"roles\":[\"" + RoleId + "\"]", "\"roles\":[]", StringComparison.Ordinal);

    // ---- R-1: a member is cached only where its changes arrive ----

    [Fact]
    public async Task With_the_default_intents_a_role_that_was_taken_away_is_seen_on_the_next_check()
    {
        using DiscordBot bot = Bot(Builder());
        bot.CacheForTests.UpsertGuild(new DiscordGuild { Id = 1, Name = "g" });
        string current = WithRole;
        ServeMember(() => current);

        bool first = await bot.MemberHasRoleAsync("1", UserId, RoleId);
        current = WithoutRole; // no GUILD_MEMBER_UPDATE reaches a bot without the GuildMembers intent
        bool second = await bot.MemberHasRoleAsync("1", UserId, RoleId);

        Assert.True(first);
        Assert.False(second);
        Assert.Equal(2, MemberReads());
        Assert.False(bot.CacheForTests.TryGetMember(1, ulong.Parse(UserId), out _)); // nothing kept that nothing would refresh
    }

    [Fact]
    public async Task With_the_members_intent_a_member_of_a_cached_server_this_process_runs_is_kept_and_served_from_the_cache()
    {
        using DiscordBot bot = Bot(WithMembers());
        bot.CacheForTests.UpsertGuild(new DiscordGuild { Id = 1, Name = "g" });
        ServeMember(() => WithRole);

        DiscordMember? first = await bot.GetMemberAsync("1", UserId);
        DiscordMember? second = await bot.GetMemberAsync("1", UserId);
        DiscordMember? fresh = await bot.GetMemberAsync("1", UserId, useCache: false);

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.NotSame(first, fresh);
        Assert.Equal(2, MemberReads()); // the first and the useCache: false one
        Assert.True(bot.CacheForTests.TryGetMember(1, ulong.Parse(UserId), out _));
    }

    [Fact]
    public async Task With_the_members_intent_a_server_that_is_not_cached_is_always_read_and_nothing_is_kept()
    {
        using DiscordBot bot = Bot(WithMembers());
        string current = WithRole;
        ServeMember(() => current);

        await bot.GetMemberAsync("1", UserId);
        bool had = bot.CacheForTests.TryGetMember(1, ulong.Parse(UserId), out _);
        // GetGuildAsync caches the server it read; the first call's decision was made before that
        bot.CacheForTests.RemoveGuild(1);
        current = WithoutRole;
        bool hasRole = await bot.MemberHasRoleAsync("1", UserId, RoleId);

        Assert.False(had);
        Assert.False(hasRole);
        Assert.Equal(2, MemberReads());
    }

    [Fact]
    public async Task With_the_members_intent_an_all_shards_bot_that_has_not_started_keeps_the_member_of_a_cached_server()
    {
        // WithShards runs every shard: before it has read its shard count it still counts as running the server's shard
        // (the unstarted-worker and other-shard cases, where the member is read every time, are in Stage10CoreFixTests)
        using DiscordBot bot = Bot(WithMembers().WithShards(4));
        bot.CacheForTests.UpsertGuild(new DiscordGuild { Id = 1, Name = "g" });
        string current = WithRole;
        ServeMember(() => current);

        bool first = await bot.MemberHasRoleAsync("1", UserId, RoleId);
        current = WithoutRole; // a GUILD_MEMBER_UPDATE would arrive on a shard this process runs
        bool second = await bot.MemberHasRoleAsync("1", UserId, RoleId);

        Assert.True(first);
        Assert.True(second); // served from the cache, which the member events keep current
        Assert.True(bot.CacheForTests.TryGetMember(1, ulong.Parse(UserId), out _));
    }

    // ---- R-2: the cache keeps nothing for a server it doesn't have ----

    private static DiscordMember Member() => JsonSerializer.Deserialize<DiscordMember>(Json.Member, Json.Options)!;

    [Fact]
    public void A_member_a_channel_a_channel_list_and_a_member_list_of_an_uncached_server_are_not_kept()
    {
        EntityCache cache = new();
        DiscordMember member = Member();

        cache.UpsertMember(5, member);
        cache.UpsertChannel(5, new DiscordChannel { Id = 70, Type = 0, Guild_Id = 5 });
        cache.SetChannels(5, [new DiscordChannel { Id = 71, Type = 0, Guild_Id = 5 }]);
        cache.SetMembers(5, [member]);

        Assert.False(cache.TryGetMember(5, member.User.Id, out _));
        Assert.False(cache.TryGetChannel(70, out _));
        Assert.False(cache.TryGetChannel(71, out _));
        Assert.Null(cache.GetLiveChannels(5));
        Assert.Null(cache.GetLiveMembers(5));
    }

    [Fact]
    public void A_removed_server_is_not_brought_back_by_a_late_member_or_channel()
    {
        EntityCache cache = new();
        cache.UpsertGuild(new DiscordGuild { Id = 5, Name = "g" });
        cache.RemoveGuild(5);

        cache.UpsertMember(5, Member());
        cache.UpsertChannel(5, new DiscordChannel { Id = 70, Type = 0, Guild_Id = 5 });

        Assert.False(cache.TryGetMember(5, ulong.Parse(UserId), out _));
        Assert.False(cache.TryGetChannel(70, out _));
        Assert.Null(cache.GetLiveChannels(5));
    }

    [Fact]
    public void A_cached_server_keeps_what_is_stored_for_it_and_a_dm_channel_is_kept_without_one()
    {
        EntityCache cache = new();
        cache.UpsertGuild(new DiscordGuild { Id = 5, Name = "g" });
        DiscordMember member = Member();

        cache.UpsertMember(5, member);
        cache.UpsertChannel(5, new DiscordChannel { Id = 70, Type = 0, Guild_Id = 5 });
        cache.UpsertDmChannel(new DiscordChannel { Id = 72, Type = 1 });

        Assert.True(cache.TryGetMember(5, member.User.Id, out DiscordMember cached));
        Assert.Equal(5UL, cached.Guild!.Id);
        Assert.True(cache.TryGetChannel(70, out DiscordChannel channel));
        Assert.Equal(5UL, channel.Guild!.Id);
        Assert.True(cache.TryGetChannel(72, out _));
    }

    [Fact]
    public async Task The_channels_of_a_server_that_is_not_cached_are_returned_and_not_kept()
    {
        using DiscordBot bot = Bot(Builder());
        _rest.Handler.Respond = _ => Ok("""[{"id":"10","guild_id":"7","type":0,"name":"general"}]""");

        IEnumerable<DiscordChannel> channels = await bot.GetGuildChannelsAsync(7UL);

        Assert.Equal([10UL], channels.Select(c => c.Id));
        Assert.False(bot.CacheForTests.TryGetChannel(10, out _));
        Assert.Null(bot.CacheForTests.GetLiveChannels(7));
    }

    // ---- R-3: a member that was read isn't lost when only the server read fails ----

    [Fact]
    public async Task A_member_is_returned_without_its_server_when_the_server_read_fails_and_a_warning_says_so()
    {
        List<LogMessage> logs = [];
        NativeLogger logger = new();
        logger.Logged += (_, message) => { lock (logs) logs.Add(message); };
        using DiscordBot bot = Bot(Builder().WithLogger(logger));
        _rest.Handler.Respond = request => request.RequestUri!.AbsolutePath.Contains("/members/", StringComparison.Ordinal)
            ? Ok(Json.Member)
            : new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"code":50001,"message":"Missing Access"}""", Encoding.UTF8, "application/json") };

        DiscordMember? member = await bot.GetMemberAsync("1", UserId);

        Assert.NotNull(member);
        Assert.Equal(ulong.Parse(UserId), member.User.Id);
        Assert.Null(member.Guild);
        lock (logs) Assert.Contains(logs, m => m.Level == LogLevel.Warning && m.Message.Contains("server 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_cancelled_server_read_still_ends_the_member_call_with_the_cancellation()
    {
        using DiscordBot bot = Bot(Builder());
        using CancellationTokenSource cancel = new();
        _rest.Handler.Respond = request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/members/", StringComparison.Ordinal)) return Ok(Json.Member);
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await bot.GetMemberAsync("1", UserId, cancel.Token));
    }

    // ---- R-4: a member request is counted once it went out ----

    [Fact]
    public async Task A_member_request_says_whether_it_went_out()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        List<Exception> errors = [];
        gateway.Error += (_, ex) => errors.Add(ex);
        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        FakeConnection connection = await server.NextConnectionAsync();
        await connection.HelloAsync();
        await connection.ReceiveOpAsync(2);
        await connection.ReadyAsync("session-1", server.ResumeUrl);

        bool sent = await gateway.RequestGuildMembersAsync("5", "n").WaitAsync(Limit);
        await connection.ReceiveOpAsync(8);
        // A message over the 4096 bytes Discord closes the connection for is refused before it goes out
        bool tooBig = await gateway.RequestGuildMembersAsync("5", new string('x', 5000)).WaitAsync(Limit);

        Assert.True(sent);
        Assert.False(tooBig);
        Assert.Single(errors);
    }

    [Fact]
    public async Task A_member_request_sent_again_after_a_gateway_rate_limit_is_not_counted_when_it_fails()
    {
        using DiscordBot bot = Bot(WithMembers());
        bot.CacheForTests.UpsertGuild(new DiscordGuild { Id = 9, Name = "Nine" });
        bot.AwaitMemberChunks(9);
        // A connection that is gone: the request is refused at once and reported through Error
        GatewayClient sender = new("token", DiscordIntents.Guilds, Json.Options, useProxy: false);
        TaskCompletionSource refused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.Error += (_, _) => refused.TrySetResult();
        sender.Dispose();

        CoreReflection.Call(bot, "OnGatewayRateLimited", sender, new GatewayRateLimitedEvent { Opcode = 8, GuildId = 9, RetryAfter = TimeSpan.Zero });
        await refused.Task.WaitAsync(Limit);
        await bot.StopAsync(); // waits for the retry, which is tracked, to end

        Assert.Null(bot.GetServerStatistics(9));
    }

    // ---- R-5: an edit through a MessageBuilder carries its mention settings and flags ----

    [Fact]
    public async Task An_edit_with_a_builder_sends_its_allowed_mentions_and_flags()
    {
        using DiscordBot bot = Bot(Builder());
        _rest.Handler.Respond = _ => Ok(Json.Message);

        await bot.EditMessageAsync(5UL, 6UL, new MessageBuilder().WithContent("hi <@1>").WithNoMentions());
        JsonElement plain = Json.Parse(_rest.Handler.LastBody!);
        await bot.EditMessageAsync(5UL, 6UL, new MessageBuilder().WithComponents(new TextDisplay("layout")));
        JsonElement layout = Json.Parse(_rest.Handler.LastBody!);

        Assert.Equal(JsonValueKind.Array, plain.GetProperty("allowed_mentions").GetProperty("parse").ValueKind);
        Assert.Equal(0, plain.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
        Assert.Equal(1 << 15, layout.GetProperty("flags").GetInt32());
    }

    [Fact]
    public async Task An_edit_with_a_builder_and_a_file_sends_the_allowed_mentions_too()
    {
        using DiscordBot bot = Bot(Builder());
        _rest.Handler.Respond = _ => Ok(Json.Message);

        await bot.EditMessageAsync(5UL, 6UL, new MessageBuilder().WithContent("hi <@1>").WithNoMentions().AddFile("a.txt", [1, 2, 3]));

        string body = _rest.Handler.LastBody!;
        Assert.Contains("\"allowed_mentions\":{\"parse\":[]}", body, StringComparison.Ordinal);
    }

    // ---- R-6: a start made while another is still starting ends as that one does ----

    [Fact]
    public async Task A_second_start_made_while_the_first_is_starting_waits_for_it_and_sees_its_failure()
    {
        using FakeGateway server = new();
        DiscordBot bot = Bot(Builder().WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        SemaphoreSlim reshard = Field<SemaphoreSlim>(bot, "_reshardLock");
        await reshard.WaitAsync(); // the start waits here, as it would behind a slow shard start
        bool held = true;
        using CancellationTokenSource cancelFirst = new();
        Task first = Task.CompletedTask, second = Task.CompletedTask;
        try
        {
            first = bot.StartAsync(cancelFirst.Token);
            second = bot.StartAsync();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted, "A second start returned while the first was still starting.");

            cancelFirst.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Limit));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Limit)); // the first's failure
        }
        finally
        {
            if (held) reshard.Release();
            held = false;
            await Record.ExceptionAsync(() => bot.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)));
            await Record.ExceptionAsync(() => first);
            await Record.ExceptionAsync(() => second);
        }
    }

    [Fact]
    public async Task A_second_start_that_is_cancelled_ends_with_its_own_cancellation_and_leaves_the_first_running()
    {
        using FakeGateway server = new();
        DiscordBot bot = Bot(Builder().WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        SemaphoreSlim reshard = Field<SemaphoreSlim>(bot, "_reshardLock");
        await reshard.WaitAsync();
        using CancellationTokenSource cancelSecond = new();
        Task first = Task.CompletedTask, second = Task.CompletedTask;
        try
        {
            first = bot.StartAsync();
            second = bot.StartAsync(cancelSecond.Token);
            cancelSecond.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Limit));
            Assert.False(first.IsCompleted);
        }
        finally
        {
            reshard.Release();
            await Record.ExceptionAsync(() => bot.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)));
            await Record.ExceptionAsync(() => first);
            await Record.ExceptionAsync(() => second);
        }
    }

    // ---- R-7: a message to every shard fails when this process runs no connection ----

    [Fact]
    public async Task A_message_to_every_shard_of_a_bot_that_runs_none_throws()
    {
        using DiscordBot bot = Bot(Builder().WithShards(2));

        await Assert.ThrowsAsync<InvalidOperationException>(() => bot.SendRawToAllShardsAsync(3, """{"status":"idle"}"""u8.ToArray()));
    }

    // ---- R-8: the library's member nonce can't be guessed ----

    [Fact]
    public void The_member_nonce_holds_a_random_part_and_the_request_number_within_32_characters()
    {
        string one = DiscordBot.MemberRequestNonce(1);

        Assert.Matches(new Regex("^sdn-[0-9a-f]{16}-[0-9]+$"), one);
        Assert.NotEqual("sdn-1", one);
        Assert.True(DiscordBot.MemberRequestNonce(int.MaxValue).Length <= 32);
        Assert.True(DiscordBot.MemberRequestNonce(int.MinValue).Length <= 32);
        Assert.NotEqual(one, DiscordBot.MemberRequestNonce(2));
        Assert.Equal(one, DiscordBot.MemberRequestNonce(1)); // the same for the whole run, so the wait can be matched
    }

    [Fact]
    public void A_chunk_with_the_old_guessable_nonce_does_not_end_the_wait()
    {
        using DiscordBot bot = Bot(Builder());
        bot.CacheForTests.UpsertGuild(new DiscordGuild { Id = 9, Name = "Nine" });
        GatewayClient gateway = Field<GatewayClient>(bot, "_gateway");
        int ready = 0;
        EventHandler<GuildEvent> handler = (_, e) => { if (e.Guild.Id == 9) Interlocked.Increment(ref ready); };
        DiscordEvents.GuildReady += handler;
        try
        {
            int request = bot.AwaitMemberChunks(9); // the first request of this bot: number 1
            string chunk = $$"""{"guild_id":"9","members":[{{Json.Member}}],"chunk_index":0,"chunk_count":1,"nonce":"sdn-{{request}}"}""";

            gateway.HandleDispatch("GUILD_MEMBERS_CHUNK", Json.Parse(chunk));

            Assert.Equal(0, Volatile.Read(ref ready));
            Assert.True(Field<System.Collections.Concurrent.ConcurrentDictionary<ulong, int>>(bot, "_pendingMemberChunks").ContainsKey(9));
        }
        finally
        {
            DiscordEvents.GuildReady -= handler;
        }
    }

    // ---- R-10: a provider that fails to register later doesn't throw into the code that registered it ----

    private sealed class FailingManifest : IGeneratedManifest
    {
        public IReadOnlyDictionary<string, CommandHandler> Ungrouped => throw new InvalidOperationException("the manifest is broken");
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>> Grouped => throw new InvalidOperationException("the manifest is broken");
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>>> SubGrouped => throw new InvalidOperationException("the manifest is broken");
        public IReadOnlyDictionary<(MenuCommandType Type, string Name), CommandHandler> Menus => throw new InvalidOperationException("the manifest is broken");
        public IReadOnlyList<ComponentHandler> Components => throw new InvalidOperationException("the manifest is broken");
        public IReadOnlyDictionary<string, AutocompleteHandler> AutocompleteHandlers => throw new InvalidOperationException("the manifest is broken");
        public ApplicationCommandDefinition[] Definitions => throw new InvalidOperationException("the manifest is broken");
        public IReadOnlyDictionary<string, string> HelpIndex => throw new InvalidOperationException("the manifest is broken");
    }

    private sealed class FailingProvider : IGeneratedManifestProvider
    {
        public IGeneratedManifest CreateManifest() => new FailingManifest();
    }

    [Fact]
    public void A_provider_whose_registration_fails_is_logged_and_does_not_throw_into_the_registering_code()
    {
        List<LogMessage> logs = [];
        NativeLogger logger = new();
        logger.Logged += (_, message) => { lock (logs) logs.Add(message); };
        using DiscordBot bot = Builder().WithLogger(logger).Build();
        FailingProvider provider = new();
        try
        {
            GeneratedRegistry.Register(provider);

            lock (logs) Assert.Contains(logs, m => m.Level == LogLevel.Warning && m.Message.Contains("the manifest is broken", StringComparison.Ordinal));
        }
        finally
        {
            GeneratedRegistry.Unregister(provider);
        }
    }
}

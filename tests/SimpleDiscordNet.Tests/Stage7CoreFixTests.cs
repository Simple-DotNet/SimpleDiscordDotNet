using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Sharding;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Round-7 fixes in the REST client and the entity cache (no statics).</summary>
public sealed class Stage7CoreRestFixTests : IDisposable
{
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    // ---- R-1: a '#' in a raw route is refused: the request address would drop everything after it ----

    [Theory]
    [InlineData("/channels/1/messages#/x")]
    [InlineData("/channels/1/messages?limit=1#frag")]
    [InlineData("/channels/1/messages?after=#")]
    [InlineData("/channels/1#")]
    [InlineData("/#")]
    public async Task A_raw_route_with_a_hash_is_refused_and_nothing_is_sent(string route)
    {
        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(
            () => _rest.Rest.SendRawAsync(HttpMethod.Get, route, ReadOnlyMemory<byte>.Empty, null, CancellationToken.None));

        Assert.Equal("route", refused.ParamName);
        Assert.Contains("'#'", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_rest.Handler.Requests);
    }

    [Fact]
    public async Task The_bots_raw_call_refuses_a_hash_too()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        CoreReflection.UseStubRest(bot, _rest);

        await Assert.ThrowsAsync<ArgumentException>(() => bot.SendRawRestAsync(HttpMethod.Get, "/channels/1/messages#/x"));

        Assert.Empty(_rest.Handler.Requests);
    }

    [Fact]
    public async Task A_hash_written_as_percent_23_goes_out_as_it_is_and_a_question_mark_still_starts_the_query()
    {
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };

        await _rest.Rest.SendRawAsync(HttpMethod.Get, "/channels/1/messages?content=a%23b", ReadOnlyMemory<byte>.Empty, null, CancellationToken.None);

        // '?' splits the route the same way for the address and for the limits, so it needs no refusal: only '#' differed
        HttpRequestMessage sent = Assert.Single(_rest.Handler.Requests);
        Assert.EndsWith("/channels/1/messages", sent.RequestUri!.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("?content=a%23b", sent.RequestUri.Query);
    }

    // ---- R-5: members aren't stored for a server that isn't cached ----

    private static DiscordMember Member(ulong id) => new() { User = new DiscordUser { Id = id, Username = "u" } };

    private static DiscordGuild Guild(ulong id) => new() { Id = id, Name = "g" };

    [Fact]
    public void Members_merged_after_the_bot_left_the_server_do_not_come_back_and_the_noting_ends()
    {
        EntityCache cache = new();
        cache.UpsertGuild(Guild(5));
        cache.BeginMemberLoad(5);
        cache.RemoveGuild(5); // GUILD_DELETE, while the pages of members were read

        cache.MergeMembers(5, [Member(31), Member(32)]);

        Assert.False(cache.TryGetMember(5, 31, out _));
        Assert.False(cache.TryGetUser(31, out _));
        Assert.Null(cache.GetLiveMembers(5));

        // The merge ended the noting of removals: a later load of the server isn't held back by this one
        cache.UpsertGuild(Guild(5));
        cache.RemoveMember(5, 32);
        cache.MergeMembers(5, [Member(32)]);
        Assert.True(cache.TryGetMember(5, 32, out _));
    }

    [Fact]
    public void A_member_chunk_that_comes_after_the_bot_left_the_server_is_not_stored()
    {
        EntityCache cache = new();
        cache.UpsertGuild(Guild(5));
        cache.UpsertMembers(5, [Member(1)]);
        cache.RemoveGuild(5);

        cache.UpsertMembers(5, [Member(2), Member(3)]);

        Assert.Null(cache.GetLiveMembers(5));
        Assert.False(cache.TryGetMember(5, 2, out _));
        Assert.False(cache.TryGetUser(2, out _));
    }

    [Fact]
    public void A_member_chunk_of_a_cached_server_is_stored_and_has_the_server_set()
    {
        EntityCache cache = new();
        DiscordGuild guild = cache.UpsertGuild(Guild(5)); // GUILD_CREATE comes before the chunks of its members

        DiscordMember member = Member(2);
        cache.UpsertMembers(5, [member]);

        Assert.Same(guild, member.Guild);
        Assert.Single(cache.GetLiveMembers(5)!.ToArray());
    }
}

/// <summary>Round-7 fixes in the bot's lifecycle and gateway sends. Builds bots, which read the static generated registry.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage7CoreBotFixTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private DiscordBot Bot(DiscordBot.Builder builder)
    {
        DiscordBot bot = builder.Build();
        CoreReflection.UseStubRest(bot, _rest);
        return bot;
    }

    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    // ---- R-2: a failed start clears its own registration before it lets a retry in ----

    [Fact]
    public async Task A_retry_that_comes_while_a_failed_start_cleans_up_keeps_its_registration()
    {
        using FakeGateway server = new();
        DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        SemaphoreSlim reshard = Field<SemaphoreSlim>(bot, "_reshardLock");
        using ManualResetEventSlim atCleanup = new(false);
        using ManualResetEventSlim goOn = new(false);
        int hooked = 0;
        // Only the first start's cleanup is held: the point between its failure and the clearing of its registration
        bot.StartCleanupHookForTests = () =>
        {
            if (Interlocked.Increment(ref hooked) != 1) return;
            atCleanup.Set();
            goOn.Wait(TimeSpan.FromSeconds(30));
        };
        await reshard.WaitAsync(); // the starts wait here, as they would behind a slow shard start
        bool held = true;
        using CancellationTokenSource cancelFirst = new();
        Task first = Task.CompletedTask, second = Task.CompletedTask, third = Task.CompletedTask, cancelling = Task.CompletedTask, stop = Task.CompletedTask;
        try
        {
            first = bot.StartAsync(cancelFirst.Token);
            Assert.False(first.IsCompleted);

            // The first start's continuation may run inside the cancel, and it then waits at the hook: so not on this thread
            cancelling = Task.Run(cancelFirst.Cancel);
            Assert.True(atCleanup.Wait(TimeSpan.FromSeconds(10)), "The first start didn't reach its cleanup.");

            // The first start has failed and not yet cleared its registration: a start made now
            second = bot.StartAsync();
            goOn.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(10)));

            // It came while the first start was still registered, so it joined that start and ends as it did (it can't
            // register a start of its own that the first one's cleanup would erase)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(10)));

            // The failed start did let a new one in once it was clear: it registers, and waits for the lock this test holds
            third = bot.StartAsync();
            Assert.False(third.IsCompleted);
            Assert.NotNull(Field<Task?>(bot, "_startRun"));
        }
        finally
        {
            goOn.Set();
            stop = bot.DisposeAsync().AsTask();
            if (held) reshard.Release();
            held = false;
            await Record.ExceptionAsync(() => stop.WaitAsync(TimeSpan.FromSeconds(30)));
            await Record.ExceptionAsync(() => cancelling.WaitAsync(TimeSpan.FromSeconds(10)));
            await Record.ExceptionAsync(() => second.WaitAsync(TimeSpan.FromSeconds(30)));
            await Record.ExceptionAsync(() => third.WaitAsync(TimeSpan.FromSeconds(30)));
        }
    }

    // ---- R-3: a message to every shard goes to all of them at once ----

    [Fact]
    public async Task A_message_to_every_shard_does_not_wait_for_a_shard_that_is_not_ready_before_it_sends_to_the_next()
    {
        using FakeGateway server = new();
        _rest.Handler.Respond = request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/gateway/bot", StringComparison.Ordinal)
                ? """{"url":"wss://gateway.discord.gg","shards":2,"session_start_limit":{"total":1000,"remaining":1000,"reset_after":60000,"max_concurrency":16}}"""
                : "[]"),
        };
        DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        ShardManager manager = Field<ShardManager>(bot, "_shardManager");
        Task send = Task.CompletedTask;
        try
        {
            await bot.StartAsync();
            Dictionary<int, FakeConnection> byShard = [];
            for (int i = 0; i < 2; i++)
            {
                FakeConnection connection = await server.NextConnectionAsync();
                await connection.HelloAsync();
                JsonElement identify = await connection.ReceiveOpAsync(2);
                byShard[identify.GetProperty("d").GetProperty("shard")[0].GetInt32()] = connection; // the shard it logs in for
            }

            // The send goes through the gateways in this order; the first is the one that never gets ready (yet)
            GatewayClient[] order = (GatewayClient[])CoreReflection.Call(bot, "AllGateways")!;
            int notReady = manager.GetShardIds().First(id => ReferenceEquals(manager.GetShard(id)!.Gateway, order[0]));
            int ready = 1 - notReady;
            await byShard[ready].ReadyAsync("session-ready", server.ResumeUrl);

            send = bot.SendRawToAllShardsAsync(3, """{"status":"idle","activities":[],"since":null,"afk":false}"""u8.ToArray());

            // The ready shard gets its message while the other still waits for its login
            await byShard[ready].ReceiveOpAsync(3);
            Assert.False(send.IsCompleted);

            await byShard[notReady].ReadyAsync("session-late", server.ResumeUrl);
            await byShard[notReady].ReceiveOpAsync(3);
            await send.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await bot.StopAsync();
            await Record.ExceptionAsync(() => send);
        }
    }

    // ---- R-4: a gateway send is counted for its server once it has gone out ----

    [Fact]
    public async Task A_gateway_send_the_gateway_refuses_is_not_counted_and_one_that_goes_out_is()
    {
        using FakeGateway server = new();
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        try
        {
            await bot.StartAsync();
            FakeConnection connection = await server.NextConnectionAsync();
            await connection.HelloAsync();
            await connection.ReceiveOpAsync(2);
            await connection.ReadyAsync("session", server.ResumeUrl);
            byte[] presence = """{"status":"idle","activities":[],"since":null,"afk":false}"""u8.ToArray();

            // An opcode a bot may not send, data that isn't JSON, and one the gateway can't take: each refused before it goes out
            await Assert.ThrowsAsync<ArgumentException>(() => bot.SendRawAsync(5UL, 2, presence));
            await Assert.ThrowsAsync<ArgumentException>(() => bot.SendRawAsync(5UL, 3, "{"u8.ToArray()));
            await Assert.ThrowsAsync<ArgumentException>(() => bot.SendRawAsync(5UL, 3, new byte[] { 0xFF, 0xFE }));
            Assert.Null(bot.GetServerStatistics(5));

            await bot.SendRawAsync(5UL, 3, presence);
            await connection.ReceiveOpAsync(3);

            Assert.Equal(1, bot.GetServerStatistics(5)!.GatewaySends);
        }
        finally
        {
            await bot.StopAsync();
        }
    }

    [Fact]
    public async Task A_gateway_send_on_a_connection_that_is_not_running_is_refused_and_not_counted()
    {
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x"));
        try
        {
            // The connection isn't running (the bot is not started): the gateway refuses the send at once, with no wait,
            // after the bot found the shard
            InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => bot.SendRawAsync(5UL, 3, """{"status":"idle"}"""u8.ToArray()));
            Assert.Contains("the gateway connection isn't running", refused.Message, StringComparison.Ordinal);

            Assert.Null(bot.GetServerStatistics(5));
        }
        finally
        {
            await bot.StopAsync();
        }
    }
}

using System.Net;
using System.Reflection;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// What a gateway connection records about itself: its guilds, event counts and latency.
/// </summary>
public class GatewayTrackingTests : IDisposable
{
    private readonly GatewayClient _gateway = new("token", DiscordIntents.Guilds, Json.Options, shardId: 0, totalShards: 1);

    public void Dispose() => _gateway.Dispose();

    private void Ready(params ulong[] guildIds)
    {
        string guilds = string.Join(",", guildIds.Select(id => $$"""{"id":"{{id}}","unavailable":true}"""));
        _gateway.HandleDispatch("READY", Json.Parse($$"""{"session_id":"s","resume_gateway_url":"wss://x","guilds":[{{guilds}}]}"""));
    }

    [Fact]
    public void Ready_lists_the_connections_guilds()
    {
        Ready(10, 20);

        Assert.Equal([10UL, 20UL], _gateway.GetGuildIds().Order());
        Assert.Equal(2, _gateway.GuildCount);
    }

    [Fact]
    public void Joining_adds_a_guild_and_leaving_removes_it()
    {
        Ready(10);

        _gateway.HandleDispatch("GUILD_CREATE", Json.Parse("""{"id":"30","name":"new"}"""));
        _gateway.HandleDispatch("GUILD_DELETE", Json.Parse("""{"id":"10"}"""));

        Assert.Equal([30UL], _gateway.GetGuildIds());
    }

    [Fact]
    public void An_outage_keeps_the_guild()
    {
        Ready(10);

        _gateway.HandleDispatch("GUILD_DELETE", Json.Parse("""{"id":"10","unavailable":true}"""));

        Assert.Equal([10UL], _gateway.GetGuildIds());
    }

    [Fact]
    public void A_new_session_replaces_the_list()
    {
        Ready(10, 20);

        Ready(30);

        Assert.Equal([30UL], _gateway.GetGuildIds());
    }

    [Fact]
    public void Dispatches_and_interactions_are_counted()
    {
        _gateway.HandleDispatch("TYPING_START", Json.Parse("""{"channel_id":"1","user_id":"2","timestamp":1}"""));
        _gateway.HandleDispatch("INTERACTION_CREATE", Json.Parse("""{"id":"1","token":"t","application_id":"2","type":1}"""));

        Assert.Equal(2, _gateway.DispatchCount);
        Assert.Equal(1, _gateway.InteractionCount);
    }

    [Fact]
    public void Latency_is_unknown_before_the_first_ack()
    {
        Assert.Equal(-1, _gateway.LatencyMs);
    }
}

/// <summary>
/// Runs a shard against a local WebSocket server and checks the status it reports.
/// </summary>
public class ShardStatusTests : IDisposable
{
    private readonly FakeGateway _server = new();
    private readonly GatewayClient _gateway;
    private readonly Shard _shard;

    public ShardStatusTests()
    {
        _gateway = new GatewayClient("token", DiscordIntents.Guilds, Json.Options, gatewayUri: _server.Uri);
        _shard = new Shard(_gateway, 0, 1, new NativeLogger());
    }

    public void Dispose()
    {
        _shard.Dispose();
        _gateway.Dispose();
        _server.Dispose();
    }

    private async Task<FakeConnection> ConnectAndIdentifyAsync(int heartbeatIntervalMs = 60000)
    {
        await _shard.ConnectAsync(CancellationToken.None);
        FakeConnection connection = await _server.NextConnectionAsync();
        await connection.HelloAsync(heartbeatIntervalMs);
        await connection.ReceiveOpAsync(2);
        return connection;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    [Fact]
    public async Task Connected_while_logging_in_and_ready_after_READY()
    {
        FakeConnection connection = await ConnectAndIdentifyAsync();
        Assert.Equal(ShardStatus.Connected, _shard.Status);

        await connection.ReadyAsync("session-1", _server.ResumeUrl);

        await WaitForAsync(() => _shard.Status == ShardStatus.Ready);
    }

    [Fact]
    public async Task A_fatal_close_code_reports_failed()
    {
        FakeConnection connection = await ConnectAndIdentifyAsync();

        await connection.CloseAsync(4004);

        await WaitForAsync(() => _shard.Status == ShardStatus.Failed);
        Assert.False(_gateway.WillReconnect);
    }

    [Fact]
    public async Task A_normal_close_reports_reconnecting()
    {
        FakeConnection connection = await ConnectAndIdentifyAsync();
        await connection.ReadyAsync("session-1", _server.ResumeUrl);
        await WaitForAsync(() => _shard.Status == ShardStatus.Ready);

        await connection.CloseAsync(4000);

        await WaitForAsync(() => _shard.Status == ShardStatus.Reconnecting);
    }

    [Fact]
    public async Task A_clean_disconnect_reports_disconnected()
    {
        await ConnectAndIdentifyAsync();

        await _shard.DisconnectAsync();

        Assert.Equal(ShardStatus.Disconnected, _shard.Status);
    }

    [Fact]
    public async Task Latency_is_measured_from_heartbeat_to_ack()
    {
        FakeConnection connection = await ConnectAndIdentifyAsync(heartbeatIntervalMs: 500);

        await connection.ReceiveOpAsync(1);
        await Task.Delay(30);
        await connection.SendAsync("""{"op":11,"d":null,"s":null,"t":null}""");

        await WaitForAsync(() => _shard.Latency >= 0);
        Assert.True(_shard.Latency >= 20, $"Latency was {_shard.Latency}ms");
    }

    [Fact]
    public async Task Event_rates_are_per_second()
    {
        for (int i = 0; i < 5; i++)
            _gateway.HandleDispatch("TYPING_START", Json.Parse("""{"channel_id":"1","user_id":"2","timestamp":1}"""));

        await WaitForAsync(() => _shard.EventsPerSecond > 0);
        Assert.InRange(_shard.EventsPerSecond, 1, 5);
    }

    [Fact]
    public void Info_reports_the_shard()
    {
        _gateway.HandleDispatch("READY", Json.Parse("""{"session_id":"s","resume_gateway_url":"wss://x","guilds":[{"id":"7","unavailable":true}]}"""));

        ShardInfo info = _shard.ToInfo();

        Assert.Equal(0, info.Id);
        Assert.Equal(1, info.Total);
        Assert.Equal(1, info.GuildCount);
        Assert.Equal([7UL], info.GuildIds);
    }
}

public class ShardCalculatorTests
{
    [Theory]
    [InlineData(81384788765712384UL, 4, 2)]
    [InlineData(81384788765712384UL, 3, 1)]
    [InlineData(81384788765712384UL, 1, 0)]
    public void Uses_Discords_formula(ulong guildId, int totalShards, int expected)
    {
        Assert.Equal(expected, ShardCalculator.CalculateShardId(guildId, totalShards));
        Assert.Equal(expected, ShardCalculator.CalculateShardId(guildId.ToString(System.Globalization.CultureInfo.InvariantCulture), totalShards));
    }
}

public class IdentifyLimiterReplacementTests
{
    [Fact]
    public async Task A_replacement_limiter_waits_for_the_old_ones_window()
    {
        IdentifyRateLimiter old = new(maxConcurrency: 1);
        await old.WaitAsync(0, CancellationToken.None);

        IdentifyRateLimiter replacement = new(maxConcurrency: 2, notBefore: old.LatestNextIdentify);
        Task next = replacement.WaitAsync(1, CancellationToken.None);
        await Task.Delay(200);

        Assert.False(next.IsCompleted);
    }

    [Fact]
    public void Setting_the_same_concurrency_keeps_the_limiter()
    {
        using ShardManager manager = new("token", DiscordIntents.Guilds, Json.Options, new NativeLogger());
        FieldInfo field = typeof(ShardManager).GetField("_identifyLimiter", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object before = field.GetValue(manager)!;

        manager.SetMaxConcurrency(1);

        Assert.Same(before, field.GetValue(manager));
    }
}

public class ShardCacheResetTests
{
    [Fact]
    public void Resetting_one_shard_keeps_the_other_shards_guilds()
    {
        EntityCache cache = new();
        // (id >> 22) % 2: 0 for the first, 1 for the second
        ulong onShard0 = 0UL << 22;
        ulong onShard1 = 1UL << 22;
        cache.UpsertGuild(new DiscordGuild { Id = onShard0, Name = "a" });
        cache.UpsertGuild(new DiscordGuild { Id = onShard1, Name = "b" });

        cache.RemoveGuildsForShard(0, 2);

        Assert.Equal([onShard1], cache.SnapshotGuilds().Select(g => g.Id));
    }
}

public class BotShardTests
{
    [Fact]
    public void An_interaction_without_a_shard_id_looks_up_shard_0_once_shared()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        SimpleDiscordNet.Models.InteractionCreateEvent dm = new() { Id = "1", Token = "t", ApplicationId = "2" };

        Assert.Null(bot.WithShardLookup(dm).ShardLookup!());

        bot.ShareShardDataWithAllServers(ShardSharePermission.Id);
        Assert.Equal(0, bot.WithShardLookup(dm).ShardLookup!()!.Id);
    }

    [Fact]
    public void Shard_data_is_shared_per_server_and_only_what_is_allowed()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        SimpleDiscordNet.Models.InteractionCreateEvent inServer = new() { Id = "1", Token = "t", ApplicationId = "2", GuildId = "55" };

        bot.ShareShardData(55, ShardSharePermission.Status);
        ShardInfo shared = bot.WithShardLookup(inServer).ShardLookup!()!;
        Assert.Null(shared.Id);
        Assert.Null(shared.Total);
        Assert.NotNull(shared.Status);
        Assert.Null(shared.GuildIds);
        Assert.Null(shared.HostUrl);

        // A server's own None hides it even when every server shares
        bot.ShareShardDataWithAllServers(ShardSharePermission.All);
        bot.ShareShardData(55, ShardSharePermission.None);
        Assert.Null(bot.WithShardLookup(inServer).ShardLookup!());
        bot.ClearShardSharing(55);
        Assert.Equal(ShardSharePermission.All, bot.GetShardSharing(55));
        Assert.Throws<ArgumentOutOfRangeException>(() => bot.ShareShardData(0, ShardSharePermission.All));
    }

    [Fact]
    public void A_shard_that_is_not_running_has_no_info()
    {
        using ShardManager manager = new("x", DiscordIntents.Guilds, new JsonSerializerOptions(), new NativeLogger(LogLevel.Warning)) { HostUrl = "http://w1:8080" };

        Assert.Null(manager.GetShardInfo(0));
        Assert.Empty(manager.GetAllShardInfos());
    }

    [Fact]
    public void An_unsharded_bot_reports_shard_0_of_1()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();

        ShardInfo shard = Assert.Single(bot.Shards);

        Assert.Equal(0, shard.Id);
        Assert.Equal(1, shard.Total);
        Assert.Equal(ShardStatus.Disconnected, shard.Status);
        Assert.NotNull(bot.GetShard(0));
        Assert.Null(bot.GetShard(1));
    }
}

public class BulkOperationTests
{
    private const long DiscordEpochMs = 1420070400000;

    private static ulong IdFrom(DateTimeOffset time, int increment)
        => ((ulong)(time.ToUnixTimeMilliseconds() - DiscordEpochMs) << 22) + (ulong)increment;

    private static List<string> CaptureBodies(BotFixture fixture, string response = "{}")
    {
        List<string> bodies = [];
        fixture.Handler.Respond = request =>
        {
            lock (bodies) bodies.Add(request.Content?.ReadAsStringAsync().Result ?? string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) };
        };
        return bodies;
    }

    [Fact]
    public async Task Bulk_delete_removes_duplicates_and_skips_old_messages()
    {
        using BotFixture fixture = new();
        List<string> bodies = CaptureBodies(fixture);
        ulong recent1 = IdFrom(DateTimeOffset.UtcNow.AddMinutes(-5), 1);
        ulong recent2 = IdFrom(DateTimeOffset.UtcNow.AddMinutes(-5), 2);
        ulong old = IdFrom(DateTimeOffset.UtcNow.AddDays(-15), 3);

        BulkDeleteResult result = await fixture.Bot.BulkDeleteMessagesAsync("9", [recent1.ToString(), recent2.ToString(), recent1.ToString(), old.ToString()]);

        Assert.Equal([recent1, recent2], result.Deleted);
        Assert.Equal([old], result.TooOld);
        Assert.Equal("/channels/9/messages/bulk-delete", fixture.LastRoute);
        Assert.Equal($$"""{"messages":["{{recent1}}","{{recent2}}"]}""", Assert.Single(bodies));
    }

    [Fact]
    public async Task Bulk_delete_sends_batches_of_100_and_deletes_a_single_leftover_alone()
    {
        using BotFixture fixture = new();
        CaptureBodies(fixture);
        DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-1);
        string[] ids = Enumerable.Range(0, 201).Select(i => IdFrom(now, i).ToString()).ToArray();

        BulkDeleteResult result = await fixture.Bot.BulkDeleteMessagesAsync("9", ids);

        Assert.Equal(201, result.Deleted.Count);
        Assert.Equal(3, fixture.Handler.Requests.Count);
        Assert.Equal(HttpMethod.Delete, fixture.Handler.Requests[2].Method);
        Assert.EndsWith($"/channels/9/messages/{ids[200]}", fixture.Handler.Requests[2].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Bulk_delete_rejects_text_that_isnt_an_id()
    {
        using BotFixture fixture = new();

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Bot.BulkDeleteMessagesAsync("9", ["abc"]));
    }

    [Fact]
    public async Task Bulk_ban_removes_duplicates_and_sends_batches_of_200()
    {
        using BotFixture fixture = new();
        List<string> bodies = CaptureBodies(fixture, """{"banned_users":["1"],"failed_users":[]}""");
        ulong[] users = [.. Enumerable.Range(1, 450).Select(i => (ulong)i), 1UL, 2UL];

        BulkBanResult? result = await fixture.Bot.BulkBanAsync(5UL, users);

        Assert.Equal(3, bodies.Count);
        Assert.Equal([200, 200, 50], bodies.Select(b => JsonDocument.Parse(b).RootElement.GetProperty("user_ids").GetArrayLength()));
        Assert.Equal(3, result!.Banned_Users.Length);
    }

    private static HttpResponseMessage Forbidden()
        => new(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"Missing Permissions","code":50013}""") };

    [Fact]
    public async Task A_failed_later_ban_batch_reports_who_was_banned_and_who_was_not_tried()
    {
        using BotFixture fixture = new();
        int calls = 0;
        fixture.Handler.Respond = _ => Interlocked.Increment(ref calls) == 1
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"banned_users":["1","2"],"failed_users":["3"]}""") }
            : Forbidden();
        ulong[] users = Enumerable.Range(1, 450).Select(i => (ulong)i).ToArray();

        BulkOperationException<BulkBanResult> error = await Assert.ThrowsAsync<BulkOperationException<BulkBanResult>>(() => fixture.Bot.BulkBanAsync(5UL, users));

        Assert.Equal(new ulong[] { 1, 2 }, error.Completed.Banned_Users);
        Assert.Equal(new ulong[] { 3 }, error.Completed.Failed_Users);
        Assert.Equal(users[200..], error.NotDone);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_ban_batch_answered_with_no_result_counts_as_failed()
    {
        using BotFixture fixture = new();
        int calls = 0;
        fixture.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Interlocked.Increment(ref calls) == 1 ? "null" : """{"banned_users":["300"],"failed_users":[]}""")
        };
        ulong[] users = Enumerable.Range(1, 300).Select(i => (ulong)i).ToArray();

        BulkBanResult? result = await fixture.Bot.BulkBanAsync(5UL, users);

        Assert.Equal(users[..200], result!.Failed_Users);
        Assert.Equal(new ulong[] { 300 }, result.Banned_Users);
    }

    [Fact]
    public async Task A_failed_later_delete_batch_reports_what_was_deleted()
    {
        using BotFixture fixture = new();
        int calls = 0;
        fixture.Handler.Respond = _ => Interlocked.Increment(ref calls) == 1 ? new HttpResponseMessage(HttpStatusCode.NoContent) : Forbidden();
        DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-1);
        ulong old = IdFrom(DateTimeOffset.UtcNow.AddDays(-15), 999);
        ulong[] ids = Enumerable.Range(0, 150).Select(i => IdFrom(now, i)).ToArray();

        BulkOperationException<BulkDeleteResult> error = await Assert.ThrowsAsync<BulkOperationException<BulkDeleteResult>>(
            () => fixture.Bot.BulkDeleteMessagesAsync("9", [.. ids.Select(i => i.ToString()), old.ToString()]));

        Assert.Equal(ids[..100], error.Completed.Deleted);
        Assert.Equal(new[] { old }, error.Completed.TooOld);
        Assert.Equal(ids[100..], error.NotDone);
    }

    [Fact]
    public async Task A_failed_first_batch_throws_the_original_error()
    {
        using BotFixture fixture = new();
        fixture.Handler.Respond = _ => Forbidden();
        ulong[] users = Enumerable.Range(1, 450).Select(i => (ulong)i).ToArray();

        Exception error = await Assert.ThrowsAnyAsync<Exception>(() => fixture.Bot.BulkBanAsync(5UL, users));

        Assert.IsNotType<BulkOperationException<BulkBanResult>>(error);
    }

    [Fact]
    public async Task Bulk_ban_checks_its_inputs()
    {
        using BotFixture fixture = new();

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Bot.BulkBanAsync(5UL, []));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fixture.Bot.BulkBanAsync(5UL, [1UL], deleteMessageSeconds: 604801));
    }

    [Fact]
    public async Task Channel_positions_are_sent_in_one_request()
    {
        using BotFixture fixture = new();
        List<string> bodies = CaptureBodies(fixture, "");

        await fixture.Bot.ModifyChannelPositionsAsync(5UL, [new ChannelPosition(1, Position: 0), new ChannelPosition(2, Position: 1, LockPermissions: true, ParentId: 3)]);

        Assert.Equal("/guilds/5/channels", fixture.LastRoute);
        Assert.Equal(HttpMethod.Patch, fixture.Handler.Requests[^1].Method);
        Assert.Equal("""[{"id":"1","position":0},{"id":"2","position":1,"lock_permissions":true,"parent_id":"3"}]""", Assert.Single(bodies));
    }

    [Fact]
    public async Task Only_one_channel_may_change_category_per_request()
    {
        using BotFixture fixture = new();

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Bot.ModifyChannelPositionsAsync(5UL, [new ChannelPosition(1, ParentId: 3), new ChannelPosition(2, ParentId: 3)]));
    }

    [Fact]
    public async Task Role_positions_return_the_guilds_roles()
    {
        using BotFixture fixture = new();
        List<string> bodies = CaptureBodies(fixture, """[{"id":"7","name":"mod","position":2},{"id":"8","name":"member","position":1}]""");

        IReadOnlyList<DiscordRole> roles = await fixture.Bot.ModifyRolePositionsAsync(5UL, [new RolePosition(7, 2)]);

        Assert.Equal("/guilds/5/roles", fixture.LastRoute);
        Assert.Equal("""[{"id":"7","position":2}]""", Assert.Single(bodies));
        Assert.Equal([7UL, 8UL], roles.Select(r => r.Id));
        Assert.All(roles, r => Assert.Equal(5UL, r.Guild.Id));
    }

    [Fact]
    public async Task Create_webhook_returns_the_webhook_and_its_token()
    {
        using BotFixture fixture = new();
        fixture.RespondWith("""{"id":"1","channel_id":"9","name":"hook","token":"secret"}""");

        DiscordWebhook? hook = await fixture.Bot.CreateWebhookAsync("9", "hook");

        Assert.Equal("secret", hook!.Token);
    }
}

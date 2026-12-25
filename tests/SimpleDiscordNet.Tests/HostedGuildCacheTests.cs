using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Serialization;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// A hosted client's login and member request answered from the host's guild store: no Discord guild calls at login,
/// full member lists for small servers, op 8 answered for large ones, and pass-through when no read can be made.
/// </summary>
public sealed class HostedGuildCacheTests
{
    private const ulong Guild = 10;

    private static string MemberJson(ulong id, string username, bool bot = false)
    {
        string botPart = bot ? ",\"bot\":true" : string.Empty;
        return $"{{\"user\":{{\"id\":\"{id}\",\"username\":\"{username}\"{botPart}}},\"roles\":[],\"joined_at\":\"2024-01-01T00:00:00.000000+00:00\"}}";
    }

    private static string GuildJson(int memberCount, params string[] members) => $$"""
        {
          "id":"10","name":"Mine","owner_id":"1","member_count":{{memberCount}},"large":false,
          "roles":[{"id":"20","name":"@everyone","color":0,"position":0,"permissions":"8"}],
          "emojis":[{"id":"30","name":"wave","animated":false}],
          "stickers":[{"id":"31","name":"sticker","tags":"x"}],
          "channels":[{"id":"100","name":"general","type":0,"position":0}],
          "threads":[{"id":"110","name":"thread","type":11}],
          "guild_scheduled_events":[{"id":"60","name":"event","scheduled_start_time":"2024-01-01T00:00:00.000000+00:00"}],
          "soundboard_sounds":[{"sound_id":"70","name":"sound"}],
          "stage_instances":[{"id":"80","channel_id":"100","topic":"stage"}],
          "members":[{{string.Join(",", members)}}],
          "voice_states":[],"presences":[]
        }
        """;

    private static async Task<JsonElement> LoginAsync(HostRig rig, ClientWebSocket socket)
    {
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0); // READY
        return await HostRig.ReceiveOpAsync(socket, 0); // GUILD_CREATE
    }

    private static async Task<JsonElement> ReceiveDispatchAsync(ClientWebSocket socket, string name)
    {
        while (true)
        {
            (JsonElement? payload, WebSocketCloseStatus? close) = await HostRig.NextAsync(socket);
            Assert.Null(close);
            JsonElement message = payload!.Value;
            if (message.TryGetProperty("t", out JsonElement t) && t.GetString() == name)
                return message.GetProperty("d");
        }
    }

    /// <summary>The next message, which must be binary, as its bytes.</summary>
    private static async Task<byte[]> ReceiveBinaryAsync(ClientWebSocket socket)
    {
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(15));
        byte[] buffer = new byte[512 * 1024];
        int length = 0;
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), limit.Token);
            length += result.Count;
        } while (!result.EndOfMessage);
        Assert.Equal(WebSocketMessageType.Binary, result.MessageType);
        return buffer[..length];
    }

    private static int GuildCalls(HostRig rig)
        => rig.Backend.Calls.Count(call => call.Route.StartsWith("/guilds/10", StringComparison.Ordinal));

    private static int MemberCalls(HostRig rig)
        => rig.Backend.Calls.Count(call => call.Route.StartsWith("/guilds/10/members", StringComparison.Ordinal));

    [Fact]
    public async Task Option_off_keeps_the_rest_login_and_forwards_the_member_request()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        JsonElement guildCreate = await LoginAsync(rig, socket);

        Assert.True(GuildCalls(rig) > 0); // the REST build: guild, channels, threads, bot member
        Assert.Equal(1, guildCreate.GetProperty("d").GetProperty("members").GetArrayLength());
        // The REST build has only the bot, so the client must ask for the rest
        Assert.True(guildCreate.GetProperty("d").GetProperty("large").GetBoolean());

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0}}""");
        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Count(send => send.Op == 8) == 1);
    }

    [Fact]
    public async Task A_small_server_logs_in_with_every_area_and_no_guild_calls()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with { CacheGuildData = true });
        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse(GuildJson(3,
            MemberJson(500, "bot", bot: true), MemberJson(501, "alice"), MemberJson(502, "bob"))));

        using ClientWebSocket socket = await rig.ConnectAsync();
        JsonElement payload = await LoginAsync(rig, socket);
        JsonElement guild = payload.GetProperty("d");

        Assert.Equal(3, guild.GetProperty("members").GetArrayLength());
        Assert.False(guild.GetProperty("large").GetBoolean());
        Assert.Equal(1, guild.GetProperty("channels").GetArrayLength());
        Assert.Equal(1, guild.GetProperty("threads").GetArrayLength());
        Assert.Equal(1, guild.GetProperty("roles").GetArrayLength());
        Assert.Equal(1, guild.GetProperty("emojis").GetArrayLength());
        Assert.Equal(1, guild.GetProperty("stickers").GetArrayLength());
        Assert.Equal(1, guild.GetProperty("guild_scheduled_events").GetArrayLength());
        Assert.Equal(1, guild.GetProperty("soundboard_sounds").GetArrayLength());
        Assert.Equal(1, guild.GetProperty("stage_instances").GetArrayLength());
        Assert.Equal("2024-01-01T00:00:00.000000+00:00", guild.GetProperty("joined_at").GetString());
        Assert.Equal(0, GuildCalls(rig)); // only /users/@me was called
    }

    [Fact]
    public async Task A_large_server_logs_in_with_the_bot_member_and_answers_op_8_from_the_store()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with { CacheGuildData = true });
        rig.Backend.Replies["GET /guilds/10/members?limit=1000"] =
            (200, "[" + MemberJson(500, "bot", bot: true) + "," + MemberJson(501, "alice") + "]");
        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse(GuildJson(5_000,
            MemberJson(500, "bot", bot: true), MemberJson(501, "alice"))));

        using ClientWebSocket socket = await rig.ConnectAsync();
        JsonElement payload = await LoginAsync(rig, socket);
        JsonElement guild = payload.GetProperty("d");
        Assert.True(guild.GetProperty("large").GetBoolean());
        Assert.Equal(1, guild.GetProperty("members").GetArrayLength());
        Assert.Equal("500", guild.GetProperty("members")[0].GetProperty("user").GetProperty("id").GetString());
        Assert.Equal(0, GuildCalls(rig));

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"abc"}}""");
        JsonElement chunk = await ReceiveDispatchAsync(socket, "GUILD_MEMBERS_CHUNK");
        Assert.Equal("abc", chunk.GetProperty("nonce").GetString());
        Assert.Equal(0, chunk.GetProperty("chunk_index").GetInt32());
        Assert.Equal(1, chunk.GetProperty("chunk_count").GetInt32());
        Assert.Equal(2, chunk.GetProperty("members").GetArrayLength());
        Assert.Empty(rig.Backend.GatewaySends); // the shard never saw the request

        // The complete roster answers the next request without another read
        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"def"}}""");
        JsonElement again = await ReceiveDispatchAsync(socket, "GUILD_MEMBERS_CHUNK");
        Assert.Equal("def", again.GetProperty("nonce").GetString());
        Assert.Equal(1, MemberCalls(rig));
    }

    [Fact]
    public async Task A_client_that_asked_for_the_codec_gets_a_binary_member_chunk()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with { CacheGuildData = true });
        rig.Backend.Replies["GET /guilds/10/members?limit=1000"] =
            (200, "[" + MemberJson(500, "bot", bot: true) + "," + MemberJson(501, "alice") + "]");
        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse(GuildJson(5_000,
            MemberJson(500, "bot", bot: true), MemberJson(501, "alice"))));

        using ClientWebSocket socket = await rig.ConnectAsync();
        string identify = "{\"op\":2,\"d\":{\"token\":\"" + rig.Key + "\",\"intents\":1,\"properties\":{},\"sdn\":{\"memberCodec\":1}}}";
        await HostRig.SendAsync(socket, identify);
        await HostRig.ReceiveOpAsync(socket, 0); // READY
        await HostRig.ReceiveOpAsync(socket, 0); // GUILD_CREATE

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"bin"}}""");
        byte[] frame = await ReceiveBinaryAsync(socket);

        Assert.Equal(ColumnarJson.MemberChunkKind, frame[0]);
        Assert.Equal(ColumnarJson.CodecColumnar, frame[1]);
        Assert.Equal(ColumnarJson.Version, frame[2]);
        Assert.True(BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(4)) > 0);
        Assert.Equal(10UL, BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(12)));
        Assert.Equal(0U, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(20)));
        Assert.Equal(1U, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(24)));
        int nonceLength = frame[30];
        Assert.Equal("bin", Encoding.UTF8.GetString(frame.AsSpan(31, nonceLength)));
        ReadOnlySpan<byte> block = frame.AsSpan(31 + nonceLength);
        DiscordMember[]? members = MemberChunkCodec.TryDecode(block, new DiscordGuild { Id = Guild, Name = "Mine" });
        Assert.NotNull(members);
        Assert.Equal(2, members!.Length);
        Assert.Equal(501UL, members[1].User.Id);
        Assert.Equal("alice", members[1].User.Username);
        Assert.Equal("2024-01-01T00:00:00.000000+00:00", members[1].Joined_At);
        Assert.Empty(rig.Backend.GatewaySends);
    }

    [Fact]
    public async Task A_query_is_forwarded_and_a_refused_read_falls_back_to_the_shard()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with { CacheGuildData = true });
        rig.Backend.Replies["GET /guilds/10/members?limit=1000"] = (403, "{}");
        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse(GuildJson(5_000,
            MemberJson(500, "bot", bot: true), MemberJson(501, "alice"))));

        using ClientWebSocket socket = await rig.ConnectAsync();
        await LoginAsync(rig, socket);

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"ali","limit":0}}""");
        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Count(send => send.Op == 8) == 1);

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"abc"}}""");
        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Count(send => send.Op == 8) == 2);
        Assert.Equal(1, MemberCalls(rig));

        // The failed read is in its retry window: this request is passed on without another full scan
        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"def"}}""");
        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Count(send => send.Op == 8) == 3);
        Assert.Equal(1, MemberCalls(rig));
    }

    [Fact]
    public async Task A_failed_member_read_that_waits_still_forwards_the_request()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with { CacheGuildData = true });
        rig.Backend.Replies["GET /guilds/10/members?limit=1000"] = (403, "{}");
        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse(GuildJson(5_000, MemberJson(500, "bot", bot: true))));

        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = async call =>
        {
            if (!call.StartsWith("GET /guilds/10/members", StringComparison.Ordinal)) return;
            started.TrySetResult();
            await release.Task;
        };

        using ClientWebSocket socket = await rig.ConnectAsync();
        await LoginAsync(rig, socket);

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"abc"}}""");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();

        // The caller's JSON is gone once the await yields: the fallback must not read it again
        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Any(send => send.Op == 8));
    }

    [Fact]
    public async Task A_member_read_that_times_out_is_forwarded()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with { CacheGuildData = true });
        rig.Backend.Throws["GET /guilds/10/members?limit=1000"] = new TaskCanceledException("The request timed out.");
        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse(GuildJson(5_000, MemberJson(500, "bot", bot: true))));

        using ClientWebSocket socket = await rig.ConnectAsync();
        await LoginAsync(rig, socket);

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"abc"}}""");

        // Only the host's own stopping cancels the request; a REST timeout falls back to the shard
        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Any(send => send.Op == 8));
    }

    [Fact]
    public async Task A_nonce_that_is_not_valid_text_closes_the_connection_with_4002()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with { CacheGuildData = true });
        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse(GuildJson(1, MemberJson(500, "bot", bot: true))));

        using ClientWebSocket socket = await rig.ConnectAsync();
        await LoginAsync(rig, socket);

        // \ud800 is half a surrogate pair: JsonDocument lets the escape through, reading it as text throws
        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"\ud800"}}""");
        Assert.Equal((WebSocketCloseStatus)4002, await HostRig.ReceiveCloseAsync(socket));
    }

    [Fact]
    public async Task A_channel_that_arrives_during_the_rest_login_is_in_the_store()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with
        {
            CacheGuildData = true,
            ClientLoginInterval = TimeSpan.FromSeconds(1)
        });

        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = async call =>
        {
            if (call != "GET /guilds/10/channels") return;
            started.TrySetResult();
            await release.Task;
        };

        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // It arrives while the REST snapshot is being read: the session queues it and the store must replay it
        rig.Host.OnDispatch("CHANNEL_CREATE",
            Json.Parse("""{"id":"101","guild_id":"10","name":"new","type":0,"position":1}"""));
        release.SetResult();

        await HostRig.ReceiveOpAsync(socket, 0); // READY
        await HostRig.ReceiveOpAsync(socket, 0); // GUILD_CREATE, from REST: channel 100 only
        await ReceiveDispatchAsync(socket, "CHANNEL_CREATE"); // the queued event

        // A later login builds from the store: both channels, and no new guild read
        int guildCalls = GuildCalls(rig);
        await Task.Delay(TimeSpan.FromMilliseconds(1100)); // one login per client per second
        using ClientWebSocket again = await rig.ConnectAsync();
        JsonElement guild = (await LoginAsync(rig, again)).GetProperty("d");
        Assert.Equal(2, guild.GetProperty("channels").GetArrayLength());
        Assert.Contains(guild.GetProperty("channels").EnumerateArray(),
            channel => channel.GetProperty("id").GetString() == "101");
        Assert.Equal(guildCalls, GuildCalls(rig));
    }

    [Fact]
    public async Task An_answer_over_the_answer_budget_is_forwarded_to_the_shard()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with { CacheGuildData = true, MaxMemberAnswerBytes = 1 });
        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse(GuildJson(3,
            MemberJson(500, "bot", bot: true), MemberJson(501, "alice"), MemberJson(502, "bob"))));

        using ClientWebSocket socket = await rig.ConnectAsync();
        await LoginAsync(rig, socket);

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"abc"}}""");
        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Any(send => send.Op == 8));

        HostedGuildCacheInfo cache = Assert.Single(rig.Host.GuildCaches);
        Assert.Equal(1, cache.Op8Requests);
        Assert.Equal(0, cache.Op8StoreAnswers);
        Assert.Equal(1, cache.Op8Forwarded);
    }

    [Fact]
    public async Task A_partial_small_server_logs_in_large_and_answers_op_8()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with { CacheGuildData = true });
        rig.Backend.Replies["GET /guilds/10/members?limit=1000"] =
            (200, "[" + MemberJson(500, "bot", bot: true) + "," + MemberJson(501, "alice") + "," + MemberJson(502, "bob") + "]");
        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse(GuildJson(3, MemberJson(500, "bot", bot: true))));

        using ClientWebSocket socket = await rig.ConnectAsync();
        JsonElement guild = (await LoginAsync(rig, socket)).GetProperty("d");

        // The member list is not complete, so the client must be told to ask for it
        Assert.True(guild.GetProperty("large").GetBoolean());
        Assert.Equal(1, guild.GetProperty("members").GetArrayLength());

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"abc"}}""");
        JsonElement chunk = await ReceiveDispatchAsync(socket, "GUILD_MEMBERS_CHUNK");
        Assert.Equal(3, chunk.GetProperty("members").GetArrayLength());
    }

    [Fact]
    public async Task GuildCaches_reports_the_store_and_its_answer_counters()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with { CacheGuildData = true });
        Assert.Empty(rig.Host.GuildCaches);

        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse(GuildJson(3,
            MemberJson(500, "bot", bot: true), MemberJson(501, "alice"), MemberJson(502, "bob"))));

        HostedGuildCacheInfo cache = Assert.Single(rig.Host.GuildCaches);
        Assert.Equal(10UL, cache.GuildId);
        Assert.True(cache.StorePresent);
        Assert.False(cache.Unavailable);
        Assert.True(cache.MembersComplete);
        Assert.Equal(3, cache.MemberCount);
        Assert.Equal(1, cache.Channels);
        Assert.Equal(1, cache.Threads);
        Assert.Equal(1, cache.Roles);
        Assert.Equal(1, cache.Emojis);
        Assert.Equal(1, cache.Stickers);
        Assert.Equal(1, cache.ScheduledEvents);
        Assert.Equal(1, cache.SoundboardSounds);
        Assert.Equal(1, cache.StageInstances);
        Assert.Equal(0, cache.LoginStoreHits);
        Assert.Equal(0, cache.LoginRestBuilds);
        Assert.Equal(0, cache.Op8Requests);
        Assert.Equal(0, cache.Op8StoreAnswers);
        Assert.Equal(0, cache.Op8Forwarded);
        Assert.Equal(0, cache.MemberReadAttempts);
        Assert.Equal(0, cache.MemberReadFailures);
        Assert.Equal(1, cache.EventsApplied);
        Assert.Null(cache.LastMemberReadUtc);
        Assert.NotNull(cache.LastEventUtc);

        using ClientWebSocket socket = await rig.ConnectAsync();
        await LoginAsync(rig, socket);
        cache = Assert.Single(rig.Host.GuildCaches);
        Assert.Equal(1, cache.LoginStoreHits);
        Assert.Equal(0, cache.LoginRestBuilds);
        Assert.Equal(0, cache.MemberReadAttempts);

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"abc"}}""");
        await ReceiveDispatchAsync(socket, "GUILD_MEMBERS_CHUNK");
        // The host counts the answer just after sending it, so the client can have it before the count changes
        await HostRig.WaitUntil(() => Assert.Single(rig.Host.GuildCaches).Op8StoreAnswers == 1);
        cache = Assert.Single(rig.Host.GuildCaches);
        Assert.Equal(1, cache.Op8Requests);
        Assert.Equal(1, cache.Op8StoreAnswers);
        Assert.Equal(0, cache.Op8Forwarded);
        Assert.Equal(0, cache.MemberReadAttempts);
        Assert.Null(cache.LastMemberReadUtc);
    }

    [Fact]
    public async Task GuildCaches_reports_a_rest_login_and_a_member_read()
    {
        await using HostRig rig = await HostRig.StartAsync(options => options with { CacheGuildData = true });
        rig.Backend.Replies["GET /guilds/10/members?limit=1000"] =
            (200, "[" + MemberJson(500, "bot", bot: true) + "," + MemberJson(501, "alice") + "]");

        using ClientWebSocket socket = await rig.ConnectAsync();
        await LoginAsync(rig, socket);

        HostedGuildCacheInfo cache = Assert.Single(rig.Host.GuildCaches);
        Assert.False(cache.MembersComplete);
        Assert.Equal(1, cache.MemberCount);
        Assert.Equal(0, cache.LoginStoreHits);
        Assert.Equal(1, cache.LoginRestBuilds);
        Assert.Equal(0, cache.MemberReadAttempts);

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"abc"}}""");
        JsonElement chunk = await ReceiveDispatchAsync(socket, "GUILD_MEMBERS_CHUNK");
        Assert.Equal(2, chunk.GetProperty("members").GetArrayLength());

        // The host counts the answer just after sending it, so the client can have it before the count changes
        await HostRig.WaitUntil(() => Assert.Single(rig.Host.GuildCaches).Op8StoreAnswers == 1);
        cache = Assert.Single(rig.Host.GuildCaches);
        Assert.True(cache.MembersComplete);
        Assert.Equal(2, cache.MemberCount);
        Assert.Equal(1, cache.MemberReadAttempts);
        Assert.Equal(0, cache.MemberReadFailures);
        Assert.NotNull(cache.LastMemberReadUtc);
        Assert.Equal(1, cache.Op8Requests);
        Assert.Equal(1, cache.Op8StoreAnswers);
        Assert.Equal(0, cache.Op8Forwarded);
    }
}

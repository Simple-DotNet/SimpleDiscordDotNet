using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Context;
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

/// <summary>REST convenience methods of the fourth round: prune replies, sticker upload, image fields, webhook text.</summary>
public sealed class Stage4RestFixTests : IDisposable
{
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private DiscordBot Bot()
    {
        DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        CoreReflection.UseStubRest(bot, _rest);
        return bot;
    }

    private void RespondWith(string json)
        => _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string PngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    // ---- Prune: Discord answers with an object {"pruned": N}, null when it didn't count ----

    [Fact]
    public async Task Pruning_returns_the_count_from_the_pruned_key()
    {
        using DiscordBot bot = Bot();
        RespondWith("""{"pruned":3}""");

        int? pruned = await bot.PruneMembersAsync("1", days: 7);

        Assert.Equal(3, pruned);
        HttpRequestMessage sent = Assert.Single(_rest.Handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.EndsWith("/guilds/1/prune", sent.RequestUri!.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_prune_Discord_did_not_count_returns_null()
    {
        using DiscordBot bot = Bot();
        RespondWith("""{"pruned":null}""");

        Assert.Null(await bot.PruneMembersAsync("1", days: 7));
    }

    [Fact]
    public async Task The_prune_count_comes_from_the_pruned_key_and_roles_go_in_the_query()
    {
        using DiscordBot bot = Bot();
        RespondWith("""{"pruned":12}""");

        int? count = await bot.GetPruneCountAsync("1", days: 30, includeRoles: ["5", "6"]);

        Assert.Equal(12, count);
        HttpRequestMessage sent = Assert.Single(_rest.Handler.Requests);
        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.Equal("?days=30&include_roles=5,6", sent.RequestUri!.Query);
    }

    // ---- Create Guild Sticker is multipart/form-data with the file in the field "file" ----

    [Fact]
    public async Task A_sticker_is_sent_as_a_multipart_upload_with_the_file_in_the_file_field()
    {
        using DiscordBot bot = Bot();
        RespondWith("""{"id":"77","name":"wave","tags":"wave"}""");
        byte[] file = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

        DiscordSticker? created = await bot.CreateStickerAsync("1", "wave", "A waving hand", "wave", file, "wave.png");

        Assert.Equal("77", created?.Id);
        HttpRequestMessage sent = Assert.Single(_rest.Handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.EndsWith("/guilds/1/stickers", sent.RequestUri!.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("multipart/form-data", sent.Content!.Headers.ContentType!.MediaType);
        string body = _rest.Handler.LastBody!;
        Assert.Contains("name=name", body.Replace("\"", string.Empty), StringComparison.Ordinal);
        Assert.Contains("A waving hand", body, StringComparison.Ordinal);
        Assert.Contains("name=tags", body.Replace("\"", string.Empty), StringComparison.Ordinal);
        Assert.Contains("name=file", body.Replace("\"", string.Empty), StringComparison.Ordinal);
        Assert.Contains("filename=wave.png", body.Replace("\"", string.Empty), StringComparison.Ordinal);
        Assert.DoesNotContain("payload_json", body, StringComparison.Ordinal);
        Assert.DoesNotContain("application/json", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sticker_file_that_is_empty_or_over_512_KiB_is_refused_before_anything_is_sent()
    {
        using DiscordBot bot = Bot();

        await Assert.ThrowsAsync<ArgumentException>(() => bot.CreateStickerAsync("1", "wave", "d", "t", [], "wave.png"));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.CreateStickerAsync("1", "wave", "d", "t", new byte[512 * 1024 + 1], "wave.png"));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.CreateStickerAsync("1", "wave", "d", "t", [1], " "));
        Assert.Empty(_rest.Handler.Requests);
    }

    // ---- Image fields take a data URI, built from base64 when needed ----

    [Fact]
    public void Base64_becomes_a_data_URI_with_the_type_read_from_the_image()
    {
        Assert.Equal("data:image/png;base64," + PngBase64, ImageData.ToDataUri(PngBase64, "image"));
        Assert.Equal("data:image/jpeg;base64,/9j/4AAQ", ImageData.ToDataUri("/9j/4AAQ", "image"));
        Assert.Equal("data:image/gif;base64,R0lGODlhAQABAA==", ImageData.ToDataUri("R0lGODlhAQABAA==", "image"));
        Assert.Null(ImageData.ToDataUri(null, "image"));
        Assert.Equal("data:image/png;base64,AAAA", ImageData.ToDataUri("data:image/png;base64,AAAA", "image"));
    }

    [Theory]
    [InlineData("https://cdn.example.com/avatar.png")]
    [InlineData("not base64 !!")]
    [InlineData("AAAA")] // base64 of bytes that are no image
    [InlineData("data:image/png,raw")]
    public void A_URL_or_something_that_is_no_image_is_refused_naming_the_parameter(string value)
    {
        ArgumentException refused = Assert.Throws<ArgumentException>(() => ImageData.ToDataUri(value, "avatarImage"));
        Assert.Equal("avatarImage", refused.ParamName);
    }

    [Fact]
    public async Task The_image_fields_of_webhooks_emojis_and_the_bot_user_are_sent_as_data_URIs()
    {
        using DiscordBot bot = Bot();
        RespondWith("""{"id":"9","channel_id":"2","name":"h","token":"t","url":"u"}""");
        await bot.CreateWebhookAsync("2", "h", PngBase64);
        Assert.Contains("\"avatar\":\"data:image/png;base64," + PngBase64 + "\"", _rest.Handler.LastBody, StringComparison.Ordinal);

        RespondWith("""{"id":"9","name":"e"}""");
        await bot.CreateEmojiAsync("1", "e", PngBase64);
        Assert.Contains("\"image\":\"data:image/png;base64," + PngBase64 + "\"", _rest.Handler.LastBody, StringComparison.Ordinal);

        await bot.CreateApplicationEmojiAsync("e", PngBase64);
        Assert.Contains("\"image\":\"data:image/png;base64," + PngBase64 + "\"", _rest.Handler.LastBody, StringComparison.Ordinal);

        RespondWith(Json.User);
        await bot.ModifyCurrentUserAsync(avatarBase64: PngBase64);
        Assert.Contains("\"avatar\":\"data:image/png;base64," + PngBase64 + "\"", _rest.Handler.LastBody, StringComparison.Ordinal);

        int sent = _rest.Handler.Requests.Count;
        await Assert.ThrowsAsync<ArgumentException>(() => bot.CreateWebhookAsync("2", "h", "https://example.com/a.png"));
        Assert.Equal(sent, _rest.Handler.Requests.Count);
    }

    // ---- A webhook's text leaves out the token and the URL, which let anyone post to it ----

    [Fact]
    public void A_webhook_prints_without_its_token_and_url()
    {
        DiscordWebhook hook = new()
        {
            Id = "9",
            Channel_Id = "2",
            Name = "alerts",
            Token = "SECRETTOKENVALUE",
            Url = "https://discord.com/api/webhooks/9/SECRETTOKENVALUE",
        };

        string text = hook.ToString();

        Assert.DoesNotContain("SECRETTOKENVALUE", text, StringComparison.Ordinal);
        Assert.DoesNotContain("discord.com/api/webhooks", text, StringComparison.Ordinal);
        Assert.Contains("alerts", text, StringComparison.Ordinal);
        Assert.Contains("DiscordWebhook", text, StringComparison.Ordinal);
        Assert.Equal("SECRETTOKENVALUE", hook.Token); // the value itself is still there to use
    }

    // ---- ModifyRolePositionsAsync refuses a null entry the way ModifyChannelPositionsAsync does ----

    [Fact]
    public async Task A_null_role_position_is_an_ArgumentException()
    {
        using DiscordBot bot = Bot();

        await Assert.ThrowsAsync<ArgumentException>(() => bot.ModifyRolePositionsAsync(1, [new RolePosition(2, 1), null!]));
        Assert.Empty(_rest.Handler.Requests);
    }
}

/// <summary>Rate-limit events of the fourth round: no token in a route, and raised after the limiter let go of its locks. Subscribes to the static rate-limit events.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage4RateLimitFixTests
{
    private static async Task ExhaustGlobalAsync(RateLimiter limiter)
    {
        for (int i = 1; i <= 50; i++)
        {
            using RateLimitHandle handle = await limiter.AcquireAsync(HttpMethod.Get, $"/users/{i}", CancellationToken.None);
        }
    }

    private static HttpResponseMessage Reply(string bucket, bool tooMany)
    {
        HttpResponseMessage reply = new(tooMany ? (HttpStatusCode)429 : HttpStatusCode.OK);
        reply.Headers.Add("X-RateLimit-Bucket", bucket);
        reply.Headers.Add("X-RateLimit-Limit", "5");
        reply.Headers.Add("X-RateLimit-Remaining", "4");
        reply.Headers.Add("X-RateLimit-Reset-After", "5");
        if (tooMany) reply.Headers.Add("Retry-After", "5");
        return reply;
    }

    [Fact]
    public async Task A_webhook_token_does_not_reach_the_global_wait_event()
    {
        ManualClock clock = new(); // the global limit never refills, so the calls below wait
        using RateLimiter limiter = new(clock) { ApplicationId = 111 };
        ConcurrentQueue<string> seen = [];
        EventHandler<RateLimitPreEmptiveWaitEvent> handler = (_, e) => { if (e.IsGlobal && e.Route.StartsWith("/webhooks/222/", StringComparison.Ordinal)) seen.Enqueue(e.Route); };
        RateLimitEventManager.PreEmptiveWait += handler;
        using CancellationTokenSource cancel = new();
        try
        {
            await ExhaustGlobalAsync(limiter);
            Task waiting = limiter.AcquireAsync(HttpMethod.Post, "/webhooks/222/SECRETTOKEN", cancel.Token).AsTask();

            Assert.True(seen.TryDequeue(out string? route)); // raised before AcquireAsync returned
            Assert.DoesNotContain("SECRETTOKEN", route, StringComparison.Ordinal);
            Assert.Equal("/webhooks/222/***", route);

            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            RateLimitEventManager.PreEmptiveWait -= handler;
        }
    }

    [Fact]
    public async Task A_global_wait_handler_runs_after_the_global_lock_is_let_go()
    {
        ManualClock clock = new();
        using RateLimiter limiter = new(clock);
        bool otherCallQueuedWhileHandlerRan = false;
        int entered = 0;
        Task? other = null;
        using CancellationTokenSource cancel = new();
        EventHandler<RateLimitPreEmptiveWaitEvent> handler = (_, e) =>
        {
            if (!e.IsGlobal || e.Route != "/channels/777001/messages" || Interlocked.Increment(ref entered) != 1) return;
            // A call on another thread has to take the global lock to queue itself: with the lock held across the
            // handler it can't, and this wait runs out
            other = Task.Run(() => limiter.AcquireAsync(HttpMethod.Get, "/channels/777002/messages", cancel.Token).AsTask());
            otherCallQueuedWhileHandlerRan = SpinWait.SpinUntil(() => limiter.GlobalWaiting >= 2, TimeSpan.FromSeconds(10));
        };
        RateLimitEventManager.PreEmptiveWait += handler;
        try
        {
            await ExhaustGlobalAsync(limiter);
            Task first = limiter.AcquireAsync(HttpMethod.Get, "/channels/777001/messages", cancel.Token).AsTask();

            Assert.True(otherCallQueuedWhileHandlerRan);
            Assert.Equal(2, limiter.GlobalWaiting);

            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(10)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other!.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            RateLimitEventManager.PreEmptiveWait -= handler;
        }
    }

    [Fact]
    public async Task A_rate_limit_hit_handler_runs_after_the_bucket_is_let_go()
    {
        using RateLimiter limiter = new();
        bool bucketFreeInHandler = false;
        EventHandler<RateLimitHitEvent> handler = (_, e) =>
        {
            if (!e.BucketId.StartsWith("stage4-hit", StringComparison.Ordinal)) return;
            // The same bucket is used again from another thread, which has to take the bucket's lock: held across the
            // handler it can't, and this wait runs out
            Task other = Task.Run(() => limiter.UpdateFromResponseAsync(HttpMethod.Post, "/channels/777003/messages", Reply("stage4-hit", tooMany: false)));
            bucketFreeInHandler = other.Wait(TimeSpan.FromSeconds(10));
        };
        RateLimitEventManager.RateLimitHit += handler;
        try
        {
            await limiter.Handle429Async(HttpMethod.Post, "/channels/777003/messages", Reply("stage4-hit", tooMany: true), CancellationToken.None);
        }
        finally
        {
            RateLimitEventManager.RateLimitHit -= handler;
        }

        Assert.True(bucketFreeInHandler);
    }

    [Fact]
    public async Task A_bucket_update_handler_runs_after_the_bucket_is_let_go()
    {
        using RateLimiter limiter = new();
        bool bucketFreeInHandler = false;
        int entered = 0;
        EventHandler<RateLimitBucketUpdateEvent> handler = (_, e) =>
        {
            if (!e.BucketId.StartsWith("stage4-update", StringComparison.Ordinal) || Interlocked.Increment(ref entered) != 1) return;
            Task other = Task.Run(() => limiter.Handle429Async(HttpMethod.Post, "/channels/777004/messages", Reply("stage4-update", tooMany: true), CancellationToken.None));
            bucketFreeInHandler = other.Wait(TimeSpan.FromSeconds(10));
        };
        RateLimitEventManager.BucketUpdated += handler;
        try
        {
            await limiter.UpdateFromResponseAsync(HttpMethod.Post, "/channels/777004/messages", Reply("stage4-update", tooMany: false));
        }
        finally
        {
            RateLimitEventManager.BucketUpdated -= handler;
        }

        Assert.True(bucketFreeInHandler);
    }

    [Fact]
    public async Task A_handler_that_throws_neither_fails_the_call_nor_stops_the_next_handler()
    {
        ManualClock clock = new();
        using RateLimiter limiter = new(clock);
        int second = 0;
        EventHandler<RateLimitPreEmptiveWaitEvent> throwing = (_, e) => { if (e.Route == "/channels/777005/messages") throw new InvalidOperationException("a faulty handler"); };
        EventHandler<RateLimitPreEmptiveWaitEvent> counting = (_, e) => { if (e.Route == "/channels/777005/messages") Interlocked.Increment(ref second); };
        RateLimitEventManager.PreEmptiveWait += throwing;
        RateLimitEventManager.PreEmptiveWait += counting;
        using CancellationTokenSource cancel = new();
        try
        {
            await ExhaustGlobalAsync(limiter);
            Task waiting = limiter.AcquireAsync(HttpMethod.Get, "/channels/777005/messages", cancel.Token).AsTask(); // doesn't throw

            Assert.Equal(1, Volatile.Read(ref second));
            Assert.Equal(1, limiter.GlobalWaiting); // the call waits as usual

            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            RateLimitEventManager.PreEmptiveWait -= throwing;
            RateLimitEventManager.PreEmptiveWait -= counting;
        }
    }
}

/// <summary>Bot fixes of the fourth round. These build bots, which read the static generated registry.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage4CoreBotFixTests : IDisposable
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

    private static List<LogMessage> Capture(DiscordBot bot)
    {
        List<LogMessage> logs = [];
        Field<NativeLogger>(bot, "_logger").Logged += (_, m) => { lock (logs) logs.Add(m); };
        return logs;
    }

    /// <summary>Stops the bot at the end of a test. Stopping has tests of its own: a failure here must not replace the failure of the test that is ending.</summary>
    private static async Task StopQuietlyAsync(DiscordBot bot)
    {
        Exception? stopFailure = await Record.ExceptionAsync(() => bot.StopAsync());
        _ = stopFailure;
    }

    private static RawGatewayEvent Raw() => new() { Name = "TEST", Data = default, ShardId = 0, Sequence = 1 };

    // ---- The raw event queue logs one warning per full spell, not two per event the handler finishes ----

    [Fact]
    public void A_full_spell_of_the_raw_queue_is_one_warning_and_ends_once_the_queue_is_half_empty()
    {
        using DiscordBot bot = Bot();
        List<LogMessage> logs = Capture(bot);
        int Count(string text) { lock (logs) return logs.Count(m => m.Message.Contains(text, StringComparison.Ordinal)); }

        for (int i = 0; i < DiscordBot.RawEventQueueCapacity; i++) bot.QueueRawEvent(Raw());
        Assert.Equal(0, Count("full"));
        bot.QueueRawEvent(Raw()); // dropped: the first of the spell
        Assert.Equal(1, Count("is full"));

        // The handler loop frees one place and the receive loop fills it again, over and over
        for (int i = 0; i < 5; i++)
        {
            Assert.True(bot.RawEventReaderForTests.TryRead(out _));
            bot.QueueRawEvent(Raw()); // fits
            bot.QueueRawEvent(Raw()); // dropped again
        }
        Assert.Equal(1, Count("is full"));
        Assert.Equal(0, Count("room again"));

        // Down to half: the spell ends with one line, and a new one is a new warning
        while (bot.RawEventReaderForTests.Count >= DiscordBot.RawEventQueueCapacity / 2) Assert.True(bot.RawEventReaderForTests.TryRead(out _));
        bot.QueueRawEvent(Raw());
        Assert.Equal(1, Count("room again"));
        Assert.Equal(1, Count("is full"));
    }

    // ---- Cancelling the caller's token after the shards were stopped doesn't leave the bot without them ----

    [Fact]
    public async Task A_cancelled_caller_token_after_the_stop_does_not_leave_the_bot_without_shards()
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
        using CancellationTokenSource caller = new();
        try
        {
            await bot.StartAsync();
            _ = await server.NextConnectionAsync();
            _ = await server.NextConnectionAsync();
            Assert.Equal(2, manager.ShardCount);

            // The caller gives up just as the shards stop
            manager.ShardStopped += _ => caller.Cancel();
            await bot.RestartWithShardCountAsync(3, force: true, ct: caller.Token);

            Assert.True(caller.IsCancellationRequested);
            Assert.Equal(3, manager.ShardCount);
        }
        finally
        {
            await StopQuietlyAsync(bot);
        }
    }

    // ---- Presence set before shards exist reaches the shards that start later ----

    [Fact]
    public async Task A_presence_set_before_start_is_sent_by_a_shard_that_starts_later()
    {
        using FakeGateway server = new();
        _rest.Handler.Respond = request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/gateway/bot", StringComparison.Ordinal)
                ? """{"url":"wss://gateway.discord.gg","shards":1,"session_start_limit":{"total":1000,"remaining":1000,"reset_after":60000,"max_concurrency":1}}"""
                : "[]"),
        };
        DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        try
        {
            await bot.SetPresenceAsync("dnd", [BotActivity.Game("hidden")]); // no shard yet: nothing to wait for
            await bot.StartAsync();

            FakeConnection connection = await server.NextConnectionAsync();
            await connection.HelloAsync();
            await connection.ReadyAsync("session-1", server.ResumeUrl);

            // The presence reaches Discord either in the login or as its own update; either way it is "dnd"
            bool sawDnd = false;
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            while (!sawDnd && !timeout.IsCancellationRequested)
            {
                (int op, JsonElement payload, _) = await connection.ReceiveAsync();
                if (op == 2 && payload.GetProperty("d").TryGetProperty("presence", out JsonElement login))
                    sawDnd = login.GetProperty("status").GetString() == "dnd";
                else if (op == 3)
                    sawDnd = payload.GetProperty("d").GetProperty("status").GetString() == "dnd";
            }
            Assert.True(sawDnd, "No frame carried the presence.");
        }
        finally
        {
            await StopQuietlyAsync(bot);
        }
    }

    // ---- The server index is emptied when a session ends, as the cache is ----

    [Fact]
    public void A_session_reset_empties_the_server_index_of_servers_left_while_offline()
    {
        using DiscordBot bot = Bot();
        GatewayClient gateway = Field<GatewayClient>(bot, "_gateway");
        CoreReflection.Dispatch(bot, "GUILD_CREATE", Json.Parse("""{"id":"5","name":"five"}"""));
        CoreReflection.Dispatch(bot, "GUILD_CREATE", Json.Parse("""{"id":"6","name":"six"}"""));
        Assert.Equal(2, bot.IndexedServerCount);

        typeof(GatewayClient).GetMethod("EndSession", Private)!.Invoke(gateway, null); // the next login is fresh

        Assert.Equal(0, bot.IndexedServerCount);
    }

    [Fact]
    public void A_session_reset_empties_the_server_index_in_raw_mode_too()
    {
        using DiscordBot bot = DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", RawMode = true });
        GatewayClient gateway = Field<GatewayClient>(bot, "_gateway");
        CoreReflection.Dispatch(bot, "GUILD_CREATE", Json.Parse("""{"id":"5","name":"five"}"""));
        Assert.Equal(1, bot.IndexedServerCount);

        typeof(GatewayClient).GetMethod("EndSession", Private)!.Invoke(gateway, null);

        Assert.Equal(0, bot.IndexedServerCount);
    }

    [Fact]
    public async Task A_reshard_empties_the_server_index()
    {
        using FakeGateway server = new();
        _rest.Handler.Respond = request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/gateway/bot", StringComparison.Ordinal)
                ? """{"url":"wss://gateway.discord.gg","shards":1,"session_start_limit":{"total":1000,"remaining":1000,"reset_after":60000,"max_concurrency":16}}"""
                : "[]"),
        };
        DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false));
        try
        {
            await bot.StartAsync();
            _ = await server.NextConnectionAsync();
            CoreReflection.Dispatch(bot, "GUILD_CREATE", Json.Parse("""{"id":"5","name":"five"}"""));
            Assert.Equal(1, bot.IndexedServerCount);

            await bot.RestartWithShardCountAsync(2, force: true);

            Assert.Equal(0, bot.IndexedServerCount);
        }
        finally
        {
            await StopQuietlyAsync(bot);
        }
    }

    // ---- A worker's stopped shard also takes its servers out of the command registry ----

    [Fact]
    public void A_stopped_shards_servers_leave_the_command_registry()
    {
        using DiscordBot bot = Bot();
        // 5 and 6 belong to shard 0 of 1: the only shard
        CoreReflection.Dispatch(bot, "GUILD_CREATE", Json.Parse("""{"id":"5","name":"five"}"""));
        CoreReflection.Dispatch(bot, "GUILD_CREATE", Json.Parse("""{"id":"6","name":"six"}"""));
        object registry = Field<object>(bot, "_commandRegistry");
        System.Collections.IDictionary known = Field<System.Collections.IDictionary>(registry, "_guilds");
        Assert.True(known.Contains(5UL));
        Assert.True(known.Contains(6UL));

        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options);
        using Shard shard = new(gateway, 0, 1, new NativeLogger());
        bot.ForgetShardGuilds(shard);

        Assert.Empty(known);
        Assert.Equal(0, bot.IndexedServerCount);
    }

    // ---- A global list that failed to send is sent again later ----

    [Fact]
    public async Task A_global_list_that_failed_to_send_is_tried_again_after_a_delay()
    {
        CommandsTestClock clock = new();
        using DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithTimeProvider(clock));
        int puts = 0;
        _rest.Handler.Respond = request =>
        {
            if (request.Method != HttpMethod.Put) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            if (Interlocked.Increment(ref puts) == 1) throw new HttpRequestException("the network dropped");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        };

        bot.QueueGlobalList();
        // The first send failed and the retry waits on the fake clock: its delay timer exists, and no second send was made
        await CoreReflection.WaitUntilAsync(() => clock.ActiveTimers == 1);
        Assert.Equal(1, clock.ActiveTimers);
        Assert.Equal(1, Volatile.Read(ref puts));

        // Nothing goes out before the retry delay is over: only the fake clock moves it
        clock.Advance(TimeSpan.FromSeconds(31));
        await CoreReflection.WaitUntilAsync(() => Volatile.Read(ref puts) >= 2);
        Assert.Equal(2, Volatile.Read(ref puts));
        Assert.True(Field<bool>(bot, "_globalSent"));
    }

    [Fact]
    public async Task A_global_list_Discord_refuses_with_a_4xx_is_not_retried()
    {
        CommandsTestClock clock = new();
        using DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithTimeProvider(clock));
        int puts = 0;
        _rest.Handler.Respond = request =>
        {
            if (request.Method == HttpMethod.Put) Interlocked.Increment(ref puts);
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
        };

        bot.QueueGlobalList();
        await CoreReflection.WaitUntilAsync(() => Volatile.Read(ref puts) >= 1);
        // Wait for the background task to end; a retry would have left a delay timer on the clock
        await CoreReflection.WaitUntilAsync(() => Field<ConcurrentDictionary<Task, byte>>(bot, "_fireAndForgetTasks").IsEmpty);

        Assert.Equal(1, Volatile.Read(ref puts));
        Assert.Equal(0, clock.ActiveTimers);
    }

    // ---- The explicit global sync sends the empty list once a list was sent, as the automatic path does ----

    [Fact]
    public async Task The_global_list_is_sent_in_full_each_time_it_changes_and_not_when_it_is_the_same()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        MethodInfo sync = typeof(DiscordBot).GetMethod("SyncGlobalListAsync", Private)!;
        Task<RawRestResponse?> Sync(bool force) => (Task<RawRestResponse?>)sync.Invoke(bot, [force, CancellationToken.None])!;

        Assert.NotNull(await Sync(force: false));
        Assert.Null(await Sync(force: false)); // unchanged
        byte[] hash = Field<byte[]>(bot, "_globalHash");
        Assert.Equal(32, hash.Length); // SHA-256

        Field<System.Collections.IList>(bot, "_generatedManifests").Clear();
        typeof(DiscordBot).GetField("_globalDefinitions", Private)!.SetValue(bot, null);
        Assert.NotNull(await Sync(force: false)); // changed: the empty list goes
        Assert.Equal("[]", _rest.Handler.LastBody);
    }

    [Fact]
    public async Task With_the_last_commands_removed_the_explicit_sync_sends_the_empty_list_after_a_list_was_sent()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        await bot.SyncGlobalCommandsAsync();
        Field<System.Collections.IList>(bot, "_generatedManifests").Clear();
        typeof(DiscordBot).GetField("_definitionsForGuild", Private)!.SetValue(bot, null);
        typeof(DiscordBot).GetField("_globalDefinitions", Private)!.SetValue(bot, null);

        await bot.SyncGlobalCommandsAsync();

        Assert.Equal("[]", _rest.Handler.LastBody);
    }

    [Fact]
    public async Task The_explicit_sync_without_any_commands_that_never_sent_a_list_still_throws()
    {
        using DiscordBot bot = Bot();
        Field<System.Collections.IList>(bot, "_generatedManifests").Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(() => bot.SyncGlobalCommandsAsync());
        Assert.Empty(_rest.Handler.Requests);
    }

    // ---- A member fetched in raw mode doesn't cost a second call for the guild ----

    [Fact]
    public async Task In_raw_mode_getting_a_member_makes_one_call()
    {
        using DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithRawMode());
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Json.Member) };

        DiscordMember? member = await bot.GetMemberAsync("197038439483310086", "80351110224678912");

        Assert.NotNull(member);
        Assert.Single(_rest.Handler.Requests);
    }

    [Fact]
    public async Task Without_raw_mode_getting_a_member_still_fills_in_its_guild()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.Contains("/members/", StringComparison.Ordinal) ? Json.Member : Json.Guild),
        };

        DiscordMember? member = await bot.GetMemberAsync("197038439483310086", "80351110224678912");

        Assert.Equal("Testers", member?.Guild?.Name);
        Assert.Equal(2, _rest.Handler.Requests.Count);
    }

    // ---- The close reason of a rejected login is scrubbed before it is logged ----

    [Fact]
    public void A_close_reason_with_line_breaks_and_a_token_is_logged_as_one_clean_line()
    {
        using DiscordBot bot = Bot();
        GatewayClient gateway = Field<GatewayClient>(bot, "_gateway");
        List<LogMessage> logs = Capture(bot);
        typeof(GatewayClient).GetField("_autoReconnect", Private)!.SetValue(gateway, false); // as after a final close code
        const string Token = "MTA5ODc2NTQzMjEwOTg3NjU0.GaBcDe.abcdefghijklmnopqrstuvwxyz0123";

        bot.OnDisconnected(gateway, new WebSocketException(4004, $"Close: 4004 - bad\r\n[Error] FORGED line {Token}"));

        LogMessage line;
        lock (logs) line = Assert.Single(logs, m => m.Message.Contains("Authentication rejected", StringComparison.Ordinal));
        Assert.DoesNotContain('\n', line.Message);
        Assert.DoesNotContain('\r', line.Message);
        Assert.DoesNotContain(Token[..12], line.Message, StringComparison.Ordinal);
        Assert.Contains("FORGED line", line.Message, StringComparison.Ordinal); // the text is kept, on the same line
    }

    // ---- A stopped bot's stop token is cancelled, not an ObjectDisposedException ----

    [Fact]
    public async Task The_stop_token_of_a_stopped_bot_is_cancelled_and_does_not_throw()
    {
        DiscordBot bot = Bot();
        Assert.False(bot.StopToken.IsCancellationRequested);

        await bot.StopAsync();

        Assert.True(bot.StopToken.IsCancellationRequested);
    }
}

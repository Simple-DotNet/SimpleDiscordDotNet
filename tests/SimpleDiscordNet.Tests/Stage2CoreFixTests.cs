using System.Collections;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Statistics;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round-2 fixes in the rate limiter, traffic control and the REST client. The limiter raises the static
/// RateLimitEventManager events; nothing here subscribes to them (the tests that do filter by their own route or bucket).
/// </summary>
public sealed class Stage2CoreRestFixTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>A clock the test moves by hand. Timers it makes run on real time (TimeProvider's own).</summary>
    private sealed class Clock : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private static HttpResponseMessage Reply(int remaining, double resetAfter, int limit = 5, HttpStatusCode status = HttpStatusCode.OK)
    {
        HttpResponseMessage response = new(status);
        response.Headers.Add("X-RateLimit-Bucket", "hash");
        response.Headers.Add("X-RateLimit-Limit", limit.ToString(CultureInfo.InvariantCulture));
        response.Headers.Add("X-RateLimit-Remaining", remaining.ToString(CultureInfo.InvariantCulture));
        response.Headers.Add("X-RateLimit-Reset-After", resetAfter.ToString(CultureInfo.InvariantCulture));
        return response;
    }

    private static async Task<bool> AdmittedAtOnceAsync(RateLimiter limiter, string route)
    {
        using CancellationTokenSource cts = new(300);
        try
        {
            using RateLimitHandle handle = await limiter.AcquireAsync(HttpMethod.Post, route, cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static RateLimitBucketInfo Bucket(RateLimiter limiter, string template)
        => limiter.GetAllBuckets().Single(b => b.Route == template);

    // ---- D-F1: a late reply in the current window can't raise the calls left ----

    [Fact]
    public async Task A_late_reply_with_more_left_does_not_let_more_calls_into_the_window_than_the_limit()
    {
        const string route = "/channels/1/messages";
        using RateLimiter limiter = new();

        // Call 1 is answered: limit 5, 4 left, the window ends in 30 s
        await limiter.UpdateFromResponseAsync(HttpMethod.Post, route, Reply(4, 30));

        // Calls 2 to 5 go out at once; the local count reaches 0
        int inFlight = 0;
        for (int i = 0; i < 4; i++)
            if (await AdmittedAtOnceAsync(limiter, route)) inFlight++;

        // The reply to call 2 arrives while calls 3 to 5 are still in flight: Discord counted 2 of 5, so it says 3 left
        await limiter.UpdateFromResponseAsync(HttpMethod.Post, route, Reply(3, 29.9));

        int extra = 0;
        for (int i = 0; i < 5; i++)
            if (await AdmittedAtOnceAsync(limiter, route)) extra++;

        Assert.Equal(4, inFlight);
        Assert.True(1 + inFlight + extra <= 5, $"The limiter let {1 + inFlight + extra} calls into a window whose limit is 5 ({extra} after the late reply).");
    }

    [Fact]
    public async Task A_reply_that_starts_a_new_window_is_taken_as_it_is()
    {
        const string route = "/channels/1/messages";
        Clock clock = new();
        using RateLimiter limiter = new(clock);
        await limiter.UpdateFromResponseAsync(HttpMethod.Post, route, Reply(4, 1));
        for (int i = 0; i < 4; i++) Assert.True(await AdmittedAtOnceAsync(limiter, route));

        clock.Advance(TimeSpan.FromSeconds(2)); // the window is over
        await limiter.UpdateFromResponseAsync(HttpMethod.Post, route, Reply(3, 1));

        Assert.Equal(3, Bucket(limiter, "/channels/:major/messages").Remaining);
    }

    // ---- D-F6: a 429 doesn't lengthen the window the bucket assumes ----

    [Fact]
    public async Task A_429_does_not_lengthen_the_window_a_bucket_assumes()
    {
        const string route = "/channels/1/messages";
        Clock clock = new();
        using RateLimiter limiter = new(clock);
        await limiter.UpdateFromResponseAsync(HttpMethod.Post, route, Reply(4, 1)); // the window is 1 s

        HttpResponseMessage limited = Reply(0, 60, status: HttpStatusCode.TooManyRequests);
        limited.Headers.Add("Retry-After", "60");
        await limiter.UpdateFromResponseAsync(HttpMethod.Post, route, limited);
        await limiter.Handle429Async(HttpMethod.Post, route, limited, None);

        clock.Advance(TimeSpan.FromSeconds(61)); // the 429's wait is over; the next window starts here
        using (await limiter.AcquireAsync(HttpMethod.Post, route, None)) { }

        RateLimitBucketInfo bucket = Bucket(limiter, "/channels/:major/messages");
        Assert.Equal(TimeSpan.FromSeconds(1), bucket.ResetAt - clock.GetUtcNow());
    }

    // ---- D-F4: slots a call took but won't use are given back ----

    [Fact]
    public async Task A_call_cancelled_while_it_waits_for_a_global_slot_gives_back_its_route_slot()
    {
        const string route = "/channels/1/messages";
        Clock clock = new(); // stands still: the global second never ends
        using RateLimiter limiter = new(clock);
        limiter.SetGlobalLimitScale(0.02); // 1 call a second
        using (await limiter.AcquireAsync(HttpMethod.Get, "/guilds/1", None)) { } // the second's one global slot
        await limiter.UpdateFromResponseAsync(HttpMethod.Post, route, Reply(1, 30));

        using CancellationTokenSource cts = new(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await limiter.AcquireAsync(HttpMethod.Post, route, cts.Token));

        Assert.Equal(1, Bucket(limiter, "/channels/:major/messages").Remaining);
    }

    [Fact]
    public async Task A_call_that_must_wait_again_for_its_route_gives_back_the_global_slot_it_holds()
    {
        const string route = "/channels/1/messages";
        Clock clock = new();
        using RateLimiter limiter = new(clock);
        limiter.SetGlobalLimitScale(0.02); // 1 call a second
        await limiter.UpdateFromResponseAsync(HttpMethod.Post, route, Reply(1, 0.5, limit: 1)); // one call per 0.5 s window
        using (await limiter.AcquireAsync(HttpMethod.Get, "/guilds/1", None)) { } // this second's global slot is used

        // Call 1 takes the route's slot and waits for a global slot
        using CancellationTokenSource first = new();
        Task<RateLimitHandle> call1 = limiter.AcquireAsync(HttpMethod.Post, route, first.Token).AsTask();
        Assert.False(call1.IsCompleted);

        // The route's window ends (the global second hasn't); call 2 takes the new window's slot and waits behind call 1
        clock.Advance(TimeSpan.FromSeconds(0.6));
        Task<RateLimitHandle> call2 = limiter.AcquireAsync(HttpMethod.Post, route, None).AsTask();
        Assert.False(call2.IsCompleted);

        // The global second ends: call 1 gets the new second's one slot, finds its route window over and must wait for
        // the next one, so the global slot it holds goes to call 2, whose route window is still running
        clock.Advance(TimeSpan.FromSeconds(0.45));
        limiter.RunTimersForTests(); // the one-second timers are run by hand, not waited for

        Task done = await Task.WhenAny(call2, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(call2, done);
        (await call2).Dispose();
        Assert.False(call1.IsCompleted);

        await first.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call1);
    }

    // ---- D-F5: only the bot's own interaction replies skip the caps ----

    [Fact]
    public async Task Only_webhook_calls_for_the_bots_application_skip_the_caps()
    {
        using RateLimiter limiter = new();
        TrafficControl traffic = new(limiter, _ => 7, null);
        ITrafficPolicy policy = traffic;
        traffic.SetServerRule(7, new TrafficRule { CallsPerMinute = 1, AtCap = AtCapAction.Drop });
        traffic.ApplicationId = 900;

        for (int i = 0; i < 3; i++)
        {
            ValueTask<RestTicket> reply = policy.AdmitAsync("/webhooks/900/interaction-token/messages/@original", None);
            Assert.True(reply.IsCompleted);
            Assert.Equal(RestPriority.High, (await reply).Priority);
        }

        Assert.True(policy.AdmitAsync("/webhooks/555/webhook-token", None).IsCompleted); // the cap's one call
        Exception? dropped = Record.Exception(() => { _ = policy.AdmitAsync("/webhooks/555/webhook-token", None); });
        Assert.IsType<RestCallDroppedException>(dropped);
        Assert.True(policy.AdmitAsync("/interactions/1/token/callback", None).IsCompleted); // always a reply
    }

    // ---- D-F3: putting slow mode back waits for turning it on ----

    private sealed class SlowModeRig
    {
        public readonly TrafficControl Traffic;
        private readonly ServerCounters _heavy = new();
        private readonly List<KeyValuePair<ulong, ServerCounters>> _servers;
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public SlowModeRig(RateLimiter limiter, HeavyServerSettings settings)
        {
            Traffic = new TrafficControl(limiter, _ => 0, null) { HeavyServers = settings };
            _servers = [new(7, _heavy)];
            for (ulong id = 100; id < 199; id++)
            {
                ServerCounters quiet = new();
                Interlocked.Increment(ref quiet.RestCalls);
                quiet.Sample(1);
                _servers.Add(new(id, quiet));
            }
        }

        private void Second(int calls, int messages)
        {
            Interlocked.Add(ref _heavy.RestCalls, calls);
            for (int i = 0; i < messages; i++) _heavy.CountMessage(i % 3 == 0 ? 2UL : 1UL); // channel 1 busiest, then 2
            _heavy.Sample(1);
            _now += TimeSpan.FromSeconds(1);
            Traffic.Evaluate(_servers, 0, _now);
        }

        // Server 7 floods calls, then messages in channels 1 and 2: it reaches SlowMode
        public void DriveToSlowMode()
        {
            Second(100, 0);
            Second(100, 0);
            Second(100, 60);
        }
    }

    [Fact]
    public async Task Slow_mode_put_back_while_it_is_still_being_turned_on_is_put_back_in_every_channel()
    {
        using RateLimiter limiter = new();
        SlowModeRig rig = new(limiter, new HeavyServerSettings { SlowModeEnabled = true, SlowModeChannels = 2, SlowModeSeconds = 10, CalmPeriod = TimeSpan.FromSeconds(30) });
        List<(ulong Channel, int Seconds)> writes = [];
        TaskCompletionSource secondWriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondWriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource slowOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource slowOff = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        rig.Traffic.ReadSlowMode = (_, _) => Task.FromResult<int?>(0);
        rig.Traffic.WriteSlowMode = (channel, seconds, _) =>
        {
            lock (writes) writes.Add((channel, seconds));
            if (Interlocked.Increment(ref calls) != 2) return Task.CompletedTask;
            secondWriteStarted.TrySetResult();
            return secondWriteGate.Task; // turning slow mode on in the second channel takes a while
        };
        rig.Traffic.StageChanged += (_, e) =>
        {
            if (e.To == ServerStage.SlowMode) slowOn.TrySetResult();
            else if (e.From == ServerStage.SlowMode) slowOff.TrySetResult();
        };

        rig.DriveToSlowMode();
        await secondWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Traffic.ResetStage(7); // the program resets the server while slow mode is still being turned on
        secondWriteGate.SetResult();
        await Task.WhenAll(slowOn.Task, slowOff.Task).WaitAsync(TimeSpan.FromSeconds(5));

        lock (writes)
        {
            foreach (ulong channel in new ulong[] { 1, 2 })
            {
                List<(ulong Channel, int Seconds)> mine = writes.Where(w => w.Channel == channel).ToList();
                Assert.True(mine.Count > 0 && mine[^1].Seconds == 0,
                    $"Slow mode was left on in channel {channel}: " + string.Join(", ", writes.Select(w => $"({w.Channel},{w.Seconds})")));
            }
        }
    }

    // ---- S3-1: every reply body is read within a size cap and a time limit ----

    private static TcpListener Listen()
    {
        TcpListener l = new(IPAddress.Loopback, 0);
        l.Start();
        return l;
    }

    private static int Port(TcpListener l) => ((IPEndPoint)l.LocalEndpoint).Port;

    // Accepts connections; for each, reads the request head, runs the answer, then holds the connection open
    private static async Task ServeAsync(TcpListener listener, Func<NetworkStream, Task> answer, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        NetworkStream s = client.GetStream();
                        byte[] buf = new byte[8192];
                        StringBuilder head = new();
                        while (!head.ToString().Contains("\r\n\r\n"))
                        {
                            int n = await s.ReadAsync(buf, ct);
                            if (n == 0) return;
                            head.Append(Encoding.ASCII.GetString(buf, 0, n));
                        }
                        try { await answer(s); } catch { }
                        try { await Task.Delay(Timeout.Infinite, ct); } catch { }
                    }
                    // Not started with ct: a start cancelled before the lambda runs would never dispose the accepted client
                }, CancellationToken.None);
            }
        }
        catch
        {
            // Stopped
        }
    }

    private static RestClient NewRest(HttpClient http, int port)
        => new(http, "test-token", Json.Options, new NativeLogger(), new RateLimiter(), $"http://127.0.0.1:{port}/api/v10");

    private static async Task<Exception?> StalledBodyAsync(Func<RestClient, Task> call)
    {
        using CancellationTokenSource stop = new();
        using TcpListener listener = Listen();
        // Headers, then one byte of a 100-byte body, then nothing
        _ = ServeAsync(listener, async s =>
        {
            await s.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 100\r\n\r\n{"));
            await s.FlushAsync();
        }, stop.Token);

        using HttpClient http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(1) };
        using RestClient rest = NewRest(http, Port(listener));
        Task running = call(rest);
        Task done = await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(8)));
        await stop.CancelAsync();
        Assert.Same(running, done); // ended near the HttpClient's 1 s timeout, not left waiting
        return await Record.ExceptionAsync(() => running);
    }

    [Fact]
    public async Task A_typed_call_whose_body_stalls_ends_at_the_HttpClient_timeout()
    {
        Exception? ex = await StalledBodyAsync(rest => rest.GetAsync<DiscordUser>("/users/1", None));
        Assert.IsType<TaskCanceledException>(ex);
        Assert.IsType<TimeoutException>(ex!.InnerException);
    }

    [Fact]
    public async Task A_raw_call_whose_body_stalls_ends_at_the_HttpClient_timeout()
    {
        Exception? ex = await StalledBodyAsync(rest => rest.SendRawAsync(HttpMethod.Get, "/users/1", ReadOnlyMemory<byte>.Empty, null, None));
        Assert.IsType<TaskCanceledException>(ex);
    }

    [Fact]
    public async Task A_typed_reply_that_decompresses_past_the_cap_is_refused()
    {
        using CancellationTokenSource stop = new();
        using TcpListener listener = Listen();
        int nameLength = 20 * 1024 * 1024; // over the 16 MiB cap once decompressed
        byte[] gz;
        using (MemoryStream ms = new())
        {
            using (GZipStream z = new(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                z.Write(Encoding.ASCII.GetBytes("{\"id\":\"1\",\"username\":\""));
                byte[] chunk = new byte[1024 * 1024];
                Array.Fill(chunk, (byte)'a');
                for (int i = 0; i < nameLength / chunk.Length; i++) z.Write(chunk);
                z.Write(Encoding.ASCII.GetBytes("\"}"));
            }
            gz = ms.ToArray();
        }
        _ = ServeAsync(listener, async s =>
        {
            await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Encoding: gzip\r\nContent-Length: {gz.Length}\r\n\r\n"));
            await s.WriteAsync(gz);
            await s.FlushAsync();
        }, stop.Token);

        using HttpClient http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, AutomaticDecompression = DecompressionMethods.GZip }) { Timeout = TimeSpan.FromSeconds(30) };
        using RestClient rest = NewRest(http, Port(listener));

        Exception? ex = await Record.ExceptionAsync(() => rest.GetAsync<DiscordUser>("/users/1", None));
        await stop.CancelAsync();
        Assert.IsType<HttpRequestException>(ex);
        Assert.Contains("larger than the 16 MiB", ex!.Message, StringComparison.Ordinal); // the cap's own refusal, not another failure
    }

    /// <summary>Content that says it is 40 MiB long and notes whether anything read it.</summary>
    private sealed class HugeLengthContent : HttpContent
    {
        public bool Read { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Read = true;
            return Task.CompletedTask;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 40L * 1024 * 1024;
            return true;
        }
    }

    [Fact]
    public async Task A_typed_reply_whose_length_is_over_the_cap_is_refused_before_it_is_read()
    {
        using RestFixture f = new();
        HugeLengthContent content = new();
        f.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content };

        Exception? ex = await Record.ExceptionAsync(() => f.Rest.GetAsync<DiscordUser>("/users/1", None));

        Assert.IsType<HttpRequestException>(ex);
        Assert.Contains("larger than the 16 MiB", ex!.Message, StringComparison.Ordinal);
        Assert.False(content.Read);
    }

    /// <summary>A long body of 'a' that counts what was read from it.</summary>
    private sealed class CountingStream(long length) : Stream
    {
        private long _position;
        public long BytesRead => Interlocked.Read(ref _position);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(count, length - _position);
            Array.Fill(buffer, (byte)'a', offset, n);
            Interlocked.Add(ref _position, n);
            return n;
        }
    }

    [Fact]
    public async Task An_error_body_is_cut_at_64_KiB_and_the_call_still_fails_with_its_status()
    {
        using RestFixture f = new();
        CountingStream body = new(32L * 1024 * 1024);
        f.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(body) };

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => f.Rest.GetAsync<DiscordUser>("/users/1", None));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.True(body.BytesRead <= 2 * 64 * 1024 + 1, $"{body.BytesRead} bytes of the error body were read.");
    }

    // ---- S3-2: a page loop stops when the server doesn't move on ----

    [Fact]
    public async Task Pinned_messages_stop_when_the_page_does_not_move_on()
    {
        using RestFixture f = new();
        string page = "{\"items\":[{\"pinned_at\":\"2020-01-01T00:00:00+00:00\",\"message\":" + Json.Message + "}],\"has_more\":true}";
        f.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "application/json") };

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        DiscordMessage[] pins = await f.Rest.GetPinnedMessagesAsync("290926798999357250", cts.Token);

        Assert.Single(pins);
        Assert.Equal(2, f.Handler.Requests.Count);
    }

    // ---- S3-4: empty route segments ----

    [Fact]
    public async Task A_raw_route_with_an_empty_segment_is_refused()
    {
        using RestFixture f = new();
        await Assert.ThrowsAsync<ArgumentException>(() => f.Rest.SendRawAsync(HttpMethod.Get, "//webhooks/1/token", ReadOnlyMemory<byte>.Empty, null, None));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Rest.SendRawAsync(HttpMethod.Get, "/webhooks/1//token", ReadOnlyMemory<byte>.Empty, null, None));
        Assert.Empty(f.Handler.Requests);
    }

    [Theory]
    [InlineData("//webhooks/1/secret-token")]
    [InlineData("/webhooks/1//secret-token")]
    [InlineData("/interactions//1/secret-token/callback")]
    public void Redact_finds_the_token_past_empty_segments(string route)
    {
        string redacted = RestRoute.Redact(route);
        Assert.DoesNotContain("secret-token", redacted);
        Assert.Contains("***", redacted);
    }

    [Fact]
    public void Redact_leaves_routes_without_a_token_as_they_are()
    {
        Assert.Equal("//channels/1/messages", RestRoute.Redact("//channels/1/messages"));
        Assert.Equal("/webhooks/1/***", RestRoute.Redact("/webhooks/1/token"));
    }
}

/// <summary>Round-2 fixes in the bot: these build bots, which read the static generated registry.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage2CoreBotFixTests : IDisposable
{
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private DiscordBot Bot()
    {
        DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        // The bot's own client is replaced and disposed (its rate limiter's timers stop); the bot disposes the stub's
        bot.UseRestForTests(_rest.Rest, "900");
        return bot;
    }

    private void RespondWith(string json)
        => _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    // ---- D-F2: removing the last attribute commands still sends the (empty) global list ----

    [Fact]
    public async Task With_no_attribute_commands_left_the_global_list_is_sent_again_when_one_was_sent()
    {
        using DiscordBot bot = Bot();
        TaskCompletionSource<string?> second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        _rest.Handler.Respond = _ =>
        {
            if (Interlocked.Increment(ref requests) == 2) second.TrySetResult(_rest.Handler.LastBody);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        };

        await bot.SyncGlobalCommandsAsync(); // the list with this assembly's commands is sent

        // Every attribute command is removed, as RemoveCommands of the last command assembly leaves it
        ((IList)typeof(DiscordBot).GetField("_generatedManifests", Private)!.GetValue(bot)!).Clear();
        typeof(DiscordBot).GetField("_definitionsForGuild", Private)!.SetValue(bot, null);
        typeof(DiscordBot).GetField("_globalDefinitions", Private)!.SetValue(bot, null);
        bot.QueueGlobalList();

        string? body = await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("[]", body);
    }

    // ---- D-F7: the guild data load is tracked, so stopping waits for it ----

    [Fact]
    public async Task The_guild_data_load_after_GUILD_CREATE_is_tracked()
    {
        using DiscordBot bot = Bot();
        // The channel read of the load is held, so the load can't have finished when the count is read
        using ManualResetEventSlim release = new(false);
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _rest.Handler.Respond = _ =>
        {
            reached.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
        };
        GuildCreateEvent created = new() { Guild = new DiscordGuild { Id = 41771983423143999, Name = "g" } };

        bot.OnGuildCreate(null, created);
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(bot.BackgroundTaskCount >= 1, "The guild data load isn't tracked.");
        }
        finally
        {
            release.Set();
        }
        await CoreReflection.WaitUntilAsync(() => bot.BackgroundTaskCount == 0);
        Assert.Equal(0, bot.BackgroundTaskCount); // and the tracking ends with the load
    }

    // ---- S3-2: page loops stop when the server doesn't move on ----

    [Fact]
    public async Task Poll_voters_stop_when_the_page_does_not_move_on()
    {
        using DiscordBot bot = Bot();
        string users = string.Join(",", Enumerable.Range(1, 100).Select(i => $"{{\"id\":\"{i}\",\"username\":\"u{i}\"}}"));
        RespondWith("{\"users\":[" + users + "]}");

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        IEnumerable<DiscordUser> voters = await bot.GetPollVotersAsync(1UL, 2UL, 1, cts.Token);

        Assert.Equal(100, voters.Count());
        Assert.Equal(2, _rest.Handler.Requests.Count);
    }

    [Fact]
    public async Task The_bots_server_list_stops_when_the_page_does_not_move_on()
    {
        using DiscordBot bot = Bot();
        string guilds = string.Join(",", Enumerable.Range(1, 200).Select(i => $"{{\"id\":\"{i}\",\"name\":\"g{i}\"}}"));
        RespondWith("[" + guilds + "]");

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        DiscordGuild[] all = await bot.GetAllCurrentUserGuildsAsync(cts.Token);

        Assert.Equal(200, all.Length);
        Assert.Equal(2, _rest.Handler.Requests.Count);
    }

    // ---- S3-3: message search's retry_after is kept within bounds ----

    [Fact]
    public async Task A_negative_search_retry_after_counts_as_missing()
    {
        using DiscordBot bot = Bot();
        RespondWith("{\"retry_after\":-5}");

        IEnumerable<DiscordMessage> found = await bot.SearchMessagesAsync(1UL, "x");

        Assert.Empty(found);
        Assert.Single(_rest.Handler.Requests); // not tried again
    }

    [Fact]
    public async Task A_huge_search_retry_after_waits_an_hour_rather_than_throwing()
    {
        // The search waits on the bot's clock, so the test sees each wait begin and ends it by moving the clock: the
        // call is known to be at its wait (no cancel that could come before it) and no real time passes
        ShardingTestClock clock = new();
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithTimeProvider(clock).Build();
        bot.UseRestForTests(_rest.Rest, "900");
        RespondWith("""{"retry_after":1e300}""");

        using CancellationTokenSource safety = new(TimeSpan.FromSeconds(60)); // only so a hang ends the test
        Task<IEnumerable<DiscordMessage>> search = bot.SearchMessagesAsync(1UL, "x", ct: safety.Token);
        int waits = 0;
        while (true)
        {
            await CoreReflection.WaitUntilAsync(() => search.IsCompleted || clock.PendingTimers > 0);
            if (search.IsCompleted) break;
            waits++;
            clock.Advance(TimeSpan.FromSeconds(RateLimitBucket.MaxWaitSeconds)); // the longest a wait can be: ends every one
        }

        // Not an OverflowException from the wait (SearchRetryDelay has its own test): three waits, then the empty answer
        Assert.Empty(await search);
        Assert.Equal(3, waits);
        Assert.Equal(4, _rest.Handler.Requests.Count);
    }
}

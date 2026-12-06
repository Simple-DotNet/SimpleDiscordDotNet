using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// A clock that only moves when told to. Timers made from it (Task.Delay with this clock) fire when it passes their time.
/// </summary>
internal sealed class ShardingTestClock : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<ClockTimer> _timers = [];
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddYears(55);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock) return _now;
    }

    /// <summary>Timers made and not yet fired or disposed: waits parked until the test moves the clock.</summary>
    public int PendingTimers
    {
        get { lock (_lock) return _timers.Count; }
    }

    public void Advance(TimeSpan by)
    {
        List<ClockTimer> due;
        lock (_lock)
        {
            _now += by;
            due = _timers.Where(t => t.Due <= _now).ToList();
            foreach (ClockTimer timer in due) _timers.Remove(timer);
        }
        foreach (ClockTimer timer in due) timer.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ClockTimer timer = new(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class ClockTimer(ShardingTestClock clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset Due { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._lock)
            {
                clock._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = clock._now + dueTime;
                clock._timers.Add(this);
            }
            return true;
        }

        public void Dispose()
        {
            lock (clock._lock) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Rate limit buckets: a window that ends lets in at most its limit, not every call.</summary>
public class ShardingBucketTests
{
    private static HttpResponseMessage Limits(int limit, int remaining, double resetAfter)
    {
        HttpResponseMessage response = new(HttpStatusCode.OK);
        response.Headers.Add("X-RateLimit-Limit", limit.ToString(CultureInfo.InvariantCulture));
        response.Headers.Add("X-RateLimit-Remaining", remaining.ToString(CultureInfo.InvariantCulture));
        response.Headers.Add("X-RateLimit-Reset-After", resetAfter.ToString(CultureInfo.InvariantCulture));
        return response;
    }

    /// <summary>
    /// The calls that got through once every other call is parked on a timer of the clock, which only the test moves:
    /// from then no more can follow, so the count is final for this window.
    /// </summary>
    private static async Task<int> CountWhenSettledAsync(Task[] calls, int expected, ShardingTestClock clock)
    {
        await Cluster.WaitUntilAsync(() =>
            {
                int done = calls.Count(c => c.IsCompleted);
                return done >= expected && clock.PendingTimers == calls.Length - done;
            }, TimeSpan.FromSeconds(5),
            () => $"{calls.Count(c => c.IsCompleted)} of {calls.Length} done, expected {expected}; {clock.PendingTimers} waiting on the clock");
        return calls.Count(c => c.IsCompleted);
    }

    [Fact]
    public async Task After_a_reset_only_the_limit_gets_through_until_the_next_one()
    {
        ShardingTestClock clock = new();
        RateLimitBucket bucket = new("b", "/channels/:major/messages", clock);
        await bucket.UpdateFromHeadersAsync(Limits(5, 0, 0.2));
        clock.Advance(TimeSpan.FromSeconds(0.3));

        using CancellationTokenSource stop = new();
        Task[] calls = Enumerable.Range(0, 20).Select(_ => bucket.AcquireAsync(stop.Token).AsTask()).ToArray();
        int firstWindow = await CountWhenSettledAsync(calls, 5, clock);

        // No reply came: the next window is as long as the one Discord reported, and lets in 5 more
        clock.Advance(TimeSpan.FromSeconds(0.2));
        int secondWindow = await CountWhenSettledAsync(calls, 10, clock);
        await stop.CancelAsync();

        Assert.Equal(5, firstWindow);
        Assert.Equal(10, secondWindow);
    }

    [Fact]
    public async Task A_bucket_Discord_has_given_no_limit_for_does_not_hold_calls()
    {
        RateLimitBucket bucket = new("b", "/gateway/bot", new ShardingTestClock());

        Task[] calls = Enumerable.Range(0, 20).Select(_ => bucket.AcquireAsync(CancellationToken.None).AsTask()).ToArray();
        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_429_limits_a_bucket_Discord_had_given_no_limit_for()
    {
        ShardingTestClock clock = new();
        RateLimitBucket bucket = new("b", "/gateway/bot", clock);
        HttpResponseMessage tooMany = new(HttpStatusCode.TooManyRequests);
        tooMany.Headers.Add("Retry-After", "2");
        await bucket.Handle429Async(tooMany, CancellationToken.None);

        using CancellationTokenSource stop = new();
        Task waiting = bucket.AcquireAsync(stop.Token).AsTask();
        // Parked on the clock (or through, which the check below reports)
        await Cluster.WaitUntilAsync(() => waiting.IsCompleted || clock.PendingTimers == 1, TimeSpan.FromSeconds(5), () => $"{clock.PendingTimers} timers");
        bool waitedFirst = !waiting.IsCompleted;
        clock.Advance(TimeSpan.FromSeconds(2));
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(waitedFirst);
    }

    [Fact]
    public async Task A_call_waiting_for_its_route_holds_no_global_slot()
    {
        ShardingTestClock clock = new(); // never moves, so the global limit never refills
        using RateLimiter limiter = new(clock);
        limiter.SetGlobalLimitScale(0.02); // 1 a second
        HttpResponseMessage exhausted = Limits(5, 0, 30);
        exhausted.Headers.Add("X-RateLimit-Bucket", "hash");
        await limiter.UpdateFromResponseAsync(HttpMethod.Get, "/channels/1/messages", exhausted);

        using CancellationTokenSource stop = new();
        ValueTask<RateLimitHandle> waitingForRoute = limiter.AcquireAsync(HttpMethod.Get, "/channels/1/messages", stop.Token);
        ValueTask<RateLimitHandle> other = limiter.AcquireAsync(HttpMethod.Get, "/channels/2/messages", stop.Token);

        bool otherWentAtOnce = other.IsCompleted;
        bool firstStillWaiting = !waitingForRoute.IsCompleted;
        await stop.CancelAsync();

        Assert.True(firstStillWaiting);
        Assert.True(otherWentAtOnce, "The call waiting for its route's reset held the only global slot");
    }

    // The expected parts are written out, not taken from the single-purpose methods: those and Parse share their code
    // for the template and the top-level resource, so comparing them with each other could not fail. A webhook or
    // interaction token's resource is "id/hash": the hash varies by process, so only its start and the missing token are checked.
    [Theory]
    [InlineData("/channels/1/messages", "/channels/:major/messages", "1", false, false)]
    [InlineData("/channels/1/messages/2/reactions/%F0%9F%91%8D/@me", "/channels/:major/messages/:id/reactions/:emoji/@me", "1", false, false)]
    [InlineData("/guilds/5/members?limit=10", "/guilds/:major/members", "5", false, false)]
    [InlineData("/webhooks/1/secret/messages/2", "/webhooks/:major/:token/messages/:id", "1/", true, true)]
    [InlineData("/interactions/1/token/callback", "/interactions/:id/:token/callback", "1/", true, true)]
    [InlineData("/gateway/bot", "/gateway/bot", "", false, false)]
    [InlineData("/users/@me", "/users/@me", "", false, false)]
    [InlineData("", "", "", false, false)]
    public void Parsing_a_route_once_gives_the_parts_each_method_gives_and_the_parts_written_here(
        string route, string template, string major, bool exempt, bool hasToken)
    {
        RouteParts parts = RestRoute.Parse(route);

        Assert.Equal(template, parts.Template);
        if (hasToken) Assert.StartsWith(major, parts.Major);
        else Assert.Equal(major, parts.Major);
        Assert.DoesNotContain("secret", parts.Major);
        Assert.Equal(exempt, parts.GlobalExempt);
        Assert.Equal(parts.Template, RestRoute.GetTemplate(route));
        Assert.Equal(parts.Major, RestRoute.GetMajorParameter(route));
        Assert.Equal(parts.GlobalExempt, RestRoute.IsGlobalLimitExempt(route));
    }
}

/// <summary>Drop rules drop and never wait, even when calls race for the last slots.</summary>
public class ShardingTrafficDropTests
{
    [Fact]
    public async Task Racing_calls_on_a_drop_rule_either_go_at_once_or_are_dropped()
    {
        using RateLimiter limiter = new();
        TrafficControl traffic = new(limiter, _ => 0UL, null);
        traffic.SetChannelRule(5, new TrafficRule { CallsPerMinute = 50, AtCap = AtCapAction.Drop });
        ITrafficPolicy policy = traffic;

        int went = 0, dropped = 0, waited = 0;
        using CancellationTokenSource stop = new();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                try
                {
                    ValueTask<RestTicket> call = policy.AdmitAsync("/channels/5/messages", stop.Token);
                    if (call.IsCompleted) Interlocked.Increment(ref went);
                    else Interlocked.Increment(ref waited);
                }
                catch (RestCallDroppedException)
                {
                    Interlocked.Increment(ref dropped);
                }
            }
        })));
        await stop.CancelAsync();

        Assert.Equal(0, waited);
        Assert.Equal(50, went);
        Assert.Equal(350, dropped);
    }

    [Fact]
    public async Task A_call_its_server_drops_gives_back_its_channel_slot()
    {
        using RateLimiter limiter = new();
        TrafficControl traffic = new(limiter, route => route.StartsWith("/channels/5", StringComparison.Ordinal) ? 7UL : 0UL, null);
        traffic.SetChannelRule(5, new TrafficRule { CallsPerMinute = 3, AtCap = AtCapAction.Drop });
        traffic.SetServerRule(7, new TrafficRule { CallsPerMinute = 1, AtCap = AtCapAction.Drop });
        ITrafficPolicy policy = traffic;

        await policy.AdmitAsync("/channels/5/messages", default);
        for (int i = 0; i < 5; i++)
            await Assert.ThrowsAsync<RestCallDroppedException>(async () => await policy.AdmitAsync("/channels/5/messages", default));
        traffic.RemoveServerRule(7);

        // The channel's cap of 3 had one call taken; the five dropped calls took nothing
        await policy.AdmitAsync("/channels/5/messages", default);
        await policy.AdmitAsync("/channels/5/messages", default);
        await Assert.ThrowsAsync<RestCallDroppedException>(async () => await policy.AdmitAsync("/channels/5/messages", default));
    }
}

/// <summary>The cluster server refuses unauthenticated callers before reading a body, and doesn't flood the log.</summary>
public class ShardingServerTests : IDisposable
{
    private readonly string _url;
    private readonly ConcurrentQueue<string> _warnings = new();
    private readonly ShardHttpServer _server;

    public ShardingServerTests()
    {
        (_server, _url) = Cluster.StartServer(new NativeLogger(LogLevel.Warning, m => _warnings.Enqueue(m.Message)));
        _server.Map("POST", "/heartbeat", r => _server.RespondAsync(r, 204));
    }

    public void Dispose() => _server.Dispose();

    /// <summary>Sends a request head and the start of a chunked body that never ends, and returns the reply's status line.</summary>
    private async Task<string> SendUnfinishedAsync()
    {
        using TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, _server.Port);
        NetworkStream stream = client.GetStream();
        string head = $"POST /heartbeat HTTP/1.1\r\nHost: localhost:{_server.Port}\r\nTransfer-Encoding: chunked\r\n\r\n4000\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(new byte[1000]);

        // The server's transfer timeout is 30 seconds: a reply within 5 means it never waited for the body
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        // The status line may arrive in more than one read: read until its end
        byte[] buffer = new byte[256];
        int total = 0;
        string reply = string.Empty;
        while (!reply.Contains('\r') && total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token);
            if (read == 0) break;
            total += read;
            reply = Encoding.ASCII.GetString(buffer, 0, total);
        }
        int end = reply.IndexOf('\r');
        return end < 0 ? reply : reply[..end];
    }

    [Fact]
    public async Task An_unsigned_caller_is_refused_without_its_body_being_read()
    {
        string status = await SendUnfinishedAsync();

        Assert.StartsWith("HTTP/1.1 401", status);
    }

    [Fact]
    public async Task A_correctly_signed_call_on_an_unknown_session_is_refused_without_its_body_being_read()
    {
        // Signed with the cluster key over a declared length and a hash that fit it, so the signature check passes and only
        // the session is unknown: the refusal is the signed "Unknown or ended session" one, sent while the body is still owed
        string reply = await SendSignedUnfinishedAsync(ClusterCrypto.NewSessionId());

        Assert.StartsWith("HTTP/1.1 401", reply);
        Assert.Contains("Unknown or ended session", reply);
        Assert.Contains(ClusterAuth.SignatureHeader, reply, StringComparison.OrdinalIgnoreCase); // an unsigned refusal has none
    }

    /// <summary>
    /// Sends the head of a POST to /heartbeat signed with the cluster key on the given session, declares a 16000 byte body,
    /// sends 1000 bytes of it and returns what the server answers (head and as much of the body as arrives).
    /// </summary>
    private async Task<string> SendSignedUnfinishedAsync(string session)
    {
        const int declared = 16000;
        using TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, _server.Port);
        NetworkStream stream = client.GetStream();
        long time = ClusterAuth.NowMs();
        string nonce = ClusterAuth.NewNonce();
        string bodyHash = ClusterAuth.BodyHash(new byte[declared]);
        string signature = ClusterAuth.SignRequestHead(ClusterAuth.KeyFromSecret(Cluster.Secret), "POST", "/heartbeat", time, nonce, session, declared, bodyHash);
        string head = $"POST /heartbeat HTTP/1.1\r\nHost: localhost:{_server.Port}\r\n{ClusterAuth.TimeHeader}: {time.ToString(CultureInfo.InvariantCulture)}\r\n"
            + $"{ClusterAuth.NonceHeader}: {nonce}\r\n{ClusterAuth.BodyHashHeader}: {bodyHash}\r\n{ClusterAuth.SignatureHeader}: {signature}\r\n"
            + $"{ClusterCrypto.SessionHeader}: {session}\r\nContent-Length: {declared}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(new byte[1000]);

        // The server's transfer timeout is 30 seconds: an answer within 5 means it never waited for the rest of the body
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        StringBuilder reply = new();
        byte[] buffer = new byte[1024];
        while (!reply.ToString().Contains("Unknown or ended session", StringComparison.Ordinal))
        {
            int read = await stream.ReadAsync(buffer, timeout.Token);
            if (read == 0) break;
            reply.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
        return reply.ToString();
    }

    [Fact]
    public async Task Bodies_being_read_at_once_are_capped_across_all_callers()
    {
        using ShardHttpServer server = new("http://127.0.0.1:0", Cluster.Secret) { BodyBudget = 16 * 1024 };
        server.Start();

        // Two signed key exchanges that send their headers and then stall, holding 8000 bytes each
        async Task<TcpClient> StallAsync()
        {
            TcpClient client = new();
            await client.ConnectAsync(IPAddress.Loopback, server.Port);
            byte[] key = ClusterAuth.KeyFromSecret(Cluster.Secret);
            long time = ClusterAuth.NowMs();
            string nonce = ClusterAuth.NewNonce();
            string hash = ClusterAuth.BodyHash(new byte[8000]);
            string signed = $"{ClusterAuth.TimeHeader}: {time.ToString(CultureInfo.InvariantCulture)}\r\n{ClusterAuth.NonceHeader}: {nonce}\r\n{ClusterAuth.BodyHashHeader}: {hash}\r\n"
                + $"{ClusterAuth.SignatureHeader}: {ClusterAuth.SignRequestHead(key, "POST", ClusterCrypto.HelloPath, time, nonce, null, 8000, hash)}\r\n";
            string head = $"POST {ClusterCrypto.HelloPath} HTTP/1.1\r\nHost: localhost:{server.Port}\r\n{signed}Content-Length: 8000\r\n\r\n";
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(head + new string('x', 100)));
            return client;
        }
        using TcpClient first = await StallAsync();
        using TcpClient second = await StallAsync();
        // Both have taken their room before the third comes, however slowly the server reached them
        FieldInfo bodyBytes = typeof(ShardHttpServer).GetField("_bodyBytes", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await Cluster.WaitUntilAsync(() => (long)bodyBytes.GetValue(server)! >= 16_000, TimeSpan.FromSeconds(10),
            () => $"{bodyBytes.GetValue(server)} bytes reserved");
        using TcpClient third = await StallAsync();

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        byte[] buffer = new byte[256];
        int read = await third.GetStream().ReadAsync(buffer, timeout.Token);

        Assert.StartsWith("HTTP/1.1 503", Encoding.ASCII.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task Refused_calls_are_logged_once_and_then_counted()
    {
        using HttpClient client = NoProxyHttp.Client();
        for (int i = 0; i < 20; i++)
        {
            using HttpResponseMessage response = await client.GetAsync($"{_url}/health");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        Assert.Single(_warnings, w => w.StartsWith("Rejected a cluster request", StringComparison.Ordinal));

        // A minute on (the log's last warning moved back by hand), the next refusal is logged with the 19 not logged
        object refusals = typeof(ShardHttpServer).GetField("_refusals", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_server)!;
        FieldInfo lastLogged = refusals.GetType().GetField("_lastLogged", BindingFlags.Instance | BindingFlags.NonPublic)!;
        long interval = (long)refusals.GetType().GetField("IntervalMs", BindingFlags.Static | BindingFlags.Public)!.GetRawConstantValue()!;
        lastLogged.SetValue(refusals, (long)lastLogged.GetValue(refusals)! - interval);
        using (HttpResponseMessage response = await client.GetAsync($"{_url}/health"))
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        string[] logged = [.. _warnings.Where(w => w.StartsWith("Rejected a cluster request", StringComparison.Ordinal))];
        Assert.Equal(2, logged.Length);
        Assert.Contains("(19 more refused since the last warning)", logged[1], StringComparison.Ordinal);
        Assert.DoesNotContain("more refused", logged[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sessions_agreed_at_the_same_moment_never_pass_the_cap()
    {
        // The check-then-add race is a few instructions wide, so one round may miss it: many rounds, each on a store with
        // one place left and 16 threads released together, make a store that checks and adds in two steps fail at least once
        long forever = Environment.TickCount64 + 3_600_000;
        ClusterSession New() => new(ClusterCrypto.NewSessionId(), new byte[32], new byte[32], forever);
        for (int round = 0; round < 60; round++)
        {
            ClusterSessionStore store = new();
            for (int i = 0; i < ClusterSessionStore.MaxSessions - 1; i++) Assert.True(store.TryAdd(New()));

            int added = 0;
            using Barrier start = new(16);
            // Dedicated threads, so 16 of them are there together however few cores the machine has, and a wait that is never
            // answered fails the test after the limit instead of blocking it
            await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Factory.StartNew(() =>
            {
                ClusterSession session = New();
                Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(30)), "the other threads never arrived");
                if (store.TryAdd(session)) Interlocked.Increment(ref added);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(1, added);
            Assert.Equal(ClusterSessionStore.MaxSessions, store.Count);
        }
    }
}

/// <summary>
/// The coordinator's rules from the 2026-12-05 review, checked by sending heartbeats by hand.
/// </summary>
public class ShardingCoordinatorTests : IAsyncLifetime
{
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private readonly ConcurrentQueue<string> _log = new();
    private string _url = string.Empty;
    private ShardCoordinator? _coordinator;
    private EchoingWorkers? _workers;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // Every disposal runs even when stopping the coordinator throws
        await Cluster.DisposeAllAsync([], _coordinator is null ? [] : [_coordinator], [_client]);
    }

    private async Task StartAsync(ClusterTimings timings, int shards = 4)
    {
        NativeLogger logger = new(LogLevel.Information, m => _log.Enqueue($"{m.Level} {m.Message}"));
        (_coordinator, _url) = await Cluster.StartOriginalAsync(shards, timings, logger);
        _workers = new EchoingWorkers(_client, _url);
    }

    /// <summary>Sends a hand-built heartbeat that echoes the worker's latest token, as a real worker does.</summary>
    private Task<HeartbeatReply> SendAsync(WorkerHeartbeat heartbeat) => _workers!.SendAsync(heartbeat);

    private static WorkerHeartbeat Beat(string id, double cpu, int[] running, long term = 0)
        => new(id, $"http://{id}.test", term, null, running.ToList(), 4, [],
            new WorkerMetrics(cpu, 0, running.Select(s => new ShardMetrics(s, "Ready", 0, 50, 0, 0)).ToList()), Cluster.TestInstance, Cluster.NextSequence(), StartedAt: Cluster.TestStart);

    /// <summary>
    /// Each worker joins and echoes (two heartbeats, so it counts toward the majority), then the startup wait is ended by hand.
    /// The timings of the test must be long ones (<see cref="ClusterSteady"/>), so this helper waits for no clock. A test that
    /// relies on the balancer's own loop (BalanceInterval) does run in real time.
    /// </summary>
    private async Task WaitForGraceAsync(params (string Id, int[] Running)[] workers)
    {
        foreach ((string id, int[] running) in workers)
        {
            await SendAsync(Beat(id, 0, running));
            await SendAsync(Beat(id, 0, running));
        }
        await Stage3State.EndGraceAsync(_coordinator!);
    }

    [Fact]
    public async Task A_shard_granted_to_one_worker_is_not_granted_to_another_before_the_first_reports()
    {
        await StartAsync(ClusterSteady.Timings);
        await WaitForGraceAsync(("a", []));

        // a is let run every shard, and starts them as soon as the reply arrives: before any heartbeat says so
        HeartbeatReply a = await SendAsync(Beat("a", 0, []));
        HeartbeatReply bJoins = await SendAsync(Beat("b", 0, []));
        HeartbeatReply aRuns = await SendAsync(Beat("a", 0, [0, 1, 2, 3]));
        HeartbeatReply bWhileARuns = await SendAsync(Beat("b", 0, []));
        await SendAsync(Beat("a", 0, aRuns.Shards.ToArray()));
        HeartbeatReply bAfter = await SendAsync(Beat("b", 0, []));

        Assert.Equal(new[] { 0, 1, 2, 3 }, a.Shards);
        Assert.True(bJoins.LeaseGranted); // the coordinator and a are 2 of 3, so b's empty lists mean something
        Assert.Empty(bJoins.Shards);
        Assert.True(bWhileARuns.LeaseGranted);
        Assert.Empty(bWhileARuns.Shards);
        Assert.Equal(2, aRuns.Shards.Count);
        Assert.Equal(new[] { 0, 1, 2, 3 }.Except(aRuns.Shards), bAfter.Shards);
    }

    [Fact]
    public async Task A_shard_the_load_balancer_moved_is_not_moved_back()
    {
        // The balancer's own loop runs on real time (every 100 ms for 3.5 s here). The cooldown stays at its test default (an
        // hour): after the one move a holds a single shard, and a worker with one shard is never moved off, so a shorter
        // cooldown would change nothing in this test; the cooldown itself is tested on LoadBalancer.FindMoves
        // (LoadBalancerTests.A_worker_moved_from_recently_is_left_alone). What this guards is that the leveling of a joining worker isn't done again over the move.
        ClusterTimings timings = ClusterSteady.Timings with { BalanceInterval = TimeSpan.FromMilliseconds(100) };
        await StartAsync(timings);
        await WaitForGraceAsync(("a", [0, 1]), ("b", [2, 3]));

        // a is busy and b is idle; both run what each reply says
        int[] ra = [0, 1], rb = [2, 3];
        List<string> restarts = [];
        HashSet<int> stoppedOnA = [];
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(3.5))
        {
            HeartbeatReply a = await SendAsync(Beat("a", 0.95, ra));
            HeartbeatReply b = await SendAsync(Beat("b", 0.05, rb));
            stoppedOnA.UnionWith(ra.Except(a.Shards));
            restarts.AddRange(a.Shards.Except(ra).Where(stoppedOnA.Contains).Select(s => $"shard {s} back on a at {watch.ElapsedMilliseconds} ms"));
            ra = a.Shards.ToArray();
            rb = b.Shards.ToArray();
            await Task.Delay(50);
        }

        Assert.Empty(restarts);
        Assert.Single(_log, line => line.Contains("Moving shard", StringComparison.Ordinal));
        Assert.Single(stoppedOnA);
        Assert.Single(ra);
        Assert.Equal(3, rb.Length);
    }

    [Fact]
    public async Task A_handoff_after_a_split_adopts_the_current_view_and_stops_no_shard()
    {
        await StartAsync(ClusterSteady.Timings);
        await SendAsync(Beat("a", 0, [0, 1]));
        await SendAsync(Beat("c", 0, [2, 3]));

        // The split: the original hears nobody for longer than a lease, c is lost, and a temporary coordinator gives a all four
        // shards (what it heard from a is more recent than anything the original has)
        Stage5State.AgeHearing(_coordinator!, "a", ClusterSteady.Timings.Lease + TimeSpan.FromSeconds(1));
        Stage5State.AgeHearing(_coordinator!, "c", ClusterSteady.Timings.Lease + TimeSpan.FromSeconds(1));
        CoordinatorHandoffData handoff = new(
            Term: 1,
            FromCoordinatorId: "a",
            TotalShards: 4,
            MaxConcurrency: 1,
            Members: [new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, _url, true), new SuccessionEntry(2, "a", "http://a.test", false)],
            Peers: [new PeerNodeState("a", "http://a.test", [0, 1, 2, 3], [0, 1, 2, 3], null, 50, null)],
            FromInstance: Cluster.TestInstance,
            Sequence: Cluster.NextSequence());
        CoordinatorHandoffReply? accepted = await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", handoff);

        HeartbeatReply a = await SendAsync(Beat("a", 0, [0, 1, 2, 3], term: accepted!.Term));
        ClusterState? state = await _client.GetAsync<ClusterState>($"{_url}/cluster");

        Assert.True(a.LeaseGranted);
        Assert.Equal(new[] { 0, 1, 2, 3 }, a.Shards);
        Assert.Equal(new[] { "a" }, state!.Nodes.Select(n => n.ProcessId));
    }

    [Fact]
    public async Task A_shard_granted_by_the_temporary_coordinator_stays_held_after_a_handoff()
    {
        await StartAsync(ClusterSteady.Timings);

        // The temporary coordinator had moved shard 3 from a to b, after a had just been let run it
        CoordinatorHandoffData handoff = new(
            Term: 1,
            FromCoordinatorId: "a",
            TotalShards: 4,
            MaxConcurrency: 1,
            Members: [new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, _url, true), new SuccessionEntry(2, "a", "http://a.test", false), new SuccessionEntry(3, "b", "http://b.test", false)],
            Peers:
            [
                new PeerNodeState("a", "http://a.test", [0, 1, 2], [0, 1, 2], null, 50, null, GrantedShards: [0, 1, 2, 3]),
                new PeerNodeState("b", "http://b.test", [3], [], null, 50, null),
            ],
            FromInstance: Cluster.TestInstance,
            Sequence: Cluster.NextSequence());
        CoordinatorHandoffReply? accepted = await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", handoff);

        HeartbeatReply b = await SendAsync(Beat("b", 0, [], term: accepted!.Term));

        Assert.True(b.LeaseGranted); // granted, so the empty list is the coordinator's answer and not a refusal
        Assert.Empty(b.Shards);
    }

    [Fact]
    public async Task New_shards_log_in_one_per_bucket_per_spacing_across_the_cluster()
    {
        ClusterTimings timings = ClusterSteady.Timings with { IdentifySpacing = TimeSpan.FromSeconds(1) };
        await StartAsync(timings);
        await WaitForGraceAsync(("a", []), ("b", []));

        // Two workers that run what each reply says; max_concurrency is 1, so every shard is in one bucket
        Dictionary<string, int[]> running = new() { ["a"] = [], ["b"] = [] };
        // Each start was granted somewhere between sending the heartbeat and reading its reply, on the same clock the
        // coordinator spaces starts with. So when it keeps them a second apart, the reply with one start comes at least
        // a second after the heartbeat that got the one before was sent, however late either reply arrived.
        List<(TimeSpan Sent, TimeSpan Received)> starts = [];
        bool runningKept = true;
        Stopwatch watch = Stopwatch.StartNew();
        while (running.Values.Sum(r => r.Length) < 4 && watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            foreach (string id in running.Keys.ToArray())
            {
                TimeSpan sent = watch.Elapsed;
                HeartbeatReply reply = await SendAsync(Beat(id, 0, running[id]));
                TimeSpan received = watch.Elapsed;
                starts.AddRange(reply.Shards.Except(running[id]).Select(_ => (sent, received)));
                runningKept &= running[id].All(reply.Shards.Contains);
                running[id] = reply.Shards.ToArray();
            }
            await Task.Delay(50);
        }
        TimeSpan[] mostApart = starts.Zip(starts.Skip(1), (first, next) => next.Received - first.Sent).ToArray();

        Assert.Equal(4, running.Values.Sum(r => r.Length));
        Assert.Equal(4, starts.Count);
        Assert.All(mostApart, gap => Assert.True(gap >= timings.IdentifySpacing,
            $"starts between [{string.Join(", ", starts.Select(s => $"{s.Sent.TotalMilliseconds:F0}-{s.Received.TotalMilliseconds:F0}"))}] ms"));
        Assert.True(runningKept, "a shard already running was held back");
    }
}

/// <summary>Smaller fixes: metrics without a shard list, ShardStopped once, and shard info that copies guilds only when read.</summary>
public class ShardingPeerAndShardTests
{
    [Fact]
    public void Metrics_without_a_shard_list_do_not_break_the_load_balancer()
    {
        System.Text.Json.JsonSerializerOptions json = new(Serialization.DiscordJsonContext.Default.Options) { TypeInfoResolver = Serialization.DiscordJsonContext.Default };
        WorkerMetrics noList = JsonSerializer.Deserialize<WorkerMetrics>("""{"cpu_usage":0.95,"memory_usage_mb":1}""", json)!;
        WorkerMetrics nullEntry = JsonSerializer.Deserialize<WorkerMetrics>("""{"cpu_usage":0.95,"memory_usage_mb":1,"shards":[null]}""", json)!;
        PeerNode busy = new("a", "http://a.test");
        lock (busy.ShardsLock) busy.AssignedShards.AddRange([0, 1]);
        busy.RecordHeartbeat([0, 1], 4, noList);
        PeerNode alsoBusy = new("c", "http://c.test");
        lock (alsoBusy.ShardsLock) alsoBusy.AssignedShards.AddRange([2]);
        alsoBusy.RecordHeartbeat([2], 4, nullEntry);
        PeerNode idle = new("b", "http://b.test");
        lock (idle.ShardsLock) idle.AssignedShards.Add(3);
        idle.RecordHeartbeat([3], 4, new WorkerMetrics(0.1, 1, []));

        List<ShardMigrationRequest> moves = LoadBalancer.FindMoves([busy, alsoBusy, idle], 4, TimeSpan.Zero);
        string summary = LoadBalancer.GetLoadSummary([busy, alsoBusy, idle]);

        Assert.Equal("b", Assert.Single(moves).ToNode);
        Assert.Contains("a: 2 shards", summary);
    }

    [Fact]
    public async Task A_shard_stopped_while_connecting_raises_ShardStopped_once()
    {
        // A port bound and never listened on, held until the end of the test: a connection to it is refused, and no other test
        // can take the port in between (a port found free and then released could be)
        using Socket refusing = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        refusing.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int closedPort = ((IPEndPoint)refusing.LocalEndPoint!).Port;
        DiscordAddresses addresses = DiscordAddresses.Resolve(null, $"ws://127.0.0.1:{closedPort}/", useProxy: false);
        using ShardManager manager = new("token", DiscordIntents.Guilds, Json.Options, new NativeLogger(LogLevel.Critical), addresses: addresses);
        int stopped = 0;
        manager.ShardStopped += _ => Interlocked.Increment(ref stopped);
        // Stopped as soon as it exists, before it connects
        manager.ShardCreated += shard => manager.StopShardAsync(shard.Id).GetAwaiter().GetResult();

        await Assert.ThrowsAnyAsync<Exception>(() => manager.StartShardAsync(0, 1));

        Assert.Equal(1, stopped);
        Assert.Empty(manager.GetShardIds());
    }

    [Fact]
    public void Shard_info_copies_the_guild_list_only_when_it_is_read()
    {
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, shardId: 0, totalShards: 1, useProxy: false);
        using Shard shard = new(gateway, 0, 1, new NativeLogger(LogLevel.Critical));
        gateway.HandleDispatch("READY", Json.Parse("""{"session_id":"s","resume_gateway_url":"wss://x","guilds":[{"id":"10","unavailable":true}]}"""));

        ShardInfo info = shard.ToInfo();
        gateway.HandleDispatch("GUILD_CREATE", Json.Parse("""{"id":"20","name":"new"}"""));
        IReadOnlyList<ulong>? firstRead = info.GuildIds;
        gateway.HandleDispatch("GUILD_CREATE", Json.Parse("""{"id":"30","name":"newer"}"""));

        Assert.Equal([10UL, 20UL], firstRead!.Order());
        Assert.Same(firstRead, info.GuildIds); // kept once read
        Assert.Null(info.SharedWith(ShardSharePermission.All)!.GuildIds);
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using SimpleDiscordNet.Web;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Hand-built heartbeats that echo the token of each worker process's latest reply, as a real worker does. A new
/// process with a known worker's ID (another instance) starts without a token, as a real one does.
/// </summary>
internal sealed class EchoingWorkers(ShardHttpClient client, string url)
{
    private readonly ConcurrentDictionary<(string ProcessId, string? Instance), long> _tokens = new();
    private readonly ConcurrentDictionary<string, long> _starts = new();
    private long _startClock = ClusterAuth.NowMs() - 3_600_000;

    /// <summary>
    /// The time the test worker process with this instance reports it started: each instance this object sees gets a later
    /// time than the ones before it, so within one test a process built later is the newer one, as a restart is.
    /// </summary>
    public long StartOf(string instance) => _starts.GetOrAdd(instance, _ => Interlocked.Increment(ref _startClock));

    public WorkerHeartbeat Beat(string id, string instance, long sequence, params int[] running)
        => WithEcho(new(id, $"http://{id}.test", 0, null, running.ToList(), 4, [], new WorkerMetrics(0, 0, []), instance, sequence, StartedAt: StartOf(instance)));

    /// <summary>The heartbeat echoing the token of the latest reply to its worker process, unless it carries an echo already.</summary>
    public WorkerHeartbeat WithEcho(WorkerHeartbeat heartbeat)
        => heartbeat.Echo is null && _tokens.TryGetValue((heartbeat.ProcessId, heartbeat.Instance), out long token)
            ? heartbeat with { Echo = token }
            : heartbeat;

    /// <summary>Sends the heartbeat (with <see cref="WithEcho"/>) and remembers the reply's token for that worker process.</summary>
    public async Task<HeartbeatReply> SendAsync(WorkerHeartbeat heartbeat)
    {
        heartbeat = WithEcho(heartbeat);
        HeartbeatReply reply = (await client.PostAsync<WorkerHeartbeat, HeartbeatReply>($"{url}/heartbeat", heartbeat))!;
        if (reply.Token is { } token) _tokens[(heartbeat.ProcessId, heartbeat.Instance)] = token;
        return reply;
    }

    public Task<HeartbeatReply> SendAsync(string id, string instance, long sequence, params int[] running)
        => SendAsync(Beat(id, instance, sequence, running));
}

/// <summary>R2-S2-1: liveness is measured on the coordinator's own clock, from the token a heartbeat echoes.</summary>
public class Stage2HeldBackHeartbeatTests : IAsyncLifetime
{
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private readonly HttpClient _raw = NoProxyHttp.Client();
    private ShardCoordinator? _coordinator;
    private string _url = string.Empty;
    private const string InstanceA = "0123456789ABCDEF0123456789ABCDEF";
    private const string InstanceB = "00112233445566778899AABBCCDDEEFF";
    private const string InstanceC = "FFEEDDCCBBAA99887766554433221100";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // Every disposal runs even when stopping the coordinator throws
        await Cluster.DisposeAllAsync([], _coordinator is null ? [] : [_coordinator], [_client, _raw]);
    }

    [Fact]
    public async Task A_heartbeat_held_back_longer_than_a_lease_does_not_restore_the_majority()
    {
        // Windows far longer than the test, so how fast the machine runs changes nothing; the time that passes while b and c
        // are cut off is moved onto what the coordinator measured (Stage5State.AgeHearing) instead of waited for
        ClusterTimings timings = Cluster.Fast with
        {
            QuorumWindow = TimeSpan.FromSeconds(30),
            Lease = TimeSpan.FromSeconds(60),
            DropAfter = TimeSpan.FromSeconds(120),
            StartupGrace = TimeSpan.FromSeconds(100),
        };
        (_coordinator, _url) = await Cluster.StartOriginalAsync(4, timings, new NativeLogger(LogLevel.Warning));
        EchoingWorkers workers = new(_client, _url);
        Wire.Session session = await Wire.HelloAsync(_raw, _url);

        // Members: coordinator, a, b, c. A majority is 3. Each worker echoes once, so it counts.
        foreach ((string id, string instance) in new[] { ("a", InstanceA), ("b", InstanceB), ("c", InstanceC) })
            await workers.SendAsync(id, instance, 1);
        foreach ((string id, string instance) in new[] { ("b", InstanceB), ("c", InstanceC) })
            await workers.SendAsync(id, instance, 2);
        HeartbeatReply before = await workers.SendAsync("a", InstanceA, 2);

        // b's next heartbeat (echoing its latest token) is signed now but held back on the way; b and c are cut off
        Wire.Request withheld = Wire.OnSession(session, HttpMethod.Post, "/heartbeat", Wire.Json(workers.Beat("b", InstanceB, 3)));
        Stage5State.AgeHearing(_coordinator, "b", timings.Lease + TimeSpan.FromSeconds(1));
        Stage5State.AgeHearing(_coordinator, "c", timings.Lease + TimeSpan.FromSeconds(1));
        HeartbeatReply cutOff = await workers.SendAsync("a", InstanceA, 3);

        (HttpStatusCode delivered, _, _) = await Wire.SendAsync(_raw, _url, withheld);
        HeartbeatReply after = await workers.SendAsync("a", InstanceA, 4);

        // b and c really come back: two rounds (the first echoes a token issued before the cut) restore the majority
        foreach (long sequence in new long[] { 4, 5 })
        {
            await workers.SendAsync("b", InstanceB, sequence);
            await workers.SendAsync("c", InstanceC, sequence);
        }
        HeartbeatReply back = await workers.SendAsync("a", InstanceA, 5);

        Assert.True(before.LeaseGranted);
        Assert.False(cutOff.LeaseGranted);
        Assert.Equal(HttpStatusCode.OK, delivered);       // applied (it is newer than b's last heartbeat)...
        Assert.False(after.LeaseGranted);                 // ...but it echoes an old token, so b isn't counted as heard
        Assert.True(back.LeaseGranted);
    }

    [Fact]
    public async Task A_new_worker_counts_toward_the_majority_only_once_it_echoes_a_token()
    {
        // A quorum window of 30 s, so the second heartbeat's echo counts however late it comes
        (_coordinator, _url) = await Cluster.StartOriginalAsync(4, ClusterSteady.Timings, new NativeLogger(LogLevel.Warning));
        EchoingWorkers workers = new(_client, _url);

        HeartbeatReply first = await workers.SendAsync("a", InstanceA, 1, 0, 1);
        HeartbeatReply second = await workers.SendAsync("a", InstanceA, 2, 0, 1);

        // Coordinator and a are 2 members: a must count for a majority
        Assert.False(first.LeaseGranted);
        Assert.NotNull(first.Token);
        Assert.Equal(ShardCoordinator.EchoSoonMs, first.NextHeartbeatMs); // asked to echo soon
        Assert.True(second.LeaseGranted);
        Assert.Equal(new[] { 0, 1 }, second.Shards);
        Assert.NotEqual(first.Token, second.Token);
    }

    [Fact]
    public async Task An_echo_of_a_token_issued_to_another_worker_or_never_issued_counts_for_nothing()
    {
        (_coordinator, _url) = await Cluster.StartOriginalAsync(4, Cluster.Fast, new NativeLogger(LogLevel.Warning));
        EchoingWorkers workers = new(_client, _url);
        HeartbeatReply b = await workers.SendAsync("b", InstanceB, 1);

        HeartbeatReply first = await workers.SendAsync("a", InstanceA, 1);
        HeartbeatReply othersToken = await workers.SendAsync(workers.Beat("a", InstanceA, 2) with { Echo = b.Token });
        HeartbeatReply madeUp = await workers.SendAsync(workers.Beat("a", InstanceA, 3) with { Echo = 12345 });

        Assert.False(first.LeaseGranted);
        Assert.False(othersToken.LeaseGranted);
        Assert.False(madeUp.LeaseGranted);
    }

    [Fact]
    public void A_peer_is_dropped_by_the_later_of_its_echo_and_its_grant_and_counts_only_by_its_echo()
    {
        PeerNode peer = new("a", "http://a.test");
        Assert.False(peer.HeardWithin(TimeSpan.FromHours(1))); // nothing echoed yet

        long token = peer.IssueToken();
        peer.RecordEcho(token + 1);
        Assert.False(peer.HeardWithin(TimeSpan.FromHours(1)));
        peer.RecordEcho(token);
        Assert.True(peer.HeardWithin(TimeSpan.FromHours(1)));

        // Only the latest MaxTokens are remembered
        PeerNode busy = new("b", "http://b.test");
        long oldest = busy.IssueToken();
        for (int i = 0; i < PeerNode.MaxTokens; i++) busy.IssueToken();
        busy.RecordEcho(oldest);
        Assert.False(busy.HeardWithin(TimeSpan.FromHours(1)));

        // Dropped by the later of the echo and the grant: times set by hand, hours apart, so nothing depends on speed
        PeerNode timed = new("c", "http://c.test");
        long now = Stopwatch.GetTimestamp();
        long HoursAgo(double hours) => now - (long)(Stopwatch.Frequency * 3600 * hours);
        void Set(string field, long value) => typeof(PeerNode).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(timed, value);
        Set("_firstHeard", HoursAgo(10));
        Set("_heardAt", HoursAgo(2));
        Set("_grantedAt", HoursAgo(1));
        Assert.InRange(timed.SinceHeartbeat, TimeSpan.FromHours(1), TimeSpan.FromHours(1.5)); // the grant is later
        Assert.False(timed.HeardWithin(TimeSpan.FromHours(1.5))); // the majority counts the echo only

        Set("_grantedAt", HoursAgo(3));
        Assert.InRange(timed.SinceHeartbeat, TimeSpan.FromHours(2), TimeSpan.FromHours(2.5)); // the echo is later

        timed.RecordGrant([0, 1]);
        Assert.True(timed.SinceHeartbeat < TimeSpan.FromHours(1)); // a new grant renews it
        Assert.Equal(new[] { 0, 1 }, timed.GrantedWithin(TimeSpan.FromHours(1)));
        Assert.False(timed.HeardWithin(TimeSpan.FromHours(1.5))); // and still doesn't count toward the majority
    }
}

/// <summary>R2-S2-2: the cluster server closes connections after unsigned refusals and keeps short header and idle times.</summary>
public class Stage2ClusterConnectionTests : IDisposable
{
    private readonly ShardHttpServer _server;

    public Stage2ClusterConnectionTests()
    {
        (_server, _) = Cluster.StartServer();
        _server.Map("GET", "/health", r => _server.RespondAsync(r, 200, new SuccessResponse { success = true }));
    }

    public void Dispose() => _server.Dispose();

    [Fact]
    public async Task An_unsigned_refusal_closes_the_connection()
    {
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, _server.Port);
        await socket.SendAsync(Encoding.ASCII.GetBytes("GET /health HTTP/1.1\r\nHost: x\r\n\r\n"));

        // Reads until the server closes; a kept-alive connection would run into the timeout
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(4));
        StringBuilder text = new();
        byte[] buffer = new byte[1024];
        int read;
        while ((read = await socket.ReceiveAsync(buffer, SocketFlags.None, timeout.Token)) > 0)
            text.Append(Encoding.ASCII.GetString(buffer, 0, read));

        Assert.StartsWith("HTTP/1.1 401", text.ToString(), StringComparison.Ordinal);
        Assert.Contains("Connection: close", text.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_cluster_server_gives_connections_short_header_and_idle_times()
    {
        WebServer web = (WebServer)typeof(ShardHttpServer).GetField("_server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_server)!;

        Assert.True(web.Limits.HeaderTimeout <= TimeSpan.FromSeconds(5), $"header time {web.Limits.HeaderTimeout}");
        Assert.True(web.Limits.IdleTimeout <= TimeSpan.FromSeconds(15), $"idle time {web.Limits.IdleTimeout}");
        Assert.True(ShardHttpClient.PooledIdle < web.Limits.IdleTimeout); // callers let go of a connection first
    }
}

/// <summary>R2-S2-3: member lists from replies are filtered like every other ID and address.</summary>
public class Stage2MemberListTests
{
    [Fact]
    public void Loading_members_skips_ids_and_addresses_that_cluster_ids_refuse()
    {
        SuccessionManager members = new();

        members.LoadFrom([
            new SuccessionEntry(1, "coordinator", "http://c", true),
            new SuccessionEntry(2, "w1\nfake log line", "http://w1", false),
            new SuccessionEntry(3, "w 2", "http://w2", false),
            new SuccessionEntry(4, "w3", "ftp://w3", false),
            new SuccessionEntry(5, "w4", "http://user:pass@w4", false),
            new SuccessionEntry(6, "w5\u202e", "http://w5", false),
            new SuccessionEntry(7, "w6", "http://w6", false)
        ]);

        Assert.Equal(new[] { "coordinator", "w6" }, members.GetAll().Select(m => m.ProcessId));
    }
}

/// <summary>R2-B-1, R2-B-2: real workers and coordinators, with fake shards that record where each one runs.</summary>
public class Stage2ClusterWorkerTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ShardLedger _ledger = new();
    private readonly ConcurrentQueue<DistributedWorker> _workers = new();
    private readonly ConcurrentQueue<ShardCoordinator> _coordinators = new();
    private readonly ConcurrentQueue<IDisposable> _other = new();

    private NativeLogger Logger => new(LogLevel.Information, m => _log.Enqueue($"{m.Timestamp:HH:mm:ss.fff} {m.Level} {m.Message}"));
    private string Details() => $"running {_ledger.Describe()}; problems: {string.Join("; ", _ledger.Problems)}\n{string.Join("\n", _log.TakeLast(60))}";

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync(_workers, _coordinators, _other);

    private async Task<(DistributedWorker Worker, FakeShardHost Host)> StartWorkerAsync(string id, string hostName, string coordinatorUrl, ClusterTimings timings, string? followFirst = null)
    {
        FakeShardHost host = new(hostName, _ledger);
        (DistributedWorker worker, _) = await Cluster.StartOnFreePortAsync(
            url =>
            {
                DistributedWorker w = new(Cluster.Secret, Logger, id, url, coordinatorUrl, host, ownsHost: false, timings);
                if (followFirst is not null)
                    typeof(DistributedWorker).GetField("_coordinatorUrl", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(w, followFirst);
                return w;
            },
            w => w.StartAsync());
        _workers.Enqueue(worker);
        return (worker, host);
    }

    [Fact]
    public async Task A_second_process_with_a_running_workers_id_gets_its_shards_only_after_the_first_one_stopped_them()
    {
        // The coordinator holds a replaced process's shards until its last grant or report plus DropAfter. Here that is
        // far longer than the test, so the new process can get them only once the old one says it stopped them (its
        // unregister), never by which clock runs first.
        ClusterTimings timings = Cluster.Fast with { DropAfter = TimeSpan.FromMinutes(5) };
        (ShardCoordinator original, string url) = await Cluster.StartOriginalAsync(4, timings, Logger);
        _coordinators.Enqueue(original);
        (DistributedWorker oldWorker, FakeShardHost oldHost) = await StartWorkerAsync("w1", "w1-old", url, timings);
        await Cluster.WaitUntilAsync(() => oldHost.GetShardIds().Length == 4, TimeSpan.FromSeconds(10), Details);

        // The same ID from a new process (a rolling restart). The old one's heartbeats are refused from now on, so its own
        // lease ends and it stops its shards.
        (_, FakeShardHost newHost) = await StartWorkerAsync("w1", "w1-new", url, timings);
        await Cluster.WaitUntilAsync(() => oldHost.GetShardIds().Length == 0, TimeSpan.FromSeconds(10), Details);
        int[] newWhileHeld = newHost.GetShardIds();

        await oldWorker.StopAsync(); // its unregister ends the hold
        await Cluster.WaitUntilAsync(() => newHost.GetShardIds().Length == 4 || _ledger.Problems.Length > 0, TimeSpan.FromSeconds(10), Details);

        Assert.Empty(newWhileHeld);
        Assert.True(_ledger.Problems.Length == 0, "double run: " + Details());
        Assert.Empty(oldHost.GetShardIds());
    }

    [Fact]
    public async Task A_worker_left_on_a_dead_temporary_coordinators_term_follows_the_live_original()
    {
        ClusterTimings timings = Cluster.Fast;
        (ShardCoordinator original, string originalUrl) = await Cluster.StartOriginalAsync(4, timings, Logger);
        _coordinators.Enqueue(original);

        // w1's temporary coordinator, started while it couldn't reach the original (no OriginalUrl, so it never hands
        // back), with a term above the original's as a takeover gives one
        (ShardHttpServer tServer, string tUrl) = Cluster.StartServer(Logger);
        _other.Enqueue(tServer);
        ShardHttpClient tClient = new(Cluster.Secret);
        _other.Enqueue(tClient);
        ShardCoordinator temporary = new(new CoordinatorSetup
        {
            Server = tServer, OwnsServer = false, Client = tClient, OwnsClient = false, Id = "w1", Url = tUrl, Logger = Logger,
            IsOriginal = false, OriginalUrl = null, Term = original.Term + 1000, TotalShards = 4, Timings = timings,
            Members = [new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, originalUrl, true), new SuccessionEntry(2, "w1", tUrl, false)],
        });
        _coordinators.Enqueue(temporary); // stopped and disposed again at the end if the test fails before it dies
        await temporary.StartAsync();

        // w2 is configured with the original's address but follows the temporary coordinator
        (DistributedWorker w2, FakeShardHost h2) = await StartWorkerAsync("w2", "w2", originalUrl, timings, followFirst: tUrl);
        await Cluster.WaitUntilAsync(() => h2.GetShardIds().Length == 4, TimeSpan.FromSeconds(10), Details);

        // w1's process dies before it can hand back
        await temporary.StopAsync();
        temporary.Dispose();
        tServer.Dispose();

        // w2 (with the original, 2 of 3) follows the original and runs the shards again once w1 is dropped
        await Cluster.WaitUntilAsync(() => w2.CoordinatorUrl == originalUrl && h2.GetShardIds().Length == 4,
            timings.DropAfter + timings.StartupGrace + TimeSpan.FromSeconds(10), Details);
        Assert.Empty(_ledger.Problems);
    }
}

/// <summary>R2-B-1 (unregister of the replaced process) and R2-B-3: a replaced worker process, by heartbeat or handoff.</summary>
public class Stage2ReplacedProcessTests : IAsyncLifetime
{
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private ShardCoordinator? _coordinator;
    private string _url = string.Empty;
    private const string InstanceX = "0123456789ABCDEF0123456789ABCDEF";
    private const string InstanceY = "FEDCBA9876543210FEDCBA9876543210";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // Every disposal runs even when stopping the coordinator throws
        await Cluster.DisposeAllAsync([], _coordinator is null ? [] : [_coordinator], [_client]);
    }

    [Fact]
    public async Task Shards_held_for_a_replaced_process_are_free_once_it_unregisters()
    {
        // A lease far longer than the test, so only the unregister can free the shards
        ClusterTimings timings = Cluster.Fast with { QuorumWindow = TimeSpan.FromSeconds(30), Lease = TimeSpan.FromMinutes(5), DropAfter = TimeSpan.FromMinutes(6), StartupGrace = TimeSpan.FromMinutes(7) };
        (_coordinator, _url) = await Cluster.StartOriginalAsync(4, timings, new NativeLogger(LogLevel.Warning));
        EchoingWorkers workers = new(_client, _url);

        await workers.SendAsync("a", InstanceX, 1, 0, 1, 2, 3);
        HeartbeatReply x = await workers.SendAsync("a", InstanceX, 2, 0, 1, 2, 3);

        // A new process with a's ID: X may still run the shards
        await workers.SendAsync("a", InstanceY, 1);
        HeartbeatReply held = await workers.SendAsync("a", InstanceY, 2);

        await _client.PostAsync($"{_url}/unregister", new UnregisterRequest("a", InstanceX, 3));
        HeartbeatReply freed = await workers.SendAsync("a", InstanceY, 3);

        Assert.Equal(new[] { 0, 1, 2, 3 }, x.Shards);
        Assert.True(held.LeaseGranted);
        Assert.Empty(held.Shards);
        Assert.Equal(new[] { 0, 1, 2, 3 }, freed.Shards);
    }

    [Fact]
    public async Task A_handoff_that_replaces_a_workers_process_refuses_the_old_one_and_keeps_the_new_one()
    {
        (_coordinator, _url) = await Cluster.StartOriginalAsync(4, Cluster.Fast, new NativeLogger(LogLevel.Warning));

        // The original heard process X of worker a
        await _client.PostAsync<WorkerHeartbeat, HeartbeatReply>($"{_url}/heartbeat", Beat(InstanceX, 1));

        // The temporary coordinator's state says a is now process Y, heard just now
        CoordinatorHandoffData handoff = new(
            Term: 1, FromCoordinatorId: "w9", TotalShards: 4, MaxConcurrency: 1,
            Members: [new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, "http://old", true), new SuccessionEntry(2, "a", "http://a.test", false)],
            Peers: [new PeerNodeState("a", "http://a.test", [0], [0], null, 0, null, Instance: InstanceY, Sequence: 5)],
            FromInstance: Cluster.TestInstance, Sequence: Cluster.NextSequence());
        CoordinatorHandoffReply? taken = await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", handoff);

        // A heartbeat from X, held back on the way, arrives late
        ClusterHttpException stale = await Assert.ThrowsAsync<ClusterHttpException>(() =>
            _client.PostAsync<WorkerHeartbeat, HeartbeatReply>($"{_url}/heartbeat", Beat(InstanceX, 2)));
        HeartbeatReply? y = await _client.PostAsync<WorkerHeartbeat, HeartbeatReply>($"{_url}/heartbeat", Beat(InstanceY, 6, 0));

        Assert.True(taken!.Accepted);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.NotNull(y); // Y is still accepted: X didn't take a's place back
    }

    private static WorkerHeartbeat Beat(string instance, long sequence, params int[] running)
        => new("a", "http://a.test", 0, null, running.ToList(), 4, [], new WorkerMetrics(0, 0, []), instance, sequence,
            StartedAt: ClusterAuth.NowMs() - (instance == InstanceX ? 600_000 : 60_000)); // X started before Y
}

/// <summary>
/// A clock whose wall time can jump while its monotonic time (GetTimestamp) only moves forward when told to. Timers made
/// from it fire when its monotonic time passes their time.
/// </summary>
internal sealed class Stage2SplitClock : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<(long Due, TimerCallback Callback, object? State, Stage2Timer Timer)> _timers = [];
    private DateTimeOffset _wall = DateTimeOffset.UnixEpoch.AddYears(56);
    private long _ticks = 1_000_000;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (_lock) return _ticks; }
    public override DateTimeOffset GetUtcNow() { lock (_lock) return _wall; }

    /// <summary>The wall clock jumps; monotonic time doesn't move.</summary>
    public void JumpWall(TimeSpan by) { lock (_lock) _wall += by; }

    /// <summary>Timers made and not yet fired or disposed: a wait on this clock, parked until the test moves it.</summary>
    public int PendingTimers
    {
        get { lock (_lock) return _timers.Count; }
    }

    public void Advance(TimeSpan by)
    {
        List<(long Due, TimerCallback Callback, object? State, Stage2Timer Timer)> due;
        lock (_lock)
        {
            _ticks += by.Ticks;
            _wall += by;
            due = _timers.Where(t => t.Due <= _ticks).ToList();
            _timers.RemoveAll(t => t.Due <= _ticks);
        }
        foreach ((_, TimerCallback callback, object? state, _) in due) callback(state);
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Stage2Timer timer = new(this);
        lock (_lock)
        {
            if (dueTime != Timeout.InfiniteTimeSpan) _timers.Add((_ticks + dueTime.Ticks, callback, state, timer));
        }
        return timer;
    }

    internal sealed class Stage2Timer(Stage2SplitClock clock) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { lock (clock._lock) clock._timers.RemoveAll(t => ReferenceEquals(t.Timer, this)); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

/// <summary>R2-B-4: identify pacing runs on monotonic time.</summary>
public class Stage2IdentifyPacingTests
{
    [Fact]
    public async Task A_wall_clock_jump_backwards_does_not_lengthen_the_wait()
    {
        Stage2SplitClock clock = new();
        IdentifyRateLimiter limiter = new(maxConcurrency: 1, clock);
        await limiter.WaitAsync(0, CancellationToken.None);

        clock.JumpWall(TimeSpan.FromHours(-1));
        Task second = limiter.WaitAsync(1, CancellationToken.None);
        await Task.Yield();
        clock.Advance(TimeSpan.FromSeconds(5));

        await second.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_replacement_limiter_keeps_the_remaining_wait_whatever_the_wall_clock_does()
    {
        Stage2SplitClock clock = new();
        IdentifyRateLimiter old = new(maxConcurrency: 1, clock);
        await old.WaitAsync(0, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(2));
        clock.JumpWall(TimeSpan.FromHours(1));

        IdentifyRateLimiter replacement = old.Replace(2);
        Task next = replacement.WaitAsync(1, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(2.9));
        bool earlyDone = next.IsCompleted;
        clock.Advance(TimeSpan.FromSeconds(0.2));
        await next.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(earlyDone); // 3 s were left when it was replaced, the wall clock's jump notwithstanding
    }

    [Fact]
    public async Task A_login_sent_late_after_its_turn_pushes_the_next_turn_back()
    {
        Stage2SplitClock clock = new();
        IdentifyRateLimiter limiter = new(maxConcurrency: 1, clock);
        await limiter.WaitAsync(0, CancellationToken.None);

        Task second = limiter.WaitAsync(1, CancellationToken.None); // waits for the 5 s turn
        clock.Advance(TimeSpan.FromSeconds(3));
        limiter.RecordSent(0); // shard 0's connect was slow: its login left 3 s after its turn
        clock.Advance(TimeSpan.FromSeconds(2.5));
        bool atFiveSeconds = second.IsCompleted;
        // The first wait ended at 5 s and the limiter waits again for the later turn; that second wait's timer may be
        // made on another thread, so the clock is moved on only once it exists (else it would be due after the move)
        Assert.True(SpinWait.SpinUntil(() => second.IsCompleted || clock.PendingTimers == 1, TimeSpan.FromSeconds(10)));
        clock.Advance(TimeSpan.FromSeconds(3));
        await second.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(atFiveSeconds); // 5 s after the turn, but only 2.5 s after shard 0's login
    }
}

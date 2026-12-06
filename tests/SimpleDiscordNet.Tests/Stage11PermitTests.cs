using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// A shard host that logs in the way a real one does: a connect time after its start, then the worker's login permit,
/// then the login time is recorded (what Discord would see) and the permit is told the login was sent.
/// </summary>
internal sealed class PermitLoginHost(Func<int, TimeSpan> connectTime) : IShardHost
{
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _running = new();
    private readonly ConcurrentQueue<(int Shard, long At)> _logins = new();

    /// <summary>Set once the worker exists (the worker needs the host first).</summary>
    public DistributedWorker? Worker { get; set; }

    public (int Shard, long At)[] Logins => _logins.ToArray();
    public int[] GetShardIds() => _running.Keys.ToArray();
    public ShardInfo[] GetAllShardInfos() => [];
    public void SetMaxConcurrency(int maxConcurrency) { }

    public Task StartAsync(int shardId, int totalShards, CancellationToken ct)
    {
        CancellationTokenSource stop = new();
        if (!_running.TryAdd(shardId, stop)) throw new InvalidOperationException($"Shard {shardId} is already running");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(connectTime(shardId), stop.Token);
                await Worker!.IdentifyPermit.WaitAsync(shardId, stop.Token);
                _logins.Enqueue((shardId, Stopwatch.GetTimestamp()));
                Worker.IdentifyPermit.ReportSent(shardId);
            }
            catch (OperationCanceledException)
            {
                // stopped
            }
        });
        return Task.CompletedTask;
    }

    public Task StopShardAsync(int shardId)
    {
        if (_running.TryRemove(shardId, out CancellationTokenSource? stop)) stop.Cancel();
        return Task.CompletedTask;
    }

    public async Task StopAllAsync()
    {
        foreach (int shardId in _running.Keys.ToArray()) await StopShardAsync(shardId);
    }
}

/// <summary>P11: the cluster-wide login permit.</summary>
public class Stage11PermitTests : IAsyncLifetime
{
    private static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(800);

    private readonly ConcurrentQueue<ShardCoordinator> _coordinators = new();
    private readonly ConcurrentQueue<DistributedWorker> _workers = new();
    private readonly ConcurrentQueue<IDisposable> _other = new();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly NativeLogger _logger;

    public Stage11PermitTests() => _logger = new NativeLogger(LogLevel.Information, m => _log.Enqueue($"{m.Level} {m.Message}"));

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync(_workers, _coordinators, _other);

    private static ClusterTimings Timings(TimeSpan spacing, TimeSpan hold) => Cluster.Fast with { IdentifySpacing = spacing, IdentifyHold = hold };

    /// <summary>Long windows, so a hand-built worker's grant and membership last through a test without heartbeats.</summary>
    private static ClusterTimings SteadyTimings(TimeSpan spacing, TimeSpan hold) => Timings(spacing, hold) with
    {
        Lease = TimeSpan.FromSeconds(10),
        QuorumWindow = TimeSpan.FromSeconds(5),
        DropAfter = TimeSpan.FromSeconds(15),
        StartupGrace = TimeSpan.FromSeconds(20)
    };

    private async Task<(DistributedWorker Worker, string Url)> StartWorkerAsync(string id, string coordinatorUrl, IShardHost host, ClusterTimings timings, bool ownsHost = false)
    {
        (DistributedWorker worker, string url) = await Cluster.StartOnFreePortAsync(
            u => new DistributedWorker(Cluster.Secret, _logger, id, u, coordinatorUrl, host, ownsHost, timings), w => w.StartAsync());
        _workers.Enqueue(worker);
        return (worker, url);
    }

    [Fact]
    public async Task Two_workers_log_in_one_bucket_no_closer_than_the_spacing()
    {
        ClusterTimings timings = Timings(Spacing, TimeSpan.FromSeconds(5));
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(2, timings, _logger);
        _coordinators.Enqueue(coordinator);

        // The shard started first connects slowly (1.5 s), the one started second at once: the grants are spaced, but
        // the logins would come about 0.6 s apart without the permit
        int started = 0;
        TimeSpan ConnectTime(int shard) => Interlocked.Increment(ref started) == 1 ? TimeSpan.FromMilliseconds(1500) : TimeSpan.FromMilliseconds(100);
        PermitLoginHost h1 = new(ConnectTime), h2 = new(ConnectTime);
        (h1.Worker, _) = await StartWorkerAsync("w1", url, h1, timings);
        (h2.Worker, _) = await StartWorkerAsync("w2", url, h2, timings);

        await Cluster.WaitUntilAsync(() => h1.Logins.Length + h2.Logins.Length == 2, TimeSpan.FromSeconds(20),
            () => $"w1 logins {h1.Logins.Length}, w2 logins {h2.Logins.Length}\n{string.Join("\n", _log)}");

        long[] at = h1.Logins.Concat(h2.Logins).Select(l => l.At).Order().ToArray();
        TimeSpan gap = Stopwatch.GetElapsedTime(at[0], at[1]);
        // 30 ms for the timer's granularity
        Assert.True(gap >= Spacing - TimeSpan.FromMilliseconds(30), $"the two logins were {gap.TotalMilliseconds:F0} ms apart, the spacing is {Spacing.TotalMilliseconds:F0} ms");
        Assert.Equal(2, coordinator.IdentifyPermitsGranted);
    }

    [Fact]
    public async Task With_the_coordinator_gone_logins_go_ahead_on_local_spacing_and_it_is_logged_once()
    {
        ClusterTimings timings = Timings(Spacing, TimeSpan.FromSeconds(5));
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(1, timings, _logger);
        _coordinators.Enqueue(coordinator);
        PermitLoginHost host = new(_ => TimeSpan.FromMilliseconds(50));
        (host.Worker, _) = await StartWorkerAsync("w1", url, host, timings);
        await Cluster.WaitUntilAsync(() => host.Logins.Length == 1, TimeSpan.FromSeconds(15), () => string.Join("\n", _log));

        // The coordinator stops: the next calls fail (refused connection), well inside the heartbeat check's window
        await coordinator.StopAsync();
        Stopwatch watch = Stopwatch.StartNew();
        await host.Worker.IdentifyPermit.WaitAsync(0, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await host.Worker.IdentifyPermit.WaitAsync(0, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await host.Worker.IdentifyPermit.WaitAsync(0, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        // No hang: each call ended within about a call's time, not the spacing a permit would have waited for
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"three logins took {watch.Elapsed.TotalSeconds:F1}s without a coordinator");
        Assert.Single(_log, l => l.StartsWith("Information Worker w1: no coordinator gave a login permit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_worker_that_never_reached_a_coordinator_logs_in_on_local_spacing_without_a_call()
    {
        PermitLoginHost host = new(_ => TimeSpan.Zero);
        (host.Worker, _) = await StartWorkerAsync("w1", "http://127.0.0.1:1", host, Timings(Spacing, TimeSpan.FromSeconds(5)));

        Stopwatch watch = Stopwatch.StartNew();
        await host.Worker.IdentifyPermit.WaitAsync(0, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await host.Worker.IdentifyPermit.WaitAsync(1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed.TotalSeconds:F1}s");
        Assert.Single(_log, l => l.StartsWith("Information Worker w1: no coordinator gave a login permit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_coordinator_that_does_not_know_the_route_gets_local_spacing_logged_once()
    {
        // A coordinator of an older version: it answers heartbeats and grants shard 0, and has no /identify/permit route
        (ShardHttpServer server, string url) = Cluster.StartServer(_logger);
        _other.Enqueue(server);
        server.Map("POST", "/heartbeat", r => server.RespondAsync(r, 200, new HeartbeatReply(
            Term: 1, CoordinatorId: "coordinator", LeaseGranted: true, Shards: [0], TotalShards: 1, MaxConcurrency: 1,
            Members: [new SuccessionEntry(1, "coordinator", url, true)], MovedTo: null)));
        PermitLoginHost host = new(_ => TimeSpan.FromMilliseconds(50));
        (host.Worker, _) = await StartWorkerAsync("w1", url, host, Timings(Spacing, TimeSpan.FromSeconds(5)));
        await Cluster.WaitUntilAsync(() => host.Logins.Length == 1, TimeSpan.FromSeconds(10), () => string.Join("\n", _log));

        await host.Worker.IdentifyPermit.WaitAsync(0, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await host.Worker.IdentifyPermit.WaitAsync(0, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(_log, l => l.Contains("no coordinator gave a login permit", StringComparison.Ordinal) && l.Contains("404", StringComparison.Ordinal));
    }

    // Hand-built workers: a runs shard 0 and b runs shard 1 of 4, both in bucket 0 (max_concurrency 1)
    private const string InstanceA = "0123456789ABCDEF0123456789ABCDEF";
    private const string InstanceB = "00112233445566778899AABBCCDDEEFF";

    private async Task<(string Url, ShardHttpClient Client)> CoordinatorWithWorkersAsync(ClusterTimings timings)
    {
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(4, timings, _logger);
        _coordinators.Enqueue(coordinator);
        ShardHttpClient client = new(Cluster.Secret);
        _other.Enqueue(client);
        EchoingWorkers workers = new(client, url);
        // Two rounds: the second echoes the first reply's token, which counts each worker toward the majority and lets the lease be granted
        HeartbeatReply a = null!, b = null!;
        for (int round = 0; round < 6 && !(a?.Shards.Contains(0) == true && b?.Shards.Contains(1) == true); round++)
        {
            a = await workers.SendAsync("a", InstanceA, round + 1, 0);
            b = await workers.SendAsync("b", InstanceB, round + 1, 1);
        }
        Assert.True(a.LeaseGranted && a.Shards.Contains(0) && b.LeaseGranted && b.Shards.Contains(1), "the hand-built workers weren't granted their shards");
        return (url, client);
    }

    private static Task<IdentifyPermitReply?> AskAsync(ShardHttpClient client, string url, string id, string instance, int shard, int total = 4, int concurrency = 1)
        => client.PostAsync<IdentifyPermitRequest, IdentifyPermitReply>($"{url}/identify/permit", new IdentifyPermitRequest(id, instance, shard, total, concurrency));

    [Fact]
    public async Task A_permit_for_a_shard_the_worker_is_not_granted_or_from_a_non_member_is_refused()
    {
        (string url, ShardHttpClient client) = await CoordinatorWithWorkersAsync(SteadyTimings(TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(5)));

        // b's shard 1 asked for by a; a shard nobody runs; a worker that never joined; a process that isn't a's current one; another shard count
        ClusterHttpException notGranted = await Assert.ThrowsAsync<ClusterHttpException>(() => AskAsync(client, url, "a", InstanceA, 1));
        ClusterHttpException nobodys = await Assert.ThrowsAsync<ClusterHttpException>(() => AskAsync(client, url, "a", InstanceA, 2));
        ClusterHttpException stranger = await Assert.ThrowsAsync<ClusterHttpException>(() => AskAsync(client, url, "zzz", InstanceA, 0));
        ClusterHttpException otherProcess = await Assert.ThrowsAsync<ClusterHttpException>(() => AskAsync(client, url, "a", InstanceB, 0));
        ClusterHttpException otherCount = await Assert.ThrowsAsync<ClusterHttpException>(() => AskAsync(client, url, "a", InstanceA, 0, total: 8));
        ClusterHttpException otherConcurrency = await Assert.ThrowsAsync<ClusterHttpException>(() => AskAsync(client, url, "a", InstanceA, 0, concurrency: 2));

        Assert.Equal(HttpStatusCode.Forbidden, notGranted.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, nobodys.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, stranger.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, otherProcess.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, otherCount.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, otherConcurrency.StatusCode);
        Assert.True((await AskAsync(client, url, "a", InstanceA, 0))!.Granted);
    }

    [Fact]
    public async Task A_permit_never_reported_sent_is_released_after_the_hold()
    {
        TimeSpan hold = TimeSpan.FromMilliseconds(1500);
        (string url, ShardHttpClient client) = await CoordinatorWithWorkersAsync(SteadyTimings(TimeSpan.FromMilliseconds(300), hold));

        IdentifyPermitReply first = (await AskAsync(client, url, "a", InstanceA, 0))!;
        Stopwatch since = Stopwatch.StartNew();
        IdentifyPermitReply blocked = (await AskAsync(client, url, "b", InstanceB, 1))!;
        Assert.True(first.Granted);
        Assert.False(blocked.Granted);
        Assert.InRange(blocked.WaitMs, 1, 600);

        // Past the spacing, the holder still hasn't reported: the bucket is still reserved for it
        await Task.Delay(TimeSpan.FromMilliseconds(700));
        Assert.False((await AskAsync(client, url, "b", InstanceB, 1))!.Granted);

        // Not reported within the hold: b gets the permit
        await Cluster.WaitUntilAsync(async () => (await AskAsync(client, url, "b", InstanceB, 1))!.Granted, TimeSpan.FromSeconds(10), () => "b never got the permit");
        Assert.True(since.Elapsed >= hold - TimeSpan.FromMilliseconds(50), $"b was given the permit after {since.ElapsedMilliseconds} ms, before the hold of {hold.TotalMilliseconds:F0} ms ended");
    }

    [Fact]
    public async Task A_sent_report_restamps_the_bucket_from_the_report_and_ends_the_hold()
    {
        TimeSpan spacing = TimeSpan.FromMilliseconds(1000);
        (string url, ShardHttpClient client) = await CoordinatorWithWorkersAsync(SteadyTimings(spacing, TimeSpan.FromSeconds(30)));

        Assert.True((await AskAsync(client, url, "a", InstanceA, 0))!.Granted);
        // The login went out 600 ms after the permit (a slow connect): the next permit is spaced from the report
        await Task.Delay(TimeSpan.FromMilliseconds(600));
        await client.PostAsync($"{url}/identify/sent", new IdentifySentRequest("a", InstanceA, 0));
        Stopwatch since = Stopwatch.StartNew();

        IdentifyPermitReply waiting = (await AskAsync(client, url, "b", InstanceB, 1))!;
        Assert.False(waiting.Granted);
        // Spaced from the report (about 1000 ms), not from the permit (about 400 ms left), and not the long hold
        Assert.InRange(waiting.WaitMs, 700, 1000);

        await Cluster.WaitUntilAsync(async () => (await AskAsync(client, url, "b", InstanceB, 1))!.Granted, TimeSpan.FromSeconds(10), () => "b never got the permit");
        Assert.True(since.Elapsed >= spacing - TimeSpan.FromMilliseconds(150), $"b was given the permit {since.ElapsedMilliseconds} ms after the report");

        // A report from a worker that isn't a member is refused
        ClusterHttpException stranger = await Assert.ThrowsAsync<ClusterHttpException>(() => client.PostAsync($"{url}/identify/sent", new IdentifySentRequest("zzz", InstanceA, 0)));
        Assert.Equal(HttpStatusCode.Conflict, stranger.StatusCode);
    }

    [Fact]
    public async Task Asking_again_for_the_same_shard_replaces_the_permit_and_is_not_spaced_from_it()
    {
        (string url, ShardHttpClient client) = await CoordinatorWithWorkersAsync(SteadyTimings(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)));

        Assert.True((await AskAsync(client, url, "a", InstanceA, 0))!.Granted);
        // The login failed before it was sent, and the shard asks again: no login went out, so there is nothing to space from
        Assert.True((await AskAsync(client, url, "a", InstanceA, 0))!.Granted);
        // Another shard of the bucket still waits for it
        Assert.False((await AskAsync(client, url, "b", InstanceB, 1))!.Granted);
    }

    /// <summary>A worker with the real shard manager, logging in to a local fake gateway.</summary>
    private async Task<(DistributedWorker Worker, ShardManager Manager, ShardCoordinator Coordinator, FakeGateway Gateway)> StartRealWorkerAsync(ClusterTimings timings)
    {
        FakeGateway gateway = new();
        _other.Enqueue(gateway);
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(1, timings, _logger);
        _coordinators.Enqueue(coordinator);
        DiscordAddresses addresses = DiscordAddresses.Resolve(null, $"ws://127.0.0.1:{gateway.Uri.Port}", useProxy: false);
        // The worker's own spacing is short here, so only the cluster's permit spaces the logins
        ShardManager manager = new(new ProtectedToken("token"), DiscordIntents.Guilds, Json.Options, _logger, addresses: addresses, identifyInterval: TimeSpan.FromMilliseconds(30));
        manager.ShardCreated += shard => shard.Gateway.InvalidSessionDelayMs = static () => 0;
        (DistributedWorker worker, _) = await StartWorkerAsync("w1", url, manager, timings, ownsHost: true);
        return (worker, manager, coordinator, gateway);
    }

    [Fact]
    public async Task The_real_login_asks_for_a_permit_and_reports_it_sent()
    {
        TimeSpan spacing = TimeSpan.FromMilliseconds(1500);
        (DistributedWorker worker, _, ShardCoordinator coordinator, FakeGateway gateway) = await StartRealWorkerAsync(Timings(spacing, TimeSpan.FromSeconds(30)));

        FakeConnection connection = await gateway.NextConnectionAsync(30000);
        await connection.HelloAsync();
        await connection.ReceiveOpAsync(2);
        Stopwatch sinceLogin = Stopwatch.StartNew();
        Assert.Equal(1, coordinator.IdentifyPermitsGranted);

        // The report is sent without waiting for it; given a moment, it has re-stamped the bucket from the login, so a second
        // permit waits for the spacing. Without the report the permit's own hold would let the same shard ask again at once.
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        await worker.IdentifyPermit.WaitAsync(0, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(sinceLogin.Elapsed >= spacing - TimeSpan.FromMilliseconds(150), $"the second permit came {sinceLogin.ElapsedMilliseconds} ms after the login");
    }

    [Fact]
    public async Task A_reconnect_with_a_fresh_login_asks_for_a_permit_too()
    {
        (_, _, ShardCoordinator coordinator, FakeGateway gateway) = await StartRealWorkerAsync(Timings(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30)));

        FakeConnection first = await gateway.NextConnectionAsync(30000);
        await first.HelloAsync();
        await first.ReceiveOpAsync(2);
        await first.ReadyAsync("session-1", gateway.ResumeUrl);
        Assert.Equal(1, coordinator.IdentifyPermitsGranted);

        // Discord ends the session and says to log in fresh
        await first.SendAsync("""{"op":9,"d":false,"s":null,"t":null}""");
        FakeConnection second = await gateway.NextConnectionAsync(30000);
        await second.HelloAsync();
        await second.ReceiveOpAsync(2);

        Assert.Equal(2, coordinator.IdentifyPermitsGranted);
    }

    [Fact]
    public async Task A_hosted_coordinator_is_asked_in_process()
    {
        ClusterTimings timings = SteadyTimings(TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(5)) with
        {
            Lease = TimeSpan.FromSeconds(3),
            DropAfter = TimeSpan.FromSeconds(4.5),
            StartupGrace = TimeSpan.FromSeconds(4.5),
            QuorumWindow = TimeSpan.FromMilliseconds(500)
        };
        (ShardCoordinator original, string url) = await Cluster.StartOriginalAsync(3, timings, _logger);
        _coordinators.Enqueue(original);
        PermitLoginHost[] hosts = [new(_ => TimeSpan.Zero), new(_ => TimeSpan.Zero), new(_ => TimeSpan.Zero)];
        DistributedWorker[] workers = new DistributedWorker[3];
        for (int i = 0; i < 3; i++)
        {
            (workers[i], _) = await StartWorkerAsync($"w{i + 1}", url, hosts[i], timings);
            hosts[i].Worker = workers[i];
        }
        await Cluster.WaitUntilAsync(() => hosts.All(h => h.GetShardIds().Length == 1), TimeSpan.FromSeconds(20), () => string.Join("\n", _log));
        Assert.All(workers, w => Assert.Null(w.HostedCoordinatorHere()));

        // The original is lost: w1 is first in succession order and takes over, running no shard it didn't run
        await original.StopAsync();
        await Cluster.WaitUntilAsync(() => workers[0].HostedCoordinator is { IsActive: true } && workers[0].CoordinatorUrl == workers[0].HostedCoordinator?.Url,
            TimeSpan.FromSeconds(15), () => string.Join("\n", _log));
        ShardCoordinator hosted = workers[0].HostedCoordinator!;
        // Each worker has a heartbeat accepted by the new coordinator again, so each has a current grant
        await Cluster.WaitUntilAsync(() => workers.All(w => w.CoordinatorIsAnswering()), TimeSpan.FromSeconds(15), () => string.Join(Environment.NewLine, _log));

        // w1's own gate goes to the coordinator it hosts, in process (a call over HTTP would reach the same coordinator, so the
        // route is what shows it), and w2's goes over HTTP to it
        Assert.Same(hosted, workers[0].HostedCoordinatorHere());
        Assert.Null(workers[1].HostedCoordinatorHere());
        int before = hosted.IdentifyPermitsGranted;
        await workers[0].IdentifyPermit.WaitAsync(hosts[0].GetShardIds()[0], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        await workers[1].IdentifyPermit.WaitAsync(hosts[1].GetShardIds()[0], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(before + 2 == hosted.IdentifyPermitsGranted, $"granted {before} before, {hosted.IdentifyPermitsGranted} after: " + string.Join(" | ", _log));
        Assert.DoesNotContain(_log, l => l.Contains("no coordinator gave a login permit", StringComparison.Ordinal));
    }
}

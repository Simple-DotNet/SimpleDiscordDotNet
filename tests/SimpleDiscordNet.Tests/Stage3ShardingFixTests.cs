using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Serialization;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Private state of the cluster classes, read and set by the stage-3 tests, so they don't wait for a period of cluster time.
/// They still poll in real time, up to 10 s, for the coordinator's loop to notice what was set (<see cref="EndGraceAsync"/>) or to apply
/// it (the helper that waits for an assignment).
/// </summary>
internal static class Stage3State
{
    public static FieldInfo Field<T>(string name)
        => typeof(T).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(typeof(T).Name, name);

    public static object Lock(ShardCoordinator coordinator) => Field<ShardCoordinator>("_lock").GetValue(coordinator)!;

    public static Dictionary<string, PeerNode> Peers(ShardCoordinator coordinator)
        => (Dictionary<string, PeerNode>)Field<ShardCoordinator>("_peers").GetValue(coordinator)!;

    public static bool GraceOver(ShardCoordinator coordinator)
    {
        lock (Lock(coordinator)) return (bool)Field<ShardCoordinator>("_graceOver").GetValue(coordinator)!;
    }

    /// <summary>A Stopwatch timestamp the given number of hours ago.</summary>
    public static long HoursAgo(double hours) => Stopwatch.GetTimestamp() - (long)(Stopwatch.Frequency * 3600 * hours);

    /// <summary>Ends the coordinator's startup wait by moving its start an hour back, and waits until its loop sees it.</summary>
    public static async Task EndGraceAsync(ShardCoordinator coordinator)
    {
        lock (Lock(coordinator)) Field<ShardCoordinator>("_startedAt").SetValue(coordinator, HoursAgo(1));
        await Cluster.WaitUntilAsync(() => GraceOver(coordinator), TimeSpan.FromSeconds(10), () => "the startup wait never ended");
    }

    /// <summary>Moves a worker's last grant and last report back, as if that much time had passed since.</summary>
    public static void AgePeer(ShardCoordinator coordinator, string processId, double hours)
    {
        lock (Lock(coordinator))
        {
            PeerNode peer = Peers(coordinator)[processId];
            Field<PeerNode>("_grantedAt").SetValue(peer, HoursAgo(hours));
            Field<PeerNode>("_lastReport").SetValue(peer, HoursAgo(hours));
        }
    }

    /// <summary>
    /// Sends a heartbeat with extra JSON properties by hand on a fresh session, as a newer worker would send them.
    /// Returns the status.
    /// </summary>
    public static async Task<HttpStatusCode> SendWithPropertiesAsync(HttpClient raw, string url, WorkerHeartbeat heartbeat, params (string Name, JsonNode Value)[] extra)
    {
        JsonObject json = JsonNode.Parse(JsonSerializer.SerializeToUtf8Bytes(heartbeat, DiscordJsonContext.Default.WorkerHeartbeat))!.AsObject();
        foreach ((string name, JsonNode value) in extra) json[name] = value;
        Wire.Session session = await Wire.HelloAsync(raw, url);
        (HttpStatusCode status, _, _) = await Wire.SendAsync(raw, url, Wire.OnSession(session, HttpMethod.Post, "/heartbeat", Encoding.UTF8.GetBytes(json.ToJsonString())));
        return status;
    }
}

/// <summary>
/// Regression tests for the Medium findings: S-1 (the replaced-process hold has DropAfter's margin), S-2 (a cancelled start
/// can be tried again) and H1 (the startup wait starts again). They use only what the code before the fixes also had,
/// so they can be run against it.
/// </summary>
public class Stage3MediumFixTests : IAsyncLifetime
{
    private const string InstanceX = "0123456789ABCDEF0123456789ABCDEF";
    private const string InstanceY = "FEDCBA9876543210FEDCBA9876543210";

    private readonly ConcurrentQueue<string> _log = new();
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private readonly HttpClient _raw = NoProxyHttp.Client();
    private readonly ConcurrentQueue<ShardCoordinator> _coordinators = new();
    private readonly ConcurrentQueue<DistributedWorker> _workers = new();
    private readonly ConcurrentQueue<IDisposable> _other = new();

    private NativeLogger Logger => new(LogLevel.Information, m => _log.Enqueue($"{m.Timestamp:HH:mm:ss.fff} {m.Level} {m.Message}"));
    private string Details() => string.Join("\n", _log.TakeLast(40));

    // Long times, so nothing in these tests depends on how fast the machine runs: the startup wait is ended by hand
    private static readonly ClusterTimings Slow = Cluster.Fast with
    {
        QuorumWindow = TimeSpan.FromSeconds(30), // the tests pause between hand-driven heartbeats: a member stays counted
        Lease = TimeSpan.FromSeconds(30),
        DropAfter = TimeSpan.FromHours(2),
        StartupGrace = TimeSpan.FromMinutes(10),
    };

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        List<Exception> failures = [];
        foreach (DistributedWorker worker in _workers)
        {
            try { await worker.StopAsync(); worker.Dispose(); } catch (Exception ex) { failures.Add(ex); }
        }
        foreach (ShardCoordinator coordinator in _coordinators)
        {
            try { await coordinator.StopAsync(); coordinator.Dispose(); } catch (Exception ex) { failures.Add(ex); }
        }
        foreach (IDisposable item in _other.Append(_client).Append(_raw))
        {
            try { item.Dispose(); } catch (Exception ex) { failures.Add(ex); }
        }
        if (failures.Count > 0) throw new AggregateException(failures);
    }

    private async Task<(ShardCoordinator Coordinator, string Url, EchoingWorkers Workers)> StartAsync(ClusterTimings timings, int shards = 4)
    {
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(shards, timings, Logger);
        _coordinators.Enqueue(coordinator);
        await Stage3State.EndGraceAsync(coordinator);
        return (coordinator, url, new EchoingWorkers(_client, url));
    }

    // S-1: the old process stops its shards about a lease after its last granted heartbeat, plus its lease guard's check
    // and the stop itself; the hold must outlast that, as DropAfter does for a silent worker
    [Fact]
    public async Task A_replaced_process_keeps_its_shards_until_DropAfter_after_its_last_grant_not_only_a_lease()
    {
        (ShardCoordinator coordinator, _, EchoingWorkers workers) = await StartAsync(Slow);
        await workers.SendAsync("a", InstanceX, 1, 0, 1, 2, 3);
        HeartbeatReply x = await workers.SendAsync("a", InstanceX, 2, 0, 1, 2, 3);

        // X's last grant and report an hour ago: well past its 30 s lease, well inside DropAfter (2 h)
        Stage3State.AgePeer(coordinator, "a", hours: 1);
        await workers.SendAsync("a", InstanceY, 1);
        HeartbeatReply y = await workers.SendAsync("a", InstanceY, 2);

        Assert.Equal(new[] { 0, 1, 2, 3 }, x.Shards);
        Assert.True(y.LeaseGranted);
        Assert.Empty(y.Shards); // still held for X
    }

    [Fact]
    public async Task A_replaced_process_s_shards_are_free_once_DropAfter_has_passed_since_its_last_grant()
    {
        (ShardCoordinator coordinator, _, EchoingWorkers workers) = await StartAsync(Slow);
        await workers.SendAsync("a", InstanceX, 1, 0, 1, 2, 3);
        await workers.SendAsync("a", InstanceX, 2, 0, 1, 2, 3);

        Stage3State.AgePeer(coordinator, "a", hours: 3); // past DropAfter (2 h)
        await workers.SendAsync("a", InstanceY, 1);
        HeartbeatReply y = await workers.SendAsync("a", InstanceY, 2);

        Assert.True(y.LeaseGranted);
        Assert.Equal(new[] { 0, 1, 2, 3 }, y.Shards.Order());
    }

    // S-2: the first heartbeat is cancelled by the caller's token; the start is then tried again and must work
    [Fact]
    public async Task A_start_cancelled_during_its_first_heartbeat_can_be_tried_again()
    {
        (ShardCoordinator coordinator, string coordinatorUrl) = await Cluster.StartOriginalAsync(2, Cluster.Fast, Logger);
        _coordinators.Enqueue(coordinator);

        // An address that takes connections and never answers; the token is cancelled as soon as the worker connects
        using TcpListener blackHole = new(IPAddress.Loopback, 0);
        blackHole.Start();
        string blackHoleUrl = $"http://127.0.0.1:{((IPEndPoint)blackHole.LocalEndpoint).Port}";
        ConcurrentQueue<TcpClient> held = new();
        using CancellationTokenSource firstStart = new();
        Task accepting = Task.Run(async () =>
        {
            try
            {
                held.Enqueue(await blackHole.AcceptTcpClientAsync());
                await firstStart.CancelAsync();
                while (true) held.Enqueue(await blackHole.AcceptTcpClientAsync());
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { /* the listener stopped */ }
        });

        // The worker's own request time is long, so only the token can end its first heartbeat
        ClusterTimings workerTimings = Cluster.Fast with { RequestTimeout = TimeSpan.FromSeconds(30), StartupGrace = TimeSpan.FromSeconds(32) };
        ShardLedger ledger = new();
        FakeShardHost host = new("w1", ledger);
        Exception? first = null;
        try
        {
            // On a port tried again if taken; a taken port fails the start before any heartbeat, so the token isn't cancelled yet
            (DistributedWorker worker, _) = await Cluster.StartOnFreePortAsync(
                u => new DistributedWorker(Cluster.Secret, Logger, "w1", u, blackHoleUrl, host, ownsHost: false, workerTimings),
                async w =>
                {
                    try { await w.StartAsync(firstStart.Token); }
                    catch (OperationCanceledException ex) { first = ex; }
                });
            _workers.Enqueue(worker);

            Assert.IsAssignableFrom<OperationCanceledException>(first);
            blackHole.Stop();
            await accepting;

            // The coordinator is reachable now; the caller tries the start again
            Stage3State.Field<DistributedWorker>("_coordinatorUrl").SetValue(worker, coordinatorUrl);
            await worker.StartAsync();

            await Cluster.WaitUntilAsync(() => host.GetShardIds().Length == 2, Cluster.Fast.StartupGrace + TimeSpan.FromSeconds(15), Details);
            Assert.Empty(ledger.Problems);
        }
        finally
        {
            // Also when an assert above failed: the listener stops, the accept loop ends and every held connection is closed
            blackHole.Stop();
            await accepting.WaitAsync(TimeSpan.FromSeconds(10));
            foreach (TcpClient c in held) c.Dispose();
        }
    }

    // H1: a worker that followed another coordinator may leave others behind that still run shards under that
    // coordinator's leases; the original waits the startup time again and grants each worker only what it runs
    [Fact]
    public async Task A_worker_that_followed_another_coordinator_starts_the_startup_wait_again()
    {
        (ShardCoordinator coordinator, string url, EchoingWorkers workers) = await StartAsync(Slow);

        await workers.SendAsync("a", InstanceX, 1, 2, 3);
        // Its next heartbeat says the token it echoes came from temporary coordinator w9, in term 7
        HttpStatusCode status = await Stage3State.SendWithPropertiesAsync(_raw, url, workers.Beat("a", InstanceX, 2, 2, 3),
            ("echo_coordinator", JsonValue.Create("w9")), ("echo_term", JsonValue.Create(7L)));
        HeartbeatReply a = await workers.SendAsync("a", InstanceX, 3, 2, 3);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(Stage3State.GraceOver(coordinator), Details());
        Assert.True(a.LeaseGranted);
        Assert.Equal(new[] { 2, 3 }, a.Shards.Order()); // what it runs, not shards 0 and 1 another worker may run
    }

    [Fact]
    public async Task Regaining_a_majority_after_losing_it_starts_the_startup_wait_again()
    {
        ClusterTimings timings = Slow with { QuorumWindow = TimeSpan.FromSeconds(10) };
        (ShardCoordinator coordinator, _, EchoingWorkers workers) = await StartAsync(timings);
        const string a = "AAAA0000AAAA0000AAAA0000AAAA0000", b = "BBBB0000BBBB0000BBBB0000BBBB0000";
        const string x = "CCCC0000CCCC0000CCCC0000CCCC0000", y = "DDDD0000DDDD0000DDDD0000DDDD0000";
        await workers.SendAsync("a", a, 1, 0, 1);
        await workers.SendAsync("b", b, 1, 2, 3);
        await workers.SendAsync("a", a, 2, 0, 1);
        HeartbeatReply bBefore = await workers.SendAsync("b", b, 2, 2, 3);

        // a names four members the coordinator hasn't heard from: 3 of 7, no majority
        List<SuccessionEntry> others = new[] { "x", "y", "z", "w" }.Select((id, i) => new SuccessionEntry(10 + i, id, $"http://{id}.test", false)).ToList();
        HeartbeatReply lost = await workers.SendAsync(workers.Beat("a", a, 3, 0, 1) with { KnownMembers = others });
        // As if that had lasted an hour: the coordinator last had a majority an hour ago
        lock (Stage3State.Lock(coordinator)) Stage3State.Field<ShardCoordinator>("_lastQuorum").SetValue(coordinator, Stage3State.HoursAgo(1));

        // x and y report (their second heartbeats echo their tokens): 5 of 7, a majority again
        await workers.SendAsync("x", x, 1);
        await workers.SendAsync("y", y, 1);
        await workers.SendAsync("x", x, 2);
        await workers.SendAsync("y", y, 2);
        // b now runs nothing: during the wait it is granted only what it runs, and so is x (given a shard when it joined)
        HeartbeatReply bAfter = await workers.SendAsync("b", b, 3);
        HeartbeatReply aAfter = await workers.SendAsync("a", a, 4, 0, 1);
        HeartbeatReply xAfter = await workers.SendAsync("x", x, 3);

        Assert.Equal(new[] { 2, 3 }, bBefore.Shards.Order());
        Assert.False(lost.LeaseGranted);
        Assert.False(Stage3State.GraceOver(coordinator), Details());
        Assert.True(bAfter.LeaseGranted);
        Assert.Empty(bAfter.Shards);
        Assert.True(aAfter.LeaseGranted);
        Assert.NotEmpty(aAfter.Shards);
        Assert.All(aAfter.Shards, s => Assert.Contains(s, new[] { 0, 1 })); // x and y joined before the wait and took a share
        Assert.True(xAfter.LeaseGranted);
        Assert.Empty(xAfter.Shards);
    }
}

/// <summary>H1: a worker reports which coordinator's token it echoes; one that follows this coordinator changes nothing.</summary>
public class Stage3EchoSourceTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<ShardCoordinator> _coordinators = new();
    private readonly ConcurrentQueue<DistributedWorker> _workers = new();

    // Long times, as the sibling classes use: a pause of more than the quorum window must not restart the startup wait
    private static readonly ClusterTimings Slow = Cluster.Fast with
    {
        QuorumWindow = TimeSpan.FromSeconds(30),
        Lease = TimeSpan.FromSeconds(30),
        DropAfter = TimeSpan.FromHours(2),
        StartupGrace = TimeSpan.FromMinutes(10),
    };

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync(_workers, _coordinators);

    [Fact]
    public async Task A_worker_sends_the_coordinator_and_term_of_the_token_it_echoes_and_that_coordinator_keeps_its_wait_over()
    {
        NativeLogger logger = new(LogLevel.Warning);
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(2, Slow, logger);
        _coordinators.Enqueue(coordinator);
        await Stage3State.EndGraceAsync(coordinator);
        FakeShardHost host = new("w1", new ShardLedger());
        (DistributedWorker worker, _) = await Cluster.StartOnFreePortAsync(
            u => new DistributedWorker(Cluster.Secret, logger, "w1", u, url, host, ownsHost: false, Slow), w => w.StartAsync());
        _workers.Enqueue(worker);

        // Shards nobody reported are granted only while the startup wait is over, so the worker's echoes didn't restart it
        await Cluster.WaitUntilAsync(() => host.GetShardIds().Length == 2, TimeSpan.FromSeconds(10), () => $"w1 runs [{string.Join(",", host.GetShardIds())}]");
        object echo = Stage3State.Field<DistributedWorker>("_echoFrom").GetValue(worker)!;

        Assert.Equal(ShardCoordinator.OriginalCoordinatorId, (string?)echo.GetType().GetProperty("Coordinator")!.GetValue(echo));
        Assert.Equal(coordinator.Term, (long)echo.GetType().GetProperty("Term")!.GetValue(echo)!);
        Assert.True(Stage3State.GraceOver(coordinator));
    }

    // NOTES "Cluster": the worker always sent MaxShards as null, so the coordinator's limit per worker could never apply
    [Fact]
    public async Task A_worker_s_shard_limit_reaches_the_coordinator_and_holds()
    {
        NativeLogger logger = new(LogLevel.Warning);
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(4, Slow, logger);
        _coordinators.Enqueue(coordinator);
        await Stage3State.EndGraceAsync(coordinator);
        FakeShardHost limitedHost = new("w1", new ShardLedger()), otherHost = new("w2", new ShardLedger());
        (DistributedWorker limited, _) = await Cluster.StartOnFreePortAsync(
            u => new DistributedWorker(Cluster.Secret, logger, "w1", u, url, limitedHost, ownsHost: false, Slow, maxShards: 1), w => w.StartAsync());
        _workers.Enqueue(limited);
        (DistributedWorker other, _) = await Cluster.StartOnFreePortAsync(
            u => new DistributedWorker(Cluster.Secret, logger, "w2", u, url, otherHost, ownsHost: false, Slow), w => w.StartAsync());
        _workers.Enqueue(other);

        await Cluster.WaitUntilAsync(() => limitedHost.GetShardIds().Length + otherHost.GetShardIds().Length == 4, TimeSpan.FromSeconds(10),
            () => $"w1 runs [{string.Join(",", limitedHost.GetShardIds())}], w2 runs [{string.Join(",", otherHost.GetShardIds())}]");
        int? seen;
        lock (Stage3State.Lock(coordinator)) seen = Stage3State.Peers(coordinator)["w1"].MaxShards;

        Assert.Equal(1, seen);
        Assert.Single(limitedHost.GetShardIds());
        Assert.Equal(3, otherHost.GetShardIds().Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => new DistributedWorker(Cluster.Secret, logger, "w3", "http://127.0.0.1:1", url,
            new FakeShardHost("w3", new ShardLedger()), ownsHost: false, Cluster.Fast, maxShards: 0));
    }
}

/// <summary>S-1 at the peer level, and the timing rule that goes with it.</summary>
public class Stage3PeerHoldTests
{
    private const string InstanceX = "0123456789ABCDEF0123456789ABCDEF";

    private static PeerNode Running(params int[] shards)
    {
        PeerNode peer = new("a", "http://a.test");
        peer.RecordSequence(InstanceX, 1);
        peer.RecordHeartbeat(shards, 4, null);
        peer.RecordGrant(shards);
        return peer;
    }

    private static void Set(PeerNode peer, string field, long value) => Stage3State.Field<PeerNode>(field).SetValue(peer, value);

    [Fact]
    public void The_hold_runs_from_the_later_of_the_last_grant_and_the_last_report()
    {
        PeerNode fromReport = Running(0, 1);
        Set(fromReport, "_grantedAt", Stage3State.HoursAgo(3));
        Set(fromReport, "_lastReport", Stage3State.HoursAgo(1));
        fromReport.ReplaceInstance(TimeSpan.FromHours(2));

        PeerNode fromGrant = Running(2, 3);
        Set(fromGrant, "_grantedAt", Stage3State.HoursAgo(1));
        Set(fromGrant, "_lastReport", Stage3State.HoursAgo(3));
        fromGrant.ReplaceInstance(TimeSpan.FromHours(2));

        PeerNode ended = Running(0);
        Set(ended, "_grantedAt", Stage3State.HoursAgo(3));
        Set(ended, "_lastReport", Stage3State.HoursAgo(3));
        ended.ReplaceInstance(TimeSpan.FromHours(2));

        Assert.Equal(new[] { 0, 1 }, fromReport.HeldByReplaced().Order());
        Assert.Equal(new[] { 2, 3 }, fromGrant.HeldByReplaced().Order());
        Assert.Empty(ended.HeldByReplaced());
    }

    [Fact]
    public void DropAfter_must_be_longer_than_a_lease_plus_one_check_of_the_lease_guard()
    {
        TimeSpan lease = Cluster.Fast.Lease;
        TimeSpan guard = ClusterTimings.LeaseGuardInterval(lease);

        Assert.Throws<ArgumentException>(() => (Cluster.Fast with { DropAfter = lease + guard }).Validate());
        (Cluster.Fast with { DropAfter = lease + guard + TimeSpan.FromMilliseconds(1) }).Validate();
        Assert.Equal(TimeSpan.FromSeconds(1), ClusterTimings.LeaseGuardInterval(TimeSpan.FromSeconds(30)));
        Assert.Equal(TimeSpan.FromMilliseconds(10), ClusterTimings.LeaseGuardInterval(TimeSpan.FromMilliseconds(100)));
        Assert.Equal(TimeSpan.FromTicks(TimeSpan.FromSeconds(1).Ticks / 30), ClusterTimings.LeaseGuardInterval(TimeSpan.FromSeconds(1)));
    }
}

/// <summary>L1, L2, L3, L6, the _dropped list, HealthyShards: the coordinator's rules, checked by hand-built messages.</summary>
public class Stage3CoordinatorTests : IAsyncLifetime
{
    private const string I1 = "AAAA0000AAAA0000AAAA0000AAAA0000";
    private const string I2 = "BBBB0000BBBB0000BBBB0000BBBB0000";
    private const string IB = "CCCC0000CCCC0000CCCC0000CCCC0000";

    private static readonly ClusterTimings Slow = Cluster.Fast with
    {
        QuorumWindow = TimeSpan.FromSeconds(30), // the tests pause between hand-driven heartbeats: a member stays counted
        Lease = TimeSpan.FromSeconds(30),
        DropAfter = TimeSpan.FromHours(2),
        StartupGrace = TimeSpan.FromMinutes(10),
    };

    private readonly ConcurrentQueue<string> _log = new();
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private readonly ConcurrentQueue<ShardCoordinator> _coordinators = new();

    private NativeLogger Logger => new(LogLevel.Information, m => _log.Enqueue($"{m.Level} {m.Message}"));

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync([], _coordinators, [_client]);

    private async Task<(ShardCoordinator Coordinator, string Url, EchoingWorkers Workers)> StartAsync(int shards = 4)
    {
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(shards, Slow, Logger);
        _coordinators.Enqueue(coordinator);
        await Stage3State.EndGraceAsync(coordinator);
        return (coordinator, url, new EchoingWorkers(_client, url));
    }

    private static Task WaitAssignedAsync(ShardCoordinator coordinator, string processId, params int[] shards)
        => Cluster.WaitUntilAsync(() =>
        {
            lock (Stage3State.Lock(coordinator))
                return Stage3State.Peers(coordinator).TryGetValue(processId, out PeerNode? peer) && shards.All(peer.GetShardsSnapshot().Contains);
        }, TimeSpan.FromSeconds(10), () => $"{processId} wasn't assigned [{string.Join(",", shards)}]");

    // L1: the process that replaced I1 unregisters; I1 may still run its shards, so they stay held until I1 says it left
    [Fact]
    public async Task When_the_replacing_process_unregisters_the_replaced_one_s_shards_stay_held_until_it_unregisters()
    {
        (ShardCoordinator coordinator, string url, EchoingWorkers workers) = await StartAsync();
        await workers.SendAsync("w1", I1, 1, 0, 1);
        await workers.SendAsync("b", IB, 1, 2, 3);
        await workers.SendAsync("w1", I1, 2, 0, 1);
        await workers.SendAsync("b", IB, 2, 2, 3);

        await workers.SendAsync("w1", I2, 1); // I2 replaces I1: 0 and 1 are held for I1
        await _client.PostAsync($"{url}/unregister", new UnregisterRequest("w1", I2, 2));
        await WaitAssignedAsync(coordinator, "b", 0, 1); // the coordinator gives w1's shards to b
        HeartbeatReply held = await workers.SendAsync("b", IB, 3, 2, 3);

        await _client.PostAsync($"{url}/unregister", new UnregisterRequest("w1", I1, 3)); // I1 stopped them and left
        HeartbeatReply freed = await workers.SendAsync("b", IB, 4, 2, 3);

        Assert.True(held.LeaseGranted);
        Assert.Equal(new[] { 2, 3 }, held.Shards.Order());
        Assert.Equal(new[] { 0, 1, 2, 3 }, freed.Shards.Order());
    }

    // L1: those holds also go through a handoff
    [Fact]
    public async Task A_handoff_carries_holds_for_processes_of_workers_that_left()
    {
        (ShardCoordinator coordinator, string url, EchoingWorkers workers) = await StartAsync();
        CoordinatorHandoffData handoff = new(
            Term: 1, FromCoordinatorId: "w9", TotalShards: 4, MaxConcurrency: 1,
            Members: [new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, url, true), new SuccessionEntry(2, "b", "http://b.test", false)],
            Peers: [new PeerNodeState("b", "http://b.test", [2, 3], [2, 3], null, 0, null, null, IB, 1)],
            FromInstance: Cluster.TestInstance, Sequence: Cluster.NextSequence(),
            Held: [new ReplacedProcessState(I1, 4, [0, 1, 7], 3_600_000, "w1")]); // shard 7 is past the count: left out
        CoordinatorHandoffReply? accepted = await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{url}/coordinator/handoff", handoff);
        await Stage3State.EndGraceAsync(coordinator); // a handoff starts the wait again

        await workers.SendAsync("b", IB, 2, 2, 3);
        await WaitAssignedAsync(coordinator, "b", 0, 1);
        HeartbeatReply held = await workers.SendAsync("b", IB, 3, 2, 3);
        await _client.PostAsync($"{url}/unregister", new UnregisterRequest("w1", I1, 5));
        HeartbeatReply freed = await workers.SendAsync("b", IB, 4, 2, 3);

        Assert.True(accepted!.Accepted);
        Assert.True(held.LeaseGranted);
        Assert.Equal(new[] { 2, 3 }, held.Shards.Order());
        Assert.Equal(new[] { 0, 1, 2, 3 }, freed.Shards.Order());
    }

    // H1: tokens from this process in an earlier term of its own (before a handoff moved its term on) or from the
    // coordinator it took the cluster over from don't start the wait again; those of an earlier process with its ID do
    [Fact]
    public async Task Only_echoes_from_another_coordinator_start_the_startup_wait_again()
    {
        (ShardCoordinator coordinator, string url, EchoingWorkers workers) = await StartAsync();
        long firstTerm = coordinator.Term;
        CoordinatorHandoffData handoff = new(
            Term: 3, FromCoordinatorId: "w9", TotalShards: 4, MaxConcurrency: 1, Members: [], Peers: [],
            FromInstance: Cluster.TestInstance, Sequence: Cluster.NextSequence());
        await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{url}/coordinator/handoff", handoff);
        await Stage3State.EndGraceAsync(coordinator); // a handoff starts the wait again
        long laterTerm = coordinator.Term;

        await workers.SendAsync(workers.Beat("a", I1, 1) with { EchoCoordinator = ShardCoordinator.OriginalCoordinatorId, EchoTerm = firstTerm });
        await workers.SendAsync(workers.Beat("a", I1, 2) with { EchoCoordinator = "w9", EchoTerm = 3 });
        bool overAfterOwnAndHandedOver = Stage3State.GraceOver(coordinator);
        await workers.SendAsync(workers.Beat("a", I1, 3) with { EchoCoordinator = ShardCoordinator.OriginalCoordinatorId, EchoTerm = firstTerm - 1 });
        bool overAfterEarlierProcess = Stage3State.GraceOver(coordinator);

        Assert.True(laterTerm > firstTerm);
        Assert.True(overAfterOwnAndHandedOver);
        Assert.False(overAfterEarlierProcess);
    }

    // L2: a temporary coordinator that ran another shard count hands over shard IDs this one doesn't have
    [Fact]
    public async Task A_handoff_s_shard_ids_past_the_shard_count_are_left_out()
    {
        (ShardCoordinator coordinator, string url, EchoingWorkers workers) = await StartAsync();
        // A worker already here, so the coordinator keeps its own shard count (with none, it takes the handoff's)
        await workers.SendAsync("a", I1, 1, 0);
        await workers.SendAsync("a", I1, 2, 0);
        CoordinatorHandoffData handoff = new(
            Term: 1, FromCoordinatorId: "w9", TotalShards: 8, MaxConcurrency: 1, Members: [],
            Peers: [new PeerNodeState("b", "http://b.test", [1, 5, 6], [1, 5, 6], null, 0, null, [1, 5, 6], IB, 5,
                Replaced: [new ReplacedProcessState(I1, 2, [6, 7], 3_600_000)])],
            FromInstance: Cluster.TestInstance, Sequence: Cluster.NextSequence());
        await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{url}/coordinator/handoff", handoff);
        await workers.SendAsync("b", IB, 6);
        HeartbeatReply b = await workers.SendAsync("b", IB, 7);

        int[] assigned, running, held;
        lock (Stage3State.Lock(coordinator))
        {
            PeerNode peer = Stage3State.Peers(coordinator)["b"];
            assigned = peer.GetShardsSnapshot();
            running = peer.RunningShards;
            held = peer.HeldByReplaced();
        }

        Assert.True(b.LeaseGranted);
        Assert.Equal(4, b.TotalShards);
        Assert.All(b.Shards, s => Assert.InRange(s, 0, 3));
        Assert.All(assigned, s => Assert.InRange(s, 0, 3));
        Assert.Contains(1, assigned); // control: the one shard of the handoff that exists here is kept, so the empty lists below aren't the result of dropping everything
        Assert.Empty(running); // b's own heartbeats since report nothing; the handoff's [1, 5, 6] were filtered to [1] first
        Assert.Empty(held); // 6 and 7 don't exist here
    }

    // L3: a replaced process is refused for good, as documented, and such entries are evicted last
    [Fact]
    public async Task A_replaced_process_is_refused_for_good_and_a_full_floor_list_evicts_ending_entries_first()
    {
        (ShardCoordinator coordinator, _, EchoingWorkers workers) = await StartAsync();
        await workers.SendAsync("a", I1, 1);
        await workers.SendAsync("a", I2, 1); // replaces I1

        IDictionary floors = (IDictionary)Stage3State.Field<ShardCoordinator>("_floors").GetValue(coordinator)!;
        MethodInfo setFloor = typeof(ShardCoordinator).GetMethod("SetFloor", BindingFlags.Instance | BindingFlags.NonPublic)!;
        static long ExpiresAt(object floor) => (long)floor.GetType().GetProperty("ExpiresAt")!.GetValue(floor)!;

        int count;
        bool replacedKept;
        lock (Stage3State.Lock(coordinator))
        {
            Assert.Equal(long.MaxValue, ExpiresAt(floors[("a", I1)]!));
            // Fill the list with entries that end, then add one more: one that ends goes, the one kept for good stays
            for (int i = floors.Count; i < 4096; i++) setFloor.Invoke(coordinator, ["p", $"temp{i}", 5L]);
            setFloor.Invoke(coordinator, ["p", "one-more", 5L]);
            count = floors.Count;
            replacedKept = floors.Contains(("a", I1));
        }

        Assert.Equal(4096, count);
        Assert.True(replacedKept);

        // And the process is refused for good: a message of it, with a sequence newer than any it sent and a start time later
        // than the live process's (so the start-time rule doesn't refuse it), still gets 409, also now that the list is full
        WorkerHeartbeat late = workers.Beat("a", I1, 50) with { StartedAt = ClusterAuth.NowMs() - 1000 };
        ClusterHttpException refused = await Assert.ThrowsAsync<ClusterHttpException>(() => workers.SendAsync(late));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    }

    // _dropped: removed members are remembered for ten minutes and at most 4096
    [Fact]
    public async Task Removed_members_are_forgotten_after_ten_minutes_and_at_most_4096_are_kept()
    {
        (ShardCoordinator coordinator, _, _) = await StartAsync();
        MethodInfo markDropped = typeof(ShardCoordinator).GetMethod("MarkDropped", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo isDropped = typeof(ShardCoordinator).GetMethod("IsDropped", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Dictionary<string, long> dropped = (Dictionary<string, long>)Stage3State.Field<ShardCoordinator>("_dropped").GetValue(coordinator)!;

        lock (Stage3State.Lock(coordinator))
        {
            for (int i = 0; i < 4096; i++) markDropped.Invoke(coordinator, [$"id{i}"]);
            dropped["id0"] = Stage3State.HoursAgo(0.05); // the oldest (3 minutes), still within ten minutes
            markDropped.Invoke(coordinator, ["one-more"]);

            Assert.Equal(4096, dropped.Count);
            Assert.False((bool)isDropped.Invoke(coordinator, ["id0"])!); // the oldest went
            Assert.True((bool)isDropped.Invoke(coordinator, ["one-more"])!);

            dropped["id1"] = Stage3State.HoursAgo(11.0 / 60); // removed 11 minutes ago
            Assert.False((bool)isDropped.Invoke(coordinator, ["id1"])!);
            Assert.False(dropped.ContainsKey("id1"));
        }
    }

    // NOTES "Cluster": a shard Discord closed for good stays with its worker, but isn't counted as healthy
    [Fact]
    public async Task A_failed_shard_is_not_counted_as_healthy()
    {
        (_, string url, EchoingWorkers workers) = await StartAsync();
        WorkerMetrics metrics = new(0, 0, [new ShardMetrics(0, nameof(ShardStatus.Failed), 0, -1, 0, 0), new ShardMetrics(1, nameof(ShardStatus.Ready), 0, 40, 0, 0)]);
        await workers.SendAsync(workers.Beat("a", I1, 1, 0, 1) with { Metrics = metrics });
        await workers.SendAsync(workers.Beat("a", I1, 2, 0, 1) with { Metrics = metrics });

        ClusterState? state = await _client.GetAsync<ClusterState>($"{url}/cluster");

        Assert.Equal(1, state!.HealthyShards);
        Assert.Equal(new[] { 0, 1 }, state.Nodes.Single().RunningShards.Order());
    }

    // N2: with more than 5,000 processes the floor share rounded down to 0, and a share of 0 can't be applied
    [Fact]
    public void Every_process_gets_a_share_above_zero_however_many_there_are()
    {
        Dictionary<string, double> many = ShardCoordinator.GlobalShares(Enumerable.Range(0, 6000).Select(i => ($"p{i}", i % 3)).ToList());
        Dictionary<string, double> few = ShardCoordinator.GlobalShares(Enumerable.Range(0, 12).Select(i => ($"p{i}", i)).ToList());

        Assert.All(many.Values, share => Assert.True(share >= ShardCoordinator.SmallestGlobalShare, $"{share}"));
        Assert.True(few.Values.Sum() <= 1.0);
        Assert.All(few.Values, share => Assert.True(share > 0));
    }
}

/// <summary>L6: the load balancer leaves a shard it moved recently where it is.</summary>
public class Stage3LoadBalancerTests
{
    private static PeerNode Worker(string id, double cpu, int[] shards, params (int Id, int Latency)[] latencies)
    {
        PeerNode peer = new(id, $"http://{id}");
        peer.AssignedShards.AddRange(shards);
        peer.RecordHeartbeat(shards, 8, new WorkerMetrics(cpu, 0, latencies.Select(l => new ShardMetrics(l.Id, "Ready", 0, l.Latency, 0, 0)).ToList()));
        return peer;
    }

    [Fact]
    public void A_shard_moved_within_the_cooldown_is_not_moved_again()
    {
        PeerNode busy = Worker("busy", 0.9, [0, 1, 2], (0, 100), (1, 50), (2, 900));
        PeerNode idle = Worker("idle", 0.1, [3]);

        ShardMigrationRequest move = Assert.Single(LoadBalancer.FindMoves([busy, idle], 4, TimeSpan.FromMinutes(1), (shard, _) => shard == 2));
        List<ShardMigrationRequest> none = LoadBalancer.FindMoves([busy, idle], 4, TimeSpan.FromMinutes(1), (_, _) => true);

        Assert.Equal(0, move.ShardId); // the slowest it may move: 2 was just moved here
        Assert.Empty(none);
    }

    [Fact]
    public void The_cooldown_asked_about_is_the_balancer_s()
    {
        PeerNode busy = Worker("busy", 0.9, [0, 1], (0, 100), (1, 900));
        PeerNode idle = Worker("idle", 0.1, [3]);
        List<TimeSpan> asked = [];

        LoadBalancer.FindMoves([busy, idle], 4, TimeSpan.FromSeconds(42), (_, period) => { asked.Add(period); return false; });

        Assert.NotEmpty(asked);
        Assert.All(asked, period => Assert.Equal(TimeSpan.FromSeconds(42), period));
    }
}

/// <summary>S-3, N1, the Dispose wipe and the constructor checks of the cluster server.</summary>
public class Stage3ClusterServerTests
{
    private static IPAddress Address(int i) => new([10, (byte)(i >> 16), (byte)(i >> 8), (byte)i]);

    // S-3: a full table is swept in place at most once per refill time, and a new address is refused until there is room
    [Fact]
    public void A_full_key_exchange_table_is_swept_at_most_once_per_refill_time_and_refuses_new_addresses_meanwhile()
    {
        ShardHttpServer.HelloLimit limit = new();
        for (int i = 0; i < ShardHttpServer.HelloLimit.MaxAddresses; i++) Assert.True(limit.TryTake(Address(i), 0));

        bool newAtOnce = limit.TryTake(Address(-1), 0); // swept now: no allowance is full again (31 of 32)
        bool newLater = limit.TryTake(Address(-2), 1_000); // every allowance is full again, but the last sweep was 1 s ago
        bool knownLater = limit.TryTake(Address(5), 1_000);
        int countFull = limit.Count;
        bool newAfterRefill = limit.TryTake(Address(-3), ShardHttpServer.HelloLimit.SweepIntervalMs); // swept again

        Assert.False(newAtOnce);
        Assert.False(newLater);
        Assert.True(knownLater);
        Assert.Equal(ShardHttpServer.HelloLimit.MaxAddresses, countFull);
        Assert.True(newAfterRefill);
        Assert.Equal(1, limit.Count); // every allowance was full again by then, so all were forgotten but the new one
    }

    // N1: key exchanges without the key don't use up the allowance of the address they come from
    [Fact]
    public async Task Unsigned_key_exchanges_do_not_use_up_an_address_s_allowance()
    {
        (ShardHttpServer server, string url) = Cluster.StartServer();
        using ShardHttpServer owned = server;
        using HttpClient raw = NoProxyHttp.Client();

        List<HttpStatusCode> unsigned = [];
        for (int i = 0; i < ShardHttpServer.HelloBurst + 5; i++)
        {
            using HttpResponseMessage response = await raw.PostAsync(url + ClusterCrypto.HelloPath, new ByteArrayContent([]));
            unsigned.Add(response.StatusCode);
        }
        ShardHttpServer.HelloLimit limit = (ShardHttpServer.HelloLimit)Stage3State.Field<ShardHttpServer>("_helloLimit").GetValue(server)!;
        int countedBefore = limit.Count;
        await Wire.HelloAsync(raw, url); // asserts 200

        Assert.All(unsigned, s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(0, countedBefore);
        Assert.Equal(1, limit.Count);
    }

    // The session keys are wiped once no request is being handled, so a reply is never sealed with a wiped key
    [Fact]
    public async Task Dispose_leaves_the_session_keys_of_a_request_still_being_handled_until_it_ends()
    {
        // Dispose waits for a request still being handled, but only DrainWait: a short one, so the test doesn't take the 5 s of
        // the default to get a request that is still being handled when Dispose goes on
        using ShardHttpServer server = new("http://127.0.0.1:0", Cluster.Secret) { DrainWait = TimeSpan.FromMilliseconds(200) };
        server.Start();
        string url = $"http://127.0.0.1:{server.Port}";
        TaskCompletionSource<ClusterSession> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> keyIntact = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Map("POST", "/slow", async r =>
        {
            entered.TrySetResult(r.Session!);
            await release.Task;
            keyIntact.TrySetResult(r.Session!.SendKey.Any(b => b != 0));
            await server.RespondAsync(r, 204);
        });
        using ShardHttpClient client = new(Cluster.Secret);
        Task call = client.PostAsync($"{url}/slow", new UnregisterRequest("a", Cluster.TestInstance, 1));

        ClusterSession session = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        server.Dispose(); // the request is still being handled
        release.SetResult();
        bool intact = await keyIntact.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Cluster.WaitUntilAsync(() => session.SendKey.All(b => b == 0), TimeSpan.FromSeconds(10), () => "the last request didn't wipe the keys");
        try { await call.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { /* the connection closed with the server */ }

        Assert.True(intact);
    }

    // The constructor checks its arguments before it makes the web server, so a refusal leaves nothing behind
    [Fact]
    public void A_server_refused_for_its_secret_or_address_throws_before_it_makes_anything()
    {
        Assert.Throws<ArgumentException>(() => new ShardHttpServer("https://127.0.0.1:0", Cluster.Secret));
        Assert.Throws<FormatException>(() => new ShardHttpServer("http://127.0.0.1:0", "not hex"));
    }
}

/// <summary>Constructor leaks: what a refused constructor was given to own is disposed.</summary>
public class Stage3ConstructorTests
{
    private sealed class DisposableHost : IShardHost, IDisposable
    {
        public bool Disposed { get; private set; }
        public int[] GetShardIds() => [];
        public ShardInfo[] GetAllShardInfos() => [];
        public Task StartAsync(int shardId, int totalShards, CancellationToken ct) => Task.CompletedTask;
        public Task StopShardAsync(int shardId) => Task.CompletedTask;
        public Task StopAllAsync() => Task.CompletedTask;
        public void SetMaxConcurrency(int maxConcurrency) { }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void A_refused_worker_disposes_the_host_it_was_given_to_own_and_not_one_it_wasn_t()
    {
        DisposableHost owned = new(), lent = new();
        NativeLogger logger = new(LogLevel.Warning);

        Assert.Throws<ArgumentException>(() => new DistributedWorker(Cluster.Secret, logger, ShardCoordinator.OriginalCoordinatorId, "http://127.0.0.1:0", "http://127.0.0.1:1", owned, ownsHost: true, Cluster.Fast));
        Assert.Throws<ArgumentException>(() => new DistributedWorker(Cluster.Secret, logger, ShardCoordinator.OriginalCoordinatorId, "http://127.0.0.1:0", "http://127.0.0.1:1", lent, ownsHost: false, Cluster.Fast));

        Assert.True(owned.Disposed);
        Assert.False(lent.Disposed);
    }

    [Fact]
    public void A_refused_worker_whose_server_can_t_be_made_disposes_its_owned_host()
    {
        DisposableHost owned = new();

        Assert.Throws<FormatException>(() => new DistributedWorker("not hex", new NativeLogger(LogLevel.Warning), "w1", "http://127.0.0.1:1", "http://127.0.0.1:2", owned, ownsHost: true, Cluster.Fast));

        Assert.True(owned.Disposed);
    }

    [Fact]
    public async Task A_refused_coordinator_disposes_the_server_and_client_it_was_given_to_own()
    {
        // Disposed again at the end, which changes nothing, so nothing is left if the coordinator doesn't do it
        using ShardHttpServer server = new("http://127.0.0.1:0", Cluster.Secret);
        using ShardHttpClient client = new(Cluster.Secret);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ShardCoordinator(new CoordinatorSetup
        {
            Server = server, OwnsServer = true, Client = client, OwnsClient = true, Id = ShardCoordinator.OriginalCoordinatorId,
            Url = "http://127.0.0.1:1", Logger = new NativeLogger(LogLevel.Warning), TotalShards = 1, Timings = Cluster.Fast, MinimumClusterSize = -1,
        }));

        Assert.Throws<ObjectDisposedException>(server.Start);
        await Assert.ThrowsAnyAsync<ObjectDisposedException>(() => client.GetAsync<HealthCheckResponse>("http://127.0.0.1:1/health"));
    }
}

/// <summary>S-4: the worker applies its global REST share under one lock and ignores a share it can't use.</summary>
public class Stage3GlobalShareTests
{
    private static (DistributedWorker Worker, Action<double> Set) Make(Action<double> changed)
    {
        DistributedWorker worker = new(Cluster.Secret, new NativeLogger(LogLevel.Warning), "w1", "http://127.0.0.1:1", "http://127.0.0.1:2",
            new FakeShardHost("w1", new ShardLedger()), ownsHost: false, Cluster.Fast) { GlobalShareChanged = changed };
        MethodInfo set = typeof(DistributedWorker).GetMethod("SetGlobalShare", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (worker, share => set.Invoke(worker, [share]));
    }

    [Fact]
    public void A_share_of_zero_or_less_or_not_a_number_is_ignored_and_one_above_1_is_capped()
    {
        List<double> applied = [];
        (DistributedWorker worker, Action<double> set) = Make(applied.Add);
        using DistributedWorker owned = worker;

        set(0.5);
        set(0);
        set(-1);
        set(double.NaN);
        set(2);

        Assert.Equal(new[] { 0.5, 1.0 }, applied);
    }

    [Fact]
    public async Task The_share_applied_last_is_always_the_one_recorded_last()
    {
        ConcurrentQueue<double> applied = new();
        FieldInfo recordedField = Stage3State.Field<DistributedWorker>("_globalShare");
        DistributedWorker? made = null;
        int outOfStep = 0;
        // While a share is being applied, the one recorded is that share: another call can't record its own in between.
        // Giving up the processor first widens the gap a missing lock would leave, so a worker without it is caught at once.
        (DistributedWorker worker, Action<double> set) = Make(share =>
        {
            Thread.Yield();
            if ((double)recordedField.GetValue(made)! != share) Interlocked.Increment(ref outOfStep);
            applied.Enqueue(share);
        });
        made = worker;
        using DistributedWorker owned = worker;

        // Dedicated threads released together, so 8 of them call at once however few cores the machine has
        using Barrier start = new(8);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Factory.StartNew(() =>
        {
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(30)), "the other threads never arrived");
            for (int i = 1; i <= 500; i++) set(((i + t * 7) % 97) / 100.0 + 0.01);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))).WaitAsync(TimeSpan.FromSeconds(60));

        double recorded = (double)recordedField.GetValue(worker)!;
        Assert.Equal(0, outOfStep);
        Assert.Equal(recorded, applied.Last());
    }
}

/// <summary>S-5: GET /gateway/bot is read with a size cap and one time limit.</summary>
public class Stage3GatewayBotTests
{
    private static async Task<(int Shards, int MaxConcurrency)> ReadAsync(Func<NetworkStream, Task> respond)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task serving = Task.Run(async () =>
        {
            try
            {
                using TcpClient connection = await listener.AcceptTcpClientAsync();
                NetworkStream stream = connection.GetStream();
                byte[] buffer = new byte[8192];
                StringBuilder head = new();
                while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    int read = await stream.ReadAsync(buffer);
                    if (read == 0) return;
                    head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }
                await respond(stream);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { /* the client stopped reading */ }
        });
        try
        {
            MethodInfo read = typeof(ShardCoordinator).GetMethod("ReadGatewayLimitsAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            DiscordAddresses addresses = DiscordAddresses.Resolve($"http://127.0.0.1:{port}/api/v10", null, useProxy: false);
            return await (Task<(int, int)>)read.Invoke(null, [new ProtectedToken("token"), addresses, CancellationToken.None])!;
        }
        finally
        {
            listener.Stop();
            await serving;
        }
    }

    private static Task WriteAsync(NetworkStream stream, string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();

    [Fact]
    public async Task A_small_reply_is_read()
    {
        const string body = """{"url":"wss://gateway.discord.gg","shards":3,"session_start_limit":{"total":1000,"remaining":999,"reset_after":0,"max_concurrency":16}}""";

        (int shards, int concurrency) = await ReadAsync(s => WriteAsync(s, $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));

        Assert.Equal((3, 16), (shards, concurrency));
    }

    [Fact]
    public async Task A_reply_sent_in_chunks_past_64_KiB_is_refused()
    {
        // Valid JSON, so only the size can refuse it
        string padding = new('x', 200 * 1024);
        string body = $$"""{"shards":2,"padding":"{{padding}}"}""";

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(async s =>
        {
            await WriteAsync(s, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
            for (int i = 0; i < body.Length; i += 8192)
            {
                string chunk = body.Substring(i, Math.Min(8192, body.Length - i));
                await WriteAsync(s, $"{chunk.Length:X}\r\n{chunk}\r\n");
            }
            await WriteAsync(s, "0\r\n\r\n");
        }));

        Assert.Contains("64 KiB", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reply_that_declares_more_than_64_KiB_is_refused()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(s =>
            WriteAsync(s, $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {1024 * 1024}\r\nConnection: close\r\n\r\n{{")));
    }

    [Fact]
    public void The_limits_are_parsed_from_bytes()
    {
        Assert.Equal((5, 1), ShardCoordinator.ParseGatewayLimits("""{"shards":5}"""u8.ToArray()));
        Assert.Equal((2, 4), ShardCoordinator.ParseGatewayLimits("""{"shards":2,"session_start_limit":{"max_concurrency":4}}"""));
    }
}

/// <summary>NOTES "Cluster": a one-off number is kept while its message's time is still fresh on the wall clock.</summary>
public class Stage3NonceTests
{
    [Fact]
    public void A_number_whose_message_is_still_fresh_is_kept_after_its_keep_time()
    {
        // A keep time that has already ended for every entry, so the next prune looks only at the messages' times
        NonceCache cache = new(TimeSpan.FromSeconds(-1));
        Assert.True(cache.TryUse("fresh", ClusterAuth.NowMs()));
        Assert.True(cache.TryUse("no-time"));
        Assert.True(cache.TryUse("stale", ClusterAuth.NowMs() - (long)TimeSpan.FromMinutes(10).TotalMilliseconds));
        for (int i = 3; i < 256; i++) Assert.True(cache.TryUse($"filler{i}")); // the 256th prunes

        Assert.False(cache.TryUse("fresh", ClusterAuth.NowMs())); // still refused: a replay inside the window
        Assert.True(cache.TryUse("no-time")); // forgotten
        Assert.True(cache.TryUse("stale", ClusterAuth.NowMs() - (long)TimeSpan.FromMinutes(10).TotalMilliseconds)); // forgotten; the signature check refuses it as stale anyway
    }
}

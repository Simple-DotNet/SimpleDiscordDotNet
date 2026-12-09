using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Private state of the cluster classes for the stage-5 tests: moves what a coordinator measured back in time.</summary>
internal static class Stage5State
{
    /// <summary>
    /// Moves everything a coordinator knows about when a worker was in touch (the issue time of each token it handed out,
    /// the time it counted the worker as heard from, its first and last report and its last grant) back by
    /// <paramref name="by"/>, as if that much time had passed since, without waiting for it.
    /// </summary>
    public static void AgeHearing(ShardCoordinator coordinator, string processId, TimeSpan by)
    {
        long shift = (long)(by.TotalSeconds * Stopwatch.Frequency);
        lock (Stage3State.Lock(coordinator))
        {
            PeerNode peer = Stage3State.Peers(coordinator)[processId];
            foreach (string name in new[] { "_heardAt", "_firstHeard", "_lastReport", "_grantedAt" })
            {
                FieldInfo field = Stage3State.Field<PeerNode>(name);
                long value = (long)field.GetValue(peer)!;
                if (value != 0) field.SetValue(peer, value - shift);
            }
            Queue<(long Token, long IssuedAt)> tokens = (Queue<(long Token, long IssuedAt)>)Stage3State.Field<PeerNode>("_tokens").GetValue(peer)!;
            (long Token, long IssuedAt)[] all = tokens.ToArray();
            tokens.Clear();
            foreach ((long token, long at) in all) tokens.Enqueue((token, at - shift));
        }
    }

    /// <summary>The shards the coordinator has assigned to a worker.</summary>
    public static int[] Assigned(ShardCoordinator coordinator, string processId)
    {
        lock (Stage3State.Lock(coordinator))
            return Stage3State.Peers(coordinator)[processId].GetShardsSnapshot();
    }

    /// <summary>The instance and start time the coordinator holds for a worker, or nulls when it has none.</summary>
    public static (string? Instance, long Started) Held(ShardCoordinator coordinator, string processId)
    {
        lock (Stage3State.Lock(coordinator))
        {
            return Stage3State.Peers(coordinator).TryGetValue(processId, out PeerNode? peer) ? (peer.Instance, peer.Started) : (null, 0);
        }
    }
}

/// <summary>
/// Round 5, B4-F1: two processes with one worker ID are ordered by when each started, so a held-back message of an older
/// process the coordinator never heard from can't replace the live one.
/// </summary>
public class Stage5OlderProcessTests : IAsyncLifetime
{
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private readonly HttpClient _raw = NoProxyHttp.Client();
    private ShardCoordinator? _coordinator;
    private EchoingWorkers? _workers;
    private string _url = string.Empty;
    private const string OldInstance = "0123456789ABCDEF0123456789ABCDEF";
    private const string LiveInstance = "00112233445566778899AABBCCDDEEFF";

    // Start times, as Unix milliseconds well inside the clock window's past: the old process started ten minutes ago, the
    // live one a minute ago
    private static readonly long OldStart = ClusterAuth.NowMs() - 600_000;
    private static readonly long LiveStart = ClusterAuth.NowMs() - 60_000;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // Every disposal runs even when stopping the coordinator throws
        await Cluster.DisposeAllAsync([], _coordinator is null ? [] : [_coordinator], [_client, _raw]);
    }

    private async Task StartAsync()
    {
        (_coordinator, _url) = await Cluster.StartOriginalAsync(4, Cluster.Fast, new NativeLogger(LogLevel.Warning));
        _workers = new EchoingWorkers(_client, _url);
    }

    private WorkerHeartbeat Beat(string instance, long sequence, long started)
        => _workers!.Beat("w", instance, sequence) with { StartedAt = started };

    [Fact]
    public async Task A_held_back_first_message_of_an_unknown_older_process_does_not_replace_the_live_process()
    {
        await StartAsync();
        Wire.Session session = await Wire.HelloAsync(_raw, _url);

        // The first heartbeat of OLD is held back on the way: the coordinator never hears from OLD until it arrives
        Wire.Request withheld = Wire.OnSession(session, HttpMethod.Post, "/heartbeat", Wire.Json(Beat(OldInstance, 1, OldStart)));

        // OLD died; LIVE (the same worker ID) runs normally
        await _workers!.SendAsync(Beat(LiveInstance, 1, LiveStart));
        await _workers.SendAsync(Beat(LiveInstance, 2, LiveStart));

        (HttpStatusCode delivered, _, _) = await Wire.SendAsync(_raw, _url, withheld);
        HeartbeatReply live = await _workers.SendAsync(Beat(LiveInstance, 3, LiveStart));

        Assert.Equal(HttpStatusCode.Conflict, delivered);
        Assert.NotNull(live);
        Assert.Equal((LiveInstance, LiveStart), Stage5State.Held(_coordinator!, "w"));
    }

    [Fact]
    public async Task An_older_process_is_taken_in_once_the_live_process_left()
    {
        await StartAsync();
        Wire.Session session = await Wire.HelloAsync(_raw, _url);
        Wire.Request first = Wire.OnSession(session, HttpMethod.Post, "/heartbeat", Wire.Json(Beat(OldInstance, 1, OldStart)));
        Wire.Request second = Wire.OnSession(session, HttpMethod.Post, "/heartbeat", Wire.Json(Beat(OldInstance, 2, OldStart)));
        await _workers!.SendAsync(Beat(LiveInstance, 1, LiveStart));
        await _workers.SendAsync(Beat(LiveInstance, 2, LiveStart));

        (HttpStatusCode refused, _, _) = await Wire.SendAsync(_raw, _url, first);
        await _client.PostAsync($"{_url}/unregister", new UnregisterRequest("w", LiveInstance, 3));
        (HttpStatusCode afterLeaving, _, _) = await Wire.SendAsync(_raw, _url, second);

        // The start-time refusal holds only while the live process is the one in the list (the refusal is not remembered): with
        // it gone, the older process is judged again against nothing and takes the ID. A message of the really older process
        // held back on the way is refused by its signed time (30 s) before this matters; the process that unregistered never
        // comes back (see Stage6OlderProcessTests for the rest).
        Assert.Equal(HttpStatusCode.Conflict, refused);
        Assert.Equal(HttpStatusCode.OK, afterLeaving);
        Assert.Equal((OldInstance, OldStart), Stage5State.Held(_coordinator!, "w"));
    }

    [Fact]
    public async Task A_process_that_started_later_replaces_an_earlier_one_whatever_its_sequence_number()
    {
        await StartAsync();
        await _workers!.SendAsync(Beat(OldInstance, 50, OldStart));

        HeartbeatReply replaced = await _workers.SendAsync(Beat(LiveInstance, 1, LiveStart));
        ClusterHttpException old = await Assert.ThrowsAsync<ClusterHttpException>(() => _workers.SendAsync(Beat(OldInstance, 51, OldStart)));

        Assert.NotNull(replaced);
        Assert.Equal(HttpStatusCode.Conflict, old.StatusCode);
        Assert.Equal((LiveInstance, LiveStart), Stage5State.Held(_coordinator!, "w"));
    }

    [Fact]
    public async Task A_different_process_with_the_same_start_time_is_not_taken_for_a_newer_one()
    {
        await StartAsync();
        await _workers!.SendAsync(Beat(OldInstance, 1, LiveStart));

        ClusterHttpException other = await Assert.ThrowsAsync<ClusterHttpException>(() => _workers.SendAsync(Beat(LiveInstance, 1, LiveStart)));

        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        Assert.Equal((OldInstance, LiveStart), Stage5State.Held(_coordinator!, "w"));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    public async Task A_heartbeat_without_a_start_time_is_refused(long started)
    {
        await StartAsync();

        ClusterHttpException refused = await Assert.ThrowsAsync<ClusterHttpException>(() => _workers!.SendAsync(Beat(LiveInstance, 1, started)));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal((null, 0L), Stage5State.Held(_coordinator!, "w"));
    }

    [Fact]
    public async Task A_heartbeat_with_a_start_time_in_the_future_is_refused()
    {
        await StartAsync();

        // Past the clock window, which every signed message must be inside already: it would make every later process look older
        ClusterHttpException refused = await Assert.ThrowsAsync<ClusterHttpException>(
            () => _workers!.SendAsync(Beat(LiveInstance, 1, ClusterAuth.NowMs() + 3_600_000)));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    [Fact]
    public async Task A_handoff_state_of_an_older_process_does_not_replace_the_live_one_and_one_of_a_newer_process_does()
    {
        await StartAsync();
        const string newest = "FFEEDDCCBBAA99887766554433221100";
        await _workers!.SendAsync(Beat(LiveInstance, 1, LiveStart));

        CoordinatorHandoffData Handoff(string instance, long started) => new(
            Term: 1, FromCoordinatorId: "w9", TotalShards: 4, MaxConcurrency: 1,
            Members: [new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, "http://old", true), new SuccessionEntry(2, "w", "http://w.test", false)],
            Peers: [new PeerNodeState("w", "http://w.test", [0], [0], null, 0, null, Instance: instance, Sequence: 9, StartedAt: started)],
            FromInstance: Cluster.TestInstance, Sequence: Cluster.NextSequence());

        await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", Handoff(OldInstance, OldStart));
        (string? afterOlder, _) = Stage5State.Held(_coordinator!, "w");
        await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", Handoff(newest, ClusterAuth.NowMs() - 1000));
        (string? afterNewer, long started) = Stage5State.Held(_coordinator!, "w");

        Assert.Equal(LiveInstance, afterOlder);
        Assert.Equal(newest, afterNewer);
        Assert.True(started > LiveStart);
    }

    [Fact]
    public void A_workers_start_time_goes_into_its_state_and_comes_back_out_of_it()
    {
        PeerNode peer = new("w", "http://w.test");
        peer.RecordSequence(LiveInstance, 4, LiveStart);

        PeerNodeState state = peer.ToState(TimeSpan.FromSeconds(30));
        PeerNode restored = PeerNode.FromState(state, TimeSpan.FromSeconds(45), 4);

        Assert.Equal(LiveStart, state.StartedAt);
        Assert.Equal(LiveInstance, restored.Instance);
        Assert.Equal(4, restored.Sequence);
        Assert.Equal(LiveStart, restored.Started);
    }
}

/// <summary>Round 5, B4-F1: a worker process reports when it started.</summary>
public class Stage5WorkerStartTimeTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<DistributedWorker> _workers = new();
    private readonly ConcurrentQueue<ShardCoordinator> _coordinators = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync(_workers, _coordinators);

    // This test proves that a start time between "before the worker was built" and "after its start returned" reaches the
    // coordinator in the first heartbeat. It cannot tell the process's start time from the time of the heartbeat (both are
    // inside that range); that is Stage7StartTimeTests, which moves a fake clock on and checks the value stays put.
    [Fact]
    public async Task A_workers_first_heartbeat_carries_a_start_time_from_the_time_it_started()
    {
        NativeLogger logger = new(LogLevel.Warning);
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(2, Cluster.Fast, logger);
        _coordinators.Enqueue(coordinator);
        FakeShardHost host = new("w1", new ShardLedger());
        long before = ClusterAuth.NowMs();
        (DistributedWorker worker, _) = await Cluster.StartOnFreePortAsync(
            u => new DistributedWorker(Cluster.Secret, logger, "w1", u, url, host, ownsHost: false, Cluster.Fast), w => w.StartAsync());
        _workers.Enqueue(worker);
        long after = ClusterAuth.NowMs();

        await Cluster.WaitUntilAsync(() => Stage5State.Held(coordinator, "w1").Instance is not null, TimeSpan.FromSeconds(10), () => "the coordinator never heard from w1");
        (_, long started) = Stage5State.Held(coordinator, "w1");

        Assert.InRange(started, before, after);
    }
}

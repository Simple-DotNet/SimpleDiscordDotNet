using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Timings for hand-driven cluster tests whose claim isn't about how long anything takes: windows of tens of seconds, so a
/// test thread that stalls for a second changes nothing. What the coordinator measured is moved by Stage5State.AgeHearing,
/// and the startup wait is ended by Stage3State.EndGraceAsync, instead of waited for. They pass ClusterTimings.Validate.
/// </summary>
internal static class ClusterSteady
{
    public static readonly ClusterTimings Timings = Cluster.Fast with
    {
        QuorumWindow = TimeSpan.FromSeconds(30),
        Lease = TimeSpan.FromSeconds(60),
        DropAfter = TimeSpan.FromSeconds(120),
        StartupGrace = TimeSpan.FromSeconds(100),
    };
}

/// <summary>An HTTP client for the cluster tests that never uses a proxy from the environment (HTTP_PROXY and the like): the traffic is loopback only.</summary>
internal static class NoProxyHttp
{
    public static HttpClient Client() => new(new SocketsHttpHandler { UseProxy = false });
}

/// <summary>A wall clock a test sets by hand; its monotonic part is the system's. Only the wall clock is moved.</summary>
internal sealed class Stage6WallClock : TimeProvider
{
    private long _offsetTicks;

    /// <summary>How far the wall clock is from the system's.</summary>
    public TimeSpan Offset
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));
        set => Interlocked.Exchange(ref _offsetTicks, value.Ticks);
    }

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
}

/// <summary>
/// Round 6, B5-1: a worker that crashes and starts again keeps its ID, so it doesn't pile up as dead members; the ones that
/// can't (an ID that changes, on another address) are removed when their address is taken over, or reported when they stop
/// the cluster.
/// </summary>
public class Stage6CrashRecoveryTests : IAsyncLifetime
{
    private const string InstanceA = "0123456789ABCDEF0123456789ABCDEF";
    private const string InstanceB = "00112233445566778899AABBCCDDEEFF";
    private const string InstanceC = "FFEEDDCCBBAA99887766554433221100";

    // Windows far longer than a test: what the coordinator measures is moved by Stage5State.AgeHearing instead of waited for
    private static readonly ClusterTimings Timings = ClusterSteady.Timings;

    private readonly ConcurrentQueue<string> _log = new();
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private ShardCoordinator? _coordinator;
    private EchoingWorkers? _workers;
    private string _url = string.Empty;

    private string Details() => string.Join("\n", _log.TakeLast(40));
    private int Lines(string text) => _log.Count(l => l.Contains(text, StringComparison.Ordinal));

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // Every disposal runs even when stopping the coordinator throws
        await Cluster.DisposeAllAsync([], _coordinator is null ? [] : [_coordinator], [_client]);
    }

    private async Task StartAsync()
    {
        NativeLogger logger = new(LogLevel.Information, m => _log.Enqueue($"{m.Level} {m.Message}"));
        (_coordinator, _url) = await Cluster.StartOriginalAsync(4, Timings, logger);
        _workers = new EchoingWorkers(_client, _url);
    }

    /// <summary>The first heartbeat registers the process, the second echoes the token: then it counts toward the majority.</summary>
    private async Task<HeartbeatReply> JoinAsync(string id, string instance, string? listenUrl = null)
    {
        WorkerHeartbeat first = _workers!.Beat(id, instance, 1);
        WorkerHeartbeat second = _workers.Beat(id, instance, 2);
        if (listenUrl is not null)
        {
            first = first with { ListenUrl = listenUrl };
            second = second with { ListenUrl = listenUrl };
        }
        await _workers.SendAsync(first);
        return await _workers.SendAsync(second);
    }

    private string[] Peers()
    {
        lock (Stage3State.Lock(_coordinator!)) return Stage3State.Peers(_coordinator!).Keys.Order().ToArray();
    }

    private void Tick()
        => typeof(ShardCoordinator).GetMethod("Tick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_coordinator, null);

    // ---- The default worker ID is the same on every start ----

    [Theory]
    [InlineData("http://+:8080/", "BUILD01-8080")]
    [InlineData("http://*:8080", "BUILD01-8080")]
    [InlineData("http://0.0.0.0:8080/", "BUILD01-8080")]
    [InlineData("http://[::]:9000/", "BUILD01-9000")]
    [InlineData("http://worker-3.lan:8443/path/", "BUILD01-8443")]
    [InlineData("http://worker-3.lan/", "BUILD01-80")]
    public void A_worker_ID_made_without_one_is_the_machine_name_and_the_port_so_every_start_gets_the_same(string listenUrl, string expected)
    {
        Assert.Equal(expected, ClusterId.DefaultWorkerId(listenUrl, "BUILD01"));
        Assert.Equal(expected, ClusterId.DefaultWorkerId(listenUrl, "BUILD01"));
        Assert.True(ClusterId.IsValidId(expected));
    }

    [Theory]
    [InlineData("http://+:0/")]
    [InlineData("http://+:abc/")]
    [InlineData("http://+:99999/")]
    [InlineData("no scheme at all")]
    public void A_listen_address_without_a_usable_port_cannot_give_a_stable_ID_so_a_random_part_is_used(string listenUrl)
    {
        string a = ClusterId.DefaultWorkerId(listenUrl, "BUILD01");
        string b = ClusterId.DefaultWorkerId(listenUrl, "BUILD01");

        Assert.NotEqual(a, b);
        Assert.StartsWith("BUILD01-", a, StringComparison.Ordinal);
        Assert.True(ClusterId.IsValidId(a));
    }

    [Fact]
    public void A_machine_name_the_cluster_would_refuse_is_cleaned_and_cut_so_the_ID_is_valid()
    {
        string spaced = ClusterId.DefaultWorkerId("http://+:8080/", "my pc\u200b\n");
        string longName = ClusterId.DefaultWorkerId("http://+:65535/", new string('h', 400));
        string empty = ClusterId.DefaultWorkerId("http://+:8080/", "");

        Assert.Equal("my-pc--" + "-8080", spaced);
        Assert.True(ClusterId.IsValidId(spaced));
        Assert.True(ClusterId.IsValidId(longName));
        Assert.EndsWith("-65535", longName, StringComparison.Ordinal);
        Assert.Equal("worker-8080", empty);
    }

    [Fact]
    public void A_bot_without_a_worker_ID_gets_the_same_one_on_every_start_from_the_builder_and_from_the_options()
    {
        const string listen = "http://127.0.0.1:18081/";
        string expected = ClusterId.DefaultWorkerId(listen);

        string[] ids = new string[4];
        for (int i = 0; i < 2; i++)
        {
            using DiscordBot built = DiscordBot.NewBuilder().WithToken("x").WithDistributedWorker("http://127.0.0.1:1/", listen).Build();
            ids[i] = WorkerIdOf(built);
            using DiscordBot options = DiscordBot.FromOptions(new DiscordBotOptions
            {
                Token = "x",
                ShardMode = ShardMode.Distributed,
                CoordinatorUrl = "http://127.0.0.1:1/",
                WorkerListenUrl = listen,
            });
            ids[2 + i] = WorkerIdOf(options);
        }

        Assert.All(ids, id => Assert.Equal(expected, id));
        Assert.EndsWith("-18081", expected, StringComparison.Ordinal);
    }

    private static string WorkerIdOf(DiscordBot bot)
    {
        DistributedWorker worker = (DistributedWorker)typeof(DiscordBot).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bot)!;
        return worker.ProcessId;
    }

    // ---- Three crashes and restarts under one ID leave one member, and the new process is granted its lease ----

    [Fact]
    public async Task A_worker_that_crashes_and_comes_back_under_its_ID_three_times_stays_one_member_and_is_granted_each_time()
    {
        await StartAsync();

        HeartbeatReply a = await JoinAsync("w1", InstanceA);
        HeartbeatReply b = await JoinAsync("w1", InstanceB);   // A was killed: no unregister
        HeartbeatReply c = await JoinAsync("w1", InstanceC);   // B was killed too, inside DropAfter of A's death
        HeartbeatReply later = await _workers!.SendAsync("w1", InstanceC, 3);

        Assert.True(a.LeaseGranted);
        Assert.True(b.LeaseGranted);
        Assert.True(c.LeaseGranted);
        Assert.True(later.LeaseGranted);
        Assert.Equal(["w1"], Peers());
        Assert.Equal(2, later.Members.Count); // the coordinator and w1, not one entry per crash
    }

    // ---- A new ID at an address takes the address's old entry out without a majority ----

    [Fact]
    public async Task A_worker_that_comes_back_under_a_new_ID_at_its_address_replaces_the_silent_entry_and_the_cluster_keeps_running()
    {
        await StartAsync();
        const string address = "http://shared.test:8080";

        await JoinAsync("w1", InstanceA, address);
        await JoinAsync("w2", InstanceB, address);   // w1 was killed
        HeartbeatReply w3 = await JoinAsync("w3", InstanceC, address);   // w2 was killed too
        Assert.Equal(["w1", "w2", "w3"], Peers());

        // w1 and w2 stay silent past DropAfter. A majority is lost: the coordinator itself and w3 are 2 of 4.
        Stage5State.AgeHearing(_coordinator!, "w1", Timings.DropAfter + TimeSpan.FromSeconds(1));
        Stage5State.AgeHearing(_coordinator!, "w2", Timings.DropAfter + TimeSpan.FromSeconds(1));
        WorkerHeartbeat next = _workers!.Beat("w3", InstanceC, 3) with { ListenUrl = address };
        HeartbeatReply after = await _workers.SendAsync(next);

        Assert.True(w3.LeaseGranted);
        Assert.Equal(["w3"], Peers());
        Assert.True(after.LeaseGranted);
        Assert.Equal(2, after.Members.Count);
        Assert.Equal(2, Lines("now answers at its address"));
    }

    [Fact]
    public async Task An_entry_at_the_same_address_is_kept_until_it_has_been_silent_for_DropAfter()
    {
        await StartAsync();
        const string address = "http://shared.test:8080";
        await JoinAsync("w1", InstanceA, address);
        await JoinAsync("w2", InstanceB, address);

        // Silent for longer than a lease, but not for DropAfter: its shards may still run until then
        Stage5State.AgeHearing(_coordinator!, "w1", Timings.Lease + TimeSpan.FromSeconds(1));
        await _workers!.SendAsync(_workers.Beat("w2", InstanceB, 3) with { ListenUrl = address });

        Assert.Equal(["w1", "w2"], Peers());
    }

    [Fact]
    public async Task A_member_only_heard_of_through_other_workers_is_removed_when_a_live_worker_answers_at_its_address()
    {
        await StartAsync();
        SuccessionEntry[] known =
        [
            new(1, ShardCoordinator.OriginalCoordinatorId, _url, true),
            new(2, "w1", "http://w1.test:7000", false),
            new(3, "w3", "http://w3.test", false),
        ];
        HeartbeatReply first = await _workers!.SendAsync(_workers.Beat("w3", InstanceC, 1) with { KnownMembers = known.ToList() });
        Assert.Contains(first.Members, m => m.ProcessId == "w1");

        // w2 answers where w1 was listed: w1's process is gone
        HeartbeatReply second = await _workers.SendAsync(_workers.Beat("w2", InstanceB, 1) with { ListenUrl = "http://w1.test:7000" });

        Assert.DoesNotContain(second.Members, m => m.ProcessId == "w1");
        Assert.Contains(second.Members, m => m.ProcessId == "w2");
        Assert.Contains(second.Members, m => m.ProcessId == "w3");
    }

    // ---- When silent members stop the cluster, the log says so, once a minute ----

    [Fact]
    public async Task A_cluster_stopped_by_silent_members_says_which_ones_and_repeats_at_most_once_a_minute()
    {
        await StartAsync();
        await JoinAsync("w1", InstanceA);
        await JoinAsync("w2", InstanceB);   // different addresses: w1 can't be told from a live worker, so it stays
        HeartbeatReply w3 = await JoinAsync("w3", InstanceC);
        Assert.True(w3.LeaseGranted);

        // w1 and w2 crashed: silent past the quorum window (30 s), not yet past DropAfter, so w3 and the coordinator are 2 of 4
        Stage5State.AgeHearing(_coordinator!, "w1", TimeSpan.FromSeconds(40));
        Stage5State.AgeHearing(_coordinator!, "w2", TimeSpan.FromSeconds(40));
        HeartbeatReply stalled = await _workers!.SendAsync("w3", InstanceC, 3);
        Assert.False(stalled.LeaseGranted);
        Assert.Equal(["w1", "w2", "w3"], Peers()); // no majority: nobody is dropped

        await Cluster.WaitUntilAsync(() => Lines("Not heard from") == 1, TimeSpan.FromSeconds(10), () => "no line about the silent members:\n" + Details());
        string line = _log.Single(l => l.Contains("Not heard from", StringComparison.Ordinal));
        Assert.StartsWith("Warning ", line, StringComparison.Ordinal);
        Assert.Contains("2 of 4", line, StringComparison.Ordinal);
        Assert.Contains("w1, w2", line, StringComparison.Ordinal);
        Assert.DoesNotContain("w3,", line, StringComparison.Ordinal);

        // More ticks inside the minute say nothing more
        for (int i = 0; i < 5; i++) Tick();
        Assert.Equal(1, Lines("Not heard from"));

        // A minute later it says it again
        lock (Stage3State.Lock(_coordinator!))
            Stage3State.Field<ShardCoordinator>("_lastNoMajorityWarning").SetValue(_coordinator, Stage3State.HoursAgo(0.1));
        await Cluster.WaitUntilAsync(() => Lines("Not heard from") == 2, TimeSpan.FromSeconds(10), () => "no second line:\n" + Details());
        for (int i = 0; i < 5; i++) Tick();
        Assert.Equal(2, Lines("Not heard from"));
    }

    [Fact]
    public async Task One_crash_under_a_new_ID_is_dropped_while_a_majority_is_heard()
    {
        // The case that always worked (the reviewer's control): the coordinator and w2 are 2 of 3 members, so w1 is dropped
        await StartAsync();
        await JoinAsync("w1", InstanceA);
        HeartbeatReply w2 = await JoinAsync("w2", InstanceB);
        Assert.True(w2.LeaseGranted);

        Stage5State.AgeHearing(_coordinator!, "w1", Timings.DropAfter + TimeSpan.FromSeconds(1));
        await Cluster.WaitUntilAsync(() => Peers().SequenceEqual(["w2"]), TimeSpan.FromSeconds(10), () => "w1 was never dropped: " + Details());
        HeartbeatReply later = await _workers!.SendAsync("w2", InstanceB, 3);

        Assert.True(later.LeaseGranted);
        Assert.Equal(2, later.Members.Count);
    }

    [Fact]
    public async Task A_restarted_coordinator_takes_dead_members_back_from_the_survivors_lists_and_names_them_when_it_is_stuck()
    {
        // The survivors' member lists still name two processes that crashed under other IDs, at addresses nobody answers on now
        await StartAsync();
        SuccessionEntry[] known =
        [
            new(1, ShardCoordinator.OriginalCoordinatorId, _url, true),
            new(2, "w1", "http://w1.test", false),
            new(3, "w2", "http://w2.test", false),
            new(4, "w3", "http://w3.test", false),
        ];
        await _workers!.SendAsync(_workers.Beat("w3", InstanceC, 1) with { KnownMembers = known.ToList() });
        HeartbeatReply second = await _workers.SendAsync(_workers.Beat("w3", InstanceC, 2) with { KnownMembers = known.ToList() });
        Assert.False(second.LeaseGranted);
        Assert.Equal(4, second.Members.Count);

        // They have been on the list long enough to count as silent: the line names them (and not w3)
        lock (Stage3State.Lock(_coordinator!))
        {
            Dictionary<string, long> since = (Dictionary<string, long>)Stage3State.Field<ShardCoordinator>("_memberSince").GetValue(_coordinator)!;
            foreach (string id in since.Keys.ToArray()) since[id] = Stage3State.HoursAgo(1);
        }
        Tick();

        string line = _log.Single(l => l.Contains("Not heard from", StringComparison.Ordinal));
        Assert.Contains("w1, w2", line, StringComparison.Ordinal);
        Assert.DoesNotContain("w3", line.Split("Not heard from")[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_worker_that_has_only_just_joined_is_not_reported_as_silent()
    {
        await StartAsync();
        // One heartbeat: registered, no echo yet, so it doesn't count and there is no majority of 2
        HeartbeatReply first = await _workers!.SendAsync("w1", InstanceA, 1);
        Assert.False(first.LeaseGranted);

        for (int i = 0; i < 5; i++) Tick();

        Assert.Equal(0, Lines("Not heard from"));
    }

    // ---- B5-3: the coordinator's reason reaches the caller ----

    [Fact]
    public async Task A_refused_call_carries_the_coordinators_reason()
    {
        await StartAsync();

        ClusterHttpException noStart = await Assert.ThrowsAsync<ClusterHttpException>(
            () => _workers!.SendAsync(_workers.Beat("w1", InstanceA, 1) with { StartedAt = 0 }));

        Assert.Equal(HttpStatusCode.BadRequest, noStart.StatusCode);
        Assert.Contains("started_at is required", noStart.Detail, StringComparison.Ordinal);
        Assert.Contains("returned 400: ", noStart.Message, StringComparison.Ordinal);
        Assert.Contains(noStart.Detail!, noStart.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reason_is_cleaned_and_cut_before_it_is_kept()
    {
        (ShardHttpServer server, string url) = Cluster.StartServer();
        using ShardHttpServer owned = server;
        server.Map("POST", "/refuse", r => server.RespondAsync(r, 400, new HttpErrorResponse { error = "line one\r\nline\u202etwo " + new string('x', 500) }));
        server.Map("POST", "/blank", r => server.RespondAsync(r, 400, new HttpErrorResponse { error = " \n " }));
        server.Map("POST", "/nothing", r => server.RespondAsync(r, 500));

        ClusterHttpException refused = await Assert.ThrowsAsync<ClusterHttpException>(() => _client.PostAsync($"{url}/refuse", new SuccessResponse()));
        ClusterHttpException blank = await Assert.ThrowsAsync<ClusterHttpException>(() => _client.PostAsync($"{url}/blank", new SuccessResponse()));
        ClusterHttpException nothing = await Assert.ThrowsAsync<ClusterHttpException>(() => _client.PostAsync($"{url}/nothing", new SuccessResponse()));

        Assert.StartsWith("line oneline" + "two ", refused.Detail, StringComparison.Ordinal);
        Assert.Equal(ShardHttpClient.MaxDetailLength + 3, refused.Detail!.Length);
        Assert.EndsWith("...", refused.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', refused.Message);
        Assert.Null(blank.Detail);
        Assert.EndsWith("returned 400", blank.Message, StringComparison.Ordinal);
        Assert.Null(nothing.Detail);
        Assert.EndsWith("returned 500", nothing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_cluster_client_does_not_use_a_system_proxy_for_its_calls()
    {
        // The cluster's machines are called by their own addresses; the proxy settings of the environment don't apply
        Assert.False(_client.HandlerForTests.UseProxy);
    }
}

/// <summary>
/// Round 6, F3-4: a process refused only because it started before the live one with its worker ID is refused while that
/// one stays in the cluster, and is judged again when it is dropped, silent past DropAfter, unregistered or replaced.
/// </summary>
public class Stage6OlderProcessTests : IAsyncLifetime
{
    private const string OldInstance = "0123456789ABCDEF0123456789ABCDEF";
    private const string LiveInstance = "00112233445566778899AABBCCDDEEFF";
    private static readonly long OldStart = ClusterAuth.NowMs() - 600_000;
    private static readonly long LiveStart = ClusterAuth.NowMs() - 60_000;

    private static readonly ClusterTimings Timings = ClusterSteady.Timings;

    private readonly ConcurrentQueue<string> _log = new();
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private ShardCoordinator? _coordinator;
    private EchoingWorkers? _workers;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // Every disposal runs even when stopping the coordinator throws
        await Cluster.DisposeAllAsync([], _coordinator is null ? [] : [_coordinator], [_client]);
    }

    private async Task StartAsync()
    {
        NativeLogger logger = new(LogLevel.Information, m => _log.Enqueue($"{m.Level} {m.Message}"));
        (_coordinator, string url) = await Cluster.StartOriginalAsync(4, Timings, logger);
        _workers = new EchoingWorkers(_client, url);
        _url = url;
    }

    private string _url = string.Empty;

    private WorkerHeartbeat Beat(string instance, long sequence, long started) => _workers!.Beat("w", instance, sequence) with { StartedAt = started };

    [Fact]
    public async Task An_older_process_is_refused_with_a_reason_and_a_log_line_once_while_the_live_one_stays()
    {
        await StartAsync();
        await _workers!.SendAsync(Beat(LiveInstance, 1, LiveStart));

        ClusterHttpException first = await Assert.ThrowsAsync<ClusterHttpException>(() => _workers.SendAsync(Beat(OldInstance, 1, OldStart)));
        ClusterHttpException second = await Assert.ThrowsAsync<ClusterHttpException>(() => _workers.SendAsync(Beat(OldInstance, 2, OldStart)));

        Assert.Equal(HttpStatusCode.Conflict, first.StatusCode);
        Assert.Contains("started later", first.Detail, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal((LiveInstance, LiveStart), Stage5State.Held(_coordinator!, "w"));
        string[] lines = _log.Where(l => l.Contains("started before the live process", StringComparison.Ordinal)).ToArray();
        Assert.Single(lines);
        Assert.StartsWith("Warning ", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_older_process_takes_the_ID_once_the_live_one_unregisters()
    {
        await StartAsync();
        await _workers!.SendAsync(Beat(LiveInstance, 1, LiveStart));
        await _workers.SendAsync(Beat(LiveInstance, 2, LiveStart));
        await Assert.ThrowsAsync<ClusterHttpException>(() => _workers.SendAsync(Beat(OldInstance, 1, OldStart)));

        await _client.PostAsync($"{_url}/unregister", new UnregisterRequest("w", LiveInstance, 3));
        await _workers.SendAsync(Beat(OldInstance, 2, OldStart));
        // and the process that left stays refused, as an unregistered one always is
        ClusterHttpException left = await Assert.ThrowsAsync<ClusterHttpException>(() => _workers.SendAsync(Beat(LiveInstance, 4, LiveStart)));

        Assert.Equal((OldInstance, OldStart), Stage5State.Held(_coordinator!, "w"));
        Assert.Equal(HttpStatusCode.Conflict, left.StatusCode);
    }

    [Fact]
    public async Task An_older_process_takes_the_ID_when_the_live_one_has_been_silent_past_DropAfter_with_no_majority_to_drop_it()
    {
        await StartAsync();
        await _workers!.SendAsync(Beat(LiveInstance, 1, LiveStart));
        await _workers.SendAsync(Beat(LiveInstance, 2, LiveStart));
        ClusterHttpException whileAlive = await Assert.ThrowsAsync<ClusterHttpException>(() => _workers.SendAsync(Beat(OldInstance, 1, OldStart)));

        // The live process crashed. The coordinator and that one worker are all the members, so without it there is no
        // majority and nobody drops it: the restarted process (its clock was behind) must still be able to take the ID.
        Stage5State.AgeHearing(_coordinator!, "w", Timings.DropAfter + TimeSpan.FromSeconds(1));
        await _workers.SendAsync(Beat(OldInstance, 2, OldStart));

        Assert.Equal(HttpStatusCode.Conflict, whileAlive.StatusCode);
        Assert.Equal((OldInstance, OldStart), Stage5State.Held(_coordinator!, "w"));
    }

    [Fact]
    public async Task A_process_silent_for_less_than_DropAfter_still_wins_over_an_older_one()
    {
        await StartAsync();
        await _workers!.SendAsync(Beat(LiveInstance, 1, LiveStart));
        await _workers.SendAsync(Beat(LiveInstance, 2, LiveStart));
        Stage5State.AgeHearing(_coordinator!, "w", Timings.Lease + TimeSpan.FromSeconds(1));

        ClusterHttpException older = await Assert.ThrowsAsync<ClusterHttpException>(() => _workers.SendAsync(Beat(OldInstance, 1, OldStart)));

        Assert.Equal(HttpStatusCode.Conflict, older.StatusCode);
        Assert.Equal((LiveInstance, LiveStart), Stage5State.Held(_coordinator!, "w"));
    }
}

/// <summary>Round 6, B5-2: a worker reports the time its process started from the wall clock as it is now.</summary>
public class Stage6StartTimeTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<DistributedWorker> _workers = new();
    private readonly ConcurrentQueue<ShardCoordinator> _coordinators = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync(_workers, _coordinators);

    [Fact]
    public void The_start_time_follows_the_wall_clock_when_it_is_stepped_and_never_runs_ahead_of_it()
    {
        Stage6WallClock clock = new() { Offset = TimeSpan.FromHours(1) };
        FakeShardHost host = new("w1", new ShardLedger());
        using DistributedWorker worker = new(Cluster.Secret, new NativeLogger(LogLevel.Warning), "w1", "http://127.0.0.1:1/", "http://127.0.0.1:2/", host, ownsHost: false, Cluster.Fast, time: clock);

        long ahead = worker.StartedAt;
        long nowAhead = clock.GetUtcNow().ToUnixTimeMilliseconds();
        clock.Offset = TimeSpan.Zero;   // the clock is set back an hour
        long corrected = worker.StartedAt;
        long nowCorrected = clock.GetUtcNow().ToUnixTimeMilliseconds();

        Assert.InRange(ahead, nowAhead - 5_000, nowAhead);
        Assert.InRange(corrected, nowCorrected - 5_000, nowCorrected);
        Assert.InRange(ahead - corrected, TimeSpan.FromMinutes(59).TotalMilliseconds, TimeSpan.FromMinutes(61).TotalMilliseconds);
    }

    [Fact]
    public async Task A_worker_built_while_its_clock_was_an_hour_ahead_is_taken_in_once_the_clock_is_corrected()
    {
        ConcurrentQueue<string> log = new();
        NativeLogger logger = new(LogLevel.Information, m => log.Enqueue($"{m.Level} {m.Message}"));
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(2, Cluster.Fast, logger);
        _coordinators.Enqueue(coordinator);
        Stage6WallClock clock = new() { Offset = TimeSpan.FromHours(1) };
        FakeShardHost host = new("w1", new ShardLedger());
        (DistributedWorker worker, _) = await Cluster.StartOnFreePortAsync(
            u => new DistributedWorker(Cluster.Secret, logger, "w1", u, url, host, ownsHost: false, Cluster.Fast, time: clock), w => w.StartAsync());
        _workers.Enqueue(worker);

        // The coordinator refuses a start time in the future, and says why; the worker's log has the reason
        await Cluster.WaitUntilAsync(() => log.Any(l => l.Contains("started_at is required", StringComparison.Ordinal)), TimeSpan.FromSeconds(10), () => "the worker never logged the coordinator's reason:\n" + string.Join("\n", log.TakeLast(20)));
        Assert.Equal((null, 0L), Stage5State.Held(coordinator, "w1"));

        clock.Offset = TimeSpan.Zero;
        await Cluster.WaitUntilAsync(() => Stage5State.Held(coordinator, "w1").Instance is not null, TimeSpan.FromSeconds(10), () => "the coordinator never took the worker in after the clock was corrected:\n" + string.Join("\n", log.TakeLast(20)));
    }
}

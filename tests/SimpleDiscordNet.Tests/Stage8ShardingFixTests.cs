using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round 8, S-1: a worker's shard limit (<see cref="PeerNode.MaxShards"/>) also holds for shards already assigned to its
/// ID. No test waits for time: the startup wait is ended by hand and the replaced process's hold is far longer than the test.
/// </summary>
public class Stage8ShardLimitTests : IAsyncLifetime
{
    private const string InstanceA = "0123456789ABCDEF0123456789ABCDEF";
    private const string InstanceB = "00112233445566778899AABBCCDDEEFF";

    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private ShardCoordinator? _coordinator;
    private EchoingWorkers? _workers;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync([], _coordinator is null ? [] : [_coordinator], [_client]);

    private async Task StartAsync()
    {
        string url;
        (_coordinator, url) = await Cluster.StartOriginalAsync(4, ClusterSteady.Timings, new NativeLogger(LogLevel.Warning));
        _workers = new EchoingWorkers(_client, url);
        await Stage3State.EndGraceAsync(_coordinator);
    }

    private WorkerHeartbeat Beat(string id, string instance, long sequence, int? limit, params int[] running)
        => _workers!.Beat(id, instance, sequence, running) with { MaxShards = limit };

    private int[] Assigned(string id)
    {
        lock (Stage3State.Lock(_coordinator!)) return Stage3State.Peers(_coordinator!)[id].GetShardsSnapshot().Order().ToArray();
    }

    [Fact]
    public async Task A_limit_lowered_on_a_worker_that_runs_more_takes_the_highest_shards_back_and_another_worker_gets_them()
    {
        await StartAsync();
        await _workers!.SendAsync(Beat("a", InstanceA, 1, null, 0, 1, 2, 3));
        HeartbeatReply before = await _workers.SendAsync(Beat("a", InstanceA, 2, null, 0, 1, 2, 3));

        HeartbeatReply lowered = await _workers.SendAsync(Beat("a", InstanceA, 3, 1, 0, 1, 2, 3));

        Assert.Equal(new[] { 0, 1, 2, 3 }, before.Shards);
        Assert.True(lowered.LeaseGranted);
        Assert.Equal(new[] { 0 }, lowered.Shards);   // the old code kept telling a to run all four
        Assert.Equal(new[] { 0 }, Assigned("a"));

        // b joins and is assigned what a gave up; it is told to start them once a reports them stopped
        await _workers.SendAsync(Beat("b", InstanceB, 1, null));
        HeartbeatReply stillRunningAtA = await _workers.SendAsync(Beat("b", InstanceB, 2, null));
        await _workers.SendAsync(Beat("a", InstanceA, 4, 1, 0));
        HeartbeatReply afterA = await _workers.SendAsync(Beat("b", InstanceB, 3, null));

        Assert.Empty(stillRunningAtA.Shards);
        Assert.Equal(new[] { 1, 2, 3 }, afterA.Shards.Order());
    }

    [Fact]
    public async Task Shards_the_worker_does_not_report_running_are_taken_back_first()
    {
        await StartAsync();
        // a joins running shard 0 only, and (the startup wait being over) is assigned the unassigned 1, 2 and 3 as well
        await _workers!.SendAsync(Beat("a", InstanceA, 1, null, 0));
        Assert.Equal(new[] { 0, 1, 2, 3 }, Assigned("a"));

        HeartbeatReply lowered = await _workers.SendAsync(Beat("a", InstanceA, 2, 2, 0));

        Assert.Equal(new[] { 0, 1 }, Assigned("a"));   // not running: 3 and 2 go first, the running 0 stays
        Assert.Equal(new[] { 0, 1 }, lowered.Shards.Order());
    }

    [Fact]
    public async Task A_running_shard_is_kept_over_a_lower_numbered_one_that_is_not_running()
    {
        await StartAsync();
        await _workers!.SendAsync(Beat("a", InstanceA, 1, null, 3));
        Assert.Equal(new[] { 0, 1, 2, 3 }, Assigned("a"));

        await _workers.SendAsync(Beat("a", InstanceA, 2, 1, 3));

        Assert.Equal(new[] { 3 }, Assigned("a"));
    }

    [Fact]
    public async Task A_worker_that_joins_running_more_than_its_limit_is_given_only_its_limit()
    {
        await StartAsync();

        await _workers!.SendAsync(Beat("a", InstanceA, 1, 2, 0, 1, 2, 3));
        HeartbeatReply reply = await _workers.SendAsync(Beat("a", InstanceA, 2, 2, 0, 1, 2, 3));

        Assert.Equal(new[] { 0, 1 }, Assigned("a"));   // the old code adopted all four it ran
        Assert.Equal(new[] { 0, 1 }, reply.Shards.Order());
    }

    [Fact]
    public async Task A_restarted_worker_with_a_lower_limit_keeps_no_more_assigned_than_its_limit()
    {
        await StartAsync();
        await _workers!.SendAsync(Beat("w1", InstanceA, 1, null, 0, 1, 2, 3));
        await _workers.SendAsync(Beat("w1", InstanceA, 2, null, 0, 1, 2, 3));
        Assert.Equal(new[] { 0, 1, 2, 3 }, Assigned("w1"));

        // The same ID, a new process, a lower limit: the old process's shards are held for it (DropAfter is 120 s here), so
        // the new one is told none yet, and no more than its limit stays assigned to it
        HeartbeatReply reply = await _workers.SendAsync(Beat("w1", InstanceB, 1, 1));

        Assert.Single(Assigned("w1"));
        Assert.Empty(reply.Shards);
    }

    [Fact]
    public async Task A_worker_without_a_limit_or_within_it_keeps_every_shard()
    {
        await StartAsync();
        await _workers!.SendAsync(Beat("a", InstanceA, 1, 4, 0, 1, 2, 3));
        HeartbeatReply reply = await _workers.SendAsync(Beat("a", InstanceA, 2, 4, 0, 1, 2, 3));

        Assert.Equal(new[] { 0, 1, 2, 3 }, reply.Shards.Order());
    }
}

/// <summary>Round 8, S-2: a reset time from the gateway that is out of range is cut, not thrown on.</summary>
public class Stage8SessionStartLimitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(long.MaxValue / 2)]
    [InlineData(3_000_000_000_000_000L)]
    public void A_reset_after_beyond_what_a_time_can_hold_is_cut_to_seven_days(long resetAfter)
    {
        SessionStartTracker tracker = new();

        tracker.Update(new SessionStartLimitResponse { Total = 1000, Remaining = 900, ResetAfter = resetAfter, MaxConcurrency = 1 }, Now);

        Assert.Equal(Now.AddDays(7), tracker.Snapshot(Now)!.ResetsAt);
    }

    [Fact]
    public void A_negative_reset_after_is_the_time_it_was_read_and_a_day_is_kept_as_it_is()
    {
        SessionStartTracker tracker = new();

        tracker.Update(new SessionStartLimitResponse { Total = 1000, Remaining = 900, ResetAfter = -5, MaxConcurrency = 1 }, Now);
        Assert.Equal(Now, tracker.Snapshot(Now.AddMinutes(-1))!.ResetsAt);

        tracker.Update(new SessionStartLimitResponse { Total = 1000, Remaining = 900, ResetAfter = 86_400_000, MaxConcurrency = 1 }, Now);
        Assert.Equal(Now.AddDays(1), tracker.Snapshot(Now)!.ResetsAt);
    }
}

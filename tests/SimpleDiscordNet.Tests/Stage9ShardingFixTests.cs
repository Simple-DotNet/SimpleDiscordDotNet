using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round 9, S-1: the shards a worker was granted and never reported are held for it for
/// <see cref="ClusterTimings.DropAfter"/> after the grant, not only for the lease: a worker cut off right after a grant
/// stops them only after its lease ends, at its next lease-guard check, and stopping takes time. No test waits: time is
/// moved by hand with <see cref="Stage5State.AgeHearing"/>, and the timings (lease 60 s, DropAfter 120 s) are far longer
/// than the test.
/// </summary>
public class Stage9GrantedHoldTests : IAsyncLifetime
{
    private const string InstanceA = "0123456789ABCDEF0123456789ABCDEF";
    private const string InstanceB = "00112233445566778899AABBCCDDEEFF";

    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private ShardCoordinator? _coordinator;
    private string _url = string.Empty;
    private EchoingWorkers? _workers;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync([], _coordinator is null ? [] : [_coordinator], [_client]);

    private async Task StartAsync()
    {
        (_coordinator, _url) = await Cluster.StartOriginalAsync(4, ClusterSteady.Timings, new NativeLogger(LogLevel.Warning));
        await Stage3State.EndGraceAsync(_coordinator);
        _workers = new EchoingWorkers(_client, _url);
    }

    [Fact]
    public async Task A_shard_granted_to_a_cut_off_worker_is_not_given_to_another_before_DropAfter()
    {
        await StartAsync();

        // a joins and is granted every shard; its heartbeats report none, because it starts them only on a reply
        await _workers!.SendAsync("a", InstanceA, 1);
        HeartbeatReply grant = await _workers.SendAsync("a", InstanceA, 2);
        Assert.True(grant.LeaseGranted);
        Assert.Equal(new[] { 0, 1, 2, 3 }, grant.Shards.Order());

        // a is cut off right after, 20 s pass; b joins and the new-worker rebalance takes the last shards off a
        Stage5State.AgeHearing(_coordinator!, "a", TimeSpan.FromSeconds(20));
        await _workers.SendAsync("b", InstanceB, 1);
        HeartbeatReply early = await _workers.SendAsync("b", InstanceB, 2);

        // 41 s more: a's grant is 61 s old, one second past its 60 s lease, and a may only now be stopping
        Stage5State.AgeHearing(_coordinator!, "a", TimeSpan.FromSeconds(41));
        HeartbeatReply atLeaseEnd = await _workers.SendAsync("b", InstanceB, 3);

        // 59 s more: 120 s since the grant, DropAfter has passed. The coordinator's own tick hands the held shards
        // over; wait for it, or the heartbeat reply and the state read below can be a tick apart
        Stage5State.AgeHearing(_coordinator!, "a", TimeSpan.FromSeconds(59));
        await WaitForAssignedAsync(_coordinator!, "b", 4);
        HeartbeatReply afterDropAfter = await _workers.SendAsync("b", InstanceB, 4);

        List<int> movedToB;
        lock (Stage3State.Lock(_coordinator!)) movedToB = Stage3State.Peers(_coordinator!)["b"].GetShardsSnapshot().ToList();
        Assert.NotEmpty(movedToB);   // the shards were b's to be given: without that the empty replies below prove nothing
        Assert.True(early.LeaseGranted);
        Assert.Empty(early.Shards);
        Assert.True(atLeaseEnd.LeaseGranted);   // a coordinator without a majority gives nothing, so the next line would pass for the wrong reason
        Assert.Empty(atLeaseEnd.Shards);        // the old code gave b its shards here, at the end of a's lease
        Assert.True(afterDropAfter.LeaseGranted);
        Assert.Equal(movedToB.Order(), afterDropAfter.Shards.Order());   // control: they are given once the hold has ended
    }

    private static async Task WaitForAssignedAsync(ShardCoordinator coordinator, string processId, int count)
    {
        for (int attempt = 0; attempt < 500; attempt++)
        {
            if (Stage5State.Assigned(coordinator, processId).Length >= count) return;
            await Task.Delay(20);
        }
        Assert.Fail($"Worker {processId} wasn't assigned {count} shards within 10 seconds.");
    }

    [Fact]
    public async Task The_cluster_state_keeps_a_grant_for_DropAfter()
    {
        await StartAsync();
        await _workers!.SendAsync("a", InstanceA, 1);
        await _workers.SendAsync("a", InstanceA, 2);

        // 90 s after the grant: past the 60 s lease, inside DropAfter (120 s)
        Stage5State.AgeHearing(_coordinator!, "a", TimeSpan.FromSeconds(90));
        ClusterState? state = await _client.GetAsync<ClusterState>($"{_url}/cluster");
        PeerNodeState a = Assert.Single(state!.Nodes, n => n.ProcessId == "a");
        Assert.Equal(new[] { 0, 1, 2, 3 }, a.GrantedShards!.Order());   // the old code dropped them from the state at 60 s
    }

    [Fact]
    public void A_grant_is_reported_until_the_time_given_has_passed()
    {
        PeerNode peer = new("a", "http://a.test");
        peer.RecordGrant([1, 2]);
        Assert.Equal(new[] { 1, 2 }, peer.GrantedWithin(TimeSpan.FromMinutes(1)));

        Stage3State.Field<PeerNode>("_grantedAt").SetValue(peer, Stage3State.HoursAgo(90.0 / 3600));   // 90 s ago
        Assert.Empty(peer.GrantedWithin(TimeSpan.FromSeconds(60)));
        Assert.Equal(new[] { 1, 2 }, peer.GrantedWithin(TimeSpan.FromSeconds(120)));
        Assert.Equal(new[] { 1, 2 }, peer.ToState(TimeSpan.FromSeconds(120)).GrantedShards!);
        Assert.Empty(peer.ToState(TimeSpan.FromSeconds(60)).GrantedShards!);
    }
}

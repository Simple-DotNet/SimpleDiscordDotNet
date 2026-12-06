using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Serialization;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using SimpleDiscordNet.Web;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>R2-P2 item 2: a shard's login (IDENTIFY) tells the identify limiter when it really went out.</summary>
public class Stage2IdentifySentTests
{
    [Fact]
    public async Task A_login_sent_late_after_its_turn_pushes_the_next_turn_back_end_to_end()
    {
        using FakeGateway server = new();
        Stage2SplitClock clock = new();
        IdentifyRateLimiter limiter = new(maxConcurrency: 1, clock);
        int logins = 0;
        using ShardManager manager = new("token", DiscordIntents.Guilds, Json.Options, new NativeLogger(LogLevel.Warning),
            addresses: DiscordAddresses.Resolve(null, $"ws://127.0.0.1:{server.Uri.Port}", useProxy: false));
        typeof(ShardManager).GetField("_identifyLimiter", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, limiter);
        manager.ShardCreated += shard => shard.Gateway.Identifying += () => Interlocked.Increment(ref logins);

        await manager.StartShardAsync(0, 1).WaitAsync(TimeSpan.FromSeconds(30)); // bounded: a hang fails the test

        // First connection: the turn is taken when HELLO arrives (at T) and the login goes out at once; next turn T+5s
        FakeConnection first = await server.NextConnectionAsync();
        await first.HelloAsync();
        await first.ReceiveOpAsync(2);
        await Cluster.WaitUntilAsync(() => Volatile.Read(ref logins) == 1, TimeSpan.FromSeconds(10), () => "the first login wasn't sent");

        // The session ends before READY, so the shard connects again and logs in fresh: it takes its turn (T+5s, now)
        // before its socket opens, and that socket's HELLO comes 3 s later, as on a slow connect
        clock.Advance(TimeSpan.FromSeconds(5));
        await first.CloseAsync(4000);
        FakeConnection second = await server.NextConnectionAsync();
        clock.Advance(TimeSpan.FromSeconds(3));
        await second.HelloAsync();
        await second.ReceiveOpAsync(2);
        await Cluster.WaitUntilAsync(() => Volatile.Read(ref logins) == 2, TimeSpan.FromSeconds(10), () => "the second login wasn't sent");

        // The next turn is 5 s after that login went out (T+13s), not 5 s after its turn (T+10s): 5 s from now, not 2 s
        Assert.Equal(TimeSpan.FromSeconds(5), limiter.RemainingWait);
    }

    [Fact]
    public async Task The_gateway_reports_a_written_login_with_its_shard_id()
    {
        using FakeGateway server = new();
        ConcurrentQueue<int> sent = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, shardId: 3, totalShards: 4, gatewayUri: server.Uri, useProxy: false,
            identifyGate: (_, _) => Task.CompletedTask, identifySent: sent.Enqueue);

        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)); // bounded: a hang fails the test
        FakeConnection connection = await server.NextConnectionAsync();
        await connection.HelloAsync();
        await connection.ReceiveOpAsync(2);

        await Cluster.WaitUntilAsync(() => !sent.IsEmpty, TimeSpan.FromSeconds(10), () => "the written login wasn't reported");
        Assert.Equal(new[] { 3 }, sent);
    }

    [Fact]
    public async Task A_login_whose_send_fails_is_not_reported_as_sent()
    {
        using FakeGateway server = new();
        int sent = 0, identifying = 0;
        bool? cancelledAtSend = null;
        WebSocket? replaced = null;
        ConcurrentQueue<Exception> errors = new();
        GatewayClient? gateway = null;
        gateway = new GatewayClient("token", DiscordIntents.Guilds, Json.Options, shardId: 0, totalShards: 1, gatewayUri: server.Uri, useProxy: false,
            identifyGate: (_, ct) =>
            {
                // While this login waits for its turn, the socket it will be written to starts failing every send. The
                // token isn't cancelled and the receive loop notices nothing, so the login goes on to the send itself.
                FieldInfo wsField = typeof(GatewayClient).GetField("_ws", BindingFlags.Instance | BindingFlags.NonPublic)!;
                // The real socket the client opened is no longer reachable from it once replaced: kept to dispose at the end.
                // This runs again when the connection is opened again (a fresh login takes its turn first), when the field
                // holds a fake already, so only the first call keeps the socket.
                replaced ??= (WebSocket)wsField.GetValue(gateway)!;
                wsField.SetValue(gateway, new FailingSendSocket());
                cancelledAtSend = ct.IsCancellationRequested;
                return Task.CompletedTask;
            },
            identifySent: _ => Interlocked.Increment(ref sent));
        using GatewayClient owned = gateway;
        gateway.Identifying += () => Interlocked.Increment(ref identifying);
        gateway.Error += (_, ex) => errors.Enqueue(ex);

        try
        {
            await gateway.ConnectAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)); // bounded: a hang fails the test
            FakeConnection connection = await server.NextConnectionAsync();
            GatewayFrameLog log = GatewayFrameLog.Start(connection);
            await connection.HelloAsync();
            // The failed login is reported, its socket aborted and the connection opened again: the attempt has finished
            await Cluster.WaitUntilAsync(() => errors.Any(e => e.Message == FailingSendSocket.Failure), TimeSpan.FromSeconds(10), () => "the send never failed");
            await log.Closed.WaitAsync(TimeSpan.FromSeconds(10));
            await server.NextConnectionAsync();

            Assert.False(cancelledAtSend);
            Assert.Equal(0, Volatile.Read(ref sent));
            Assert.Equal(0, Volatile.Read(ref identifying));
            Assert.DoesNotContain(2, log.SeenOps());
        }
        finally
        {
            replaced?.Dispose();
        }
    }

    /// <summary>A socket that looks open and fails every send.</summary>
    private sealed class FailingSendSocket : WebSocket
    {
        public const string Failure = "test: the send failed";
        // A different text, so a test waiting for Failure isn't satisfied by a failed read
        public const string ReceiveFailure = "test: the read failed";

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.FromException<WebSocketReceiveResult>(new WebSocketException(ReceiveFailure));
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => Task.FromException(new WebSocketException(Failure));
        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => ValueTask.FromException(new WebSocketException(Failure));
    }
}

/// <summary>R2-P2 item 3: a handoff carries the shards held for a replaced worker process, and refuses that process.</summary>
public class Stage2HandoffHoldTests : IAsyncLifetime
{
    private const string InstanceX = "0123456789ABCDEF0123456789ABCDEF";
    private const string InstanceY = "FEDCBA9876543210FEDCBA9876543210";

    // A lease far longer than the test, so only the replaced process's unregister can free its shards
    private static readonly ClusterTimings Timings = Cluster.Fast with
    {
        QuorumWindow = TimeSpan.FromSeconds(30), // heartbeats are sent by hand: a pause must not drop a member from the majority
        Lease = TimeSpan.FromMinutes(5),
        DropAfter = TimeSpan.FromMinutes(6),
        StartupGrace = TimeSpan.FromMinutes(7)
    };

    private readonly ConcurrentQueue<string> _log = new();
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private readonly ConcurrentQueue<ShardCoordinator> _coordinators = new();
    private readonly ConcurrentQueue<IDisposable> _other = new();

    private NativeLogger Logger => new(LogLevel.Information, m => _log.Enqueue($"{m.Level} {m.Message}"));

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync([], _coordinators, [.. _other, _client]);

    [Fact]
    public async Task A_coordinator_handed_the_cluster_keeps_holding_a_replaced_processs_shards_until_it_unregisters()
    {
        // The original's server is bound first, on a port tried again if taken, so its address is known; it answers 404
        // (no coordinator yet) until the original starts on it below, which the temporary coordinator treats as away
        (ShardHttpServer oServer, string originalUrl) = Cluster.OnFreePort(u => new ShardHttpServer(u, Cluster.Secret, Logger), s => s.Start());
        _other.Enqueue(oServer);
        // A temporary coordinator, started while the original was away; it hands back as soon as the original answers
        (ShardHttpServer tServer, string tUrl) = Cluster.StartServer(Logger);
        _other.Enqueue(tServer);
        ShardCoordinator temporary = new(new CoordinatorSetup
        {
            Server = tServer, OwnsServer = false, Client = new ShardHttpClient(Cluster.Secret), OwnsClient = true, Id = "t", Url = tUrl,
            Logger = Logger, IsOriginal = false, OriginalUrl = originalUrl, Term = 1, TotalShards = 4, Timings = Timings,
            Members = [new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, originalUrl, true)],
        });
        _coordinators.Enqueue(temporary);
        await temporary.StartAsync();

        // Process X of worker a runs every shard there; then a new process Y takes a's ID while X may still run them
        EchoingWorkers atTemporary = new(_client, tUrl);
        await atTemporary.SendAsync("a", InstanceX, 1, 0, 1, 2, 3);
        HeartbeatReply x = await atTemporary.SendAsync("a", InstanceX, 2, 0, 1, 2, 3);
        await atTemporary.SendAsync("a", InstanceY, 1);
        HeartbeatReply yThere = await atTemporary.SendAsync("a", InstanceY, 2);

        // The original comes back on its address and is handed the cluster
        ShardCoordinator original = new(new CoordinatorSetup
        {
            Server = oServer, OwnsServer = false, Client = new ShardHttpClient(Cluster.Secret), OwnsClient = true,
            Id = ShardCoordinator.OriginalCoordinatorId, Url = originalUrl, Logger = Logger, TotalShards = 4, Timings = Timings,
        });
        _coordinators.Enqueue(original);
        await original.StartAsync();
        ClusterState? state = null;
        await Cluster.WaitUntilAsync(async () =>
        {
            state = await _client.GetAsync<ClusterState>($"{originalUrl}/cluster");
            return state!.Nodes.Any(n => n.ProcessId == "a");
        }, TimeSpan.FromSeconds(10), () => string.Join("\n", _log));

        // Y reports to the original (its second heartbeat echoes a token the original issued); a heartbeat of X, held back
        // on the way, arrives late; then X stops its shards and unregisters
        EchoingWorkers atOriginal = new(_client, originalUrl);
        await atOriginal.SendAsync("a", InstanceY, 3);
        HeartbeatReply held = await atOriginal.SendAsync("a", InstanceY, 4);
        ClusterHttpException stale = await Assert.ThrowsAsync<ClusterHttpException>(() => atOriginal.SendAsync("a", InstanceX, 3, 0, 1, 2, 3));
        await _client.PostAsync($"{originalUrl}/unregister", new UnregisterRequest("a", InstanceX, 4));
        HeartbeatReply freed = await atOriginal.SendAsync("a", InstanceY, 5);

        Assert.Equal(new[] { 0, 1, 2, 3 }, x.Shards);
        Assert.True(yThere.LeaseGranted);
        Assert.Empty(yThere.Shards); // held for X there
        Assert.True(held.LeaseGranted);
        Assert.Empty(held.Shards); // and still held for X after the handoff
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode); // X can't take a's place back
        Assert.Equal(new[] { 0, 1, 2, 3 }, freed.Shards);
    }

    [Fact]
    public async Task A_handoff_older_than_what_the_original_heard_still_passes_on_a_replaced_processs_hold()
    {
        (ShardCoordinator original, string url) = await Cluster.StartOriginalAsync(4, Timings, Logger);
        _coordinators.Enqueue(original);
        EchoingWorkers workers = new(_client, url);
        await workers.SendAsync("a", InstanceY, 10, 0, 1, 2, 3);
        HeartbeatReply before = await workers.SendAsync("a", InstanceY, 11, 0, 1, 2, 3);

        // The temporary coordinator's view of a is older (sequence 5), but it saw an earlier process X replaced while X
        // may still run shards 2 and 3
        CoordinatorHandoffData handoff = new(
            Term: 1, FromCoordinatorId: "w9", TotalShards: 4, MaxConcurrency: 1,
            Members: [new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, "http://old", true), new SuccessionEntry(2, "a", "http://a.test", false)],
            Peers: [new PeerNodeState("a", "http://a.test", [0, 1, 2, 3], [0, 1], null, 0, null, Instance: InstanceY, Sequence: 5,
                Replaced: [new ReplacedProcessState(InstanceX, 4, [2, 3], 60_000)])],
            FromInstance: Cluster.TestInstance, Sequence: Cluster.NextSequence());
        CoordinatorHandoffReply? taken = await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{url}/coordinator/handoff", handoff);

        HeartbeatReply held = await workers.SendAsync("a", InstanceY, 12, 0, 1);
        ClusterHttpException stale = await Assert.ThrowsAsync<ClusterHttpException>(() => workers.SendAsync("a", InstanceX, 5, 2, 3));
        await _client.PostAsync($"{url}/unregister", new UnregisterRequest("a", InstanceX, 6));
        HeartbeatReply freed = await workers.SendAsync("a", InstanceY, 13, 0, 1);

        Assert.Equal(new[] { 0, 1, 2, 3 }, before.Shards);
        Assert.True(taken!.Accepted);
        Assert.True(held.LeaseGranted);
        Assert.Equal(new[] { 0, 1 }, held.Shards);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(new[] { 0, 1, 2, 3 }, freed.Shards);
    }

    [Fact]
    public void A_replaced_process_hold_goes_through_the_handoff_json_and_lasts_at_most_the_hold_given()
    {
        PeerNodeState state = new("a", "http://a.test", [0, 1], [], null, 0, null, Instance: InstanceY, Sequence: 5,
            Replaced:
            [
                new ReplacedProcessState(InstanceX, 4, [0, 1], 86_400_000), // a day: cut to the hold given (the coordinator gives DropAfter)
                new ReplacedProcessState(InstanceY, 3, [2], 60_000),        // the process a is now: skipped
                new ReplacedProcessState("not hex", 2, [3], 60_000),        // kept as a merged entry, which no unregister ends
                new ReplacedProcessState(InstanceX, 1, [], 60_000),         // nothing held
            ]);
        string json = JsonSerializer.Serialize(state, DiscordJsonContext.Default.PeerNodeState);
        PeerNodeState read = JsonSerializer.Deserialize(json, DiscordJsonContext.Default.PeerNodeState)!;

        PeerNode peer = PeerNode.FromState(read, TimeSpan.FromSeconds(30), totalShards: 4);
        List<ReplacedProcessState> held = peer.ToState(TimeSpan.FromSeconds(30)).Replaced!;

        Assert.NotNull(DiscordJsonContext.Default.GetTypeInfo(typeof(ReplacedProcessState))); // source-generated, for AOT
        Assert.Contains("\"replaced\":[", json);
        Assert.Equal(2, held.Count);
        ReplacedProcessState x = held.Single(r => r.Instance == InstanceX);
        Assert.Equal(new[] { 0, 1 }, x.Shards);
        Assert.Equal(4, x.Sequence);
        Assert.InRange(x.MillisLeft, 1, 30_000);
        Assert.Contains(held, r => r.Instance is null && r.Shards.SequenceEqual([3]));
        Assert.Equal(new[] { 0, 1, 3 }, peer.HeldByReplaced().Order());
        Assert.False(peer.ReleaseReplaced(InstanceX, 4)); // only an unregister newer than X's last message ends it
        Assert.True(peer.ReleaseReplaced(InstanceX, 5));
        Assert.Equal(new[] { 3 }, peer.HeldByReplaced());
    }
}

/// <summary>R2-P2 item 4: the cluster server's key-exchange limit counts an IPv6 /64 as one address.</summary>
public class Stage2HelloLimitTests
{
    private static IPAddress? Key(string address) => WebServer.AddressOf(new IPEndPoint(IPAddress.Parse(address), 50000));

    [Fact]
    public void Key_exchanges_from_one_ipv6_address_use_up_the_allowance_of_its_whole_64()
    {
        ShardHttpServer.HelloLimit limit = new();
        const long now = 1_000_000;

        bool burstAllowed = Enumerable.Range(0, ShardHttpServer.HelloBurst).All(_ => limit.TryTake(Key("2001:db8::1"), now));
        bool sameNetwork = limit.TryTake(Key("2001:db8::2"), now);
        bool otherNetwork = limit.TryTake(Key("2001:db8:0:1::1"), now);
        bool laterOnSameNetwork = limit.TryTake(Key("2001:db8::ffff"), now + ShardHttpServer.HelloRefillMs);

        Assert.True(burstAllowed);
        Assert.False(sameNetwork);
        Assert.True(otherNetwork);
        Assert.True(laterOnSameNetwork); // one more after a refill period
    }

    [Fact]
    public void An_ipv4_mapped_address_counts_as_its_ipv4_address()
    {
        ShardHttpServer.HelloLimit limit = new();
        const long now = 1_000_000;

        bool burstAllowed = Enumerable.Range(0, ShardHttpServer.HelloBurst).All(_ => limit.TryTake(Key("192.0.2.7"), now));
        bool mapped = limit.TryTake(Key("::ffff:192.0.2.7"), now);
        bool neighbour = limit.TryTake(Key("192.0.2.8"), now);

        Assert.True(burstAllowed);
        Assert.False(mapped);
        Assert.True(neighbour); // IPv4 addresses are counted one by one
    }
}

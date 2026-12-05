using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

internal static class Cluster
{
    public static readonly string Secret = ClusterAuth.DeriveSecret("bot-token");

    /// <summary>Fast timings for tests. They pass the same checks as the defaults: grace after quorum window plus lease, drop after lease.</summary>
    public static readonly ClusterTimings Fast = new()
    {
        HeartbeatInterval = TimeSpan.FromMilliseconds(50),
        RequestTimeout = TimeSpan.FromMilliseconds(500),
        SearchAfter = TimeSpan.FromMilliseconds(400),
        SearchInterval = TimeSpan.FromMilliseconds(100),
        QuorumWindow = TimeSpan.FromMilliseconds(500),
        Lease = TimeSpan.FromMilliseconds(1000),
        DropAfter = TimeSpan.FromMilliseconds(2500),
        StartupGrace = TimeSpan.FromMilliseconds(2200),
        OriginalProbeInterval = TimeSpan.FromMilliseconds(100),
        BalanceInterval = TimeSpan.FromHours(1),
        BalanceCooldown = TimeSpan.FromHours(1),
        StepDownLinger = TimeSpan.FromMilliseconds(500)
    };

    public static string FreeUrl()
    {
        TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return $"http://localhost:{port}";
    }

    public static ShardCoordinator Original(string url, int shards, ClusterTimings timings, NativeLogger logger) => new(new CoordinatorSetup
    {
        Server = new ShardHttpServer(url, Secret, logger),
        OwnsServer = true,
        Client = new ShardHttpClient(Secret),
        OwnsClient = true,
        Id = ShardCoordinator.OriginalCoordinatorId,
        Url = url,
        Logger = logger,
        TotalShards = shards,
        Timings = timings
    });

    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> because)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout) Assert.Fail($"Timed out after {timeout.TotalSeconds:F1}s: {because()}");
            await Task.Delay(20);
        }
    }

    public static WorkerHeartbeat Heartbeat(string id, long term = 0, int total = 0, params int[] running)
        => new(id, $"http://{id}.test", term, null, running.ToList(), total, [], new WorkerMetrics(0, 0, []));
}

/// <summary>
/// Records which fake host runs each shard, and every time a shard was started while another host ran it.
/// </summary>
internal sealed class ShardLedger
{
    private readonly object _lock = new();
    private readonly Dictionary<int, FakeShardHost> _owners = [];
    private readonly List<string> _problems = [];
    private int _stops;

    public void Started(int shardId, FakeShardHost host)
    {
        lock (_lock)
        {
            if (_owners.TryGetValue(shardId, out FakeShardHost? owner) && !ReferenceEquals(owner, host))
                _problems.Add($"shard {shardId} started on {host.Name} while {owner.Name} ran it");
            _owners[shardId] = host;
        }
    }

    public void Stopped(int shardId, FakeShardHost host)
    {
        lock (_lock)
        {
            _stops++;
            if (_owners.TryGetValue(shardId, out FakeShardHost? owner) && ReferenceEquals(owner, host))
                _owners.Remove(shardId);
        }
    }

    public int[] Running { get { lock (_lock) return _owners.Keys.Order().ToArray(); } }
    public int Stops { get { lock (_lock) return _stops; } }
    public string[] Problems { get { lock (_lock) return _problems.ToArray(); } }

    public string Describe()
    {
        lock (_lock)
            return string.Join("; ", _owners.GroupBy(o => o.Value.Name).Select(g => $"{g.Key}: [{string.Join(",", g.Select(x => x.Key).Order())}]"));
    }
}

internal sealed class FakeShardHost(string name, ShardLedger ledger) : IShardHost
{
    private readonly ConcurrentDictionary<int, byte> _running = new();

    public string Name { get; } = name;
    public int MaxConcurrency { get; private set; }

    public int[] GetShardIds() => _running.Keys.ToArray();
    public ShardInfo[] GetAllShardInfos() => [];

    public Task StartAsync(int shardId, int totalShards, CancellationToken ct)
    {
        if (!_running.TryAdd(shardId, 0)) throw new InvalidOperationException($"Shard {shardId} is already running");
        ledger.Started(shardId, this);
        return Task.CompletedTask;
    }

    public Task StopShardAsync(int shardId)
    {
        if (_running.TryRemove(shardId, out _)) ledger.Stopped(shardId, this);
        return Task.CompletedTask;
    }

    public async Task StopAllAsync()
    {
        foreach (int shardId in _running.Keys.ToArray()) await StopShardAsync(shardId);
    }

    public void SetMaxConcurrency(int maxConcurrency) => MaxConcurrency = maxConcurrency;
}

public class ClusterAuthTests : IDisposable
{
    private readonly string _url = Cluster.FreeUrl();
    private readonly ShardHttpServer _server;

    public ClusterAuthTests()
    {
        _server = new ShardHttpServer(_url, Cluster.Secret);
        _server.Map("GET", "/health", r => _server.RespondAsync(r, 200, new SuccessResponse { success = true }));
        _server.Map("POST", "/echo", r => _server.RespondAsync(r, 200, _server.ReadJson<UnregisterRequest>(r)));
        _server.Start();
    }

    public void Dispose() => _server.Dispose();

    private HttpRequestMessage Signed(HttpMethod method, string path, string signedBody, string? sentBody = null, long? timeMs = null, string? nonce = null)
    {
        byte[] key = ClusterAuth.KeyFromSecret(Cluster.Secret);
        long time = timeMs ?? ClusterAuth.NowMs();
        nonce ??= ClusterAuth.NewNonce();
        HttpRequestMessage request = new(method, _url + path);
        request.Headers.Add(ClusterAuth.TimeHeader, time.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(ClusterAuth.NonceHeader, nonce);
        request.Headers.Add(ClusterAuth.SignatureHeader, ClusterAuth.SignRequest(key, method.Method, path, time, nonce, Encoding.UTF8.GetBytes(signedBody)));
        if (method != HttpMethod.Get) request.Content = new StringContent(sentBody ?? signedBody, Encoding.UTF8, "application/json");
        return request;
    }

    [Fact]
    public void Secret_is_stable_and_hides_the_token()
    {
        Assert.Equal(Cluster.Secret, ClusterAuth.DeriveSecret("bot-token"));
        Assert.NotEqual(Cluster.Secret, ClusterAuth.DeriveSecret("other-token"));
        Assert.DoesNotContain("bot-token", Cluster.Secret);
    }

    [Fact]
    public async Task Signed_requests_succeed_and_the_reply_is_checked()
    {
        using ShardHttpClient client = new(Cluster.Secret);

        SuccessResponse? health = await client.GetAsync<SuccessResponse>($"{_url}/health");
        UnregisterRequest? echo = await client.PostAsync<UnregisterRequest, UnregisterRequest>($"{_url}/echo", new UnregisterRequest("w1"));

        Assert.True(health!.success);
        Assert.Equal("w1", echo!.ProcessId);
    }

    [Fact]
    public async Task Unsigned_requests_get_401()
    {
        using HttpClient client = new();

        HttpResponseMessage response = await client.GetAsync($"{_url}/health");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_client_with_another_key_is_refused()
    {
        using ShardHttpClient client = new(ClusterAuth.DeriveSecret("other-token"));

        await Assert.ThrowsAsync<ClusterHttpException>(() => client.GetAsync<SuccessResponse>($"{_url}/health"));
    }

    private static string HelloBody()
    {
        using ECDiffieHellman key = ClusterCrypto.NewKeyPair();
        return $$"""{"key":"{{Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())}}"}""";
    }

    [Fact]
    public async Task A_repeated_request_is_refused()
    {
        using HttpClient client = new();
        string nonce = ClusterAuth.NewNonce();
        long time = ClusterAuth.NowMs();
        string hello = HelloBody();

        HttpResponseMessage first = await client.SendAsync(Signed(HttpMethod.Post, ClusterCrypto.HelloPath, hello, timeMs: time, nonce: nonce));
        HttpResponseMessage again = await client.SendAsync(Signed(HttpMethod.Post, ClusterCrypto.HelloPath, hello, timeMs: time, nonce: nonce));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
    }

    [Fact]
    public async Task A_signed_request_without_a_session_is_refused()
    {
        using HttpClient client = new();

        HttpResponseMessage response = await client.SendAsync(Signed(HttpMethod.Post, "/echo", """{"process_id":"w1"}"""));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("session", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Bodies_on_the_wire_are_encrypted_both_ways()
    {
        // A relay in the middle records what passes
        string relayUrl = Cluster.FreeUrl();
        List<string> seen = [];
        using HttpListener relay = new();
        relay.Prefixes.Add(relayUrl + "/");
        relay.Start();
        using HttpClient forward = new();
        Task relaying = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                HttpListenerContext context = await relay.GetContextAsync();
                using MemoryStream body = new();
                await context.Request.InputStream.CopyToAsync(body);
                HttpRequestMessage copy = new(new HttpMethod(context.Request.HttpMethod), _url + context.Request.Url!.PathAndQuery);
                foreach (string? name in context.Request.Headers.AllKeys)
                    if (name!.StartsWith("X-Cluster-", StringComparison.Ordinal)) copy.Headers.Add(name, context.Request.Headers[name]);
                copy.Content = new ByteArrayContent(body.ToArray());
                using HttpResponseMessage reply = await forward.SendAsync(copy);
                byte[] replyBody = await reply.Content.ReadAsByteArrayAsync();
                lock (seen) { seen.Add(Encoding.UTF8.GetString(body.ToArray())); seen.Add(Encoding.UTF8.GetString(replyBody)); }
                context.Response.StatusCode = (int)reply.StatusCode;
                foreach ((string name, IEnumerable<string> values) in reply.Headers)
                    if (name.StartsWith("X-Cluster-", StringComparison.Ordinal)) context.Response.Headers[name] = values.First();
                await context.Response.OutputStream.WriteAsync(replyBody);
                context.Response.Close();
            }
        });
        using ShardHttpClient client = new(Cluster.Secret);

        UnregisterRequest? echo = await client.PostAsync<UnregisterRequest, UnregisterRequest>($"{relayUrl}/echo", new UnregisterRequest("secret-worker"));
        await relaying;

        Assert.Equal("secret-worker", echo!.ProcessId);
        Assert.Equal(4, seen.Count); // hello, its reply, the call, its reply
        Assert.DoesNotContain(seen, text => text.Contains("secret-worker", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_client_agrees_a_new_session_when_the_server_forgot_it()
    {
        using ShardHttpClient client = new(Cluster.Secret);
        Assert.True((await client.GetAsync<SuccessResponse>($"{_url}/health"))!.success);

        // The server restarts on the same address and has no sessions
        _server.Dispose();
        using ShardHttpServer restarted = new(_url, Cluster.Secret);
        restarted.Map("GET", "/health", r => restarted.RespondAsync(r, 200, new SuccessResponse { success = true }));
        restarted.Start();

        Assert.True((await client.GetAsync<SuccessResponse>($"{_url}/health"))!.success);
    }

    [Fact]
    public async Task A_stale_request_is_refused()
    {
        using HttpClient client = new();

        HttpResponseMessage response = await client.SendAsync(Signed(HttpMethod.Get, "/health", "", timeMs: ClusterAuth.NowMs() - 60_000));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_changed_body_is_refused()
    {
        using HttpClient client = new();

        HttpResponseMessage response = await client.SendAsync(Signed(HttpMethod.Post, "/echo", """{"process_id":"w1"}""", sentBody: """{"process_id":"w2"}"""));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_body_over_1_MB_gets_413()
    {
        using HttpClient client = new();
        string body = new('a', ShardHttpServer.MaxBodyBytes + 1);

        HttpResponseMessage response = await client.SendAsync(Signed(HttpMethod.Post, "/echo", body));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Bad_json_gets_400_and_unknown_routes_get_404()
    {
        using ShardHttpClient client = new(Cluster.Secret);

        ClusterHttpException badJson = await Assert.ThrowsAsync<ClusterHttpException>(() => client.PostAsync($"{_url}/echo", new[] { 1, 2 }));
        ClusterHttpException missing = await Assert.ThrowsAsync<ClusterHttpException>(() => client.GetAsync<SuccessResponse>($"{_url}/nothing"));

        Assert.Equal(HttpStatusCode.BadRequest, badJson.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task An_unsigned_response_is_refused()
    {
        string url = Cluster.FreeUrl();
        using HttpListener fake = new();
        fake.Prefixes.Add(url + "/");
        fake.Start();
        Task answer = Task.Run(async () =>
        {
            HttpListenerContext context = await fake.GetContextAsync();
            byte[] body = """{"success":true}"""u8.ToArray();
            context.Response.StatusCode = 200;
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        });
        using ShardHttpClient client = new(Cluster.Secret);

        await Assert.ThrowsAsync<ClusterHttpException>(() => client.GetAsync<SuccessResponse>($"{url}/health"));
        await answer;
    }

    [Fact]
    public async Task A_reply_without_a_length_over_1_MB_is_refused()
    {
        string url = Cluster.FreeUrl();
        using HttpListener fake = new();
        fake.Prefixes.Add(url + "/");
        fake.Start();
        Task answer = Task.Run(async () =>
        {
            HttpListenerContext context = await fake.GetContextAsync();
            context.Response.StatusCode = 200;
            context.Response.SendChunked = true;
            byte[] chunk = new byte[64 * 1024];
            try
            {
                for (int sent = 0; sent <= ShardHttpServer.MaxBodyBytes; sent += chunk.Length)
                    await context.Response.OutputStream.WriteAsync(chunk);
                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
            {
                // The client stopped reading and closed the connection
            }
        });
        using ShardHttpClient client = new(Cluster.Secret);

        ClusterHttpException error = await Assert.ThrowsAsync<ClusterHttpException>(() => client.GetAsync<SuccessResponse>($"{url}/health"));

        Assert.Contains("too large", error.Message);
        await answer;
    }
}

/// <summary>
/// The coordinator's rules, checked by sending heartbeats by hand.
/// </summary>
public class CoordinatorTests : IAsyncLifetime
{
    private readonly string _url = Cluster.FreeUrl();
    private readonly NativeLogger _logger = new(LogLevel.Warning);
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private ShardCoordinator _coordinator = null!;

    private ClusterTimings Timings { get; set; } = Cluster.Fast;

    public async Task InitializeAsync()
    {
        _coordinator = Cluster.Original(_url, 4, Timings, _logger);
        await _coordinator.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _coordinator.StopAsync();
        _coordinator.Dispose();
        _client.Dispose();
    }

    private Task<HeartbeatReply?> SendAsync(WorkerHeartbeat heartbeat)
        => _client.PostAsync<WorkerHeartbeat, HeartbeatReply>($"{_url}/heartbeat", heartbeat);

    [Fact]
    public async Task Running_shards_are_kept_and_never_given_to_a_second_worker()
    {
        HeartbeatReply? a = await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1]));
        HeartbeatReply? b = await SendAsync(Cluster.Heartbeat("b", total: 4, running: [1, 2]));

        Assert.True(a!.LeaseGranted);
        Assert.Equal(new[] { 0, 1 }, a.Shards);
        Assert.Equal(new[] { 2 }, b!.Shards);
    }

    [Fact]
    public async Task Unreported_shards_wait_for_the_startup_grace()
    {
        HeartbeatReply? early = await SendAsync(Cluster.Heartbeat("a"));
        Assert.Empty(early!.Shards);

        HeartbeatReply? later = null;
        await Cluster.WaitUntilAsync(() =>
        {
            later = SendAsync(Cluster.Heartbeat("a", total: 4)).GetAwaiter().GetResult();
            return later!.Shards.Count == 4;
        }, TimeSpan.FromSeconds(5), () => $"a has [{string.Join(",", later?.Shards ?? [])}]");
    }

    [Fact]
    public async Task A_moving_shard_starts_only_after_the_old_worker_stops_it()
    {
        await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1, 2, 3]));

        // The grace is over, so b joining takes half of a's shards. a keeps talking, so it isn't dropped meanwhile.
        Stopwatch grace = Stopwatch.StartNew();
        while (grace.Elapsed < Timings.StartupGrace + TimeSpan.FromMilliseconds(200))
        {
            await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1, 2, 3]));
            await Task.Delay(100);
        }
        HeartbeatReply? bFirst = await SendAsync(Cluster.Heartbeat("b", total: 4));
        HeartbeatReply? a = await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1, 2, 3]));
        int[] moved = Enumerable.Range(0, 4).Except(a!.Shards).ToArray();
        HeartbeatReply? bStillWaiting = await SendAsync(Cluster.Heartbeat("b", total: 4));
        await SendAsync(Cluster.Heartbeat("a", total: 4, running: a.Shards.ToArray()));
        HeartbeatReply? bAfter = await SendAsync(Cluster.Heartbeat("b", total: 4));

        Assert.Empty(bFirst!.Shards);
        Assert.Equal(2, moved.Length);
        Assert.Empty(bStillWaiting!.Shards);
        Assert.Equal(moved, bAfter!.Shards);
    }

    [Fact]
    public async Task Without_a_majority_leases_are_refused_and_silent_members_are_kept()
    {
        await SendAsync(Cluster.Heartbeat("a", total: 4));
        await SendAsync(Cluster.Heartbeat("b", total: 4));
        await SendAsync(Cluster.Heartbeat("c", total: 4));

        // Only a keeps talking: the coordinator and a are 2 of 4, well past the time b and c would be dropped
        bool refused = false, renewedLater = false;
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.Elapsed < Timings.DropAfter + TimeSpan.FromSeconds(1))
        {
            HeartbeatReply? reply = await SendAsync(Cluster.Heartbeat("a", total: 4));
            if (!reply!.LeaseGranted) refused = true;
            else if (refused) renewedLater = true;
            await Task.Delay(50);
        }
        ClusterState? state = await _client.GetAsync<ClusterState>($"{_url}/cluster");

        Assert.True(refused, "a's lease was renewed with only 2 of 4 members heard from");
        Assert.False(renewedLater, "a's lease was renewed again, so the coordinator shrank the cluster without a majority");
        Assert.Equal(new[] { "a", "b", "c" }, state!.Nodes.Select(n => n.ProcessId).Order());
    }

    [Fact]
    public async Task With_a_majority_a_silent_member_is_removed()
    {
        await SendAsync(Cluster.Heartbeat("a", total: 4));
        await SendAsync(Cluster.Heartbeat("b", total: 4));
        await SendAsync(Cluster.Heartbeat("c", total: 4));

        // a and b keep talking: with the coordinator that is 3 of 4
        ClusterState? state = null;
        await Cluster.WaitUntilAsync(() =>
        {
            SendAsync(Cluster.Heartbeat("a", total: 4)).GetAwaiter().GetResult();
            SendAsync(Cluster.Heartbeat("b", total: 4)).GetAwaiter().GetResult();
            state = _client.GetAsync<ClusterState>($"{_url}/cluster").GetAwaiter().GetResult();
            return state!.Nodes.Count == 2;
        }, Timings.DropAfter + TimeSpan.FromSeconds(3), () => $"nodes [{string.Join(",", state?.Nodes.Select(n => n.ProcessId) ?? [])}]");

        Assert.Equal(new[] { "a", "b" }, state!.Nodes.Select(n => n.ProcessId).Order());
    }

    [Fact]
    public async Task A_higher_term_is_refused_and_the_original_stays_available()
    {
        ClusterHttpException conflict = await Assert.ThrowsAsync<ClusterHttpException>(() => SendAsync(Cluster.Heartbeat("a", term: long.MaxValue / 2)));
        HealthCheckResponse? health = await _client.GetAsync<HealthCheckResponse>($"{_url}/health");

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.True(health!.IsActiveCoordinator);
    }

    [Fact]
    public async Task A_heartbeat_without_its_lists_gets_400()
    {
        WorkerHeartbeat broken = Cluster.Heartbeat("a") with { RunningShards = null! };

        ClusterHttpException error = await Assert.ThrowsAsync<ClusterHttpException>(() => SendAsync(broken));

        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
    }

    [Fact]
    public async Task A_worker_that_leaves_frees_its_shards()
    {
        await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1]));
        await SendAsync(Cluster.Heartbeat("b", total: 4, running: [2, 3]));

        await _client.PostAsync($"{_url}/unregister", new UnregisterRequest("a"));
        await Task.Delay(Timings.StartupGrace + TimeSpan.FromMilliseconds(200));

        HeartbeatReply? b = null;
        await Cluster.WaitUntilAsync(() =>
        {
            b = SendAsync(Cluster.Heartbeat("b", total: 4, running: [2, 3])).GetAwaiter().GetResult();
            return b!.Shards.Count == 4;
        }, TimeSpan.FromSeconds(5), () => $"b has [{string.Join(",", b?.Shards ?? [])}]");
    }

    private static CoordinatorHandoffData Handoff(long term, params PeerNodeState[] peers) => new(
        Term: term,
        FromCoordinatorId: "w9",
        TotalShards: 4,
        MaxConcurrency: 1,
        Members: [new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, "http://old", true), .. peers.Select((p, i) => new SuccessionEntry(i + 2, p.ProcessId, p.Url, false))],
        Peers: peers.ToList());

    private static PeerNodeState Peer(string id, params int[] shards) => new(id, $"http://{id}.test", shards.ToList(), shards.ToList(), null, 0, null);

    [Fact]
    public async Task A_handoff_is_merged_with_the_workers_already_known()
    {
        await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1]));

        CoordinatorHandoffReply? reply = await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>(
            $"{_url}/coordinator/handoff", Handoff(1, Peer("a", 3), Peer("b", 2)));
        ClusterState? state = await _client.GetAsync<ClusterState>($"{_url}/cluster");
        HeartbeatReply? a = await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1]));

        Assert.True(reply!.Accepted);
        Assert.True(reply.Term > 1);
        Assert.Equal(new[] { "a", "b" }, state!.Nodes.Select(n => n.ProcessId).Order());
        // What the coordinator heard from a itself wins over the handoff's copy
        Assert.Equal(new[] { 0, 1 }, a!.Shards);
        Assert.Equal(new[] { 2 }, state.Nodes.Single(n => n.ProcessId == "b").Shards);
    }

    [Fact]
    public async Task After_a_handoff_unreported_shards_wait_for_the_startup_grace_again()
    {
        // Past the first grace: a would get every free shard at once
        await Task.Delay(Timings.StartupGrace + TimeSpan.FromMilliseconds(200));

        await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", Handoff(1, Peer("a", 0)));
        HeartbeatReply? early = await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0]));

        Assert.Equal(new[] { 0 }, early!.Shards);
    }

    [Fact]
    public async Task The_coordinator_reports_that_it_has_a_coordinator()
    {
        HealthCheckResponse? health = await _client.GetAsync<HealthCheckResponse>($"{_url}/health");

        Assert.True(health!.HasCoordinator);
    }
}

/// <summary>
/// Real coordinators and workers talking over HTTP, with fake shards that record where each one runs.
/// </summary>
public class ClusterFailoverTests
{
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ShardLedger _ledger = new();

    private NativeLogger Logger => new(LogLevel.Information, m => _log.Enqueue($"{m.Timestamp:HH:mm:ss.fff} {m.Level} {m.Message}"));

    private string Details() => $"running {_ledger.Describe()}; problems: {string.Join("; ", _ledger.Problems)}\n{string.Join("\n", _log.TakeLast(40))}";

    private (DistributedWorker Worker, FakeShardHost Host) Worker(string id, string coordinatorUrl, ClusterTimings timings)
    {
        FakeShardHost host = new(id, _ledger);
        DistributedWorker worker = new(Cluster.Secret, Logger, id, Cluster.FreeUrl(), coordinatorUrl, host, ownsHost: false, timings);
        return (worker, host);
    }

    private static async Task StopAllAsync(ShardCoordinator? coordinator, params DistributedWorker[] workers)
    {
        foreach (DistributedWorker worker in workers)
        {
            await worker.StopAsync();
            worker.Dispose();
        }
        if (coordinator is not null)
        {
            await coordinator.StopAsync();
            coordinator.Dispose();
        }
    }

    [Fact]
    public async Task Every_shard_runs_once_and_a_leaving_worker_hands_its_shards_on()
    {
        string url = Cluster.FreeUrl();
        ShardCoordinator coordinator = Cluster.Original(url, 6, Cluster.Fast, Logger);
        var (w1, h1) = Worker("w1", url, Cluster.Fast);
        var (w2, h2) = Worker("w2", url, Cluster.Fast);
        var (w3, h3) = Worker("w3", url, Cluster.Fast);
        try
        {
            await coordinator.StartAsync();
            await Task.WhenAll(w1.StartAsync(), w2.StartAsync(), w3.StartAsync());

            await Cluster.WaitUntilAsync(() => _ledger.Running.Length == 6 && new[] { h1, h2, h3 }.All(h => h.GetShardIds().Length == 2),
                TimeSpan.FromSeconds(10), Details);

            await w3.StopAsync();
            await Cluster.WaitUntilAsync(() => _ledger.Running.Length == 6 && h3.GetShardIds().Length == 0 && h1.GetShardIds().Length == 3,
                TimeSpan.FromSeconds(10), Details);

            Assert.Empty(_ledger.Problems);
            Assert.Equal(1, h1.MaxConcurrency);
        }
        finally
        {
            await StopAllAsync(coordinator, w1, w2, w3);
        }
    }

    [Fact]
    public async Task A_worker_that_loses_its_coordinator_stops_its_shards_when_the_lease_ends()
    {
        string url = Cluster.FreeUrl();
        ShardCoordinator coordinator = Cluster.Original(url, 4, Cluster.Fast, Logger);
        var (w1, h1) = Worker("w1", url, Cluster.Fast);
        try
        {
            await coordinator.StartAsync();
            await w1.StartAsync();
            await Cluster.WaitUntilAsync(() => h1.GetShardIds().Length == 4, TimeSpan.FromSeconds(10), Details);

            // One worker and the lost coordinator: 1 of 2 is no majority, so nobody may take over
            await coordinator.StopAsync();
            Stopwatch watch = Stopwatch.StartNew();
            await Cluster.WaitUntilAsync(() => h1.GetShardIds().Length == 0, TimeSpan.FromSeconds(5), Details);

            Assert.True(watch.Elapsed >= Cluster.Fast.Lease - Cluster.Fast.HeartbeatInterval - TimeSpan.FromMilliseconds(100), $"stopped after {watch.ElapsedMilliseconds}ms");
            Assert.Null(w1.HostedCoordinator);
        }
        finally
        {
            await StopAllAsync(coordinator, w1);
        }
    }

    [Fact]
    public async Task Workers_take_over_without_stopping_shards_and_hand_back_to_the_restarted_original()
    {
        // A longer lease, so a slow test machine doesn't stop shards during the takeover
        ClusterTimings timings = Cluster.Fast with
        {
            Lease = TimeSpan.FromSeconds(3),
            DropAfter = TimeSpan.FromSeconds(4.5),
            StartupGrace = TimeSpan.FromSeconds(4.5)
        };
        string url = Cluster.FreeUrl();
        ShardCoordinator original = Cluster.Original(url, 6, timings, Logger);
        ShardCoordinator? restarted = null;
        var (w1, h1) = Worker("w1", url, timings);
        var (w2, h2) = Worker("w2", url, timings);
        var (w3, h3) = Worker("w3", url, timings);
        try
        {
            await original.StartAsync();
            await w1.StartAsync();
            await w2.StartAsync();
            await w3.StartAsync();
            await Cluster.WaitUntilAsync(() => _ledger.Running.Length == 6 && new[] { h1, h2, h3 }.All(h => h.GetShardIds().Length == 2),
                TimeSpan.FromSeconds(15), Details);
            int stopsBefore = _ledger.Stops;

            // The coordinator is lost: w1 is first in succession order and takes over
            await original.StopAsync();
            await Cluster.WaitUntilAsync(() => w1.HostedCoordinator is { IsActive: true } && w2.CoordinatorUrl == w1.CoordinatorUrl && w3.CoordinatorUrl == w1.CoordinatorUrl,
                TimeSpan.FromSeconds(10), Details);
            await Task.Delay(timings.Lease); // past the old lease: the shards stay because the new coordinator renews it

            Assert.Equal(stopsBefore, _ledger.Stops);
            Assert.Equal(6, _ledger.Running.Length);
            Assert.True(w1.HostedCoordinator!.Term > 0);

            // The original comes back on the same address and is handed the cluster
            restarted = Cluster.Original(url, 6, timings, Logger);
            await restarted.StartAsync();
            await Cluster.WaitUntilAsync(() => new[] { w1, w2, w3 }.All(w => w.CoordinatorUrl == url) && w1.HostedCoordinator is null,
                TimeSpan.FromSeconds(10), Details);
            await Task.Delay(timings.HeartbeatInterval * 4);

            Assert.True(restarted.IsActive);
            Assert.Equal(stopsBefore, _ledger.Stops);
            Assert.Equal(6, _ledger.Running.Length);
            Assert.Empty(_ledger.Problems);
        }
        finally
        {
            await StopAllAsync(restarted, w1, w2, w3);
            original.Dispose();
        }
    }
}

public class SuccessionManagerTests
{
    [Fact]
    public void The_original_is_first_and_positions_have_no_gaps()
    {
        SuccessionManager members = new();
        members.AddWorker("w1", "http://w1");
        members.AddWorker("w2", "http://w2");
        members.SetOriginal("coordinator", "http://c");
        members.Remove("w1");

        Assert.Equal(new[] { ("coordinator", 1), ("w2", 2) }, members.GetAll().Select(m => (m.ProcessId, m.Position)));
        Assert.Equal(-1, members.GetPosition("w1"));
    }

    [Fact]
    public void A_worker_added_again_keeps_its_place()
    {
        SuccessionManager members = new();
        members.AddWorker("w1", "http://old");
        members.AddWorker("w2", "http://w2");

        Assert.Equal(1, members.AddWorker("w1", "http://new"));
        Assert.Equal("http://new", members.GetAll()[0].Url);
    }

    [Fact]
    public void Loading_skips_bad_and_repeated_entries_and_puts_the_original_first()
    {
        SuccessionManager members = new();
        members.LoadFrom([
            new SuccessionEntry(1, "w1", "http://w1", false),
            new SuccessionEntry(2, "", "http://x", false),
            new SuccessionEntry(3, "w1", "http://again", false),
            new SuccessionEntry(4, "coordinator", "http://c", true)
        ]);
        members.LoadFrom(null);
        members.LoadFrom([new SuccessionEntry(5, "w1", "http://w1", false), new SuccessionEntry(9, "coordinator", "http://c", true)]);

        Assert.Equal(new[] { ("coordinator", 1), ("w1", 2) }, members.GetAll().Select(m => (m.ProcessId, m.Position)));
    }
}

public class LoadBalancerTests
{
    private static PeerNode Worker(string id, double cpu, int[] shards, params (int Id, int Latency)[] latencies)
    {
        PeerNode peer = new(id, $"http://{id}");
        peer.AssignedShards.AddRange(shards);
        peer.RecordHeartbeat(shards, 8, new WorkerMetrics(cpu, 0, latencies.Select(l => new ShardMetrics(l.Id, "Ready", 0, l.Latency, 0, 0)).ToList()));
        return peer;
    }

    [Fact]
    public void A_busy_worker_moves_its_slowest_measured_shard()
    {
        PeerNode busy = Worker("busy", 0.9, [0, 1, 2], (0, 100), (1, -1), (2, 300));
        PeerNode idle = Worker("idle", 0.1, [3]);

        ShardMigrationRequest move = Assert.Single(LoadBalancer.FindMoves([busy, idle], 4, TimeSpan.FromMinutes(1)));

        Assert.Equal((2, "busy", "idle"), (move.ShardId, move.FromNode, move.ToNode));
    }

    [Fact]
    public void Unmeasured_latency_does_not_count_as_slow()
    {
        PeerNode calm = Worker("calm", 0.1, [0, 1], (0, -1), (1, -1));
        PeerNode idle = Worker("idle", 0.1, [2]);

        Assert.Empty(LoadBalancer.FindMoves([calm, idle], 4, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void A_worker_moved_from_recently_is_left_alone()
    {
        PeerNode busy = Worker("busy", 0.9, [0, 1, 2]);
        PeerNode idle = Worker("idle", 0.1, [3]);
        busy.RecordMovedAway();

        Assert.Empty(LoadBalancer.FindMoves([busy, idle], 4, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void A_target_at_its_limit_is_skipped()
    {
        PeerNode busy = Worker("busy", 0.9, [0, 1]);
        PeerNode full = Worker("full", 0.1, [2, 3]);
        full.MaxShards = 2;

        Assert.Empty(LoadBalancer.FindMoves([busy, full], 4, TimeSpan.FromMinutes(1)));
    }
}

public class ClusterTimingsTests
{
    [Fact]
    public void The_defaults_are_safe()
    {
        ClusterTimings.Default.Validate();
        Cluster.Fast.Validate();
    }

    [Fact]
    public void Dropping_a_worker_before_its_lease_ends_is_refused()
    {
        Assert.Throws<ArgumentException>(() => (ClusterTimings.Default with { DropAfter = TimeSpan.FromSeconds(30) }).Validate());
        Assert.Throws<ArgumentException>(() => (ClusterTimings.Default with { StartupGrace = TimeSpan.FromSeconds(10) }).Validate());
        Assert.Throws<ArgumentException>(() => (ClusterTimings.Default with { SearchAfter = TimeSpan.FromSeconds(40) }).Validate());
    }

    [Fact]
    public void The_quorum_window_must_fit_between_heartbeats_and_the_lease()
    {
        // Grace must outlast the quorum window plus the lease plus one request: 15 + 30 + 4 = 49 seconds
        Assert.Throws<ArgumentException>(() => (ClusterTimings.Default with { StartupGrace = TimeSpan.FromSeconds(49) }).Validate());
        Assert.Throws<ArgumentException>(() => (ClusterTimings.Default with { QuorumWindow = TimeSpan.FromSeconds(10) }).Validate());
        Assert.Throws<ArgumentException>(() => (ClusterTimings.Default with { QuorumWindow = TimeSpan.FromSeconds(31), StartupGrace = TimeSpan.FromSeconds(70) }).Validate());
    }
}

public class ClusterCryptoTests
{
    [Fact]
    public void Both_sides_derive_the_same_keys_and_a_body_only_opens_in_its_own_context()
    {
        using ECDiffieHellman client = ClusterCrypto.NewKeyPair();
        using ECDiffieHellman server = ClusterCrypto.NewKeyPair();
        byte[] clientKey = client.ExportSubjectPublicKeyInfo(), serverKey = server.ExportSubjectPublicKeyInfo();

        (byte[] c2s, byte[] s2c) = ClusterCrypto.DeriveKeys(client, serverKey, clientKey, serverKey, "abc");
        (byte[] c2sServer, byte[] s2cServer) = ClusterCrypto.DeriveKeys(server, clientKey, clientKey, serverKey, "abc");
        Assert.Equal(c2s, c2sServer);
        Assert.Equal(s2c, s2cServer);
        Assert.NotEqual(c2s, s2c);

        byte[] context = ClusterCrypto.RequestContext("POST", "/echo", 1, "n1");
        byte[] sealedBody = ClusterCrypto.Encrypt(c2s, "hello"u8, context);
        Assert.Equal("hello"u8.ToArray(), ClusterCrypto.Decrypt(c2sServer, sealedBody, context));
        Assert.Null(ClusterCrypto.Decrypt(c2s, sealedBody, ClusterCrypto.RequestContext("POST", "/other", 1, "n1")));
        Assert.Null(ClusterCrypto.Decrypt(s2c, sealedBody, context));
        sealedBody[^1] ^= 1;
        Assert.Null(ClusterCrypto.Decrypt(c2s, sealedBody, context));
        Assert.Empty(ClusterCrypto.Encrypt(c2s, [], context));
    }

    [Fact]
    public void A_key_that_isnt_P256_is_refused()
    {
        using ECDiffieHellman own = ClusterCrypto.NewKeyPair();
        using ECDiffieHellman other = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        byte[] otherKey = other.ExportSubjectPublicKeyInfo();
        Assert.ThrowsAny<CryptographicException>(() => ClusterCrypto.DeriveKeys(own, otherKey, otherKey, otherKey, "x"));
    }
}

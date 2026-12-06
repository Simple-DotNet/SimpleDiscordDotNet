using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Serialization;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Requests built by hand as a cluster node builds them, so tests can hold one back, change it or send it twice.
/// </summary>
internal static class Wire
{
    public sealed record Session(string Id, byte[] ToServer);

    public sealed record Request(HttpMethod Method, string Path, byte[] Body, List<(string Name, string Value)> Headers);

    private static byte[] Key => ClusterAuth.KeyFromSecret(Cluster.Secret);

    /// <summary>A signed request without a session (a key exchange).</summary>
    public static Request Signed(HttpMethod method, string path, byte[] body)
    {
        long time = ClusterAuth.NowMs();
        string nonce = ClusterAuth.NewNonce();
        return Build(method, path, body, body, null, time, nonce);
    }

    /// <summary>A request on a session: the body encrypted, as ShardHttpClient sends it.</summary>
    public static Request OnSession(Session session, HttpMethod method, string path, byte[] plain)
    {
        long time = ClusterAuth.NowMs();
        string nonce = ClusterAuth.NewNonce();
        byte[] sealedBody = ClusterCrypto.Encrypt(session.ToServer, plain, ClusterCrypto.RequestContext(method.Method, path, time, nonce));
        return Build(method, path, sealedBody, sealedBody, session.Id, time, nonce);
    }

    private static Request Build(HttpMethod method, string path, byte[] signed, byte[] sent, string? session, long time, string nonce)
    {
        List<(string, string)> headers =
        [
            (ClusterAuth.TimeHeader, time.ToString(CultureInfo.InvariantCulture)),
            (ClusterAuth.NonceHeader, nonce),
            (ClusterAuth.BodyHashHeader, ClusterAuth.BodyHash(signed)),
            (ClusterAuth.SignatureHeader, ClusterAuth.SignRequest(Key, method.Method, path, time, nonce, signed, session)),
        ];
        if (session is not null) headers.Add((ClusterCrypto.SessionHeader, session));
        return new Request(method, path, sent, headers);
    }

    public static async Task<(HttpStatusCode Status, string Body, bool Signed)> SendAsync(HttpClient client, string url, Request request)
    {
        using HttpRequestMessage message = new(request.Method, url + request.Path);
        foreach ((string name, string value) in request.Headers) message.Headers.Add(name, value);
        if (request.Method != HttpMethod.Get || request.Body.Length > 0) message.Content = new ByteArrayContent(request.Body);
        using HttpResponseMessage response = await client.SendAsync(message);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.Contains(ClusterAuth.SignatureHeader));
    }

    public static async Task<Session> HelloAsync(HttpClient client, string url)
    {
        using ECDiffieHellman own = ClusterCrypto.NewKeyPair();
        byte[] clientKey = own.ExportSubjectPublicKeyInfo();
        byte[] body = Encoding.UTF8.GetBytes($$"""{"key":"{{Convert.ToBase64String(clientKey)}}"}""");
        (HttpStatusCode status, string reply, _) = await SendAsync(client, url, Signed(HttpMethod.Post, ClusterCrypto.HelloPath, body));
        Assert.Equal(HttpStatusCode.OK, status);
        using JsonDocument doc = JsonDocument.Parse(reply);
        string id = doc.RootElement.GetProperty("session").GetString() ?? throw new InvalidOperationException("no session");
        byte[] serverKey = doc.RootElement.GetProperty("key").GetBytesFromBase64();
        (byte[] toServer, _) = ClusterCrypto.DeriveKeys(own, serverKey, clientKey, serverKey, id);
        return new Session(id, toServer);
    }

    public static byte[] Json(WorkerHeartbeat heartbeat) => JsonSerializer.SerializeToUtf8Bytes(heartbeat, DiscordJsonContext.Default.WorkerHeartbeat);

    public static byte[] Json(UnregisterRequest unregister) => JsonSerializer.SerializeToUtf8Bytes(unregister, DiscordJsonContext.Default.UnregisterRequest);

    /// <summary>Plausible cluster headers without the key: any time, any nonce, a junk signature and hash.</summary>
    public static string JunkHeaders(string? session = null, string? nonce = null)
        => $"{ClusterAuth.TimeHeader}: {ClusterAuth.NowMs().ToString(CultureInfo.InvariantCulture)}\r\n{ClusterAuth.NonceHeader}: {nonce ?? ClusterAuth.NewNonce()}\r\n"
           + $"{ClusterAuth.SignatureHeader}: {new string('A', 64)}\r\n{ClusterAuth.BodyHashHeader}: {new string('B', 64)}\r\n"
           + (session is null ? "" : $"{ClusterCrypto.SessionHeader}: {session}\r\n");
}

/// <summary>S2-F1: heartbeats, unregisters and handoffs held back on the way change nothing.</summary>
public class Stage1MessageOrderTests : IAsyncLifetime
{
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private readonly HttpClient _raw = NoProxyHttp.Client();
    private ShardCoordinator? _coordinator;
    private EchoingWorkers? _workers;
    private string _url = string.Empty;
    private const string InstanceA = "0123456789ABCDEF0123456789ABCDEF";
    private const string InstanceA2 = "FEDCBA9876543210FEDCBA9876543210";
    private const string InstanceB = "00112233445566778899AABBCCDDEEFF";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // Every disposal runs even when stopping the coordinator throws
        await Cluster.DisposeAllAsync([], _coordinator is null ? [] : [_coordinator], [_client, _raw]);
    }

    private async Task StartAsync(ClusterTimings timings, int shards = 4)
    {
        (_coordinator, _url) = await Cluster.StartOriginalAsync(shards, timings, new NativeLogger(LogLevel.Warning));
        _workers = new EchoingWorkers(_client, _url);
    }

    /// <summary>A heartbeat echoing the latest token this worker process received, as a real worker's does.</summary>
    private WorkerHeartbeat Beat(string id, string instance, long sequence, params int[] running)
        => _workers!.Beat(id, instance, sequence, running);

    /// <summary>Sends a hand-built heartbeat and remembers the reply's token for the worker's next one.</summary>
    private async Task<HeartbeatReply?> SendAsync(WorkerHeartbeat heartbeat) => await _workers!.SendAsync(heartbeat);

    [Fact]
    public async Task A_heartbeat_held_back_and_delivered_later_is_refused_and_changes_nothing()
    {
        await StartAsync(ClusterSteady.Timings);
        Wire.Session session = await Wire.HelloAsync(_raw, _url);

        // a's first heartbeat (nothing running yet) is held back on the way
        Wire.Request withheld = Wire.OnSession(session, HttpMethod.Post, "/heartbeat", Wire.Json(Beat("a", InstanceA, 1)));

        // a runs all 4 shards and keeps reporting them past the startup wait (ended by hand)
        long sequence = 2;
        await SendAsync(Beat("a", InstanceA, sequence++, 0, 1, 2, 3));
        await SendAsync(Beat("a", InstanceA, sequence++, 0, 1, 2, 3));
        await Stage3State.EndGraceAsync(_coordinator!);
        await SendAsync(Beat("a", InstanceA, sequence++, 0, 1, 2, 3));
        // b joins: some of a's shards move to b, held back until a reports them stopped
        await SendAsync(Beat("b", InstanceB, 1));
        HeartbeatReply? bWaiting = await SendAsync(Beat("b", InstanceB, 2));

        (HttpStatusCode delivered, string body, bool signed) = await Wire.SendAsync(_raw, _url, withheld);
        HeartbeatReply? bAfter = await SendAsync(Beat("b", InstanceB, 3));

        Assert.True(bWaiting!.LeaseGranted); // the coordinator and a are 2 of 3, so b's empty lists mean something
        Assert.Empty(bWaiting.Shards);
        Assert.Equal(HttpStatusCode.Conflict, delivered);
        Assert.True(signed);
        Assert.NotEmpty(body); // encrypted "Stale heartbeat"
        Assert.True(bAfter!.LeaseGranted);
        Assert.Empty(bAfter.Shards); // a never reported them stopped, so b still waits
    }

    [Fact]
    public async Task An_unregister_from_a_previous_process_that_held_no_shards_is_refused_and_keeps_the_worker()
    {
        // The old process runs nothing when it is replaced, so nothing is held for it and there is nothing to release: the
        // unregister is stale. The old process that did run shards is Stage10ReplacedHoldTests.
        await StartAsync(ClusterSteady.Timings);
        Wire.Session session = await Wire.HelloAsync(_raw, _url);

        // The old process of a stops and unregisters; that request is held back on the way
        await SendAsync(Beat("a", InstanceA, 1));
        Wire.Request withheld = Wire.OnSession(session, HttpMethod.Post, "/unregister", Wire.Json(new UnregisterRequest("a", InstanceA, 2)));

        // a restarts (a new process, same ID) and runs 0 and 1; b runs 2 and 3; the startup wait is ended by hand
        long sequence = 1;
        for (int round = 0; round < 2; round++)
        {
            await SendAsync(Beat("a", InstanceA2, sequence, 0, 1));
            await SendAsync(Beat("b", InstanceB, sequence, 2, 3));
            sequence++;
        }
        await Stage3State.EndGraceAsync(_coordinator!);
        HeartbeatReply? aReply = await SendAsync(Beat("a", InstanceA2, sequence, 0, 1));
        await SendAsync(Beat("b", InstanceB, sequence, 2, 3));
        sequence++;

        (HttpStatusCode delivered, _, _) = await Wire.SendAsync(_raw, _url, withheld);
        HeartbeatReply? bAfter = await SendAsync(Beat("b", InstanceB, sequence++, 2, 3));
        ClusterState? state = await _client.GetAsync<ClusterState>($"{_url}/cluster");

        Assert.Equal(new[] { 0, 1 }, aReply!.Shards);
        Assert.Equal(HttpStatusCode.Conflict, delivered);
        Assert.True(bAfter!.LeaseGranted);
        Assert.DoesNotContain(0, bAfter.Shards);
        Assert.DoesNotContain(1, bAfter.Shards);
        Assert.Contains(state!.Nodes, n => n.ProcessId == "a");
    }

    [Fact]
    public async Task An_unregister_from_the_current_process_removes_the_worker()
    {
        await StartAsync(Cluster.Fast);
        await SendAsync(Beat("a", InstanceA, 1));

        await _client.PostAsync($"{_url}/unregister", new UnregisterRequest("a", InstanceA, 2));
        ClusterState? state = await _client.GetAsync<ClusterState>($"{_url}/cluster");

        Assert.DoesNotContain(state!.Nodes, n => n.ProcessId == "a");
    }

    [Fact]
    public async Task An_unregister_no_newer_than_the_last_heartbeat_is_refused()
    {
        await StartAsync(Cluster.Fast);
        await SendAsync(Beat("a", InstanceA, 5));

        ClusterHttpException error = await Assert.ThrowsAsync<ClusterHttpException>(
            () => _client.PostAsync($"{_url}/unregister", new UnregisterRequest("a", InstanceA, 5)));
        ClusterState? state = await _client.GetAsync<ClusterState>($"{_url}/cluster");

        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Contains(state!.Nodes, n => n.ProcessId == "a");
    }

    [Fact]
    public async Task A_heartbeat_or_unregister_without_an_instance_and_sequence_gets_400()
    {
        await StartAsync(Cluster.Fast);

        ClusterHttpException beat = await Assert.ThrowsAsync<ClusterHttpException>(() => SendAsync(Beat("a", InstanceA, 1) with { Instance = null, Sequence = 0 }));
        ClusterHttpException leave = await Assert.ThrowsAsync<ClusterHttpException>(() => _client.PostAsync($"{_url}/unregister", new UnregisterRequest("a")));

        Assert.Equal(HttpStatusCode.BadRequest, beat.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, leave.StatusCode);
    }

    [Fact]
    public async Task A_worker_that_was_dropped_still_cannot_go_back_in_sequence()
    {
        ClusterTimings timings = ClusterSteady.Timings;
        await StartAsync(timings);
        await SendAsync(Beat("a", InstanceA, 10));
        await SendAsync(Beat("b", InstanceB, 1));
        await SendAsync(Beat("b", InstanceB, 2));

        // b keeps the majority (the coordinator and b are 2 of 3) while a goes silent for longer than DropAfter, and is dropped
        Stage5State.AgeHearing(_coordinator!, "a", timings.DropAfter + TimeSpan.FromSeconds(1));
        await Cluster.WaitUntilAsync(() =>
        {
            lock (Stage3State.Lock(_coordinator!)) return !Stage3State.Peers(_coordinator!).ContainsKey("a");
        }, TimeSpan.FromSeconds(10), () => "a was never dropped");
        ClusterState? dropped = await _client.GetAsync<ClusterState>($"{_url}/cluster");

        ClusterHttpException stale = await Assert.ThrowsAsync<ClusterHttpException>(() => SendAsync(Beat("a", InstanceA, 9)));
        HeartbeatReply? newer = await SendAsync(Beat("a", InstanceA, 11));

        Assert.DoesNotContain(dropped!.Nodes, n => n.ProcessId == "a");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.NotNull(newer);
    }

    private static CoordinatorHandoffData Handoff(string instance, long sequence, params PeerNodeState[] peers) => new(
        Term: 1,
        FromCoordinatorId: "w9",
        TotalShards: 4,
        MaxConcurrency: 1,
        Members: peers.Select((p, i) => new SuccessionEntry(i + 2, p.ProcessId, p.Url, false)).ToList(),
        Peers: peers.ToList(),
        FromInstance: instance,
        Sequence: sequence);

    [Fact]
    public async Task A_handoff_no_newer_than_one_taken_from_the_same_coordinator_is_refused()
    {
        await StartAsync(Cluster.Fast);

        CoordinatorHandoffReply? first = await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", Handoff(InstanceB, 2));
        ClusterHttpException older = await Assert.ThrowsAsync<ClusterHttpException>(
            () => _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", Handoff(InstanceB, 1)));
        ClusterHttpException same = await Assert.ThrowsAsync<ClusterHttpException>(
            () => _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", Handoff(InstanceB, 2)));
        ClusterHttpException missing = await Assert.ThrowsAsync<ClusterHttpException>(
            () => _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", Handoff(InstanceB, 3) with { FromInstance = null }));

        Assert.True(first!.Accepted);
        Assert.Equal(HttpStatusCode.Conflict, older.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, same.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [Fact]
    public async Task A_handoff_with_an_older_heartbeat_of_a_worker_does_not_replace_what_the_original_heard()
    {
        await StartAsync(Cluster.Fast);
        await SendAsync(Beat("a", InstanceA, 10, 0, 1));

        // The handoff was made from a's heartbeat 5, when a ran nothing; it arrives late, looking just made
        PeerNodeState old = new("a", "http://a.test", [], [], null, 0, null, [], InstanceA, 5);
        await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", Handoff(InstanceB, 1, old));
        ClusterState? state = await _client.GetAsync<ClusterState>($"{_url}/cluster");

        Assert.Equal(new[] { 0, 1 }, state!.Nodes.Single(n => n.ProcessId == "a").RunningShards);
    }

    [Fact]
    public async Task A_handoff_with_a_newer_heartbeat_of_a_worker_is_adopted()
    {
        await StartAsync(Cluster.Fast);
        await SendAsync(Beat("a", InstanceA, 10, 0, 1));

        PeerNodeState newer = new("a", "http://a.test", [2], [2], null, 50, null, [], InstanceA, 11);
        await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{_url}/coordinator/handoff", Handoff(InstanceB, 1, newer));
        ClusterState? state = await _client.GetAsync<ClusterState>($"{_url}/cluster");

        Assert.Equal(new[] { 2 }, state!.Nodes.Single(n => n.ProcessId == "a").RunningShards);
    }

    [Theory]
    [InlineData("a\nWorker evil joined", "http://a.test")]
    [InlineData("a\u202eb", "http://a.test")]
    [InlineData("a b", "http://a.test")]
    [InlineData("coordinator", "http://a.test")]
    [InlineData("a", "http://a.test/\r\nfake")]
    [InlineData("a", "ftp://a.test")]
    [InlineData("a", "http://user:pass@a.test")]
    public async Task Worker_IDs_and_addresses_that_could_forge_log_lines_get_400(string id, string url)
    {
        await StartAsync(Cluster.Fast);

        ClusterHttpException error = await Assert.ThrowsAsync<ClusterHttpException>(() => SendAsync(Beat("a", InstanceA, 1) with { ProcessId = id, ListenUrl = url }));

        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
    }
}

/// <summary>S2-F2, S2-F3, S2-F5, S2-F6, B-8, B-9: the cluster server checks the signature from the headers first.</summary>
public class Stage1ClusterServerTests : IDisposable
{
    private readonly ShardHttpServer _server;
    private readonly string _url;
    private readonly HttpClient _raw = NoProxyHttp.Client();

    public Stage1ClusterServerTests()
    {
        (_server, _url) = Cluster.StartServer();
        _server.Map("GET", "/health", r => _server.RespondAsync(r, 200, new SuccessResponse { success = true }));
        _server.Map("POST", "/echo", r => _server.RespondAsync(r, 200, _server.ReadJson<UnregisterRequest>(r)));
    }

    public void Dispose()
    {
        _server.Dispose();
        _raw.Dispose();
    }

    private async Task<Socket> HoldBodyAsync(string sessionId)
    {
        Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, _server.Port);
            string head = $"POST /echo HTTP/1.1\r\nHost: x\r\n{Wire.JunkHeaders(sessionId)}Content-Length: {ShardHttpServer.MaxBodyBytes}\r\n\r\nx";
            await socket.SendAsync(Encoding.ASCII.GetBytes(head));
            return socket;
        }
        catch
        {
            socket.Dispose(); // the caller never gets the socket to dispose
            throw;
        }
    }

    private static async Task<string> ReadStatusAsync(Socket socket)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        byte[] buffer = new byte[512];
        int read = await socket.ReceiveAsync(buffer, SocketFlags.None, timeout.Token);
        return Encoding.ASCII.GetString(buffer, 0, read);
    }

    [Fact]
    public async Task Slow_bodies_without_the_key_on_a_seen_session_are_refused_before_room_is_kept_for_them()
    {
        using ShardHttpClient legit = new(Cluster.Secret);
        Wire.Session seen = await Wire.HelloAsync(_raw, _url); // stands in for a session ID read off the wire

        List<Socket> held = [];
        try
        {
            for (int i = 0; i < 40; i++) held.Add(await HoldBodyAsync(seen.Id));
            string[] answers = await Task.WhenAll(held.Select(ReadStatusAsync));

            UnregisterRequest? echo = await legit.PostAsync<UnregisterRequest, UnregisterRequest>($"{_url}/echo", new UnregisterRequest("w1"));

            Assert.All(answers, a => Assert.StartsWith("HTTP/1.1 401", a));
            Assert.Equal("w1", echo!.ProcessId);
        }
        finally
        {
            foreach (Socket s in held) s.Dispose();
        }
    }

    [Fact]
    public async Task A_signed_call_whose_body_was_changed_on_the_way_is_refused_without_a_signature()
    {
        Wire.Session session = await Wire.HelloAsync(_raw, _url);
        Wire.Request request = Wire.OnSession(session, HttpMethod.Post, "/echo", """{"process_id":"w1"}"""u8.ToArray());
        byte[] changed = (byte[])request.Body.Clone();
        changed[^1] ^= 1;

        (HttpStatusCode status, _, bool signed) = await Wire.SendAsync(_raw, _url, request with { Body = changed });

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.False(signed);
    }

    [Fact]
    public async Task A_signed_call_with_a_body_over_the_limit_gets_413_before_the_body_is_sent()
    {
        Wire.Session session = await Wire.HelloAsync(_raw, _url);
        Wire.Request signed = Wire.OnSession(session, HttpMethod.Post, "/echo", new byte[ShardHttpServer.MaxBodyBytes + 1]);

        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, _server.Port);
        StringBuilder head = new($"POST /echo HTTP/1.1\r\nHost: x\r\n");
        foreach ((string name, string value) in signed.Headers) head.Append(CultureInfo.InvariantCulture, $"{name}: {value}\r\n");
        head.Append(CultureInfo.InvariantCulture, $"Content-Length: {signed.Body.Length}\r\n\r\n");
        await socket.SendAsync(Encoding.ASCII.GetBytes(head.ToString()));

        Assert.StartsWith("HTTP/1.1 413", await ReadStatusAsync(socket));
    }

    [Fact]
    public async Task Refusals_of_calls_without_the_key_are_not_signed()
    {
        using HttpRequestMessage request = new(HttpMethod.Get, _url + "/health");
        foreach (string line in Wire.JunkHeaders(nonce: "chosen-by-the-caller").Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split(": ", 2);
            request.Headers.Add(parts[0], parts[1]);
        }

        using HttpResponseMessage response = await _raw.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(response.Headers.Contains(ClusterAuth.SignatureHeader));
    }

    [Fact]
    public async Task Key_exchanges_from_one_address_are_rate_limited()
    {
        // Signed key exchanges: only those count (N1). The allowance refills one a second, so the loop goes on until the
        // refusal comes, and the count allowed is checked against the time taken.
        static Wire.Request Hello()
        {
            using ECDiffieHellman own = ClusterCrypto.NewKeyPair();
            byte[] body = Encoding.UTF8.GetBytes($$"""{"key":"{{Convert.ToBase64String(own.ExportSubjectPublicKeyInfo())}}"}""");
            return Wire.Signed(HttpMethod.Post, ClusterCrypto.HelloPath, body);
        }

        List<HttpStatusCode> statuses = [];
        (HttpStatusCode Status, string Body, bool Signed) last = default;
        Stopwatch watch = Stopwatch.StartNew();
        for (int i = 0; i < ShardHttpServer.HelloBurst + 500 && last.Status != HttpStatusCode.TooManyRequests; i++)
        {
            last = await Wire.SendAsync(_raw, _url, Hello());
            statuses.Add(last.Status);
        }
        double seconds = watch.Elapsed.TotalSeconds;

        Assert.All(statuses.Take(ShardHttpServer.HelloBurst), s => Assert.Equal(HttpStatusCode.OK, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, last.Status);
        Assert.True(last.Signed); // the refusal of a request that passed the signature check is signed
        Assert.All(statuses.SkipLast(1), s => Assert.Equal(HttpStatusCode.OK, s));
        Assert.InRange(statuses.Count - 1, ShardHttpServer.HelloBurst, ShardHttpServer.HelloBurst + (int)(seconds * 1000 / ShardHttpServer.HelloRefillMs) + 1);
    }

    [Fact]
    public async Task A_chunked_body_without_a_Content_Length_gets_400_not_500()
    {
        // The server refuses a body with no Content-Length before it reads any chunk, so what is sent after the head is
        // never parsed; the chunk parser itself is covered at the web server level (Stage1HostingFixTests)
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, _server.Port);
        string request = $"POST {ClusterCrypto.HelloPath} HTTP/1.1\r\nHost: x\r\n{Wire.JunkHeaders()}Transfer-Encoding: chunked\r\n\r\nZZ\r\nbroken\r\n";
        await socket.SendAsync(Encoding.ASCII.GetBytes(request));

        Assert.StartsWith("HTTP/1.1 400", await ReadStatusAsync(socket));
    }

    [Theory]
    [InlineData("""{"key":null}""")]
    [InlineData("""{"key":"not base64!"}""")]
    public async Task A_key_exchange_with_a_null_or_bad_key_gets_400(string body)
    {
        (HttpStatusCode status, _, bool signed) = await Wire.SendAsync(_raw, _url, Wire.Signed(HttpMethod.Post, ClusterCrypto.HelloPath, Encoding.UTF8.GetBytes(body)));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.True(signed);
    }

    [Fact]
    public async Task Calls_without_a_body_need_no_body_hash_header()
    {
        Wire.Session session = await Wire.HelloAsync(_raw, _url);
        Wire.Request request = Wire.OnSession(session, HttpMethod.Get, "/health", []);

        (HttpStatusCode status, _, _) = await Wire.SendAsync(_raw, _url, request with { Headers = request.Headers.Where(h => h.Name != ClusterAuth.BodyHashHeader).ToList() });

        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public void Unused_sessions_end_after_a_minute_so_a_full_store_takes_new_ones()
    {
        long now = 1_000_000;
        ClusterSessionStore store = new(() => now);
        ClusterSession New() => new(ClusterCrypto.NewSessionId(), new byte[32], new byte[32], now + 3_600_000);
        ClusterSession used = New();
        Assert.True(store.TryAdd(used));
        for (int i = 1; i < ClusterSessionStore.MaxSessions; i++) Assert.True(store.TryAdd(New()));
        Assert.False(store.TryAdd(New()));

        now += (long)ClusterSessionStore.UnusedLimit.TotalMilliseconds - 1000;
        Assert.Same(used, store.Get(used.Id)); // used once, so it is kept for the idle limit
        now += 2000;

        Assert.True(store.TryAdd(New()));
        Assert.Same(used, store.Get(used.Id));
        Assert.Equal(2, store.Count);

        now += (long)ClusterSessionStore.IdleLimit.TotalMilliseconds;
        Assert.Null(store.Get(used.Id));
    }
}

/// <summary>S2-F4, B-7, B-9: the cluster client.</summary>
public class Stage1ClusterClientTests
{
    [Fact]
    public async Task The_client_does_not_follow_redirects()
    {
        using TcpListener target = new(IPAddress.Loopback, 0);
        target.Start();
        int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        using TcpListener first = new(IPAddress.Loopback, 0);
        first.Start();
        int firstPort = ((IPEndPoint)first.LocalEndpoint).Port;

        Task redirect = Task.Run(async () =>
        {
            using Socket s = await first.AcceptSocketAsync();
            byte[] buf = new byte[8192];
            await s.ReceiveAsync(buf);
            await s.SendAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{targetPort}/internal\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        });
        using ShardHttpClient client = new(Cluster.Secret);
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync<SuccessResponse>($"http://127.0.0.1:{firstPort}/health", TimeSpan.FromSeconds(3)));
        await redirect.WaitAsync(TimeSpan.FromSeconds(30)); // bounded: a hang fails the test

        // A followed redirect connects to the target before the call can end (it then waits there for a reply), and
        // the system completes that connection even though nothing accepts it: so none is waiting now
        Assert.False(target.Pending());
    }

    [Fact]
    public async Task A_key_exchange_that_failed_after_its_caller_gave_up_is_not_kept()
    {
        (ShardHttpServer server, _) = Cluster.StartServer();
        using ShardHttpServer owned = server;
        server.Map("GET", "/health", r => server.RespondAsync(r, 200, new SuccessResponse { success = true }));

        // A relay: the first connection is held until the test lets it go and then closed, later ones are passed to the server
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using TcpListener relay = new(IPAddress.Loopback, 0);
        relay.Start();
        int relayPort = ((IPEndPoint)relay.LocalEndpoint).Port;
        using CancellationTokenSource stop = new();
        Task relaying = Task.Run(async () =>
        {
            int connections = 0;
            List<Task> pipes = [];
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    Socket incoming = await relay.AcceptSocketAsync(stop.Token);
                    if (connections++ == 0)
                    {
                        pipes.Add(Task.Run(async () =>
                        {
                            try { await release.Task.WaitAsync(stop.Token); } catch (OperationCanceledException) { }
                            incoming.Dispose();
                        }));
                        continue;
                    }
                    pipes.Add(PipeAsync(incoming, server.Port, stop.Token));
                }
            }
            catch (OperationCanceledException) { }
            await Task.WhenAll(pipes);
        });

        try
        {
            using ShardHttpClient client = new(Cluster.Secret);
            string url = $"http://127.0.0.1:{relayPort}/health";
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync<SuccessResponse>(url, TimeSpan.FromMilliseconds(150)));
            // Only now is the held connection closed (however long the call took to give up): the shared exchange fails after
            // its caller left. Wait for that to have happened (the exchange's task is complete), not for a time
            release.SetResult();
            ConcurrentDictionary<string, Lazy<Task<ClusterSession>>> exchanges = (ConcurrentDictionary<string, Lazy<Task<ClusterSession>>>)
                typeof(ShardHttpClient).GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
            await Cluster.WaitUntilAsync(() => !exchanges.IsEmpty && exchanges.Values.All(e => e.IsValueCreated && e.Value.IsFaulted), TimeSpan.FromSeconds(30),
                () => "the shared key exchange never failed after the held connection closed");

            SuccessResponse? health = await client.GetAsync<SuccessResponse>(url, TimeSpan.FromSeconds(5));

            Assert.True(health!.success);
        }
        finally
        {
            // Also when an assertion above failed: the relay loop must not outlive the token source it uses
            release.TrySetResult();
            stop.Cancel();
            await relaying.WaitAsync(TimeSpan.FromSeconds(30)); // bounded: a hang fails the test
        }
    }

    private static async Task PipeAsync(Socket incoming, int port, CancellationToken ct)
    {
        using Socket inner = incoming;
        using Socket outgoing = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await outgoing.ConnectAsync(IPAddress.Loopback, port, ct);
            using NetworkStream a = new(inner);
            using NetworkStream b = new(outgoing);
            await Task.WhenAny(a.CopyToAsync(b, ct), b.CopyToAsync(a, ct));
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Closed
        }
    }

    [Theory]
    [InlineData("""{"session":null,"key":"AAAA","lifetime_seconds":60}""")]
    [InlineData("""{"session":"0123456789ABCDEF0123456789ABCDEF","key":null,"lifetime_seconds":60}""")]
    public async Task A_signed_hello_reply_with_a_null_session_or_key_is_a_cluster_error(string reply)
    {
        // A server that answers the key exchange, signed, with a broken reply
        (HttpListener listener, string url) = Cluster.OnFreePort(u =>
        {
            HttpListener l = new();
            l.Prefixes.Add(u + "/");
            return l;
        }, l => l.Start());
        using HttpListener owned = listener;
        Task serving = Task.Run(async () =>
        {
            HttpListenerContext context = await listener.GetContextAsync();
            string nonce = context.Request.Headers[ClusterAuth.NonceHeader] ?? "";
            byte[] body = Encoding.UTF8.GetBytes(reply);
            long time = ClusterAuth.NowMs();
            context.Response.StatusCode = 200;
            context.Response.Headers[ClusterAuth.TimeHeader] = time.ToString(CultureInfo.InvariantCulture);
            context.Response.Headers[ClusterAuth.SignatureHeader] = ClusterAuth.SignResponse(ClusterAuth.KeyFromSecret(Cluster.Secret), 200, nonce, time, body);
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        });
        using ShardHttpClient client = new(Cluster.Secret);

        await Assert.ThrowsAsync<ClusterHttpException>(() => client.GetAsync<SuccessResponse>($"{url}/health", TimeSpan.FromSeconds(5)));
        await serving.WaitAsync(TimeSpan.FromSeconds(30)); // bounded: a hang fails the test
    }
}

/// <summary>B-2, B-5: addresses and IDs a worker is given.</summary>
public class Stage1WorkerSetupTests
{
    [Theory]
    [InlineData("http://0.0.0.0:8080/", "http://box:8080")]
    [InlineData("http://[::]:8080/", "http://box:8080")]
    [InlineData("http://[0:0:0:0:0:0:0:0]:8080", "http://box:8080")]
    [InlineData("http://+:8080/", "http://box:8080")]
    [InlineData("http://*:8080", "http://box:8080")]
    [InlineData("http://0.0.0.0/", "http://box")]
    [InlineData("http://10.0.0.5:8080/", "http://10.0.0.5:8080")]
    [InlineData("http://[::1]:8080/", "http://[::1]:8080")]
    [InlineData("http://example.org:8080/a/+", "http://example.org:8080/a/+")]
    public void Every_address_hosts_become_this_machine(string listenUrl, string expected)
    {
        Assert.Equal(expected, ShardUrl.ToAdvertised(listenUrl, "box"));
    }

    [Theory]
    [InlineData("coordinator")]
    [InlineData("Coordinator")]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("line\nbreak")]
    public void A_worker_ID_that_is_reserved_or_not_plain_is_refused(string id)
    {
        FakeShardHost host = new("x", new ShardLedger());
        Assert.Throws<ArgumentException>(() => new DistributedWorker(Cluster.Secret, new NativeLogger(LogLevel.Warning), id, "http://127.0.0.1:0", "http://127.0.0.1:1",
            host, ownsHost: false, Cluster.Fast));
    }
}

/// <summary>B-3, B-4, B-6, B-1, D-7: coordinator and worker behaviour.</summary>
public class Stage1CoordinationTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ShardLedger _ledger = new();
    private readonly ConcurrentQueue<DistributedWorker> _workers = new();
    private readonly ConcurrentQueue<ShardCoordinator> _coordinators = new();
    private readonly ConcurrentQueue<IDisposable> _other = new();
    private readonly ShardHttpClient _client = new(Cluster.Secret);

    private NativeLogger Logger => new(LogLevel.Information, m => _log.Enqueue($"{m.Timestamp:HH:mm:ss.fff} {m.Level} {m.Message}"));
    private string Details() => $"running {_ledger.Describe()}; problems: {string.Join("; ", _ledger.Problems)}\n{string.Join("\n", _log.TakeLast(60))}";

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync(_workers, _coordinators, [.. _other, _client]);

    private async Task<(ShardCoordinator Coordinator, string Url)> StartOriginalAsync(int shards, ClusterTimings timings, int minimum = 0, Action<double>? share = null)
    {
        NativeLogger logger = Logger;
        (ShardCoordinator coordinator, string url) = await Cluster.StartOnFreePortAsync(
            u =>
            {
                ShardCoordinator c = new(new CoordinatorSetup
                {
                    Server = new ShardHttpServer(u, Cluster.Secret, logger),
                    OwnsServer = true,
                    Client = new ShardHttpClient(Cluster.Secret),
                    OwnsClient = true,
                    Id = ShardCoordinator.OriginalCoordinatorId,
                    Url = u,
                    Logger = logger,
                    TotalShards = shards,
                    Timings = timings,
                    MinimumClusterSize = minimum,
                });
                c.GlobalShareChanged = share;
                return c;
            },
            c => c.StartAsync());
        _coordinators.Enqueue(coordinator);
        return (coordinator, url);
    }

    private async Task<(DistributedWorker Worker, FakeShardHost Host)> StartWorkerAsync(string id, string coordinatorUrl, ClusterTimings timings, Action<double>? share = null)
    {
        FakeShardHost host = new(id, _ledger);
        (DistributedWorker worker, _) = await Cluster.StartOnFreePortAsync(
            url => new DistributedWorker(Cluster.Secret, Logger, id, url, coordinatorUrl, host, ownsHost: false, timings) { GlobalShareChanged = share },
            w => w.StartAsync());
        _workers.Enqueue(worker);
        return (worker, host);
    }

    /// <summary>The reviewer's split-brain scenario, with the minimum cluster size set to the cluster's 4 members.</summary>
    [Fact]
    public async Task With_a_minimum_cluster_size_a_restarted_original_with_one_fresh_worker_runs_nothing()
    {
        ClusterTimings timings = Cluster.Fast with
        {
            Lease = TimeSpan.FromSeconds(3),
            DropAfter = TimeSpan.FromSeconds(4.5),
            StartupGrace = TimeSpan.FromSeconds(4.5)
        };
        (ShardCoordinator original, string url) = await StartOriginalAsync(6, timings, minimum: 4);
        (DistributedWorker w1, FakeShardHost h1) = await StartWorkerAsync("w1", url, timings);
        (DistributedWorker w2, FakeShardHost h2) = await StartWorkerAsync("w2", url, timings);
        (DistributedWorker w3, FakeShardHost h3) = await StartWorkerAsync("w3", url, timings);
        await Cluster.WaitUntilAsync(() => _ledger.Running.Length == 6 && new[] { h1, h2, h3 }.All(h => h.GetShardIds().Length == 2),
            TimeSpan.FromSeconds(15), Details);

        await original.StopAsync();
        await Cluster.WaitUntilAsync(() => w1.HostedCoordinator is { IsActive: true } && w2.CoordinatorUrl == w1.CoordinatorUrl && w3.CoordinatorUrl == w1.CoordinatorUrl,
            TimeSpan.FromSeconds(10), Details);

        // The original restarts where the temporary coordinator can't reach it, and a fresh worker joins it
        int logBefore = _log.Count;
        (ShardCoordinator restarted, string restartedUrl) = await StartOriginalAsync(6, timings, minimum: 4);
        (DistributedWorker w4, FakeShardHost h4) = await StartWorkerAsync("w4", restartedUrl, timings);

        // Waits for events, not for a time: the restarted original says it lacks the minimum, its startup wait ends, and
        // w4 is heard from there. Without more than 2 of 4 it grants no lease at all, so w4 can't run a shard.
        FieldInfo graceOver = typeof(ShardCoordinator).GetField("_graceOver", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await Cluster.WaitUntilAsync(async () =>
            _log.Skip(logBefore).Any(l => l.Contains($"Coordinator {ShardCoordinator.OriginalCoordinatorId} has heard from", StringComparison.Ordinal)
                                          && l.Contains("minimum cluster size is 4", StringComparison.Ordinal))
            && (bool)graceOver.GetValue(restarted)!
            && (await _client.GetAsync<ClusterState>($"{restartedUrl}/cluster"))!.Nodes.Any(n => n.ProcessId == "w4"),
            timings.StartupGrace + TimeSpan.FromSeconds(10), Details);

        Assert.True(_ledger.Problems.Length == 0, Details());
        Assert.Empty(h4.GetShardIds());
        Assert.Equal(6, _ledger.Running.Length);
        Assert.Equal(restartedUrl, w4.CoordinatorUrl);
        Assert.True(restarted.IsActive);
    }

    [Fact]
    public void A_negative_minimum_cluster_size_is_refused()
    {
        using ShardHttpServer server = new("http://127.0.0.1:0", Cluster.Secret);
        using ShardHttpClient client = new(Cluster.Secret);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShardCoordinator(new CoordinatorSetup
        {
            Server = server, OwnsServer = false, Client = client, OwnsClient = false, Id = ShardCoordinator.OriginalCoordinatorId,
            Url = "http://127.0.0.1:1", Logger = Logger, TotalShards = 1, Timings = Cluster.Fast, MinimumClusterSize = -1,
        }));
    }

    /// <summary>B-3: a worker redirected by the coordinator it followed takes the term of the one it is sent to.</summary>
    [Fact]
    public async Task A_worker_moved_to_an_original_with_a_lower_term_is_accepted_there()
    {
        ClusterTimings timings = Cluster.Fast;
        (_, string originalUrl) = await StartOriginalAsync(2, timings);

        // A temporary coordinator with a much higher term, which then hands over but whose handoff didn't arrive
        (ShardHttpServer temporary, string temporaryUrl) = Cluster.StartServer();
        _other.Enqueue(temporary);
        int calls = 0;
        long highTerm = ClusterAuth.NowMs() + 100_000_000;
        temporary.Map("POST", "/heartbeat", r =>
        {
            bool moved = Interlocked.Increment(ref calls) > 2;
            return temporary.RespondAsync(r, 200, new HeartbeatReply(highTerm, "w9", !moved, [], 2, 1, [], moved ? originalUrl : null));
        });

        (DistributedWorker worker, _) = await StartWorkerAsync("a", temporaryUrl, timings);
        using ShardHttpClient client = new(Cluster.Secret);
        await Cluster.WaitUntilAsync(() => worker.CoordinatorUrl == originalUrl, TimeSpan.FromSeconds(5), Details);

        ClusterState? state = null;
        Stopwatch wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(3))
        {
            state = await client.GetAsync<ClusterState>($"{originalUrl}/cluster");
            if (state!.Nodes.Any(n => n.ProcessId == "a")) break;
            await Task.Delay(50);
        }

        Assert.Contains(state!.Nodes, n => n.ProcessId == "a");
    }

    /// <summary>B-4: a temporary coordinator steps down when asked, and an original never does.</summary>
    [Fact]
    public async Task StepDown_stops_a_temporary_coordinator_only()
    {
        ClusterTimings timings = Cluster.Fast;
        (ShardCoordinator original, _) = await StartOriginalAsync(2, timings);
        (ShardHttpServer server, string url) = Cluster.StartServer();
        _other.Enqueue(server);
        ShardHttpClient client = new(Cluster.Secret);
        _other.Enqueue(client);
        ShardCoordinator temporary = new(new CoordinatorSetup
        {
            Server = server, OwnsServer = false, Client = client, OwnsClient = false, Id = "w1", Url = url, Logger = Logger,
            IsOriginal = false, Term = ClusterAuth.NowMs() + 1000, TotalShards = 2, Timings = timings,
            Members = [new SuccessionEntry(1, "w1", url, false)],
        });
        _coordinators.Enqueue(temporary);
        await temporary.StartAsync();

        temporary.StepDown("test");
        original.StepDown("test");

        Assert.False(temporary.IsActive);
        Assert.False(temporary.IsSteppingDown);
        Assert.True(original.IsActive);
    }

    /// <summary>B-6: a shard held back only by the login spacing comes with a sooner next heartbeat.</summary>
    [Fact]
    public async Task A_reply_holding_back_a_shard_for_login_spacing_asks_for_a_sooner_heartbeat()
    {
        // Long quorum, lease and startup times, and the startup wait ended by hand: heartbeats are sent by hand, so a pause
        // must not drop the member from the majority, and nothing waits for a clock
        ClusterTimings timings = ClusterSteady.Timings with { IdentifySpacing = TimeSpan.FromSeconds(1) };
        (ShardCoordinator coordinator, string url) = await StartOriginalAsync(4, timings);
        await Stage3State.EndGraceAsync(coordinator);
        using ShardHttpClient client = new(Cluster.Secret);
        EchoingWorkers workers = new(client, url); // echoes each reply's token, as a real worker does
        const string instance = "0123456789ABCDEF0123456789ABCDEF";
        long sequence = 1;
        WorkerHeartbeat Beat() => new("a", "http://a.test", 0, null, [], 4, [], new WorkerMetrics(0, 0, []), instance, sequence++, StartedAt: Cluster.TestStart);

        // Heartbeats until the first one echoes a token and the first shard is let start
        HeartbeatReply? first = null;
        Stopwatch wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(10))
        {
            first = await workers.SendAsync(Beat());
            if (first!.Shards.Count > 0) break;
            await Task.Delay(50);
        }

        Assert.Single(first!.Shards);
        Assert.NotNull(first.NextHeartbeatMs);
        Assert.InRange(first.NextHeartbeatMs!.Value, 1, 1000);
    }

    /// <summary>B-6: the worker sends its next heartbeat as soon as the reply asks.</summary>
    [Fact]
    public async Task A_worker_sends_its_next_heartbeat_when_the_reply_asks()
    {
        ClusterTimings timings = new()
        {
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            RequestTimeout = TimeSpan.FromMilliseconds(500),
            SearchAfter = TimeSpan.FromMilliseconds(1500),
            SearchInterval = TimeSpan.FromMilliseconds(100),
            QuorumWindow = TimeSpan.FromMilliseconds(2100),
            Lease = TimeSpan.FromSeconds(3),
            DropAfter = TimeSpan.FromSeconds(4),
            StartupGrace = TimeSpan.FromSeconds(6),
        };
        (ShardHttpServer coordinator, string url) = Cluster.StartServer();
        _other.Enqueue(coordinator);
        int beats = 0;
        coordinator.Map("POST", "/heartbeat", r =>
        {
            Interlocked.Increment(ref beats);
            return coordinator.RespondAsync(r, 200, new HeartbeatReply(1, ShardCoordinator.OriginalCoordinatorId, true, [], 0, 1, [], null, NextHeartbeatMs: 100));
        });

        await StartWorkerAsync("a", url, timings);
        int atStart = Volatile.Read(ref beats);

        // Real time is needed here: the worker's own loop decides when the next heartbeat goes. At the normal 1 s interval
        // five more heartbeats take five seconds; asked for in 100 ms they come in about half a second. The wait ends as
        // soon as they are in, so a slow machine only makes it longer, and the limit (4 s) is far from both.
        Stopwatch watch = Stopwatch.StartNew();
        await Cluster.WaitUntilAsync(() => Volatile.Read(ref beats) - atStart >= 5, TimeSpan.FromSeconds(10), () => $"{Volatile.Read(ref beats) - atStart} heartbeats so far");

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"five heartbeats took {watch.Elapsed.TotalSeconds:F1} s: the reply's request for a sooner one was not followed");
    }

    [Fact]
    public void Global_shares_follow_the_shard_counts_with_a_floor_and_add_up_to_at_most_one()
    {
        Dictionary<string, double> lone = ShardCoordinator.GlobalShares([("coordinator", 0)]);
        Dictionary<string, double> three = ShardCoordinator.GlobalShares([("coordinator", 0), ("w1", 3), ("w2", 1)]);
        Dictionary<string, double> idle = ShardCoordinator.GlobalShares([("coordinator", 0), ("w1", 0)]);
        Dictionary<string, double> many = ShardCoordinator.GlobalShares(Enumerable.Range(0, 30).Select(i => ($"w{i}", i % 3)).ToList());

        Assert.Equal(1.0, lone["coordinator"]);
        Assert.Equal(0.05, three["coordinator"], 4);
        Assert.Equal(0.6875, three["w1"], 4);
        Assert.Equal(0.2625, three["w2"], 4);
        Assert.Equal(0.5, idle["coordinator"], 4);
        Assert.Equal(0.5, idle["w1"], 4);
        Assert.True(many.Values.Sum() <= 1.0);
        Assert.All(many.Values, s => Assert.True(s >= 1.0 / 60 - 0.0001));
        Assert.True(three.Values.Sum() <= 1.0);
    }

    [Fact]
    public async Task Heartbeat_replies_carry_the_workers_share_and_the_coordinator_gets_its_own()
    {
        ClusterTimings timings = ClusterSteady.Timings; // heartbeats are sent by hand: a pause must not drop a member from the majority
        ConcurrentQueue<double> own = new();
        (_, string url) = await StartOriginalAsync(4, timings, share: own.Enqueue);
        using ShardHttpClient client = new(Cluster.Secret);
        EchoingWorkers workers = new(client, url);
        WorkerHeartbeat beat = new("a", "http://a.test", 0, null, [], 4, [], new WorkerMetrics(0, 0, []), "0123456789ABCDEF0123456789ABCDEF", 1, StartedAt: Cluster.TestStart);

        // a's first heartbeat registers it; the next, echoing its token, makes it count toward the majority and is granted
        await workers.SendAsync(beat);
        HeartbeatReply? reply = await workers.SendAsync(beat with { Sequence = 2 });
        await Cluster.WaitUntilAsync(() => own.LastOrDefault() is > 0.49 and < 0.51, TimeSpan.FromSeconds(3), () => string.Join(", ", own));

        // Before the startup wait ends a has no shards, so the two processes share evenly
        Assert.Equal(0.5, reply!.GlobalShare!.Value, 4);
    }

    [Fact]
    public async Task A_worker_applies_its_share_and_takes_all_of_it_once_the_coordinator_is_gone_for_a_lease()
    {
        ClusterTimings timings = Cluster.Fast;
        ConcurrentQueue<double> coordinatorShares = new();
        ConcurrentQueue<double> workerShares = new();
        (ShardCoordinator original, string url) = await StartOriginalAsync(4, timings, share: coordinatorShares.Enqueue);
        (_, FakeShardHost host) = await StartWorkerAsync("a", url, timings, workerShares.Enqueue);

        await Cluster.WaitUntilAsync(() => host.GetShardIds().Length == 4 && workerShares.LastOrDefault() is > 0.94 and < 0.96,
            TimeSpan.FromSeconds(10), () => $"worker {string.Join(", ", workerShares)}; {Details()}");
        await Cluster.WaitUntilAsync(() => coordinatorShares.LastOrDefault() is > 0.049 and < 0.051,
            TimeSpan.FromSeconds(3), () => $"coordinator {string.Join(", ", coordinatorShares)}");

        await original.StopAsync();
        await Cluster.WaitUntilAsync(() => workerShares.LastOrDefault() == 1.0, timings.Lease + TimeSpan.FromSeconds(3), () => string.Join(", ", workerShares));
    }
}

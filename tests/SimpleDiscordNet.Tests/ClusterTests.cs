using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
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
        StepDownLinger = TimeSpan.FromMilliseconds(500),
        IdentifySpacing = TimeSpan.Zero // login pacing has its own tests; here shards start at once
    };

    /// <summary>
    /// A port that was free a moment ago, as an http://localhost address: free on both loopbacks, 127.0.0.1 and ::1. A
    /// server on localhost binds both and skips a ::1 bind that fails; an HttpListener on localhost binds ::1 alone; and a
    /// client resolving localhost tries ::1 first on Linux. A port probed on 127.0.0.1 only could be held on ::1 by
    /// another test's listener, and a client would then reach that other test's server. Something else can still take the
    /// port before the caller binds it, so code that binds it goes through <see cref="StartOnFreePortAsync"/> or
    /// <see cref="OnFreePort"/>, which try another port then. Prefer port 0 (the system picks) where the address isn't
    /// needed before binding.
    /// </summary>
    public static string FreeUrl()
    {
        int port = 0;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            using TcpListener probe = new(IPAddress.Loopback, 0);
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            if (IsFreeOnLoopbacks(port)) break;
        }
        return $"http://localhost:{port}";
    }

    /// <summary>
    /// True when nothing holds the port on the IPv4 loopback or on the IPv6 loopback. A loopback this machine can't bind
    /// at all (a container without IPv6, say) is not counted as held.
    /// </summary>
    public static bool IsFreeOnLoopbacks(int port)
        => CanBind(IPAddress.Loopback, port) && (!Socket.OSSupportsIPv6 || CanBind(IPAddress.IPv6Loopback, port));

    private static bool CanBind(IPAddress address, int port)
    {
        try
        {
            using TcpListener listener = new(address, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            return false;
        }
        catch (SocketException)
        {
            return true; // the address can't be used here, so nothing on it can answer
        }
    }

    /// <summary>True when binding failed because the port was taken (or reserved) by something else.</summary>
    public static bool PortTaken(Exception ex) => ex switch
    {
        SocketException socket => socket.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied,
        HttpListenerException => true,
        _ => ex.InnerException is { } inner && PortTaken(inner),
    };

    /// <summary>
    /// Makes something on a free port and starts it. If the port was taken between picking and binding, it is
    /// disposed and tried again on another port, a few times.
    /// </summary>
    public static async Task<(T Item, string Url)> StartOnFreePortAsync<T>(Func<string, T> make, Func<T, Task> start, Func<T, ValueTask> dispose)
    {
        for (int attempt = 1; ; attempt++)
        {
            string url = FreeUrl();
            T item = make(url);
            try
            {
                await start(item);
                return (item, url);
            }
            catch (Exception ex)
            {
                await dispose(item);
                if (attempt >= 5 || !PortTaken(ex)) throw;
            }
        }
    }

    /// <summary><see cref="StartOnFreePortAsync"/> for something disposed with Dispose.</summary>
    public static Task<(T Item, string Url)> StartOnFreePortAsync<T>(Func<string, T> make, Func<T, Task> start) where T : IDisposable
        => StartOnFreePortAsync(make, start, item =>
        {
            item.Dispose();
            return ValueTask.CompletedTask;
        });

    /// <summary>
    /// The same for something that starts at once, such as an HttpListener. The address is http://127.0.0.1:port, not
    /// localhost: an HttpListener with a localhost prefix listens on every address of the machine on Windows (http.sys),
    /// so another machine could connect to the test's server. The port is still one proven free on both loopbacks.
    /// </summary>
    public static (T Item, string Url) OnFreePort<T>(Func<string, T> make, Action<T> start) where T : IDisposable
    {
        for (int attempt = 1; ; attempt++)
        {
            string url = FreeUrl().Replace("http://localhost", "http://127.0.0.1", StringComparison.Ordinal);
            T item = make(url);
            try
            {
                start(item);
                return (item, url);
            }
            catch (Exception ex)
            {
                item.Dispose();
                if (attempt >= 5 || !PortTaken(ex)) throw;
            }
        }
    }

    /// <summary>A started original coordinator on a free port, and its address.</summary>
    public static Task<(ShardCoordinator Item, string Url)> StartOriginalAsync(int shards, ClusterTimings timings, NativeLogger logger)
        => StartOnFreePortAsync(url => Original(url, shards, timings, logger), c => c.StartAsync());

    /// <summary>A started cluster server on a port the system picks, and its address.</summary>
    public static (ShardHttpServer Server, string Url) StartServer(NativeLogger? logger = null)
    {
        ShardHttpServer server = new("http://127.0.0.1:0", Secret, logger);
        server.Start();
        return (server, $"http://127.0.0.1:{server.Port}");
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

    /// <summary>The same for a condition that makes calls: awaited, never blocked on.</summary>
    public static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, Func<string> because)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed > timeout) Assert.Fail($"Timed out after {timeout.TotalSeconds:F1}s: {because()}");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Stops and disposes every worker, then every coordinator, then the rest, going on past a failure so nothing is left
    /// running, and throws the failures together at the end.
    /// </summary>
    public static async Task DisposeAllAsync(IEnumerable<DistributedWorker> workers, IEnumerable<ShardCoordinator> coordinators, IEnumerable<IDisposable>? other = null)
    {
        List<Exception> failures = [];
        foreach (DistributedWorker worker in workers)
        {
            try { await worker.StopAsync(); } catch (Exception ex) { failures.Add(ex); }
            try { worker.Dispose(); } catch (Exception ex) { failures.Add(ex); }
        }
        foreach (ShardCoordinator coordinator in coordinators)
        {
            try { await coordinator.StopAsync(); } catch (Exception ex) { failures.Add(ex); }
            try { coordinator.Dispose(); } catch (Exception ex) { failures.Add(ex); }
        }
        foreach (IDisposable item in other ?? [])
        {
            try { item.Dispose(); } catch (Exception ex) { failures.Add(ex); }
        }
        if (failures.Count > 0) throw new AggregateException(failures);
    }

    /// <summary>The sender instance of every hand-built heartbeat, unregister and handoff.</summary>
    public const string TestInstance = "0123456789ABCDEF0123456789ABCDEF";
    private static long s_sequence;

    /// <summary>A sequence number higher than any given before, as a real sender's goes up with each message.</summary>
    public static long NextSequence() => Interlocked.Increment(ref s_sequence);

    public static WorkerHeartbeat Heartbeat(string id, long term = 0, int total = 0, params int[] running)
        => new(id, $"http://{id}.test", term, null, running.ToList(), total, [], new WorkerMetrics(0, 0, []), TestInstance, NextSequence(), StartedAt: TestStart);

    /// <summary>
    /// The start time (Unix milliseconds, an hour back, so it is never in the future) that a test worker process
    /// reports when the test uses one worker process per worker ID. A test with several processes under one ID gives each
    /// beat its own, later one for the process that is to be newer (see <c>EchoingWorkers.StartOf</c>).
    /// </summary>
    public static readonly long TestStart = ClusterAuth.NowMs() - 3_600_000;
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

    private long _lastStoppedAt;

    public string Name { get; } = name;
    public int MaxConcurrency { get; private set; }

    /// <summary>The Stopwatch timestamp of the last shard stop, 0 before any.</summary>
    public long LastStoppedAt => Interlocked.Read(ref _lastStoppedAt);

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
        // The stop time is written before the shard is removed, so a reader that sees the shard gone never reads an older time
        if (_running.ContainsKey(shardId)) Interlocked.Exchange(ref _lastStoppedAt, Stopwatch.GetTimestamp());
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
    private readonly string _url;
    private readonly ShardHttpServer _server;

    public ClusterAuthTests()
    {
        (_server, _url) = Cluster.StartServer();
        _server.Map("GET", "/health", r => _server.RespondAsync(r, 200, new SuccessResponse { success = true }));
        _server.Map("POST", "/echo", r => _server.RespondAsync(r, 200, _server.ReadJson<UnregisterRequest>(r)));
    }

    public void Dispose() => _server.Dispose();

    private HttpRequestMessage Signed(HttpMethod method, string path, string signedBody, string? sentBody = null, long? timeMs = null, string? nonce = null, string? secret = null)
    {
        byte[] key = ClusterAuth.KeyFromSecret(secret ?? Cluster.Secret);
        long time = timeMs ?? ClusterAuth.NowMs();
        nonce ??= ClusterAuth.NewNonce();
        HttpRequestMessage request = new(method, _url + path);
        request.Headers.Add(ClusterAuth.TimeHeader, time.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(ClusterAuth.NonceHeader, nonce);
        request.Headers.Add(ClusterAuth.BodyHashHeader, ClusterAuth.BodyHash(Encoding.UTF8.GetBytes(signedBody)));
        request.Headers.Add(ClusterAuth.SignatureHeader, ClusterAuth.SignRequest(key, method.Method, path, time, nonce, Encoding.UTF8.GetBytes(signedBody)));
        if (method != HttpMethod.Get) request.Content = new StringContent(sentBody ?? signedBody, Encoding.UTF8, "application/json");
        return request;
    }

    /// <summary>A session agreed by hand, as ShardHttpClient does: the session ID and the key for bodies sent to the server.</summary>
    private sealed record HandSession(string Id, byte[] ToServer);

    private async Task<HandSession> HelloAsync(HttpClient client)
    {
        using ECDiffieHellman own = ClusterCrypto.NewKeyPair();
        byte[] clientKey = own.ExportSubjectPublicKeyInfo();
        using HttpRequestMessage request = Signed(HttpMethod.Post, ClusterCrypto.HelloPath, $$"""{"key":"{{Convert.ToBase64String(clientKey)}}"}""");
        using HttpResponseMessage reply = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        string id = doc.RootElement.GetProperty("session").GetString() ?? throw new InvalidOperationException("The hello reply has no session.");
        byte[] serverKey = doc.RootElement.GetProperty("key").GetBytesFromBase64();
        (byte[] toServer, _) = ClusterCrypto.DeriveKeys(own, serverKey, clientKey, serverKey, id);
        return new HandSession(id, toServer);
    }

    /// <summary>
    /// A request on a session, built as ShardHttpClient builds one: the body encrypted, and the signature over the
    /// encrypted body and the session. <paramref name="sentPlain"/> sends a different body than the one signed;
    /// <paramref name="secret"/> signs with another cluster key.
    /// </summary>
    private HttpRequestMessage OnSession(HandSession session, HttpMethod method, string path, string signedPlain, string? sentPlain = null, long? timeMs = null, string? secret = null)
    {
        byte[] key = ClusterAuth.KeyFromSecret(secret ?? Cluster.Secret);
        long time = timeMs ?? ClusterAuth.NowMs();
        string nonce = ClusterAuth.NewNonce();
        byte[] context = ClusterCrypto.RequestContext(method.Method, path, time, nonce);
        byte[] signedBody = ClusterCrypto.Encrypt(session.ToServer, Encoding.UTF8.GetBytes(signedPlain), context);
        byte[] sentBody = sentPlain is null ? signedBody : ClusterCrypto.Encrypt(session.ToServer, Encoding.UTF8.GetBytes(sentPlain), context);
        HttpRequestMessage request = new(method, _url + path);
        request.Headers.Add(ClusterAuth.TimeHeader, time.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(ClusterAuth.NonceHeader, nonce);
        request.Headers.Add(ClusterCrypto.SessionHeader, session.Id);
        request.Headers.Add(ClusterAuth.BodyHashHeader, ClusterAuth.BodyHash(signedBody));
        request.Headers.Add(ClusterAuth.SignatureHeader, ClusterAuth.SignRequest(key, method.Method, path, time, nonce, signedBody, session.Id));
        if (sentBody.Length > 0) request.Content = new ByteArrayContent(sentBody);
        return request;
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, HttpRequestMessage request)
    {
        (HttpStatusCode status, string body, _) = await SendSeeingSignatureAsync(client, request);
        return (status, body);
    }

    /// <summary>As <see cref="SendAsync"/>, and whether the reply carries the server's signature header.</summary>
    private static async Task<(HttpStatusCode Status, string Body, bool Signed)> SendSeeingSignatureAsync(HttpClient client, HttpRequestMessage request)
    {
        using (request)
        using (HttpResponseMessage response = await client.SendAsync(request))
            return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.Contains(ClusterAuth.SignatureHeader));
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
        using HttpClient client = NoProxyHttp.Client();

        using HttpResponseMessage response = await client.GetAsync($"{_url}/health");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_client_with_another_key_is_refused()
    {
        // The server's own check: sent by hand, so the client's check of the reply plays no part
        string other = ClusterAuth.DeriveSecret("other-token");
        int ran = 0;
        _server.Map("POST", "/count", r =>
        {
            Interlocked.Increment(ref ran);
            return _server.RespondAsync(r, 200, new SuccessResponse { success = true });
        });
        using HttpClient client = NoProxyHttp.Client();
        HandSession session = await HelloAsync(client);

        // On a live session, so only the key that signed can be the reason: the same call signed with the cluster key runs
        (HttpStatusCode right, _, bool rightSigned) = await SendSeeingSignatureAsync(client, OnSession(session, HttpMethod.Post, "/count", "{}"));
        (HttpStatusCode wrong, string wrongBody, bool wrongSigned) = await SendSeeingSignatureAsync(client, OnSession(session, HttpMethod.Post, "/count", "{}", secret: other));
        (HttpStatusCode hello, string helloBody, bool helloSigned) = await SendSeeingSignatureAsync(client, Signed(HttpMethod.Post, ClusterCrypto.HelloPath, HelloBody(), secret: other));

        Assert.Equal((HttpStatusCode.OK, true), (right, rightSigned));
        Assert.Equal((HttpStatusCode.Unauthorized, false), (wrong, wrongSigned));
        Assert.Contains("Unauthorized", wrongBody);
        Assert.Equal((HttpStatusCode.Unauthorized, false), (hello, helloSigned));
        Assert.Contains("Unauthorized", helloBody);
        Assert.Equal(1, Volatile.Read(ref ran)); // the handler ran for the right key only

        // And the client, which also refuses a reply not signed with its own key, gets an error
        using ShardHttpClient otherClient = new(other);
        await Assert.ThrowsAsync<ClusterHttpException>(() => otherClient.GetAsync<SuccessResponse>($"{_url}/health"));
    }

    private static string HelloBody()
    {
        using ECDiffieHellman key = ClusterCrypto.NewKeyPair();
        return $$"""{"key":"{{Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())}}"}""";
    }

    [Fact]
    public async Task A_repeated_request_is_refused()
    {
        using HttpClient client = NoProxyHttp.Client();
        string nonce = ClusterAuth.NewNonce();
        long time = ClusterAuth.NowMs();
        string hello = HelloBody();

        (HttpStatusCode first, _) = await SendAsync(client, Signed(HttpMethod.Post, ClusterCrypto.HelloPath, hello, timeMs: time, nonce: nonce));
        (HttpStatusCode again, _) = await SendAsync(client, Signed(HttpMethod.Post, ClusterCrypto.HelloPath, hello, timeMs: time, nonce: nonce));

        Assert.Equal(HttpStatusCode.OK, first);
        Assert.Equal(HttpStatusCode.Unauthorized, again);
    }

    [Fact]
    public async Task A_signed_request_without_a_session_is_refused()
    {
        using HttpClient client = NoProxyHttp.Client();

        (HttpStatusCode status, string body) = await SendAsync(client, Signed(HttpMethod.Post, "/echo", """{"process_id":"w1"}"""));

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Contains("session", body);
    }

    [Fact]
    public async Task Bodies_on_the_wire_are_encrypted_both_ways()
    {
        // A relay in the middle records what passes
        List<string> seen = [];
        (HttpListener relay, string relayUrl) = Cluster.OnFreePort(url =>
        {
            HttpListener listener = new();
            listener.Prefixes.Add(url + "/");
            return listener;
        }, listener => listener.Start());
        using HttpListener relayed = relay;
        using HttpClient forward = NoProxyHttp.Client();
        Task relaying = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                HttpListenerContext context = await relay.GetContextAsync();
                using MemoryStream body = new();
                await context.Request.InputStream.CopyToAsync(body);
                using HttpRequestMessage copy = new(new HttpMethod(context.Request.HttpMethod), _url + context.Request.Url!.PathAndQuery);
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

        UnregisterRequest? echo;
        try
        {
            echo = await client.PostAsync<UnregisterRequest, UnregisterRequest>($"{relayUrl}/echo", new UnregisterRequest("secret-worker"));
            await relaying.WaitAsync(TimeSpan.FromSeconds(30)); // fails with a message if the client sends a different number of requests
        }
        finally
        {
            // Whatever failed above, the relay ends and its task is observed: stopping the listener ends a wait for a request
            // that never comes, and that wait's own failure is of no interest then
            relay.Close();
            try { await relaying.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception) { /* the test's own result is the one that counts */ }
        }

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
        using HttpClient client = NoProxyHttp.Client();
        HandSession session = await HelloAsync(client);

        // On a live session, so only the time can be the reason: the same request made now is answered
        (HttpStatusCode fresh, _) = await SendAsync(client, OnSession(session, HttpMethod.Get, "/health", ""));
        (HttpStatusCode stale, string body) = await SendAsync(client, OnSession(session, HttpMethod.Get, "/health", "", timeMs: ClusterAuth.NowMs() - 60_000));

        Assert.Equal(HttpStatusCode.OK, fresh);
        Assert.Equal(HttpStatusCode.Unauthorized, stale);
        Assert.Contains("Unauthorized", body); // the freshness check's refusal, not the unknown-session one
        Assert.DoesNotContain("session", body);
    }

    [Fact]
    public async Task A_changed_body_is_refused()
    {
        using HttpClient client = NoProxyHttp.Client();
        HandSession session = await HelloAsync(client);

        // On a live session, so the body's signature is what is checked: the body as signed is answered
        (HttpStatusCode signed, _) = await SendAsync(client, OnSession(session, HttpMethod.Post, "/echo", """{"process_id":"w1"}"""));
        (HttpStatusCode changed, string body) = await SendAsync(client, OnSession(session, HttpMethod.Post, "/echo", """{"process_id":"w1"}""", sentPlain: """{"process_id":"w2"}"""));

        Assert.Equal(HttpStatusCode.OK, signed);
        Assert.Equal(HttpStatusCode.Unauthorized, changed);
        Assert.Contains("Unauthorized", body); // the signature check's refusal, not the unknown-session one
        Assert.DoesNotContain("session", body);
    }

    [Fact]
    public async Task A_body_over_1_MB_on_a_session_gets_413()
    {
        using ShardHttpClient client = new(Cluster.Secret);

        ClusterHttpException error = await Assert.ThrowsAsync<ClusterHttpException>(() => client.PostAsync($"{_url}/echo", new string('a', ShardHttpServer.MaxBodyBytes + 1)));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, error.StatusCode);
    }

    [Fact]
    public async Task A_large_body_without_a_session_is_refused_before_it_is_read()
    {
        using HttpClient client = NoProxyHttp.Client();
        string body = new('a', ShardHttpServer.MaxBodyBytes + 1);

        (HttpStatusCode status, string reply, bool signed) = await SendSeeingSignatureAsync(client, Signed(HttpMethod.Post, "/echo", body));

        // The signed refusal for a missing session, which the server sends before it reads or sizes the body (a size
        // check or a read would answer 413)
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.True(signed);
        Assert.Contains("Unknown or ended session", reply);
    }

    [Fact]
    public async Task A_key_exchange_over_8_KB_gets_413()
    {
        using HttpClient client = NoProxyHttp.Client();
        string body = new('a', ShardHttpServer.MaxHelloBytes + 1);

        (HttpStatusCode status, _) = await SendAsync(client, Signed(HttpMethod.Post, ClusterCrypto.HelloPath, body));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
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

    private static (HttpListener Listener, string Url) StartFakeServer() => Cluster.OnFreePort(url =>
    {
        HttpListener listener = new();
        listener.Prefixes.Add(url + "/");
        return listener;
    }, listener => listener.Start());

    [Fact]
    public async Task An_unsigned_response_is_refused()
    {
        (HttpListener listener, string url) = StartFakeServer();
        using HttpListener fake = listener;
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
        (HttpListener listener, string url) = StartFakeServer();
        using HttpListener fake = listener;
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
    private readonly NativeLogger _logger = new(LogLevel.Warning);
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private string _url = string.Empty;
    private ShardCoordinator _coordinator = null!;
    private EchoingWorkers _workers = null!;

    private ClusterTimings Timings { get; set; } = Cluster.Fast;

    public async Task InitializeAsync()
    {
        (_coordinator, _url) = await Cluster.StartOriginalAsync(4, Timings, _logger);
        _workers = new EchoingWorkers(_client, _url);
    }

    public async Task DisposeAsync()
    {
        // Every disposal runs even when stopping the coordinator throws
        await Cluster.DisposeAllAsync([], [_coordinator], [_client]);
    }

    /// <summary>Sends a hand-built heartbeat that echoes the worker's latest token, as a real worker does.</summary>
    private async Task<HeartbeatReply?> SendAsync(WorkerHeartbeat heartbeat) => await _workers.SendAsync(heartbeat);

    [Fact]
    public async Task Running_shards_are_kept_and_never_given_to_a_second_worker()
    {
        // A startup wait far longer than the test, so the answers don't depend on how fast the machine runs
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(4, Timings with { StartupGrace = TimeSpan.FromMinutes(10) }, _logger);
        using ShardCoordinator owned = coordinator;
        EchoingWorkers workers = new(_client, url);

        // a's first heartbeat registers it; it counts toward the majority (the coordinator and a) once it echoes a token
        await workers.SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1]));
        HeartbeatReply? a = await workers.SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1]));
        HeartbeatReply? b = await workers.SendAsync(Cluster.Heartbeat("b", total: 4, running: [1, 2]));

        Assert.True(a!.LeaseGranted);
        Assert.True(b!.LeaseGranted);
        Assert.Equal(new[] { 0, 1 }, a.Shards);
        Assert.Equal(new[] { 2 }, b!.Shards);
    }

    [Fact]
    public async Task Unreported_shards_wait_for_the_startup_grace()
    {
        // A grace far longer than the test, ended by hand below, so nothing depends on how fast the machine runs
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(4, Timings with { StartupGrace = TimeSpan.FromMinutes(10) }, _logger);
        using ShardCoordinator owned = coordinator;
        EchoingWorkers workers = new(_client, url);

        // a's first heartbeat registers it; the next, echoing its token, is granted, with no shard before the grace ends
        await workers.SendAsync(Cluster.Heartbeat("a"));
        HeartbeatReply? early = await workers.SendAsync(Cluster.Heartbeat("a"));
        Assert.True(early!.LeaseGranted);
        Assert.Empty(early.Shards);

        await Stage3State.EndGraceAsync(coordinator);

        HeartbeatReply? later = null;
        await Cluster.WaitUntilAsync(async () =>
        {
            later = await workers.SendAsync(Cluster.Heartbeat("a", total: 4));
            return later!.Shards.Count == 4;
        }, TimeSpan.FromSeconds(10), () => $"a has [{string.Join(",", later?.Shards ?? [])}]");
    }

    [Fact]
    public async Task A_moving_shard_starts_only_after_the_old_worker_stops_it()
    {
        await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1, 2, 3]));

        // The grace is over (moved back by hand, not waited for), so b joining takes half of a's shards. a's heartbeats
        // before and after keep it counted toward the majority and not dropped.
        await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1, 2, 3]));
        await Stage3State.EndGraceAsync(_coordinator);
        await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1, 2, 3]));
        HeartbeatReply? bFirst = await SendAsync(Cluster.Heartbeat("b", total: 4));
        HeartbeatReply? a = await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1, 2, 3]));
        int[] moved = Enumerable.Range(0, 4).Except(a!.Shards).ToArray();
        HeartbeatReply? bStillWaiting = await SendAsync(Cluster.Heartbeat("b", total: 4));
        await SendAsync(Cluster.Heartbeat("a", total: 4, running: a.Shards.ToArray()));
        HeartbeatReply? bAfter = await SendAsync(Cluster.Heartbeat("b", total: 4));

        Assert.True(bFirst!.LeaseGranted); // the coordinator and a are 2 of 3, so b's empty lists mean something
        Assert.Empty(bFirst.Shards);
        Assert.Equal(2, moved.Length);
        Assert.True(bStillWaiting!.LeaseGranted);
        Assert.Empty(bStillWaiting.Shards);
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
        await Cluster.WaitUntilAsync(async () =>
        {
            await SendAsync(Cluster.Heartbeat("a", total: 4));
            await SendAsync(Cluster.Heartbeat("b", total: 4));
            state = await _client.GetAsync<ClusterState>($"{_url}/cluster");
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
        // Lease, drop and grace far longer than the test, and the grace ended by hand: only the unregister can free a's
        // shards (a silent a would otherwise be dropped, and its shards moved, without any unregister)
        ClusterTimings slow = Timings with { Lease = TimeSpan.FromMinutes(5), DropAfter = TimeSpan.FromMinutes(6), StartupGrace = TimeSpan.FromMinutes(10) };
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(4, slow, _logger);
        using ShardCoordinator owned = coordinator;
        EchoingWorkers workers = new(_client, url);
        for (int round = 0; round < 2; round++) // the second round echoes the first's tokens, so a and b count
        {
            await workers.SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1]));
            await workers.SendAsync(Cluster.Heartbeat("b", total: 4, running: [2, 3]));
        }

        await _client.PostAsync($"{url}/unregister", new UnregisterRequest("a", Cluster.TestInstance, Cluster.NextSequence()));
        FieldInfo startedAt = CoordinatorField("_startedAt"), graceOver = CoordinatorField("_graceOver");
        startedAt.SetValue(coordinator, Stopwatch.GetTimestamp() - Stopwatch.Frequency * 3600);
        await Cluster.WaitUntilAsync(() => (bool)graceOver.GetValue(coordinator)!, TimeSpan.FromSeconds(10), () => "the startup grace never ended");

        HeartbeatReply? b = null;
        await Cluster.WaitUntilAsync(async () =>
        {
            b = await workers.SendAsync(Cluster.Heartbeat("b", total: 4, running: [2, 3]));
            return b.Shards.Count == 4;
        }, TimeSpan.FromSeconds(10), () => $"b has [{string.Join(",", b?.Shards ?? [])}]");
        Assert.True(b!.LeaseGranted);
    }

    private static CoordinatorHandoffData Handoff(long term, params PeerNodeState[] peers) => new(
        Term: term,
        FromCoordinatorId: "w9",
        TotalShards: 4,
        MaxConcurrency: 1,
        Members: [new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, "http://old", true), .. peers.Select((p, i) => new SuccessionEntry(i + 2, p.ProcessId, p.Url, false))],
        Peers: peers.ToList(),
        FromInstance: Cluster.TestInstance,
        Sequence: Cluster.NextSequence());

    private static PeerNodeState Peer(string id, params int[] shards) => new(id, $"http://{id}.test", shards.ToList(), shards.ToList(), null, 0, null);

    private static FieldInfo CoordinatorField(string name)
        => typeof(ShardCoordinator).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(nameof(ShardCoordinator), name);

    [Fact]
    public async Task A_handoff_is_merged_with_the_workers_already_known()
    {
        await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1]));
        long before = _coordinator.Term;

        CoordinatorHandoffReply? reply = await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>(
            $"{_url}/coordinator/handoff", Handoff(1, Peer("a", 3) with { MillisSinceHeartbeat = 10_000 }, Peer("b", 2)));
        ClusterState? state = await _client.GetAsync<ClusterState>($"{_url}/cluster");
        HeartbeatReply? a = await SendAsync(Cluster.Heartbeat("a", total: 4, running: [0, 1]));

        Assert.True(reply!.Accepted);
        Assert.Equal(before + 1, reply.Term); // one past its own term, which is above the handoff's 1
        Assert.Equal(new[] { "a", "b" }, state!.Nodes.Select(n => n.ProcessId).Order());
        // What the coordinator heard from a itself wins over the handoff's copy
        Assert.Equal(new[] { 0, 1 }, a!.Shards);
        Assert.Equal(new[] { 2 }, state.Nodes.Single(n => n.ProcessId == "b").Shards);
    }

    [Fact]
    public async Task A_handoff_from_a_higher_term_moves_the_term_past_it_and_workers_on_that_term_are_accepted()
    {
        long before = _coordinator.Term;
        long handed = before + 1000;

        CoordinatorHandoffReply? reply = await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>(
            $"{_url}/coordinator/handoff", Handoff(handed, Peer("a", 0)));
        HeartbeatReply? onNewTerm = await SendAsync(Cluster.Heartbeat("a", term: handed + 1, total: 4, running: [0]));
        ClusterHttpException ahead = await Assert.ThrowsAsync<ClusterHttpException>(() => SendAsync(Cluster.Heartbeat("a", term: handed + 2, total: 4, running: [0])));
        HealthCheckResponse? health = await _client.GetAsync<HealthCheckResponse>($"{_url}/health");

        Assert.Equal(handed + 1, reply!.Term);
        Assert.Equal(handed + 1, onNewTerm!.Term);
        Assert.True(onNewTerm.LeaseGranted);
        Assert.Equal(HttpStatusCode.Conflict, ahead.StatusCode);
        Assert.True(health!.IsActiveCoordinator); // the original refuses a newer term but stays in charge
        Assert.Equal(handed + 1, health.Term);
    }

    [Fact]
    public async Task After_a_handoff_unreported_shards_wait_for_the_startup_grace_again()
    {
        // A grace far longer than the test, ended by hand below, so nothing depends on how fast the machine runs
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(4, Timings with { StartupGrace = TimeSpan.FromMinutes(10) }, _logger);
        using ShardCoordinator owned = coordinator;
        FieldInfo startedAt = CoordinatorField("_startedAt"), graceOver = CoordinatorField("_graceOver");
        startedAt.SetValue(coordinator, Stopwatch.GetTimestamp() - Stopwatch.Frequency * 3600);
        await Cluster.WaitUntilAsync(() => (bool)graceOver.GetValue(coordinator)!, TimeSpan.FromSeconds(10), () => "the first startup grace never ended");

        await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{url}/coordinator/handoff", Handoff(1, Peer("a", 0)));
        bool overAfterHandoff = (bool)graceOver.GetValue(coordinator)!;
        HeartbeatReply? early = await _client.PostAsync<WorkerHeartbeat, HeartbeatReply>($"{url}/heartbeat", Cluster.Heartbeat("a", total: 4, running: [0]));

        Assert.False(overAfterHandoff); // the wait starts again; ten minutes can't pass before the heartbeat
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
/// A temporary coordinator, as a worker starts one when it takes over: it steps down for a newer term or without a
/// majority, and hands the cluster back to the original, pointing workers to it.
/// </summary>
public sealed class TemporaryCoordinatorTests : IDisposable
{
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private readonly ShardHttpServer _server;
    private readonly string _url;
    private readonly EchoingWorkers _workers;

    public TemporaryCoordinatorTests()
    {
        (_server, _url) = Cluster.StartServer();
        _workers = new EchoingWorkers(_client, _url);
    }

    public void Dispose()
    {
        _client.Dispose();
        _server.Dispose();
    }

    private NativeLogger Logger => new(LogLevel.Information, m => _log.Enqueue($"{m.Level} {m.Message}"));

    private ShardCoordinator Temporary(long term, ClusterTimings timings, string? originalUrl, params SuccessionEntry[] members) => new(new CoordinatorSetup
    {
        Server = _server,
        OwnsServer = false,
        Client = new ShardHttpClient(Cluster.Secret),
        OwnsClient = true,
        Id = "t",
        Url = _url,
        Logger = Logger,
        IsOriginal = false,
        OriginalUrl = originalUrl,
        Term = term,
        TotalShards = 4,
        Members = members,
        Timings = timings
    });

    /// <summary>Sends a hand-built heartbeat that echoes the worker's latest token, as a real worker does.</summary>
    private async Task<HeartbeatReply?> SendAsync(WorkerHeartbeat heartbeat) => await _workers.SendAsync(heartbeat);

    [Fact]
    public async Task A_temporary_coordinator_steps_down_when_a_worker_follows_a_higher_term()
    {
        using ShardCoordinator temporary = Temporary(100, Cluster.Fast, originalUrl: null);
        await temporary.StartAsync();

        // a's first heartbeat registers it; it counts toward the majority (t and a) once it echoes a token
        await SendAsync(Cluster.Heartbeat("a", term: 100, total: 4));
        HeartbeatReply? same = await SendAsync(Cluster.Heartbeat("a", term: 100, total: 4));
        ClusterHttpException newer = await Assert.ThrowsAsync<ClusterHttpException>(() => SendAsync(Cluster.Heartbeat("b", term: 101, total: 4)));
        bool activeAfter = temporary.IsActive;
        ClusterHttpException afterwards = await Assert.ThrowsAsync<ClusterHttpException>(() => SendAsync(Cluster.Heartbeat("a", term: 100, total: 4)));

        Assert.True(same!.LeaseGranted);
        Assert.Equal(100, same.Term);
        Assert.Equal(HttpStatusCode.Conflict, newer.StatusCode);
        Assert.False(activeAfter);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, afterwards.StatusCode); // no longer coordinating, and nobody to point to
        Assert.Contains(_log, line => line.Contains("stepped down: worker b follows term 101", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_temporary_coordinator_without_a_majority_refuses_leases_and_steps_down_after_the_startup_grace()
    {
        // Four members it never hears from, and itself: 1 of 5
        using ShardCoordinator temporary = Temporary(100, Cluster.Fast, originalUrl: null,
            new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, "http://127.0.0.1:9", true),
            new SuccessionEntry(2, "w2", "http://w2.test", false),
            new SuccessionEntry(3, "w3", "http://w3.test", false),
            new SuccessionEntry(4, "w4", "http://w4.test", false));
        await temporary.StartAsync();

        HeartbeatReply? reply = await SendAsync(Cluster.Heartbeat("a", term: 100, total: 4)); // with a: 2 of 6
        await Cluster.WaitUntilAsync(() => !temporary.IsActive, Cluster.Fast.StartupGrace + TimeSpan.FromSeconds(10), () => string.Join("\n", _log));

        Assert.False(reply!.LeaseGranted);
        Assert.Empty(reply.Shards);
        Assert.False(temporary.IsSteppingDown); // it handed nothing over, so it points nobody anywhere
        Assert.Contains(_log, line => line.Contains("hasn't heard from more than half", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_temporary_coordinator_hands_back_to_the_original_and_points_workers_to_it_until_it_retires()
    {
        (ShardCoordinator original, string originalUrl) = await Cluster.StartOriginalAsync(4, Cluster.Fast, Logger);
        using ShardCoordinator ownedOriginal = original;
        long originalTerm = original.Term;
        // A long linger, so the redirect can be seen however slow the machine is
        ClusterTimings timings = Cluster.Fast with { StepDownLinger = TimeSpan.FromSeconds(5) };
        using ShardCoordinator temporary = Temporary(originalTerm + 50, timings, originalUrl,
            new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, originalUrl, true));

        await temporary.StartAsync();
        await Cluster.WaitUntilAsync(() => temporary.IsSteppingDown, TimeSpan.FromSeconds(10), () => string.Join("\n", _log));
        HeartbeatReply? redirected = await SendAsync(Cluster.Heartbeat("a", term: originalTerm + 50, total: 4));
        await Cluster.WaitUntilAsync(() => original.Term == originalTerm + 51, TimeSpan.FromSeconds(10), () => $"original term {original.Term}\n{string.Join("\n", _log)}");
        await Cluster.WaitUntilAsync(() => temporary.IsRetired, timings.StepDownLinger + TimeSpan.FromSeconds(10), () => string.Join("\n", _log));
        ClusterHttpException retired = await Assert.ThrowsAsync<ClusterHttpException>(() => SendAsync(Cluster.Heartbeat("a", term: originalTerm + 50, total: 4)));

        Assert.False(redirected!.LeaseGranted);
        Assert.Empty(redirected.Shards);
        Assert.Equal(originalUrl, redirected.MovedTo);
        Assert.True(original.IsActive);
        Assert.False(temporary.IsActive);
        Assert.Equal(HttpStatusCode.NotFound, retired.StatusCode); // its routes are gone
    }
}

/// <summary>
/// Real coordinators and workers talking over HTTP, with fake shards that record where each one runs.
/// </summary>
public class ClusterFailoverTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ShardLedger _ledger = new();
    private readonly ConcurrentQueue<DistributedWorker> _workers = new();
    private readonly ConcurrentQueue<ShardCoordinator> _coordinators = new();

    private NativeLogger Logger => new(LogLevel.Information, m => _log.Enqueue($"{m.Timestamp:HH:mm:ss.fff} {m.Level} {m.Message}"));

    private string Details() => $"running {_ledger.Describe()}; problems: {string.Join("; ", _ledger.Problems)}\n{string.Join("\n", _log.TakeLast(40))}";

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Stops every worker, then every coordinator, whatever the test did, going on past a failure.</summary>
    public Task DisposeAsync() => Cluster.DisposeAllAsync(_workers, _coordinators);

    private async Task<(DistributedWorker Worker, FakeShardHost Host)> StartWorkerAsync(string id, string coordinatorUrl, ClusterTimings timings)
    {
        FakeShardHost host = new(id, _ledger);
        (DistributedWorker worker, _) = await Cluster.StartOnFreePortAsync(
            url => new DistributedWorker(Cluster.Secret, Logger, id, url, coordinatorUrl, host, ownsHost: false, timings),
            w => w.StartAsync());
        _workers.Enqueue(worker);
        return (worker, host);
    }

    private async Task<(ShardCoordinator Coordinator, string Url)> StartOriginalAsync(int shards, ClusterTimings timings)
    {
        (ShardCoordinator coordinator, string url) = await Cluster.StartOriginalAsync(shards, timings, Logger);
        _coordinators.Enqueue(coordinator);
        return (coordinator, url);
    }

    private static T WorkerField<T>(DistributedWorker worker, string name)
        => (T)(typeof(DistributedWorker).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(worker)
               ?? throw new MissingFieldException(nameof(DistributedWorker), name));

    /// <summary>
    /// Waits until every worker has had a heartbeat accepted that it sent at least <paramref name="after"/> past
    /// <paramref name="since"/> (a Stopwatch timestamp). The workers and coordinators read the Stopwatch, so this is how a test
    /// lets a period of cluster time pass and sees it pass in the workers, rather than sleeping for a guess of the same length.
    /// </summary>
    private Task WaitForAcceptedHeartbeatsAsync(IEnumerable<DistributedWorker> workers, long since, TimeSpan after)
    {
        DistributedWorker[] all = workers.ToArray();
        return Cluster.WaitUntilAsync(
            () => all.All(w => Stopwatch.GetElapsedTime(since, WorkerField<long>(w, "_lastAccepted")) >= after),
            TimeSpan.FromSeconds(30), Details);
    }

    [Fact]
    public async Task Every_shard_runs_once_and_a_leaving_worker_hands_its_shards_on()
    {
        (_, string url) = await StartOriginalAsync(6, Cluster.Fast);
        (DistributedWorker Worker, FakeShardHost Host)[] started = await Task.WhenAll(
            StartWorkerAsync("w1", url, Cluster.Fast), StartWorkerAsync("w2", url, Cluster.Fast), StartWorkerAsync("w3", url, Cluster.Fast));
        FakeShardHost h1 = started[0].Host, h2 = started[1].Host, h3 = started[2].Host;

        await Cluster.WaitUntilAsync(() => _ledger.Running.Length == 6 && new[] { h1, h2, h3 }.All(h => h.GetShardIds().Length == 2),
            TimeSpan.FromSeconds(10), Details);

        await started[2].Worker.StopAsync();
        await Cluster.WaitUntilAsync(() => _ledger.Running.Length == 6 && h3.GetShardIds().Length == 0 && h1.GetShardIds().Length == 3,
            TimeSpan.FromSeconds(10), Details);

        Assert.Empty(_ledger.Problems);
        Assert.Equal(1, h1.MaxConcurrency);
    }

    [Fact]
    public async Task A_worker_that_loses_its_coordinator_stops_its_shards_when_the_lease_ends()
    {
        (ShardCoordinator coordinator, string url) = await StartOriginalAsync(4, Cluster.Fast);
        (DistributedWorker w1, FakeShardHost h1) = await StartWorkerAsync("w1", url, Cluster.Fast);
        await Cluster.WaitUntilAsync(() => h1.GetShardIds().Length == 4, TimeSpan.FromSeconds(10), Details);

        // One worker and the lost coordinator: 1 of 2 is no majority, so nobody may take over
        await coordinator.StopAsync();
        await Cluster.WaitUntilAsync(() => h1.GetShardIds().Length == 0, TimeSpan.FromSeconds(5), Details);

        // Measured on the worker's own clock, from the last heartbeat the coordinator accepted to the stop: no
        // accepted heartbeat can come after the coordinator stopped, so this is the time the shards were held
        long lastAccepted = WorkerField<long>(w1, "_lastAccepted");
        TimeSpan held = Stopwatch.GetElapsedTime(lastAccepted, h1.LastStoppedAt);
        Assert.True(held >= Cluster.Fast.Lease, $"stopped {held.TotalMilliseconds:F0}ms after the last accepted heartbeat");
        Assert.Null(w1.HostedCoordinator);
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
        (ShardCoordinator original, string url) = await StartOriginalAsync(6, timings);
        (DistributedWorker w1, FakeShardHost h1) = await StartWorkerAsync("w1", url, timings);
        (DistributedWorker w2, FakeShardHost h2) = await StartWorkerAsync("w2", url, timings);
        (DistributedWorker w3, FakeShardHost h3) = await StartWorkerAsync("w3", url, timings);
        await Cluster.WaitUntilAsync(() => _ledger.Running.Length == 6 && new[] { h1, h2, h3 }.All(h => h.GetShardIds().Length == 2),
            TimeSpan.FromSeconds(15), Details);
        int stopsBefore = _ledger.Stops;
        long originalTerm = original.Term;

        // The coordinator is lost: w1 is first in succession order and takes over
        await original.StopAsync();
        long lost = Stopwatch.GetTimestamp();
        await Cluster.WaitUntilAsync(() => w1.HostedCoordinator is { IsActive: true } && w2.CoordinatorUrl == w1.CoordinatorUrl && w3.CoordinatorUrl == w1.CoordinatorUrl,
            TimeSpan.FromSeconds(10), Details);
        // Past the old lease: every worker has a heartbeat accepted that it sent a whole lease after the loss, so the new
        // coordinator renewed it, and a worker that had let it lapse would have stopped its shards before that
        await WaitForAcceptedHeartbeatsAsync([w1, w2, w3], lost, timings.Lease);

        Assert.Equal(stopsBefore, _ledger.Stops);
        Assert.Equal(6, _ledger.Running.Length);
        Assert.True(w1.HostedCoordinator!.Term > originalTerm, $"took over with term {w1.HostedCoordinator.Term}, the original had {originalTerm}");

        // The original comes back on the same address and is handed the cluster. The address has to be the same, so
        // this one start can't move to another port if something took it meanwhile.
        ShardCoordinator restarted = Cluster.Original(url, 6, timings, Logger);
        _coordinators.Enqueue(restarted);
        await restarted.StartAsync();
        await Cluster.WaitUntilAsync(() => new[] { w1, w2, w3 }.All(w => w.CoordinatorUrl == url) && w1.HostedCoordinator is null,
            TimeSpan.FromSeconds(10), Details);
        long handedBack = Stopwatch.GetTimestamp();
        await WaitForAcceptedHeartbeatsAsync([w1, w2, w3], handedBack, timings.HeartbeatInterval * 4); // the new coordinator has been heard from a few times, not a guessed sleep

        Assert.True(restarted.IsActive);
        Assert.Equal(stopsBefore, _ledger.Stops);
        Assert.Equal(6, _ledger.Running.Length);
        Assert.Empty(_ledger.Problems);
    }

    [Fact]
    public async Task A_worker_takes_over_only_when_more_than_half_of_the_members_have_lost_their_coordinator()
    {
        (ShardCoordinator coordinator, string url) = await StartOriginalAsync(4, Cluster.Fast);
        long originalTerm = coordinator.Term;
        (DistributedWorker w1, _) = await StartWorkerAsync("w1", url, Cluster.Fast);

        // Two more members, b and c, that answer health checks as this test says: still following a coordinator, or not.
        // They join after w1, so w1 is first in succession order among the workers.
        bool peersHaveCoordinator = true;
        (ShardHttpServer b, string bUrl) = Cluster.StartServer();
        (ShardHttpServer c, string cUrl) = Cluster.StartServer();
        using ShardHttpServer bServer = b, cServer = c;
        foreach ((ShardHttpServer server, string id) in new[] { (b, "b"), (c, "c") })
        {
            server.Map("GET", "/health", r => server.RespondAsync(r, 200, new HealthCheckResponse(
                Status: "healthy", ProcessId: id, IsCoordinator: false, IsActiveCoordinator: false,
                HasCoordinator: Volatile.Read(ref peersHaveCoordinator), Term: 0, Shards: [], Timestamp: ClusterAuth.NowMs())));
        }
        using ShardHttpClient client = new(Cluster.Secret);
        EchoingWorkers peers = new(client, url); // b and c echo their tokens, so they count toward the majority as w1 does
        using CancellationTokenSource beating = new();
        Task beats = Task.Run(async () =>
        {
            while (!beating.IsCancellationRequested)
            {
                foreach ((string id, string listen) in new[] { ("b", bUrl), ("c", cUrl) })
                    await peers.SendAsync(Cluster.Heartbeat(id, total: 4) with { ListenUrl = listen });
                await Task.Delay(50);
            }
        });
        try
        {
            await Cluster.WaitUntilAsync(() => WorkerField<SuccessionManager>(w1, "_members").Count == 4 && WorkerField<int>(w1, "_totalShards") == 4,
                TimeSpan.FromSeconds(10), Details);
        }
        finally
        {
            // Whatever the wait did, the heartbeats stop and their task is observed (a failure of its own is of no interest then)
            await beating.CancelAsync();
            try { await beats.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (Exception) { /* the test's own result is the one that counts */ }
        }

        // The coordinator is lost. b and c still have one, so w1 alone is 1 of 4 and must not take over.
        await coordinator.StopAsync();
        await Cluster.WaitUntilAsync(() => _log.Any(line => line.Contains("Worker w1: no coordinator found, and only 1 of 4 members have lost theirs", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(10), Details);
        Assert.Null(w1.HostedCoordinator);

        // b and c lose theirs too: 3 of 4 vote, and w1, first of them in succession order, takes over with a newer term
        Volatile.Write(ref peersHaveCoordinator, false);
        ShardCoordinator? hosted = null;
        await Cluster.WaitUntilAsync(() => (hosted = w1.HostedCoordinator) is not null, TimeSpan.FromSeconds(10), Details);

        Assert.True(hosted!.Term > originalTerm, $"took over with term {hosted.Term}, the original had {originalTerm}");
        Assert.Equal(w1.CoordinatorUrl, WorkerField<string>(w1, "_workerUrl"));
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

        // No ID, no address, a repeated ID, and the original listed last
        members.LoadFrom([
            new SuccessionEntry(1, "w1", "http://w1", false),
            new SuccessionEntry(2, "", "http://x", false),
            new SuccessionEntry(3, "w2", "", false),
            new SuccessionEntry(4, "w1", "http://again", false),
            new SuccessionEntry(5, "coordinator", "http://c", true)
        ]);
        Assert.Equal(new[] { ("coordinator", 1, "http://c"), ("w1", 2, "http://w1") }, members.GetAll().Select(m => (m.ProcessId, m.Position, m.Url)));
        Assert.Equal(-1, members.GetPosition("w2"));

        // Nothing at all empties the list
        members.LoadFrom(null);
        Assert.Empty(members.GetAll());

        // Positions are taken in order, then renumbered without gaps
        members.LoadFrom([new SuccessionEntry(9, "coordinator", "http://c", true), new SuccessionEntry(5, "w1", "http://w1", false)]);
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

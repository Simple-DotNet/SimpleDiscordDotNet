using System.Collections.Concurrent;
using System.Net;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round 10, S-1: the checks on IDs, addresses and error texts that cluster nodes send each other judge whole characters
/// (runes), so a formatting character above U+FFFF, which is two UTF-16 chars, is refused as the BMP ones are, and so is an
/// unpaired surrogate. Every such character is written as an escape, never as itself.
/// </summary>
public class Stage10ClusterIdRuneTests
{
    // Format characters above U+FFFF: a tag letter, the language tag, the last tag character, a musical symbol, a shorthand format control
    public static TheoryData<string> AstralFormatCharacters => new()
    {
        { "\U000E0041" },
        { "\U000E0001" },
        { "\U000E007F" },
        { "\U0001D173" },
        { "\U0001BCA0" },
    };

    // A broken surrogate can't be passed as theory data (the data is written out as text, which replaces it), so these are used from a Fact
    private static readonly string[] BrokenSurrogates =
    [
        "\uD800",           // a high surrogate alone
        "\uDC00",           // a low surrogate alone
        "\uDC00\uD800",     // in the wrong order: neither is paired
    ];

    [Theory]
    [MemberData(nameof(AstralFormatCharacters))]
    public void An_ID_with_a_formatting_character_above_FFFF_is_refused(string character)
    {
        Assert.False(ClusterId.IsValidId("w" + character + "1"));
        Assert.False(ClusterId.IsValidId(character));
    }

    [Fact]
    public void An_ID_with_an_unpaired_surrogate_is_refused()
    {
        foreach (string surrogates in BrokenSurrogates)
        {
            Assert.False(ClusterId.IsValidId("w" + surrogates + "1"));
            Assert.False(ClusterId.IsValidId(surrogates));
            Assert.False(ClusterId.IsValidId("w1" + surrogates));   // at the very end
        }
        Assert.True(ClusterId.IsValidId("w😀1"));   // control: a high and a low surrogate in order are one emoji
    }

    [Fact]
    public void A_plain_ID_is_still_accepted_also_with_characters_above_FFFF()
    {
        Assert.True(ClusterId.IsValidId("worker-1"));
        Assert.True(ClusterId.IsValidId("wårker"));             // a BMP letter
        Assert.True(ClusterId.IsValidId("w\U0001F600" + "1"));       // an emoji (a symbol, not a formatting character): two chars, one rune
        Assert.True(ClusterId.IsValidId("w\U00020000" + "1"));       // a letter above U+FFFF
        Assert.False(ClusterId.IsValidId("w\u202E1"));               // the BMP controls stay refused
        Assert.False(ClusterId.IsValidId("w 1"));
        Assert.False(ClusterId.IsValidId("w\n1"));
    }

    [Theory]
    [MemberData(nameof(AstralFormatCharacters))]
    public void An_address_with_a_formatting_character_above_FFFF_is_refused(string character)
    {
        Assert.False(ClusterId.IsValidUrl("http://h.test/" + character + "x"));
        Assert.False(ClusterId.IsValidUrl("http://h.test/x?q=" + character));
        Assert.True(ClusterId.IsValidUrl("http://h.test/x"));        // control: the same address without it
    }

    [Fact]
    public void An_address_with_an_unpaired_surrogate_is_refused()
    {
        Assert.False(ClusterId.IsValidUrl("http://h.test/\uD800x"));
    }

    [Theory]
    [MemberData(nameof(AstralFormatCharacters))]
    public void A_machine_name_with_a_formatting_character_above_FFFF_gives_one_dash_for_it_and_a_valid_ID(string character)
    {
        string id = ClusterId.DefaultWorkerId("http://+:8080/", "pc" + character + "x");

        Assert.Equal("pc-x-8080", id);
        Assert.True(ClusterId.IsValidId(id));
    }

    [Fact]
    public void A_machine_name_with_an_unpaired_surrogate_gives_one_dash_for_it_and_a_valid_ID()
    {
        string id = ClusterId.DefaultWorkerId("http://+:8080/", "pc\uD800x\uDC00");

        Assert.Equal("pc-x--8080", id);
        Assert.True(ClusterId.IsValidId(id));
    }

    [Fact]
    public void A_machine_name_cut_to_length_never_splits_a_character_above_FFFF()
    {
        // 94 letters leave one char of the 95 the name may have: the two-char emoji doesn't fit, so the name ends before it
        string id = ClusterId.DefaultWorkerId("http://+:8080/", new string('h', 94) + "\U0001F600" + "tail");

        Assert.Equal(new string('h', 94) + "-8080", id);
        Assert.True(ClusterId.IsValidId(id));

        // The same name with room for it keeps the emoji whole
        string roomy = ClusterId.DefaultWorkerId("http://+:8080/", new string('h', 93) + "\U0001F600" + "tail");
        Assert.StartsWith(new string('h', 93) + "\U0001F600", roomy, StringComparison.Ordinal);
        Assert.True(ClusterId.IsValidId(roomy));
    }

    [Fact]
    public void A_worker_with_an_ID_holding_a_tag_character_is_refused()
    {
        ArgumentException refused = Assert.Throws<ArgumentException>(() => new DistributedWorker(Cluster.Secret, new NativeLogger(LogLevel.Warning), "w\U000E0041" + "1",
            "http://127.0.0.1:18090", "http://127.0.0.1:1", new FakeShardHost("w", new ShardLedger()), ownsHost: false, Cluster.Fast));
        Assert.Equal("processId", refused.ParamName);
    }

    [Fact]
    public void A_succession_list_entry_with_a_tag_character_in_its_ID_is_skipped()
    {
        SuccessionManager manager = new();
        manager.LoadFrom([new SuccessionEntry(1, "w1", "http://w1.test", false), new SuccessionEntry(2, "w\U000E0041" + "2", "http://w2.test", false)]);

        Assert.Equal(1, manager.Count);
    }
}

/// <summary>
/// Round 10, S-1: an error text from another node loses a formatting character above U+FFFF as it loses the BMP ones, and
/// keeps what else it says.
/// </summary>
public class Stage10ErrorTextRuneTests
{
    [Fact]
    public async Task A_reason_with_tag_characters_is_kept_without_them()
    {
        using ShardHttpClient client = new(Cluster.Secret);
        (ShardHttpServer server, string url) = Cluster.StartServer();
        using ShardHttpServer owned = server;
        // A tag-letter spelling of "ERROR" between visible words, as it could hide a line a log reader doesn't see
        string tags = string.Concat("ERROR".Select(c => char.ConvertFromUtf32(0xE0000 + c)));
        server.Map("POST", "/refuse", r => server.RespondAsync(r, 400, new HttpErrorResponse { error = "first" + tags + "second\U000E0001" + "third" }));

        ClusterHttpException refused = await Assert.ThrowsAsync<ClusterHttpException>(() => client.PostAsync($"{url}/refuse", new SuccessResponse()));

        Assert.Equal("firstsecondthird", refused.Detail);
        Assert.EndsWith("returned 400: firstsecondthird", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reason_with_an_emoji_keeps_it_whole()
    {
        using ShardHttpClient client = new(Cluster.Secret);
        (ShardHttpServer server, string url) = Cluster.StartServer();
        using ShardHttpServer owned = server;
        server.Map("POST", "/refuse", r => server.RespondAsync(r, 400, new HttpErrorResponse { error = "no \U0001F600 here" }));

        ClusterHttpException refused = await Assert.ThrowsAsync<ClusterHttpException>(() => client.PostAsync($"{url}/refuse", new SuccessResponse()));

        Assert.Equal("no \U0001F600 here", refused.Detail);
    }
}

/// <summary>The same through the text cleaner itself, which the unpaired-surrogate cases need: JSON can't carry one.</summary>
public class Stage10DetailCleanerTests
{
    [Fact]
    public void Tag_characters_and_unpaired_surrogates_are_dropped_and_the_rest_stays()
    {
        Assert.Equal("ab", ShardHttpClient.CleanDetail("a\U000E0041b"));
        Assert.Equal("ab", ShardHttpClient.CleanDetail("a\uD800b"));
        Assert.Equal("ab", ShardHttpClient.CleanDetail("a\uDC00b"));
        Assert.Equal("ab", ShardHttpClient.CleanDetail("ab\uD800"));   // a high surrogate at the very end
        Assert.Equal("a\U0001F600b", ShardHttpClient.CleanDetail("a\U0001F600b"));
        Assert.Equal("a b", ShardHttpClient.CleanDetail("a b"));       // a plain space stays in a text
    }

    [Fact]
    public void A_text_with_nothing_left_gives_null()
    {
        Assert.Null(ShardHttpClient.CleanDetail("\U000E0041\uD800\u202E\n"));
    }

    [Fact]
    public void A_text_cut_to_length_is_never_cut_through_a_character_above_FFFF()
    {
        string cut = ShardHttpClient.CleanDetail(new string('x', ShardHttpClient.MaxDetailLength - 1) + "\U0001F600" + "tail")!;

        Assert.Equal(new string('x', ShardHttpClient.MaxDetailLength - 1) + "...", cut);

        string fits = ShardHttpClient.CleanDetail(new string('x', ShardHttpClient.MaxDetailLength - 2) + "\U0001F600" + "tail")!;
        Assert.Equal(new string('x', ShardHttpClient.MaxDetailLength - 2) + "\U0001F600...", fits);
    }
}

/// <summary>A shard host whose first call to a member throws, then works: <see cref="IShardHost"/> over a <see cref="FakeShardHost"/>.</summary>
internal sealed class Stage10FlakyHost(FakeShardHost inner) : IShardHost
{
    private int _failGetShardIds;
    private int _failStopAll;
    private int _failures;

    /// <summary>The number of calls that threw.</summary>
    public int Failures => Volatile.Read(ref _failures);

    public Stage10FlakyHost FailNextGetShardIds()
    {
        Volatile.Write(ref _failGetShardIds, 1);
        return this;
    }

    public Stage10FlakyHost FailNextStopAll()
    {
        Volatile.Write(ref _failStopAll, 1);
        return this;
    }

    public int[] GetShardIds()
    {
        if (Interlocked.Exchange(ref _failGetShardIds, 0) == 1)
        {
            Interlocked.Increment(ref _failures);
            throw new InvalidOperationException("listing the shards failed once");
        }
        return inner.GetShardIds();
    }

    public ShardInfo[] GetAllShardInfos() => inner.GetAllShardInfos();

    public Task StartAsync(int shardId, int totalShards, CancellationToken ct) => inner.StartAsync(shardId, totalShards, ct);

    public Task StopShardAsync(int shardId) => inner.StopShardAsync(shardId);

    public Task StopAllAsync()
    {
        if (Interlocked.Exchange(ref _failStopAll, 0) == 1)
        {
            Interlocked.Increment(ref _failures);
            throw new InvalidOperationException("stopping the shards failed once");
        }
        return inner.StopAllAsync();
    }

    public void SetMaxConcurrency(int maxConcurrency) => inner.SetMaxConcurrency(maxConcurrency);
}

/// <summary>
/// Round 10, S-2: the lease guard of a worker that has no coordinator's lease (none was ever accepted here) checks every
/// <see cref="ClusterTimings.LeaseGuardInterval"/> (33 ms with the test timings' 1 s lease); a check that throws is logged
/// and the guard goes on, so the shards still stop at a later check. The worker isn't started: the guard is run by hand, so
/// the only time in these tests is that tick, and what they wait for is the shards' stop.
/// </summary>
public class Stage10LeaseGuardTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static (DistributedWorker Worker, FakeShardHost Inner, Stage10FlakyHost Host, ConcurrentQueue<string> Log) Build()
    {
        ShardLedger ledger = new();
        FakeShardHost inner = new("w1", ledger);
        inner.StartAsync(0, 4, CancellationToken.None).GetAwaiter().GetResult();
        inner.StartAsync(1, 4, CancellationToken.None).GetAwaiter().GetResult();
        Stage10FlakyHost host = new(inner);
        ConcurrentQueue<string> log = new();
        NativeLogger logger = new(LogLevel.Information, m => log.Enqueue($"{m.Level} {m.Message}"));
        DistributedWorker worker = new(Cluster.Secret, logger, "w1", Cluster.FreeUrl(), "http://127.0.0.1:1", host, ownsHost: false, Cluster.Fast);
        return (worker, inner, host, log);
    }

    [Fact]
    public async Task A_lease_guard_check_that_throws_while_listing_the_shards_is_logged_and_the_shards_stop_at_a_later_check()
    {
        (DistributedWorker worker, FakeShardHost inner, Stage10FlakyHost host, ConcurrentQueue<string> log) = Build();
        using CancellationTokenSource stop = new();
        try
        {
            host.FailNextGetShardIds();
            Task guard = worker.RunLeaseGuardAsync(stop.Token);

            await Cluster.WaitUntilAsync(() => inner.GetShardIds().Length == 0, Limit, () => string.Join("\n", log));

            Assert.Equal(1, host.Failures);
            Assert.False(guard.IsCompleted);   // the guard is still running
            Assert.Contains(log, line => line.StartsWith("Error ", StringComparison.Ordinal) && line.Contains("listing the shards failed once", StringComparison.Ordinal));
            await stop.CancelAsync();
            await guard.WaitAsync(Limit);
        }
        finally
        {
            await stop.CancelAsync();
            await worker.StopAsync();
            worker.Dispose();
        }
    }

    [Fact]
    public async Task A_lease_guard_check_that_throws_while_stopping_the_shards_is_logged_and_the_shards_stop_at_a_later_check()
    {
        (DistributedWorker worker, FakeShardHost inner, Stage10FlakyHost host, ConcurrentQueue<string> log) = Build();
        using CancellationTokenSource stop = new();
        try
        {
            host.FailNextStopAll();
            Task guard = worker.RunLeaseGuardAsync(stop.Token);

            await Cluster.WaitUntilAsync(() => inner.GetShardIds().Length == 0, Limit, () => string.Join("\n", log));

            Assert.Equal(1, host.Failures);
            Assert.False(guard.IsCompleted);
            Assert.Contains(log, line => line.StartsWith("Error ", StringComparison.Ordinal) && line.Contains("stopping the shards failed once", StringComparison.Ordinal));
            await stop.CancelAsync();
            await guard.WaitAsync(Limit);
        }
        finally
        {
            await stop.CancelAsync();
            await worker.StopAsync();
            worker.Dispose();
        }
    }

    [Fact]
    public async Task A_stopped_lease_guard_ends_without_an_error()
    {
        (DistributedWorker worker, FakeShardHost inner, _, ConcurrentQueue<string> log) = Build();
        using CancellationTokenSource stop = new();
        try
        {
            Task guard = worker.RunLeaseGuardAsync(stop.Token);
            await Cluster.WaitUntilAsync(() => inner.GetShardIds().Length == 0, Limit, () => string.Join("\n", log));

            await stop.CancelAsync();
            await guard.WaitAsync(Limit);

            Assert.True(guard.IsCompletedSuccessfully);
            Assert.DoesNotContain(log, line => line.Contains("checking the lease failed", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await worker.StopAsync();
            worker.Dispose();
        }
    }
}

/// <summary>
/// Round 10, L2: the shards held for a process that a new one with the same worker ID replaced. The old process runs shards
/// 0 and 1 when it is replaced, so there is something held (a replaced process with no shards holds nothing, and the
/// hold's release was never reached). The timings are long ones, and no test waits for them.
/// </summary>
public class Stage10ReplacedHoldTests : IAsyncLifetime
{
    private const string InstanceA = "0123456789ABCDEF0123456789ABCDEF";
    private const string InstanceA2 = "FEDCBA9876543210FEDCBA9876543210";
    private const string InstanceB = "00112233445566778899AABBCCDDEEFF";

    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private readonly HttpClient _raw = NoProxyHttp.Client();
    private ShardCoordinator? _coordinator;
    private EchoingWorkers? _workers;
    private string _url = string.Empty;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync([], _coordinator is null ? [] : [_coordinator], [_client, _raw]);

    private async Task<PeerNodeState> NodeAAsync()
    {
        ClusterState? state = await _client.GetAsync<ClusterState>($"{_url}/cluster");
        return Assert.Single(state!.Nodes, n => n.ProcessId == "a");
    }

    [Fact]
    public async Task The_shards_of_a_replaced_process_are_held_until_a_newer_message_of_it_says_it_left()
    {
        (_coordinator, _url) = await Cluster.StartOriginalAsync(4, ClusterSteady.Timings, new NativeLogger(LogLevel.Warning));
        _workers = new EchoingWorkers(_client, _url);
        Wire.Session session = await Wire.HelloAsync(_raw, _url);

        // The old process of a runs shards 0 and 1, b runs 2 and 3
        for (int round = 1; round <= 2; round++)
        {
            await _workers.SendAsync("a", InstanceA, round, 0, 1);
            await _workers.SendAsync("b", InstanceB, round, 2, 3);
        }
        // Its unregister is on the way (sequence 3, after its last heartbeat); and one that is no newer than that heartbeat
        Wire.Request leaving = Wire.OnSession(session, HttpMethod.Post, "/unregister", Wire.Json(new UnregisterRequest("a", InstanceA, 3)));
        Wire.Request notNewer = Wire.OnSession(session, HttpMethod.Post, "/unregister", Wire.Json(new UnregisterRequest("a", InstanceA, 2)));

        // a restarts: the new process runs nothing yet. The startup wait is ended by hand, then it asks for its shards
        for (int round = 1; round <= 2; round++)
        {
            await _workers.SendAsync("a", InstanceA2, round);
            await _workers.SendAsync("b", InstanceB, 2 + round, 2, 3);
        }
        await Stage3State.EndGraceAsync(_coordinator);
        HeartbeatReply whileHeld = await _workers.SendAsync("a", InstanceA2, 3);
        PeerNodeState held = await NodeAAsync();

        (HttpStatusCode refused, _, _) = await Wire.SendAsync(_raw, _url, notNewer);
        HeartbeatReply stillHeld = await _workers.SendAsync("a", InstanceA2, 4);
        PeerNodeState stillHeldNode = await NodeAAsync();

        (HttpStatusCode accepted, _, _) = await Wire.SendAsync(_raw, _url, leaving);
        PeerNodeState freedNode = await NodeAAsync();
        HeartbeatReply freed = await _workers.SendAsync("a", InstanceA2, 5);

        // The hold is there: the replaced process is listed with its shards, and the new one isn't given them
        ReplacedProcessState replaced = Assert.Single(held.Replaced!);
        Assert.Equal(InstanceA, replaced.Instance);
        Assert.Equal(new[] { 0, 1 }, replaced.Shards.Order());
        Assert.True(whileHeld.LeaseGranted);
        Assert.Empty(whileHeld.Shards);
        // A message no newer than the old process's last one doesn't release it
        Assert.Equal(HttpStatusCode.Conflict, refused);
        Assert.Single(stillHeldNode.Replaced!);
        Assert.Empty(stillHeld.Shards);
        // The old process's own unregister does, and the worker (the new process) stays
        Assert.Equal(HttpStatusCode.NoContent, accepted);
        Assert.True(freedNode.Replaced is null or { Count: 0 });
        Assert.Equal(InstanceA2, freedNode.Instance);
        Assert.Equal(new[] { 0, 1 }, freed.Shards.Order());
    }
}

/// <summary>
/// Round 10, F7-3: a temporary coordinator that hands the cluster back sends each worker's grant for
/// <see cref="ClusterTimings.DropAfter"/>, as its own cluster state does, not only for the lease: the original keeps those
/// shards held for the worker as it would have, so a worker cut off right after a grant is not given a rival.
/// </summary>
public class Stage10HandoffGrantTests : IAsyncLifetime
{
    private const string InstanceA = "0123456789ABCDEF0123456789ABCDEF";

    private readonly ShardHttpClient _client = new(Cluster.Secret);
    private readonly ConcurrentQueue<ShardCoordinator> _coordinators = new();
    private readonly ConcurrentQueue<IDisposable> _other = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Cluster.DisposeAllAsync([], _coordinators, [.. _other, _client]);

    [Fact]
    public async Task The_handoff_carries_a_grant_for_DropAfter()
    {
        // A stand-in for the original: it answers as an active original coordinator once told to, and keeps the handoff it gets
        bool back = false;
        CoordinatorHandoffData? received = null;
        (ShardHttpServer original, string originalUrl) = Cluster.OnFreePort(u => new ShardHttpServer(u, Cluster.Secret), s => s.Start());
        _other.Enqueue(original);
        original.Map("GET", "/health", r => original.RespondAsync(r, 200, new HealthCheckResponse(
            "ok", ShardCoordinator.OriginalCoordinatorId, true, Volatile.Read(ref back), true, 1, [], 0)));
        original.Map("POST", "/coordinator/handoff", r =>
        {
            Volatile.Write(ref received, original.ReadJson<CoordinatorHandoffData>(r));
            return original.RespondAsync(r, 200, new CoordinatorHandoffReply(true, 2));
        });

        // A temporary coordinator with a lease of 60 s and DropAfter of 120 s
        (ShardHttpServer tServer, string tUrl) = Cluster.StartServer();
        _other.Enqueue(tServer);
        ShardCoordinator temporary = new(new CoordinatorSetup
        {
            Server = tServer, OwnsServer = false, Client = new ShardHttpClient(Cluster.Secret), OwnsClient = true, Id = "t", Url = tUrl,
            Logger = new NativeLogger(LogLevel.Warning), IsOriginal = false, OriginalUrl = originalUrl, Term = 1, TotalShards = 4, Timings = ClusterSteady.Timings,
            Members = [new SuccessionEntry(1, ShardCoordinator.OriginalCoordinatorId, originalUrl, true)],
        });
        _coordinators.Enqueue(temporary);
        await temporary.StartAsync();
        await Stage3State.EndGraceAsync(temporary);

        // a is granted every shard, and is then cut off: its grant is 90 s old, past the lease and inside DropAfter
        EchoingWorkers workers = new(_client, tUrl);
        await workers.SendAsync("a", InstanceA, 1);
        HeartbeatReply grant = await workers.SendAsync("a", InstanceA, 2);
        Assert.Equal(new[] { 0, 1, 2, 3 }, grant.Shards.Order());
        Stage5State.AgeHearing(temporary, "a", TimeSpan.FromSeconds(90));

        Volatile.Write(ref back, true);
        await Cluster.WaitUntilAsync(() => Volatile.Read(ref received) is not null, TimeSpan.FromSeconds(30), () => "the temporary coordinator never handed the cluster back");

        PeerNodeState a = Assert.Single(received!.Peers, p => p.ProcessId == "a");
        Assert.Equal(new[] { 0, 1, 2, 3 }, a.GrantedShards!.Order());   // with the lease (60 s) instead of DropAfter, this list was empty
    }
}

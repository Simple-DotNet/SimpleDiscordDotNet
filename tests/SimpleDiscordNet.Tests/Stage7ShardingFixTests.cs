using System.Net;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A clock a test sets by hand: the wall clock and the monotonic timestamp (one tick is a millisecond) move only when told to.</summary>
internal sealed class Stage7Clock : TimeProvider
{
    private long _utcMs;
    private long _ticks;

    public Stage7Clock(long utcMs) => _utcMs = utcMs;

    /// <summary>Time passes: the wall clock and the monotonic clock both move on.</summary>
    public void Advance(TimeSpan by)
    {
        Interlocked.Add(ref _utcMs, (long)by.TotalMilliseconds);
        Interlocked.Add(ref _ticks, (long)by.TotalMilliseconds);
    }

    /// <summary>The wall clock is set forward or back without time passing on the monotonic clock.</summary>
    public void StepWallClock(TimeSpan by) => Interlocked.Add(ref _utcMs, (long)by.TotalMilliseconds);

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref _utcMs));

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public override long TimestampFrequency => 1000;
}

/// <summary>Round 7, S-8: the start time a worker reports is its process's start, not the time of the heartbeat.</summary>
public class Stage7StartTimeTests
{
    [Fact]
    public void The_start_time_stays_the_same_as_time_passes_and_follows_a_stepped_wall_clock()
    {
        long start = ClusterAuth.NowMs() - 3_600_000;
        Stage7Clock clock = new(start);
        FakeShardHost host = new("w1", new ShardLedger());
        using DistributedWorker worker = new(Cluster.Secret, new NativeLogger(LogLevel.Warning), "w1", "http://127.0.0.1:1/", "http://127.0.0.1:2/", host, ownsHost: false, Cluster.Fast, time: clock);

        long atStart = worker.StartedAt;
        clock.Advance(TimeSpan.FromMinutes(10));
        long tenMinutesLater = worker.StartedAt;
        clock.StepWallClock(TimeSpan.FromHours(1));
        long afterStep = worker.StartedAt;

        Assert.Equal(start, atStart);
        Assert.Equal(start, tenMinutesLater);   // a heartbeat-time value would be ten minutes later
        Assert.Equal(start + 3_600_000, afterStep);
    }
}

/// <summary>Round 7, S-1: the coordinator's refusal of a process says that another process uses the worker ID, and what to do about it.</summary>
public class Stage7SharedIdTests : IAsyncLifetime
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
    }

    [Fact]
    public async Task A_process_replaced_by_a_later_one_is_told_another_process_uses_its_ID_and_to_set_IDs_by_hand()
    {
        await StartAsync();
        await _workers!.SendAsync("w1", InstanceA, 1);   // A started first
        await _workers.SendAsync("w1", InstanceB, 1);    // B started later and replaces it

        ClusterHttpException refused = await Assert.ThrowsAsync<ClusterHttpException>(() => _workers.SendAsync("w1", InstanceA, 2));

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("another process uses this worker ID", refused.Detail, StringComparison.Ordinal);
        Assert.Contains("same name", refused.Detail, StringComparison.Ordinal);
        Assert.EndsWith("set WorkerId by hand", refused.Detail, StringComparison.Ordinal); // not cut off by the length limit
    }

    [Fact]
    public async Task A_process_that_started_before_the_live_one_is_told_the_same()
    {
        await StartAsync();
        WorkerHeartbeat older = _workers!.Beat("w1", InstanceA, 1);   // the first instance seen: the earlier start
        await _workers.SendAsync("w1", InstanceB, 1);                // the live, later process

        ClusterHttpException refused = await Assert.ThrowsAsync<ClusterHttpException>(() => _workers.SendAsync(older));

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("started later uses this worker ID", refused.Detail, StringComparison.Ordinal);
        Assert.EndsWith("set WorkerId by hand", refused.Detail, StringComparison.Ordinal); // not cut off by the length limit
    }

    [Fact]
    public async Task A_heartbeat_older_than_the_live_one_from_the_same_process_still_gets_the_plain_text()
    {
        await StartAsync();
        await _workers!.SendAsync("w1", InstanceA, 1);
        await _workers.SendAsync("w1", InstanceA, 2);

        ClusterHttpException late = await Assert.ThrowsAsync<ClusterHttpException>(() => _workers.SendAsync(_workers.Beat("w1", InstanceA, 1)));

        Assert.Equal("Stale heartbeat", late.Detail);
    }
}

/// <summary>Round 7, S-4: an error text from another node can't carry a line break the log would show as a new line.</summary>
public class Stage7ErrorTextTests
{
    [Fact]
    public async Task A_reason_with_line_and_paragraph_separators_is_kept_without_them()
    {
        using ShardHttpClient client = new(Cluster.Secret);
        (ShardHttpServer server, string url) = Cluster.StartServer();
        using ShardHttpServer owned = server;
        server.Map("POST", "/refuse", r => server.RespondAsync(r, 400, new HttpErrorResponse { error = "first\u2028second\u2029third\u0085fourth" }));

        ClusterHttpException refused = await Assert.ThrowsAsync<ClusterHttpException>(() => client.PostAsync($"{url}/refuse", new SuccessResponse()));

        Assert.Equal("firstsecondthirdfourth", refused.Detail);
        Assert.DoesNotContain('\u2028', refused.Message);
        Assert.DoesNotContain('\u2029', refused.Message);
    }
}

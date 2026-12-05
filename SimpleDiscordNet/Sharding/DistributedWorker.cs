using System.Diagnostics;
using System.Net;
using System.Text.Json;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding.Models;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// A worker in a distributed cluster. It runs the shards its coordinator gives it, and never runs a
/// shard without a current lease.
///
/// Every few seconds it sends the coordinator a heartbeat listing the shards it runs. The reply says which
/// shards to run and renews the lease. Without an accepted heartbeat for <see cref="ClusterTimings.Lease"/>
/// it stops all its shards, because the coordinator may already be giving them to someone else.
/// After <see cref="ClusterTimings.SearchAfter"/> without one it looks for the current coordinator among
/// the cluster's members. If there is none, and it is the first reachable worker in succession order and can
/// reach more than half of the members, it starts a temporary coordinator itself.
/// Example: var worker = new DistributedWorker(token, intents, json, logger, processId, workerUrl, coordinatorUrl);
/// </summary>
internal sealed class DistributedWorker : IDisposable
{
    private readonly string _processId;
    private readonly string _workerUrl;
    private readonly string _originalUrl;
    private readonly NativeLogger _logger;
    private readonly ShardHttpClient _client;
    private readonly ShardHttpServer _server;
    private readonly IShardHost _host;
    private readonly bool _ownsHost;
    private readonly ClusterTimings _timings;
    private readonly SuccessionManager _members = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _shardLock = new(1, 1); // one change to the running shards at a time
    private CancellationTokenSource _startCts = new(); // cancels shards still starting; guarded by _shardLock
    private readonly SemaphoreSlim _coordinatorLock = new(1, 1);

    private volatile string _coordinatorUrl;
    private long _term;
    private volatile int _totalShards;
    private volatile int _maxConcurrency = 1;
    private long _lastAccepted; // when the last accepted heartbeat was sent; 0 before the first
    private long _lastSearch;
    private bool _reportedOutage;
    private bool _reportedNoTakeover;
    private volatile ShardCoordinator? _hosted;
    private Task? _heartbeatLoop;
    private Task? _leaseLoop;
    private int _started;
    private int _stopped;

    private long _lastCpuTime;
    private long _lastWallTime;

    public DistributedWorker(
        ProtectedToken token,
        DiscordIntents intents,
        JsonSerializerOptions json,
        NativeLogger logger,
        string processId,
        string workerUrl,
        string coordinatorUrl,
        Action<string>? gatewayDebugLog = null)
        : this(ClusterAuth.DeriveSecret(token.Reveal()), logger, processId, workerUrl, coordinatorUrl,
               new ShardManager(token, intents, json, logger, gatewayDebugLog), ownsHost: true, ClusterTimings.Default)
    {
    }

    internal DistributedWorker(string clusterSecret, NativeLogger logger, string processId, string workerUrl, string coordinatorUrl,
        IShardHost host, bool ownsHost, ClusterTimings timings)
    {
        timings.Validate();
        _processId = processId;
        _workerUrl = ShardUrl.ToAdvertised(workerUrl);
        _originalUrl = ShardUrl.Normalize(coordinatorUrl);
        _coordinatorUrl = _originalUrl;
        _logger = logger;
        _client = new ShardHttpClient(clusterSecret);
        _server = new ShardHttpServer(workerUrl, clusterSecret, logger);
        _host = host;
        _ownsHost = ownsHost;
        _timings = timings;
    }

    /// <summary>The shards running on this worker. Null when the worker was built with another shard host (tests).</summary>
    public ShardManager? ShardManager => _host as ShardManager;

    public string ProcessId => _processId;

    /// <summary>The coordinator this worker currently reports to.</summary>
    public string CoordinatorUrl => _coordinatorUrl;

    /// <summary>The temporary coordinator this worker runs, if it took over.</summary>
    internal ShardCoordinator? HostedCoordinator => _hosted;

    /// <summary>
    /// Starts the worker: answers health checks, then reports to the coordinator. If the coordinator
    /// isn't reachable yet the worker keeps trying in the background, and runs no shards until it is.
    /// Example: await worker.StartAsync(ct);
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped) == 1, this);
        if (Interlocked.Exchange(ref _started, 1) == 1) return;

        _server.Map("GET", "/health", HandleHealthAsync);
        _server.Start();

        if (await HeartbeatOnceAsync(ct).ConfigureAwait(false) == HeartbeatResult.Failed)
            _logger.Log(LogLevel.Warning, $"Worker {_processId}: coordinator at {_coordinatorUrl} not reachable yet, retrying in the background");

        _heartbeatLoop = Task.Run(() => RunHeartbeatLoopAsync(_cts.Token));
        _leaseLoop = Task.Run(() => RunLeaseGuardAsync(_cts.Token));
        _logger.Log(LogLevel.Information, $"DistributedWorker {_processId} started on {_workerUrl}");
    }

    private async Task RunHeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RetireHostedCoordinatorIfDoneAsync().ConfigureAwait(false);

                if (NeedsSearch() && Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastSearch)) >= _timings.SearchInterval)
                    await SearchForCoordinatorAsync(ct).ConfigureAwait(false);

                // A coordinator that moved is asked again at once, at its new address
                if (await HeartbeatOnceAsync(ct).ConfigureAwait(false) == HeartbeatResult.Redirected) continue;

                await Task.Delay(NeedsSearch() ? _timings.SearchInterval : _timings.HeartbeatInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"Worker {_processId} heartbeat error: {ex.Message}", ex);
                try { await Task.Delay(_timings.HeartbeatInterval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private enum HeartbeatResult { Failed, Answered, Redirected }

    /// <summary>
    /// True when the lease hasn't been renewed for <see cref="ClusterTimings.SearchAfter"/>, and the worker
    /// knows other members to ask.
    /// </summary>
    private bool NeedsSearch()
    {
        long last = Interlocked.Read(ref _lastAccepted);
        return _members.Count > 0 && (last == 0 || Stopwatch.GetElapsedTime(last) >= _timings.SearchAfter);
    }

    /// <summary>
    /// Sends one heartbeat and applies the reply.
    /// </summary>
    private async Task<HeartbeatResult> HeartbeatOnceAsync(CancellationToken ct)
    {
        string coordinatorUrl = _coordinatorUrl;
        WorkerHeartbeat heartbeat = new(
            ProcessId: _processId,
            ListenUrl: _workerUrl,
            Term: Interlocked.Read(ref _term),
            MaxShards: null,
            RunningShards: _host.GetShardIds().Order().ToList(),
            TotalShards: _totalShards,
            KnownMembers: _members.GetAll(),
            Metrics: CollectMetrics());

        long sentAt = Stopwatch.GetTimestamp();
        HeartbeatReply? reply;
        try
        {
            reply = await _client.PostAsync<WorkerHeartbeat, HeartbeatReply>($"{coordinatorUrl}/heartbeat", heartbeat, _timings.RequestTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (!_reportedOutage)
            {
                _reportedOutage = true;
                string reason = ex is ClusterHttpException { StatusCode: HttpStatusCode.Conflict } ? "it is out of date" : ex.Message;
                _logger.Log(LogLevel.Warning, $"Worker {_processId}: heartbeat to {coordinatorUrl} failed ({reason})");
            }
            return HeartbeatResult.Failed;
        }
        if (reply is null) return HeartbeatResult.Failed;

        if (!string.IsNullOrEmpty(reply.MovedTo))
        {
            string movedTo = ShardUrl.Normalize(reply.MovedTo);
            if (string.Equals(movedTo, coordinatorUrl, StringComparison.OrdinalIgnoreCase)) return HeartbeatResult.Failed;
            _coordinatorUrl = movedTo;
            _logger.Log(LogLevel.Information, $"Worker {_processId}: coordinator moved to {movedTo}");
            return HeartbeatResult.Redirected;
        }

        // A reply from an older term than one this worker already followed is out of date
        if (reply.Term < Interlocked.Read(ref _term)) return HeartbeatResult.Failed;

        Interlocked.Exchange(ref _term, reply.Term);
        _members.LoadFrom(reply.Members);
        if (!reply.LeaseGranted) return HeartbeatResult.Answered;

        _reportedNoTakeover = false;
        if (_reportedOutage)
        {
            _reportedOutage = false;
            _logger.Log(LogLevel.Information, $"Worker {_processId}: coordinator {reply.CoordinatorId} at {coordinatorUrl} is answering again");
        }
        Interlocked.Exchange(ref _lastAccepted, sentAt);
        await ApplyAsync(reply, ct).ConfigureAwait(false);
        return HeartbeatResult.Answered;
    }

    /// <summary>
    /// Makes the running shards match the reply: stops the ones not listed, then starts the missing ones.
    /// A shard that fails to start is logged and the others still start.
    /// </summary>
    private async Task ApplyAsync(HeartbeatReply reply, CancellationToken ct)
    {
        await _shardLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _host.SetMaxConcurrency(reply.MaxConcurrency);
            _maxConcurrency = reply.MaxConcurrency;

            if (reply.TotalShards != _totalShards)
            {
                if (_host.GetShardIds().Length > 0)
                {
                    _logger.Log(LogLevel.Warning, $"Worker {_processId}: shard count changed from {_totalShards} to {reply.TotalShards}, restarting its shards");
                    await StopAllShardsAsync().ConfigureAwait(false);
                }
                _totalShards = reply.TotalShards;
            }

            HashSet<int> desired = reply.Shards.ToHashSet();
            int[] running = _host.GetShardIds();
            await Task.WhenAll(running.Where(s => !desired.Contains(s)).Select(_host.StopShardAsync)).ConfigureAwait(false);

            // Shards start in the background: identifying waits up to 5 s per shard, and the heartbeats must go on.
            // The host lists a shard as running from the moment it starts, so it counts as running everywhere.
            foreach (int shardId in desired.Except(running).Order())
            {
                if (!LeaseIsCurrent()) break;
                Task start;
                try
                {
                    start = _host.StartAsync(shardId, _totalShards, _startCts.Token);
                }
                catch (Exception ex)
                {
                    _logger.Log(LogLevel.Error, $"Worker {_processId}: shard {shardId} failed to start: {ex.Message}", ex);
                    continue;
                }
                _ = ObserveStartAsync(shardId, start);
            }
        }
        finally
        {
            _shardLock.Release();
        }
    }

    private async Task ObserveStartAsync(int shardId, Task start)
    {
        try
        {
            await start.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped while starting: the lease ran out or the worker is stopping
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, $"Worker {_processId}: shard {shardId} failed to start: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Cancels shards still starting, then stops every shard. Call with <see cref="_shardLock"/> held.
    /// </summary>
    private async Task StopAllShardsAsync()
    {
        CancellationTokenSource starting = _startCts;
        _startCts = new CancellationTokenSource();
        try { await starting.CancelAsync().ConfigureAwait(false); }
        finally { starting.Dispose(); }
        await _host.StopAllAsync().ConfigureAwait(false);
    }

    private bool LeaseIsCurrent()
    {
        long last = Interlocked.Read(ref _lastAccepted);
        return last != 0 && Stopwatch.GetElapsedTime(last) < _timings.Lease;
    }

    /// <summary>
    /// Stops every shard once the lease runs out. By the time the coordinator gives them to another worker,
    /// they have stopped here, even if this worker is only cut off and still connected to Discord.
    /// </summary>
    private async Task RunLeaseGuardAsync(CancellationToken ct)
    {
        TimeSpan interval = TimeSpan.FromTicks(Math.Clamp(_timings.Lease.Ticks / 30, TimeSpan.TicksPerMillisecond * 10, TimeSpan.TicksPerSecond));
        using PeriodicTimer timer = new(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (LeaseIsCurrent() || _host.GetShardIds().Length == 0) continue;

                await _shardLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (LeaseIsCurrent()) continue;
                    int[] running = _host.GetShardIds();
                    if (running.Length == 0) continue;

                    _logger.Log(LogLevel.Error, $"Worker {_processId}: no coordinator has renewed the lease in {_timings.Lease.TotalSeconds:F0}s, stopping shards [{string.Join(", ", running.Order())}] so none can run twice");
                    await StopAllShardsAsync().ConfigureAwait(false);
                }
                finally
                {
                    _shardLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped
        }
    }

    /// <summary>
    /// Asks the original coordinator and every known member who is coordinating. Follows the active
    /// coordinator with the highest term. If there is none, a takeover needs votes from more than half of
    /// the members: this worker, and every reachable worker that has also lost its coordinator. A worker
    /// that still has one doesn't vote, so a worker cut off on its own can't take over. The first voter
    /// in succession order takes over.
    /// </summary>
    private async Task SearchForCoordinatorAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref _lastSearch, Stopwatch.GetTimestamp());
        List<SuccessionEntry> members = _members.GetAll();

        string[] urls = members.Where(m => m.ProcessId != _processId).Select(m => m.Url).Append(_originalUrl).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        HealthCheckResponse?[] answers = await Task.WhenAll(urls.Select(url => ProbeAsync(url, ct))).ConfigureAwait(false);

        long term = Interlocked.Read(ref _term);
        (string Url, HealthCheckResponse Health)? best = urls.Zip(answers)
            .Where(x => x.Second is { IsCoordinator: true, IsActiveCoordinator: true } && x.Second.Term >= term)
            .OrderByDescending(x => x.Second!.Term)
            .Select(x => ((string, HealthCheckResponse)?)(x.First, x.Second!))
            .FirstOrDefault();

        ShardCoordinator? hosted = _hosted;
        if (hosted is { IsActive: true } && (best is null || hosted.Term >= best.Value.Health.Term))
        {
            _coordinatorUrl = _workerUrl;
            return;
        }

        if (best is { } found)
        {
            if (!string.Equals(found.Url, _coordinatorUrl, StringComparison.OrdinalIgnoreCase))
            {
                _logger.Log(LogLevel.Information, $"Worker {_processId}: following coordinator {found.Health.ProcessId} at {found.Url} (term {found.Health.Term})");
                _coordinatorUrl = found.Url;
            }
            return;
        }

        if (members.Count == 0 || _totalShards <= 0) return;

        HashSet<string> voters = answers
            .Where(a => a is { IsActiveCoordinator: false, HasCoordinator: false })
            .Select(a => a!.ProcessId)
            .ToHashSet(StringComparer.Ordinal);
        voters.Add(_processId);
        int votes = members.Count(m => voters.Contains(m.ProcessId));
        if (votes * 2 <= members.Count)
        {
            if (!_reportedNoTakeover)
            {
                _reportedNoTakeover = true;
                _logger.Log(LogLevel.Warning, $"Worker {_processId}: no coordinator found, and only {votes} of {members.Count} members have lost theirs, so none may take over. Check that workers can reach each other's listen URLs.");
            }
            return;
        }

        SuccessionEntry? first = members.FirstOrDefault(m => !m.IsOriginalCoordinator && voters.Contains(m.ProcessId));
        if (first?.ProcessId == _processId)
            await BecomeCoordinatorAsync(members, ct).ConfigureAwait(false);
    }

    private async Task<HealthCheckResponse?> ProbeAsync(string url, CancellationToken ct)
    {
        try
        {
            return await _client.GetAsync<HealthCheckResponse>($"{url}/health", _timings.RequestTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task BecomeCoordinatorAsync(List<SuccessionEntry> members, CancellationToken ct)
    {
        await _coordinatorLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_hosted is { IsActive: true }) return;
            if (_hosted is { } old)
            {
                await old.StopAsync().ConfigureAwait(false);
                _hosted = null;
            }

            long term = Math.Max(Interlocked.Read(ref _term) + 1, ClusterAuth.NowMs());
            ShardCoordinator coordinator = new(new CoordinatorSetup
            {
                Server = _server,
                OwnsServer = false,
                Client = _client,
                OwnsClient = false,
                Id = _processId,
                Url = _workerUrl,
                Logger = _logger,
                IsOriginal = false,
                OriginalUrl = _originalUrl,
                Term = term,
                TotalShards = _totalShards,
                MaxConcurrency = _maxConcurrency,
                Members = members,
                MapHealth = false,
                Timings = _timings
            });
            await coordinator.StartAsync(ct).ConfigureAwait(false);
            _hosted = coordinator;
            _coordinatorUrl = _workerUrl;
            _logger.Log(LogLevel.Warning, $"Worker {_processId}: no coordinator reachable, took over as temporary coordinator (term {term})");
        }
        finally
        {
            _coordinatorLock.Release();
        }
    }

    private async Task RetireHostedCoordinatorIfDoneAsync()
    {
        // Kept while active, and while it still points workers to the coordinator it handed over to
        ShardCoordinator? hosted = _hosted;
        if (hosted is null || hosted.IsActive || hosted.IsSteppingDown) return;

        await _coordinatorLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_hosted, hosted))
            {
                await hosted.StopAsync().ConfigureAwait(false);
                _hosted = null;

                // Its term no longer means anything: this worker may follow whichever coordinator is active
                Interlocked.Exchange(ref _term, 0);
            }
        }
        finally
        {
            _coordinatorLock.Release();
        }
    }

    private Task HandleHealthAsync(ClusterRequest request)
    {
        List<int> running = _host.GetShardIds().Order().ToList();
        ShardCoordinator? hosted = _hosted;
        bool hasCoordinator = !NeedsSearch() && Interlocked.Read(ref _lastAccepted) != 0;
        HealthCheckResponse health = hosted is not null && !hosted.IsRetired
            ? hosted.GetHealth() with { Shards = running, HasCoordinator = hosted.IsActive || hasCoordinator }
            : new HealthCheckResponse(
                Status: "healthy",
                ProcessId: _processId,
                IsCoordinator: false,
                IsActiveCoordinator: false,
                HasCoordinator: hasCoordinator,
                Term: Interlocked.Read(ref _term),
                Shards: running,
                Timestamp: ClusterAuth.NowMs());
        return _server.RespondAsync(request, 200, health);
    }

    private WorkerMetrics CollectMetrics()
    {
        List<ShardMetrics> shards = _host.GetAllShardInfos().Select(s => new ShardMetrics(
            // The host's own figures are always complete; the fields are nullable only for shared views
            Id: s.Id ?? 0,
            Status: (s.Status ?? ShardStatus.Disconnected).ToString(),
            GuildCount: s.GuildCount ?? 0,
            GatewayLatency: s.Latency ?? -1,
            EventsPerSecond: s.EventsPerSecond ?? 0,
            CommandsPerSecond: s.CommandsPerSecond ?? 0)).ToList();

        (double cpu, long memoryMb) = ReadProcessUsage();
        return new WorkerMetrics(cpu, memoryMb, shards);
    }

    private (double Cpu, long MemoryMb) ReadProcessUsage()
    {
        try
        {
            using Process process = Process.GetCurrentProcess();
            long wallTime = Stopwatch.GetTimestamp();
            long cpuTime = process.TotalProcessorTime.Ticks;
            long memoryMb = process.WorkingSet64 / (1024 * 1024);

            double cpu = 0;
            if (_lastWallTime != 0)
            {
                double wallSeconds = (wallTime - _lastWallTime) / (double)Stopwatch.Frequency;
                double cpuSeconds = (cpuTime - _lastCpuTime) / (double)TimeSpan.TicksPerSecond;
                if (wallSeconds > 0) cpu = cpuSeconds / (Environment.ProcessorCount * wallSeconds);
            }
            _lastCpuTime = cpuTime;
            _lastWallTime = wallTime;
            return (Math.Clamp(cpu, 0, 1), memoryMb);
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// Stops the worker: stops its shards, then tells the coordinator it left so they move at once.
    /// Safe to call more than once.
    /// Example: await worker.StopAsync();
    /// </summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1) return;

        await _cts.CancelAsync().ConfigureAwait(false);
        foreach (Task? loop in new[] { _heartbeatLoop, _leaseLoop })
        {
            if (loop is null) continue;
            try { await loop.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch { /* Best effort */ }
        }

        await _shardLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopAllShardsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, $"Worker {_processId}: error stopping shards: {ex.Message}", ex);
        }
        finally
        {
            _shardLock.Release();
        }

        // Only after the shards stopped, so the coordinator can't start them elsewhere while they still run here
        if (Volatile.Read(ref _started) == 1)
        {
            try
            {
                await _client.PostAsync($"{_coordinatorUrl}/unregister", new UnregisterRequest(_processId), _timings.RequestTimeout).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Warning, $"Worker {_processId}: couldn't tell the coordinator it left ({ex.Message}); its shards move after the timeout");
            }
        }

        if (_hosted is { } hosted)
        {
            await hosted.StopAsync().ConfigureAwait(false);
            _hosted = null;
        }
        _logger.Log(LogLevel.Information, $"DistributedWorker {_processId} stopped");
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _server.Dispose();
        _client.Dispose();
        if (_ownsHost && _host is IDisposable disposable) disposable.Dispose();
        _startCts.Dispose();
        _cts.Dispose();
    }
}

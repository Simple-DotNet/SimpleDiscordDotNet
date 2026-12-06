using System.Diagnostics;
using System.Net;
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
/// reach more than half of the members, it starts a temporary coordinator itself. "Half" counts the known members, or the
/// coordinator's minimum cluster size (see <see cref="CoordinatorSetup.MinimumClusterSize"/>) when that is larger.
/// Each heartbeat and unregister carries a random ID for this worker object and a sequence number that goes up with every
/// message, so the coordinator can tell a message held back on the way from a newer one. Each heartbeat also sends back
/// the token of the latest reply, so the coordinator measures when it last heard from this worker on its own clock.
/// Before each fresh login of one of its shards it asks the coordinator for a permit (see <see cref="IdentifyPermit"/>).
/// Example: var worker = new DistributedWorker(DeriveSecret(token), logger, processId, workerUrl, coordinatorUrl, shardManager, ownsHost: true, ClusterTimings.Default);
/// </summary>
internal sealed partial class DistributedWorker : IDisposable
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
    private readonly string _instance = ClusterId.NewInstance(); // this process, so the coordinator can order its messages
    private readonly TimeProvider _time; // the wall clock and the monotonic clock behind StartedAt
    private readonly long _startTimestamp; // _time's timestamp when this process started
    private long _sequence; // goes up with every heartbeat and unregister
    private volatile EchoSource? _echoFrom; // the latest reply's token, coordinator and term, sent back in the next heartbeat; null before any

    /// <summary>The token of a reply, with the coordinator and term that sent it.</summary>
    private sealed record EchoSource(long Token, string? Coordinator, long Term);
    private volatile int _minimumClusterSize; // from the coordinator's replies
    private volatile int _nextHeartbeatMs; // a sooner next heartbeat the last reply asked for; 0 for the usual interval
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

    /// <exception cref="ArgumentException">
    /// The worker ID is the original coordinator's (<see cref="ShardCoordinator.OriginalCoordinatorId"/>), is empty or
    /// longer than <see cref="ClusterId.MaxIdLength"/>, or has a space, a control character or an invisible formatting
    /// character; or the listen address doesn't give a callable http address.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">maxShards (the most shards this worker takes, see <see cref="MaxShards"/>; null for no limit) is 0 or less.</exception>
    /// <remarks>When it throws, a host it was given to own (<paramref name="ownsHost"/>) is disposed, as nothing else would.</remarks>
    /// <param name="time">The clocks behind <see cref="StartedAt"/>; null for the system's. Tests give their own.</param>
    internal DistributedWorker(string clusterSecret, NativeLogger logger, string processId, string workerUrl, string coordinatorUrl,
        IShardHost host, bool ownsHost, ClusterTimings timings, int? maxShards = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _startTimestamp = _time.GetTimestamp();
        _host = host;
        _ownsHost = ownsHost;
        ShardHttpClient? client = null;
        try
        {
            timings.Validate();
            if (maxShards is <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxShards), maxShards, "A worker's shard limit must be at least 1, or null for no limit.");
            _maxShards = maxShards;
            if (!ClusterId.IsValidId(processId))
                throw new ArgumentException($"A worker ID must be 1 to {ClusterId.MaxIdLength} characters with no spaces, control characters or invisible formatting characters.", nameof(processId));
            if (string.Equals(processId, ShardCoordinator.OriginalCoordinatorId, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"'{ShardCoordinator.OriginalCoordinatorId}' is the original coordinator's ID; give the worker another one.", nameof(processId));
            _processId = processId;
            _workerUrl = ShardUrl.ToAdvertised(workerUrl);
            if (!ClusterId.IsValidUrl(_workerUrl))
                throw new ArgumentException($"The listen address '{workerUrl}' doesn't give an address other machines can call (it became '{_workerUrl}').", nameof(workerUrl));
            _originalUrl = ShardUrl.Normalize(coordinatorUrl);
            _coordinatorUrl = _originalUrl;
            _logger = logger;
            _timings = timings;
            client = new ShardHttpClient(clusterSecret);
            _server = new ShardHttpServer(workerUrl, clusterSecret, logger);
            _client = client;
            IdentifyPermit = new PermitGate(this);
            if (host is ShardManager manager) manager.Permit = IdentifyPermit;
        }
        catch
        {
            client?.Dispose();
            if (ownsHost && host is IDisposable disposable) disposable.Dispose();
            throw;
        }
    }

    /// <summary>The shards running on this worker. Null when the worker was built with another shard host (tests).</summary>
    public ShardManager? ShardManager => _host as ShardManager;

    public string ProcessId => _processId;

    /// <summary>
    /// When this process started, in Unix milliseconds: the wall clock now minus the monotonic time since it started, so
    /// it follows the wall clock when that is corrected (a clock set wrong at boot and stepped later) instead of keeping
    /// the reading taken at construction, which would then lie ahead of the coordinator's clock and be refused. The
    /// coordinator orders two processes with one worker ID by it. Never later than now.
    /// </summary>
    internal long StartedAt => Math.Max(1, _time.GetUtcNow().ToUnixTimeMilliseconds() - (long)_time.GetElapsedTime(_startTimestamp).TotalMilliseconds);

    /// <summary>The coordinator this worker currently reports to.</summary>
    public string CoordinatorUrl => _coordinatorUrl;

    private readonly int? _maxShards;

    /// <summary>
    /// The most shards the coordinator gives this worker, or null (the default) for no limit. Sent in every heartbeat; the
    /// coordinator's assigner and load balancer never give this worker more. Shards no worker has room for don't run, so
    /// the workers' limits together must cover the shard count.
    /// </summary>
    internal int? MaxShards => _maxShards;

    /// <summary>The temporary coordinator this worker runs, if it took over.</summary>
    internal ShardCoordinator? HostedCoordinator => _hosted;

    /// <summary>
    /// Called with the part (0 to 1) of Discord's global REST limit this process may use, when it changes: the share a
    /// granted heartbeat reply gives, and 1 once no coordinator has renewed the lease for <see cref="ClusterTimings.Lease"/>,
    /// because this process then runs no shards and may be the only one left. Not called before the first granted reply.
    /// Called on the worker's background loops; an exception it throws is logged.
    /// </summary>
    internal Action<double>? GlobalShareChanged { get; set; }

    private double _globalShare = -1; // the last share passed to GlobalShareChanged; -1 before any; under _globalShareLock
    private readonly object _globalShareLock = new();

    /// <summary>
    /// Applies a share. The heartbeat loop and the lease guard both call this; one lock covers recording the share and
    /// applying it, so the share applied last is always the one recorded last. A share of 0 or less (or not a number) is
    /// ignored: every process keeps some part of the limit.
    /// </summary>
    private void SetGlobalShare(double share)
    {
        if (!(share > 0)) return;
        share = Math.Min(share, 1);
        lock (_globalShareLock)
        {
            if (Math.Abs(_globalShare - share) < 0.00005) return;
            _globalShare = share;
            if (GlobalShareChanged is not { } changed) return;
            try
            {
                changed(share);
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"Worker {_processId}: applying its share of the global REST limit failed: {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// Starts the worker: answers health checks, then reports to the coordinator. If the coordinator
    /// isn't reachable yet the worker keeps trying in the background, and runs no shards until it is.
    /// A start that fails (the port can't be bound, or <paramref name="ct"/> is cancelled during the first heartbeat) can
    /// be tried again. The lease guard runs from before the first heartbeat, so a shard that heartbeat started is still
    /// stopped when its lease runs out, even if the start then failed.
    /// Example: await worker.StartAsync(ct);
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped) == 1, this);
        if (Interlocked.Exchange(ref _started, 1) == 1) return;

        try
        {
            if (!_serverStarted)
            {
                // The port is in use or can't be bound: this throws, and the start can be tried again
                _server.Map("GET", "/health", HandleHealthAsync);
                _server.Start();
                _serverStarted = true;
            }
            _leaseLoop ??= Task.Run(() => RunLeaseGuardAsync(_cts.Token));

            HeartbeatResult first = await HeartbeatOnceAsync(ct).ConfigureAwait(false);
            if (first == HeartbeatResult.Failed)
                _logger.Log(LogLevel.Warning, $"Worker {_processId}: coordinator at {_coordinatorUrl} not reachable yet, retrying in the background");

            _heartbeatLoop = Task.Run(() => RunHeartbeatLoopAsync(first == HeartbeatResult.EchoRequested, _cts.Token));
        }
        catch
        {
            Volatile.Write(ref _started, 0);
            throw;
        }
        _logger.Log(LogLevel.Information, $"DistributedWorker {_processId} started on {_workerUrl}");
    }

    private bool _serverStarted; // set by StartAsync only, which runs one at a time (see _started)

    /// <param name="echoFirst">The first heartbeat's reply asked for an echo: send it before anything else.</param>
    private async Task RunHeartbeatLoopAsync(bool echoFirst, CancellationToken ct)
    {
        // A coordinator that answered without granting the lease, and asked for the next heartbeat soon because it waits
        // for an echo (this worker's or another's), is asked again soon without a search first: it is there, and a search
        // can take a whole call's timeout when a member doesn't answer. At most MaxEchoRounds in a row, so a coordinator
        // that keeps asking can't keep this worker from searching.
        int echoRounds = echoFirst ? 1 : 0;
        if (echoFirst)
        {
            try { await DelayForEchoAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RetireHostedCoordinatorIfDoneAsync().ConfigureAwait(false);

                if (echoRounds == 0 && NeedsSearch() && Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastSearch)) >= _timings.SearchInterval)
                    await SearchForCoordinatorAsync(ct).ConfigureAwait(false);

                HeartbeatResult result = await HeartbeatOnceAsync(ct).ConfigureAwait(false);

                // A coordinator that moved is asked again at once, at its new address
                if (result == HeartbeatResult.Redirected)
                {
                    echoRounds = 0;
                    continue;
                }
                if (result == HeartbeatResult.EchoRequested && echoRounds < MaxEchoRounds)
                {
                    echoRounds++;
                    await DelayForEchoAsync(ct).ConfigureAwait(false);
                    continue;
                }

                echoRounds = 0;
                await Task.Delay(NextDelay(), ct).ConfigureAwait(false);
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

    /// <summary>
    /// Failed: no usable reply. Answered: a reply was applied. Redirected: the coordinator moved. EchoRequested: a reply
    /// that didn't grant the lease asked for the next heartbeat soon: the coordinator counts this worker, or another
    /// worker it needs for its majority, once an echo arrives.
    /// </summary>
    private enum HeartbeatResult { Failed, Answered, Redirected, EchoRequested }

    /// <summary>Heartbeats in a row sent soon after a reply that asked for it, without a search between them.</summary>
    private const int MaxEchoRounds = 3;

    private Task DelayForEchoAsync(CancellationToken ct)
        => Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(_nextHeartbeatMs, MinHeartbeatMs, Math.Max(MinHeartbeatMs, (int)_timings.HeartbeatInterval.TotalMilliseconds))), ct);

    /// <summary>
    /// How long until the next heartbeat: the search interval while searching, otherwise the heartbeat interval, or
    /// sooner when the last reply asked for it (never sooner than 50 ms): a shard waits only for the login spacing, or
    /// the coordinator doesn't count this worker toward its majority until it echoes the reply's token.
    /// </summary>
    private TimeSpan NextDelay()
    {
        if (NeedsSearch()) return _timings.SearchInterval;
        int hint = _nextHeartbeatMs;
        if (hint <= 0) return _timings.HeartbeatInterval;
        TimeSpan sooner = TimeSpan.FromMilliseconds(Math.Max(hint, MinHeartbeatMs));
        return sooner < _timings.HeartbeatInterval ? sooner : _timings.HeartbeatInterval;
    }

    private const int MinHeartbeatMs = 50;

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
        EchoSource? echoFrom = _echoFrom;
        WorkerHeartbeat heartbeat = new(
            ProcessId: _processId,
            ListenUrl: _workerUrl,
            Term: Interlocked.Read(ref _term),
            MaxShards: _maxShards,
            RunningShards: _host.GetShardIds().Order().ToList(),
            TotalShards: _totalShards,
            KnownMembers: _members.GetAll(),
            Metrics: CollectMetrics(),
            Instance: _instance,
            Sequence: Interlocked.Increment(ref _sequence),
            StartedAt: StartedAt,
            Echo: echoFrom?.Token,
            EchoCoordinator: echoFrom?.Coordinator,
            EchoTerm: echoFrom?.Term);

        long sentAt = Stopwatch.GetTimestamp();
        HeartbeatReply? reply;
        try
        {
            reply = await _client.PostAsync<WorkerHeartbeat, HeartbeatReply>($"{coordinatorUrl}/heartbeat", heartbeat, _timings.RequestTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _nextHeartbeatMs = 0;
            if (!_reportedOutage)
            {
                _reportedOutage = true;
                // A 409 is the coordinator saying this process is out of date; the reason it gave (a newer process with this
                // ID, a newer coordinator, a start time before the live process's) comes with it
                string reason = ex is ClusterHttpException { StatusCode: HttpStatusCode.Conflict } conflict
                    ? (conflict.Detail is { Length: > 0 } detail ? $"it is out of date: {detail}" : "it is out of date")
                    : ex.Message;
                _logger.Log(LogLevel.Warning, $"Worker {_processId}: heartbeat to {coordinatorUrl} failed ({reason})");
            }
            return HeartbeatResult.Failed;
        }
        _nextHeartbeatMs = 0;
        if (reply is null) return HeartbeatResult.Failed;

        if (!string.IsNullOrEmpty(reply.MovedTo))
        {
            if (!ClusterId.IsValidUrl(reply.MovedTo)) return HeartbeatResult.Failed;
            string movedTo = ShardUrl.Normalize(reply.MovedTo);
            if (string.Equals(movedTo, coordinatorUrl, StringComparison.OrdinalIgnoreCase)) return HeartbeatResult.Failed;
            _coordinatorUrl = movedTo;
            // The coordinator this worker followed hands over to the one it points to, whose term may be lower (an original
            // that never restarted, when the handoff didn't reach it): this worker follows whatever term that one has
            Interlocked.Exchange(ref _term, 0);
            _logger.Log(LogLevel.Information, $"Worker {_processId}: coordinator moved to {movedTo}");
            return HeartbeatResult.Redirected;
        }

        // A reply from an older term than one this worker already followed is out of date
        if (reply.Term < Interlocked.Read(ref _term)) return HeartbeatResult.Failed;

        Interlocked.Exchange(ref _term, reply.Term);
        _members.LoadFrom(reply.Members);
        _minimumClusterSize = Math.Max(0, reply.MinimumClusterSize);
        // Sent back in the next heartbeat, which the coordinator then counts as heard from when it made this reply.
        // A reply that isn't granted asks for it too: the coordinator needs the echo before it counts this worker.
        // The coordinator and term go with it, so a coordinator can tell a worker that comes from another one
        if (reply.Token is long token and not 0) _echoFrom = new EchoSource(token, reply.CoordinatorId, reply.Term);
        _nextHeartbeatMs = reply.NextHeartbeatMs is int hint && hint > 0 ? hint : 0;
        if (!reply.LeaseGranted) return _nextHeartbeatMs > 0 && reply.Token is not null ? HeartbeatResult.EchoRequested : HeartbeatResult.Answered;

        _reportedNoTakeover = false;
        if (_reportedOutage)
        {
            _reportedOutage = false;
            string coordinator = ClusterId.IsValidId(reply.CoordinatorId) ? reply.CoordinatorId : "(unnamed)";
            _logger.Log(LogLevel.Information, $"Worker {_processId}: coordinator {coordinator} at {coordinatorUrl} is answering again");
        }
        if (reply.GlobalShare is double share && double.IsFinite(share)) SetGlobalShare(share);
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
    /// A check that throws (the shard host failing to list or stop its shards) is logged and the guard checks again at the
    /// next tick: it ends only when <paramref name="ct"/> is cancelled, as a guard that ended quietly would leave shards
    /// running past their lease.
    /// </summary>
    internal async Task RunLeaseGuardAsync(CancellationToken ct)
    {
        using PeriodicTimer timer = new(ClusterTimings.LeaseGuardInterval(_timings.Lease));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await CheckLeaseOnceAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.Log(LogLevel.Error, $"Worker {_processId}: checking the lease failed, trying again at the next check: {ex.Message}", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped
        }
    }

    /// <summary>One check of <see cref="RunLeaseGuardAsync"/>: stops the shards when the lease is over.</summary>
    private async Task CheckLeaseOnceAsync(CancellationToken ct)
    {
        if (LeaseIsCurrent()) return;
        if (Interlocked.Read(ref _lastAccepted) != 0) SetGlobalShare(1.0);
        if (_host.GetShardIds().Length == 0) return;

        await _shardLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (LeaseIsCurrent()) return;
            int[] running = _host.GetShardIds();
            if (running.Length == 0) return;

            _logger.Log(LogLevel.Error, $"Worker {_processId}: no coordinator has renewed the lease in {_timings.Lease.TotalSeconds:F0}s, stopping shards [{string.Join(", ", running.Order())}] so none can run twice");
            await StopAllShardsAsync().ConfigureAwait(false);
        }
        finally
        {
            _shardLock.Release();
        }
    }

    /// <summary>
    /// Asks the original coordinator and every known member who is coordinating. Follows the active
    /// coordinator with the highest term, if it isn't lower than the one this worker followed; when none is but the
    /// original coordinator is active, follows the original and takes its term. If there is none, a takeover needs votes from more than half of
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

        // No coordinator with this worker's term or a newer one answers, but the original does: the coordinator whose term
        // this worker followed is gone (a temporary one that stopped before handing back). The original never takes a
        // higher term from a worker, so this worker follows it whatever its own term, and takes the original's term from
        // its reply, as it does when a coordinator hands over (see the moved_to reply).
        bool originalWithLowerTerm = false;
        if (best is null)
        {
            best = urls.Zip(answers)
                .Where(x => x.Second is { IsCoordinator: true, IsActiveCoordinator: true, ProcessId: ShardCoordinator.OriginalCoordinatorId })
                .Select(x => ((string, HealthCheckResponse)?)(x.First, x.Second!))
                .FirstOrDefault();
            originalWithLowerTerm = best is not null;
        }

        ShardCoordinator? hosted = _hosted;
        if (hosted is { IsActive: true } && (best is null || hosted.Term >= best.Value.Health.Term))
        {
            _coordinatorUrl = _workerUrl;
            return;
        }

        if (best is { } found)
        {
            // A temporary coordinator hosted here would otherwise go on counting this worker as a member it hears from
            hosted?.StepDown($"its worker follows coordinator at {found.Url} with term {found.Health.Term}");
            if (originalWithLowerTerm)
            {
                Interlocked.Exchange(ref _term, 0);
                _logger.Log(LogLevel.Warning, $"Worker {_processId}: the coordinator of term {term} is gone; following the original coordinator at {found.Url} (term {found.Health.Term})");
                _coordinatorUrl = found.Url;
                return;
            }
            if (!string.Equals(found.Url, _coordinatorUrl, StringComparison.OrdinalIgnoreCase))
            {
                string name = ClusterId.IsValidId(found.Health.ProcessId) ? found.Health.ProcessId : "(unnamed)";
                _logger.Log(LogLevel.Information, $"Worker {_processId}: following coordinator {name} at {found.Url} (term {found.Health.Term})");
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
        int size = Math.Max(members.Count, _minimumClusterSize);
        if (votes * 2 <= size)
        {
            if (!_reportedNoTakeover)
            {
                _reportedNoTakeover = true;
                string minimum = size > members.Count ? $" (the minimum cluster size is {size})" : string.Empty;
                _logger.Log(LogLevel.Warning, $"Worker {_processId}: no coordinator found, and only {votes} of {members.Count} members have lost theirs{minimum}, so none may take over. Check that workers can reach each other's listen URLs.");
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
                MinimumClusterSize = _minimumClusterSize,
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
                await _client.PostAsync($"{_coordinatorUrl}/unregister", new UnregisterRequest(_processId, _instance, Interlocked.Increment(ref _sequence)), _timings.RequestTimeout).ConfigureAwait(false);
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

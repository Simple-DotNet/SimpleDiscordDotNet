using System.Diagnostics;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding.Models;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// What a coordinator starts with. The original coordinator only needs the server, client and logger;
/// a temporary coordinator started inside a worker also brings the cluster state that worker knows.
/// </summary>
internal sealed record CoordinatorSetup
{
    public required ShardHttpServer Server { get; init; }
    public required bool OwnsServer { get; init; }
    public required ShardHttpClient Client { get; init; }
    public required bool OwnsClient { get; init; }
    public required string Id { get; init; }
    public required string Url { get; init; }
    public required NativeLogger Logger { get; init; }
    public bool IsOriginal { get; init; } = true;

    /// <summary>The original coordinator's address, which a temporary coordinator watches for.</summary>
    public string? OriginalUrl { get; init; }

    public long Term { get; init; }
    public int TotalShards { get; init; }
    public int MaxConcurrency { get; init; } = 1;
    public IReadOnlyList<SuccessionEntry>? Members { get; init; }

    /// <summary>Reads Discord's shard count and max_concurrency. Used when <see cref="TotalShards"/> is 0.</summary>
    public Func<CancellationToken, Task<(int Shards, int MaxConcurrency)>>? GatewayLimits { get; init; }

    /// <summary>False when the hosting worker answers GET /health itself.</summary>
    public bool MapHealth { get; init; } = true;

    public ClusterTimings Timings { get; init; } = ClusterTimings.Default;
}

/// <summary>
/// Hands out shards to workers, and makes sure a shard never runs on two workers at once.
///
/// Workers send a heartbeat every few seconds listing the shards they run. The reply tells each worker
/// which shards to run and renews its lease (see <see cref="ClusterTimings"/>). A shard is only given to a
/// worker once no other worker reports running it, so moving a shard always stops it first.
/// Leases are only renewed while this coordinator has heard from more than half of the members.
///
/// The original coordinator runs in its own process. If it is lost, the first worker in succession order
/// that can still reach more than half of the members starts a temporary coordinator with a higher term.
/// When the original is reachable again, the temporary coordinator sends it the cluster's state and
/// points the workers back to it.
/// Example: var coordinator = new ShardCoordinator(token, "http://+:8443/", logger); await coordinator.StartAsync(ct);
/// </summary>
internal sealed class ShardCoordinator : IDisposable
{
    /// <summary>The original coordinator's member ID. It stays the same across restarts.</summary>
    public const string OriginalCoordinatorId = "coordinator";

    private static readonly TimeSpan[] GatewayRetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16)];

    private readonly CoordinatorSetup _setup;
    private readonly ClusterTimings _timings;
    private readonly NativeLogger _logger;
    private readonly ShardHttpServer _server;
    private readonly ShardHttpClient _client;
    private readonly CancellationTokenSource _cts = new();

    // Everything below is guarded by _lock
    private readonly object _lock = new();
    private readonly Dictionary<string, PeerNode> _peers = new(StringComparer.Ordinal);
    private readonly SuccessionManager _members = new();
    private readonly Dictionary<string, long> _memberSince = new(StringComparer.Ordinal); // members not heard from directly
    private readonly HashSet<string> _dropped = new(StringComparer.Ordinal);
    private long _term;
    private int _totalShards;
    private int _maxConcurrency;
    private long _startedAt;
    private bool _graceOver;
    private bool _active;
    private string? _movedTo;
    private long _steppedDownAt;
    private long _originalHeardAt;
    private long _lastBalance;
    private long _lastQuorum;

    private Task? _loop;
    private int _started;
    private int _stopped;

    public ShardCoordinator(ProtectedToken token, string listenUrl, NativeLogger logger)
        : this(CreateOriginalSetup(token, listenUrl, logger, DiscordAddresses.Default))
    {
    }

    /// <param name="addresses">Where to read the shard count from (GET /gateway/bot), Discord or the API base URL, and whether through the system proxy.</param>
    internal ShardCoordinator(ProtectedToken token, string listenUrl, NativeLogger logger, DiscordAddresses addresses)
        : this(CreateOriginalSetup(token, listenUrl, logger, addresses))
    {
    }

    internal ShardCoordinator(CoordinatorSetup setup)
    {
        setup.Timings.Validate();
        _setup = setup;
        _timings = setup.Timings;
        _logger = setup.Logger;
        _server = setup.Server;
        _client = setup.Client;
        _term = setup.Term;
        _totalShards = setup.TotalShards;
        _maxConcurrency = Math.Max(1, setup.MaxConcurrency);
    }

    private static CoordinatorSetup CreateOriginalSetup(ProtectedToken token, string listenUrl, NativeLogger logger, DiscordAddresses addresses)
    {
        string secret = ClusterAuth.DeriveSecret(token.Reveal());
        return new CoordinatorSetup
        {
            Server = new ShardHttpServer(listenUrl, secret, logger),
            OwnsServer = true,
            Client = new ShardHttpClient(secret),
            OwnsClient = true,
            Id = OriginalCoordinatorId,
            Url = ShardUrl.ToAdvertised(listenUrl),
            Logger = logger,
            GatewayLimits = ct => ReadGatewayLimitsAsync(token, addresses, ct)
        };
    }

    public string Id => _setup.Id;
    public string Url => _setup.Url;
    public bool IsOriginal => _setup.IsOriginal;

    public long Term { get { lock (_lock) return _term; } }

    /// <summary>False once this coordinator handed over, or learned of a newer one.</summary>
    public bool IsActive { get { lock (_lock) return _active; } }

    /// <summary>True while a coordinator that handed over still points workers to its successor.</summary>
    public bool IsSteppingDown { get { lock (_lock) return !_active && _movedTo is not null && !IsRetired; } }

    /// <summary>True once a coordinator that handed over has finished pointing workers to its successor.</summary>
    public bool IsRetired { get; private set; }

    /// <summary>
    /// Starts the coordinator: reads the shard count from Discord if needed, then begins accepting workers.
    /// Throws if Discord's shard count can't be read after several tries, rather than guessing one.
    /// Example: await coordinator.StartAsync(ct);
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped) == 1, this);
        if (Interlocked.Exchange(ref _started, 1) == 1) return;

        if (_totalShards <= 0)
        {
            if (_setup.GatewayLimits is null)
                throw new InvalidOperationException("The coordinator doesn't know the shard count.");
            (int shards, int maxConcurrency) = await DetectGatewayLimitsAsync(_setup.GatewayLimits, ct).ConfigureAwait(false);
            _totalShards = shards;
            _maxConcurrency = Math.Max(1, maxConcurrency);
        }

        lock (_lock)
        {
            if (_setup.IsOriginal)
            {
                // A restarted original has no memory of earlier terms; the clock keeps it above them
                _term = Math.Max(_term, ClusterAuth.NowMs());
                _members.SetOriginal(_setup.Id, _setup.Url);
            }
            else
            {
                _members.LoadFrom(_setup.Members);
                _members.AddWorker(_setup.Id, _setup.Url);
            }

            long now = Stopwatch.GetTimestamp();
            foreach (SuccessionEntry member in _members.GetAll().Where(m => m.ProcessId != _setup.Id))
            {
                _memberSince[member.ProcessId] = now;
            }
            _startedAt = now;
            _lastBalance = now;
            _lastQuorum = now;
            _active = true;
        }

        _server.Map("POST", "/heartbeat", HandleHeartbeatAsync);
        _server.Map("POST", "/unregister", HandleUnregisterAsync);
        _server.Map("GET", "/cluster", HandleClusterStateAsync);
        if (_setup.IsOriginal) _server.Map("POST", "/coordinator/handoff", HandleHandoffAsync);
        if (_setup.MapHealth) _server.Map("GET", "/health", HandleHealthAsync);
        if (_setup.OwnsServer) _server.Start();

        _loop = Task.Run(() => RunLoopAsync(_cts.Token));
        _logger.Log(LogLevel.Information, $"Coordinator {_setup.Id} started on {_setup.Url}: {_totalShards} shards, max_concurrency {_maxConcurrency}, term {_term}{(_setup.IsOriginal ? string.Empty : " (temporary)")}");
    }

    private async Task<(int Shards, int MaxConcurrency)> DetectGatewayLimitsAsync(Func<CancellationToken, Task<(int, int)>> read, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                (int shards, int maxConcurrency) = await read(ct).ConfigureAwait(false);
                if (shards <= 0) throw new InvalidOperationException($"Discord returned {shards} shards.");
                return (shards, maxConcurrency);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (attempt >= GatewayRetryDelays.Length)
                    throw new InvalidOperationException($"Couldn't read the shard count from Discord after {attempt + 1} tries: {ex.Message}", ex);

                TimeSpan delay = GatewayRetryDelays[attempt];
                _logger.Log(LogLevel.Warning, $"Couldn't read the shard count from Discord ({ex.Message}). Trying again in {delay.TotalSeconds:F0}s.");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<(int Shards, int MaxConcurrency)> ReadGatewayLimitsAsync(ProtectedToken token, DiscordAddresses addresses, CancellationToken ct)
    {
        using HttpClient http = new(new SocketsHttpHandler { UseProxy = addresses.UseProxy }) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", token.AuthorizationHeader());
        http.DefaultRequestHeaders.UserAgent.ParseAdd(Core.LibraryInfo.UserAgent);

        using HttpResponseMessage response = await http.GetAsync(addresses.Rest + "/gateway/bot", ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return ParseGatewayLimits(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    internal static (int Shards, int MaxConcurrency) ParseGatewayLimits(string gatewayBotJson)
    {
        using JsonDocument doc = JsonDocument.Parse(gatewayBotJson);
        JsonElement root = doc.RootElement;

        int maxConcurrency = root.TryGetProperty("session_start_limit", out JsonElement limit) &&
                             limit.TryGetProperty("max_concurrency", out JsonElement concurrency)
            ? concurrency.GetInt32()
            : 1;

        return (root.GetProperty("shards").GetInt32(), maxConcurrency);
    }

    // ---- Requests ----

    /// <summary>This coordinator's health, for GET /health.</summary>
    public HealthCheckResponse GetHealth()
    {
        lock (_lock)
        {
            return new HealthCheckResponse(
                Status: "healthy",
                ProcessId: _setup.Id,
                IsCoordinator: true,
                IsActiveCoordinator: _active,
                HasCoordinator: _active,
                Term: _term,
                Shards: [],
                Timestamp: ClusterAuth.NowMs());
        }
    }

    private Task HandleHealthAsync(ClusterRequest request)
        => _server.RespondAsync(request, 200, GetHealth());

    private async Task HandleHeartbeatAsync(ClusterRequest request)
    {
        WorkerHeartbeat heartbeat = _server.ReadJson<WorkerHeartbeat>(request);
        if (string.IsNullOrWhiteSpace(heartbeat.ProcessId) || string.IsNullOrWhiteSpace(heartbeat.ListenUrl)
            || heartbeat.RunningShards is null || heartbeat.KnownMembers is null)
        {
            throw new ClusterBadRequestException("process_id, listen_url, running_shards and known_members are required");
        }

        HeartbeatReply? reply;
        int status = 200;
        lock (_lock)
        {
            reply = HandleHeartbeatLocked(heartbeat, ref status);
        }

        if (reply is null)
            await _server.RespondAsync(request, status, new HttpErrorResponse { error = status == 409 ? "A newer coordinator exists" : "Not coordinating" }).ConfigureAwait(false);
        else
            await _server.RespondAsync(request, 200, reply).ConfigureAwait(false);
    }

    private HeartbeatReply? HandleHeartbeatLocked(WorkerHeartbeat heartbeat, ref int status)
    {
        if (!_active)
        {
            if (_movedTo is null)
            {
                status = 503;
                return null;
            }
            return Reply(granted: false, [], _movedTo);
        }

        if (heartbeat.Term > _term)
        {
            // The worker follows a newer coordinator. A temporary coordinator is out of date and steps down.
            // The original stays available: the newer coordinator hands the cluster back to it, which also
            // covers a restarted original whose clock gave it a lower term than a temporary one.
            status = 409;
            if (!_setup.IsOriginal)
            {
                _active = false;
                _logger.Log(LogLevel.Warning, $"Coordinator {_setup.Id} (term {_term}) stepped down: worker {heartbeat.ProcessId} follows term {heartbeat.Term}");
            }
            return null;
        }

        string url = ShardUrl.Normalize(heartbeat.ListenUrl);
        bool isNew = !_peers.TryGetValue(heartbeat.ProcessId, out PeerNode? peer);
        if (peer is null)
        {
            peer = new PeerNode(heartbeat.ProcessId, url);
            _peers[heartbeat.ProcessId] = peer;
        }
        peer.Url = url;
        peer.MaxShards = heartbeat.MaxShards;
        int[] running = heartbeat.RunningShards.Distinct().ToArray();
        peer.RecordHeartbeat(running, heartbeat.TotalShards, heartbeat.Metrics);

        _dropped.Remove(heartbeat.ProcessId);
        _memberSince.Remove(heartbeat.ProcessId);
        _members.AddWorker(heartbeat.ProcessId, url);
        MergeReportedMembers(heartbeat.KnownMembers);

        if (isNew)
        {
            AdoptRunningShards(peer, running, heartbeat.TotalShards);
            if (_graceOver)
                ShardAssigner.AssignNewWorker(_peers.Values.ToArray(), peer, _totalShards);
            _logger.Log(LogLevel.Information, $"Worker {peer.ProcessId} joined at {url}, running [{string.Join(", ", running)}], assigned [{string.Join(", ", peer.GetShardsSnapshot())}]");
        }

        bool granted = HasQuorum();
        return Reply(granted, granted ? DesiredFor(peer) : [], null);
    }

    private HeartbeatReply Reply(bool granted, List<int> shards, string? movedTo) => new(
        Term: _term,
        CoordinatorId: _setup.Id,
        LeaseGranted: granted,
        Shards: shards,
        TotalShards: _totalShards,
        MaxConcurrency: _maxConcurrency,
        Members: _members.GetAll(),
        MovedTo: movedTo);

    /// <summary>
    /// Members other workers know about count toward the majority until they are heard from or dropped.
    /// This keeps a coordinator that knows only part of the cluster from thinking it has a majority.
    /// </summary>
    private void MergeReportedMembers(List<SuccessionEntry> reported)
    {
        foreach (SuccessionEntry member in reported)
        {
            if (string.IsNullOrEmpty(member.ProcessId) || string.IsNullOrEmpty(member.Url)) continue;
            if (member.ProcessId == _setup.Id || _dropped.Contains(member.ProcessId) || _members.Contains(member.ProcessId)) continue;
            if (member.IsOriginalCoordinator && _setup.IsOriginal) continue;

            if (member.IsOriginalCoordinator)
                _members.SetOriginal(member.ProcessId, member.Url);
            else
                _members.AddWorker(member.ProcessId, member.Url);
            _memberSince[member.ProcessId] = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>
    /// A worker that joins with shards already running keeps them, unless another worker has them.
    /// This is how a new coordinator learns the cluster after a restart or a takeover.
    /// </summary>
    private void AdoptRunningShards(PeerNode peer, int[] running, int totalShards)
    {
        if (totalShards != _totalShards) return;

        HashSet<int> taken = _peers.Values.Where(p => !ReferenceEquals(p, peer)).SelectMany(p => p.GetShardsSnapshot()).ToHashSet();
        lock (peer.ShardsLock)
        {
            foreach (int shardId in running)
            {
                if (shardId >= 0 && shardId < _totalShards && !taken.Contains(shardId) && !peer.AssignedShards.Contains(shardId))
                    peer.AssignedShards.Add(shardId);
            }
        }
    }

    /// <summary>
    /// The shards a worker should run now: its assigned shards that no other worker reports running.
    /// A shard moving to it is held back until the previous worker reports it stopped, or is dropped.
    /// A worker running with a different shard count gets none, so it restarts with the right one.
    /// </summary>
    private List<int> DesiredFor(PeerNode peer)
    {
        if (peer.ReportedTotalShards != 0 && peer.ReportedTotalShards != _totalShards) return [];

        HashSet<int> runningElsewhere = _peers.Values.Where(p => !ReferenceEquals(p, peer)).SelectMany(p => p.RunningShards).ToHashSet();
        return peer.GetShardsSnapshot().Where(s => !runningElsewhere.Contains(s)).Order().ToList();
    }

    /// <summary>
    /// True when this coordinator has heard from more than half of the members within
    /// <see cref="ClusterTimings.QuorumWindow"/>. Shorter than the lease, so a coordinator cut off from the
    /// majority stops renewing leases soon enough for them all to end before a new coordinator's startup wait does.
    /// </summary>
    private bool HasQuorum()
    {
        List<SuccessionEntry> members = _members.GetAll();
        int heard = 0;
        foreach (SuccessionEntry member in members)
        {
            if (member.ProcessId == _setup.Id)
                heard++;
            else if (_peers.TryGetValue(member.ProcessId, out PeerNode? peer) && peer.SinceHeartbeat < _timings.QuorumWindow)
                heard++;
            else if (member.IsOriginalCoordinator && _originalHeardAt != 0 && Stopwatch.GetElapsedTime(_originalHeardAt) < _timings.QuorumWindow)
                heard++;
        }
        return heard * 2 > members.Count;
    }

    private async Task HandleUnregisterAsync(ClusterRequest request)
    {
        UnregisterRequest unregister = _server.ReadJson<UnregisterRequest>(request);
        if (string.IsNullOrWhiteSpace(unregister.ProcessId)) throw new ClusterBadRequestException("process_id is required");

        lock (_lock)
        {
            // The worker stops its shards before it unregisters, so they can move at once
            if (_peers.Remove(unregister.ProcessId, out PeerNode? peer))
            {
                _members.Remove(unregister.ProcessId);
                _dropped.Add(unregister.ProcessId);
                _logger.Log(LogLevel.Information, $"Worker {unregister.ProcessId} left; its shards [{string.Join(", ", peer.GetShardsSnapshot())}] will be reassigned");
            }
        }

        await _server.RespondAsync(request, 204).ConfigureAwait(false);
    }

    private async Task HandleClusterStateAsync(ClusterRequest request)
    {
        ClusterState state;
        lock (_lock)
        {
            PeerNode[] alive = _peers.Values.Where(p => p.SinceHeartbeat < _timings.Lease).ToArray();
            state = new ClusterState(
                TotalShards: _totalShards,
                HealthyShards: alive.SelectMany(p => p.RunningShards).Distinct().Count(),
                TotalGuilds: alive.Sum(p => p.LatestMetrics?.Shards.Sum(s => s.GuildCount) ?? 0),
                Nodes: _peers.Values.Select(p => p.ToState()).ToList(),
                CoordinatorId: _setup.Id,
                Term: _term,
                Timestamp: ClusterAuth.NowMs());
        }

        await _server.RespondAsync(request, 200, state).ConfigureAwait(false);
    }

    /// <summary>
    /// The original coordinator receives the cluster's state from a temporary coordinator and takes over.
    /// The state is merged with what it already knows: a worker it hasn't heard from is added with the
    /// shards the temporary coordinator gave it, so those shards count as taken. It then waits the startup
    /// time again before handing out shards nobody reported, because the temporary coordinator may have
    /// granted leases its state doesn't show.
    /// </summary>
    private async Task HandleHandoffAsync(ClusterRequest request)
    {
        CoordinatorHandoffData handoff = _server.ReadJson<CoordinatorHandoffData>(request);
        if (handoff.Members is null || handoff.Peers is null || handoff.TotalShards <= 0)
            throw new ClusterBadRequestException("members, peers and total_shards are required");

        CoordinatorHandoffReply reply;
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            _term = Math.Max(_term, handoff.Term) + 1;
            if (_peers.Count == 0)
            {
                if (_totalShards != handoff.TotalShards)
                    _logger.Log(LogLevel.Warning, $"Keeping the cluster's {handoff.TotalShards} shards from the handoff; Discord now suggests {_totalShards}. Restart the cluster to change the shard count.");
                _totalShards = handoff.TotalShards;
                _maxConcurrency = Math.Max(1, handoff.MaxConcurrency);
            }
            else if (_totalShards != handoff.TotalShards)
            {
                _logger.Log(LogLevel.Warning, $"The handoff from {handoff.FromCoordinatorId} uses {handoff.TotalShards} shards; keeping this coordinator's {_totalShards}");
            }

            foreach (PeerNodeState state in handoff.Peers)
            {
                if (string.IsNullOrEmpty(state.ProcessId) || string.IsNullOrEmpty(state.Url) || state.ProcessId == _setup.Id) continue;
                if (_peers.ContainsKey(state.ProcessId)) continue; // what this coordinator heard itself is newer
                _peers[state.ProcessId] = PeerNode.FromState(state);
                _members.AddWorker(state.ProcessId, state.Url);
                _memberSince.Remove(state.ProcessId);
                _dropped.Remove(state.ProcessId);
            }

            foreach (SuccessionEntry member in handoff.Members)
            {
                if (string.IsNullOrEmpty(member.ProcessId) || string.IsNullOrEmpty(member.Url)) continue;
                if (member.IsOriginalCoordinator || member.ProcessId == _setup.Id || _members.Contains(member.ProcessId)) continue;
                _members.AddWorker(member.ProcessId, member.Url);
                _dropped.Remove(member.ProcessId);
            }
            _members.SetOriginal(_setup.Id, _setup.Url);

            // Members that aren't workers here can still be removed later, with a majority
            foreach (SuccessionEntry member in _members.GetAll())
            {
                if (member.ProcessId != _setup.Id && !_peers.ContainsKey(member.ProcessId) && !_memberSince.ContainsKey(member.ProcessId))
                    _memberSince[member.ProcessId] = now;
            }

            _graceOver = false;
            _startedAt = now;
            _lastQuorum = now;
            _active = true;
            _movedTo = null;
            reply = new CoordinatorHandoffReply(true, _term);
            _logger.Log(LogLevel.Information, $"Took back the coordinator role from {handoff.FromCoordinatorId}: {_peers.Count} workers, term {_term}");
        }

        await _server.RespondAsync(request, 200, reply).ConfigureAwait(false);
    }

    // ---- Background work ----

    private async Task RunLoopAsync(CancellationToken ct)
    {
        TimeSpan tick = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond * 20, _timings.HeartbeatInterval.Ticks / 2));
        using PeriodicTimer timer = new(tick);
        long lastProbe = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    Tick();

                    if (!_setup.IsOriginal && _setup.OriginalUrl is not null && IsActive
                        && (lastProbe == 0 || Stopwatch.GetElapsedTime(lastProbe) >= _timings.OriginalProbeInterval))
                    {
                        lastProbe = Stopwatch.GetTimestamp();
                        await ProbeOriginalAsync(_setup.OriginalUrl, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Log(LogLevel.Error, $"Coordinator error: {ex.Message}", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped
        }
    }

    private void Tick()
    {
        lock (_lock)
        {
            if (!_active)
            {
                if (_movedTo is not null && !IsRetired && Stopwatch.GetElapsedTime(_steppedDownAt) >= _timings.StepDownLinger)
                    Retire();
                return;
            }

            // Members are only removed while more than half are heard from, so a coordinator cut off
            // from the majority can never shrink the cluster until it looks like a majority
            if (HasQuorum())
            {
                _lastQuorum = Stopwatch.GetTimestamp();
                DropSilentMembers();
            }
            else if (!_setup.IsOriginal && Stopwatch.GetElapsedTime(_lastQuorum) >= _timings.StartupGrace)
            {
                _active = false;
                _logger.Log(LogLevel.Warning, $"Temporary coordinator {_setup.Id} stepped down: it hasn't heard from more than half of the members in {_timings.StartupGrace.TotalSeconds:F0}s");
                return;
            }

            if (!_graceOver && Stopwatch.GetElapsedTime(_startedAt) >= _timings.StartupGrace)
            {
                _graceOver = true;
                _logger.Log(LogLevel.Information, $"Coordinator {_setup.Id}: startup wait over, assigning shards no worker reported");
            }

            if (!_graceOver || !HasQuorum()) return;

            PeerNode[] alive = _peers.Values.Where(p => p.SinceHeartbeat < _timings.Lease).OrderBy(p => _members.GetPosition(p.ProcessId)).ToArray();
            if (alive.Length == 0) return;

            AssignUnassignedShards(alive);

            if (Stopwatch.GetElapsedTime(_lastBalance) >= _timings.BalanceInterval)
            {
                _lastBalance = Stopwatch.GetTimestamp();
                foreach (ShardMigrationRequest move in LoadBalancer.FindMoves(alive, _totalShards, _timings.BalanceCooldown))
                    ApplyMove(move);
            }
        }
    }

    /// <summary>
    /// Removes workers silent for longer than <see cref="ClusterTimings.DropAfter"/>. Their lease ran out
    /// earlier, so they have stopped their shards, which can now go to other workers.
    /// Only called while more than half of the members are heard from.
    /// </summary>
    private void DropSilentMembers()
    {
        foreach (PeerNode peer in _peers.Values.Where(p => p.SinceHeartbeat >= _timings.DropAfter).ToArray())
        {
            _peers.Remove(peer.ProcessId);
            _members.Remove(peer.ProcessId);
            _dropped.Add(peer.ProcessId);
            _logger.Log(LogLevel.Error, $"Worker {peer.ProcessId} silent for {peer.SinceHeartbeat.TotalSeconds:F0}s, removed; its shards [{string.Join(", ", peer.GetShardsSnapshot())}] will be reassigned");
        }

        // Members only heard of through other workers, and an unreachable original coordinator
        foreach ((string id, long since) in _memberSince.ToArray())
        {
            bool heard = _members.GetAll().Any(m => m.ProcessId == id && m.IsOriginalCoordinator)
                && _originalHeardAt != 0 && Stopwatch.GetElapsedTime(_originalHeardAt) < _timings.DropAfter;
            if (heard || Stopwatch.GetElapsedTime(since) < _timings.DropAfter) continue;

            _memberSince.Remove(id);
            _members.Remove(id);
            _dropped.Add(id);
            _logger.Log(LogLevel.Warning, $"Member {id} not heard from in {_timings.DropAfter.TotalSeconds:F0}s, removed from the cluster");
        }
    }

    private void AssignUnassignedShards(PeerNode[] alive)
    {
        HashSet<int> assigned = _peers.Values.SelectMany(p => p.GetShardsSnapshot()).ToHashSet();
        int[] unassigned = Enumerable.Range(0, _totalShards).Where(s => !assigned.Contains(s)).ToArray();
        if (unassigned.Length > 0)
        {
            foreach ((PeerNode target, List<int> shards) in ShardAssigner.ReassignShards(unassigned, alive))
                _logger.Log(LogLevel.Information, $"Assigned shards [{string.Join(", ", shards)}] to {target.ProcessId}");
        }

        // Even out a worker that has less than its share, for example one that just joined. Every worker is
        // passed, not only the ones heard from lately: a quiet worker's shards are still its own, and a shard
        // taken from it waits until it reports the shard stopped or is removed.
        PeerNode[] everyone = _peers.Values.ToArray();
        int fairShare = _totalShards / everyone.Length;
        foreach (PeerNode peer in alive.Where(p => p.ShardCount < fairShare))
        {
            foreach (ShardMigrationRequest move in ShardAssigner.AssignNewWorker(everyone, peer, _totalShards))
                _logger.Log(LogLevel.Information, $"Moving shard {move.ShardId} from {move.FromNode} to {move.ToNode}: {move.Reason}");
        }
    }

    private void ApplyMove(ShardMigrationRequest move)
    {
        if (!_peers.TryGetValue(move.FromNode, out PeerNode? from) || !_peers.TryGetValue(move.ToNode, out PeerNode? to)) return;

        bool removed;
        lock (from.ShardsLock)
            removed = from.AssignedShards.Remove(move.ShardId);
        if (!removed) return;

        lock (to.ShardsLock)
            to.AssignedShards.Add(move.ShardId);
        from.RecordMovedAway();
        _logger.Log(LogLevel.Information, $"Moving shard {move.ShardId} from {move.FromNode} to {move.ToNode}: {move.Reason}");
    }

    /// <summary>
    /// A temporary coordinator checks whether the original is back, and hands the cluster to it.
    /// </summary>
    private async Task ProbeOriginalAsync(string originalUrl, CancellationToken ct)
    {
        HealthCheckResponse? health;
        try
        {
            health = await _client.GetAsync<HealthCheckResponse>($"{originalUrl}/health", _timings.RequestTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return;
        }
        if (health is null) return;

        CoordinatorHandoffData handoff;
        lock (_lock)
        {
            _originalHeardAt = Stopwatch.GetTimestamp();
            if (!_active || !health.IsCoordinator || !health.IsActiveCoordinator || health.ProcessId != OriginalCoordinatorId) return;

            // Stop granting leases and assigning shards first, so the state sent is the last word.
            // Workers are pointed to the original whatever happens to the handoff: it answered, and it
            // waits the startup time before handing out shards nobody reported.
            _active = false;
            _movedTo = originalUrl;
            _steppedDownAt = Stopwatch.GetTimestamp();
            handoff = new CoordinatorHandoffData(
                Term: _term,
                FromCoordinatorId: _setup.Id,
                TotalShards: _totalShards,
                MaxConcurrency: _maxConcurrency,
                Members: _members.GetAll(),
                Peers: _peers.Values.Select(p => p.ToState()).ToList());
        }

        try
        {
            CoordinatorHandoffReply? reply = await _client.PostAsync<CoordinatorHandoffData, CoordinatorHandoffReply>($"{originalUrl}/coordinator/handoff", handoff, _timings.RequestTimeout, ct).ConfigureAwait(false);
            if (reply?.Accepted == true)
                _logger.Log(LogLevel.Information, $"Temporary coordinator {_setup.Id} handed back to the original coordinator at {originalUrl}");
            else
                _logger.Log(LogLevel.Warning, $"The original coordinator at {originalUrl} didn't accept the handoff; workers move to it and report their shards");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Log(LogLevel.Warning, $"Handing back to the original coordinator failed ({ex.Message}); workers move to it and report their shards");
        }
    }

    private void Retire()
    {
        IsRetired = true;
        UnmapRoutes();
        _logger.Log(LogLevel.Information, $"Coordinator {_setup.Id} retired");
    }

    private void UnmapRoutes()
    {
        _server.Unmap("POST", "/heartbeat");
        _server.Unmap("POST", "/unregister");
        _server.Unmap("GET", "/cluster");
        if (_setup.IsOriginal) _server.Unmap("POST", "/coordinator/handoff");
        if (_setup.MapHealth) _server.Unmap("GET", "/health");
    }

    /// <summary>
    /// Stops the coordinator. Safe to call more than once and before StartAsync.
    /// Example: await coordinator.StopAsync();
    /// </summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1) return;

        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch { /* Best effort */ }
        }

        lock (_lock) _active = false;
        UnmapRoutes();
        if (_setup.OwnsServer) _server.Dispose();
        if (_setup.OwnsClient) _client.Dispose();
        _logger.Log(LogLevel.Information, $"Coordinator {_setup.Id} stopped");
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _cts.Dispose();
    }
}

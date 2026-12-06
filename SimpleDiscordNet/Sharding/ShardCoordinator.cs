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

    /// <summary>
    /// The smallest number of members (the original coordinator and the workers) the cluster has. A coordinator needs to
    /// have heard from more than half of the known members, or of this number when it is larger, before it renews any
    /// lease. Set it to the number of machines the cluster normally runs, so an original coordinator restarted where it
    /// can't reach most of them can't reach a majority with one or two fresh workers while a temporary coordinator still
    /// runs the cluster. 0 (the default) means no minimum. When it is larger than the members that exist, no coordinator
    /// reaches a majority and no shard runs; this is logged. The original coordinator sends it in every heartbeat reply,
    /// and a worker that takes over passes the value it last received to its temporary coordinator.
    /// </summary>
    public int MinimumClusterSize { get; init; }

    /// <summary>Reads Discord's shard count and max_concurrency. Used when <see cref="TotalShards"/> is 0.</summary>
    public Func<CancellationToken, Task<(int Shards, int MaxConcurrency)>>? GatewayLimits { get; init; }

    /// <summary>False when the hosting worker answers GET /health itself.</summary>
    public bool MapHealth { get; init; } = true;

    public ClusterTimings Timings { get; init; } = ClusterTimings.Default;
}

/// <summary>
/// Hands out shards to workers, and keeps a shard from running on two workers at once under the conditions
/// <see cref="ClusterTimings"/> sets out.
///
/// Workers send a heartbeat every few seconds listing the shards they run. The reply tells each worker
/// which shards to run and renews its lease (see <see cref="ClusterTimings"/>). A shard is only given to a
/// worker once no other worker reports running it, so moving a shard always stops it first.
/// Leases are only renewed while this coordinator has heard from more than half of the members. Each reply carries a
/// token the worker echoes in its next heartbeat, and a worker counts as heard from at the time its echoed token was
/// issued, on this coordinator's own clock, so a heartbeat held back on the way can't make it look recent.
/// Heartbeats, unregisters and handoffs carry the sender's instance and a sequence number, and only messages newer
/// than the last one applied from that sender change anything, so one held back on the way and delivered later can't
/// bring back older state. When a new process takes over a worker's ID, the shards the old one may still run stay
/// held for it until <see cref="ClusterTimings.DropAfter"/> after its last grant or report, or until it unregisters, also
/// after a handoff to the original coordinator and after the new process left.
/// Before each fresh login (IDENTIFY) of a shard, a worker asks for a permit (POST /identify/permit) and reports the login
/// sent (POST /identify/sent), so no two logins of one max_concurrency bucket come closer than
/// <see cref="ClusterTimings.IdentifySpacing"/> anywhere in the cluster (see <see cref="RequestIdentifyPermit"/>).
/// A coordinator that may have missed leases another coordinator granted (it has a majority again after going without
/// one for the quorum window, or a worker arrives that followed another coordinator) waits the startup time again, and
/// grants each worker only the shards it reports running until then.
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
    private readonly Dictionary<string, long> _dropped = new(StringComparer.Ordinal); // removed members -> when; see MarkDropped
    private readonly HashSet<string> _toLevel = new(StringComparer.Ordinal); // joined during the startup wait, given a share when it ends
    private readonly Dictionary<int, long> _lastStart = []; // max_concurrency bucket -> when a shard in it was last let start
    private readonly Dictionary<int, long> _lastMoved = []; // shard -> when the load balancer last moved it
    private readonly Dictionary<int, long> _lastLogin = []; // max_concurrency bucket -> when a login permit was last given, or a login last reported sent
    private readonly Dictionary<int, PermitHold> _permitHeld = []; // max_concurrency bucket -> the permit given and not yet reported sent
    private int _permitsGranted;
    private readonly Dictionary<(string ProcessId, string Instance), Floor> _floors = []; // workers no longer in _peers: lowest sequence still applied
    private readonly Dictionary<string, Floor> _handoffs = new(StringComparer.Ordinal); // temporary coordinator instance -> last handoff taken
    private readonly Dictionary<string, long> _handedOverFrom = new(StringComparer.Ordinal); // coordinator ID -> highest term of a handoff taken from it
    private readonly List<LeftHold> _leftHolds = []; // shards held for earlier processes of workers no longer in _peers
    private readonly string _instance = ClusterId.NewInstance(); // this coordinator object, for the handoffs it sends
    private long _handoffSequence;
    private long _term;
    private int _totalShards;
    private int _maxConcurrency;
    private long _startedAt;
    private bool _graceOver;
    private bool _onlyRunning; // the startup wait was started again (see RestartStartupWait): grant only shards a worker runs
    private bool _active;
    private string? _movedTo;
    private long _steppedDownAt;
    private long _originalHeardAt;
    private long _lastBalance;
    private long _lastQuorum;
    private long _firstTerm; // this process's term when it started; its term only goes up from there
    private bool _reportedBelowMinimum;

    private Task? _loop;
    private int _started;
    private int _stopped;
    private volatile bool _retired; // read by the hosting worker's health check without the lock

    public ShardCoordinator(ProtectedToken token, string listenUrl, NativeLogger logger)
        : this(CreateOriginalSetup(token, listenUrl, logger, DiscordAddresses.Default))
    {
    }

    /// <param name="addresses">Where to read the shard count from (GET /gateway/bot), Discord or the API base URL, and whether through the system proxy.</param>
    /// <param name="minimumClusterSize">See <see cref="CoordinatorSetup.MinimumClusterSize"/>; 0 for no minimum.</param>
    internal ShardCoordinator(ProtectedToken token, string listenUrl, NativeLogger logger, DiscordAddresses addresses, int minimumClusterSize = 0)
        : this(CreateOriginalSetup(token, listenUrl, logger, addresses) with { MinimumClusterSize = minimumClusterSize })
    {
    }

    internal ShardCoordinator(CoordinatorSetup setup)
    {
        try
        {
            setup.Timings.Validate();
            ArgumentOutOfRangeException.ThrowIfNegative(setup.MinimumClusterSize, nameof(setup.MinimumClusterSize));
        }
        catch
        {
            // Nothing else will dispose what this coordinator was given to own
            if (setup.OwnsServer) setup.Server.Dispose();
            if (setup.OwnsClient) setup.Client.Dispose();
            throw;
        }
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
        ShardHttpServer server = new(listenUrl, secret, logger);
        ShardHttpClient client;
        try
        {
            client = new ShardHttpClient(secret);
        }
        catch
        {
            server.Dispose();
            throw;
        }
        return new CoordinatorSetup
        {
            Server = server,
            OwnsServer = true,
            Client = client,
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
    public bool IsRetired => _retired;

    /// <summary>
    /// Starts the coordinator: reads the shard count from Discord if needed, then begins accepting workers.
    /// Throws if Discord's shard count can't be read after several tries, rather than guessing one.
    /// Example: await coordinator.StartAsync(ct);
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped) == 1, this);
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        try
        {
            await StartCoreAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // A start that failed (shard count unreadable, port in use) can be tried again
            Volatile.Write(ref _started, 0);
            throw;
        }
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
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
            _firstTerm = _term;
            _active = true;
        }

        _server.Map("POST", "/heartbeat", HandleHeartbeatAsync);
        _server.Map("POST", "/unregister", HandleUnregisterAsync);
        _server.Map("POST", "/identify/permit", HandleIdentifyPermitAsync);
        _server.Map("POST", "/identify/sent", HandleIdentifySentAsync);
        _server.Map("GET", "/cluster", HandleClusterStateAsync);
        if (_setup.IsOriginal) _server.Map("POST", "/coordinator/handoff", HandleHandoffAsync);
        if (_setup.MapHealth) _server.Map("GET", "/health", HandleHealthAsync);
        if (_setup.OwnsServer) _server.Start();

        _loop = Task.Run(() => RunLoopAsync(_cts.Token));
        _logger.Log(LogLevel.Information, $"Coordinator {_setup.Id} started on {_setup.Url}: {_totalShards} shards, max_concurrency {_maxConcurrency}, term {_term}{(_setup.MinimumClusterSize > 0 ? $", minimum cluster size {_setup.MinimumClusterSize}" : string.Empty)}{(_setup.IsOriginal ? string.Empty : " (temporary)")}");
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

    /// <summary>The largest GET /gateway/bot reply read: a few hundred bytes of JSON.</summary>
    internal const int MaxGatewayBotBytes = 64 * 1024;

    private static readonly TimeSpan GatewayBotTimeout = TimeSpan.FromSeconds(15);

    private static async Task<(int Shards, int MaxConcurrency)> ReadGatewayLimitsAsync(ProtectedToken token, DiscordAddresses addresses, CancellationToken ct)
    {
        using HttpClient http = new(HostEncryptionClient.Handler(addresses.Encryption,
            HostCertificateTrust.Handler(addresses.Trust, () => new SocketsHttpHandler { UseProxy = addresses.UseProxy, AllowAutoRedirect = false }))) { Timeout = Timeout.InfiniteTimeSpan };
        using HttpRequestMessage request = new(HttpMethod.Get, addresses.Rest + "/gateway/bot");
        // On the request, not the client's defaults, so the header lives only as long as this one call
        request.Headers.TryAddWithoutValidation("Authorization", token.AuthorizationHeader());
        request.Headers.UserAgent.ParseAdd(Core.LibraryInfo.UserAgent);

        // One time limit for the headers and the body together: HttpClient.Timeout would stop at the headers
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(GatewayBotTimeout);
        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            byte[] body = await HostEncryptionClient.ReadCappedAsync(response.Content, MaxGatewayBotBytes, timeout.Token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The /gateway/bot reply is larger than {MaxGatewayBotBytes / 1024} KiB.");
            return ParseGatewayLimits(body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"GET /gateway/bot took longer than {GatewayBotTimeout.TotalSeconds:F0}s.");
        }
    }

    internal static (int Shards, int MaxConcurrency) ParseGatewayLimits(string gatewayBotJson)
        => ParseGatewayLimits(System.Text.Encoding.UTF8.GetBytes(gatewayBotJson));

    internal static (int Shards, int MaxConcurrency) ParseGatewayLimits(ReadOnlyMemory<byte> gatewayBotJson)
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
        if (!ClusterId.IsValidId(heartbeat.ProcessId) || !ClusterId.IsValidUrl(heartbeat.ListenUrl)
            || heartbeat.RunningShards is null || heartbeat.KnownMembers is null)
        {
            throw new ClusterBadRequestException("process_id, listen_url, running_shards and known_members are required; process_id and listen_url must be plain text, listen_url an http address");
        }
        if (heartbeat.ProcessId == OriginalCoordinatorId)
            throw new ClusterBadRequestException($"process_id '{OriginalCoordinatorId}' is the original coordinator's");
        if (!ClusterId.IsValidInstance(heartbeat.Instance) || heartbeat.Sequence <= 0)
            throw new ClusterBadRequestException("instance and sequence are required");
        if (heartbeat.StartedAt <= 0 || heartbeat.StartedAt > ClusterAuth.NowMs() + (long)ClusterAuth.MaxClockDifference.TotalMilliseconds)
            throw new ClusterBadRequestException("started_at is required: the time the worker process started, in Unix milliseconds, not in the future");

        HeartbeatReply? reply;
        int status = 200;
        string error = "Not coordinating";
        lock (_lock)
        {
            reply = HandleHeartbeatLocked(heartbeat, heartbeat.Instance, ref status, ref error);
        }

        if (reply is null)
            await _server.RespondAsync(request, status, new HttpErrorResponse { error = error }).ConfigureAwait(false);
        else
            await _server.RespondAsync(request, 200, reply).ConfigureAwait(false);
    }

    private HeartbeatReply? HandleHeartbeatLocked(WorkerHeartbeat heartbeat, string instance, ref int status, ref string error)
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

        _peers.TryGetValue(heartbeat.ProcessId, out PeerNode? known);
        if (!IsNewer(known, heartbeat.ProcessId, instance, heartbeat.Sequence, heartbeat.StartedAt, out bool startedEarlier))
        {
            // Older than what was applied from this worker: held back on the way, or a retired process, or (startedEarlier)
            // a process that started before the live one with this ID. Nothing changes. The start-time refusal is not
            // remembered: it holds while the live process stays in the list and ends when that one is dropped, unregisters
            // or is replaced, so a process that really is the newest (its clock was behind) takes the ID then. A message of
            // the really older process held back on the way is refused by its signed time (ClusterAuth.MaxClockDifference)
            // long before DropAfter, which is longer.
            status = 409;
            if (startedEarlier)
            {
                error = "Stale heartbeat: a process that started later uses this worker ID" + SharedIdHint;
                NoteOlderProcess(heartbeat.ProcessId, instance);
            }
            else if (known?.Instance is { } live && live != instance)
            {
                // Another process than the live one: it was replaced by a newer process with this ID
                error = "Stale heartbeat: another process uses this worker ID" + SharedIdHint;
            }
            else
            {
                error = "Stale heartbeat";
            }
            return null;
        }

        if (heartbeat.Term > _term)
        {
            // The worker follows a newer coordinator. A temporary coordinator is out of date and steps down.
            // The original stays available: the newer coordinator hands the cluster back to it, which also
            // covers a restarted original whose clock gave it a lower term than a temporary one.
            status = 409;
            error = "A newer coordinator exists";
            if (!_setup.IsOriginal)
            {
                _active = false;
                _logger.Log(LogLevel.Warning, $"Coordinator {_setup.Id} (term {_term}) stepped down: worker {heartbeat.ProcessId} follows term {heartbeat.Term}");
            }
            return null;
        }

        string url = ShardUrl.Normalize(heartbeat.ListenUrl);
        PeerNode? peer = known;
        bool isNew = peer is null;
        if (peer is null)
        {
            peer = new PeerNode(heartbeat.ProcessId, url);
            _peers[heartbeat.ProcessId] = peer;
        }
        else if (peer.Instance is { } previous && previous != instance)
        {
            // A new process with this worker's ID: messages from the old one are refused from now on. The old one may
            // still run its shards until its lease ends, plus its lease guard's check and its stop, so they are held for
            // it until DropAfter after its last grant or report (or until it unregisters), as for a silent worker.
            SetFloor(peer.ProcessId, previous, long.MaxValue);
            peer.ReplaceInstance(_timings.DropAfter);
            _logger.Log(LogLevel.Warning, $"Worker {peer.ProcessId} restarted (a new process uses its ID); messages from the previous process are ignored from now on, and its shards move to the new one once the previous process has surely stopped them ({_timings.DropAfter.TotalSeconds:F0}s after its last heartbeat at most)");
        }
        peer.RecordSequence(instance, heartbeat.Sequence, heartbeat.StartedAt);
        _floors.Remove((peer.ProcessId, instance));
        peer.Url = url;
        peer.MaxShards = heartbeat.MaxShards;
        int[] running = heartbeat.RunningShards.Distinct().ToArray();
        peer.RecordHeartbeat(running, heartbeat.TotalShards, heartbeat.Metrics);
        peer.RecordEcho(heartbeat.Echo);

        _dropped.Remove(heartbeat.ProcessId);
        _memberSince.Remove(heartbeat.ProcessId);
        _members.AddWorker(heartbeat.ProcessId, url);
        DropMembersAtAddress(heartbeat.ProcessId, url);
        MergeReportedMembers(heartbeat.KnownMembers);

        // A worker that comes from another coordinator may leave others behind that still run shards under that
        // coordinator's leases, which this one can't see: wait the startup time again before handing any out
        bool fromAnother = CameFromAnotherCoordinator(heartbeat);
        if (fromAnother)
            RestartStartupWait($"worker {heartbeat.ProcessId} comes from coordinator {(ClusterId.IsValidId(heartbeat.EchoCoordinator) ? heartbeat.EchoCoordinator : "(unnamed)")} (term {heartbeat.EchoTerm})");

        if (isNew || fromAnother)
            AdoptRunningShards(peer, running, heartbeat.TotalShards);
        ReleaseAboveLimit(peer, running);
        if (isNew)
        {
            // A joining worker is given its share once: now, or when the startup wait ends
            if (_graceOver)
                ShardAssigner.AssignNewWorker(_peers.Values.ToArray(), peer, _totalShards);
            else
                _toLevel.Add(peer.ProcessId);
            _logger.Log(LogLevel.Information, $"Worker {peer.ProcessId} joined at {url}, running [{string.Join(", ", running)}], assigned [{string.Join(", ", peer.GetShardsSnapshot())}]");
        }

        bool granted = HasQuorum();
        NoteQuorum(granted);
        if (!granted) return WithToken(peer, Reply(false, [], null));

        List<int> shards = DesiredFor(peer, out TimeSpan? paceWait);
        peer.RecordGrant(shards.ToArray());
        return WithToken(peer, Reply(true, shards, null, paceWait) with { GlobalShare = CurrentGlobalShares().GetValueOrDefault(peer.ProcessId, GlobalShareFloor) });
    }

    /// <summary>
    /// How soon a worker that doesn't count toward the majority yet (its first heartbeat, or its first since a coordinator
    /// change) is asked to send its next heartbeat, so it echoes its token without waiting a whole heartbeat interval.
    /// A worker refused a lease while another worker's first echo is still due is asked the same, as the majority may
    /// be there once that echo arrives.
    /// </summary>
    internal const int EchoSoonMs = 100;

    /// <summary>
    /// Adds a new token to a reply (see <see cref="PeerNode.IssueToken"/>). A worker not counted toward the majority yet is
    /// asked to echo it soon, and so is one refused a lease while another worker's first echo is due.
    /// </summary>
    private HeartbeatReply WithToken(PeerNode peer, HeartbeatReply reply)
    {
        reply = reply with { Token = peer.IssueToken() };
        if (!peer.HeardWithin(_timings.QuorumWindow)
            || (!reply.LeaseGranted && _peers.Values.Any(p => p.AwaitingFirstEcho(_timings.QuorumWindow))))
            reply = reply with { NextHeartbeatMs = Math.Min(reply.NextHeartbeatMs ?? int.MaxValue, EchoSoonMs) };
        return reply;
    }

    /// <summary>
    /// True when the heartbeat echoes the token of a reply from another coordinator than this process (in any term it
    /// has had since it started: a handoff moves its term on), and not from one whose cluster this coordinator took over in
    /// a handoff (that state is already known here). The original coordinator's ID with a term from before this process
    /// started is an earlier process of it, so it counts as another.
    /// </summary>
    private bool CameFromAnotherCoordinator(WorkerHeartbeat heartbeat)
    {
        if (heartbeat.EchoCoordinator is not { } id || heartbeat.EchoTerm is not { } term) return false;
        if (id == _setup.Id && term >= _firstTerm && term <= _term) return false;
        return !(_handedOverFrom.TryGetValue(id, out long handedOver) && term <= handedOver);
    }

    /// <summary>
    /// Starts the startup wait again: no shard nobody reports running is handed out until it ends, and until then each
    /// worker is granted only the shards it reports running. Used when this coordinator may have missed leases another
    /// coordinator granted: it has a majority again after going without one for at least the quorum window, or a worker
    /// arrives that followed another coordinator.
    /// </summary>
    private void RestartStartupWait(string reason)
    {
        _graceOver = false;
        _startedAt = Stopwatch.GetTimestamp();
        _onlyRunning = true;
        _logger.Log(LogLevel.Warning, $"Coordinator {_setup.Id}: {reason}. Waiting {_timings.StartupGrace.TotalSeconds:F0}s again before handing out shards no worker reports running; until then each worker is granted only the shards it runs");
    }

    /// <summary>
    /// Records whether this coordinator has a majority now, and starts the startup wait again when it has one after
    /// going without one for at least <see cref="ClusterTimings.QuorumWindow"/>: leases may have been granted elsewhere meanwhile.
    /// The time without one counts from its start until its first majority, so a first majority that comes later than
    /// that window after the start (workers joining late) restarts the wait too; the log line says "none for", not "again".
    /// </summary>
    private void NoteQuorum(bool has)
    {
        if (!has) return;
        long now = Stopwatch.GetTimestamp();
        TimeSpan without = Stopwatch.GetElapsedTime(_lastQuorum, now);
        if (without >= _timings.QuorumWindow)
            RestartStartupWait($"it has a majority (none for {without.TotalSeconds:F1}s)");
        _lastQuorum = now;
    }

    /// <summary>
    /// True when a message from this worker instance is newer than anything applied from it. A process that was
    /// replaced or unregistered never is (see <see cref="SetFloor"/> for the limit on how many are remembered); within
    /// one process the sequence must go up, also across the worker being dropped and joining again; a process with the
    /// ID of the one applied last is newer only when it started later (<paramref name="startedAt"/>, from its own
    /// clock): a message of an older process that this coordinator never heard from, held back on the way, can't tell
    /// itself from a newer one by its random instance, so the start time decides. Equal start times are not newer; when
    /// either start time is not known (0: a state from a handoff that carried none) the message counts as newer.
    /// <paramref name="startedEarlier"/> is true when the message was refused only because of that comparison. That
    /// refusal lasts only while the process it was compared with is the one applied last and has been heard from within
    /// <see cref="ClusterTimings.DropAfter"/>: nothing is remembered, so once that one is dropped, unregisters, is replaced or
    /// has been silent that long, the message is judged again (against the next one, or none).
    /// </summary>
    private bool IsNewer(PeerNode? peer, string processId, string instance, long sequence, long startedAt, out bool startedEarlier)
    {
        startedEarlier = false;
        if (_floors.TryGetValue((processId, instance), out Floor floor))
        {
            if (Stopwatch.GetTimestamp() >= floor.ExpiresAt) _floors.Remove((processId, instance));
            else if (sequence <= floor.Sequence) return false;
        }
        if (peer?.Instance is null) return true;
        if (peer.Instance == instance) return sequence > peer.Sequence;
        // Only while the live process has been heard from within DropAfter. Silent for longer, it has surely stopped its shards
        // and may be dead, and a message that reaches here is at most a clock window old (ClusterAuth.MaxClockDifference, much
        // less than DropAfter), so an older process sending it would have run beside the silent one: a restart whose clock was
        // behind must not stay refused for a process that is gone, and with no majority nobody drops that one.
        startedEarlier = startedAt > 0 && peer.Started > 0 && startedAt <= peer.Started && peer.SinceHeartbeat < _timings.DropAfter;
        return !startedEarlier;
    }

    /// <summary>The same for an unregister, which is only looked at when it comes from the process applied last: no start time to compare.</summary>
    private bool IsNewer(PeerNode? peer, string processId, string instance, long sequence)
        => IsNewer(peer, processId, instance, sequence, peer?.Started ?? 0, out _);

    /// <summary>
    /// Remembers the last sequence applied from a worker process that is no longer in <see cref="_peers"/>, for
    /// <see cref="FloorKeep"/>: longer than a signed message stays fresh, so every message it could still send or have
    /// held back is ordered. A process that must never be applied again (<see cref="long.MaxValue"/>: it was replaced or
    /// unregistered) is remembered for good, so one that comes back after a long pause (a suspended machine) can't take
    /// its worker's place back. At most <see cref="MaxFloors"/> are kept: past that, ended entries go first, then the
    /// entry that ends soonest, and among those kept for good the oldest.
    /// </summary>
    private void SetFloor(string processId, string instance, long sequence)
    {
        long now = Stopwatch.GetTimestamp();
        if (_floors.Count >= MaxFloors && !_floors.ContainsKey((processId, instance)))
        {
            foreach (((string, string) key, Floor old) in _floors)
                if (now >= old.ExpiresAt) _floors.Remove(key);
            if (_floors.Count >= MaxFloors) _floors.Remove(_floors.MinBy(f => (f.Value.ExpiresAt, f.Value.SetAt)).Key);
        }
        long expires = sequence == long.MaxValue ? long.MaxValue : now + (long)(FloorKeep.TotalSeconds * Stopwatch.Frequency);
        _floors[(processId, instance)] = new Floor(sequence, expires, now);
    }

    /// <summary>Keeps the ordering of a worker that leaves <see cref="_peers"/>, so its older messages stay refused.</summary>
    private void Forget(PeerNode peer, bool forGood)
    {
        if (peer.Instance is { } instance) SetFloor(peer.ProcessId, instance, forGood ? long.MaxValue : peer.Sequence);
    }

    private static readonly TimeSpan FloorKeep = TimeSpan.FromMinutes(10);
    private const int MaxFloors = 4096;

    /// <summary><paramref name="ExpiresAt"/> is <see cref="long.MaxValue"/> for an entry kept for good.</summary>
    private readonly record struct Floor(long Sequence, long ExpiresAt, long SetAt = 0);

    /// <summary>
    /// Remembers that a member was removed, so the member lists other workers still send can't add it back. Kept for
    /// <see cref="FloorKeep"/>, by then every worker has a member list without it; at most <see cref="MaxFloors"/>
    /// (the oldest go first), so worker IDs that change with every restart don't make the list grow without end.
    /// </summary>
    private void MarkDropped(string processId)
    {
        long now = Stopwatch.GetTimestamp();
        if (_dropped.Count >= MaxFloors && !_dropped.ContainsKey(processId))
        {
            long keep = (long)(FloorKeep.TotalSeconds * Stopwatch.Frequency);
            foreach ((string id, long at) in _dropped)
                if (now - at >= keep) _dropped.Remove(id);
            if (_dropped.Count >= MaxFloors) _dropped.Remove(_dropped.MinBy(d => d.Value).Key);
        }
        _dropped[processId] = now;
    }

    /// <summary>True when the member was removed within <see cref="FloorKeep"/>.</summary>
    private bool IsDropped(string processId)
    {
        if (!_dropped.TryGetValue(processId, out long at)) return false;
        if (Stopwatch.GetElapsedTime(at) < FloorKeep) return true;
        _dropped.Remove(processId);
        return false;
    }

    /// <summary>
    /// Shards held for an earlier process of a worker that is no longer in <see cref="_peers"/>: the worker that replaced
    /// it unregistered or was removed, but the earlier process may still run them until <see cref="Until"/> (a Stopwatch
    /// timestamp), or until it unregisters. <see cref="Instance"/> is null for merged entries.
    /// </summary>
    private sealed record LeftHold(string ProcessId, string? Instance, long Sequence, int[] Shards, long Until);

    /// <summary>
    /// Keeps holding what a peer that leaves <see cref="_peers"/> still held for the earlier processes it replaced
    /// (see <see cref="PeerNode.ReplaceInstance"/>). At most <see cref="MaxFloors"/> entries; past that the two that end
    /// soonest are merged, so no shard stops being held early.
    /// </summary>
    private void KeepReplacedHolds(PeerNode peer) => KeepHolds(peer.ProcessId, peer.TakeReplaced(), TimeSpan.MaxValue);

    /// <summary>
    /// Adds holds from handoff entries (<paramref name="processId"/> or each entry's own ID), for the time each had left,
    /// at most <paramref name="cap"/>. Shard IDs outside this coordinator's shard count are left out.
    /// </summary>
    private void KeepHolds(string? processId, List<ReplacedProcessState>? holds, TimeSpan cap)
    {
        if (holds is null) return;
        long now = Stopwatch.GetTimestamp();
        foreach (ReplacedProcessState held in holds)
        {
            if (held is null || held.MillisLeft <= 0) continue;
            string? id = processId ?? held.ProcessId;
            if (!ClusterId.IsValidId(id)) continue;
            int[] shards = PeerNode.InRange(held.Shards, _totalShards);
            if (shards.Length == 0) continue;
            double seconds = Math.Min(held.MillisLeft / 1000.0, cap.TotalSeconds);
            string? instance = ClusterId.IsValidInstance(held.Instance) ? held.Instance : null;
            if (_leftHolds.Count >= MaxFloors)
            {
                _leftHolds.RemoveAll(h => now >= h.Until);
                if (_leftHolds.Count >= MaxFloors)
                {
                    _leftHolds.Sort((a, b) => a.Until.CompareTo(b.Until));
                    LeftHold a = _leftHolds[0], b = _leftHolds[1];
                    _leftHolds.RemoveRange(0, 2);
                    _leftHolds.Add(new LeftHold(a.ProcessId, null, 0, a.Shards.Union(b.Shards).ToArray(), Math.Max(a.Until, b.Until)));
                }
            }
            _leftHolds.Add(new LeftHold(id, instance, held.Sequence, shards, now + (long)(seconds * Stopwatch.Frequency)));
        }
    }

    /// <summary>
    /// An earlier process of a worker no longer in <see cref="_peers"/> unregistered: it stopped its shards first, so they
    /// are no longer held for it. True when it had such a hold and the unregister is newer than its last heartbeat.
    /// </summary>
    private bool ReleaseLeftHold(string processId, string instance, long sequence)
        => _leftHolds.RemoveAll(h => h.ProcessId == processId && h.Instance == instance && sequence > h.Sequence) > 0;

    /// <summary>The shards held for earlier processes of workers no longer in <see cref="_peers"/>.</summary>
    private int[] HeldForLeft()
    {
        if (_leftHolds.Count == 0) return [];
        long now = Stopwatch.GetTimestamp();
        _leftHolds.RemoveAll(h => now >= h.Until);
        return _leftHolds.SelectMany(h => h.Shards).Distinct().ToArray();
    }

    /// <summary>The holds of <see cref="_leftHolds"/> with the time each has left, for a handoff.</summary>
    private List<ReplacedProcessState>? LeftHoldStates()
    {
        if (_leftHolds.Count == 0) return null;
        long now = Stopwatch.GetTimestamp();
        _leftHolds.RemoveAll(h => now >= h.Until);
        if (_leftHolds.Count == 0) return null;
        // Rounded up, so the receiver never holds them for less time than is left here
        return _leftHolds.Select(h => new ReplacedProcessState(h.Instance, h.Sequence, h.Shards.ToList(),
            (long)Math.Ceiling(Stopwatch.GetElapsedTime(now, h.Until).TotalMilliseconds), h.ProcessId)).ToList();
    }

    /// <summary>
    /// The smallest part of Discord's global REST limit any process gets, whatever shards it runs: 5%, about 2.5 calls a
    /// second of the 50, enough for a process with no shards (this coordinator, or a worker waiting for shards) to make
    /// its own calls. With more than 10 processes it is 1 / (2 x processes) instead, so the floors never take more than
    /// half of the limit.
    /// </summary>
    public const double GlobalShareFloor = 0.05;

    /// <summary>
    /// Called with the part (0 to 1) of Discord's global REST limit this process may use, when it changes: the original
    /// coordinator's own process gets the floor share (it runs no shards), or all of it while no worker is heard from.
    /// Not called for a temporary coordinator, whose process is a worker and gets its share in its heartbeat replies.
    /// Called on the coordinator's background loop; an exception it throws is logged.
    /// </summary>
    internal Action<double>? GlobalShareChanged { get; set; }

    private double _ownShare = -1;

    /// <summary>
    /// Splits Discord's global REST limit, which counts every call the bot makes from any process, between processes:
    /// each gets <see cref="GlobalShareFloor"/> (or 1 / (2 x processes) when that is smaller), and the rest is shared in
    /// proportion to the shards each runs, or evenly when none runs any. Each share is rounded down to 4 decimal places,
    /// so the shares add up to at most 1, but never below <see cref="SmallestGlobalShare"/>: with more than 5,000
    /// processes the floor would round down to nothing, and a process must be able to make some calls. (Above 10,000
    /// processes the shares then add up to more than 1; the rate limiter allows each process at least one call a second
    /// whatever its share.)
    /// </summary>
    internal static Dictionary<string, double> GlobalShares(IReadOnlyCollection<(string Id, int Shards)> processes)
    {
        Dictionary<string, double> shares = new(StringComparer.Ordinal);
        int count = processes.Count;
        if (count == 0) return shares;

        double floor = Math.Min(GlobalShareFloor, 1.0 / (2 * count));
        double rest = 1.0 - floor * count;
        int total = processes.Sum(p => Math.Max(0, p.Shards));
        foreach ((string id, int shards) in processes)
        {
            double weight = total > 0 ? Math.Max(0, shards) / (double)total : 1.0 / count;
            shares[id] = Math.Max(SmallestGlobalShare, Math.Floor((floor + rest * weight) * 10_000) / 10_000);
        }
        return shares;
    }

    /// <summary>The smallest share <see cref="GlobalShares"/> gives: 0.0001, the smallest at 4 decimal places.</summary>
    public const double SmallestGlobalShare = 0.0001;

    /// <summary>
    /// Every process that makes calls now: the workers heard from within a lease, with the shards assigned to them, and
    /// the original coordinator's own process with none. Call with <see cref="_lock"/> held.
    /// </summary>
    private Dictionary<string, double> CurrentGlobalShares()
    {
        List<(string Id, int Shards)> processes = _peers.Values
            .Where(p => p.SinceHeartbeat < _timings.Lease)
            .Select(p => (p.ProcessId, p.ShardCount))
            .ToList();
        if (_setup.IsOriginal) processes.Add((_setup.Id, 0));
        return GlobalShares(processes);
    }

    /// <summary>Tells this process its own share when it changed. The original coordinator only.</summary>
    private void UpdateOwnGlobalShare()
    {
        if (!_setup.IsOriginal || GlobalShareChanged is not { } changed) return;
        double share;
        lock (_lock)
        {
            share = CurrentGlobalShares().GetValueOrDefault(_setup.Id, 1.0);
            if (Math.Abs(share - _ownShare) < 0.00005) return;
            _ownShare = share;
        }
        try
        {
            changed(share);
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, $"Coordinator {_setup.Id}: applying its share of the global REST limit failed: {ex.Message}", ex);
        }
    }

    private HeartbeatReply Reply(bool granted, List<int> shards, string? movedTo, TimeSpan? paceWait = null) => new(
        Term: _term,
        CoordinatorId: _setup.Id,
        LeaseGranted: granted,
        Shards: shards,
        TotalShards: _totalShards,
        MaxConcurrency: _maxConcurrency,
        Members: _members.GetAll(),
        MovedTo: movedTo,
        NextHeartbeatMs: paceWait is { } wait ? (int)Math.Ceiling(wait.TotalMilliseconds) : null,
        MinimumClusterSize: _setup.MinimumClusterSize);

    /// <summary>
    /// Members other workers know about count toward the majority until they are heard from or dropped.
    /// This keeps a coordinator that knows only part of the cluster from thinking it has a majority.
    /// </summary>
    private void MergeReportedMembers(List<SuccessionEntry> reported)
    {
        foreach (SuccessionEntry member in reported)
        {
            if (member is null || !ClusterId.IsValidId(member.ProcessId) || !ClusterId.IsValidUrl(member.Url)) continue;
            if (member.ProcessId == _setup.Id || IsDropped(member.ProcessId) || _members.Contains(member.ProcessId)) continue;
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
    /// Takes back the shards assigned to a worker above its own limit (<see cref="PeerNode.MaxShards"/>): a worker whose
    /// limit was lowered under the same ID, or one that runs more than its limit when it joins. Shards the worker doesn't
    /// report running go first, then the highest numbers. A released shard is unassigned, so the next tick gives it to a
    /// worker with room; it isn't started there until this worker reports it stopped (it is no longer in this worker's
    /// reply, so the worker stops it), or the hold on what it was granted has ended (see <see cref="DesiredFor"/>).
    /// </summary>
    private void ReleaseAboveLimit(PeerNode peer, int[] running)
    {
        if (peer.MaxShards is not { } limit) return;

        List<int> released = [];
        lock (peer.ShardsLock)
        {
            int excess = peer.AssignedShards.Count - limit;
            if (excess <= 0) return;

            foreach (int shardId in peer.AssignedShards.OrderBy(s => running.Contains(s)).ThenByDescending(s => s).Take(excess).ToArray())
            {
                peer.AssignedShards.Remove(shardId);
                released.Add(shardId);
            }
        }
        _logger.Log(LogLevel.Warning, $"Worker {peer.ProcessId} has a limit of {limit} shards but was assigned {limit + released.Count}: shards [{string.Join(", ", released.Order())}] are taken back and will be assigned elsewhere");
    }

    /// <summary>
    /// The shards a worker should run now: its assigned shards that no other worker holds. Another worker holds a shard
    /// it reports running, and one its latest reply let it run until <see cref="ClusterTimings.DropAfter"/> has passed
    /// since that reply, because it may have started it before its next heartbeat says so, and if it is cut off it stops
    /// it only a lease after its last heartbeat plus one check of its lease guard and the time stopping takes. A shard
    /// moving to this worker is held back until the previous worker reports it stopped and has been told to stop it,
    /// until that hold has ended, or until it is dropped.
    /// A shard not running here yet is also held back while another shard in its max_concurrency bucket started
    /// within <see cref="ClusterTimings.IdentifySpacing"/>, anywhere in the cluster.
    /// An earlier process with a worker's ID (this one's or another's) holds the shards it ran or was let run, until
    /// <see cref="ClusterTimings.DropAfter"/> has passed since its last grant or report, or it unregistered (see
    /// <see cref="PeerNode.ReplaceInstance"/>), also once the worker that replaced it left.
    /// While a startup wait started again runs (see <see cref="RestartStartupWait"/>), a worker gets only the shards it
    /// reports running.
    /// A worker running with a different shard count gets none, so it restarts with the right one.
    /// <paramref name="paceWait"/> is how long until the first shard held back only by that spacing may start, or null
    /// when none is, so the worker can ask again then rather than a whole heartbeat later.
    /// </summary>
    private List<int> DesiredFor(PeerNode peer, out TimeSpan? paceWait)
    {
        paceWait = null;
        if (peer.ReportedTotalShards != 0 && peer.ReportedTotalShards != _totalShards) return [];

        HashSet<int> heldElsewhere = [.. HeldForLeft()];
        foreach (PeerNode other in _peers.Values)
        {
            heldElsewhere.UnionWith(other.HeldByReplaced());
            if (ReferenceEquals(other, peer)) continue;
            heldElsewhere.UnionWith(other.RunningShards);
            heldElsewhere.UnionWith(other.GrantedWithin(_timings.DropAfter));
        }

        int[] running = peer.RunningShards;
        bool onlyRunning = _onlyRunning && !_graceOver;
        List<int> desired = [];
        foreach (int shardId in peer.GetShardsSnapshot().Order())
        {
            if (heldElsewhere.Contains(shardId)) continue;
            if (onlyRunning && !running.Contains(shardId)) continue;
            if (!running.Contains(shardId) && !TryPaceStart(shardId, out TimeSpan wait))
            {
                if (paceWait is null || wait < paceWait) paceWait = wait;
                continue;
            }
            desired.Add(shardId);
        }
        return desired;
    }

    /// <summary>
    /// True when a shard may start now: no other shard in its max_concurrency bucket was let start within
    /// <see cref="ClusterTimings.IdentifySpacing"/>. Records the start. When false, <paramref name="wait"/> is how long
    /// until it may.
    /// </summary>
    private bool TryPaceStart(int shardId, out TimeSpan wait)
    {
        wait = TimeSpan.Zero;
        if (_timings.IdentifySpacing <= TimeSpan.Zero) return true;

        int bucket = shardId % _maxConcurrency;
        long now = Stopwatch.GetTimestamp();
        if (_lastStart.TryGetValue(bucket, out long at))
        {
            TimeSpan since = Stopwatch.GetElapsedTime(at, now);
            if (since < _timings.IdentifySpacing)
            {
                wait = _timings.IdentifySpacing - since;
                return false;
            }
        }
        _lastStart[bucket] = now;
        return true;
    }

    /// <summary>A login permit given and not yet reported sent: whose it is, the bucket's earlier stamp, and when it was given.</summary>
    private readonly record struct PermitHold(string ProcessId, string Instance, int Shard, long Previous, long At);

    /// <summary>How many login permits this coordinator has given.</summary>
    internal int IdentifyPermitsGranted => Volatile.Read(ref _permitsGranted);

    /// <summary>
    /// A worker's ask for permission to send a fresh login (IDENTIFY) for a shard it runs. Discord allows one login per
    /// max_concurrency bucket every 5 seconds for the whole bot, so a permit is given only <see cref="ClusterTimings.IdentifySpacing"/>
    /// after the previous permit or reported login of that bucket, whichever worker it was. A permit reserves the bucket
    /// until the worker reports the login sent (<see cref="NoteIdentifySent"/>), or <see cref="ClusterTimings.IdentifyHold"/>
    /// has passed, or the holder is no longer a member, so a worker that died with a permit can't block the bucket. Asking
    /// again for the same shard, as a login that failed does, replaces its own permit and isn't spaced from it.
    /// Refused (status 409) for a worker that isn't a current member or runs another shard count or max_concurrency, and
    /// (403) for a shard the worker isn't granted in its latest granted reply (it can't log in a shard it doesn't run).
    /// A reply with <see cref="IdentifyPermitReply.Granted"/> false says how long to wait before asking again.
    /// </summary>
    internal (int Status, string? Error, IdentifyPermitReply? Reply) RequestIdentifyPermit(IdentifyPermitRequest ask)
    {
        lock (_lock)
        {
            if (!_active) return (503, "Not coordinating", null);
            if (!_peers.TryGetValue(ask.ProcessId, out PeerNode? peer) || peer.Instance is null || peer.Instance != ask.Instance)
                return (409, "Not a current member of the cluster", null);
            if (ask.TotalShards != _totalShards || ask.MaxConcurrency != _maxConcurrency)
                return (409, $"The cluster runs {_totalShards} shards with max_concurrency {_maxConcurrency}", null);
            if (!peer.GrantedWithin(_timings.Lease).Contains(ask.Shard))
                return (403, $"Shard {ask.Shard} is not granted to this worker", null);

            TimeSpan spacing = _timings.IdentifySpacing;
            if (spacing <= TimeSpan.Zero)
            {
                Interlocked.Increment(ref _permitsGranted);
                return (200, null, new IdentifyPermitReply(true));
            }

            int bucket = ask.Shard % _maxConcurrency;
            long now = Stopwatch.GetTimestamp();
            if (_permitHeld.TryGetValue(bucket, out PermitHold hold))
            {
                TimeSpan held = Stopwatch.GetElapsedTime(hold.At, now);
                bool own = hold.ProcessId == ask.ProcessId && hold.Instance == ask.Instance && hold.Shard == ask.Shard;
                bool holderLives = _peers.TryGetValue(hold.ProcessId, out PeerNode? holder) && holder.Instance == hold.Instance;
                if (own)
                {
                    // The earlier permit led to no login that was reported: the bucket goes back to what it was before it
                    _lastLogin[bucket] = hold.Previous;
                    _permitHeld.Remove(bucket);
                }
                else if (holderLives && held < _timings.IdentifyHold)
                {
                    TimeSpan poll = TimeSpan.FromTicks(Math.Clamp(spacing.Ticks / 10, TimeSpan.TicksPerMillisecond * 20, TimeSpan.TicksPerMillisecond * 500));
                    return (200, null, new IdentifyPermitReply(false, WaitMs(TimeSpan.FromTicks(Math.Min(poll.Ticks, (_timings.IdentifyHold - held).Ticks)))));
                }
                else
                {
                    _permitHeld.Remove(bucket);
                }
            }

            long previous = _lastLogin.GetValueOrDefault(bucket);
            if (previous != 0)
            {
                TimeSpan since = Stopwatch.GetElapsedTime(previous, now);
                if (since < spacing) return (200, null, new IdentifyPermitReply(false, WaitMs(spacing - since)));
            }

            _lastLogin[bucket] = now;
            if (_timings.IdentifyHold > TimeSpan.Zero)
                _permitHeld[bucket] = new PermitHold(ask.ProcessId, ask.Instance!, ask.Shard, previous, now);
            Interlocked.Increment(ref _permitsGranted);
            return (200, null, new IdentifyPermitReply(true));
        }
    }

    private static int WaitMs(TimeSpan wait) => (int)Math.Clamp(Math.Ceiling(wait.TotalMilliseconds), 1, int.MaxValue);

    /// <summary>
    /// A worker's report that it wrote the login of a shard just now: the bucket's next permit is
    /// <see cref="ClusterTimings.IdentifySpacing"/> from this report, and the reservation of the worker's permit ends.
    /// A report from a worker that isn't a current member is refused (409).
    /// </summary>
    internal (int Status, string? Error) NoteIdentifySent(IdentifySentRequest sent)
    {
        lock (_lock)
        {
            if (!_active) return (503, "Not coordinating");
            if (!_peers.TryGetValue(sent.ProcessId, out PeerNode? peer) || peer.Instance is null || peer.Instance != sent.Instance)
                return (409, "Not a current member of the cluster");
            if (_timings.IdentifySpacing <= TimeSpan.Zero) return (204, null);

            int bucket = sent.Shard % _maxConcurrency;
            long now = Stopwatch.GetTimestamp();
            // Never earlier than a stamp already there; a login really went out, whoever held the permit
            if (!_lastLogin.TryGetValue(bucket, out long at) || at < now) _lastLogin[bucket] = now;
            if (_permitHeld.TryGetValue(bucket, out PermitHold hold) && hold.ProcessId == sent.ProcessId && hold.Instance == sent.Instance && hold.Shard == sent.Shard)
                _permitHeld.Remove(bucket);
            return (204, null);
        }
    }

    private async Task HandleIdentifyPermitAsync(ClusterRequest request)
    {
        IdentifyPermitRequest ask = _server.ReadJson<IdentifyPermitRequest>(request);
        if (!ClusterId.IsValidId(ask.ProcessId) || !ClusterId.IsValidInstance(ask.Instance))
            throw new ClusterBadRequestException("process_id and instance are required");
        if (ask.Shard < 0 || ask.TotalShards <= 0 || ask.MaxConcurrency <= 0)
            throw new ClusterBadRequestException("shard, total_shards and max_concurrency are required");

        (int status, string? error, IdentifyPermitReply? reply) = RequestIdentifyPermit(ask);
        if (reply is null)
            await _server.RespondAsync(request, status, new HttpErrorResponse { error = error ?? "Refused" }).ConfigureAwait(false);
        else
            await _server.RespondAsync(request, 200, reply).ConfigureAwait(false);
    }

    private async Task HandleIdentifySentAsync(ClusterRequest request)
    {
        IdentifySentRequest sent = _server.ReadJson<IdentifySentRequest>(request);
        if (!ClusterId.IsValidId(sent.ProcessId) || !ClusterId.IsValidInstance(sent.Instance) || sent.Shard < 0)
            throw new ClusterBadRequestException("process_id, instance and shard are required");

        (int status, string? error) = NoteIdentifySent(sent);
        if (status == 204)
            await _server.RespondAsync(request, 204).ConfigureAwait(false);
        else
            await _server.RespondAsync(request, status, new HttpErrorResponse { error = error ?? "Refused" }).ConfigureAwait(false);
    }

    /// <summary>
    /// True when this coordinator has heard from more than half of the members within
    /// <see cref="ClusterTimings.QuorumWindow"/>. Shorter than the lease, so a coordinator cut off from the
    /// majority stops renewing leases soon enough for them all to end before a new coordinator's startup wait does.
    /// A worker counts as heard from at the time this coordinator issued the token its latest heartbeat echoed
    /// (<see cref="PeerNode.HeardWithin"/>), so a heartbeat held back on the way and delivered later doesn't count as
    /// recent, and a worker whose first heartbeat has just arrived doesn't count until it echoes a token.
    /// The majority is counted over the known members, or over <see cref="CoordinatorSetup.MinimumClusterSize"/> when
    /// that is larger, so a restarted original that knows only itself and a worker or two can't reach one.
    /// </summary>
    private bool HasQuorum() => HasQuorum(out _, out _);

    private bool HasQuorum(out int heardCount, out int size)
    {
        List<SuccessionEntry> members = _members.GetAll();
        size = Math.Max(members.Count, _setup.MinimumClusterSize);
        int heard = 0;
        foreach (SuccessionEntry member in members)
        {
            if (member.ProcessId == _setup.Id)
                heard++;
            else if (_peers.TryGetValue(member.ProcessId, out PeerNode? peer) && peer.HeardWithin(_timings.QuorumWindow))
                heard++;
            else if (member.IsOriginalCoordinator && _originalHeardAt != 0 && Stopwatch.GetElapsedTime(_originalHeardAt) < _timings.QuorumWindow)
                heard++;
        }
        heardCount = heard;
        return heard * 2 > size;
    }

    private async Task HandleUnregisterAsync(ClusterRequest request)
    {
        UnregisterRequest unregister = _server.ReadJson<UnregisterRequest>(request);
        if (!ClusterId.IsValidId(unregister.ProcessId)) throw new ClusterBadRequestException("process_id is required and must be plain text");
        if (!ClusterId.IsValidInstance(unregister.Instance) || unregister.Sequence <= 0) throw new ClusterBadRequestException("instance and sequence are required");

        bool stale = false;
        lock (_lock)
        {
            // The worker stops its shards before it unregisters, so they can move at once. Only the process this
            // coordinator last heard from can unregister, and only with a newer message than its last heartbeat:
            // an unregister held back on the way, or from a process that has since restarted, changes nothing, except that
            // the shards still held for that earlier process (it may run them until its hold ends) are free once it says
            // it left: a worker stops its shards before it unregisters. When the current process leaves, what is still
            // held for the processes it replaced stays held, as they may still run those shards.
            _peers.TryGetValue(unregister.ProcessId, out PeerNode? peer);
            if (peer?.Instance != unregister.Instance
                && (peer?.ReleaseReplaced(unregister.Instance, unregister.Sequence) == true | ReleaseLeftHold(unregister.ProcessId, unregister.Instance, unregister.Sequence)))
            {
                _logger.Log(LogLevel.Information, $"The previous process of worker {unregister.ProcessId} left; the shards held for it are free");
            }
            else if (peer is null)
            {
                // Not a worker here: nothing to remove
            }
            else if (peer.Instance != unregister.Instance || !IsNewer(peer, peer.ProcessId, unregister.Instance, unregister.Sequence))
            {
                stale = true;
            }
            else
            {
                _peers.Remove(unregister.ProcessId);
                KeepReplacedHolds(peer);
                Forget(peer, forGood: true);
                _members.Remove(unregister.ProcessId);
                MarkDropped(unregister.ProcessId);
                _logger.Log(LogLevel.Information, $"Worker {unregister.ProcessId} left; its shards [{string.Join(", ", peer.GetShardsSnapshot())}] will be reassigned");
            }
        }

        if (stale)
            await _server.RespondAsync(request, 409, new HttpErrorResponse { error = "Stale unregister" }).ConfigureAwait(false);
        else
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
                // A shard Discord closed for good (a bad token, wrong shard count or intents) stays with its worker, which
                // still reports it so it isn't started elsewhere, but it isn't healthy
                HealthyShards: alive.SelectMany(p => p.RunningShards.Where(s => !HasFailed(p, s))).Distinct().Count(),
                TotalGuilds: alive.Sum(p => p.LatestMetrics?.Shards.Sum(s => s.GuildCount) ?? 0),
                Nodes: _peers.Values.Select(p => p.ToState(_timings.DropAfter)).ToList(),
                CoordinatorId: _setup.Id,
                Term: _term,
                Timestamp: ClusterAuth.NowMs());
        }

        await _server.RespondAsync(request, 200, state).ConfigureAwait(false);
    }

    /// <summary>True when the worker's latest metrics say the shard has failed and won't reconnect.</summary>
    private static bool HasFailed(PeerNode peer, int shardId)
        => peer.LatestMetrics?.Shards.Exists(m => m.Id == shardId && m.Status == nameof(ShardStatus.Failed)) == true;

    /// <summary>
    /// The original coordinator receives the cluster's state from a temporary coordinator and takes over.
    /// The temporary coordinator held the majority, so its view is the cluster's current one, and the original adopts it:
    /// each worker's shards, reports and grants are taken from the handoff, unless the original already applied a newer
    /// heartbeat from that worker itself: one with a higher sequence from the same process, or, when the processes
    /// differ, one heard more recently; the process the handoff's state replaces is then refused from now on, and the
    /// shards it may still run stay held for it until <see cref="ClusterTimings.DropAfter"/> after its last grant or
    /// report. Shards the handoff holds for earlier processes of a worker (ones the temporary coordinator saw replaced,
    /// <see cref="PeerNodeState.Replaced"/>, and those of workers that left, <see cref="CoordinatorHandoffData.Held"/>)
    /// stay held here too, for the time they had left there and at most DropAfter, whichever state wins, unless that
    /// process unregisters; their other messages are refused from now on, as here after a new process took a worker's ID.
    /// Shard IDs outside this coordinator's shard count are left out of the adopted state.
    /// A handoff that isn't newer than one already taken from the same temporary coordinator is refused with 409.
    /// A worker the handoff no longer lists was removed there, by a majority; if the original hasn't heard from it
    /// within a lease either, it is removed here too, and joins again with what it runs on
    /// its next heartbeat, so its old reports can't stop shards that now run elsewhere. A shard still listed for two
    /// workers stays with the one that runs it, otherwise with the handoff's. Healthy shards keep running throughout.
    /// It then waits the startup time again before assigning shards that no worker is assigned, because a lease it
    /// can't see may still be running. Shards the adopted state assigns to a worker are granted to it on its next
    /// heartbeat, as usual: held back while another worker reports running them or holds a grant the handoff lists.
    /// </summary>
    private async Task HandleHandoffAsync(ClusterRequest request)
    {
        CoordinatorHandoffData handoff = _server.ReadJson<CoordinatorHandoffData>(request);
        if (handoff.Members is null || handoff.Peers is null || handoff.TotalShards <= 0 || !ClusterId.IsValidId(handoff.FromCoordinatorId))
            throw new ClusterBadRequestException("members, peers, total_shards and from_coordinator_id are required");
        if (!ClusterId.IsValidInstance(handoff.FromInstance) || handoff.Sequence <= 0)
            throw new ClusterBadRequestException("from_instance and sequence are required");

        CoordinatorHandoffReply? reply;
        lock (_lock)
        {
            reply = TakeHandoffLocked(handoff, handoff.FromInstance);
        }

        if (reply is null)
            await _server.RespondAsync(request, 409, new HttpErrorResponse { error = "Stale handoff" }).ConfigureAwait(false);
        else
            await _server.RespondAsync(request, 200, reply).ConfigureAwait(false);
    }

    private CoordinatorHandoffReply? TakeHandoffLocked(CoordinatorHandoffData handoff, string fromInstance)
    {
        long now = Stopwatch.GetTimestamp();
        if (_handoffs.TryGetValue(fromInstance, out Floor last) && now < last.ExpiresAt && handoff.Sequence <= last.Sequence)
            return null;
        if (_handoffs.Count >= MaxFloors)
        {
            foreach ((string key, Floor old) in _handoffs.ToArray())
                if (now >= old.ExpiresAt) _handoffs.Remove(key);
            if (_handoffs.Count >= MaxFloors) _handoffs.Remove(_handoffs.MinBy(f => f.Value.ExpiresAt).Key);
        }
        _handoffs[fromInstance] = new Floor(handoff.Sequence, now + (long)(FloorKeep.TotalSeconds * Stopwatch.Frequency));

        // Workers that come from that coordinator, up to this term, bring nothing this state doesn't already hold
        if (!_handedOverFrom.ContainsKey(handoff.FromCoordinatorId) && _handedOverFrom.Count >= MaxFloors)
            _handedOverFrom.Remove(_handedOverFrom.MinBy(h => h.Value).Key);
        _handedOverFrom[handoff.FromCoordinatorId] = Math.Max(_handedOverFrom.GetValueOrDefault(handoff.FromCoordinatorId), handoff.Term);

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

        HashSet<string> listed = new(StringComparer.Ordinal);
        foreach (SuccessionEntry member in handoff.Members)
            if (member is not null && ClusterId.IsValidId(member.ProcessId)) listed.Add(member.ProcessId);

        HashSet<string> adopted = new(StringComparer.Ordinal);
        foreach (PeerNodeState state in handoff.Peers)
        {
            if (state is null || !ClusterId.IsValidId(state.ProcessId) || !ClusterId.IsValidUrl(state.Url) || state.ProcessId == _setup.Id) continue;
            listed.Add(state.ProcessId);
            if (!HandoffStateIsNewer(state))
            {
                // What this coordinator heard itself wins, but processes the temporary coordinator saw replaced may still
                // run shards until their hold ends: keep holding those, and refuse their messages
                if (_peers.TryGetValue(state.ProcessId, out PeerNode? kept))
                {
                    kept.AdoptReplaced(state.Replaced, _timings.DropAfter, _totalShards);
                    FloorReplaced(kept, state.Replaced);
                }
                else
                {
                    // A worker this coordinator removed itself: what the handoff holds for its earlier processes stays held
                    KeepHolds(state.ProcessId, state.Replaced, _timings.DropAfter);
                    FloorReplaced(state.ProcessId, null, state.Replaced);
                }
                continue;
            }
            PeerNode adoptedPeer = PeerNode.FromState(state, _timings.DropAfter, _totalShards);
            FloorReplaced(adoptedPeer, state.Replaced);
            if (_peers.TryGetValue(state.ProcessId, out PeerNode? replaced))
            {
                // Another process with this ID than the one heard here: refuse the replaced one's messages from now on,
                // as a heartbeat from a new process does, and hold what it may still run until its hold has ended
                if (replaced.Instance is { } old && ClusterId.IsValidInstance(state.Instance) && old != state.Instance)
                    SetFloor(replaced.ProcessId, old, long.MaxValue);
                adoptedPeer.InheritReplaced(replaced, _timings.DropAfter);
            }
            _peers[state.ProcessId] = adoptedPeer;
            adopted.Add(state.ProcessId);
            _members.AddWorker(state.ProcessId, state.Url);
            _memberSince.Remove(state.ProcessId);
            _dropped.Remove(state.ProcessId);
        }

        // Holds for earlier processes of workers that left while the temporary coordinator ran
        KeepHolds(null, handoff.Held, _timings.DropAfter);
        if (handoff.Held is not null)
        {
            foreach (ReplacedProcessState held in handoff.Held)
            {
                if (held is not null && ClusterId.IsValidId(held.ProcessId))
                    FloorReplaced(held.ProcessId, _peers.GetValueOrDefault(held.ProcessId)?.Instance, [held]);
            }
        }

        foreach (PeerNode own in _peers.Values.ToArray())
        {
            if (listed.Contains(own.ProcessId) || own.SinceHeartbeat < _timings.Lease) continue;
            _peers.Remove(own.ProcessId);
            KeepReplacedHolds(own);
            Forget(own, forGood: false);
            _members.Remove(own.ProcessId);
            _memberSince.Remove(own.ProcessId);
            MarkDropped(own.ProcessId);
            _logger.Log(LogLevel.Information, $"Worker {own.ProcessId} was removed while {handoff.FromCoordinatorId} coordinated; removed here too");
        }
        KeepOneOwnerPerShard(adopted);

        foreach (SuccessionEntry member in handoff.Members)
        {
            if (member is null || !ClusterId.IsValidId(member.ProcessId) || !ClusterId.IsValidUrl(member.Url)) continue;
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
        _logger.Log(LogLevel.Information, $"Took back the coordinator role from {handoff.FromCoordinatorId}: {_peers.Count} workers, term {_term}");
        return new CoordinatorHandoffReply(true, _term);
    }

    /// <summary>
    /// Refuses from now on the messages of the earlier processes a handoff says this worker's ID replaced, as a heartbeat
    /// from a new process does here. The process the peer now is is never refused.
    /// </summary>
    private void FloorReplaced(PeerNode peer, List<ReplacedProcessState>? replaced) => FloorReplaced(peer.ProcessId, peer.Instance, replaced);

    private void FloorReplaced(string processId, string? currentInstance, List<ReplacedProcessState>? replaced)
    {
        if (replaced is null) return;
        foreach (ReplacedProcessState old in replaced)
        {
            if (old is not null && ClusterId.IsValidInstance(old.Instance) && old.Instance != currentInstance)
                SetFloor(processId, old.Instance, long.MaxValue);
        }
    }

    /// <summary>
    /// True when a worker's state in a handoff is newer than what this coordinator applied itself. From the same worker
    /// process the sequence decides; a process this coordinator saw replaced or unregistered never wins; otherwise the
    /// more recently heard state wins.
    /// </summary>
    private bool HandoffStateIsNewer(PeerNodeState state)
    {
        _peers.TryGetValue(state.ProcessId, out PeerNode? own);
        if (ClusterId.IsValidInstance(state.Instance))
        {
            if (!IsNewer(own, state.ProcessId, state.Instance, state.Sequence, state.StartedAt, out _)) return false;
            if (own?.Instance == state.Instance) return true;
        }
        return own is null || own.SinceHeartbeat.TotalMilliseconds > state.MillisSinceHeartbeat;
    }

    /// <summary>
    /// After a handoff a shard can be assigned to two workers: one from this coordinator's older view, one from the
    /// handoff. It stays with the worker that reports running it (the most recently heard, if more than one does),
    /// otherwise with the worker whose state came from the handoff, otherwise with the most recently heard.
    /// </summary>
    private void KeepOneOwnerPerShard(HashSet<string> adopted)
    {
        Dictionary<int, List<PeerNode>> owners = [];
        foreach (PeerNode peer in _peers.Values)
        {
            foreach (int shardId in peer.GetShardsSnapshot())
            {
                if (!owners.TryGetValue(shardId, out List<PeerNode>? list)) owners[shardId] = list = [];
                list.Add(peer);
            }
        }

        foreach ((int shardId, List<PeerNode> claimants) in owners)
        {
            if (claimants.Count < 2) continue;
            PeerNode keep = claimants.Where(p => p.RunningShards.Contains(shardId)).MinBy(p => p.SinceHeartbeat)
                ?? claimants.Where(p => adopted.Contains(p.ProcessId)).MinBy(p => p.SinceHeartbeat)
                ?? claimants.MinBy(p => p.SinceHeartbeat)
                ?? claimants[0];
            foreach (PeerNode other in claimants.Where(p => !ReferenceEquals(p, keep)))
            {
                lock (other.ShardsLock) other.AssignedShards.Remove(shardId);
            }
        }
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
                    UpdateOwnGlobalShare();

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
            if (HasQuorum(out int heard, out int size))
            {
                NoteQuorum(true);
                _reportedBelowMinimum = false;
                DropSilentMembers();
            }
            else
            {
                WarnNoMajority(heard, size);
                if (size > _members.Count && !_reportedBelowMinimum)
                {
                    _reportedBelowMinimum = true;
                    _logger.Log(LogLevel.Warning, $"Coordinator {_setup.Id} has heard from {heard} of {_members.Count} known members, and the minimum cluster size is {size}, so it needs more than {size / 2}: no lease is renewed and no shard runs until enough members report. Check that the minimum cluster size isn't larger than the machines the cluster has.");
                }
                else if (!_setup.IsOriginal && Stopwatch.GetElapsedTime(_lastQuorum) >= _timings.StartupGrace)
                {
                    _active = false;
                    _logger.Log(LogLevel.Warning, $"Temporary coordinator {_setup.Id} stepped down: it hasn't heard from more than half of the members in {_timings.StartupGrace.TotalSeconds:F0}s");
                    return;
                }
            }

            if (!_graceOver && Stopwatch.GetElapsedTime(_startedAt) >= _timings.StartupGrace)
            {
                _graceOver = true;
                _onlyRunning = false;
                _logger.Log(LogLevel.Information, $"Coordinator {_setup.Id}: startup wait over, assigning shards no worker reported");
            }

            if (!_graceOver || !HasQuorum()) return;

            PeerNode[] alive = _peers.Values.Where(p => p.SinceHeartbeat < _timings.Lease).OrderBy(p => _members.GetPosition(p.ProcessId)).ToArray();
            if (alive.Length == 0) return;

            AssignUnassignedShards(alive);

            if (Stopwatch.GetElapsedTime(_lastBalance) >= _timings.BalanceInterval)
            {
                _lastBalance = Stopwatch.GetTimestamp();
                foreach (ShardMigrationRequest move in LoadBalancer.FindMoves(alive, _totalShards, _timings.BalanceCooldown, MovedWithin))
                    ApplyMove(move);
            }
        }
    }

    /// <summary>True when the load balancer moved the shard within <paramref name="period"/>.</summary>
    private bool MovedWithin(int shardId, TimeSpan period)
        => _lastMoved.TryGetValue(shardId, out long at) && Stopwatch.GetElapsedTime(at) < period;

    /// <summary>How often <see cref="WarnNoMajority"/> speaks at most.</summary>
    private static readonly TimeSpan NoMajorityWarningEvery = TimeSpan.FromMinutes(1);

    /// <summary>Added to the refusal of a process that shares its worker ID with another: machines with the same name and port get the same default ID.</summary>
    private const string SharedIdHint = ". Machines with the same name and listen port get the same default ID: set WorkerId by hand"; // kept short: the caller cuts the reason at ShardHttpClient.MaxDetailLength

    /// <summary>The most member IDs <see cref="WarnNoMajority"/> names; the rest are counted.</summary>
    private const int MaxNamedMembers = 10;

    private long _lastNoMajorityWarning; // Stopwatch timestamp of the last one; 0 before any

    /// <summary>
    /// Members that were not heard from within <see cref="ClusterTimings.QuorumWindow"/> although this coordinator has known
    /// them for at least that long (a worker that has just joined hasn't had time to echo yet). Call with <see cref="_lock"/> held.
    /// </summary>
    private List<string> SilentMembers()
    {
        List<string> silent = [];
        foreach (SuccessionEntry member in _members.GetAll())
        {
            if (member.ProcessId == _setup.Id) continue;
            if (_peers.TryGetValue(member.ProcessId, out PeerNode? peer))
            {
                if (!peer.HeardWithin(_timings.QuorumWindow) && peer.SinceFirstHeard >= _timings.QuorumWindow) silent.Add(member.ProcessId);
                continue;
            }
            if (member.IsOriginalCoordinator && _originalHeardAt != 0 && Stopwatch.GetElapsedTime(_originalHeardAt) < _timings.QuorumWindow) continue;
            if (!_memberSince.TryGetValue(member.ProcessId, out long since) || Stopwatch.GetElapsedTime(since) >= _timings.QuorumWindow) silent.Add(member.ProcessId);
        }
        return silent;
    }

    /// <summary>
    /// Says why no lease is renewed when this coordinator has no majority and silent members are the reason: which members
    /// it has not heard from, and that it removes silent members only while it has a majority, so a worker that came back
    /// under another ID is still counted under the old one. At most once a minute, so a cluster stuck this way writes one
    /// line a minute. True when it wrote the line. Call with <see cref="_lock"/> held.
    /// </summary>
    private bool WarnNoMajority(int heard, int size)
    {
        long now = Stopwatch.GetTimestamp();
        if (_lastNoMajorityWarning != 0 && Stopwatch.GetElapsedTime(_lastNoMajorityWarning, now) < NoMajorityWarningEvery) return false;
        List<string> silent = SilentMembers();
        if (silent.Count == 0) return false;

        _lastNoMajorityWarning = now;
        string names = string.Join(", ", silent.Take(MaxNamedMembers)) + (silent.Count > MaxNamedMembers ? $" and {silent.Count - MaxNamedMembers} more" : string.Empty);
        _logger.Log(LogLevel.Warning, $"Coordinator {_setup.Id} has heard from {heard} of {size} members and needs more than {size / 2}, so no lease is renewed and no shard runs. Not heard from in the last {_timings.QuorumWindow.TotalSeconds:F0}s: {names}. Silent members are removed only while a majority is heard from. A worker that restarts under a new worker ID joins as a new member and its old ID stays on the list, so a worker ID must be the same on every start of the same worker.");
        return true;
    }

    private readonly Dictionary<(string ProcessId, string Instance), long> _olderLogged = []; // refused for an earlier start time -> when logged

    /// <summary>
    /// Logs, at most once a minute for each process, that a process of this worker ID that started before the live one was
    /// refused. Call with <see cref="_lock"/> held.
    /// </summary>
    private void NoteOlderProcess(string processId, string instance)
    {
        long now = Stopwatch.GetTimestamp();
        if (_olderLogged.TryGetValue((processId, instance), out long at) && Stopwatch.GetElapsedTime(at, now) < NoMajorityWarningEvery) return;
        if (_olderLogged.Count >= MaxFloors && !_olderLogged.ContainsKey((processId, instance)))
        {
            foreach (((string, string) key, long old) in _olderLogged.ToArray())
                if (Stopwatch.GetElapsedTime(old, now) >= NoMajorityWarningEvery) _olderLogged.Remove(key);
            if (_olderLogged.Count >= MaxFloors) _olderLogged.Remove(_olderLogged.MinBy(l => l.Value).Key);
        }
        _olderLogged[(processId, instance)] = now;
        _logger.Log(LogLevel.Warning, $"Worker {processId}: a process that started before the live process with this ID was refused (its start time is not later than the live one's, and it stays refused while the live process stays in the cluster; if its clock was behind when it started, it takes the ID once the live one is dropped or unregisters). Check the machines' clocks and that no two processes share this worker ID.");
    }

    /// <summary>
    /// A worker that heartbeats from an address another member ID is listed at is the address's new owner: only one process
    /// can listen on it, so the ID listed there is of a process that is gone, which is how a worker that restarted under a new ID
    /// looks. That entry is removed here, with no majority needed. The member count is unchanged only when the sender is new
    /// (one in, one out); a sender that already was a member (its first heartbeat came while the old entry was still inside
    /// <see cref="ClusterTimings.DropAfter"/>, which is how a restart looks) makes the count fall by one with each entry removed,
    /// so a coordinator without a majority can lower its own member count this way. That is accepted: the entry was silent
    /// for <see cref="ClusterTimings.DropAfter"/>, so it holds no lease, and only one process can answer at an address, so a
    /// live process there means the one listed is gone. A worker heard from directly
    /// is removed once it has been silent for <see cref="ClusterTimings.DropAfter"/> (long enough for its lease to have ended
    /// and its shards to have stopped, as when a silent worker is dropped), and its earlier holds stay held; a member only
    /// heard of through others' lists, which holds no shard here, is removed at once. Call with <see cref="_lock"/> held.
    /// </summary>
    private void DropMembersAtAddress(string processId, string url)
    {
        foreach (PeerNode other in _peers.Values.Where(p => p.ProcessId != processId && p.SinceHeartbeat >= _timings.DropAfter
                     && string.Equals(ShardUrl.Normalize(p.Url), url, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _peers.Remove(other.ProcessId);
            KeepReplacedHolds(other);
            Forget(other, forGood: false);
            _members.Remove(other.ProcessId);
            _memberSince.Remove(other.ProcessId);
            MarkDropped(other.ProcessId);
            _logger.Log(LogLevel.Warning, $"Worker {other.ProcessId} silent for {other.SinceHeartbeat.TotalSeconds:F0}s and worker {processId} now answers at its address {url}, so it is removed; its shards [{string.Join(", ", other.GetShardsSnapshot())}] will be reassigned");
        }

        foreach (SuccessionEntry member in _members.GetAll().ToArray())
        {
            if (member.ProcessId == processId || member.ProcessId == _setup.Id || member.IsOriginalCoordinator || _peers.ContainsKey(member.ProcessId)) continue;
            if (!string.Equals(ShardUrl.Normalize(member.Url), url, StringComparison.OrdinalIgnoreCase)) continue;
            _members.Remove(member.ProcessId);
            _memberSince.Remove(member.ProcessId);
            MarkDropped(member.ProcessId);
            _logger.Log(LogLevel.Warning, $"Member {member.ProcessId} was listed at {url}, where worker {processId} now answers, so it is removed from the cluster");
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
            KeepReplacedHolds(peer);
            Forget(peer, forGood: false);
            _members.Remove(peer.ProcessId);
            MarkDropped(peer.ProcessId);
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
            MarkDropped(id);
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

        // Give a worker that joined during the startup wait its share, once, as one joining later gets it when it joins.
        // Only once: a worker the load balancer took a shard from keeps fewer than its share, and evening it out again on
        // every tick would undo that move at once. Every worker is passed, not only the ones heard from lately: a quiet
        // worker's shards are still its own, and a shard taken from it waits until it reports the shard stopped or is removed.
        if (_toLevel.Count == 0) return;
        PeerNode[] everyone = _peers.Values.ToArray();
        foreach (PeerNode peer in alive.Where(p => _toLevel.Contains(p.ProcessId)))
        {
            foreach (ShardMigrationRequest move in ShardAssigner.AssignNewWorker(everyone, peer, _totalShards))
                _logger.Log(LogLevel.Information, $"Moving shard {move.ShardId} from {move.FromNode} to {move.ToNode}: {move.Reason}");
        }
        _toLevel.Clear();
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
        _lastMoved[move.ShardId] = Stopwatch.GetTimestamp(); // keys are shard IDs, so this stays as small as the shard count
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
                Peers: _peers.Values.Select(p => p.ToState(_timings.DropAfter)).ToList(),
                FromInstance: _instance,
                Sequence: ++_handoffSequence,
                Held: LeftHoldStates());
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

    /// <summary>
    /// Stops a temporary coordinator from coordinating, without pointing workers anywhere: the worker hosting it now
    /// follows a coordinator with a higher term, so it must no longer count that worker as a member it hears from.
    /// </summary>
    public void StepDown(string reason)
    {
        lock (_lock)
        {
            if (!_active || _setup.IsOriginal) return;
            _active = false;
            _logger.Log(LogLevel.Warning, $"Temporary coordinator {_setup.Id} (term {_term}) stepped down: {reason}");
        }
    }

    private void Retire()
    {
        _retired = true;
        UnmapRoutes();
        _logger.Log(LogLevel.Information, $"Coordinator {_setup.Id} retired");
    }

    private void UnmapRoutes()
    {
        _server.Unmap("POST", "/heartbeat");
        _server.Unmap("POST", "/unregister");
        _server.Unmap("POST", "/identify/permit");
        _server.Unmap("POST", "/identify/sent");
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

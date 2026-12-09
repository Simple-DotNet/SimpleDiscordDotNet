using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using SimpleDiscordNet.Context;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Serialization;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Messaging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Models.Requests;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Primitives;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Statistics;

namespace SimpleDiscordNet;

/// <summary>
/// Entry point for creating and running a Discord bot. Use <see cref="Builder"/> to configure.
/// </summary>
public sealed partial class DiscordBot : IDiscordBot
{
    private readonly DiscordIntents _intents;
    private readonly JsonSerializerOptions _json;
    private readonly NativeLogger _logger;
    private RestClient _rest; // replaced only by UseRestForTests
    private readonly HttpClient _http; // The REST client's connection pool; RestClient doesn't own it, the bot does
    private readonly GatewayClient? _gateway; // For non-sharded mode
    private readonly TimeProvider _time;
    private readonly Shard? _singleShard; // Status and rates of the non-sharded gateway, shown as shard 0 of 1
    private readonly ShardManager? _shardManager; // For SingleProcess sharding; never replaced, so one read is enough
    private readonly ShardCoordinator? _coordinator; // For Distributed coordinator
    private readonly DistributedWorker? _worker; // For Distributed worker
    private readonly ShardManager? _workerShards; // The shards a distributed worker runs
    private readonly CommandPermissionService _permissionService;
    private readonly SlashCommandService _slashCommands;
    private readonly ComponentService _components;
    private readonly AutocompleteService _autocomplete;
    private readonly RuntimeCommands _runtimeCommands = new();
    private readonly GuildCommandRegistry _commandRegistry;
    private Task? _commandLoop;
    private ApplicationCommandDefinition[]? _definitionsForGuild; // the attribute commands registered per server, as server commands; reset when more are registered
    private ApplicationCommandDefinition[]? _globalDefinitions;    // the attribute commands registered globally; reset with the above
    private CommandRegistration _registration;                     // builder.WithCommandRegistration
    private readonly SemaphoreSlim _globalGate = new(1, 1);
    private byte[]? _globalHash; // SHA-256 of the global list last sent, as the per-server lists are compared
    private bool _globalSent;
    private readonly NamedIdLists _serverLists;
    private readonly NamedIdLists _userLists = new();
    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// The bot's stop token, for work that reads it late (after a yield or an await), when the stop may have disposed
    /// the source already: a stopped bot gives a cancelled token, so that work ends as cancelled instead of throwing
    /// ObjectDisposedException and logging an error.
    /// </summary>
    internal CancellationToken StopToken
    {
        get
        {
            try
            {
                return _cts.Token;
            }
            catch (ObjectDisposedException)
            {
                return new CancellationToken(true);
            }
        }
    }
    private readonly EntityCache _cache = new();

    /// <summary>A channel from this bot's own cache (not the process-wide DiscordContext, which may be another bot's).</summary>
    internal DiscordChannel? CachedChannel(ulong channelId) => _cache.TryGetChannel(channelId, out DiscordChannel channel) ? channel : null;

    /// <summary>
    /// This bot's operations for entity helpers. The entities it caches, fetches or raises in events are bound to
    /// these, so their helpers (guild.BanAsync, channel.DeleteAsync, ...) act through this bot.
    /// </summary>
    internal DiscordContextOperations ContextOperations { get; }

    /// <summary>
    /// Logs one warning when a custom address is plain http:// or ws://, not on this machine, and this library's
    /// encryption is off: every call and the gateway login then carry the bot token in the clear.
    /// </summary>
    private static void WarnIfPlain(DiscordAddresses addresses, NativeLogger logger)
    {
        IReadOnlyList<string> plain = addresses.PlainRemoteAddresses();
        if (plain.Count == 0) return;
        logger.Log(LogLevel.Warning, $"The bot token will be sent unencrypted to {string.Join(" and ", plain)}: it is a plain http:// or ws:// address " +
            "on another machine. Use https:// and wss://, or WithEncryptedPlainConnections() with a host (ServerHosting).");
    }

    private readonly SessionStartTracker _sessionStarts = new();
    private readonly bool _allShards; // WithShards: this process runs every shard
    private int _runningTotal; // The shard count the shards run with, in WithShards mode
    private readonly SemaphoreSlim _reshardLock = new(1, 1);
    private readonly bool _rawMode; // WithRawMode: interactions and connection events only, no other typed events, no cache

    /// <summary>
    /// The most raw events that wait for RawEventReceived and [OnRawEvent] handlers. Past this, new events are dropped
    /// rather than waited for, because the writer is the connection's receive loop: waiting would stop heartbeats
    /// and drop the connection. At a few thousand events a second this is well over ten seconds of backlog.
    /// The queue is bounded by count, not by size: each waiting event holds a copy of its payload, so a handler that
    /// stalls can make the process hold up to this many events times the size of an event (a message is a few KB, a
    /// large server's GUILD_CREATE can be megabytes) before events are dropped.
    /// </summary>
    internal const int RawEventQueueCapacity = 100_000;
    private readonly System.Threading.Channels.Channel<RawGatewayEvent> _rawEvents =
        System.Threading.Channels.Channel.CreateBounded<RawGatewayEvent>(new System.Threading.Channels.BoundedChannelOptions(RawEventQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait, // TryWrite then refuses when full, and the event is counted as dropped
        });
    private long _rawEventsDropped;
    private int _rawQueueFull; // 1 while the queue is full: the warning is logged once per full spell
    private Task? _rawEventPump;
    private readonly StatisticsCollector _stats;
    private readonly MessageQueues _messageQueues;
    private readonly ServerIndex _serverIndex = new();
    private Task? _statsLoop;

    private volatile DiscordUser? _botUser; // Bot's own user object

    private readonly bool _preloadGuilds;
    private readonly bool _preloadChannels;
    private readonly bool _preloadMembers;
    private readonly bool _autoLoadFullGuildData;


    private readonly List<IGeneratedManifest> _generatedManifests = [];
    // Attribute code can be added and removed while running (an app loading plugins), so the manifests are guarded
    private readonly Lock _manifestGate = new();
    private readonly Dictionary<IGeneratedManifestProvider, IGeneratedManifest> _providerManifests = new(ReferenceEqualityComparer.Instance);
    private Action<IGeneratedManifestProvider>? _onProviderAdded;
    private System.Reflection.Assembly[] _ownerAssemblies = [];
    private OwnerEventHandler[] _ownerRaw = [];
    private readonly Lock _ownerGate = new();
    // The owner-only handlers attached to this bot, each with what takes it off again; guarded by _ownerGate
    private readonly Dictionary<OwnerEventHandler, Action> _ownerAttached = new(ReferenceEqualityComparer.Instance);
    private Action<OwnerEventHandler>? _onOwnerHandlerAdded;
    // This bot's own instances of handler classes, built with this bot and its services (WithServices)
    private readonly HandlerScope _handlers;
    private ulong _homeServer; // ForServer: the one server this bot is for, or 0
    private int _homeLogins;   // fresh logins (READY) seen by a bot for one server

    private readonly ShardMode _shardMode;
    private readonly int? _shardId;
    private readonly int? _totalShards;

    private int _started;      // 1 from StartAsync until it fails; a failed start sets it back so it can be tried again
    private int _loopsStarted; // the background loops start once, on the first StartAsync
    private int _workerPreloadStarted; // a worker's cache preload starts once, when its first shard is wired
    private bool _gatewayConnected; // the single gateway connected (a retried start doesn't connect it twice)
    private bool _hostingStarted;
    private int _knownTotalShards; // the shard count of the shards created here (a distributed worker's), 0 until one is
    private volatile int _disposedState; // 1 once StopAsync or DisposeAsync has begun; they share one shutdown

    // Starting and stopping meet here: a start registers under it, and stopping (which sets _disposedState under it)
    // cancels that start and waits for it to end before it closes anything, so nothing a start opens outlives the stop
    private readonly Lock _lifecycle = new();
    private CancellationTokenSource? _startCancel; // the running StartAsync's token, under _lifecycle
    private Task? _startRun;                       // ends when the running StartAsync does, under _lifecycle
    private Task? _startOutcome;                   // as _startRun, and fails when that start fails: what a call made meanwhile waits for

    // Track pending member chunk requests to know when the guild is fully loaded
    // Servers whose member chunks are awaited, with the number of the request that asked for them
    private readonly ConcurrentDictionary<ulong, int> _pendingMemberChunks = new();
    private int _memberChunkRequests;

    // Track in-flight fire-and-forget tasks for graceful shutdown. Each task removes itself when it finishes.
    private readonly ConcurrentDictionary<Task, byte> _fireAndForgetTasks = new();

    // Stored delegate to unsubscribe from logger in DisposeAsync
    private readonly EventHandler<LogMessage> _onLoggerLogged;

    private DiscordBot(
        string token,
        DiscordIntents intents,
        JsonSerializerOptions json,
        NativeLogger logger,
        TimeProvider? timeProvider,
        bool preloadGuilds,
        bool preloadChannels,
        bool preloadMembers,
        bool autoLoadFullGuildData,
        ShardMode shardMode,
        int? shardId,
        int? totalShards,
        string? coordinatorUrl,
        string? workerListenUrl,
        string? workerId,
        SynchronizationContext? synchronizationContext,
        bool enableGatewayDebug,
        DiscordAddresses addresses,
        bool allShards = false,
        bool rawMode = false,
        HeavyServerSettings? heavyServers = null,
        MessageQueueSettings? messageQueueDefaults = null,
        ServerHostingOptions? serverHosting = null,
        IServiceProvider? services = null,
        int minimumClusterSize = 0,
        int? workerMaxShards = null)
    {
        _handlers = new HandlerScope(new HandlerServices(services, this));
        _rawMode = rawMode;
        _cache.Disabled = rawMode;
        _allShards = allShards && shardMode == ShardMode.SingleProcess;
        // Kept encrypted in memory from here on; see ProtectedToken
        ProtectedToken protectedToken = new(token);
        _intents = intents;
        _json = json;
        _logger = logger;
        _preloadGuilds = preloadGuilds;
        _preloadChannels = preloadChannels;
        _preloadMembers = preloadMembers;
        _autoLoadFullGuildData = autoLoadFullGuildData;
        _shardMode = shardMode;
        _shardId = shardId;
        _totalShards = totalShards;

        Action<string>? gatewayDebugLog = enableGatewayDebug ? message => logger.Log(LogLevel.Debug, message) : null;

        HttpClient httpClient = new(HostEncryptionClient.Handler(addresses.Encryption, HostCertificateTrust.Handler(addresses.Trust, () => new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
            EnableMultipleHttp2Connections = true,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            UseProxy = addresses.UseProxy,
            // Discord's API doesn't redirect; a redirect from another server isn't followed (the same as the trusted handler)
            AllowAutoRedirect = false
        })))
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _http = httpClient;
        // If anything below throws, nothing else will dispose what this constructor made: the rate limiter's
        // timers would keep running and the connection pool would stay open
        bool constructed = false;
        using FailureCleanup undoOnFailure = new(() =>
        {
            if (constructed) return;
            DisposeQuietly(_singleShard);
            DisposeQuietly(_gateway);
            DisposeQuietly(_shardManager);
            DisposeQuietly(_workerShards);
            DisposeQuietly(_coordinator);
            DisposeQuietly(_worker);
            DisposeQuietly(_rest);
            DisposeQuietly(RateLimitMonitor as IDisposable);
            DisposeQuietly(_http);
        });

        _time = timeProvider ?? TimeProvider.System;
        RateLimiter rateLimiter = new(_time);
        RateLimitMonitor = rateLimiter;
        _rest = new RestClient(httpClient, protectedToken, json, logger, rateLimiter, addresses.Rest);

        // The entities this bot caches or fetches act through this bot, whichever bot DiscordContext holds
        ContextOperations = new DiscordContextOperations(this, _cache);
        _cache.Operations = ContextOperations;
        _rest.Binder = ContextOperations;
        WarnIfPlain(addresses, logger);
        _stats = new StatisticsCollector(ChannelGuild, rawMode);
        _stats.ShardOf = guildId => CurrentTotalShards is var total and > 0 ? ShardCalculator.CalculateShardId(guildId, total) : null;
        _stats.Warning += OnStatisticsWarning;
        _rest.Observer = _stats;
        Traffic = new TrafficControl(rateLimiter, _stats.GuildOf, heavyServers)
        {
            ReadSlowMode = ReadSlowModeAsync,
            WriteSlowMode = WriteSlowModeAsync,
            Log = (message, ex) => _logger.Log(ex is null ? LogLevel.Warning : LogLevel.Error, message, ex),
        };
        _rest.Traffic = Traffic;
        _stats.Traffic = Traffic;
        _messageQueues = new MessageQueues(SendQueuedAsync, ChannelGuild, g => Traffic.GetStage(g) >= ServerStage.HeldBack, logger, messageQueueDefaults);
        _messageQueues.MergesAtCap = (c, g) => Traffic.GetChannelRule(c) is { CallsPerMinute: not null, AtCap: AtCapAction.Merge }
            || (g != 0 && Traffic.GetServerRule(g) is { CallsPerMinute: not null, AtCap: AtCapAction.Merge });
        _messageQueues.Stopped += OnMessageQueueStopped;
        Hosting = serverHosting is null ? null : new ServerHosting(serverHosting, new HostBackend(this), logger);

        // Initialize based on shard mode
        switch (shardMode)
        {
            case ShardMode.SingleProcess when _allShards || (shardId.HasValue && totalShards.HasValue):
                // Single process with explicit sharding
                _shardManager = new ShardManager(protectedToken, intents, json, logger, gatewayDebugLog, addresses, rawMode);
                _shardManager.ShardCreated += WireShard;
                break;

            case ShardMode.Distributed when coordinatorUrl is null:
                // Only workers are given a coordinator URL, so without one this node is a coordinator
                _coordinator = new ShardCoordinator(protectedToken, workerListenUrl ?? "http://+:8443/", logger, addresses, minimumClusterSize);
                // The global limit is per bot: the coordinator says what part of it this process uses
                _coordinator.GlobalShareChanged = rateLimiter.SetGlobalShare;
                break;

            case ShardMode.Distributed:
                // Distributed worker
                workerId ??= ClusterId.DefaultWorkerId(workerListenUrl ?? "http://+:8080/");
                _workerShards = new ShardManager(protectedToken, intents, json, logger, gatewayDebugLog, addresses, rawMode) { HostUrl = ShardUrl.ToAdvertised(workerListenUrl ?? "http://+:8080/") };
                _workerShards.ShardCreated += WireShard;
                _workerShards.ShardStopped += ForgetShardGuilds;
                _worker = new DistributedWorker(ClusterAuth.DeriveSecret(token), logger, workerId, workerListenUrl ?? "http://+:8080/", coordinatorUrl,
                    _workerShards, ownsHost: true, ClusterTimings.Default, workerMaxShards);
                // The global limit is per bot: the coordinator says what part of it this process uses
                _worker.GlobalShareChanged = rateLimiter.SetGlobalShare;
                break;

            default:
                // Default: Single gateway (no sharding)
                _gateway = new GatewayClient(protectedToken, intents, json, debugLog: gatewayDebugLog, gatewayUri: addresses.Gateway, followResumeUrl: !addresses.CustomGateway, rawMode: rawMode, useProxy: addresses.UseProxy, hostTrust: addresses.Trust, hostEncryption: addresses.Encryption, offerMemberCodec: addresses.CustomGateway);
                _singleShard = new Shard(_gateway, 0, 1, logger);
                break;
        }

        _sessionStarts.Low += limit =>
        {
            _logger.Log(LogLevel.Warning, $"Only {limit.Remaining} of {limit.Total} gateway logins left until {limit.ResetsAt:u}. When none are left, shards that drop stay offline until then.");
            RaiseOwnerEvent(SessionStartsLow, new SessionStartsLowEvent { Limit = limit });
        };

        _permissionService = new CommandPermissionService(logger);
        _slashCommands = new SlashCommandService(logger, _permissionService, _runtimeCommands);
        _components = new ComponentService(logger, _runtimeCommands);
        _autocomplete = new AutocompleteService(logger, _runtimeCommands, _slashCommands, _permissionService);
        _serverLists = new NamedIdLists(OnServerListChanged);
        _commandRegistry = new GuildCommandRegistry(GeneratedForGuild, GlobalDefinitions, g => Hosting?.HasClients(g) == true,
            async (g, method, route, body, ct) =>
            {
                StatisticsCollector.CurrentGuild.Value = g;
                return await _rest.SendRawAsync(method, route, body, "application/json", null, ct).ConfigureAwait(false);
            },
            GetApplicationIdAsync, () => Traffic.UsePriority(RestPriority.Low), logger, _time, serverHosting?.ClaimWindow);

        // Configure synchronization context for observable collections
        if (synchronizationContext != null)
        {
            _cache.SetSynchronizationContext(synchronizationContext);
        }

        // Store logger delegate for later unsubscription
        _onLoggerLogged = (_, msg) => DiscordEvents.RaiseLog(this, msg);

        // Centralized wiring
        WireGatewayEvents();
        constructed = true;
    }

    /// <summary>Runs an action when the scope ends; the constructor uses it to release what it made if it throws.</summary>
    private sealed class FailureCleanup(Action cleanup) : IDisposable
    {
        public void Dispose() => cleanup();
    }

    /// <summary>
    /// The bot's own user object. Available after connection.
    /// Use this to identify if a message/event was triggered by the bot itself.
    /// Example: if (msg.Author.Id == bot.BotUser?.Id) return; // Ignore self
    /// </summary>
    public DiscordUser? BotUser => _botUser;

    /// <summary>This bot's own handler class instances; generated code reaches them through HandlerInstances.</summary>
    internal HandlerScope HandlerScope => _handlers;

    /// <summary>
    /// Manage custom per-guild command permissions at runtime.
    /// Allows registering permission checks that are evaluated before command execution.
    /// Example: bot.Permissions.RegisterGuildRule("123456789", "ban", ctx => ctx.Member?.HasRole(123456789012345678UL) ?? false);
    /// </summary>
    public ICommandPermissions Permissions => _permissionService;

    /// <summary>
    /// Current rate limit state and totals, for monitoring and dashboards.
    /// Example: long hits = bot.RateLimitMonitor.GetTotal429Count();
    /// </summary>
    public IRateLimitMonitor RateLimitMonitor { get; }

    /// <summary>
    /// The gateway connections this process runs, with their status, latency, guilds and event rates, ordered by shard ID.
    /// An unsharded bot has one entry, shard 0 of 1. A distributed coordinator runs none itself.
    /// Example: foreach (ShardInfo s in bot.Shards) Console.WriteLine($"{s.Id}: {s.Status}, {s.GuildCount} guilds, {s.Latency}ms");
    /// </summary>
    public IReadOnlyList<ShardInfo> Shards
    {
        get
        {
            if (_singleShard is not null) return [_singleShard.ToInfo()];
            return (_shardManager ?? _workerShards)?.GetAllShardInfos() ?? [];
        }
    }

    /// <summary>
    /// One shard this process runs, or null if it doesn't run that shard.
    /// Example: ShardInfo? shard = bot.GetShard(0);
    /// </summary>
    public ShardInfo? GetShard(int shardId)
    {
        if (_singleShard is not null) return shardId == 0 ? _singleShard.ToInfo() : null;
        return (_shardManager ?? _workerShards)?.GetShardInfo(shardId);
    }

    /// <summary>
    /// The shard that receives a guild's events, worked out with Discord's formula (guild_id &gt;&gt; 22) % shard_count.
    /// Null if this process doesn't run that shard, or doesn't know the shard count yet.
    /// Example: ShardInfo? shard = bot.GetShardForGuild(guildId);
    /// </summary>
    public ShardInfo? GetShardForGuild(ulong guildId)
    {
        int total = CurrentTotalShards;
        return total <= 0 ? null : GetShard(ShardCalculator.CalculateShardId(guildId, total));
    }

    // Read on every event and statistics call, so it reads fields only and builds nothing
    private int CurrentTotalShards
        => _singleShard is not null ? 1
         : _allShards ? Volatile.Read(ref _runningTotal)
         : _totalShards ?? Volatile.Read(ref _knownTotalShards);

    /// <summary>
    /// How many fresh gateway logins the bot token has left, from Discord's last figure minus the logins
    /// this process made since. Null until it has been read (at start), and always null on a distributed coordinator,
    /// which logs no shard in itself (each worker reads and counts its own logins). Every shard that logs in fresh uses one.
    /// Example: SessionStartLimit? logins = bot.SessionStarts;
    /// </summary>
    public SessionStartLimit? SessionStarts => _sessionStarts.Snapshot(_time.GetUtcNow());

    // ----- Statistics -----
    // On the bot object only, so code that doesn't hold the bot (handlers, plugins) isn't handed them. This is a guard
    // for ordinary code, not a sandbox: code in the same process that can get hold of the bot (reflection, a static
    // reference, TrustAssembly) can read them, as OwnerEventRegistry says of the owner-only handlers.

    /// <summary>
    /// Raised when a figure crosses a warning level: a shard near its gateway send limit, a slow or missed command reply,
    /// a REST call rate-limited, or too many refused calls. Each kind is raised at most once a minute per shard or server.
    /// Example: bot.StatisticsWarning += (_, w) => Console.WriteLine(w.Message);
    /// </summary>
    public event EventHandler<StatisticsWarning>? StatisticsWarning;

    /// <summary>
    /// Figures for the shards this process runs and for the bot token: events per second, gateway sends,
    /// reconnects, REST calls, 429s, and logins left.
    /// Example: BotStatistics stats = bot.GetStatistics(); Console.WriteLine($"{stats.Rest429s} rate-limited calls");
    /// </summary>
    public BotStatistics GetStatistics()
    {
        List<ShardStatistics> shards = [];
        foreach (Shard shard in RunningShards())
        {
            GatewayClient gateway = shard.Gateway;
            (int used, int limit) = gateway.GetSendWindow();
            (long restCalls, long rest429s) = _stats.GetShardRest(shard.Id);
            shards.Add(new ShardStatistics
            {
                Id = shard.Id,
                Total = shard.Total,
                Status = shard.Status,
                LatencyMs = shard.Latency,
                EventsPerSecond = shard.EventsPerSecond,
                CommandsPerSecond = shard.CommandsPerSecond,
                EventsByType = gateway.GetEventsByType(),
                GatewaySendsLastMinute = used,
                GatewaySendLimit = limit,
                SendsWaiting = gateway.SendsWaiting,
                Reconnects = gateway.Reconnects,
                Resumes = gateway.Resumes,
                LastCloseCode = gateway.LastCloseCode,
                LastCloseAt = gateway.LastCloseAt,
                GuildCount = shard.GuildCount,
                RestCalls = restCalls,
                Rest429s = rest429s,
            });
        }

        return new BotStatistics
        {
            Shards = shards.OrderBy(s => s.Id).ToArray(),
            ServerCount = _stats.ServerCount,
            RestCalls = _stats.RestCalls,
            Rest429s = _stats.Rest429s,
            InvalidRequestsLast10Minutes = _stats.InvalidRequestsLast10Minutes,
            RateLimitedBuckets = RateLimitMonitor.GetRateLimitedBuckets(),
            SessionStarts = SessionStarts,
            Timestamp = _time.GetUtcNow(),
        };
    }

    /// <summary>
    /// Figures for one server: events, REST calls, 429s, response times and command replies. Null until the bot has seen
    /// the server, and again after the server has had nothing counted for 10 minutes while no connection here has it
    /// (its figures are then dropped). Its ShardId is -1 while this process doesn't know the shard count yet (when
    /// <see cref="GetShardForGuild"/> gives null).
    /// Example: ServerStatistics? s = bot.GetServerStatistics(guildId); Console.WriteLine($"{s?.InteractionReplyMs} ms to reply");
    /// </summary>
    public ServerStatistics? GetServerStatistics(ulong guildId)
        => _stats.GetServer(guildId, ShardOf(guildId), _pendingMemberChunks.ContainsKey(guildId) ? 1 : 0);

    /// <summary>
    /// Figures for every server the bot has seen, except servers dropped after 10 minutes with nothing counted while no
    /// connection here has them. For 10,000 servers this builds 10,000 records, so don't call it many times a second.
    /// A server's ShardId is -1 while this process doesn't know the shard count yet.
    /// Example: var busiest = bot.GetAllServerStatistics().OrderByDescending(s => s.EventsPerSecond).Take(10);
    /// </summary>
    public IReadOnlyList<ServerStatistics> GetAllServerStatistics()
    {
        List<ServerStatistics> all = new(_stats.ServerCount);
        foreach ((ulong guildId, ServerCounters counters) in _stats.Servers)
            all.Add(counters.ToStatistics(guildId, ShardOf(guildId), _pendingMemberChunks.ContainsKey(guildId) ? 1 : 0));
        return all;
    }

    /// <summary>The shard a server is on, or <see cref="UnknownShard"/> while the shard count isn't known (as <see cref="GetShardForGuild"/> then gives null).</summary>
    private int ShardOf(ulong guildId)
    {
        int total = CurrentTotalShards;
        return total > 0 ? ShardCalculator.CalculateShardId(guildId, total) : UnknownShard;
    }

    /// <summary>What the statistics and the server index report as a server's ShardId while this process doesn't know the shard count yet.</summary>
    private const int UnknownShard = -1;

    /// <summary>The shards this process runs: the single gateway as shard 0, or the shard manager's.</summary>
    private Shard[] RunningShards()
    {
        if (_singleShard is not null) return [_singleShard];
        ShardManager? manager = _shardManager ?? _workerShards;
        if (manager is null) return [];
        return manager.GetShardIds().Select(manager.GetShard).OfType<Shard>().ToArray();
    }

    private IEnumerable<(int ShardId, GatewayClient Gateway)> StatisticsShards()
        => RunningShards().Select(s => (s.Id, s.Gateway));

    private ulong? ChannelGuild(ulong channelId)
        => _cache.TryGetChannel(channelId, out DiscordChannel channel) ? channel.Guild_Id : null;

    /// <summary>
    /// Runs an interaction handler with its server set, so its REST calls count for that server in the statistics, and
    /// at high priority: a person is waiting for them, so they go first when Discord's global limit is reached.
    /// (Not to be confused with Builder.ForServer, which names the one server a bot is for.)
    /// </summary>
    private static async Task RunForServer(string? guildId, Func<Task> handler)
    {
        if (guildId is not null && ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id))
            StatisticsCollector.CurrentGuild.Value = id;
        TrafficControl.SetFlowPriority(RestPriority.High);
        await handler().ConfigureAwait(false);
    }

    /// <summary>
    /// How the bot's REST calls share Discord's limits: rules per server and channel, priorities, and heavy servers
    /// that are held back. Only the program holding the bot can reach it.
    /// Example: bot.Traffic.SetServerRule(guildId, new TrafficRule { CallsPerMinute = 120 });
    /// </summary>
    public TrafficControl Traffic { get; }

    // ----- Server index -----

    /// <summary>
    /// A server from the bot's index: its name, shard and label. The index is kept from Discord's server events, so it
    /// works in raw mode too. Null if the bot hasn't seen the server and it has no label. Its ShardId is -1 while this
    /// process doesn't know the shard count yet (when <see cref="GetShardForGuild"/> gives null).
    /// Example: IndexedServer? server = bot.GetIndexedServer(guildId);
    /// </summary>
    public IndexedServer? GetIndexedServer(ulong guildId) => _serverIndex.Get(guildId, ShardOf);

    /// <summary>
    /// Servers with this name. Always a list: names aren't unique, and owners rename servers, so keep IDs or labels rather than names.
    /// Example: foreach (IndexedServer s in bot.FindServersByName("Gaming")) Console.WriteLine(s.GuildId);
    /// </summary>
    public IReadOnlyList<IndexedServer> FindServersByName(string name, bool ignoreCase = true) => _serverIndex.FindByName(name, ignoreCase, ShardOf);

    /// <summary>The server with this label, or null. See <see cref="SetServerLabel"/>.</summary>
    public IndexedServer? FindServerByLabel(string label) => _serverIndex.FindByLabel(label, ShardOf);

    /// <summary>
    /// Gives a server a label of the program's own, such as a customer ID, replacing its old one; null removes it.
    /// Labels are unique: a label another server has throws InvalidOperationException. A server may be labelled before
    /// the bot sees it. Labels are kept in memory only, so set them again after a restart. Leaving a server removes its label.
    /// Example: bot.SetServerLabel(guildId, "client-1042");
    /// </summary>
    public void SetServerLabel(ulong guildId, string? label) => _serverIndex.SetLabel(RealGuild(guildId), label);

    /// <summary>Servers in the index.</summary>
    public int IndexedServerCount => _serverIndex.Count;

    // ----- Message queues -----

    /// <summary>
    /// Adds a line to a channel's message queue, which joins waiting lines into one message, so many short lines
    /// cost one call. A message goes when the first of these happens: the line limit is reached, the first line has
    /// waited the flush time, or the next line would pass Discord's 2,000 characters. Mentions don't ping by default.
    /// Returns false if the queue is full and refuses, or the bot is stopping or disposed. Everything waiting is sent
    /// when the bot stops (StopAsync or DisposeAsync), for up to 10 seconds.
    /// Give guildId when the cache may not know the channel (raw mode), so a heavy server's queue can slow down.
    /// Example: bot.EnqueueMessage(logChannelId, $"{user} joined");
    /// </summary>
    public bool EnqueueMessage(ulong channelId, string text, ulong? guildId = null)
        => _disposedState == 0 && _messageQueues.Enqueue(channelId, text, guildId);

    /// <summary>
    /// Sets how one channel's queue joins lines. Applies from the next time the queue is created: at once if it doesn't exist
    /// yet, otherwise after it empties and is removed (see IdleRemoveAfter).
    /// </summary>
    public void ConfigureMessageQueue(ulong channelId, MessageQueueSettings settings) => _messageQueues.Configure(channelId, settings);

    /// <summary>Default settings for channels without their own. Change it any time; new queues use it.</summary>
    public MessageQueueSettings MessageQueueDefaults
    {
        get => _messageQueues.Defaults;
        set => _messageQueues.Defaults = value;
    }

    /// <summary>Lines waiting in a channel's queue.</summary>
    public int GetMessageQueueLength(ulong channelId) => _messageQueues.Waiting(channelId);

    /// <summary>
    /// Raised when a channel's queue stops because Discord refused it (the bot may not post there, or the channel is
    /// gone), or because an unexpected error stopped it (StatusCode 0).
    /// </summary>
    public event EventHandler<MessageQueueStoppedEvent>? MessageQueueStopped;

    private Task SendQueuedAsync(ulong channelId, string text, bool allowMentions, CancellationToken ct)
        => _rest.PostAsync<DiscordMessage>($"/channels/{ToId(channelId)}/messages", new CreateMessageRequest
        {
            content = text,
            allowed_mentions = allowMentions ? null : new AllowedMentionsPayload([]),
        }, ct);

    private void OnMessageQueueStopped(MessageQueueStoppedEvent e)
    {
        if (MessageQueueStopped is not { } handlers) return;
        foreach (EventHandler<MessageQueueStoppedEvent> handler in handlers.GetInvocationList().Cast<EventHandler<MessageQueueStoppedEvent>>())
        {
            try { handler(this, e); }
            catch (Exception ex) { _logger.Log(LogLevel.Error, $"A MessageQueueStopped handler failed: {ex.Message}", ex); }
        }
    }

    private async Task<int?> ReadSlowModeAsync(ulong channelId, CancellationToken ct)
    {
        if (_cache.TryGetChannel(channelId, out DiscordChannel cached) && cached.Rate_Limit_Per_User is { } seconds)
            return seconds;
        DiscordChannel? channel = await _rest.GetAsync<DiscordChannel>($"/channels/{ToId(channelId)}", ct).ConfigureAwait(false);
        return channel?.Rate_Limit_Per_User;
    }

    private Task WriteSlowModeAsync(ulong channelId, int seconds, CancellationToken ct)
        => _rest.PatchChannelAsync<DiscordChannel>(ToId(channelId), new ModifyChannelRequest { rate_limit_per_user = seconds }, ct);

    private void OnStatisticsWarning(StatisticsWarning warning)
    {
        _logger.Log(LogLevel.Warning, warning.Message);
        if (StatisticsWarning is not { } handlers) return;
        foreach (EventHandler<StatisticsWarning> handler in handlers.GetInvocationList().Cast<EventHandler<StatisticsWarning>>())
        {
            try { handler(this, warning); }
            catch (Exception ex) { _logger.Log(LogLevel.Error, $"A StatisticsWarning handler failed: {ex.Message}", ex); }
        }
    }

    /// <summary>
    /// Stops every shard and starts them again with a new shard count, without restarting the bot. Only for
    /// a bot built with WithShards. Each shard logs in fresh, so this uses one session start per shard:
    /// unless <paramref name="force"/> is true, it is refused before anything stops if fewer logins are left
    /// than <paramref name="totalShards"/>. Events are missed while the shards reconnect, and the cache is
    /// rebuilt from the guilds Discord sends again. Stopping the bot cancels it (OperationCanceledException).
    /// <paramref name="ct"/> cancels the wait for the lock and the read of Discord's shard figures, up to the moment the
    /// shards are stopped; from then on only stopping the bot cancels, so a cancelled token can't leave the bot with no
    /// shards or only some.
    /// Example: await bot.RestartWithShardCountAsync(8);
    /// </summary>
    public async Task RestartWithShardCountAsync(int totalShards, bool force = false, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(totalShards, 1);
        if (!_allShards || _shardManager is not { } manager)
            throw new InvalidOperationException("RestartWithShardCountAsync needs a bot built with WithShards, which runs every shard in this process.");
        ObjectDisposedException.ThrowIf(_disposedState != 0, this);
        if (Volatile.Read(ref _started) == 0)
            throw new InvalidOperationException("Start the bot before changing its shard count.");

        // Stopping the bot cancels this too, so no shard starts after the stop closed them
        CancellationToken stopToken = _cts.Token;
        using CancellationTokenSource stopOrCaller = CancellationTokenSource.CreateLinkedTokenSource(ct, stopToken);
        ct = stopOrCaller.Token;
        await _reshardLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            GatewayBotResponse info = await ReadGatewayBotAsync(ct).ConfigureAwait(false);
            SessionStartLimit? logins = SessionStarts;
            if (!force && logins is not null && logins.Remaining < totalShards)
                throw new InvalidOperationException($"Restarting {totalShards} shards needs {totalShards} gateway logins, and only {logins.Remaining} are left until {logins.ResetsAt:u}. Pass force: true to restart anyway.");

            _logger.Log(LogLevel.Information, $"Restarting with {totalShards} shards (was {Volatile.Read(ref _runningTotal)}; Discord recommends {info.Shards})");
            await manager.StopAllAsync().ConfigureAwait(false);
            _cache.ResetAll();
            ForgetServersOfShard(0, 1); // every shard logs in fresh and sends its servers again
            // Only stopping the bot cancels from here: a caller's token cancelled after the stop would leave the bot with
            // no shards, or only some
            ct = stopToken;
            try
            {
                await StartShardsAsync(manager, totalShards, ct).ConfigureAwait(false);
            }
            catch (AggregateException failed)
            {
                // StartShardsAsync's message says StartAsync starts the missing ones, which isn't so here: a started bot
                // ignores StartAsync
                throw new AggregateException($"{failed.InnerExceptions.Count} of {totalShards} shards didn't start; the others are running. " +
                    "Calling RestartWithShardCountAsync again stops every shard and starts them all again; StartAsync does nothing on a started bot.",
                    failed.InnerExceptions);
            }
        }
        finally
        {
            _reshardLock.Release();
        }
    }

    private async Task<GatewayBotResponse> ReadGatewayBotAsync(CancellationToken ct)
    {
        GatewayBotResponse info = await _rest.GetGatewayBotAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Discord sent no reply to GET /gateway/bot.");
        if (info.SessionStartLimit is { } limit)
        {
            _sessionStarts.Update(limit, _time.GetUtcNow());
            (_shardManager ?? _workerShards)?.SetMaxConcurrency(limit.MaxConcurrency);
        }
        return info;
    }

    /// <summary>
    /// Starts shards 0 to <paramref name="totalShards"/> - 1 here. They log in in order, paced by Discord's max_concurrency.
    /// A shard that fails to start doesn't stop the others: each is tried, failures are logged, and at the end they are
    /// thrown together in an AggregateException whose message says StartAsync starts the missing ones (the reshard path
    /// replaces that message). Shards already running with this count are skipped, so calling it again starts only the missing ones.
    /// </summary>
    private async Task StartShardsAsync(ShardManager manager, int totalShards, CancellationToken ct)
    {
        Volatile.Write(ref _runningTotal, totalShards);
        List<Exception> failures = [];
        for (int shardId = 0; shardId < totalShards; shardId++)
        {
            if (manager.GetShard(shardId) is { } running && running.Total == totalShards) continue;
            try
            {
                await manager.StartShardAsync(shardId, totalShards, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not ObjectDisposedException)
            {
                _logger.Log(LogLevel.Error, $"Shard {shardId} of {totalShards} didn't start: {ex.Message}", ex);
                failures.Add(ex);
            }
        }
        if (failures.Count > 0)
            throw new AggregateException($"{failures.Count} of {totalShards} shards didn't start; the others are running. Calling StartAsync again starts only the missing ones.", failures);
    }

    /// <summary>
    /// Reads the session-start figures at start for modes that don't need the reply to start. A failure only logs.
    /// </summary>
    private async Task RefreshSessionStartsAsync(CancellationToken ct)
    {
        try
        {
            await ReadGatewayBotAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Log(LogLevel.Warning, $"Couldn't read the session-start limit from Discord: {ex.Message}");
        }
    }

    /// <summary>
    /// Starts <see cref="RefreshSessionStartsAsync"/> as tracked background work, so stopping cancels it and waits for it
    /// before the REST client is disposed (it doesn't fail against a disposed client and log that).
    /// </summary>
    private void RefreshSessionStartsInBackground()
        => TrackBackgroundTask(() => RefreshSessionStartsAsync(StopToken), "the session-start read");

    private void OnIdentifying() => _sessionStarts.RecordLogin(_time.GetUtcNow());

    /// <summary>
    /// Runs on a connection's receive loop, so it only copies the event into the queue. Nothing is copied
    /// when nobody listens.
    /// </summary>
    private void OnRawDispatch(int shardId, string name, JsonElement data, long? sequence)
    {
        _stats.OnDispatch(name, data);
        _serverIndex.OnDispatch(name, data);
        Hosting?.OnDispatch(name, data);
        if (name is "GUILD_CREATE" or "GUILD_DELETE") OnServerArrivedOrLeft(name, data);
        if (_rawMode && name == "USER_UPDATE") ReadRawModeBotUser(data);
        // A bot for one server (a host's client) sends its list again after a fresh login (not the first), since the
        // host may have restarted and is waiting for it to claim its commands
        if (name == "READY" && _homeServer != 0 && Interlocked.Increment(ref _homeLogins) > 1 && HasAttributeCommands)
            _commandRegistry.SendAgain(_homeServer);
        if (RawEventReceived is null && !WantsOwnerRaw(name)) return;
        QueueRawEvent(new RawGatewayEvent { Name = name, Data = data.Clone(), Sequence = sequence, ShardId = shardId });
    }

    /// <summary>
    /// Queues a raw event for the handlers, or drops it if <see cref="RawEventQueueCapacity"/> events already wait.
    /// The first drop of a full spell is logged as a warning, and the count when the queue has room again: a spell ends
    /// once the queue is down to half its capacity, so a handler that frees one place at a time doesn't log "full" and
    /// "room again" for every event it finishes.
    /// </summary>
    internal void QueueRawEvent(RawGatewayEvent e)
    {
        if (_rawEvents.Writer.TryWrite(e))
        {
            if (Volatile.Read(ref _rawQueueFull) == 1 && _rawEvents.Reader.Count <= RawEventQueueCapacity / 2
                && Interlocked.Exchange(ref _rawQueueFull, 0) == 1)
                _logger.Log(LogLevel.Warning, $"The raw event queue has room again. {Interlocked.Read(ref _rawEventsDropped)} raw events have been dropped since the bot was built.");
            return;
        }
        if (_disposedState != 0) return; // stopping: the queue is closed, nothing is lost that would have run
        Interlocked.Increment(ref _rawEventsDropped);
        if (Interlocked.Exchange(ref _rawQueueFull, 1) == 0)
            _logger.Log(LogLevel.Warning, $"The raw event queue is full ({RawEventQueueCapacity} events wait for RawEventReceived or [OnRawEvent] handlers), so new raw events are dropped until it has room. A handler is too slow; hand long work to another task.");
    }

    /// <summary>
    /// Raw events dropped because <see cref="RawEventQueueCapacity"/> events already waited for RawEventReceived and
    /// [OnRawEvent] handlers, since the bot was built. Above 0 means a handler is too slow for the events coming in.
    /// </summary>
    public long RawEventsDropped => Interlocked.Read(ref _rawEventsDropped);

    /// <summary>For tests: the bot's entity cache.</summary>
    internal EntityCache CacheForTests => _cache;

    /// <summary>For tests: the bot's REST client.</summary>
    internal RestClient RestForTests => _rest;

    /// <summary>For tests: how many tracked background tasks (handlers, loads, sends) are running.</summary>
    internal int BackgroundTaskCount => _fireAndForgetTasks.Count;

    /// <summary>
    /// For tests: points the bot's REST calls at another client, and gives it a known application ID (when one is
    /// given) so nothing asks Discord for it. The bot's own client is disposed (its rate limiter's timers stop); the
    /// bot disposes the new one when it stops.
    /// </summary>
    internal void UseRestForTests(RestClient rest, string? applicationId = null)
    {
        _rest.Dispose();
        _rest = rest;
        if (applicationId is not null) _applicationId = applicationId;
    }

    /// <summary>For tests: the queue's reader, to free places the way the handler loop does.</summary>
    internal System.Threading.Channels.ChannelReader<RawGatewayEvent> RawEventReaderForTests => _rawEvents.Reader;

    /// <summary>
    /// Commands are registered per server, as each server arrives (at start and when the bot joins one). The list is
    /// only sent when it changed, so the server events of a reconnect cost nothing. Runs in raw mode too.
    /// </summary>
    private void OnServerArrivedOrLeft(string name, JsonElement data)
    {
        ulong guildId = JsonIds.Read(data, "id"u8);
        if (guildId == 0) return;
        bool outage = data.TryGetProperty("unavailable"u8, out JsonElement unavailable) && unavailable.ValueKind == JsonValueKind.True;
        if (name == "GUILD_DELETE")
        {
            if (!outage) _commandRegistry.Forget(guildId);
            return;
        }
        // A bot with attribute commands sends on every arrival, even when none of them apply to this server (an empty
        // list), so commands left from an earlier version or setting are removed. A bot with none sends nothing and only
        // remembers the server (below).
        if (outage || !RegistersIn(guildId)) return;
        if (HasAttributeCommands) _commandRegistry.Enqueue(guildId);
        else _commandRegistry.Arrived(guildId); // remembered, so commands added later reach it; a hosted server is read at once
    }

    private bool HasAttributeCommands
    {
        get
        {
            lock (_manifestGate) return _generatedManifests.Exists(static m => m.Definitions.Length > 0);
        }
    }

    // ----- Named server and user lists -----

    /// <summary>
    /// Replaces a named server list, creating it if needed. Commands and menus marked with that list appear in the
    /// servers added and disappear from those removed, at once; only those servers' command lists are sent again.
    /// Thread-safe. Lists live in memory only: load them from your own storage at start.
    /// Example: bot.SetServerList("music", paidServers);
    /// </summary>
    public void SetServerList(string name, IEnumerable<ulong> guildIds) => _serverLists.Set(name, guildIds);

    /// <summary>Adds a server to a named list, creating the list if needed. False if it was already there. Thread-safe.</summary>
    public bool AddToServerList(string name, ulong guildId) => _serverLists.Add(name, guildId);

    /// <summary>Removes a server from a named list. False if it wasn't there. Thread-safe.</summary>
    public bool RemoveFromServerList(string name, ulong guildId) => _serverLists.Remove(name, guildId);

    /// <summary>Removes a whole server list; its commands leave every server that had them. False if there was no such list.</summary>
    public bool DeleteServerList(string name) => _serverLists.Delete(name);

    /// <summary>The servers in a named list (a copy); empty if there is no such list.</summary>
    public IReadOnlyList<ulong> GetServerList(string name) => _serverLists.Get(name);

    /// <summary>The names of the server lists that hold this server, for example the features it paid for.</summary>
    public IReadOnlyList<string> GetServerListsFor(ulong guildId) => _serverLists.ListsContaining(guildId);

    /// <summary>The names of every server list.</summary>
    public IReadOnlyList<string> ServerListNames => _serverLists.Names;

    /// <summary>Replaces a named user list for [RequireUserList], creating it if needed. Thread-safe.</summary>
    public void SetUserList(string name, IEnumerable<ulong> userIds) => _userLists.Set(name, userIds);

    /// <summary>Adds a user to a named list, creating the list if needed. False if they were already there. Thread-safe.</summary>
    public bool AddToUserList(string name, ulong userId) => _userLists.Add(name, userId);

    /// <summary>Removes a user from a named list. False if they weren't there. Thread-safe.</summary>
    public bool RemoveFromUserList(string name, ulong userId) => _userLists.Remove(name, userId);

    /// <summary>Removes a whole user list. False if there was no such list.</summary>
    public bool DeleteUserList(string name) => _userLists.Delete(name);

    /// <summary>The users in a named list (a copy); empty if there is no such list.</summary>
    public IReadOnlyList<ulong> GetUserList(string name) => _userLists.Get(name);

    /// <summary>The names of the user lists that hold this user.</summary>
    public IReadOnlyList<string> GetUserListsFor(ulong userId) => _userLists.ListsContaining(userId);

    /// <summary>
    /// A server list changed: send the command lists of the servers that went in or out, if any command uses that list.
    /// A server the bot hasn't registered in yet gets the list on arrival anyway.
    /// </summary>
    private void OnServerListChanged(string name, IReadOnlyList<ulong> guildIds)
    {
        if (!UsesServerList(name)) return;
        foreach (ulong guildId in guildIds)
        {
            if (RegistersIn(guildId)) _commandRegistry.EnqueueIfKnown(guildId);
        }
    }

    private bool UsesServerList(string name)
    {
        foreach (ApplicationCommandDefinition command in DefinitionsForGuild())
        {
            if (command.ServerLists is { } lists && Array.Exists(lists, l => string.Equals(l, name, StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    /// <summary>The servers commands are registered in: only the bot's own server with ForServer, otherwise every server.</summary>
    private bool RegistersIn(ulong guildId) => _homeServer == 0 || guildId == _homeServer;

    /// <summary>
    /// True if a command goes in the bot's global list: never for a bot for one server (ForServer); always for
    /// [Global] and [UserInstallable]; otherwise when the startup setting is Global and no server list limits it.
    /// </summary>
    private bool IsGlobal(ApplicationCommandDefinition command)
        => _homeServer == 0 && (command.Global || (_registration == CommandRegistration.Global && !command.IsLimited));

    /// <summary>The attribute commands registered per server, as server commands.</summary>
    private ApplicationCommandDefinition[] DefinitionsForGuild()
    {
        if (Volatile.Read(ref _definitionsForGuild) is { } cached) return cached;
        lock (_manifestGate)
            return _definitionsForGuild ??= _generatedManifests.SelectMany(static m => m.Definitions).Where(d => !IsGlobal(d)).Select(static d => d.ForGuild()).ToArray();
    }

    /// <summary>The attribute commands in the bot's global list.</summary>
    internal ApplicationCommandDefinition[] GlobalDefinitions()
    {
        if (Volatile.Read(ref _globalDefinitions) is { } cached) return cached;
        lock (_manifestGate)
            return _globalDefinitions ??= _generatedManifests.SelectMany(static m => m.Definitions).Where(IsGlobal).ToArray();
    }

    /// <summary>
    /// Sends the bot's global command list if it changed since last sent (or always, with force). Sent even when empty,
    /// so global commands left from an earlier version or setting are removed. Never for a bot for one server.
    /// </summary>
    private async Task<RawRestResponse?> SyncGlobalListAsync(bool force, CancellationToken ct)
    {
        if (_homeServer != 0) return null;
        await _globalGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ArrayBufferWriter<byte> buffer = new(4096);
            using (Utf8JsonWriter json = new(buffer))
            {
                json.WriteStartArray();
                foreach (ApplicationCommandDefinition command in GlobalDefinitions())
                    JsonSerializer.Serialize(json, command, DiscordJsonContext.Default.ApplicationCommandDefinition);
                json.WriteEndArray();
            }
            // SHA-256, as for the per-server lists: a 32-bit hash could, rarely, call a changed list unchanged and never send it
            byte[] value = System.Security.Cryptography.SHA256.HashData(buffer.WrittenSpan);
            if (!force && _globalSent && _globalHash is { } sent && value.AsSpan().SequenceEqual(sent)) return null;

            string app = await GetApplicationIdAsync(ct).ConfigureAwait(false);
            RawRestResponse reply = await _rest.SendRawAsync(HttpMethod.Put, $"/applications/{app}/commands", buffer.WrittenMemory, "application/json", null, ct).ConfigureAwait(false);
            if (reply.StatusCode == 200)
            {
                _globalSent = true;
                _globalHash = value;
            }
            return reply;
        }
        finally
        {
            _globalGate.Release();
        }
    }

    /// <summary>Attribute commands were added or removed while running: the lists already sent are sent again if they changed.</summary>
    private void CommandsChanged()
    {
        // A stopped bot sends nothing: its REST client is gone, so a send would only fail and log an error
        if (_disposedState != 0) return;
        _commandRegistry.EnqueueKnown();
        if (Volatile.Read(ref _started) == 1) QueueGlobalList();
    }

    /// <summary>
    /// Sends the global list in the background, at low priority, logging a refusal. With no attribute commands left it
    /// is still sent when this bot sent one before in this run, so removing the last ones takes them off Discord.
    /// A send that fails on the way (a timeout, a network error) or that Discord answers with a 5xx is tried again later,
    /// as the per-server lists are: after 30 seconds, doubling up to 10 minutes, at most <see cref="GuildCommandRegistry.MaxRetries"/>
    /// times. A refusal (a 4xx) isn't retried: the same list would be refused again until the commands change.
    /// </summary>
    internal void QueueGlobalList()
    {
        if (_homeServer != 0 || (!HasAttributeCommands && !Volatile.Read(ref _globalSent))) return;
        TrackBackgroundTask(async () =>
        {
            CancellationToken stopping = StopToken;
            for (int attempt = 1; ; attempt++)
            {
                bool retry;
                try
                {
                    using IDisposable priority = Traffic.UsePriority(RestPriority.Low);
                    RawRestResponse? reply = await SyncGlobalListAsync(force: false, stopping).ConfigureAwait(false);
                    retry = reply is { StatusCode: >= 500 };
                    if (reply is { StatusCode: not 200 })
                        _logger.Log(LogLevel.Warning, $"Couldn't register the global commands ({reply.StatusCode}): {LogText.Body(System.Text.Encoding.UTF8.GetString(reply.Body))}");
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    // An HttpClient timeout is a TaskCanceledException too: a failed send, not a stop
                    retry = true;
                    _logger.Log(LogLevel.Warning, $"Couldn't register the global commands: {ex.Message}", ex);
                }
                if (!retry) return;
                if (attempt > GuildCommandRegistry.MaxRetries)
                {
                    _logger.Log(LogLevel.Warning, $"Gave up registering the global commands after {GuildCommandRegistry.MaxRetries} retries. They are sent again when the bot's commands change or the bot starts again.");
                    return;
                }
                await Task.Delay(GuildCommandRegistry.RetryDelay(attempt), _time, stopping).ConfigureAwait(false);
            }
        }, "global command registration");
    }

    private IGeneratedManifest[] ManifestSnapshot()
    {
        lock (_manifestGate) return [.. _generatedManifests];
    }

    /// <summary>The attribute commands for one server: those for every server, plus those that list it.</summary>
    internal ApplicationCommandDefinition[] GeneratedForGuild(ulong guildId)
    {
        if (!RegistersIn(guildId)) return [];
        ApplicationCommandDefinition[] all = DefinitionsForGuild();
        foreach (ApplicationCommandDefinition command in all)
        {
            if (!command.IsFor(guildId, _serverLists)) return Array.FindAll(all, c => c.IsFor(guildId, _serverLists));
        }
        return all; // the usual case, every command for every server: the shared array, nothing allocated
    }

    /// <summary>
    /// Hands queued raw events to the handlers until the bot stops. Nothing an app's handler does (including a Log or
    /// Error handler that throws while a failure is reported) ends the loop, so the queue keeps draining.
    /// </summary>
    private async Task PumpRawEventsAsync(CancellationToken ct)
    {
        try
        {
            await foreach (RawGatewayEvent e in _rawEvents.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    RaiseOwnerEvent(RawEventReceived, e);
                    await RunOwnerRawAsync(e).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.Log(LogLevel.Error, $"Handling the raw event {LogText.Body(e.Name)} failed: {ex.Message}", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping
        }
    }

    /// <summary>
    /// Raises DiscordEvents.Error. An app's Error handler that throws is logged, never thrown on: the callers are
    /// loops and catch blocks that must carry on.
    /// </summary>
    private void ReportError(Exception ex)
    {
        try
        {
            DiscordEvents.RaiseError(this, ex);
        }
        catch (Exception handlerFailure)
        {
            _logger.Log(LogLevel.Error, $"A DiscordEvents.Error handler failed: {handlerFailure.Message}", handlerFailure);
        }
    }

    /// <summary>
    /// Runs the statistics loop until the bot stops. If one round throws, the failure is logged and the loop starts again
    /// a second later, so the figures and warnings don't stop for the rest of the run.
    /// </summary>
    private async Task RunStatisticsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _stats.RunAsync(StatisticsShards, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.Log(LogLevel.Error, $"The statistics loop failed and starts again: {ex.Message}", ex);
                try { await Task.Delay(TimeSpan.FromSeconds(1), _time, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>The connection that runs a shard here, or null if this process doesn't run it.</summary>
    private GatewayClient? GatewayForShard(int shardId)
    {
        if (_gateway is not null) return shardId == 0 ? _gateway : null;
        return (_shardManager ?? _workerShards)?.GetShard(shardId)?.Gateway;
    }

    private GatewayClient[] AllGateways()
    {
        if (_gateway is not null) return [_gateway];
        ShardManager? manager = _shardManager ?? _workerShards;
        if (manager is null) return [];
        return manager.GetShardIds().Select(id => manager.GetShard(id)?.Gateway).OfType<GatewayClient>().ToArray();
    }

    /// <summary>
    /// Sends a gateway message on the connection that serves a guild: {"op": opcode, "d": data}.
    /// The library picks the shard with Discord's formula. Only the opcodes a bot may send itself are allowed: 3
    /// (presence), 4 (voice state), 8 (member request), 31 (soundboard sounds) and 43; login, resume and heartbeat
    /// are the library's own. First waits for a slot in Discord's limit of 120 sends per connection per 60 seconds,
    /// with no time limit (only <paramref name="ct"/> or the bot stopping ends that wait); the bot's own sends go before those of hosted clients, and
    /// servers waiting for a slot take turns. Then waits up to 60 seconds for the connection's session to be ready
    /// (logged in or resumed). A presence (opcode 3) sent this way is also kept for that connection's later fresh logins.
    /// Throws ArgumentException for another opcode, data that isn't one JSON value in valid UTF-8, or a whole message over 4096 bytes,
    /// which Discord would close the connection for; InvalidOperationException if
    /// this process doesn't run that guild's shard, the connection isn't running or isn't ready in time, or it stops
    /// or fails before or during the send (also when it is found dead while the send is in progress);
    /// GatewaySendDroppedException (an InvalidOperationException) when that server already has a minute's worth of
    /// sends waiting; OperationCanceledException when <paramref name="ct"/> is cancelled before the send starts; once
    /// the send has started, <paramref name="ct"/> no longer stops it.
    /// Example: await bot.SendRawAsync(guildId, 8, Encoding.UTF8.GetBytes(memberRequestJson));
    /// </summary>
    /// <param name="data">The "d" value as UTF-8 JSON.</param>
    public Task SendRawAsync(ulong guildId, int opcode, ReadOnlyMemory<byte> data, CancellationToken ct = default)
        => SendGatewayAsync(guildId, opcode, data, GatewayTicket.Own(guildId), ct);

    /// <summary>Sends on the guild's shard with a place in line: the bot's own, or a hosted client's.</summary>
    private Task SendGatewayAsync(ulong guildId, int opcode, ReadOnlyMemory<byte> data, GatewayTicket ticket, CancellationToken ct)
    {
        int total = CurrentTotalShards;
        if (total <= 0) throw new InvalidOperationException("The shard count isn't known yet. Start the bot first.");
        int shardId = ShardCalculator.CalculateShardId(guildId, total);
        GatewayClient gateway = GatewayForShard(shardId)
            ?? throw new InvalidOperationException($"This process doesn't run shard {shardId}.");
        return SendAndCountAsync(gateway, guildId, opcode, data, ticket, ct);
    }

    /// <summary>Sends, then counts the send for the server: one the gateway refuses or that fails isn't a send.</summary>
    private async Task SendAndCountAsync(GatewayClient gateway, ulong guildId, int opcode, ReadOnlyMemory<byte> data, GatewayTicket ticket, CancellationToken ct)
    {
        await gateway.SendRawAsync(opcode, data, ticket, ct).ConfigureAwait(false);
        _stats.OnGatewaySend(guildId);
    }

    /// <summary>
    /// Sends a gateway message on one shard's connection. See <see cref="SendRawAsync"/>.
    /// Example: await bot.SendRawToShardAsync(0, 3, presenceJson);
    /// </summary>
    public Task SendRawToShardAsync(int shardId, int opcode, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        GatewayClient gateway = GatewayForShard(shardId)
            ?? throw new InvalidOperationException($"This process doesn't run shard {shardId}.");
        return gateway.SendRawAsync(opcode, data, ct);
    }

    /// <summary>
    /// Sends the same gateway message on every connection this process runs, for example a presence (opcode 3).
    /// See <see cref="SendRawAsync"/>. Every connection is tried, all at the same time (so connections that aren't ready
    /// wait together, not one after the other); failures are collected into one AggregateException.
    /// Throws InvalidOperationException when this process runs no connection (a sharded bot before its shards exist,
    /// a distributed coordinator), as <see cref="SendRawToShardAsync"/> does for a shard it doesn't run.
    /// Example: await bot.SendRawToAllShardsAsync(3, presenceJson);
    /// </summary>
    public async Task SendRawToAllShardsAsync(int opcode, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        GatewayClient[] gateways = AllGateways();
        if (gateways.Length == 0) throw new InvalidOperationException("This process runs no gateway connection yet.");
        Task[] sends = new Task[gateways.Length];
        for (int i = 0; i < gateways.Length; i++)
            sends[i] = gateways[i].SendRawAsync(opcode, data, ct);
        List<Exception> errors = [];
        foreach (Task send in sends)
        {
            try { await send.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { errors.Add(ex); }
        }
        if (errors.Count > 0) throw new AggregateException("Sending to some shards failed.", errors);
    }

    /// <summary>
    /// Sets the bot's presence on one shard's connection only. A bot's status is per connection, so every guild on
    /// that shard sees it. The presence is kept for that connection's later fresh logins.
    /// Example: await bot.SetShardPresenceAsync(0, "online", [BotActivity.Game("Shard 0")]);
    /// </summary>
    public Task SetShardPresenceAsync(int shardId, string status, BotActivity[]? activities = null, long? since = null, bool afk = false)
    {
        GatewayClient gateway = GatewayForShard(shardId)
            ?? throw new InvalidOperationException($"This process doesn't run shard {shardId}.");
        return gateway.UpdatePresenceAsync(status, activities, since, afk);
    }

    /// <summary>
    /// Sends a REST request the caller built, through the same rate limiter and retries as every other call, and
    /// returns Discord's reply as it came, error statuses included. The route is the part after the base address,
    /// for example /channels/123/messages. It throws ArgumentException when it doesn't start with '/', or has a '\'
    /// or a '#' anywhere (a '#' would start a fragment the request address drops; write %23), or its path (the part
    /// before '?') has an empty segment ("//"), a "." or ".." segment (also written
    /// %2e) or "://". The query may hold an address, such as ?after=https://example.com/x.
    /// Pass guildId so the call counts toward that guild's statistics.
    /// The reply body is read up to 16 MiB; a larger reply throws HttpRequestException. A reply whose body stops
    /// arriving ends the call after 30 seconds with TaskCanceledException.
    /// Example: RawRestResponse reply = await bot.SendRawRestAsync(HttpMethod.Get, "/users/@me");
    /// </summary>
    public async Task<RawRestResponse> SendRawRestAsync(HttpMethod method, string route, ReadOnlyMemory<byte> jsonBody = default, ulong? guildId = null, string? auditReason = null, CancellationToken ct = default)
    {
        // Counts the call for this server in the statistics. Set here, in an async method, it ends when the method does.
        if (guildId is { } id) StatisticsCollector.CurrentGuild.Value = id;
        return await _rest.SendRawAsync(method, route, jsonBody, auditReason, ct).ConfigureAwait(false);
    }

    // Events are surfaced via static SimpleDiscordNet.Events.DiscordEvents

    /// <summary>
    /// Starts the bot, connects to the gateway, and begins processing events. Calling it once the start has finished does
    /// nothing. Calling it while another call is still starting waits for that start and ends as it does: it returns when
    /// that start succeeds and throws what it threw when it fails (a retry is then a new call).
    /// If it throws (Discord unreachable, a shard that wouldn't connect), whatever did start keeps running and the
    /// call can be made again: the retry starts only what is missing, such as the shards that failed.
    /// A stopped or disposed bot can't start again; build a new one. A stop or dispose while this runs cancels it (it
    /// throws ObjectDisposedException) and waits for it to end, up to 10 seconds, so nothing it was starting (shards,
    /// the host) keeps running after the stop.
    /// Example: await bot.StartAsync();
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? cancel = null;
        TaskCompletionSource? run = null, outcome = null;
        Task? joined = null;
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposedState != 0, this);
            if (Interlocked.Exchange(ref _started, 1) == 1)
            {
                // A start still running: this call ends as it does. None running: the bot has started.
                joined = _startOutcome;
                if (joined is null) return;
            }
            else
            {
                cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                run = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                outcome = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _startCancel = cancel;
                _startRun = run.Task;
                _startOutcome = outcome.Task;
            }
        }
        if (joined is not null)
        {
            await joined.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        CancellationToken token = cancel!.Token;
        bool failed = false;
        Exception? error = null;
        try
        {
            if (Interlocked.Exchange(ref _loopsStarted, 1) == 0) StartLoops();

            // Commands are registered per server as servers arrive (OnServerArrivedOrLeft); the global list once, here.
            // A retried start queues it again, which sends nothing if the first one got through (the list's hash is the same).
            QueueGlobalList();

            await ConnectGatewaysAsync(token).ConfigureAwait(false);
            ThrowIfStopping();

            if (Hosting is not null && !_hostingStarted)
            {
                await Hosting.StartAsync(token).ConfigureAwait(false);
                _hostingStarted = true;
                ThrowIfStopping(); // started as the stop began: the stop, which waits for this, closes it
            }
        }
        catch (Exception ex)
        {
            // The finally lets the caller start again, once this call's registration is cleared: a retry that
            // registered in between would have its own registration cleared by this call
            failed = true;
            error = ex;
            // A start cut short by a stop says so, whatever the step it was on threw
            if (_disposedState != 0 && ex is not ObjectDisposedException)
            {
                error = new ObjectDisposedException("The bot was stopped while it was starting.", ex);
                throw error;
            }
            throw;
        }
        finally
        {
            bool mine;
            StartCleanupHookForTests?.Invoke();
            lock (_lifecycle)
            {
                _startCancel = null;
                _startRun = null;
                _startOutcome = null;
                // Lets the caller start again; what did start stays up, and the retry skips it. Last, so a retry
                // can only register after this call's own registration is gone
                if (failed) Volatile.Write(ref _started, 0);
                mine = _disposedState == 0; // once a stop began, the stop cancels and disposes the token
            }
            if (mine) cancel.Dispose();
            run!.SetResult();
            // The calls that joined this start end as it did
            if (error is null)
            {
                outcome!.SetResult();
            }
            else
            {
                outcome!.SetException(error);
                _ = outcome.Task.Exception; // observed here: with no joiner, nobody else would
            }
        }
    }

    /// <summary>Test hook: runs in StartAsync's finally, before it clears its registration under the lifecycle lock.</summary>
    internal Action? StartCleanupHookForTests;

    /// <summary>Test hook: runs as stopping begins its wait for running handlers and background work (the cache preload, say); not at all when the stop doesn't wait.</summary>
    internal Action? StopWaitingForHandlersHookForTests;

    /// <summary>Throws ObjectDisposedException once a stop or dispose has begun.</summary>
    private void ThrowIfStopping() => ObjectDisposedException.ThrowIf(_disposedState != 0, this);

    /// <summary>The background work that runs once per bot, from the first start until it stops.</summary>
    private void StartLoops()
    {
        // Diagnostics: surface missing DM intent early
        if ((_intents & DiscordIntents.DirectMessages) == 0)
        {
            _logger.Log(LogLevel.Warning, "DirectMessages intent is not enabled; MessageCreate will not fire for direct messages (DMs). Enable DiscordIntents.DirectMessages to receive DM events.");
        }

        _rawEventPump = Task.Run(() => PumpRawEventsAsync(StopToken), CancellationToken.None);
        _commandLoop = Task.Run(() => _commandRegistry.RunAsync(StopToken), CancellationToken.None);
        // A bot for one named server registers there at once, without waiting for the gateway to list the server
        if (_homeServer != 0)
        {
            if (HasAttributeCommands) _commandRegistry.Enqueue(_homeServer);
            else _commandRegistry.Arrived(_homeServer);
        }
        _statsLoop = Task.Run(() => RunStatisticsAsync(StopToken), CancellationToken.None);

        // Register ambient provider so consumers can access cached data (both snapshots and live collections).
        // Raw mode keeps no cache, so there is nothing to provide.
        if (!_rawMode)
            DiscordContext.SetProvider(this, _botUser, _cache);

        // Optionally preload caches using REST (runs in background). Tracked, so stopping cancels it and waits for it
        // before the REST client is disposed, rather than it failing against a disposed client.
        if (!_rawMode && (_preloadGuilds || _preloadChannels || _preloadMembers))
        {
            if (_coordinator is not null)
            {
                // It runs no shard, so no event of any server reaches it to keep a preloaded copy current
                _logger.Log(LogLevel.Information, "The cache preload options are ignored on a distributed coordinator: it runs no shard, so no server's events reach it.");
            }
            else if (_worker is null)
            {
                TrackBackgroundTask(() => PreloadAsync(StopToken), "the cache preload");
            }
            // A worker's preload starts when its first shard is wired (WireShard): before that it runs no shard
        }

        // Generated handlers (if any) are registered during Build() via GeneratedRegistry providers.
    }

    /// <summary>Opens the gateway connections for the shard mode. Each step skips what is already running, so a retry is safe.</summary>
    private async Task ConnectGatewaysAsync(CancellationToken cancellationToken)
    {
        switch (_shardMode)
        {
            case ShardMode.SingleProcess when _shardManager is { } manager && _allShards:
            {
                await _reshardLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    // Every shard here: the count is the caller's, or Discord's recommendation. A retry keeps the count
                    // the shards already running use.
                    GatewayBotResponse info = await ReadGatewayBotAsync(cancellationToken).ConfigureAwait(false);
                    int running = Volatile.Read(ref _runningTotal);
                    int total = _totalShards ?? (manager.ShardCount > 0 && running > 0 ? running : Math.Max(1, info.Shards));
                    int missing = total - manager.ShardCount;
                    if (SessionStarts is { } logins && logins.Remaining < missing)
                        _logger.Log(LogLevel.Warning, $"Starting {missing} shards needs {missing} gateway logins, and only {logins.Remaining} are left until {logins.ResetsAt:u}. Shards past that won't log in until then.");
                    await StartShardsAsync(manager, total, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _reshardLock.Release();
                }
                break;
            }

            case ShardMode.SingleProcess when _shardManager is { } manager && _shardId is { } shardId && _totalShards is { } totalShards:
                RefreshSessionStartsInBackground();
                // Start specific shard via ShardManager; a failed one removes itself, so a retry starts it again
                if (manager.GetShard(shardId) is null)
                    await manager.StartShardAsync(shardId, totalShards, cancellationToken).ConfigureAwait(false);
                break;

            case ShardMode.Distributed when _coordinator != null:
                // Start coordinator
                await _coordinator.StartAsync(cancellationToken).ConfigureAwait(false);
                break;

            case ShardMode.Distributed when _worker != null:
                // Start worker
                RefreshSessionStartsInBackground();
                await _worker.StartAsync(cancellationToken).ConfigureAwait(false);
                break;

            default:
                // Start single gateway
                RefreshSessionStartsInBackground();
                if (_singleShard != null && !_gatewayConnected)
                {
                    await _singleShard.ConnectAsync(cancellationToken).ConfigureAwait(false);
                    _gatewayConnected = true;
                }
                break;
        }
    }

    /// <summary>
    /// The built-in host for client bots, or null when it isn't turned on (builder.WithServerHosting). Each client runs
    /// in one server and sees only that server; see <see cref="ServerHosting"/>.
    /// </summary>
    public ServerHosting? Hosting { get; }

    /// <summary>The host's way into this bot: every call is counted for the client's server.</summary>
    private sealed class HostBackend(DiscordBot bot) : IHostBackend
    {
        /// <summary>The bot the host runs in, the sender of the errors its servers raise.</summary>
        public DiscordBot Bot => bot;

        public async Task<RawRestResponse> RestAsync(ulong guildId, HttpMethod method, string route, ReadOnlyMemory<byte> body, string? contentType, string? reason, CancellationToken ct)
        {
            if (guildId != 0) StatisticsCollector.CurrentGuild.Value = guildId;
            return await bot._rest.SendRawAsync(method, route, body, contentType, reason, ct).ConfigureAwait(false);
        }

        // A hosted client's send waits behind the bot's own, taking turns with other servers (held back: last)
        public Task GatewayAsync(ulong guildId, int opcode, ReadOnlyMemory<byte> data, CancellationToken ct)
            => bot.SendGatewayAsync(guildId, opcode, data, bot.Traffic.ClientGatewayTicket(guildId), ct);

        public Task<string> ApplicationIdAsync(CancellationToken ct) => bot.GetApplicationIdAsync(ct);

        public GuildCommandRegistry Commands => bot._commandRegistry;

        public bool OwnerHandlesComponent(ulong guildId, string customId) => bot._components.Handles(guildId.ToString(CultureInfo.InvariantCulture), customId, bot._rest);
    }

    /// <summary>
    /// A worker's shard stopped, for example because it moved to another worker: its guilds no longer get
    /// events on this process, so they leave the cache, the server index and the command registry rather than going stale (a labelled
    /// server keeps its label). Not used in single-process mode, where shards only stop when the bot does.
    /// </summary>
    internal void ForgetShardGuilds(Shard shard)
    {
        _cache.RemoveGuildsForShard(shard.Id, shard.Total);
        ForgetServersOfShard(shard.Id, shard.Total);
        if (_workerShards is { ShardCount: 0 }) Interlocked.CompareExchange(ref _knownTotalShards, 0, shard.Total);
    }

    /// <summary>
    /// Forgets the servers of one shard in the command registry and in the server index (a labelled server keeps its
    /// label). The registry first, while the index still lists them: a server the bot left while its connection was down
    /// gets no GUILD_DELETE, so without this the registry would keep sending command lists to it on every command change.
    /// The next GUILD_CREATE of a server that is still there adds it again (and sends its list again, as its hash is gone).
    /// </summary>
    private void ForgetServersOfShard(int shardId, int totalShards)
    {
        foreach (ulong guildId in _serverIndex.GuildsOfShard(shardId, totalShards)) _commandRegistry.Forget(guildId);
        _serverIndex.ForgetShard(shardId, totalShards);
    }

    /// <summary>
    /// Connects a shard's gateway events to this bot. ShardManager calls this before the shard
    /// connects, which also covers shards a coordinator assigns after startup.
    /// </summary>
    private void WireShard(Shard shard)
    {
        Volatile.Write(ref _knownTotalShards, shard.Total);
        shard.Gateway.Identifying += OnIdentifying;
        WireShardConnectionEvents(shard.Gateway, shard.Id);
        if (_presence is not null)
        {
            // A shard that starts after the presence was set (a reshard, a handover, a start after the call) gets it
            // too: the gateway keeps it for its logins and sends it once the session is ready. The presence is read when the
            // task runs, not now: a SetPresenceAsync in between has already reached this shard (it is in the manager before
            // ShardCreated), and the older presence must not replace it. It is read again after each send: a SetPresenceAsync
            // that came between the read and the send has reached this shard too, and the send must not leave the older one.
            CancellationToken stopping = StopToken;
            TrackBackgroundTask(async () =>
            {
                PresenceSetting? sent = null;
                while (_presence is { } presence && !ReferenceEquals(presence, sent))
                {
                    sent = presence;
                    await shard.Gateway.UpdatePresenceAsync(presence.Status, presence.Activities, presence.Since, presence.Afk, stopping).ConfigureAwait(false);
                }
            }, "the presence of a new shard");
        }
        // A worker preloads once, when its first shard exists: before that it runs no shard and would keep no server. It keeps
        // the servers of the shards it runs by the time the server list has been read; the servers of a shard it is given
        // later are filled by their GUILD_CREATE, and their members are not preloaded.
        if (_worker is not null && !_rawMode && (_preloadGuilds || _preloadChannels || _preloadMembers) && Interlocked.Exchange(ref _workerPreloadStarted, 1) == 0)
        {
            TrackBackgroundTask(() => PreloadAsync(StopToken), "the cache preload");
        }
        int rawShardId = shard.Id;
        shard.Gateway.RawDispatch += (name, data, seq) => OnRawDispatch(rawShardId, name, data, seq);
        if (_rawMode)
        {
            // Raw mode: connection lifecycle and interactions only, so handlers run. No other typed events, so nothing reaches the cache.
            // The bot's own user (from READY) is kept, so BotUser and IsCurrentBot work.
            shard.Gateway.InteractionCreate += OnInteractionCreate;
            shard.Gateway.UserUpdate += OnRawModeBotUser;
            shard.Gateway.SessionReset += (_, _) => ForgetServersOfShard(shard.Id, shard.Total);
            shard.Gateway.Connected += OnConnected;
            shard.Gateway.SessionResumed += OnSessionResumed;
            shard.Gateway.Disconnected += OnDisconnected;
            shard.Gateway.Error += OnError;
            return;
        }

        ShardManager.WireShardEvents(shard, OnConnected, OnDisconnected, OnError, OnMessageCreate, OnInteractionCreate,
            OnGuildCreate, OnGuildUpdate, OnGuildDelete, OnGuildEmojisUpdate,
            OnVoiceStateUpdate, OnPresenceUpdate, OnTypingStart, OnWebhooksUpdate,
            OnInviteCreate, OnInviteDelete, OnGuildIntegrationsUpdate,
            OnAutoModerationRuleCreated, OnAutoModerationRuleUpdated, OnAutoModerationRuleDeleted, OnAutoModerationActionExecution,
            OnStageInstanceCreated, OnStageInstanceUpdated, OnStageInstanceDeleted,
            OnGuildScheduledEventCreated, OnGuildScheduledEventUpdated, OnGuildScheduledEventDeleted, OnGuildScheduledEventUserAdded, OnGuildScheduledEventUserRemoved,
            OnIntegrationCreated, OnIntegrationUpdated, OnIntegrationDeleted,
            OnVoiceServerUpdate,
            OnGuildJoinRequestCreated, OnGuildJoinRequestUpdated, OnGuildJoinRequestDeleted,
            OnPollVoteAdded, OnPollVoteRemoved,
            OnChannelCreate, OnChannelUpdate, OnChannelDelete,
            OnGuildRoleCreate, OnGuildRoleUpdate, OnGuildRoleDelete,
            OnThreadCreate, OnThreadUpdate, OnThreadDelete,
            OnGuildMemberAdd, OnGuildMemberUpdate, OnGuildMemberRemove, OnGuildMembersChunk,
            OnGuildBanAdd, OnGuildBanRemove, OnUserUpdate, OnGuildAuditLogEntryCreate,
            OnMessageUpdate, OnMessageDelete, OnMessageDeleteBulk,
            OnMessageReactionAdd, OnMessageReactionRemove, OnMessageReactionRemoveAll, OnMessageReactionRemoveEmoji,
            OnSessionResumed,
            // A reset session on one shard only makes that shard's guilds stale
            (_, _) =>
            {
                _cache.RemoveGuildsForShard(shard.Id, shard.Total);
                ForgetServersOfShard(shard.Id, shard.Total);
            });
        WireThreadAndPinEvents(shard.Gateway);
    }

    /// <summary>
    /// Synchronous helper to start the bot. Prefer <see cref="StartAsync"/> in async contexts.
    /// </summary>
    public void Start()
    {
        StartAsync(_cts.Token).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Stops the bot and disposes of resources: the same as DisposeAsync. A StartAsync still running is cancelled and
    /// waited for first (up to 10 seconds), and a shard-count change waiting to start shards is cancelled. Queued
    /// messages are sent (for up to 10 seconds) and slow mode the library turned on is put back, then the connections
    /// close cleanly. Every step runs
    /// even if one before it fails; failures are logged and raised through DiscordEvents.Error, never thrown.
    /// A second call waits for the first to finish. Called from inside one of this bot's own handlers, don't await
    /// it there: stopping waits for running handlers (up to 30 seconds), so it would wait for itself.
    /// Example: await bot.StopAsync();
    /// </summary>
    public Task StopAsync() => DisposeAsync().AsTask();

    /// <summary>The waits for each background loop and for running handlers when the bot stops.</summary>
    private static readonly TimeSpan LoopStopWait = TimeSpan.FromSeconds(10), HandlerStopWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Everything stopping does, in order. Never throws: each step catches and logs its own failure, so a step that
    /// fails (or an app's handler that throws while it runs) can't skip the steps after it, such as closing the gateway.
    /// </summary>
    private async Task ShutdownAsync()
    {
        // Close hosted clients first, so they stop sending, then send what is queued and put back
        // any slow mode the library turned on, while REST still works
        if (Hosting is not null)
            await ShutdownStepAsync("stop the host cleanly", async () => await Hosting.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);
        await ShutdownStepAsync("send every queued message", () => _messageQueues.StopAsync(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
        await ShutdownStepAsync("put back slow mode in every channel", () => Traffic.RestoreAllAsync()).ConfigureAwait(false);

        if (_onProviderAdded is not null) GeneratedRegistry.ProviderAdded -= _onProviderAdded;
        if (_onOwnerHandlerAdded is not null) OwnerEventRegistry.Added -= _onOwnerHandlerAdded;
        await ShutdownStepAsync("cancel the bot's background work", () => _cts.CancelAsync()).ConfigureAwait(false);
        _rawEvents.Writer.TryComplete(); // queued raw events that haven't run are dropped

        // Each loop ends on cancellation; the wait is capped in case the stop was called from inside one of them
        await ShutdownStepAsync("end the raw event loop", () => WaitAsync(_rawEventPump, LoopStopWait)).ConfigureAwait(false);
        await ShutdownStepAsync("end the statistics loop", () => WaitAsync(_statsLoop, LoopStopWait)).ConfigureAwait(false);
        await ShutdownStepAsync("end the command registration loop", () => WaitAsync(_commandLoop, LoopStopWait)).ConfigureAwait(false);

        // Close every connection cleanly, so Discord ends the sessions now; only if the bot was started
        if (Volatile.Read(ref _loopsStarted) == 1)
        {
            if (_gateway is { } gateway)
                await ShutdownStepAsync("close the gateway connection", () => gateway.DisconnectAsync()).ConfigureAwait(false);
            if (_shardManager is { } manager)
                await ShutdownStepAsync("close the shards", () => StopShardsAsync(manager)).ConfigureAwait(false);
            if (_coordinator is { } coordinator)
                await ShutdownStepAsync("stop the coordinator", () => coordinator.StopAsync()).ConfigureAwait(false);
            if (_worker is { } worker)
                await ShutdownStepAsync("stop the worker", () => worker.StopAsync()).ConfigureAwait(false);
        }

        Task[] pending = _fireAndForgetTasks.Keys.ToArray();
        if (pending.Length > 0)
        {
            await ShutdownStepAsync("wait for running handlers", () =>
            {
                StopWaitingForHandlersHookForTests?.Invoke();
                return Task.WhenAll(pending).WaitAsync(HandlerStopWait);
            }).ConfigureAwait(false);
        }

        DisposeQuietly(_singleShard);
        DisposeQuietly(_gateway);
        DisposeQuietly(_shardManager);
        DisposeQuietly(_coordinator);
        DisposeQuietly(_worker);
        DisposeQuietly(_rest);
        DisposeQuietly(_http);
        DisposeQuietly(_cts);
        DiscordContext.ClearProvider(this); // the context goes back to a bot started before this one that still runs
        // The cache's entities keep working through this bot's operations, which now report it disposed
        _logger.Logged -= _onLoggerLogged;
        _handlers.Close();
    }

    private static Task WaitAsync(Task? loop, TimeSpan wait) => loop is null ? Task.CompletedTask : loop.WaitAsync(wait);

    /// <summary>
    /// Closes every shard once no shard start is running: StartAsync's and RestartWithShardCountAsync's starts hold the
    /// reshard lock, and both were cancelled before this (the bot's token), so they end first and start no shard after
    /// the close. If one doesn't let go within the loop wait, the shards are closed anyway.
    /// </summary>
    private async Task StopShardsAsync(ShardManager manager)
    {
        bool locked = await _reshardLock.WaitAsync(LoopStopWait).ConfigureAwait(false);
        if (!locked) _logger.Log(LogLevel.Warning, "Stopping: a shard start didn't end in time, so the shards are closed while it runs.");
        try
        {
            await manager.StopAllAsync().ConfigureAwait(false);
        }
        finally
        {
            if (locked) _reshardLock.Release();
        }
    }

    /// <summary>One step of stopping: a failure is logged and reported, and stopping goes on.</summary>
    private async Task ShutdownStepAsync(string what, Func<Task> step)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.Log(LogLevel.Warning, $"Stopping: couldn't {what} in time, so the bot stops without waiting for it.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Log(LogLevel.Error, $"Stopping: couldn't {what}: {ex.Message}", ex);
            ReportError(ex);
        }
        catch (OperationCanceledException)
        {
            // A loop or handler that ended by cancellation stopped as it should
        }
    }

    private void DisposeQuietly(IDisposable? resource)
    {
        try
        {
            resource?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, $"Stopping: disposing {resource!.GetType().Name} failed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Sends these servers' command lists now, the commands registered per server (PerServer, [ServerList], ForServer)
    /// that apply to each one. A server with none gets an empty list, which removes server commands left there by an
    /// earlier version or setting; global commands are not touched.
    /// Not needed in normal use: each server's list is sent as it arrives, and again when its commands change.
    /// Example: await bot.SyncSlashCommandsAsync(new[] { "123456789012345678" });
    /// </summary>
    public async Task SyncSlashCommandsAsync(IEnumerable<string> guildIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(guildIds);
        List<ulong> servers = [];
        foreach (string gid in guildIds)
        {
            if (!ulong.TryParse(gid, NumberStyles.None, CultureInfo.InvariantCulture, out ulong guildId) || guildId == 0)
                throw new ArgumentException($"'{gid}' isn't a server ID.", nameof(guildIds));
            if (!RegistersIn(guildId))
                throw new ArgumentException($"This bot is for server {_homeServer} only (ForServer), so it registers nothing in {guildId}.", nameof(guildIds));
            servers.Add(guildId);
        }
        if (servers.Count == 0) throw new ArgumentException("At least one server ID must be given.", nameof(guildIds));
        if (ManifestSnapshot().Length == 0)
            throw new InvalidOperationException("No generated command manifests were found. Ensure the source generator is referenced in the application project.");

        foreach (ulong guildId in servers)
        {
            RawRestResponse reply = await _commandRegistry.SyncAsync(guildId, force: true, ct).ConfigureAwait(false);
            if (reply.StatusCode is not (200 or 204))
                throw new HttpRequestException($"Discord refused the commands for server {guildId} ({reply.StatusCode}).", null, (System.Net.HttpStatusCode)reply.StatusCode);
        }
    }

    /// <summary>
    /// Sends the bot's global command list now: the commands registered globally (Global, [Global],
    /// [UserInstallable]). Not needed in normal use: the list is sent at start, and again when commands change.
    /// Discord can take up to an hour to show a change. A bot for one server (ForServer) has no global list.
    /// Throws InvalidOperationException when the bot has no generated commands at all and never sent a list (no
    /// generator is referenced); once a list was sent, removing the last commands and calling this sends the empty list.
    /// Example: await bot.SyncGlobalCommandsAsync();
    /// </summary>
    public async Task SyncGlobalCommandsAsync(CancellationToken ct = default)
    {
        if (_homeServer != 0)
            throw new InvalidOperationException($"This bot is for server {_homeServer} only (ForServer), so it has no global commands.");
        // With no commands left, the list is still sent when this bot sent one before (as the automatic path does), which
        // takes the removed commands off Discord. With none ever sent, there is nothing to remove, and an empty list
        // would wipe global commands the generator never made, which is what a missing generator looks like.
        if (ManifestSnapshot().Length == 0 && !Volatile.Read(ref _globalSent))
            throw new InvalidOperationException("No generated command manifests were found. Ensure the source generator is referenced in the application project.");
        RawRestResponse reply = (await SyncGlobalListAsync(force: true, ct).ConfigureAwait(false))!;
        if (reply.StatusCode != 200)
            throw new HttpRequestException($"Discord refused the global commands ({reply.StatusCode}): {LogText.Body(System.Text.Encoding.UTF8.GetString(reply.Body))}", null, (System.Net.HttpStatusCode)reply.StatusCode);
    }

    // ----- Commands added while running -----
    // Each Map method returns a handle: dispose it to remove the handler again.
    // A server's own handler wins over one for every server, and both win over attribute-based handlers with the same name.
    // Handlers run in raw mode too: raw mode parses interactions, and nothing else, into typed objects.

    /// <summary>
    /// Runs a handler for a slash command in every server. The path is the command's name, plus its group
    /// and subcommand if it has them: "ping", "mod ban" or "mod user ban".
    /// Like attribute commands, it is deferred first unless autoDefer is false; set it to false to show a modal.
    /// Register the command itself with <see cref="SetGuildCommandsAsync"/> or as a global command.
    /// Example: bot.MapCommand("ping", async (ctx, ct) => await ctx.FollowupAsync("Pong!"));
    /// </summary>
    public IDisposable MapCommand(string path, Func<InteractionContext, CancellationToken, ValueTask> handler, bool autoDefer = true, bool ephemeral = false, IReadOnlyList<CommandCheck>? checks = null)
        => _runtimeCommands.MapCommand(0, path, ToCommandHandler(handler, autoDefer, ephemeral, checks));

    /// <summary>
    /// Runs a handler for a slash command in one server only. See <see cref="MapCommand"/>.
    /// Example: using IDisposable map = bot.MapGuildCommand(guildId, "rules", async (ctx, ct) => await ctx.FollowupAsync("Be kind."));
    /// </summary>
    public IDisposable MapGuildCommand(ulong guildId, string path, Func<InteractionContext, CancellationToken, ValueTask> handler, bool autoDefer = true, bool ephemeral = false, IReadOnlyList<CommandCheck>? checks = null)
        => _runtimeCommands.MapCommand(RealGuild(guildId), path, ToCommandHandler(handler, autoDefer, ephemeral, checks));

    /// <summary>
    /// Runs a handler for a user-menu or message-menu command (right-click menu) in every server, found by its kind and
    /// name: Discord keeps names per kind, so a user menu, a message menu and a slash command may share a name and
    /// each has its own handler. The clicked user or message is in ctx.
    /// Example: bot.MapMenuCommand(MenuCommandType.User, "Report", async (ctx, ct) => await ctx.FollowupAsync("Reported."));
    /// </summary>
    public IDisposable MapMenuCommand(MenuCommandType type, string name, Func<InteractionContext, CancellationToken, ValueTask> handler, bool autoDefer = true, bool ephemeral = false, IReadOnlyList<CommandCheck>? checks = null)
        => _runtimeCommands.MapMenu(0, type, name, ToCommandHandler(handler, autoDefer, ephemeral, checks));

    /// <summary>Runs a handler for a user-menu or message-menu command in one server only. See <see cref="MapMenuCommand"/>.</summary>
    public IDisposable MapGuildMenuCommand(ulong guildId, MenuCommandType type, string name, Func<InteractionContext, CancellationToken, ValueTask> handler, bool autoDefer = true, bool ephemeral = false, IReadOnlyList<CommandCheck>? checks = null)
        => _runtimeCommands.MapMenu(RealGuild(guildId), type, name, ToCommandHandler(handler, autoDefer, ephemeral, checks));

    /// <summary>
    /// Suggests values while the user types in an option marked for autocomplete, in every server.
    /// Return up to 25 choices; the library sends the first 25.
    /// Example: bot.MapAutocomplete("color", "name", (ctx, ct) => ValueTask.FromResult&lt;IEnumerable&lt;CommandChoice&gt;&gt;([CommandChoice.Create("Red", "red")]));
    /// </summary>
    public IDisposable MapAutocomplete(string path, string option, Func<InteractionContext, CancellationToken, ValueTask<IEnumerable<CommandChoice>>> handler)
        => _runtimeCommands.MapAutocomplete(0, path, option, ToAutocompleteHandler(handler));

    /// <summary>Suggests values for an autocomplete option in one server only. See <see cref="MapAutocomplete"/>.</summary>
    public IDisposable MapGuildAutocomplete(ulong guildId, string path, string option, Func<InteractionContext, CancellationToken, ValueTask<IEnumerable<CommandChoice>>> handler)
        => _runtimeCommands.MapAutocomplete(RealGuild(guildId), path, option, ToAutocompleteHandler(handler));

    /// <summary>
    /// Runs a handler for buttons, select menus and modals whose custom ID starts with the prefix, in every server.
    /// The longest matching prefix wins. Unless autoDefer is false, everything is acknowledged first: buttons, select
    /// menus and modals opened from a message's button or menu get a deferred update of that message, and modals opened
    /// from a command get a "thinking" reply the handler's answer replaces. With ephemeral, all of them get a private
    /// "thinking" reply. A prefix is at most 100 characters, Discord's longest custom ID, and can't start with "sdn~":
    /// the library's own interactive buttons use those.
    /// Example: bot.MapComponent("vote:", async (ctx, ct) => await ctx.FollowupAsync("Counted!", ephemeral: true));
    /// </summary>
    public IDisposable MapComponent(string customIdPrefix, Func<InteractionContext, CancellationToken, ValueTask> handler, bool autoDefer = true, bool ephemeral = false, IReadOnlyList<CommandCheck>? checks = null)
        => _runtimeCommands.MapComponent(0, customIdPrefix, ToComponentHandler(customIdPrefix, handler, autoDefer, ephemeral, checks));

    /// <summary>Runs a handler for buttons, select menus and modals in one server only. See <see cref="MapComponent"/>.</summary>
    public IDisposable MapGuildComponent(ulong guildId, string customIdPrefix, Func<InteractionContext, CancellationToken, ValueTask> handler, bool autoDefer = true, bool ephemeral = false, IReadOnlyList<CommandCheck>? checks = null)
        => _runtimeCommands.MapComponent(RealGuild(guildId), customIdPrefix, ToComponentHandler(customIdPrefix, handler, autoDefer, ephemeral, checks));

    /// <summary>
    /// Removes every handler mapped for one server, for example when the bot leaves it.
    /// Handlers for every server stay. Returns how many were removed.
    /// </summary>
    public int UnmapGuild(ulong guildId) => _runtimeCommands.RemoveServer(RealGuild(guildId));

    /// <summary>
    /// Replaces all of this bot's commands in one server with these, in one call. Commands not in the list are removed there.
    /// With includeGenerated, the attribute-based commands are sent too, so they aren't removed; names must not repeat.
    /// Changes show in the server at once. Build definitions with <see cref="CommandBuilder"/>.
    /// Example: await bot.SetGuildCommandsAsync(guildId, [CommandBuilder.Slash("rules", "Shows the rules").Build()]);
    /// </summary>
    public async Task SetGuildCommandsAsync(ulong guildId, IEnumerable<ApplicationCommandDefinition> commands, bool includeGenerated = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commands);
        List<ApplicationCommandDefinition> all = [];
        foreach (ApplicationCommandDefinition command in commands)
            all.Add(command ?? throw new ArgumentException("The list contains a null command.", nameof(commands)));

        // With includeGenerated, the attribute commands meant for this server are sent too
        await _commandRegistry.SetCustomAsync(RealGuild(guildId), all.ToArray(), includeGenerated, ct).ConfigureAwait(false);
    }

    /// <summary>Removes all of this bot's commands from one server. Global commands are not affected.</summary>
    public async Task ClearGuildCommandsAsync(ulong guildId, CancellationToken ct = default)
    {
        await _commandRegistry.SetCustomAsync(RealGuild(guildId), [], includeGenerated: false, ct).ConfigureAwait(false);
    }

    private static ulong RealGuild(ulong guildId)
        => guildId != 0 ? guildId : throw new ArgumentOutOfRangeException(nameof(guildId), "A server ID can't be 0.");

    private CommandHandler ToCommandHandler(Func<InteractionContext, CancellationToken, ValueTask> handler, bool autoDefer, bool ephemeral, IReadOnlyList<CommandCheck>? checks)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new CommandHandler(true, autoDefer, ephemeral, handler, checks);
    }

    private AutocompleteHandler ToAutocompleteHandler(Func<InteractionContext, CancellationToken, ValueTask<IEnumerable<CommandChoice>>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new AutocompleteHandler(handler);
    }

    private ComponentHandler ToComponentHandler(string prefix, Func<InteractionContext, CancellationToken, ValueTask> handler, bool autoDefer, bool ephemeral, IReadOnlyList<CommandCheck>? checks)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new ComponentHandler(prefix, true, true, autoDefer, ephemeral, handler, checks);
    }

    // ----- Convenience REST APIs -----

    /// <summary>
    /// Sends a simple message to a channel with optional embed.
    /// Example: await bot.SendMessageAsync(channelId, "Hello world!");
    /// </summary>
    public Task<DiscordMessage?> SendMessageAsync(string channelId, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
    {
        RestRoute.CheckId(channelId);
        CreateMessageRequest payload = new()
        {
            content = content,
            embeds = embed is null ? null : [embed.Build()]
        };
        return _rest.PostAsync<DiscordMessage>($"/channels/{channelId}/messages", payload, ct);
    }

    /// <summary>
    /// Sends a simple message to a channel with optional embed.
    /// </summary>
    public Task<DiscordMessage?> SendMessageAsync(ulong channelId, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
        => SendMessageAsync(channelId.ToString(CultureInfo.InvariantCulture), content, embed, ct);

    /// <summary>
    /// Sends a simple message to a channel with optional embed.
    /// </summary>
    public Task<DiscordMessage?> SendMessageAsync(DiscordChannel channel, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
        => SendMessageAsync(channel.Id, content, embed, ct);

    /// <summary>
    /// Sends a message using a MessageBuilder.
    /// </summary>
    public Task<DiscordMessage?> SendMessageAsync(string channelId, MessageBuilder builder, CancellationToken ct = default)
    {
        RestRoute.CheckId(channelId);
        MessagePayload payload = builder.Build();
        var files = builder.GetFiles();

        // Forum posts are new threads, which have their own route
        if (payload.thread_name is not null)
        {
            return PostForumThreadAsync(channelId, payload.thread_name, payload, files, null, ct);
        }

        CreateMessageRequest request = new()
        {
            content = payload.content,
            embeds = payload.embeds,
            components = payload.components,
            allowed_mentions = payload.allowed_mentions,
            attachments = payload.attachments,
            message_reference = payload.message_reference,
            poll = payload.poll,
            flags = payload.flags
        };

        // If there are files, use multipart upload
        if (files is not null && files.Count > 0)
        {
            return _rest.PostMultipartAsync<DiscordMessage>($"/channels/{channelId}/messages", request, files, ct);
        }

        return _rest.PostAsync<DiscordMessage>($"/channels/{channelId}/messages", request, ct);
    }

    /// <summary>
    /// Sends a message using a MessageBuilder.
    /// </summary>
    public Task<DiscordMessage?> SendMessageAsync(ulong channelId, MessageBuilder builder, CancellationToken ct = default)
        => SendMessageAsync(channelId.ToString(CultureInfo.InvariantCulture), builder, ct);

    /// <summary>
    /// Sends a message using a MessageBuilder.
    /// </summary>
    public Task<DiscordMessage?> SendMessageAsync(DiscordChannel channel, MessageBuilder builder, CancellationToken ct = default)
        => SendMessageAsync(channel.Id, builder, ct);

    /// <summary>
    /// Sends a message with a single attachment.
    /// </summary>
    public Task<DiscordMessage?> SendAttachmentAsync(string channelId, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default)
    {
        RestRoute.CheckId(channelId);
        CreateMessageRequest payload = new()
        {
            content = content,
            embeds = embed is null ? null : [embed.Build()],
            attachments = [new AttachmentReference(0, fileName)]
        };
        return _rest.PostMultipartAsync<DiscordMessage>($"/channels/{channelId}/messages", payload, (fileName, data), ct);
    }

    /// <summary>
    /// Sends a message with a single attachment.
    /// </summary>
    public Task<DiscordMessage?> SendAttachmentAsync(ulong channelId, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default)
        => SendAttachmentAsync(channelId.ToString(CultureInfo.InvariantCulture), content, fileName, data, embed, ct);

    /// <summary>
    /// Sends a message with a single attachment.
    /// </summary>
    public Task<DiscordMessage?> SendAttachmentAsync(DiscordChannel channel, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default)
        => SendAttachmentAsync(channel.Id, content, fileName, data, embed, ct);

    /// <summary>
    /// Gets a guild by id.
    /// A server this process doesn't run (its shard belongs to another worker, or to another process of a
    /// <c>WithSharding(id, total)</c> setup) is always read from Discord and never kept: no event of it reaches this process
    /// to refresh or remove a cached copy. A distributed coordinator runs no shard, and a worker none before its first
    /// shard exists, so they keep no server either.
    /// Example: var guild = await bot.GetGuildAsync(guildId);
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the guild from cache first (default: true), for a server this process runs. If false, always fetches from Discord API.</param>
    public async ValueTask<DiscordGuild?> GetGuildAsync(string guildId, CancellationToken ct = default, bool useCache = true)
    {
        RestRoute.CheckId(guildId);
        bool parsed = ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id);
        if (useCache && parsed && RunsShardOf(id) && _cache.TryGetGuild(id, out DiscordGuild cachedGuild))
            return cachedGuild;
        long removals = _cache.RemovalStamp;
        long changes = ChangeStampOf(guildId);
        var guild = await _rest.GetAsync<DiscordGuild>($"/guilds/{guildId}", ct).ConfigureAwait(false);
        if (guild is null) return null;
        // Decided again after the wait: the shard may have stopped meanwhile, a server removed meanwhile stays removed, and an
        // event of the server meanwhile (GUILD_UPDATE, a role event) is newer than the answer, which then isn't stored. A server
        // that isn't kept is bound with its roles' Guild set, as a kept one is.
        return parsed && RunsShardOf(id) ? _cache.UpsertRestGuild(guild, removals, changes) : _cache.BindUnstored(guild);
    }

    /// <summary>
    /// Gets a guild by id.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the guild from cache first (default: true). If false, always fetches from Discord API.</param>
    public ValueTask<DiscordGuild?> GetGuildAsync(ulong guildId, CancellationToken ct = default, bool useCache = true)
        => GetGuildAsync(guildId.ToString(CultureInfo.InvariantCulture), ct, useCache);

    /// <summary>
    /// Gets channels of a guild.
    /// The cache is used and refreshed only for a server this process runs (and has cached); for any other server the
    /// channels are always read from Discord and never kept.
    /// Example: var channels = await bot.GetGuildChannelsAsync(guildId);
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve channels from cache first (default: true), for a server this process runs. If false, always fetches from Discord API.</param>
    public async ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(string guildId, CancellationToken ct = default, bool useCache = true)
    {
        RestRoute.CheckId(guildId);
        bool parsed = ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id);
        if (useCache && parsed && RunsShardOf(id))
        {
            var cached = _cache.GetLiveChannels(id);
            if (cached != null && cached.Count > 0)
                return cached;
        }

        long changes = parsed ? _cache.ChangeStamp(id) : 0;
        var result = await _rest.GetAsync<DiscordChannel[]>($"/guilds/{guildId}/channels", ct).ConfigureAwait(false);
        // Update cache with fresh data, if the server is still one this process runs (and cached: the cache checks), and
        // no event changed its channels, roles or members meanwhile: the list is then older than the event
        if (result != null && parsed && RunsShardOf(id))
            _cache.SetChannelsFromRest(id, result, changes);
        return result ?? [];
    }

    /// <summary>
    /// Gets channels of a guild.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve channels from cache first (default: true). If false, always fetches from Discord API.</param>
    public ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(ulong guildId, CancellationToken ct = default, bool useCache = true)
        => GetGuildChannelsAsync(guildId.ToString(CultureInfo.InvariantCulture), ct, useCache);

    /// <summary>
    /// Gets channels of a guild.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve channels from cache first (default: true). If false, always fetches from Discord API.</param>
    public ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(DiscordGuild guild, CancellationToken ct = default, bool useCache = true)
        => GetGuildChannelsAsync(guild.Id, ct, useCache);

    /// <summary>
    /// Gets roles of a guild.
    /// The cache is used and refreshed only for a server this process runs (and has cached); for any other server the
    /// roles are always read from Discord and never kept.
    /// Example: var roles = await bot.GetGuildRolesAsync(guildId);
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve roles from cache first (default: true), for a server this process runs. If false, always fetches from Discord API.</param>
    public async ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(string guildId, CancellationToken ct = default, bool useCache = true)
    {
        RestRoute.CheckId(guildId);
        if (useCache && ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && RunsShardOf(id) && _cache.TryGetGuild(id, out DiscordGuild guild) && guild.Roles != null && guild.Roles.Length > 0)
        {
            return guild.Roles;
        }

        long changes = ChangeStampOf(guildId);
        var result = await _rest.GetAsync<DiscordRole[]>($"/guilds/{guildId}/roles", ct).ConfigureAwait(false);
        if (result != null)
        {
            foreach (var role in result)
            {
                AttachRoleToGuild(role, guildId, changes);
            }
        }
        return result ?? [];
    }

    /// <summary>The cache's change stamp of a server (see <see cref="EntityCache.ChangeStamp"/>), read before a REST call; 0 for an ID that isn't a number.</summary>
    private long ChangeStampOf(string guildId)
        => ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? _cache.ChangeStamp(id) : 0;

    /// <summary>
    /// Discord's role payloads don't name their guild, so set it here and refresh the cache. The cached server is the
    /// role's Guild; without one the role gets an empty stand-in server bound to this bot, so its helpers act through this
    /// bot. Nothing is kept for a server this process doesn't run (no event of it would refresh it), nor when an event
    /// changed the server's channels, roles or members since <paramref name="changes"/> was read (the role may be one the
    /// event deleted). Raw mode keeps no cache and gives no entity a Guild, so the role's Guild stays unset there.
    /// </summary>
    private DiscordRole? AttachRoleToGuild(DiscordRole? role, string guildId, long changes)
    {
        if (role is null || _cache.Disabled || !ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id))
            return role;

        if (!RunsShardOf(id))
        {
            role.Guild = ContextOperations.Bind(new DiscordGuild { Id = id, Name = string.Empty });
            return role;
        }

        role.Guild = _cache.TryGetGuild(id, out DiscordGuild guild) ? guild : ContextOperations.Bind(new DiscordGuild { Id = id, Name = string.Empty });
        _cache.UpsertRestRole(id, role, changes);
        return role;
    }

    /// <summary>
    /// Gets roles of a guild.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve roles from cache first (default: true). If false, always fetches from Discord API.</param>
    public ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(ulong guildId, CancellationToken ct = default, bool useCache = true)
        => GetGuildRolesAsync(guildId.ToString(CultureInfo.InvariantCulture), ct, useCache);

    /// <summary>
    /// Gets roles of a guild.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve roles from cache first (default: true). If false, always fetches from Discord API.</param>
    public ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(DiscordGuild guild, CancellationToken ct = default, bool useCache = true)
        => GetGuildRolesAsync(guild.Id, ct, useCache);

    /// <summary>
    /// Lists members of a guild with pagination support. <paramref name="after"/> is the ID of the last member of the page
    /// before (digits only; 0 is allowed, as in Discord's default). Each member's Guild is set from the cache, or read from
    /// Discord when it isn't cached (not in raw mode, which keeps no cache); a failure of that read doesn't lose the page.
    /// Example: var members = await bot.ListGuildMembersAsync(guildId, limit: 100);
    /// </summary>
    public async Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(string guildId, int limit = 1000, string? after = null, CancellationToken ct = default)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        string route = $"/guilds/{RestRoute.CheckId(guildId)}/members?limit={limit}" + (after is null ? string.Empty : $"&after={RestRoute.CheckCursor(after)}");
        var result = await _rest.GetAsync<DiscordMember[]>(route, ct).ConfigureAwait(false);

        if (result is null || result.Length == 0) return [];

        // Get guild from cache or API to populate Guild property on members
        DiscordGuild? guild = null;
        if (_cache is not null && _cache.TryGetGuild(ulong.Parse(guildId, CultureInfo.InvariantCulture), out var cachedGuild))
        {
            guild = cachedGuild;
        }
        else if (_cache?.Disabled != true)
        {
            // Only Guild on the members needs it: the page that was read isn't lost when this call fails
            try
            {
                guild = await GetGuildAsync(guildId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Log(LogLevel.Warning, $"Couldn't read server {guildId} to set it on its members: {LogText.Body(ex.Message)}");
            }
        }
        // Raw mode keeps no cache, so the fetch would cost a large REST call per page and only fill Guild:
        // the members come back without it, as every other entity does there

        // Populate Guild property on each member (Discord API doesn't return this)
        if (guild is not null)
        {
            foreach (var member in result)
            {
                member.Guild = guild;
            }
        }

        return result;
    }

    public Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(ulong guildId, int limit = 1000, string? after = null, CancellationToken ct = default)
        => ListGuildMembersAsync(guildId.ToString(CultureInfo.InvariantCulture), limit, after, ct);

    public Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(DiscordGuild guild, int limit = 1000, string? after = null, CancellationToken ct = default)
        => ListGuildMembersAsync(guild.Id, limit, after, ct);

    /// <summary>
    /// Sets or updates a channel permission overwrite for a role or member.
    /// Example: await bot.SetChannelPermissionAsync(channelId, roleId, 0, allow: 1024, deny: 0);
    /// </summary>
    /// <param name="channelId">Channel ID</param>
    /// <param name="targetId">Role ID or User ID</param>
    /// <param name="type">0 = role, 1 = member</param>
    /// <param name="allow">Permission bits to allow (as ulong)</param>
    /// <param name="deny">Permission bits to deny (as ulong)</param>
    /// <param name="ct">Cancellation token</param>
    public Task SetChannelPermissionAsync(string channelId, string targetId, int type, ulong allow, ulong deny, CancellationToken ct = default)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(targetId);
        var payload = new ChannelPermissionOverrideRequest { type = type, allow = allow.ToString(CultureInfo.InvariantCulture), deny = deny.ToString(CultureInfo.InvariantCulture) };
        return _rest.PutChannelPermissionAsync(channelId, targetId, payload, ct);
    }

    /// <summary>
    /// Deletes a channel permission overwrite.
    /// </summary>
    public Task DeleteChannelPermissionAsync(string channelId, string overwriteId, CancellationToken ct = default)
        => _rest.DeleteChannelPermissionAsync(channelId, overwriteId, ct);

    /// <summary>
    /// Creates a new role in a guild.
    /// </summary>
    /// <param name="guildId">Guild ID</param>
    /// <param name="name">Role name</param>
    /// <param name="permissions">Permission bits (as ulong)</param>
    /// <param name="color">Role color (RGB integer)</param>
    /// <param name="hoist">Whether to display role separately in sidebar</param>
    /// <param name="mentionable">Whether role is mentionable</param>
    /// <param name="ct">Cancellation token</param>
    public async Task<DiscordRole?> CreateRoleAsync(string guildId, string? name = null, ulong? permissions = null, int? color = null, bool? hoist = null, bool? mentionable = null, CancellationToken ct = default)
    {
        var payload = new CreateGuildRoleRequest
        {
            name = name,
            permissions = permissions?.ToString(CultureInfo.InvariantCulture),
            color = color,
            hoist = hoist,
            mentionable = mentionable
        };
        long changes = ChangeStampOf(guildId);
        DiscordRole? role = await _rest.PostGuildRoleAsync<DiscordRole>(guildId, payload, ct).ConfigureAwait(false);
        return AttachRoleToGuild(role, guildId, changes);
    }

    /// <summary>
    /// Creates a new role in a guild.
    /// Example: await bot.CreateRoleAsync(guildId, "Moderator", permissions: 8);
    /// </summary>
    public Task<DiscordRole?> CreateRoleAsync(ulong guildId, string? name = null, ulong? permissions = null, int? color = null, bool? hoist = null, bool? mentionable = null, CancellationToken ct = default)
        => CreateRoleAsync(guildId.ToString(CultureInfo.InvariantCulture), name, permissions, color, hoist, mentionable, ct);

    /// <summary>
    /// Modifies a role in a guild.
    /// </summary>
    public async Task<DiscordRole?> ModifyRoleAsync(string guildId, string roleId, string? name = null, ulong? permissions = null, int? color = null, bool? hoist = null, bool? mentionable = null, CancellationToken ct = default)
    {
        var payload = new CreateGuildRoleRequest
        {
            name = name,
            permissions = permissions?.ToString(CultureInfo.InvariantCulture),
            color = color,
            hoist = hoist,
            mentionable = mentionable
        };
        long changes = ChangeStampOf(guildId);
        DiscordRole? role = await _rest.PatchGuildRoleAsync<DiscordRole>(guildId, roleId, payload, ct).ConfigureAwait(false);
        return AttachRoleToGuild(role, guildId, changes);
    }

    /// <summary>
    /// Modifies a role in a guild.
    /// Example: await bot.ModifyRoleAsync(guildId, roleId, name: "Admin");
    /// </summary>
    public Task<DiscordRole?> ModifyRoleAsync(ulong guildId, ulong roleId, string? name = null, ulong? permissions = null, int? color = null, bool? hoist = null, bool? mentionable = null, CancellationToken ct = default)
        => ModifyRoleAsync(guildId.ToString(CultureInfo.InvariantCulture), roleId.ToString(CultureInfo.InvariantCulture), name, permissions, color, hoist, mentionable, ct);

    /// <summary>
    /// Moves several channels in one request. Requires the Manage Channels permission.
    /// Discord allows only one entry per request to change a channel's category: into another category, or out of its
    /// category with ParentId ChannelPosition.NoCategory. <paramref name="reason"/> goes to the server's audit log.
    /// Example: await bot.ModifyChannelPositionsAsync(guildId, [new ChannelPosition(rulesId, Position: 0), new ChannelPosition(chatId, Position: 1)]);
    /// </summary>
    public Task ModifyChannelPositionsAsync(ulong guildId, IEnumerable<ChannelPosition> positions, CancellationToken ct = default, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ChannelPosition[] entries = [.. positions];
        if (entries.Length == 0)
            throw new ArgumentException("Provide at least one channel.", nameof(positions));
        if (Array.Exists(entries, static p => p is null))
            throw new ArgumentException("A channel position is null.", nameof(positions));
        if (entries.Count(static p => p.ParentId is not null) > 1)
            throw new ArgumentException("Discord allows only one channel per request to change its category.", nameof(positions));

        // Written by hand: parent_id is sent as null to take a channel out of its category and left out to keep it,
        // which the serializer's options (nulls left out) can't express
        System.Buffers.ArrayBufferWriter<byte> body = new();
        using (Utf8JsonWriter writer = new(body))
        {
            writer.WriteStartArray();
            foreach (ChannelPosition p in entries)
            {
                writer.WriteStartObject();
                writer.WriteString("id", p.ChannelId.ToString(CultureInfo.InvariantCulture));
                if (p.Position is { } position) writer.WriteNumber("position", position);
                if (p.LockPermissions is { } lockPermissions) writer.WriteBoolean("lock_permissions", lockPermissions);
                if (p.ParentId == ChannelPosition.NoCategory) writer.WriteNull("parent_id");
                else if (p.ParentId is { } parent) writer.WriteString("parent_id", parent.ToString(CultureInfo.InvariantCulture));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        return _rest.PatchJsonAsync($"/guilds/{guildId.ToString(CultureInfo.InvariantCulture)}/channels", body.WrittenMemory, ct, reason);
    }

    /// <summary>
    /// Moves several roles in one request and returns all of the guild's roles. Requires the Manage Roles permission.
    /// <paramref name="reason"/> goes to the server's audit log.
    /// Example: var roles = await bot.ModifyRolePositionsAsync(guildId, [new RolePosition(modId, 5), new RolePosition(memberId, 4)]);
    /// </summary>
    public async Task<IReadOnlyList<DiscordRole>> ModifyRolePositionsAsync(ulong guildId, IEnumerable<RolePosition> positions, CancellationToken ct = default, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(positions);
        RolePosition[] entries = [.. positions];
        if (entries.Length == 0)
            throw new ArgumentException("Provide at least one role.", nameof(positions));
        if (Array.Exists(entries, static p => p is null))
            throw new ArgumentException("A role position is null.", nameof(positions));
        RolePositionRequest[] payload = entries.Select(static p => new RolePositionRequest
        {
            id = p.RoleId.ToString(CultureInfo.InvariantCulture),
            position = p.Position
        }).ToArray();

        string id = guildId.ToString(CultureInfo.InvariantCulture);
        long changes = ChangeStampOf(id);
        DiscordRole[]? roles = await _rest.PatchAsync<DiscordRole[]>($"/guilds/{id}/roles", payload, ct, reason).ConfigureAwait(false);
        if (roles is null) return [];
        foreach (DiscordRole role in roles)
            AttachRoleToGuild(role, id, changes);
        return roles;
    }

    /// <summary>
    /// Deletes a role from a guild.
    /// </summary>
    public Task DeleteRoleAsync(string guildId, string roleId, CancellationToken ct = default)
        => _rest.DeleteGuildRoleAsync(guildId, roleId, ct);

    /// <summary>
    /// Deletes a role from a guild.
    /// Example: await bot.DeleteRoleAsync(guildId, roleId);
    /// </summary>
    public Task DeleteRoleAsync(ulong guildId, ulong roleId, CancellationToken ct = default)
        => _rest.DeleteGuildRoleAsync(guildId.ToString(CultureInfo.InvariantCulture), roleId.ToString(CultureInfo.InvariantCulture), ct);

    /// <summary>
    /// Creates a new channel in a guild.
    /// </summary>
    /// <param name="guildId">Guild ID</param>
    /// <param name="name">Channel name</param>
    /// <param name="type">Channel type</param>
    /// <param name="parentId">Parent category ID (optional)</param>
    /// <param name="permissionOverwrites">Permission overwrites (optional)</param>
    /// <param name="ct">Cancellation token</param>
    public Task<DiscordChannel?> CreateChannelAsync(string guildId, string name, Entities.ChannelType type, string? parentId = null, ChannelPermissionOverwrite[]? permissionOverwrites = null, CancellationToken ct = default)
    {
        var payload = new CreateGuildChannelRequest
        {
            name = name,
            type = (int)type,
            parent_id = parentId,
            permission_overwrites = permissionOverwrites
        };
        return _rest.PostGuildChannelAsync<DiscordChannel>(guildId, payload, ct);
    }

    /// <summary>
    /// Creates a new channel in a guild.
    /// Example: await bot.CreateChannelAsync(guildId, "general", ChannelType.GuildText);
    /// </summary>
    public Task<DiscordChannel?> CreateChannelAsync(ulong guildId, string name, Entities.ChannelType type, ulong? parentId = null, ChannelPermissionOverwrite[]? permissionOverwrites = null, CancellationToken ct = default)
        => CreateChannelAsync(guildId.ToString(CultureInfo.InvariantCulture), name, type, parentId?.ToString(CultureInfo.InvariantCulture), permissionOverwrites, ct);

    /// <summary>
    /// Creates a new text channel in a guild.
    /// </summary>
    public Task<DiscordChannel?> CreateTextChannelAsync(string guildId, string name, string? parentId = null, CancellationToken ct = default)
        => CreateChannelAsync(guildId, name, ChannelType.GuildText, parentId, ct: ct);

    /// <summary>
    /// Creates a new voice channel in a guild.
    /// </summary>
    public Task<DiscordChannel?> CreateVoiceChannelAsync(string guildId, string name, string? parentId = null, CancellationToken ct = default)
        => CreateChannelAsync(guildId, name, ChannelType.GuildVoice, parentId, ct: ct);

    /// <summary>
    /// Creates a new category channel in a guild.
    /// </summary>
    public Task<DiscordChannel?> CreateCategoryAsync(string guildId, string name, CancellationToken ct = default)
        => CreateChannelAsync(guildId, name, ChannelType.GuildCategory, ct: ct);

    /// <summary>
    /// Modifies a channel.
    /// </summary>
    public Task<DiscordChannel?> ModifyChannelAsync(string channelId, string? name = null, int? type = null, string? parentId = null, int? position = null, string? topic = null, bool? nsfw = null, int? bitrate = null, int? userLimit = null, int? rateLimitPerUser = null, CancellationToken ct = default)
    {
        var payload = new ModifyChannelRequest
        {
            name = name,
            type = type,
            parent_id = parentId,
            position = position,
            topic = topic,
            nsfw = nsfw,
            bitrate = bitrate,
            user_limit = userLimit,
            rate_limit_per_user = rateLimitPerUser
        };
        return _rest.PatchChannelAsync<DiscordChannel>(channelId, payload, ct);
    }

    /// <summary>
    /// Modifies a channel.
    /// Example: await bot.ModifyChannelAsync(channelId, name: "new-name");
    /// </summary>
    public Task<DiscordChannel?> ModifyChannelAsync(ulong channelId, string? name = null, int? type = null, ulong? parentId = null, int? position = null, string? topic = null, bool? nsfw = null, int? bitrate = null, int? userLimit = null, int? rateLimitPerUser = null, CancellationToken ct = default)
        => ModifyChannelAsync(channelId.ToString(CultureInfo.InvariantCulture), name, type, parentId?.ToString(CultureInfo.InvariantCulture), position, topic, nsfw, bitrate, userLimit, rateLimitPerUser, ct);

    /// <summary>
    /// Deletes a channel.
    /// </summary>
    public Task DeleteChannelAsync(string channelId, CancellationToken ct = default)
        => _rest.DeleteChannelAsync(channelId, ct);

    /// <summary>
    /// Deletes a channel.
    /// Example: await bot.DeleteChannelAsync(channelId);
    /// </summary>
    public Task DeleteChannelAsync(ulong channelId, CancellationToken ct = default)
        => _rest.DeleteChannelAsync(channelId.ToString(CultureInfo.InvariantCulture), ct);

    // ---- Message management ----

    /// <summary>
    /// Gets a specific message from a channel.
    /// Example: var message = await bot.GetMessageAsync(channelId, messageId);
    /// </summary>
    public Task<DiscordMessage?> GetMessageAsync(string channelId, string messageId, CancellationToken ct = default)
        => _rest.GetChannelMessageAsync<DiscordMessage>(channelId, messageId, ct);

    /// <summary>
    /// Gets recent messages from a channel (up to 100).
    /// Example: foreach (var msg in await bot.GetMessagesAsync(channelId, limit: 50)) { }
    /// </summary>
    /// <param name="channelId">Channel ID</param>
    /// <param name="limit">Number of messages to retrieve (1-100, default 50)</param>
    /// <param name="before">Get messages before this message ID</param>
    /// <param name="after">Get messages after this message ID</param>
    public async Task<IEnumerable<DiscordMessage>> GetMessagesAsync(string channelId, int limit = 50, string? before = null, string? after = null, CancellationToken ct = default)
    {
        if (limit is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be between 1 and 100");

        var result = await _rest.GetChannelMessagesAsync<DiscordMessage[]>(channelId, limit, before, after, ct).ConfigureAwait(false);
        return result ?? [];
    }

    /// <summary>
    /// Gets recent messages from a channel (up to 100).
    /// Example: foreach (var msg in await bot.GetMessagesAsync(channelId, limit: 50)) { }
    /// </summary>
    public Task<IEnumerable<DiscordMessage>> GetMessagesAsync(ulong channelId, int limit = 50, ulong? before = null, ulong? after = null, CancellationToken ct = default)
        => GetMessagesAsync(channelId.ToString(CultureInfo.InvariantCulture), limit, before?.ToString(CultureInfo.InvariantCulture), after?.ToString(CultureInfo.InvariantCulture), ct);

    /// <summary>
    /// Edits a message. Only works on messages sent by the bot.
    /// Example: await bot.EditMessageAsync(channelId, messageId, "Updated content");
    /// </summary>
    public Task<DiscordMessage?> EditMessageAsync(string channelId, string messageId, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
    {
        var payload = new EditMessageRequest
        {
            content = content,
            embeds = embed is null ? null : new[] { embed.Build() }
        };
        return _rest.PatchMessageAsync<DiscordMessage>(channelId, messageId, payload, ct);
    }

    /// <summary>
    /// Edits a message. Only works on messages sent by the bot.
    /// Example: await bot.EditMessageAsync(channelId, messageId, "Updated content");
    /// </summary>
    public Task<DiscordMessage?> EditMessageAsync(ulong channelId, ulong messageId, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
        => EditMessageAsync(channelId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture), content, embed, ct);

    /// <summary>
    /// Edits a message using a MessageBuilder. Supports file attachments, embeds, and components.
    /// The builder's mention settings (WithNoMentions, WithMention and the rest) and its flags (such as Components V2)
    /// go with the edit; without mention settings Discord parses the new text with its default allowances.
    /// Only works on messages sent by the bot.
    /// Example: await bot.EditMessageAsync(channelId, messageId, new MessageBuilder().WithContent("Updated").AddFile("chart.png", bytes));
    /// </summary>
    public async Task<DiscordMessage?> EditMessageAsync(ulong channelId, ulong messageId, MessageBuilder builder, CancellationToken ct = default)
    {
        MessagePayload payload = builder.Build();
        var files = builder.GetFiles();
        bool hasFiles = files is not null && files.Count > 0;

        if (hasFiles)
        {
            var request = new EditMessageRequest
            {
                content = payload.content,
                embeds = payload.embeds,
                components = payload.components,
                attachments = payload.attachments,
                allowed_mentions = payload.allowed_mentions,
                flags = payload.flags
            };
            return await _rest.PatchMultipartAsync<DiscordMessage>(
                $"/channels/{channelId}/messages/{messageId}", request, files!, ct).ConfigureAwait(false);
        }

        var editPayload = new EditMessageRequest
        {
            content = payload.content,
            embeds = payload.embeds,
            components = payload.components,
            attachments = payload.attachments,
            allowed_mentions = payload.allowed_mentions,
            flags = payload.flags
        };
        return await _rest.PatchMessageAsync<DiscordMessage>(
            channelId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture), editPayload, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a message. Requires appropriate permissions.
    /// Example: await bot.DeleteMessageAsync(channelId, messageId);
    /// </summary>
    public Task DeleteMessageAsync(string channelId, string messageId, CancellationToken ct = default)
        => _rest.DeleteMessageAsync(channelId, messageId, ct);

    /// <summary>
    /// Deletes many messages in a channel with as few requests as possible.
    /// Duplicate IDs are removed, and any number of IDs is sent in batches of 100, Discord's bulk delete limit.
    /// Discord can't bulk delete messages older than 2 weeks: those are left alone and listed in the result's TooOld.
    /// Messages within a minute of that limit are treated as too old too, to allow for clock differences.
    /// A single remaining message is deleted on its own. Batches are sent in order, and an error stops the rest:
    /// if earlier batches already deleted messages, a <see cref="BulkOperationException{TResult}"/> says which were
    /// deleted and which weren't: the batch that failed (or was cancelled) and the ones after it. The same exception
    /// reports a cancellation after the first batch.
    /// Example: BulkDeleteResult result = await bot.BulkDeleteMessagesAsync(channelId, new[] { msgId1, msgId2, msgId3 });
    /// </summary>
    public async Task<BulkDeleteResult> BulkDeleteMessagesAsync(string channelId, string[] messageIds, CancellationToken ct = default)
    {
        RestRoute.CheckId(channelId);
        ArgumentNullException.ThrowIfNull(messageIds);
        // Bulk work waits behind calls people are waiting for
        using IDisposable priority = Traffic.UsePriority(RestPriority.Low);

        // Discord rejects the whole request if one message is too old, so the cutoff keeps a minute in hand
        // for clock differences and the time the request takes.
        long cutoffMs = (_time.GetUtcNow() - MaxBulkDeleteAge + TimeSpan.FromMinutes(1)).ToUnixTimeMilliseconds();
        List<ulong> recent = [];
        List<ulong> tooOld = [];
        HashSet<ulong> seen = [];
        foreach (string text in messageIds)
        {
            if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id))
                throw new ArgumentException($"'{text}' isn't a message ID.", nameof(messageIds));
            if (!seen.Add(id)) continue;

            // A snowflake's top 42 bits are milliseconds since Discord's epoch, the first second of 2015
            long createdMs = (long)(id >> 22) + DiscordEpochMs;
            (createdMs < cutoffMs ? tooOld : recent).Add(id);
        }

        List<ulong> deleted = new(recent.Count);
        foreach (ulong[] batch in recent.Chunk(MaxBulkDeleteMessages))
        {
            try
            {
                if (batch.Length == 1)
                    await _rest.DeleteMessageAsync(channelId, ToId(batch[0]), ct).ConfigureAwait(false);
                else
                    await _rest.BulkDeleteMessagesAsync(channelId, batch.Select(ToId).ToArray(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (deleted.Count > 0)
            {
                throw new BulkOperationException<BulkDeleteResult>(
                    $"Bulk delete stopped after {deleted.Count} of {recent.Count} messages: {ex.Message}",
                    new BulkDeleteResult { Deleted = deleted.ToArray(), TooOld = tooOld },
                    recent.Skip(deleted.Count).ToArray(), ex);
            }
            deleted.AddRange(batch);
        }

        return new BulkDeleteResult { Deleted = deleted, TooOld = tooOld };
    }

    // ---- Reaction management ----

    /// <summary>
    /// Adds a reaction to a message.
    /// Example (Unicode emoji): await bot.AddReactionAsync(channelId, messageId, "👍");
    /// Example (custom emoji): await bot.AddReactionAsync(channelId, messageId, "custom_emoji:123456789");
    /// </summary>
    /// <param name="channelId">Channel ID</param>
    /// <param name="messageId">Message ID</param>
    /// <param name="emoji">Unicode emoji or custom emoji in format "name:id"</param>
    public Task AddReactionAsync(string channelId, string messageId, string emoji, CancellationToken ct = default)
    {
        string encoded = Uri.EscapeDataString(emoji);
        return _rest.AddReactionAsync(channelId, messageId, encoded, ct);
    }

    /// <summary>
    /// Adds a reaction to a message.
    /// Example: await bot.AddReactionAsync(channelId, messageId, "👍");
    /// </summary>
    public Task AddReactionAsync(ulong channelId, ulong messageId, string emoji, CancellationToken ct = default)
        => AddReactionAsync(channelId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture), emoji, ct);

    /// <summary>
    /// Adds a reaction to a message using an Emoji object.
    /// Example: await bot.AddReactionAsync(channelId, messageId, Emoji.Unicode("👍"));
    /// Example: await bot.AddReactionAsync(channelId, messageId, Emoji.Custom("custom", "123456789"));
    /// </summary>
    public Task AddReactionAsync(string channelId, string messageId, DiscordEmoji emoji, CancellationToken ct = default)
    {
        string encoded = Uri.EscapeDataString(emoji.GetReactionFormat());
        return _rest.AddReactionAsync(channelId, messageId, encoded, ct);
    }

    /// <summary>
    /// Adds a reaction to a message using an Emoji object.
    /// Example: await bot.AddReactionAsync(channelId, messageId, Emoji.Unicode("👍"));
    /// </summary>
    public Task AddReactionAsync(ulong channelId, ulong messageId, DiscordEmoji emoji, CancellationToken ct = default)
        => AddReactionAsync(channelId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture), emoji, ct);

    /// <summary>
    /// Removes the bot's own reaction from a message.
    /// Example: await bot.RemoveOwnReactionAsync(channelId, messageId, "👍");
    /// </summary>
    public Task RemoveOwnReactionAsync(string channelId, string messageId, string emoji, CancellationToken ct = default)
    {
        string encoded = Uri.EscapeDataString(emoji);
        return _rest.RemoveOwnReactionAsync(channelId, messageId, encoded, ct);
    }

    /// <summary>
    /// Removes the bot's own reaction from a message.
    /// Example: await bot.RemoveOwnReactionAsync(channelId, messageId, "👍");
    /// </summary>
    public Task RemoveOwnReactionAsync(ulong channelId, ulong messageId, string emoji, CancellationToken ct = default)
        => RemoveOwnReactionAsync(channelId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture), emoji, ct);

    /// <summary>
    /// Removes a user's reaction from a message. Requires MANAGE_MESSAGES permission.
    /// Example: await bot.RemoveUserReactionAsync(channelId, messageId, "👍", userId);
    /// </summary>
    public Task RemoveUserReactionAsync(string channelId, string messageId, string emoji, string userId, CancellationToken ct = default)
    {
        string encoded = Uri.EscapeDataString(emoji);
        return _rest.RemoveUserReactionAsync(channelId, messageId, encoded, userId, ct);
    }

    /// <summary>
    /// Removes a user's reaction from a message. Requires MANAGE_MESSAGES permission.
    /// Example: await bot.RemoveUserReactionAsync(channelId, messageId, "👍", userId);
    /// </summary>
    public Task RemoveUserReactionAsync(ulong channelId, ulong messageId, string emoji, ulong userId, CancellationToken ct = default)
        => RemoveUserReactionAsync(channelId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture), emoji, userId.ToString(CultureInfo.InvariantCulture), ct);

    /// <summary>
    /// Gets users who reacted with a specific emoji (up to 100).
    /// Example: foreach (var user in await bot.GetReactionsAsync(channelId, messageId, "👍")) { }
    /// </summary>
    public async Task<IEnumerable<DiscordUser>> GetReactionsAsync(string channelId, string messageId, string emoji, int limit = 25, CancellationToken ct = default)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be between 1 and 100");
        string encoded = Uri.EscapeDataString(emoji);
        var result = await _rest.GetReactionsAsync<DiscordUser[]>(channelId, messageId, encoded, limit, ct).ConfigureAwait(false);
        return result ?? [];
    }

    /// <summary>
    /// Gets users who reacted with a specific emoji (up to 100).
    /// Example: foreach (var user in await bot.GetReactionsAsync(channelId, messageId, "👍")) { }
    /// </summary>
    public Task<IEnumerable<DiscordUser>> GetReactionsAsync(ulong channelId, ulong messageId, string emoji, int limit = 25, CancellationToken ct = default)
        => GetReactionsAsync(channelId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture), emoji, limit, ct);

    /// <summary>
    /// Removes all reactions from a message. Requires MANAGE_MESSAGES permission.
    /// Example: await bot.RemoveAllReactionsAsync(channelId, messageId);
    /// </summary>
    public Task RemoveAllReactionsAsync(string channelId, string messageId, CancellationToken ct = default)
        => _rest.RemoveAllReactionsAsync(channelId, messageId, ct);

    /// <summary>
    /// Removes all reactions from a message. Requires MANAGE_MESSAGES permission.
    /// Example: await bot.RemoveAllReactionsAsync(channelId, messageId);
    /// </summary>
    public Task RemoveAllReactionsAsync(ulong channelId, ulong messageId, CancellationToken ct = default)
        => RemoveAllReactionsAsync(channelId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture), ct);

    /// <summary>
    /// Removes all reactions for a specific emoji from a message. Requires MANAGE_MESSAGES permission.
    /// Example: await bot.RemoveAllReactionsForEmojiAsync(channelId, messageId, "👍");
    /// </summary>
    public Task RemoveAllReactionsForEmojiAsync(string channelId, string messageId, string emoji, CancellationToken ct = default)
    {
        string encoded = Uri.EscapeDataString(emoji);
        return _rest.RemoveAllReactionsForEmojiAsync(channelId, messageId, encoded, ct);
    }

    /// <summary>
    /// Removes all reactions for a specific emoji from a message. Requires MANAGE_MESSAGES permission.
    /// Example: await bot.RemoveAllReactionsForEmojiAsync(channelId, messageId, "👍");
    /// </summary>
    public Task RemoveAllReactionsForEmojiAsync(ulong channelId, ulong messageId, string emoji, CancellationToken ct = default)
        => RemoveAllReactionsForEmojiAsync(channelId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture), emoji, ct);

    // ---- Pin management ----

    /// <summary>
    /// Pins a message in a channel. Requires the PinMessages permission.
    /// Example: await bot.PinMessageAsync(channelId, messageId);
    /// </summary>
    public Task PinMessageAsync(string channelId, string messageId, CancellationToken ct = default)
        => _rest.PinMessageAsync(channelId, messageId, ct);

    /// <summary>
    /// Unpins a message in a channel. Requires the PinMessages permission.
    /// Example: await bot.UnpinMessageAsync(channelId, messageId);
    /// </summary>
    public Task UnpinMessageAsync(string channelId, string messageId, CancellationToken ct = default)
        => _rest.UnpinMessageAsync(channelId, messageId, ct);

    /// <summary>
    /// Gets all pinned messages in a channel.
    /// Example: foreach (var msg in await bot.GetPinnedMessagesAsync(channelId)) { }
    /// </summary>
    public async Task<IEnumerable<DiscordMessage>> GetPinnedMessagesAsync(string channelId, CancellationToken ct = default)
        => await _rest.GetPinnedMessagesAsync(channelId, ct).ConfigureAwait(false);

    // ---- Member moderation ----

    /// <summary>
    /// Kicks a member from the guild. Requires KICK_MEMBERS permission.
    /// Example: await bot.KickMemberAsync(guildId, userId, reason: "Spam");
    /// </summary>
    /// <param name="reason">Shown in the guild's audit log</param>
    public Task KickMemberAsync(string guildId, string userId, CancellationToken ct = default, string? reason = null)
        => _rest.KickMemberAsync(guildId, userId, ct, reason);

    /// <summary>
    /// Bans a member from the guild. Requires BAN_MEMBERS permission.
    /// Example: await bot.BanMemberAsync(guildId, userId, deleteMessageDays: 7);
    /// </summary>
    /// <param name="guildId">Guild ID</param>
    /// <param name="userId">User ID to ban</param>
    /// <param name="deleteMessageDays">Number of days of messages to delete (0-7, optional)</param>
    /// <param name="reason">Shown in the guild's audit log</param>
    public Task BanMemberAsync(string guildId, string userId, int? deleteMessageDays = null, CancellationToken ct = default, string? reason = null)
    {
        if (deleteMessageDays.HasValue && (deleteMessageDays.Value < 0 || deleteMessageDays.Value > 7))
            throw new ArgumentOutOfRangeException(nameof(deleteMessageDays), "Must be between 0 and 7 days");
        return _rest.BanMemberAsync(guildId, userId, deleteMessageDays, ct, reason);
    }

    /// <summary>
    /// Unbans a user from the guild. Requires BAN_MEMBERS permission.
    /// Example: await bot.UnbanMemberAsync(guildId, userId);
    /// </summary>
    /// <param name="reason">Shown in the guild's audit log</param>
    public Task UnbanMemberAsync(string guildId, string userId, CancellationToken ct = default, string? reason = null)
        => _rest.UnbanMemberAsync(guildId, userId, ct, reason);

    /// <summary>
    /// Gets a list of banned users in the guild. Requires BAN_MEMBERS permission.
    /// Example: var bans = await bot.GetGuildBansAsync(guildId);
    /// </summary>
    public Task<IEnumerable<DiscordBan>> GetGuildBansAsync(string guildId, CancellationToken ct = default)
        => _rest.GetGuildBansAsync(guildId, ct);

    /// <summary>
    /// Gets a list of banned users in the guild. Requires BAN_MEMBERS permission.
    /// Example: var bans = await bot.GetGuildBansAsync(guildId);
    /// </summary>
    public Task<IEnumerable<DiscordBan>> GetGuildBansAsync(ulong guildId, CancellationToken ct = default)
        => _rest.GetGuildBansAsync(guildId.ToString(CultureInfo.InvariantCulture), ct);

    /// <summary>
    /// Gets a specific ban by user ID. Requires BAN_MEMBERS permission.
    /// Example: var ban = await bot.GetGuildBanAsync(guildId, userId);
    /// </summary>
    public Task<DiscordBan?> GetGuildBanAsync(string guildId, string userId, CancellationToken ct = default)
        => _rest.GetGuildBanAsync(guildId, userId, ct);

    /// <summary>
    /// Gets a specific ban by user ID. Requires BAN_MEMBERS permission.
    /// Example: var ban = await bot.GetGuildBanAsync(guildId, userId);
    /// </summary>
    public Task<DiscordBan?> GetGuildBanAsync(ulong guildId, ulong userId, CancellationToken ct = default)
        => _rest.GetGuildBanAsync(guildId.ToString(CultureInfo.InvariantCulture), userId.ToString(CultureInfo.InvariantCulture), ct);

    /// <summary>Discord's longest member timeout: communication_disabled_until may be "up to 28 days in the future".</summary>
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromDays(28);

    /// <summary>
    /// Timeouts a guild member for a specified duration, counted from now on the bot's clock.
    /// Example: await bot.TimeoutMemberAsync(guildId, userId, TimeSpan.FromHours(1));
    /// </summary>
    /// <param name="duration">More than zero and at most 28 days, Discord's longest timeout (to end one, use <see cref="RemoveTimeoutMemberAsync(string, string, CancellationToken, string?)"/>); otherwise ArgumentOutOfRangeException</param>
    /// <param name="reason">Shown in the guild's audit log</param>
    public Task<DiscordMember?> TimeoutMemberAsync(string guildId, string userId, TimeSpan duration, CancellationToken ct = default, string? reason = null)
    {
        if (duration <= TimeSpan.Zero || duration > MaxTimeout)
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "A timeout lasts more than 0 and at most 28 days. To end one, call RemoveTimeoutMemberAsync.");
        var request = new ModifyGuildMemberRequest { communication_disabled_until = (_time.GetUtcNow() + duration).ToString("o", CultureInfo.InvariantCulture) };
        return _rest.PatchGuildMemberAsync<DiscordMember>(guildId, userId, request, ct, reason);
    }

    /// <summary>
    /// Timeouts a guild member for a specified duration, counted from now on the bot's clock: more than zero and at most 28 days.
    /// Example: await bot.TimeoutMemberAsync(guildId, userId, TimeSpan.FromHours(1));
    /// </summary>
    /// <param name="reason">Shown in the guild's audit log</param>
    public Task<DiscordMember?> TimeoutMemberAsync(ulong guildId, ulong userId, TimeSpan duration, CancellationToken ct = default, string? reason = null)
        => TimeoutMemberAsync(guildId.ToString(CultureInfo.InvariantCulture), userId.ToString(CultureInfo.InvariantCulture), duration, ct, reason);

    /// <summary>
    /// Removes a timeout from a guild member.
    /// Example: await bot.RemoveTimeoutMemberAsync(guildId, userId);
    /// </summary>
    /// <param name="reason">Shown in the guild's audit log</param>
    public Task<DiscordMember?> RemoveTimeoutMemberAsync(string guildId, string userId, CancellationToken ct = default, string? reason = null)
        => _rest.PatchGuildMemberAsync<DiscordMember>(guildId, userId, new ClearTimeoutRequest(), ct, reason);

    /// <summary>
    /// Removes a timeout from a guild member.
    /// Example: await bot.RemoveTimeoutMemberAsync(guildId, userId);
    /// </summary>
    /// <param name="reason">Shown in the guild's audit log</param>
    public Task<DiscordMember?> RemoveTimeoutMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default, string? reason = null)
        => RemoveTimeoutMemberAsync(guildId.ToString(CultureInfo.InvariantCulture), userId.ToString(CultureInfo.InvariantCulture), ct, reason);

    /// <summary>
    /// Mutes a guild member in voice channels.
    /// Example: await bot.MuteMemberAsync(guildId, userId);
    /// </summary>
    public Task<DiscordMember?> MuteMemberAsync(string guildId, string userId, CancellationToken ct = default)
        => ModifyGuildMemberAsync(guildId, userId, mute: true, ct: ct);

    /// <summary>
    /// Mutes a guild member in voice channels.
    /// Example: await bot.MuteMemberAsync(guildId, userId);
    /// </summary>
    public Task<DiscordMember?> MuteMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default)
        => ModifyGuildMemberAsync(guildId, userId, mute: true, ct: ct);

    /// <summary>
    /// Unmutes a guild member in voice channels.
    /// Example: await bot.UnmuteMemberAsync(guildId, userId);
    /// </summary>
    public Task<DiscordMember?> UnmuteMemberAsync(string guildId, string userId, CancellationToken ct = default)
        => ModifyGuildMemberAsync(guildId, userId, mute: false, ct: ct);

    /// <summary>
    /// Unmutes a guild member in voice channels.
    /// Example: await bot.UnmuteMemberAsync(guildId, userId);
    /// </summary>
    public Task<DiscordMember?> UnmuteMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default)
        => ModifyGuildMemberAsync(guildId, userId, mute: false, ct: ct);

    /// <summary>
    /// Deafens a guild member in voice channels (prevents them from hearing audio).
    /// Example: await bot.DeafenMemberAsync(guildId, userId);
    /// </summary>
    public Task<DiscordMember?> DeafenMemberAsync(string guildId, string userId, CancellationToken ct = default)
        => ModifyGuildMemberAsync(guildId, userId, deaf: true, ct: ct);

    /// <summary>
    /// Deafens a guild member in voice channels (prevents them from hearing audio).
    /// Example: await bot.DeafenMemberAsync(guildId, userId);
    /// </summary>
    public Task<DiscordMember?> DeafenMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default)
        => ModifyGuildMemberAsync(guildId, userId, deaf: true, ct: ct);

    /// <summary>
    /// Undeafens a guild member in voice channels (allows them to hear audio).
    /// Example: await bot.UndeafenMemberAsync(guildId, userId);
    /// </summary>
    public Task<DiscordMember?> UndeafenMemberAsync(string guildId, string userId, CancellationToken ct = default)
        => ModifyGuildMemberAsync(guildId, userId, deaf: false, ct: ct);

    /// <summary>
    /// Undeafens a guild member in voice channels (allows them to hear audio).
    /// Example: await bot.UndeafenMemberAsync(guildId, userId);
    /// </summary>
    public Task<DiscordMember?> UndeafenMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default)
        => ModifyGuildMemberAsync(guildId, userId, deaf: false, ct: ct);

    /// <summary>
    /// Moves a guild member to a different voice channel. Member must be connected to voice.
    /// Example: await bot.MoveMemberToVoiceChannelAsync(guildId, userId, targetChannelId);
    /// </summary>
    public Task<DiscordMember?> MoveMemberToVoiceChannelAsync(string guildId, string userId, string channelId, CancellationToken ct = default)
        => ModifyGuildMemberAsync(guildId, userId, channelId: channelId, ct: ct);

    /// <summary>
    /// Moves a guild member to a different voice channel. Member must be connected to voice.
    /// Example: await bot.MoveMemberToVoiceChannelAsync(guildId, userId, targetChannelId);
    /// </summary>
    public Task<DiscordMember?> MoveMemberToVoiceChannelAsync(ulong guildId, ulong userId, ulong channelId, CancellationToken ct = default)
        => ModifyGuildMemberAsync(guildId, userId, channelId: channelId, ct: ct);

    /// <summary>
    /// Disconnects a guild member from voice channels by moving them to null channel.
    /// Example: await bot.DisconnectMemberFromVoiceAsync(guildId, userId);
    /// </summary>
    public Task<DiscordMember?> DisconnectMemberFromVoiceAsync(string guildId, string userId, CancellationToken ct = default)
        => _rest.PatchGuildMemberAsync<DiscordMember>(guildId, userId, new DisconnectVoiceRequest(), ct);

    /// <summary>
    /// Disconnects a guild member from voice channels by moving them to null channel.
    /// Example: await bot.DisconnectMemberFromVoiceAsync(guildId, userId);
    /// </summary>
    public Task<DiscordMember?> DisconnectMemberFromVoiceAsync(ulong guildId, ulong userId, CancellationToken ct = default)
        => DisconnectMemberFromVoiceAsync(guildId.ToString(CultureInfo.InvariantCulture), userId.ToString(CultureInfo.InvariantCulture), ct);

    // ---- Role assignment ----

    /// <summary>
    /// Adds a role to a guild member. Requires MANAGE_ROLES permission.
    /// Example: await bot.AddRoleToMemberAsync(guildId, userId, roleId);
    /// </summary>
    public Task AddRoleToMemberAsync(string guildId, string userId, string roleId, CancellationToken ct = default)
        => _rest.AddMemberRoleAsync(guildId, userId, roleId, ct);

    /// <summary>
    /// Adds a role to a guild member. Requires MANAGE_ROLES permission.
    /// Example: await bot.AddRoleToMemberAsync(guildId, userId, roleId);
    /// </summary>
    public Task AddRoleToMemberAsync(ulong guildId, ulong userId, ulong roleId, CancellationToken ct = default)
        => _rest.AddMemberRoleAsync(guildId.ToString(CultureInfo.InvariantCulture), userId.ToString(CultureInfo.InvariantCulture), roleId.ToString(CultureInfo.InvariantCulture), ct);

    /// <summary>
    /// Removes a role from a guild member. Requires MANAGE_ROLES permission.
    /// Example: await bot.RemoveRoleFromMemberAsync(guildId, userId, roleId);
    /// </summary>
    public Task RemoveRoleFromMemberAsync(string guildId, string userId, string roleId, CancellationToken ct = default)
        => _rest.RemoveMemberRoleAsync(guildId, userId, roleId, ct);

    /// <summary>
    /// Removes a role from a guild member. Requires MANAGE_ROLES permission.
    /// Example: await bot.RemoveRoleFromMemberAsync(guildId, userId, roleId);
    /// </summary>
    public Task RemoveRoleFromMemberAsync(ulong guildId, ulong userId, ulong roleId, CancellationToken ct = default)
        => _rest.RemoveMemberRoleAsync(guildId.ToString(CultureInfo.InvariantCulture), userId.ToString(CultureInfo.InvariantCulture), roleId.ToString(CultureInfo.InvariantCulture), ct);

    // ---- Audit log ----

    /// <summary>
    /// Gets the audit log for a guild. Requires VIEW_AUDIT_LOG permission.
    /// Example: var auditLog = await bot.GetAuditLogAsync(guildId, limit: 100);
    /// </summary>
    /// <param name="userId">Filter by user ID who performed the action</param>
    /// <param name="actionType">Filter by action type (see AuditLogAction enum)</param>
    /// <param name="before">Filter entries before this entry ID</param>
    /// <param name="after">Filter entries after this entry ID</param>
    /// <param name="limit">Maximum number of entries to return (1-100, default 50)</param>
    public Task<DiscordAuditLog?> GetAuditLogAsync(string guildId, ulong? userId = null, int? actionType = null, ulong? before = null, ulong? after = null, int limit = 50, CancellationToken ct = default)
        => _rest.GetAuditLogAsync(guildId, userId, actionType, before, after, limit, ct);

    /// <summary>
    /// Gets the audit log for a guild. Requires VIEW_AUDIT_LOG permission.
    /// Example: var auditLog = await bot.GetAuditLogAsync(guildId, limit: 100);
    /// </summary>
    /// <param name="userId">Filter by user ID who performed the action</param>
    /// <param name="actionType">Filter by action type (see AuditLogAction enum)</param>
    /// <param name="before">Filter entries before this entry ID</param>
    /// <param name="after">Filter entries after this entry ID</param>
    /// <param name="limit">Maximum number of entries to return (1-100, default 50)</param>
    public Task<DiscordAuditLog?> GetAuditLogAsync(ulong guildId, ulong? userId = null, int? actionType = null, ulong? before = null, ulong? after = null, int limit = 50, CancellationToken ct = default)
        => _rest.GetAuditLogAsync(guildId.ToString(CultureInfo.InvariantCulture), userId, actionType, before, after, limit, ct);

    // ---- Typing indicator ----

    /// <summary>
    /// Triggers the typing indicator in a channel. Lasts 10 seconds or until a message is sent.
    /// Example: await bot.TriggerTypingAsync(channelId);
    /// </summary>
    public Task TriggerTypingAsync(string channelId, CancellationToken ct = default)
        => _rest.TriggerTypingIndicatorAsync(channelId, ct);

    /// <summary>
    /// Triggers the typing indicator in a channel. Lasts 10 seconds or until a message is sent.
    /// Example: await bot.TriggerTypingAsync(channelId);
    /// </summary>
    public Task TriggerTypingAsync(ulong channelId, CancellationToken ct = default)
        => _rest.TriggerTypingIndicatorAsync(channelId.ToString(CultureInfo.InvariantCulture), ct);

    // ---- Thread operations ----

    /// <summary>
    /// Joins a thread channel.
    /// Example: await bot.JoinThreadAsync(threadId);
    /// </summary>
    public Task JoinThreadAsync(string threadId, CancellationToken ct = default)
        => _rest.JoinThreadAsync(threadId, ct);

    /// <summary>
    /// Leaves a thread channel.
    /// Example: await bot.LeaveThreadAsync(threadId);
    /// </summary>
    public Task LeaveThreadAsync(string threadId, CancellationToken ct = default)
        => _rest.LeaveThreadAsync(threadId, ct);

    /// <summary>
    /// Adds a member to a thread. Requires MANAGE_THREADS permission.
    /// Example: await bot.AddThreadMemberAsync(threadId, userId);
    /// </summary>
    public Task AddThreadMemberAsync(string threadId, string userId, CancellationToken ct = default)
        => _rest.AddThreadMemberAsync(threadId, userId, ct);

    /// <summary>
    /// Removes a member from a thread. Requires MANAGE_THREADS permission.
    /// Example: await bot.RemoveThreadMemberAsync(threadId, userId);
    /// </summary>
    public Task RemoveThreadMemberAsync(string threadId, string userId, CancellationToken ct = default)
        => _rest.RemoveThreadMemberAsync(threadId, userId, ct);

    // ---- Simplified Helper APIs for Beginners ----

    /// <summary>
    /// Sends a message with buttons to a channel.
    /// Example: await bot.SendMessageWithButtonsAsync(channelId, "Click a button:", default, new Button("Yes", "yes_id"), new Button("No", "no_id"));
    /// </summary>
    public Task SendMessageWithButtonsAsync(string channelId, string content, CancellationToken ct = default, params Button[] buttons)
    {
        RestRoute.CheckId(channelId);
        CreateMessageRequest payload = new()
        {
            content = content,
            components = new IComponent[] { new ActionRow(buttons) }
        };
        return _rest.PostAsync($"/channels/{channelId}/messages", payload, ct);
    }

    /// <summary>
    /// Sends an embed-only message to a channel.
    /// Example: await bot.SendEmbedAsync(channelId, new EmbedBuilder().WithTitle("Title").WithDescription("Description"));
    /// </summary>
    public Task SendEmbedAsync(string channelId, EmbedBuilder embed, CancellationToken ct = default)
        => SendMessageAsync(channelId, string.Empty, embed, ct);

    /// <summary>
    /// Gets a member from a guild by user ID.
    /// The member is read from and kept in the cache only when this process gets that server's member events: the bot
    /// has the <see cref="DiscordIntents.GuildMembers"/> intent (Discord sends GUILD_MEMBER_ADD, UPDATE and REMOVE only
    /// with it), the server is cached, and this process runs the server's shard. In every other case (the default
    /// intents, a server another worker runs) nothing would refresh a cached member, so it is always read from Discord
    /// and never kept: a role that was taken away, or a member who left, is not reported as still there.
    /// If only the follow-up read of the server fails, the member is returned without its <see cref="DiscordMember.Guild"/>
    /// and a warning is logged.
    /// Example: var member = await bot.GetMemberAsync(guildId, userId);
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the member from cache first (default: true), where it is kept (see above). If false, always fetches from Discord API.</param>
    public ValueTask<DiscordMember?> GetMemberAsync(string guildId, string userId, CancellationToken ct = default, bool useCache = true)
        => GetMemberCoreAsync(guildId, userId, ct, useCache, notFoundExpected: false);

    /// <summary>
    /// GetMemberAsync's work. <paramref name="notFoundExpected"/> is for a caller that takes Discord's 404 (the user isn't
    /// in the server) as its answer: the 404 is then logged at Debug, not Error. It still throws.
    /// </summary>
    private async ValueTask<DiscordMember?> GetMemberCoreAsync(string guildId, string userId, CancellationToken ct, bool useCache, bool notFoundExpected)
    {
        RestRoute.CheckId(guildId);
        RestRoute.CheckId(userId);
        bool parsed = ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong gid)
            & ulong.TryParse(userId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong uid);
        // Only a server whose member events arrive here keeps its cached members current
        bool tracked = parsed && ReceivesMemberEvents(gid);
        EntityCache cache = _cache;
        if (useCache && tracked && _cache.TryGetMember(gid, uid, out DiscordMember cachedMember))
        {
            return cachedMember;
        }

        long changes = parsed ? cache.ChangeStamp(gid) : 0;
        var member = await _rest.GetAsync<DiscordMember>($"/guilds/{guildId}/members/{userId}", ct, notFoundExpected).ConfigureAwait(false);

        if (member is not null)
        {
            // Get guild from cache or API to populate Guild property
            DiscordGuild? guild = null;
            if (_cache is not null && _cache.TryGetGuild(ulong.Parse(guildId, CultureInfo.InvariantCulture), out var cachedGuild))
            {
                guild = cachedGuild;
            }
            else if (_cache?.Disabled != true)
            {
                // Only Guild on the member needs it: the member that was read isn't lost when this call fails
                try
                {
                    guild = await GetGuildAsync(guildId, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Log(LogLevel.Warning, $"Couldn't read server {guildId} to set it on its member: {LogText.Body(ex.Message)}");
                }
            }
            // Raw mode keeps no cache, so a second call for the guild would only fill Guild and cost a REST call each time:
            // the member comes back without it, as every other entity does there

            if (guild is not null)
            {
                member.Guild = guild;
            }

            // Keep it only where its changes arrive (see the summary), and not when an event of the server (the member's
            // removal, say) came while the call was on its way: the member read may be older than it
            if (tracked)
            {
                cache.UpsertRestMember(gid, member, changes);
            }
        }
        return member;
    }

    /// <summary>
    /// True when this process gets the member events of a server, so a member kept in the cache stays current: the bot has
    /// the GuildMembers intent, the server is cached, and this process runs the server's shard.
    /// </summary>
    private bool ReceivesMemberEvents(ulong guildId)
        => (_intents & DiscordIntents.GuildMembers) != 0 && _cache.TryGetGuild(guildId, out _) && RunsShardOf(guildId);

    /// <summary>
    /// True when this process runs the shard that gets a server's events, so what a REST call reads or writes of it can
    /// be kept in the cache and stays current. A server whose shard another process runs gets no event here to refresh or
    /// remove a cached copy, so a REST read or write of it neither reads from the cache nor stores into it. The answer is
    /// always definite, from what kind of process this is: the single gateway runs the one shard; an all-shards bot runs
    /// every shard, and a <c>WithSharding(id, total)</c> bot its own shard, from the start (their shards are created a moment
    /// after the start begins, and an all-shards bot may not have read the count yet); a distributed coordinator runs no
    /// shard, so no server; a distributed worker runs the shards it has created, so no server before its first shard.
    /// The one shard test for the member cache and for the servers, channels and roles that REST calls keep.
    /// </summary>
    private bool RunsShardOf(ulong guildId)
    {
        if (_coordinator is not null) return false;
        if (_gateway is not null) return true;
        if (_allShards) return true;
        int total = CurrentTotalShards;
        if (total <= 0) return false;
        int shard = ShardCalculator.CalculateShardId(guildId, total);
        if (_shardManager is not null && _shardId is { } own) return shard == own;
        return GatewayForShard(shard) is not null;
    }

/// <summary>
/// Gets a user by ID.
/// Example: var user = await bot.GetUserAsync(userId);
/// </summary>
/// <param name="useCache">Whether to attempt to retrieve the user from cache first (default: true). A cached user is refreshed only by what the bot sees (a message the user sends, a member event), so it can be out of date. If false, always fetches from Discord API.</param>
public async ValueTask<DiscordUser?> GetUserAsync(string userId, CancellationToken ct = default, bool useCache = true)
{
    RestRoute.CheckId(userId);
    if (useCache && ulong.TryParse(userId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && _cache.TryGetUser(id, out DiscordUser cachedUser))
    {
        return cachedUser;
    }
    var user = await _rest.GetUserAsync(userId, ct).ConfigureAwait(false);
    if (user != null)
    {
        _cache.UpsertUser(user);
    }
    return user;
}

/// <summary>
/// Gets a user by ID.
/// Example: var user = await bot.GetUserAsync(userId);
/// </summary>
/// <param name="useCache">Whether to attempt to retrieve the user from cache first (default: true). A cached user is refreshed only by what the bot sees (a message the user sends, a member event), so it can be out of date. If false, always fetches from Discord API.</param>
public ValueTask<DiscordUser?> GetUserAsync(ulong userId, CancellationToken ct = default, bool useCache = true)
    => GetUserAsync(userId.ToString(CultureInfo.InvariantCulture), ct, useCache);
/// <summary>
/// Gets a guild member by ID.
/// Example: var member = await bot.GetGuildMemberAsync(guildId, userId);
/// </summary>
/// <param name="useCache">Whether to attempt to retrieve the member from cache first (default: true). The member is cached only where this process gets that server's member events (the GuildMembers intent, a cached server, its shard run here); otherwise it is always read from Discord. If false, always fetches from Discord API.</param>
public ValueTask<DiscordMember?> GetGuildMemberAsync(string guildId, string userId, CancellationToken ct = default, bool useCache = true)
    => GetMemberAsync(guildId, userId, ct, useCache);

/// <summary>
/// Gets a guild member by ID.
/// Example: var member = await bot.GetGuildMemberAsync(guildId, userId);
/// </summary>
/// <param name="useCache">Whether to attempt to retrieve the member from cache first (default: true). The member is cached only where this process gets that server's member events (the GuildMembers intent, a cached server, its shard run here); otherwise it is always read from Discord. If false, always fetches from Discord API.</param>
public ValueTask<DiscordMember?> GetGuildMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default, bool useCache = true)
    => GetGuildMemberAsync(guildId.ToString(CultureInfo.InvariantCulture), userId.ToString(CultureInfo.InvariantCulture), ct, useCache);


/// <summary>
/// Modifies a guild member.
/// Example: await bot.ModifyGuildMemberAsync(guildId, userId, new ModifyGuildMemberRequest { communication_disabled_until = DateTimeOffset.UtcNow.AddHours(1).ToString("o") });
/// </summary>
public Task ModifyGuildMemberAsync(string guildId, string userId, ModifyGuildMemberRequest request, CancellationToken ct = default)
    => _rest.ModifyGuildMemberAsync(guildId, userId, request, ct);

public Task<DiscordMember?> ModifyGuildMemberAsync(string guildId, string userId, string? nick = null, IEnumerable<string>? roles = null, bool? mute = null, bool? deaf = null, DateTimeOffset? communicationDisabledUntil = null, string? channelId = null, CancellationToken ct = default)
{
    var request = new ModifyGuildMemberRequest
    {
        nick = nick,
        roles = roles?.Select(static id => ulong.Parse(id, CultureInfo.InvariantCulture)).ToArray(),
        mute = mute,
        deaf = deaf,
        communication_disabled_until = communicationDisabledUntil?.ToString("o"),
        channel_id = channelId != null ? ulong.Parse(channelId, CultureInfo.InvariantCulture) : (ulong?)null
    };
    return _rest.ModifyGuildMemberAsync(guildId, userId, request, ct);
}

public Task<DiscordMember?> ModifyGuildMemberAsync(ulong guildId, ulong userId, string? nick = null, IEnumerable<string>? roles = null, bool? mute = null, bool? deaf = null, DateTimeOffset? communicationDisabledUntil = null, ulong? channelId = null, CancellationToken ct = default)
{
    var request = new ModifyGuildMemberRequest
    {
        nick = nick,
        roles = roles?.Select(static id => ulong.Parse(id, CultureInfo.InvariantCulture)).ToArray(),
        mute = mute,
        deaf = deaf,
        communication_disabled_until = communicationDisabledUntil?.ToString("o"),
        channel_id = channelId
    };
    return _rest.ModifyGuildMemberAsync(guildId.ToString(CultureInfo.InvariantCulture), userId.ToString(CultureInfo.InvariantCulture), request, ct);
}


    /// <summary>
    /// Gets a channel by ID.
    /// Example: var channel = await bot.GetChannelAsync(channelId);
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the channel from cache first (default: true). If false, always fetches from Discord API.</param>
    public async ValueTask<DiscordChannel?> GetChannelAsync(string channelId, CancellationToken ct = default, bool useCache = true)
    {
        RestRoute.CheckId(channelId);
        if (useCache && ulong.TryParse(channelId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && _cache.TryGetChannel(id, out DiscordChannel cachedChannel))
            return cachedChannel;
        // The channel's server is known before the call only when the cache holds the channel (a read with useCache: false,
        // or a refresh): its stamp is taken then. For a channel the cache doesn't hold (its server is only learned from the
        // answer), the cache-wide figure is taken instead: any change anywhere in the cache during the call, such as the
        // CHANNEL_DELETE of this channel, keeps the answer out of the cache (the caller still gets the channel).
        long anyChange = _cache.AnyChangeStamp;
        long changes = 0;
        ulong stampedGuild = 0;
        if (ulong.TryParse(channelId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong asked) && _cache.TryGetChannel(asked, out DiscordChannel known) && (known.Guild?.Id ?? known.Guild_Id) is { } knownGuild)
        {
            stampedGuild = knownGuild;
            changes = _cache.ChangeStamp(knownGuild);
        }
        var channel = await _rest.GetAsync<DiscordChannel>($"/channels/{channelId}", ct).ConfigureAwait(false);
        if (channel is null) return null;

        if (channel.Guild_Id is { } guildId)
        {
            if (guildId == stampedGuild) _cache.UpsertRestChannel(guildId, channel, changes);
            else _cache.UpsertRestChannelUnlessChanged(guildId, channel, anyChange);
        }
        else
        {
            _cache.UpsertDmChannel(channel);
        }
        return channel;
    }

    /// <summary>
    /// Gets a channel by ID.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the channel from cache first (default: true). If false, always fetches from Discord API.</param>
    public ValueTask<DiscordChannel?> GetChannelAsync(ulong channelId, CancellationToken ct = default, bool useCache = true)
        => GetChannelAsync(channelId.ToString(CultureInfo.InvariantCulture), ct, useCache);

    /// <summary>
    /// Gets information about the bot's application.
    /// Example: var app = await bot.GetApplicationInfoAsync();
    /// </summary>
    public Task<ApplicationInfo?> GetApplicationInfoAsync(CancellationToken ct = default)
        => _rest.GetApplicationAsync(ct);

    /// <summary>
    /// Modifies a guild's settings.
    /// Example: await bot.ModifyGuildAsync(guildId, name: "New Name");
    /// </summary>
    public async Task<DiscordGuild?> ModifyGuildAsync(string guildId, string? name = null, int? verificationLevel = null, int? defaultMessageNotifications = null, int? explicitContentFilter = null, string? afkChannelId = null, int? afkTimeout = null, string? ownerId = null, string? description = null, string? preferredLocale = null, CancellationToken ct = default)
    {
        var payload = new ModifyGuildRequest
        {
            name = name,
            verification_level = verificationLevel,
            default_message_notifications = defaultMessageNotifications,
            explicit_content_filter = explicitContentFilter,
            afk_channel_id = afkChannelId,
            afk_timeout = afkTimeout,
            owner_id = ownerId,
            description = description,
            preferred_locale = preferredLocale
        };
        long removals = _cache.RemovalStamp;
        long changes = ChangeStampOf(guildId);
        DiscordGuild? guild = await _rest.PatchGuildAsync<DiscordGuild>(guildId, payload, ct).ConfigureAwait(false);
        if (guild is null) return null;
        // Kept only for a server this process runs, and not one removed or changed by an event while the call ran (see GetGuildAsync)
        return RunsShardOf(guild.Id) ? _cache.UpsertRestGuild(guild, removals, changes) : _cache.BindUnstored(guild);
    }

    /// <summary>
    /// Modifies a guild's settings.
    /// Example: await bot.ModifyGuildAsync(guildId, name: "New Name");
    /// </summary>
    public Task<DiscordGuild?> ModifyGuildAsync(ulong guildId, string? name = null, int? verificationLevel = null, int? defaultMessageNotifications = null, int? explicitContentFilter = null, ulong? afkChannelId = null, int? afkTimeout = null, ulong? ownerId = null, string? description = null, string? preferredLocale = null, CancellationToken ct = default)
        => ModifyGuildAsync(guildId.ToString(CultureInfo.InvariantCulture), name, verificationLevel, defaultMessageNotifications, explicitContentFilter, afkChannelId?.ToString(CultureInfo.InvariantCulture), afkTimeout, ownerId?.ToString(CultureInfo.InvariantCulture), description, preferredLocale, ct);

    /// <summary>
    /// Prunes inactive members from a guild.
    /// Example: await bot.PruneMembersAsync(guildId, days: 7);
    /// </summary>
    /// <returns>
    /// The number of members pruned, from the "pruned" key of Discord's reply. Null when Discord didn't count them.
    /// A refused call throws (HttpRequestException) instead.
    /// </returns>
    public async Task<int?> PruneMembersAsync(string guildId, int days = 7, string[]? includeRoles = null, CancellationToken ct = default)
    {
        if (days < 1 || days > 30) throw new ArgumentOutOfRangeException(nameof(days), "Days must be between 1 and 30");
        var payload = new PruneMembersRequest { days = days, include_roles = includeRoles };
        return (await _rest.PostGuildPruneAsync<PruneResponse>(guildId, payload, ct).ConfigureAwait(false))?.pruned;
    }

    /// <summary>
    /// Gets the number of members that would be pruned.
    /// Example: int count = await bot.GetPruneCountAsync(guildId, days: 30);
    /// </summary>
    public async Task<int?> GetPruneCountAsync(string guildId, int days = 7, string[]? includeRoles = null, CancellationToken ct = default)
    {
        if (days < 1 || days > 30) throw new ArgumentOutOfRangeException(nameof(days), "Days must be between 1 and 30");
        return (await _rest.GetGuildPruneCountAsync<PruneResponse>(guildId, days, includeRoles, ct).ConfigureAwait(false))?.pruned;
    }

    /// <summary>
    /// Makes the bot leave a guild.
    /// Example: await bot.LeaveGuildAsync(guildId);
    /// </summary>
    public Task LeaveGuildAsync(string guildId, CancellationToken ct = default)
        => _rest.DeleteGuildAsync(guildId, ct);

    /// <summary>
    /// Makes the bot leave a guild.
    /// Example: await bot.LeaveGuildAsync(guildId);
    /// </summary>
    public Task LeaveGuildAsync(ulong guildId, CancellationToken ct = default)
        => _rest.DeleteGuildAsync(guildId.ToString(CultureInfo.InvariantCulture), ct);

    // ---- Webhook management ----

    /// <summary>
    /// Creates a webhook in a channel and returns it, including its token.
    /// Example: DiscordWebhook? hook = await bot.CreateWebhookAsync(channelId, "My Webhook");
    /// </summary>
    /// <param name="avatarImage">The webhook's avatar: the image as base64 (PNG, JPEG or GIF; the data URI Discord needs is built for you) or as a data URI such as "data:image/png;base64,..."; a URL is refused</param>
    public async Task<DiscordWebhook?> CreateWebhookAsync(string channelId, string name, string? avatarImage = null, CancellationToken ct = default)
    {
        var payload = new WebhookRequest { name = name, avatar = ImageData.ToDataUri(avatarImage, nameof(avatarImage)) };
        return await _rest.PostChannelWebhookAsync<DiscordWebhook>(channelId, payload, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets all webhooks for a channel.
    /// Example: foreach (var wh in await bot.GetChannelWebhooksAsync(channelId)) { }
    /// </summary>
    public async Task<IEnumerable<DiscordWebhook>> GetChannelWebhooksAsync(string channelId, CancellationToken ct = default)
    {
        var result = await _rest.GetChannelWebhooksAsync<DiscordWebhook[]>(channelId, ct).ConfigureAwait(false);
        return result ?? [];
    }

    /// <summary>
    /// Gets all webhooks for a guild.
    /// </summary>
    public async Task<IEnumerable<DiscordWebhook>> GetGuildWebhooksAsync(string guildId, CancellationToken ct = default)
    {
        var result = await _rest.GetGuildWebhooksAsync<DiscordWebhook[]>(guildId, ct).ConfigureAwait(false);
        return result ?? [];
    }

    /// <summary>
    /// Modifies a webhook.
    /// </summary>
    /// <param name="avatarImage">The webhook's new avatar: the image as base64 (PNG, JPEG or GIF; the data URI Discord needs is built for you) or as a data URI such as "data:image/png;base64,..."; a URL is refused</param>
    public Task ModifyWebhookAsync(string webhookId, string? name = null, string? avatarImage = null, CancellationToken ct = default)
    {
        var payload = new WebhookRequest { name = name, avatar = ImageData.ToDataUri(avatarImage, nameof(avatarImage)) };
        return _rest.PatchWebhookAsync<EmptyPayload>(webhookId, payload, ct);
    }

    /// <summary>
    /// Deletes a webhook.
    /// </summary>
    public Task DeleteWebhookAsync(string webhookId, CancellationToken ct = default)
        => _rest.DeleteWebhookAsync(webhookId, ct);

    // ---- Emoji management ----

    /// <summary>
    /// Creates a new emoji in a guild.
    /// Example: await bot.CreateEmojiAsync(guildId, "my_emoji", imageBase64);
    /// </summary>
    /// <param name="imageBase64">The image as base64 (PNG, JPEG, GIF, WebP or AVIF; the data URI Discord needs is built for you) or as a data URI such as "data:image/png;base64,..."; a URL is refused</param>
    public async Task<DiscordEmoji?> CreateEmojiAsync(string guildId, string name, string imageBase64, string[]? roles = null, CancellationToken ct = default)
    {
        var payload = new CreateEmojiRequest { name = name, image = ImageData.ToDataUri(imageBase64, nameof(imageBase64), emoji: true), roles = roles };
        return await _rest.PostGuildEmojiAsync<DiscordEmoji>(guildId, payload, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Modifies a guild emoji.
    /// </summary>
    public Task<DiscordEmoji?> ModifyEmojiAsync(string guildId, string emojiId, string? name = null, string[]? roles = null, CancellationToken ct = default)
    {
        var payload = new ModifyEmojiRequest { name = name, roles = roles };
        return _rest.PatchGuildEmojiAsync<DiscordEmoji>(guildId, emojiId, payload, ct);
    }

    /// <summary>
    /// Deletes a guild emoji.
    /// </summary>
    public Task DeleteEmojiAsync(string guildId, string emojiId, CancellationToken ct = default)
        => _rest.DeleteGuildEmojiAsync(guildId, emojiId, ct);

    // ---- Sticker management ----

    /// <summary>
    /// Gets all stickers for a guild.
    /// </summary>
    public async Task<IEnumerable<DiscordSticker>> GetGuildStickersAsync(string guildId, CancellationToken ct = default)
    {
        var result = await _rest.GetGuildStickersAsync<DiscordSticker[]>(guildId, ct).ConfigureAwait(false);
        return result ?? [];
    }

    /// <summary>
    /// Creates a sticker in a guild. Discord takes the sticker as an upload, so the file is sent as one.
    /// Example: await bot.CreateStickerAsync(guildId, "wave", "A waving hand", "wave", File.ReadAllBytes("wave.png"), "wave.png");
    /// </summary>
    /// <param name="name">The sticker's name (2-30 characters)</param>
    /// <param name="description">Its description (empty, or 2-100 characters)</param>
    /// <param name="tags">Autocomplete and suggestion tags (up to 200 characters)</param>
    /// <param name="file">The file's bytes: PNG, APNG, GIF or Lottie JSON, at most 512 KiB</param>
    /// <param name="fileName">The file's name with its extension (.png, .apng, .gif or .json), which says its type</param>
    public async Task<DiscordSticker?> CreateStickerAsync(string guildId, string name, string description, string tags, byte[] file, string fileName, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (file.Length == 0) throw new ArgumentException("The sticker file is empty.", nameof(file));
        if (file.Length > MaxStickerFileBytes) throw new ArgumentException($"A sticker file is at most 512 KiB; this one is {file.Length} bytes.", nameof(file));
        return await _rest.PostGuildStickerAsync<DiscordSticker>(guildId, name, description, tags, file, fileName, ct).ConfigureAwait(false);
    }

    /// <summary>The largest sticker file Discord takes, 512 KiB.</summary>
    internal const int MaxStickerFileBytes = 512 * 1024;

    /// <summary>
    /// Modifies a guild sticker.
    /// </summary>
    public async Task<DiscordSticker?> ModifyStickerAsync(string guildId, string stickerId, string? name = null, string? description = null, string? tags = null, CancellationToken ct = default)
    {
        var payload = new ModifyStickerRequest { name = name, description = description, tags = tags };
        return await _rest.PatchGuildStickerAsync<DiscordSticker>(guildId, stickerId, payload, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a guild sticker.
    /// </summary>
    public Task DeleteStickerAsync(string guildId, string stickerId, CancellationToken ct = default)
        => _rest.DeleteGuildStickerAsync(guildId, stickerId, ct);

    // ---- Auto moderation rules ----

    /// <summary>
    /// Gets all auto moderation rules for a guild.
    /// </summary>
    public async Task<IEnumerable<DiscordAutoModerationRule>> GetAutoModerationRulesAsync(string guildId, CancellationToken ct = default)
    {
        var result = await _rest.GetGuildAutoModerationRulesAsync<DiscordAutoModerationRule[]>(guildId, ct).ConfigureAwait(false);
        return result ?? [];
    }

    /// <summary>
    /// Creates an auto moderation rule from the JSON body Discord's "Create Auto Moderation Rule" takes. The body is a
    /// JsonElement because the library writes JSON without reflection, so it can't write an anonymous type or a
    /// dictionary (it throws NotSupportedException).
    /// Example: using JsonDocument body = JsonDocument.Parse("""{"name":"No spam","event_type":1,"trigger_type":3,"actions":[{"type":1}],"enabled":true}"""); await bot.CreateAutoModerationRuleAsync(guildId, body.RootElement);
    /// </summary>
    public async Task<DiscordAutoModerationRule?> CreateAutoModerationRuleAsync(string guildId, JsonElement rulePayload, CancellationToken ct = default)
        => await _rest.PostGuildAutoModerationRuleAsync<DiscordAutoModerationRule>(guildId, rulePayload, ct).ConfigureAwait(false);

    /// <summary>
    /// Modifies an auto moderation rule with the JSON body Discord's "Modify Auto Moderation Rule" takes (only the
    /// fields to change). See <see cref="CreateAutoModerationRuleAsync(string, JsonElement, CancellationToken)"/> for why it is a JsonElement.
    /// </summary>
    public async Task<DiscordAutoModerationRule?> ModifyAutoModerationRuleAsync(string guildId, string ruleId, JsonElement rulePayload, CancellationToken ct = default)
        => await _rest.PatchGuildAutoModerationRuleAsync<DiscordAutoModerationRule>(guildId, ruleId, rulePayload, ct).ConfigureAwait(false);

    /// <summary>
    /// Deletes an auto moderation rule.
    /// </summary>
    public Task DeleteAutoModerationRuleAsync(string guildId, string ruleId, CancellationToken ct = default)
        => _rest.DeleteGuildAutoModerationRuleAsync(guildId, ruleId, ct);

    // ---- Stage instance management ----

    /// <summary>
    /// Creates a stage instance.
    /// </summary>
    public async Task<DiscordStageInstance?> CreateStageInstanceAsync(string channelId, string topic, int? privacyLevel = null, CancellationToken ct = default)
    {
        var payload = new CreateStageInstanceRequest { channel_id = channelId, topic = topic, privacy_level = privacyLevel ?? 2 };
        return await _rest.PostStageInstanceAsync<DiscordStageInstance>(payload, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Modifies a stage instance.
    /// </summary>
    public async Task<DiscordStageInstance?> ModifyStageInstanceAsync(string channelId, string? topic = null, int? privacyLevel = null, CancellationToken ct = default)
    {
        var payload = new ModifyStageInstanceRequest { topic = topic, privacy_level = privacyLevel };
        return await _rest.PatchStageInstanceAsync<DiscordStageInstance>(channelId, payload, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a stage instance.
    /// </summary>
    public Task DeleteStageInstanceAsync(string channelId, CancellationToken ct = default)
        => _rest.DeleteStageInstanceAsync(channelId, ct);

    // ---- Scheduled event management ----

    /// <summary>
    /// Creates a guild scheduled event from the JSON body Discord's "Create Guild Scheduled Event" takes. The body is a
    /// JsonElement because the library writes JSON without reflection, so it can't write an anonymous type or a
    /// dictionary (it throws NotSupportedException).
    /// Example: using JsonDocument body = JsonDocument.Parse("""{"name":"Game night","privacy_level":2,"entity_type":3,"scheduled_start_time":"2027-01-01T18:00:00Z","scheduled_end_time":"2027-01-01T20:00:00Z","entity_metadata":{"location":"The lobby"}}"""); await bot.CreateScheduledEventAsync(guildId, body.RootElement);
    /// </summary>
    public async Task<DiscordScheduledEvent?> CreateScheduledEventAsync(string guildId, JsonElement eventPayload, CancellationToken ct = default)
        => await _rest.PostGuildScheduledEventAsync<DiscordScheduledEvent>(guildId, eventPayload, ct).ConfigureAwait(false);

    /// <summary>
    /// Modifies a guild scheduled event with the JSON body Discord's "Modify Guild Scheduled Event" takes (only the
    /// fields to change). See <see cref="CreateScheduledEventAsync(string, JsonElement, CancellationToken)"/> for why it is a JsonElement.
    /// </summary>
    public async Task<DiscordScheduledEvent?> ModifyScheduledEventAsync(string guildId, string eventId, JsonElement eventPayload, CancellationToken ct = default)
        => await _rest.PatchGuildScheduledEventAsync<DiscordScheduledEvent>(guildId, eventId, eventPayload, ct).ConfigureAwait(false);

    /// <summary>
    /// Deletes a guild scheduled event.
    /// </summary>
    public Task DeleteScheduledEventAsync(string guildId, string eventId, CancellationToken ct = default)
        => _rest.DeleteGuildScheduledEventAsync(guildId, eventId, ct);

    // ---- Invite management ----

    /// <summary>
    /// Creates an invite for a channel.
    /// Example: await bot.CreateInviteAsync(channelId, maxAge: 86400, maxUses: 10);
    /// </summary>
    public async Task<DiscordInvite?> CreateInviteAsync(string channelId, int? maxAge = null, int? maxUses = null, bool? temporary = null, bool? unique = null, CancellationToken ct = default)
    {
        var payload = new CreateInviteRequest { max_age = maxAge, max_uses = maxUses, temporary = temporary, unique = unique };
        return await _rest.PostChannelInviteAsync<DiscordInvite>(channelId, payload, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets all invites for a channel.
    /// </summary>
    public async Task<IEnumerable<DiscordInvite>> GetChannelInvitesAsync(string channelId, CancellationToken ct = default)
    {
        var result = await _rest.GetChannelInvitesAsync<DiscordInvite[]>(channelId, ct).ConfigureAwait(false);
        return result ?? [];
    }

    /// <summary>
    /// Gets all invites for a guild.
    /// </summary>
    public async Task<IEnumerable<DiscordInvite>> GetGuildInvitesAsync(string guildId, CancellationToken ct = default)
    {
        var result = await _rest.GetGuildInvitesAsync<DiscordInvite[]>(guildId, ct).ConfigureAwait(false);
        return result ?? [];
    }

    // ---- Current user management ----

    /// <summary>
    /// Modifies the bot's own username and/or avatar.
    /// Example: await bot.ModifyCurrentUserAsync(username: "NewBotName");
    /// </summary>
    /// <param name="avatarBase64">The new avatar as base64 (PNG, JPEG or GIF; the data URI Discord needs is built for you) or as a data URI such as "data:image/png;base64,..."; a URL is refused</param>
    public Task<DiscordUser?> ModifyCurrentUserAsync(string? username = null, string? avatarBase64 = null, CancellationToken ct = default)
    {
        var payload = new ModifyCurrentUserRequest { username = username, avatar = ImageData.ToDataUri(avatarBase64, nameof(avatarBase64)) };
        return _rest.PatchCurrentUserAsync<DiscordUser>(payload, ct);
    }

    /// <summary>
    /// Sets the bot's online status (online, idle, dnd, invisible).
    /// Example: await bot.SetStatusAsync(PresenceStatus.DoNotDisturb);
    /// </summary>
    public Task SetStatusAsync(PresenceStatus status)
        => BroadcastPresenceAsync(GetStatusString(status), null);

    /// <summary>
    /// Sets the bot's online status using a raw string.
    /// Example: await bot.SetStatusAsync("dnd");
    /// </summary>
    public Task SetStatusAsync(string status)
        => BroadcastPresenceAsync(status, null);

    /// <summary>
    /// Sets the bot's presence to "Playing {name}".
    /// Example: await bot.SetGameAsync("Minecraft");
    /// </summary>
    public async Task SetGameAsync(string name, string status = "online")
    {
        BotActivity[] activities = [BotActivity.Game(name)];
        await BroadcastPresenceAsync(status, activities).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the bot's presence to "Watching {name}".
    /// Example: await bot.SetWatchingAsync("YouTube");
    /// </summary>
    public async Task SetWatchingAsync(string name, string status = "online")
    {
        BotActivity[] activities = [BotActivity.Watching(name)];
        await BroadcastPresenceAsync(status, activities).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the bot's presence to "Listening to {name}".
    /// Example: await bot.SetListeningAsync("Spotify");
    /// </summary>
    public async Task SetListeningAsync(string name, string status = "online")
    {
        BotActivity[] activities = [BotActivity.Listening(name)];
        await BroadcastPresenceAsync(status, activities).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the bot's presence to "Streaming {name}" with a Twitch/YouTube URL.
    /// Example: await bot.SetStreamingAsync("Live coding!", "https://twitch.tv/myChannel");
    /// </summary>
    public async Task SetStreamingAsync(string name, string url, string status = "online")
    {
        BotActivity[] activities = [BotActivity.Streaming(name, url)];
        await BroadcastPresenceAsync(status, activities).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the bot's presence to "Competing in {name}".
    /// Example: await bot.SetCompetingAsync("a tournament");
    /// </summary>
    public async Task SetCompetingAsync(string name, string status = "online")
    {
        BotActivity[] activities = [BotActivity.Competing(name)];
        await BroadcastPresenceAsync(status, activities).ConfigureAwait(false);
    }

    /// <summary>
    /// Full presence control. Sets status and activities across all gateway connections, together. Each connection keeps
    /// it for its later fresh logins, and the bot keeps it for shards that start later (a reshard, a shard handed over
    /// by the coordinator, shards started after this call), which get it when they connect. Like the rest of the
    /// presence methods, it waits until each connection's session is ready.
    /// Example: await bot.SetPresenceAsync("dnd", [BotActivity.Game("hidden")]);
    /// </summary>
    /// <param name="status">Status string: "online", "dnd", "idle", or "invisible"</param>
    /// <param name="activities">Optional array of BotActivity objects</param>
    /// <param name="since">Unix timestamp in milliseconds of when the client went idle, or null</param>
    /// <param name="afk">Whether the client is AFK</param>
    public async Task SetPresenceAsync(string status, BotActivity[]? activities = null, long? since = null, bool afk = false)
    {
        await BroadcastPresenceAsync(status, activities, since, afk).ConfigureAwait(false);
    }

    /// <summary>
    /// Full presence control using enum status.
    /// Example: await bot.SetPresenceAsync(PresenceStatus.DoNotDisturb, [BotActivity.Game("invisible")]);
    /// </summary>
    public Task SetPresenceAsync(PresenceStatus status, BotActivity[]? activities = null, long? since = null, bool afk = false)
        => SetPresenceAsync(GetStatusString(status), activities, since, afk);

    private sealed record PresenceSetting(string Status, BotActivity[]? Activities, long? Since, bool Afk);

    // The last presence set, given to shards that start later (a reshard, a shard a coordinator hands over, a start after the call)
    private volatile PresenceSetting? _presence;

    private async Task BroadcastPresenceAsync(string status, BotActivity[]? activities, long? since = null, bool afk = false)
    {
        _presence = new PresenceSetting(status, activities, since, afk);
        List<Task> sends = [];
        if (_gateway != null) sends.Add(_gateway.UpdatePresenceAsync(status, activities, since, afk));
        if (_shardManager != null)
            foreach (int sid in _shardManager.GetShardIds())
            {
                if (_shardManager.GetShard(sid) is { } s) sends.Add(s.Gateway.UpdatePresenceAsync(status, activities, since, afk));
            }
        if (_workerShards != null)
            foreach (int wid in _workerShards.GetShardIds())
            {
                if (_workerShards.GetShard(wid) is { } s) sends.Add(s.Gateway.UpdatePresenceAsync(status, activities, since, afk));
            }
        // Together, so one connection that isn't ready yet doesn't hold up the others
        await Task.WhenAll(sends).ConfigureAwait(false);
    }

    private static string GetStatusString(PresenceStatus status) => status switch
    {
        PresenceStatus.Online => "online",
        PresenceStatus.Idle => "idle",
        PresenceStatus.DoNotDisturb => "dnd",
        PresenceStatus.Invisible => "invisible",
        _ => "online"
    };

    /// <summary>
    /// Updates the bot's nickname in a guild.
    /// Example: await bot.SetNicknameAsync(guildId, "CoolBot");
    /// </summary>
    public Task SetNicknameAsync(string guildId, string nickname, CancellationToken ct = default)
    {
        var payload = new ModifyNicknameRequest { nick = nickname };
        return _rest.PatchAsync($"/guilds/{RestRoute.CheckId(guildId)}/members/@me", payload, ct);
    }

    /// <summary>
    /// Changes how the bot looks in one server: nickname, avatar, banner and bio. Only what the update sets is sent.
    /// Status, username and the global avatar are shared by every server and can't be set per server.
    /// Throws HttpRequestException if Discord refuses, for example without the Change Nickname permission.
    /// Example: await bot.SetServerProfileAsync(guildId, new ServerProfileUpdate().WithNickname("Helper").WithBio("Ask me with /help"));
    /// </summary>
    public async Task SetServerProfileAsync(ulong guildId, ServerProfileUpdate update, string? reason = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.IsEmpty) throw new ArgumentException("The update doesn't change anything.", nameof(update));
        string route = $"/guilds/{ToId(RealGuild(guildId))}/members/@me";
        RawRestResponse reply = await _rest.SendRawAsync(HttpMethod.Patch, route, update.ToJson(), reason, ct).ConfigureAwait(false);
        if (reply.StatusCode is < 200 or > 299)
        {
            _logger.Log(LogLevel.Error, $"HTTP {reply.StatusCode} on PATCH {route}. Body: {LogText.Body(System.Text.Encoding.UTF8.GetString(reply.Body))}");
            throw new HttpRequestException($"Discord refused the profile change for server {guildId} ({reply.StatusCode}).", null, (System.Net.HttpStatusCode)reply.StatusCode);
        }
    }

    /// <summary>
    /// Checks if a member has a specific role. A user who isn't a member of the server (Discord answers 404) doesn't have it:
    /// the answer is false. Other failures throw HttpRequestException. It reads the member as <see cref="GetMemberAsync(string, string, CancellationToken, bool)"/>
    /// does: from the cache only when this process gets that server's member events (the GuildMembers intent, a cached
    /// server, its shard run here), otherwise from Discord on every call, so a role taken away or a member who left shows at once.
    /// Example: bool hasRole = await bot.MemberHasRoleAsync(guildId, userId, roleId);
    /// </summary>
    public async Task<bool> MemberHasRoleAsync(string guildId, string userId, string roleId, CancellationToken ct = default)
    {
        RestRoute.CheckId(roleId);
        DiscordMember? member;
        try
        {
            member = await GetMemberCoreAsync(guildId, userId, ct, useCache: true, notFoundExpected: true).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Discord's answer for a user who isn't in the server (or a server the bot isn't in): no, they don't have it
            return false;
        }
        return member?.HasRole(ulong.Parse(roleId, CultureInfo.InvariantCulture)) ?? false;
    }

    /// <summary>
    /// Gets the @everyone role for a guild.
    /// Example: var everyoneRole = await bot.GetEveryoneRoleAsync(guildId);
    /// </summary>
    public async Task<DiscordRole?> GetEveryoneRoleAsync(string guildId, CancellationToken ct = default)
    {
        var roles = await GetGuildRolesAsync(guildId, ct).ConfigureAwait(false);
        return roles.FirstOrDefault(r => r.Id == ulong.Parse(guildId, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Sends a direct message to a user by creating a DM channel and sending a message.
    /// Example: await bot.SendDMAsync(userId, "Hello!");
    /// </summary>
    public async Task<DiscordMessage?> SendDMAsync(string userId, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
    {
        // Create DM channel first
        CreateDMChannelRequest dmPayload = new() { recipient_id = RestRoute.CheckId(userId) };

        // Create the DM channel - Discord will return the existing one if it exists
        DiscordChannel? dmChannel = await _rest.PostAsync<DiscordChannel>("/users/@me/channels", dmPayload, ct).ConfigureAwait(false);

        if (dmChannel is not null)
        {
            // Cache the DM channel so it's available in DiscordContext
            _cache.UpsertDmChannel(dmChannel);

            return await SendMessageAsync(dmChannel.Id.ToString(CultureInfo.InvariantCulture), content, embed, ct).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// Sends a direct message to a user by creating a DM channel and sending a message.
    /// Example: await bot.SendDMAsync(userId, "Hello!");
    /// </summary>
    public Task<DiscordMessage?> SendDMAsync(ulong userId, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
        => SendDMAsync(userId.ToString(CultureInfo.InvariantCulture), content, embed, ct);

    /// <summary>
    /// Pins a message in a channel.
    /// Example: await bot.PinMessageAsync(channelId, messageId);
    /// </summary>
    public Task PinMessageAsync(ulong channelId, ulong messageId, CancellationToken ct = default)
        => _rest.PinMessageAsync(channelId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture), ct);

    /// <summary>
    /// Deletes a message from a channel.
    /// Example: await bot.DeleteMessageAsync(channelId, messageId);
    /// </summary>
    public Task DeleteMessageAsync(ulong channelId, ulong messageId, CancellationToken ct = default)
        => _rest.DeleteMessageAsync(channelId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture), ct);

    // Event handler methods for gateway events
    private void OnConnected(object? sender, EventArgs e) => DiscordEvents.RaiseConnected(this);
    private void OnSessionResumed(object? sender, EventArgs e) => DiscordEvents.RaiseSessionResumed(this);
    internal void OnDisconnected(object? sender, Exception? ex)
    {
        DiscordEvents.RaiseDisconnected(this, ex);
        // Only Discord's 4004 (authentication failed) means a bad token, read from the close code rather than the text.
        // 4003 (not authenticated: something was sent before logging in) is a different fault, and is retried. A 4004
        // that is retried (one the encrypted connection didn't trust) isn't reported either: the connection goes on.
        if (ex is WebSocketException { NativeErrorCode: 4004 } wsEx && sender is GatewayClient { WillReconnect: false })
        {
            // The close reason is text from the gateway's peer (a custom or intercepted address can send anything, with line
            // breaks): the gateway scrubs it where the error is built, and this scrubs it again for any other source of
            // the exception. A second pass over scrubbed text changes nothing, so it isn't marked twice.
            _logger.Log(LogLevel.Error, $"Authentication rejected ({LogText.Body(wsEx.Message)}). Verify your bot token in the Discord Developer Portal.");
        }
    }
    private void OnError(object? sender, Exception ex) => ReportError(ex);

    /// <summary>
    /// Lets [ShardContext] parameters look up the receiving shard, filtered to what the owner shares for the server. An unsharded gateway has no shard ID and is shard 0.
    /// Also gives the interaction this bot's server and user lists, and this bot, whose own handler class instances run it.
    /// </summary>
    internal InteractionCreateEvent WithShardLookup(InteractionCreateEvent e)
    {
        int shardId = e.ShardId ?? 0;
        ulong guildId = e.GuildId is not null && ulong.TryParse(e.GuildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong g) ? g : 0;
        return e with { ShardLookup = () => GetShard(shardId)?.SharedWith(GetShardSharing(guildId)), ServerLists = _serverLists, UserLists = _userLists, Bot = this };
    }

    // ----- Shard data sharing and owner-only shard events -----

    private readonly ConcurrentDictionary<ulong, ShardSharePermission> _shardSharing = new();
    private volatile int _shardSharingAll; // ShardSharePermission

    /// <summary>
    /// Lets handler code see some shard data for one server, through [ShardContext] parameters. Nothing is shared by
    /// default, so handlers and plugins don't learn that the bot is sharded. A server's own setting wins over
    /// <see cref="ShareShardDataWithAllServers"/>; ShardSharePermission.None for a server hides it there even if all servers share.
    /// Example: bot.ShareShardData(guildId, ShardSharePermission.Id | ShardSharePermission.Latency);
    /// </summary>
    public void ShareShardData(ulong guildId, ShardSharePermission permission) => _shardSharing[RealGuild(guildId)] = permission & ShardSharePermission.All;

    /// <summary>Lets handler code see some shard data in every server without its own setting, and in DMs.</summary>
    public void ShareShardDataWithAllServers(ShardSharePermission permission) => _shardSharingAll = (int)(permission & ShardSharePermission.All);

    /// <summary>Removes a server's own setting, so the all-servers setting applies there again.</summary>
    public void ClearShardSharing(ulong guildId) => _shardSharing.TryRemove(guildId, out _);

    /// <summary>What handler code may see for a server: its own setting, else the all-servers one. 0 means DMs.</summary>
    public ShardSharePermission GetShardSharing(ulong guildId)
        => guildId != 0 && _shardSharing.TryGetValue(guildId, out ShardSharePermission own) ? own : (ShardSharePermission)_shardSharingAll;

    /// <summary>A shard connected (READY). Code holding the bot gets this, and [OnShardConnected] handlers in the app's own or trusted assemblies.</summary>
    public event EventHandler<ShardConnectionEvent>? ShardConnected;

    /// <summary>A shard picked up its session again after a brief disconnect.</summary>
    public event EventHandler<ShardConnectionEvent>? ShardResumed;

    /// <summary>A shard lost its connection. The library reconnects by itself.</summary>
    public event EventHandler<ShardConnectionEvent>? ShardDisconnected;

    /// <summary>Raised once per Discord reset period when the bot token's fresh gateway logins run low (5% of the total, or 5).</summary>
    public event EventHandler<SessionStartsLowEvent>? SessionStartsLow;

    /// <summary>
    /// Raised for every gateway dispatch, as Discord sent it, in raw mode and in normal mode. Handlers run one at a
    /// time, in order, off the connection's receive loop: a slow handler delays the next events but not the
    /// connection, and a handler that throws is logged and reported through DiscordEvents.Error without stopping the others.
    /// Up to 100,000 events wait (RawEventQueueCapacity); past that, new events are dropped rather than holding up the
    /// connection, a warning is logged once, and <see cref="RawEventsDropped"/> counts them. Queued events that
    /// haven't run when the bot stops are dropped.
    /// On the bot object only, because it carries the shard ID.
    /// Example: bot.RawEventReceived += (_, e) => Console.WriteLine($"{e.ShardId}: {e.Name}");
    /// </summary>
    public event EventHandler<RawGatewayEvent>? RawEventReceived;

    /// <summary>For tests: the shard-connected event's handlers.</summary>
    internal EventHandler<ShardConnectionEvent>? ShardConnectedHandlers => ShardConnected;

    /// <summary>For tests: raises ShardConnected as a shard would.</summary>
    internal void RaiseShardConnected(int shardId) => RaiseOwnerEvent(ShardConnected, new ShardConnectionEvent { ShardId = shardId });

    /// <summary>For tests: the raw event's handlers.</summary>
    internal EventHandler<RawGatewayEvent>? RawEventReceivedHandlers => RawEventReceived;

    private void WireShardConnectionEvents(GatewayClient gateway, int shardId)
    {
        gateway.Connected += (_, _) => RaiseOwnerEvent(ShardConnected, new ShardConnectionEvent { ShardId = shardId });
        gateway.SessionResumed += (_, _) => RaiseOwnerEvent(ShardResumed, new ShardConnectionEvent { ShardId = shardId });
        gateway.Disconnected += (_, ex) => RaiseOwnerEvent(ShardDisconnected, new ShardConnectionEvent { ShardId = shardId, Error = ex });
    }

    // ----- Owner-only attribute handlers ([OnRawEvent], [OnShardConnected] and the rest) -----
    // The boundary is a guard for ordinary code, not a sandbox: a handler class that gets hold of the bot can call
    // TrustAssembly or subscribe to its events itself, and any code in the process can use reflection.

    /// <summary>
    /// Connects the owner-only handlers from the app's own assembly and the trusted ones to this bot's events, now and
    /// as more code registers. Handlers from any other assembly are never connected, so they get no data and no timing.
    /// </summary>
    private void WireOwnerHandlers(IEnumerable<System.Reflection.Assembly>? trusted)
    {
        List<System.Reflection.Assembly> owners = [];
        if (System.Reflection.Assembly.GetEntryAssembly() is { } entry) owners.Add(entry);
        if (trusted is not null) owners.AddRange(trusted.Where(a => a is not null && !owners.Contains(a)));
        _ownerAssemblies = [.. owners];

        _onOwnerHandlerAdded = AttachOwnerHandler;
        OwnerEventRegistry.Added += _onOwnerHandlerAdded;
        foreach (OwnerEventHandler handler in OwnerEventRegistry.Handlers) AttachOwnerHandler(handler);
    }

    /// <summary>True if owner-only handlers from this assembly run on this bot.</summary>
    internal bool IsOwnerAssembly(System.Reflection.Assembly assembly) => Array.IndexOf(_ownerAssemblies, assembly) >= 0;

    private void AttachOwnerHandler(OwnerEventHandler handler)
    {
        if (!IsOwnerAssembly(handler.Assembly))
        {
            _logger.Log(LogLevel.Debug, $"An owner-only {handler.Kind} handler in {handler.Assembly.GetName().Name} won't run: that assembly isn't the app's own or trusted.");
            return;
        }

        lock (_ownerGate)
        {
            // Wiring reads the registry after subscribing to it, so a handler registered in between arrives twice; it is attached once
            if (_ownerAttached.ContainsKey(handler)) return;
            Action detach;
            switch (handler.Kind)
            {
                case OwnerEventKind.RawEvent:
                    _ownerRaw = [.. _ownerRaw, handler];
                    detach = () => _ownerRaw = Array.FindAll(_ownerRaw, h => !ReferenceEquals(h, handler));
                    break;
                case OwnerEventKind.ShardConnected:
                {
                    EventHandler<ShardConnectionEvent> run = (_, e) => FireOwner(handler, e);
                    ShardConnected += run;
                    detach = () => ShardConnected -= run;
                    break;
                }
                case OwnerEventKind.ShardDisconnected:
                {
                    EventHandler<ShardConnectionEvent> run = (_, e) => FireOwner(handler, e);
                    ShardDisconnected += run;
                    detach = () => ShardDisconnected -= run;
                    break;
                }
                case OwnerEventKind.ShardResumed:
                {
                    EventHandler<ShardConnectionEvent> run = (_, e) => FireOwner(handler, e);
                    ShardResumed += run;
                    detach = () => ShardResumed -= run;
                    break;
                }
                case OwnerEventKind.SessionStartsLow:
                {
                    EventHandler<SessionStartsLowEvent> run = (_, e) => FireOwner(handler, e);
                    SessionStartsLow += run;
                    detach = () => SessionStartsLow -= run;
                    break;
                }
                case OwnerEventKind.StatisticsWarning:
                {
                    EventHandler<StatisticsWarning> run = (_, e) => FireOwner(handler, e);
                    StatisticsWarning += run;
                    detach = () => StatisticsWarning -= run;
                    break;
                }
                case OwnerEventKind.ServerStageChanged:
                {
                    EventHandler<ServerStageChangedEvent> run = (_, e) => FireOwner(handler, e);
                    Traffic.StageChanged += run;
                    detach = () => Traffic.StageChanged -= run;
                    break;
                }
                case OwnerEventKind.MessageQueueStopped:
                {
                    EventHandler<MessageQueueStoppedEvent> run = (_, e) => FireOwner(handler, e);
                    MessageQueueStopped += run;
                    detach = () => MessageQueueStopped -= run;
                    break;
                }
                default:
                    return;
            }
            _ownerAttached[handler] = detach;
        }
    }

    /// <summary>
    /// Takes an assembly's owner-only handlers off this bot's events and stops trusting it, so the bot holds nothing
    /// from it and it can be unloaded. Returns how many handlers were taken off.
    /// </summary>
    private int DetachOwnerHandlers(System.Reflection.Assembly assembly)
    {
        lock (_ownerGate)
        {
            OwnerEventHandler[] theirs = [.. _ownerAttached.Keys.Where(h => h.Assembly == assembly)];
            foreach (OwnerEventHandler handler in theirs)
            {
                _ownerAttached[handler]();
                _ownerAttached.Remove(handler);
            }
            _ownerAssemblies = Array.FindAll(_ownerAssemblies, a => a != assembly);
            return theirs.Length;
        }
    }

    /// <summary>Starts the handler off the raising thread; a failure is reported through DiscordEvents.Error.</summary>
    private void FireOwner(OwnerEventHandler handler, object e) => GeneratedEvents.Run(this, () => handler.Invoke(this, e));

    internal bool WantsOwnerRaw(string name)
    {
        foreach (OwnerEventHandler handler in Volatile.Read(ref _ownerRaw))
        {
            if (handler.Filter is null || handler.Filter == name) return true;
        }
        return false;
    }

    /// <summary>Runs the [OnRawEvent] handlers for one event, one at a time and in order, like RawEventReceived.</summary>
    internal async ValueTask RunOwnerRawAsync(RawGatewayEvent e)
    {
        foreach (OwnerEventHandler handler in Volatile.Read(ref _ownerRaw))
        {
            if (handler.Filter is not null && handler.Filter != e.Name) continue;
            try
            {
                await handler.Invoke(this, e).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"An [OnRawEvent] handler failed: {ex.Message}", ex);
                ReportError(ex);
            }
        }
    }

    /// <summary>Runs each handler on its own, so one that throws doesn't stop the others; failures are logged and reported as errors.</summary>
    internal void RaiseOwnerEvent<T>(EventHandler<T>? handlers, T e)
    {
        if (handlers is null) return;
        foreach (EventHandler<T> handler in handlers.GetInvocationList().Cast<EventHandler<T>>())
        {
            try { handler(this, e); }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"A {typeof(T).Name} handler failed: {ex.Message}", ex);
                ReportError(ex);
            }
        }
    }

    internal void OnInteractionCreate(object? sender, InteractionCreateEvent e)
    {
        // Replies to it go to /webhooks/{application ID}/{token}: with the ID, traffic control tells them from other webhooks
        if (Traffic.ApplicationId == 0 && ulong.TryParse(e.ApplicationId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong application))
            Traffic.ApplicationId = application;

        // In a hosted server, the client's own commands and buttons go to the client, not to this bot's handlers. The
        // command's name and type are passed as the host passes them, so before the server's list is read both decide alike;
        // with the interaction's ID the host's own decision for it is used (a click goes by the message it is on).
        if (Hosting is { } hosting && e.GuildId is not null && ulong.TryParse(e.GuildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong hostedGuild)
            && hosting.IsClientInteraction(hostedGuild, e.Id, (int)e.Type, e.Data?.CommandId ?? 0, e.Component?.CustomId ?? e.Modal?.CustomId,
                e.Data?.Name, e.Data?.CommandType ?? 1))
            return;

        InteractionCreateEvent enriched = WithShardLookup(e);

        // Populate Guild from cache if this is a guild interaction
        if (e.GuildId is not null && ulong.TryParse(e.GuildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong guildId))
        {
            if (_cache.TryGetGuild(guildId, out DiscordGuild? guild))
            {
                enriched = enriched with { Guild = guild };
                AttachGuildToInteraction(enriched, guild);
            }
            else if (!_rawMode)
            {
                // The server isn't cached: the member and the entities it names get one stand-in server (only its ID set),
                // bound to this bot, in place of the gateway's unbound placeholders
                AttachGuildToInteraction(enriched, ContextOperations.Bind(new DiscordGuild { Id = guildId, Name = string.Empty }));
            }
        }

        // Raw mode has no server entity: a resolved role's Guild is null there, as DiscordRole.Guild says
        if (_rawMode) ClearResolvedRoleGuilds(enriched);

        // The interaction's member and the entities it names act through this bot
        ContextOperations.Bind(enriched.Member);
        BindResolved(enriched.Data?.Resolved);
        BindResolved(enriched.Component?.Resolved);
        BindResolved(enriched.Modal?.Resolved);

        DiscordEvents.RaiseInteractionCreated(this, enriched);

        switch (enriched)
        {
            case { Type: InteractionType.ApplicationCommand, Data: not null }:
                TrackBackgroundTask(() => RunForServer(enriched.GuildId, () => _slashCommands.HandleAsync(enriched, _rest, StopToken)), "slash command handler");
                break;
            case { Type: InteractionType.ApplicationCommandAutocomplete, Data: not null }:
                TrackBackgroundTask(() => RunForServer(enriched.GuildId, () => _autocomplete.HandleAsync(enriched, _rest, StopToken)), "autocomplete handler");
                break;
            case { Type: InteractionType.MessageComponent, Component: not null } or { Type: InteractionType.ModalSubmit, Modal: not null }:
                TrackBackgroundTask(() => RunForServer(enriched.GuildId, () => _components.HandleAsync(enriched, _rest, StopToken)), "component/modal handler");
                break;
        }
    }

    private void BindResolved(ResolvedData? resolved)
    {
        if (resolved is null) return;
        ContextOperations.Bind(resolved.Users?.Values);
        ContextOperations.Bind(resolved.Members?.Values);
        ContextOperations.Bind(resolved.Channels?.Values);
        ContextOperations.Bind(resolved.Messages?.Values);
    }

    /// <summary>Sets the Guild of the roles an interaction names to null (raw mode), in place of the gateway's placeholder server.</summary>
    private static void ClearResolvedRoleGuilds(InteractionCreateEvent e)
    {
        if ((e.Data?.Resolved ?? e.Component?.Resolved ?? e.Modal?.Resolved)?.Roles is not { } roles) return;
        foreach (DiscordRole role in roles.Values) role.Guild = null!;
    }

    /// <summary>
    /// Replaces the placeholder guild on the interaction's member and resolved entities with the cached one, or with a
    /// stand-in bound to the bot when the server isn't cached.
    /// </summary>
    private static void AttachGuildToInteraction(InteractionCreateEvent e, DiscordGuild guild)
    {
        if (e.Member is { } member)
        {
            member.Guild = guild;
        }

        if ((e.Data?.Resolved ?? e.Component?.Resolved ?? e.Modal?.Resolved) is not { } resolved) return;

        if (resolved.Members is not null)
        {
            foreach (DiscordMember resolvedMember in resolved.Members.Values) resolvedMember.Guild = guild;
        }
        if (resolved.Roles is not null)
        {
            foreach (DiscordRole role in resolved.Roles.Values) role.Guild = guild;
        }
        if (resolved.Channels is not null)
        {
            foreach (DiscordChannel channel in resolved.Channels.Values) channel.Guild = guild;
        }
    }

    private void TrackBackgroundTask(Func<Task> handler, string description)
    {
        Task task = FireAndForget(handler, description);
        _fireAndForgetTasks[task] = 0;
        _ = task.ContinueWith(
            static (finished, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(finished, out _),
            _fireAndForgetTasks,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task FireAndForget(Func<Task> handler, string description)
    {
        // Leave the gateway receive loop before user code runs, so a slow handler can't stall it
        await Task.Yield();

        try
        {
            await handler().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, $"Unhandled exception in {description}: {ex.Message}", ex);
        }
    }

    internal void OnMessageCreate(object? sender, MessageCreateEventRaw rawMsg)
    {
        try
        {
            // Parse IDs
            if (!ulong.TryParse(rawMsg.Id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong messageId)) return;
            if (!ulong.TryParse(rawMsg.ChannelId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong channelId)) return;
            ulong authorId = rawMsg.Author.Id;

            ulong? guildId = rawMsg.GuildId != null && ulong.TryParse(rawMsg.GuildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsedGuildId)
                ? parsedGuildId
                : null;
            DiscordGuild? guild = guildId is { } gid && _cache.TryGetGuild(gid, out DiscordGuild cachedGuild) ? cachedGuild : null;

            // Prefer the cached member's user, then the full author from the event
            DiscordUser? author = null;
            if (guild != null && _cache.TryGetMember(guild.Id, authorId, out DiscordMember member))
            {
                author = member.User;
            }

            if (author == null)
            {
                author = rawMsg.AuthorUser ?? new DiscordUser
                {
                    Id = authorId,
                    Username = rawMsg.Author.Username,
                    Bot = rawMsg.Author.Bot
                };
                // Cache this user for future lookups
                _cache.UpsertUser(author);
            }

            if (!_cache.TryGetChannel(channelId, out DiscordChannel channel))
            {
                channel = CreateUncachedChannel(channelId, guildId, guild);
            }

            // Their helpers act through this bot, cached or not
            ContextOperations.Bind(author);
            ContextOperations.Bind(channel);

            // Create enriched event
            MessageCreateEvent evt = new()
            {
                Id = messageId,
                Channel = channel,
                Guild = guild,
                Content = rawMsg.Content,
                Author = author
            };

            // Raise MessageCreated for all messages (guild and DM)
            DiscordEvents.RaiseMessageCreated(this, evt);

            // Also raise DirectMessageReceived for DMs
            if (rawMsg.GuildId is null)
            {
                CommandContext ctx = new(rawMsg.ChannelId, rawMsg, _rest);
                DiscordEvents.RaiseDirectMessageReceived(this, new DirectMessageEvent { Message = rawMsg, Context = ctx });
            }
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Warning, $"Failed to process MESSAGE_CREATE event: {LogText.Body(ex.Message)}");
        }
    }

    /// <summary>
    /// Builds a stand-in for a channel the cache doesn't know, so its messages still reach handlers. It isn't cached:
    /// a DM stand-in has no recipients and a guild one doesn't know its real type, and a cached one would be returned by
    /// GetChannelAsync in place of the real channel. GetChannelAsync caches the real one when it reads it.
    /// </summary>
    private DiscordChannel CreateUncachedChannel(ulong channelId, ulong? guildId, DiscordGuild? guild)
    {
        if (guildId is null)
        {
            return new DiscordChannel { Id = channelId, Type = (int)ChannelType.DM };
        }

        return new DiscordChannel { Id = channelId, Type = (int)ChannelType.GuildText, Guild_Id = guildId, Guild = guild };
    }

    internal void OnGuildCreate(object? sender, GuildCreateEvent evt)
    {
        DiscordGuild guild = _cache.UpsertGuild(evt.Guild);

        // Cache channels from GUILD_CREATE
        if (evt.Channels is not null && evt.Channels.Length > 0)
        {
            _cache.SetChannels(evt.Guild.Id, evt.Channels, keepThreads: false);
        }

        // Cache members from GUILD_CREATE. Discord lists only some of them for a large server (member_count is the real
        // number), so a partial list is merged: replacing with it would drop members the cache already has, which is
        // what happens when a bot reconnects. A complete list replaces, so members who left while it was away are gone.
        if (evt.Members is not null && evt.Members.Length > 0)
        {
            if (evt.Guild.Member_Count is int count && evt.Members.Length < count)
                _cache.MergeCreateMembers(evt.Guild.Id, evt.Members);
            else
                _cache.SetMembers(evt.Guild.Id, evt.Members);
        }

        // Cache threads from GUILD_CREATE (threads are channels)
        if (evt.Threads is not null && evt.Threads.Length > 0)
        {
            foreach (DiscordChannel thread in evt.Threads)
            {
                _cache.UpsertChannel(evt.Guild.Id, thread);
            }
        }

        DiscordEvents.RaiseGuildAdded(this, new GuildEvent { Guild = guild });

        // Auto-load complete guild data if enabled
        if (_autoLoadFullGuildData)
        {
            GatewayClient? sendingGateway = sender as GatewayClient ?? _gateway;
            // Tracked, so stopping waits for it (it ends when the bot's token is cancelled) rather than leaving it running
            TrackBackgroundTask(async () =>
            {
                try
                {
                    await LoadCompleteGuildDataAsync(evt.Guild.Id, evt.Channels, evt.Members, sendingGateway).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Log(LogLevel.Warning, $"Failed to load complete guild data for {evt.Guild.Id}: {LogText.Body(ex.Message)}");
                }
            }, "guild data load");
        }
    }

    private void OnGuildUpdate(object? sender, DiscordGuild g)
    {
        DiscordGuild guild = _cache.UpsertGuild(g);
        DiscordEvents.RaiseGuildUpdated(this, new GuildEvent { Guild = guild });
    }

    private void OnGuildDelete(object? sender, ulong gid)
    {
        _cache.RemoveGuild(gid);
        DiscordEvents.RaiseGuildRemoved(this, gid.ToString(CultureInfo.InvariantCulture));
    }

    private void OnGuildEmojisUpdate(object? sender, GuildEmojisUpdateEvent e)
    {
        _cache.SetEmojis(e.GuildId, e.Emojis);
        DiscordEvents.RaiseGuildEmojisUpdated(this, e);
    }

    private void OnVoiceStateUpdate(object? sender, VoiceStateUpdateEvent e)
    {
        DiscordEvents.RaiseVoiceStateUpdated(this, e);
    }

    private void OnPresenceUpdate(object? sender, PresenceUpdateEvent e)
    {
        DiscordEvents.RaisePresenceUpdated(this, e);
    }

    private void OnTypingStart(object? sender, TypingStartEvent e)
    {
        DiscordEvents.RaiseTypingStarted(this, e);
    }

    private void OnWebhooksUpdate(object? sender, WebhooksUpdateEvent e)
    {
        DiscordEvents.RaiseWebhooksUpdated(this, e);
    }

    private void OnInviteCreate(object? sender, InviteCreateEvent e)
    {
        DiscordEvents.RaiseInviteCreated(this, e);
    }

    private void OnInviteDelete(object? sender, InviteDeleteEvent e)
    {
        DiscordEvents.RaiseInviteDeleted(this, e);
    }

    private void OnGuildIntegrationsUpdate(object? sender, GuildIntegrationsUpdateEvent e)
    {
        DiscordEvents.RaiseGuildIntegrationsUpdated(this, e);
    }

    private void OnAutoModerationRuleCreated(object? sender, AutoModerationRuleCreatedEvent e)
    {
        DiscordEvents.RaiseAutoModerationRuleCreated(this, e);
    }

    private void OnAutoModerationRuleUpdated(object? sender, AutoModerationRuleUpdatedEvent e)
    {
        DiscordEvents.RaiseAutoModerationRuleUpdated(this, e);
    }

    private void OnAutoModerationRuleDeleted(object? sender, AutoModerationRuleDeletedEvent e)
    {
        DiscordEvents.RaiseAutoModerationRuleDeleted(this, e);
    }

    private void OnAutoModerationActionExecution(object? sender, AutoModerationActionExecutionEvent e)
    {
        DiscordEvents.RaiseAutoModerationActionExecution(this, e);
    }

    private void OnStageInstanceCreated(object? sender, StageInstanceCreatedEvent e)
    {
        DiscordEvents.RaiseStageInstanceCreated(this, e);
    }

    private void OnStageInstanceUpdated(object? sender, StageInstanceUpdatedEvent e)
    {
        DiscordEvents.RaiseStageInstanceUpdated(this, e);
    }

    private void OnStageInstanceDeleted(object? sender, StageInstanceDeletedEvent e)
    {
        DiscordEvents.RaiseStageInstanceDeleted(this, e);
    }

    private void OnGuildScheduledEventCreated(object? sender, GuildScheduledEventCreatedEvent e)
    {
        DiscordEvents.RaiseGuildScheduledEventCreated(this, e);
    }

    private void OnGuildScheduledEventUpdated(object? sender, GuildScheduledEventUpdatedEvent e)
    {
        DiscordEvents.RaiseGuildScheduledEventUpdated(this, e);
    }

    private void OnGuildScheduledEventDeleted(object? sender, GuildScheduledEventDeletedEvent e)
    {
        DiscordEvents.RaiseGuildScheduledEventDeleted(this, e);
    }

    private void OnGuildScheduledEventUserAdded(object? sender, GuildScheduledEventUserAddedEvent e)
    {
        DiscordEvents.RaiseGuildScheduledEventUserAdded(this, e);
    }

    private void OnGuildScheduledEventUserRemoved(object? sender, GuildScheduledEventUserRemovedEvent e)
    {
        DiscordEvents.RaiseGuildScheduledEventUserRemoved(this, e);
    }

    private void OnIntegrationCreated(object? sender, IntegrationCreatedEvent e)
    {
        DiscordEvents.RaiseIntegrationCreated(this, e);
    }

    private void OnIntegrationUpdated(object? sender, IntegrationUpdatedEvent e)
    {
        DiscordEvents.RaiseIntegrationUpdated(this, e);
    }

    private void OnIntegrationDeleted(object? sender, IntegrationDeletedEvent e)
    {
        DiscordEvents.RaiseIntegrationDeleted(this, e);
    }

    private void OnVoiceServerUpdate(object? sender, VoiceServerUpdateEvent e)
    {
        DiscordEvents.RaiseVoiceServerUpdated(this, e);
    }

    private void OnGuildJoinRequestCreated(object? sender, GuildJoinRequestCreatedEvent e)
    {
        DiscordEvents.RaiseGuildJoinRequestCreated(this, e);
    }

    private void OnGuildJoinRequestUpdated(object? sender, GuildJoinRequestUpdatedEvent e)
    {
        DiscordEvents.RaiseGuildJoinRequestUpdated(this, e);
    }

    private void OnGuildJoinRequestDeleted(object? sender, GuildJoinRequestDeletedEvent e)
    {
        DiscordEvents.RaiseGuildJoinRequestDeleted(this, e);
    }

    private void OnPollVoteAdded(object? sender, PollVoteAddedEvent e)
    {
        DiscordEvents.RaisePollVoteAdded(this, e);
    }

    private void OnPollVoteRemoved(object? sender, PollVoteRemovedEvent e)
    {
        DiscordEvents.RaisePollVoteRemoved(this, e);
    }

    /// <summary>The cached guild, or a stand-in with only its ID, bound to this bot either way.</summary>
    private DiscordGuild GuildOrStandIn(ulong guildId)
        => _cache.TryGetGuild(guildId, out DiscordGuild g) ? g : ContextOperations.Bind(new DiscordGuild { Id = guildId, Name = string.Empty });

    private void OnChannelCreate(object? sender, DiscordChannel ch)
    {
        ulong? gid = ch.Guild_Id;
        if (gid is null)
        {
            _logger.Log(LogLevel.Information, $"DM channel created (id={ch.Id}, type={ch.Type}).");
            return; // do not cache DM channels
        }
        _cache.UpsertChannel(gid.Value, ch);
        DiscordGuild guild = GuildOrStandIn(gid.Value);
        DiscordEvents.RaiseChannelCreated(this, new ChannelEvent { Channel = ch, Guild = guild });
    }

    private void OnChannelUpdate(object? sender, DiscordChannel ch)
    {
        ulong? gid = ch.Guild_Id;
        if (gid is null)
        {
            _logger.Log(LogLevel.Information, $"DM channel updated (id={ch.Id}, type={ch.Type}).");
            return;
        }
        _cache.UpsertChannel(gid.Value, ch);
        DiscordGuild guild = GuildOrStandIn(gid.Value);
        DiscordEvents.RaiseChannelUpdated(this, new ChannelEvent { Channel = ch, Guild = guild });
    }

    private void OnChannelDelete(object? sender, DiscordChannel ch)
    {
        ulong? gid = ch.Guild_Id;
        if (gid is null)
        {
            _logger.Log(LogLevel.Information, $"DM channel deleted (id={ch.Id}, type={ch.Type}).");
            return;
        }
        _cache.RemoveChannel(gid.Value, ch.Id);
        ContextOperations.Bind(ch);
        DiscordGuild guild = GuildOrStandIn(gid.Value);
        DiscordEvents.RaiseChannelDeleted(this, new ChannelEvent { Channel = ch, Guild = guild });
    }

    private void OnGuildRoleCreate(object? sender, GatewayRoleEvent e)
    {
        _cache.UpsertRole(e.GuildId, e.Role);
        DiscordGuild guild = GuildOrStandIn(e.GuildId);
        DiscordEvents.RaiseRoleCreated(this, new RoleEvent { Role = e.Role, Guild = guild });
    }

    private void OnGuildRoleUpdate(object? sender, GatewayRoleEvent e)
    {
        _cache.UpsertRole(e.GuildId, e.Role);
        DiscordGuild guild = GuildOrStandIn(e.GuildId);
        DiscordEvents.RaiseRoleUpdated(this, new RoleEvent { Role = e.Role, Guild = guild });
    }

    private void OnGuildRoleDelete(object? sender, GatewayRoleEvent e)
    {
        _cache.RemoveRole(e.GuildId, e.Role.Id);
        DiscordGuild guild = GuildOrStandIn(e.GuildId);
        DiscordEvents.RaiseRoleDeleted(this, new RoleEvent { Role = e.Role, Guild = guild });
    }

    private void OnThreadCreate(object? sender, DiscordChannel thread)
    {
        ulong? gid = thread.Guild_Id;
        if (gid is null) return;
        _cache.UpsertChannel(gid.Value, thread);
        DiscordGuild guild = GuildOrStandIn(gid.Value);
        DiscordEvents.RaiseThreadCreated(this, new ThreadEvent { Thread = thread, Guild = guild });
    }

    private void OnThreadUpdate(object? sender, DiscordChannel thread)
    {
        ulong? gid = thread.Guild_Id;
        if (gid is null) return;
        _cache.UpsertChannel(gid.Value, thread);
        DiscordGuild guild = GuildOrStandIn(gid.Value);
        DiscordEvents.RaiseThreadUpdated(this, new ThreadEvent { Thread = thread, Guild = guild });
    }

    private void OnThreadDelete(object? sender, DiscordChannel thread)
    {
        ulong? gid = thread.Guild_Id;
        if (gid is null) return;
        _cache.RemoveChannel(gid.Value, thread.Id);
        ContextOperations.Bind(thread);
        DiscordGuild guild = GuildOrStandIn(gid.Value);
        DiscordEvents.RaiseThreadDeleted(this, new ThreadEvent { Thread = thread, Guild = guild });
    }

    private void OnGuildMemberAdd(object? sender, GatewayMemberEvent e)
    {
        _cache.UpsertMember(e.GuildId, e.Member);
        DiscordGuild guild = GuildOrStandIn(e.GuildId);
        DiscordEvents.RaiseMemberJoined(this, new MemberEvent { Member = e.Member, User = e.Member.User, Guild = guild });
    }

    private void OnGuildMemberUpdate(object? sender, GatewayMemberEvent e)
    {
        _cache.UpsertMember(e.GuildId, e.Member);
        DiscordGuild guild = GuildOrStandIn(e.GuildId);
        DiscordEvents.RaiseMemberUpdated(this, new MemberEvent { Member = e.Member, User = e.Member.User, Guild = guild });
    }

    private void OnGuildMemberRemove(object? sender, GatewayMemberEvent e)
    {
        _cache.RemoveMember(e.GuildId, e.Member.User.Id);
        ContextOperations.Bind(e.Member);
        DiscordGuild guild = GuildOrStandIn(e.GuildId);
        DiscordEvents.RaiseMemberLeft(this, new MemberEvent { Member = e.Member, User = e.Member.User, Guild = guild });
    }

    private void OnGuildMembersChunk(object? sender, GuildMembersChunkEvent e)
    {
        // The members belong to this bot and to its cached server before a handler sees them (as for a member that joined),
        // so member.KickAsync() acts through this bot and member.Guild is the server. Bound first: a server that isn't
        // cached keeps no members, but the members are still given to the handlers. (Raw mode wires no chunk event, and
        // binds without a server if it ever did.)
        ContextOperations.Bind(e.Members);
        _cache.UpsertMembers(e.GuildId, e.Members);

        // The event's server and its members' server are the same object, as the event documents: the cached server, or for
        // a server that isn't cached (the cache set none on its members) the stand-in bound to this bot. Raw mode has no server.
        DiscordGuild? chunkGuild = _cache.Disabled ? null : GuildOrStandIn(e.GuildId);
        if (chunkGuild is not null)
        {
            foreach (DiscordMember member in e.Members)
            {
                member.Guild = chunkGuild;
            }
        }

        // Raise public event
        DiscordEvents.RaiseGuildMembersChunk(this, chunkGuild is null ? e : e with { Guild = chunkGuild });

        _logger.Log(LogLevel.Debug, $"Received member chunk {e.ChunkIndex + 1}/{e.ChunkCount} for guild {e.GuildId} ({e.Members.Length} members)");

        // The last chunk of the library's own request ends its wait. A chunk of anyone else's request for the same server
        // (an app's SendRawAsync, a hosted client's) has another nonce, or none, and must not: GuildReady would come early.
        if (e.ChunkIndex == e.ChunkCount - 1
            && _pendingMemberChunks.TryGetValue(e.GuildId, out int request)
            && string.Equals(e.Nonce, MemberRequestNonce(request), StringComparison.Ordinal)
            && _pendingMemberChunks.TryRemove(new KeyValuePair<ulong, int>(e.GuildId, request))
            && _cache.TryGetGuild(e.GuildId, out DiscordGuild guild))
        {
            _logger.Log(LogLevel.Information, $"Guild {LogText.Body(guild.Name)} ({e.GuildId}) is fully loaded");
            DiscordEvents.RaiseGuildReady(this, new GuildEvent { Guild = guild });
        }
    }

    private void OnGuildBanAdd(object? sender, GatewayUserEvent e)
    {
        _cache.RemoveMember(e.GuildId, e.User.Id);
        ContextOperations.Bind(e.User);
        DiscordGuild guild = GuildOrStandIn(e.GuildId);
        DiscordEvents.RaiseBanAdded(this, new BanEvent { User = e.User, Guild = guild, Member = null });
    }

    private void OnGuildBanRemove(object? sender, GatewayUserEvent e)
    {
        ContextOperations.Bind(e.User);
        DiscordGuild guild = GuildOrStandIn(e.GuildId);
        DiscordEvents.RaiseBanRemoved(this, new BanEvent { User = e.User, Guild = guild, Member = null });
    }

    /// <summary>
    /// Raw mode's bot user, from READY (raised by the gateway) and USER_UPDATE (read from the raw dispatch, which raw
    /// mode doesn't parse). Only BotUser changes: raw mode has no cache, no DiscordContext and no typed events.
    /// </summary>
    private void OnRawModeBotUser(object? sender, DiscordUser u) => _botUser = u;

    private void ReadRawModeBotUser(JsonElement data)
    {
        try
        {
            if (data.Deserialize(_json.GetTypeInfo(typeof(DiscordUser))) is DiscordUser { Id: not 0 } user) _botUser = user;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            _logger.Log(LogLevel.Warning, $"Couldn't read the bot's user from USER_UPDATE: {LogText.Body(ex.Message)}");
        }
    }

    private void OnUserUpdate(object? sender, DiscordUser u)
    {
        _botUser = u; // Store bot's own user
        _cache.UpsertUser(u); // Cache bot user so it's accessible via DiscordContext

        // Update DiscordContext.BotUser, only while this bot is the registered one
        DiscordContext.UpdateBotUser(this, u);

        DiscordEvents.RaiseBotUserUpdated(this, new BotUserEvent { User = u });
    }

    private void OnGuildAuditLogEntryCreate(object? sender, GatewayAuditLogEvent e)
    {
        DiscordGuild guild = GuildOrStandIn(e.GuildId);
        DiscordUser? user = null;
        if (e.Entry.user_id != null && ulong.TryParse(e.Entry.user_id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong uid) && _cache.TryGetUser(uid, out DiscordUser u))
            user = u;
        DiscordUser? targetUser = null;
        if (e.Entry.target_id != null && ulong.TryParse(e.Entry.target_id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong tid) && _cache.TryGetUser(tid, out DiscordUser tu))
            targetUser = tu;

        AuditLogEvent evt = new()
        {
            Entry = e.Entry,
            Guild = guild,
            User = user,
            TargetUser = targetUser
        };
        DiscordEvents.RaiseAuditLogEntryCreated(this, evt);
    }

    private void OnMessageUpdate(object? sender, MessageUpdateEvent e) => DiscordEvents.RaiseMessageUpdated(this, e);
    private void OnMessageDelete(object? sender, MessageEvent e) => DiscordEvents.RaiseMessageDeleted(this, e);
    private void OnMessageDeleteBulk(object? sender, MessageEvent e) => DiscordEvents.RaiseMessagesBulkDeleted(this, e);
    private void OnMessageReactionAdd(object? sender, ReactionEvent e) => DiscordEvents.RaiseReactionAdded(this, e);
    private void OnMessageReactionRemove(object? sender, ReactionEvent e) => DiscordEvents.RaiseReactionRemoved(this, e);
    private void OnMessageReactionRemoveAll(object? sender, MessageEvent e) => DiscordEvents.RaiseReactionsCleared(this, e);
    private void OnMessageReactionRemoveEmoji(object? sender, ReactionEvent e) => DiscordEvents.RaiseReactionsClearedForEmoji(this, e);

    private void WireGatewayEvents()
    {
        // Forward logger to static event hub (use stored delegate to allow unsubscription)
        _logger.Logged += _onLoggerLogged;

        // Only wire the single gateway here. Shards are wired by WireShard when ShardManager creates them.
        if (_gateway == null) return;

        // Basic lifecycle and message routing
        _gateway.Connected += OnConnected;
        _gateway.Identifying += OnIdentifying;
        WireShardConnectionEvents(_gateway, 0);
        _gateway.RawDispatch += (name, data, seq) => OnRawDispatch(0, name, data, seq);
        if (_rawMode)
        {
            // Raw mode: connection lifecycle and interactions only, so handlers run. No other typed events, so nothing reaches the cache.
            // The bot's own user (from READY) is kept, so BotUser and IsCurrentBot work.
            _gateway.InteractionCreate += OnInteractionCreate;
            _gateway.UserUpdate += OnRawModeBotUser;
            // A fresh session sends the servers again: the ones left while offline must not stay in the index
            _gateway.SessionReset += (_, _) => ForgetServersOfShard(0, 1);
            _gateway.SessionResumed += OnSessionResumed;
            _gateway.Disconnected += OnDisconnected;
            _gateway.Error += OnError;
            return;
        }
        _gateway.SessionResumed += OnSessionResumed;
        _gateway.Disconnected += OnDisconnected;
        _gateway.Error += OnError;
        _gateway.SessionReset += (_, _) =>
        {
            _cache.ResetAll();
            ForgetServersOfShard(0, 1); // the fresh session sends the servers again; ones left while offline must not stay
        };

        WireThreadAndPinEvents(_gateway);

        // Message events
        _gateway.MessageCreate += OnMessageCreate;

        // Slash interactions
        _gateway.InteractionCreate += OnInteractionCreate;

        // Guild events
        _gateway.GuildCreate += OnGuildCreate;
        _gateway.GuildUpdate += OnGuildUpdate;
        _gateway.GuildDelete += OnGuildDelete;
        _gateway.GuildEmojisUpdate += OnGuildEmojisUpdate;

        // Other events
        _gateway.VoiceStateUpdate += OnVoiceStateUpdate;
        _gateway.PresenceUpdate += OnPresenceUpdate;
        _gateway.TypingStart += OnTypingStart;
        _gateway.WebhooksUpdate += OnWebhooksUpdate;
        _gateway.InviteCreate += OnInviteCreate;
        _gateway.InviteDelete += OnInviteDelete;
        _gateway.GuildIntegrationsUpdate += OnGuildIntegrationsUpdate;

        // Auto Moderation events
        _gateway.AutoModerationRuleCreated += OnAutoModerationRuleCreated;
        _gateway.AutoModerationRuleUpdated += OnAutoModerationRuleUpdated;
        _gateway.AutoModerationRuleDeleted += OnAutoModerationRuleDeleted;
        _gateway.AutoModerationActionExecution += OnAutoModerationActionExecution;

        // Stage Instance events
        _gateway.StageInstanceCreated += OnStageInstanceCreated;
        _gateway.StageInstanceUpdated += OnStageInstanceUpdated;
        _gateway.StageInstanceDeleted += OnStageInstanceDeleted;

        // Guild Scheduled Event events
        _gateway.GuildScheduledEventCreated += OnGuildScheduledEventCreated;
        _gateway.GuildScheduledEventUpdated += OnGuildScheduledEventUpdated;
        _gateway.GuildScheduledEventDeleted += OnGuildScheduledEventDeleted;
        _gateway.GuildScheduledEventUserAdded += OnGuildScheduledEventUserAdded;
        _gateway.GuildScheduledEventUserRemoved += OnGuildScheduledEventUserRemoved;

        // Integration events
        _gateway.IntegrationCreated += OnIntegrationCreated;
        _gateway.IntegrationUpdated += OnIntegrationUpdated;
        _gateway.IntegrationDeleted += OnIntegrationDeleted;

        // Voice Server events
        _gateway.VoiceServerUpdate += OnVoiceServerUpdate;

        // Guild Join Request events
        _gateway.GuildJoinRequestCreated += OnGuildJoinRequestCreated;
        _gateway.GuildJoinRequestUpdated += OnGuildJoinRequestUpdated;
        _gateway.GuildJoinRequestDeleted += OnGuildJoinRequestDeleted;

        // Poll Vote events
        _gateway.PollVoteAdded += OnPollVoteAdded;
        _gateway.PollVoteRemoved += OnPollVoteRemoved;

        // Channel events
        _gateway.ChannelCreate += OnChannelCreate;
        _gateway.ChannelUpdate += OnChannelUpdate;
        _gateway.ChannelDelete += OnChannelDelete;

        // Role events
        _gateway.GuildRoleCreate += OnGuildRoleCreate;
        _gateway.GuildRoleUpdate += OnGuildRoleUpdate;
        _gateway.GuildRoleDelete += OnGuildRoleDelete;

        // Thread events
        _gateway.ThreadCreate += OnThreadCreate;
        _gateway.ThreadUpdate += OnThreadUpdate;
        _gateway.ThreadDelete += OnThreadDelete;

        // Member events
        _gateway.GuildMemberAdd += OnGuildMemberAdd;
        _gateway.GuildMemberUpdate += OnGuildMemberUpdate;
        _gateway.GuildMemberRemove += OnGuildMemberRemove;
        _gateway.GuildMembersChunk += OnGuildMembersChunk;

        // Ban events
        _gateway.GuildBanAdd += OnGuildBanAdd;
        _gateway.GuildBanRemove += OnGuildBanRemove;

        // Bot user change
        _gateway.UserUpdate += OnUserUpdate;

        // Audit log events
        _gateway.GuildAuditLogEntryCreate += OnGuildAuditLogEntryCreate;

        // Message events
        _gateway.MessageUpdate += OnMessageUpdate;
        _gateway.MessageDelete += OnMessageDelete;
        _gateway.MessageDeleteBulk += OnMessageDeleteBulk;

        // Reaction events
        _gateway.MessageReactionAdd += OnMessageReactionAdd;
        _gateway.MessageReactionRemove += OnMessageReactionRemove;
        _gateway.MessageReactionRemoveAll += OnMessageReactionRemoveAll;
        _gateway.MessageReactionRemoveEmoji += OnMessageReactionRemoveEmoji;
    }

    private readonly TaskCompletionSource _shutdownDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Stops the bot and disposes of resources: the same as <see cref="StopAsync"/>, so a bot that is only disposed
    /// (await using) still sends its queued messages, puts back slow mode and closes its connections cleanly.
    /// Never throws. A second call waits for the first to finish.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        bool first;
        Task? starting = null;
        CancellationTokenSource? startCancel = null;
        lock (_lifecycle)
        {
            first = Interlocked.Exchange(ref _disposedState, 1) == 0;
            if (first)
            {
                // From here the start in progress (if any) leaves its token to this stop, which cancels and disposes it
                starting = _startRun;
                startCancel = _startCancel;
            }
        }
        if (!first)
        {
            await _shutdownDone.Task.ConfigureAwait(false);
            return;
        }
        try
        {
            if (starting is not null)
            {
                // The start stops what it is doing, and is waited for before anything closes, so nothing it opens stays open
                await ShutdownStepAsync("cancel the start in progress", () => { startCancel!.Cancel(); return Task.CompletedTask; }).ConfigureAwait(false);
                await ShutdownStepAsync("wait for the start in progress to end", () => starting.WaitAsync(LoopStopWait)).ConfigureAwait(false);
                if (starting.IsCompleted) startCancel!.Dispose();
            }
            await ShutdownAsync().ConfigureAwait(false);
        }
        finally
        {
            _shutdownDone.TrySetResult();
        }
    }

    /// <summary>
    /// Disposes of managed resources. Prefer <see cref="DisposeAsync"/> when possible: this blocks the calling thread
    /// while queued messages are sent and the connections close. It also waits for running handlers (up to 30 seconds), so
    /// don't call it from one of this bot's own handlers: it would wait for itself, as <see cref="StopAsync"/> says.
    /// </summary>
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Create a new builder instance for configuring the bot.
    /// </summary>
    public static Builder NewBuilder() => new();

    /// <summary>
    /// Factory method for DI scenarios to create a bot instance from <see cref="DiscordBotOptions"/>.
    /// No external DI packages are required; you can register this factory with your container of choice.
    /// </summary>
    public static DiscordBot FromOptions(DiscordBotOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Token)) throw new InvalidOperationException("Token is required");
        if (!Enum.IsDefined(options.ShardMode))
            throw new ArgumentOutOfRangeException(nameof(options), "ShardMode isn't a known value.");
        // A distributed node gets its shards, and so the shard count, from the coordinator: a count or shard of its own would
        // make every shard calculation of the node wrong, so it is refused (the builder's last shard-mode call wins completely, for the same reason)
        if (options.ShardMode == ShardMode.Distributed && (options.ShardId is not null || options.TotalShards is not null))
            throw new ArgumentException("ShardId and TotalShards are for SingleProcess sharding. With ShardMode.Distributed the coordinator decides the shards and their count: leave both null.", nameof(options));
        // The same checks as the builder's WithShards, WithSharding and ForServer, so both ways refuse the same settings
        if (options.TotalShards is { } total && total < 1)
            throw new ArgumentOutOfRangeException(nameof(options), $"TotalShards must be at least 1; it is {total}. Leave it null to use Discord's recommended count.");
        if (!options.RunAllShards && options.ShardId is { } shard && (shard < 0 || (options.TotalShards is { } of && shard >= of)))
            throw new ArgumentOutOfRangeException(nameof(options), $"ShardId {shard} must be 0 or more and less than TotalShards.");
        if (options.Server == 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Server can't be 0. Leave it null for a bot in every server it is in.");
        if (!Enum.IsDefined(options.CommandRegistration))
            throw new ArgumentOutOfRangeException(nameof(options), "CommandRegistration isn't a known value.");
        // The same worker ID checks as the builder's WithDistributedWorker, made here rather than when the cluster refuses it
        if (options.ShardMode == ShardMode.Distributed && options.CoordinatorUrl is not null && options.WorkerId is { } workerId)
        {
            if (!ClusterId.IsValidId(workerId))
                throw new ArgumentException($"WorkerId must be 1 to {ClusterId.MaxIdLength} characters with no spaces, control characters or invisible formatting characters.", nameof(options));
            if (string.Equals(workerId, ShardCoordinator.OriginalCoordinatorId, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"WorkerId '{ShardCoordinator.OriginalCoordinatorId}' is the coordinator's own ID; give the worker another one.", nameof(options));
        }
        if (options.WorkerMaxShards is <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.WorkerMaxShards, "WorkerMaxShards must be at least 1, or null for no limit.");
        if (options.MinimumClusterSize < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.MinimumClusterSize, "MinimumClusterSize can't be negative; 0 means no minimum.");
        options.HeavyServers?.Validate(nameof(options));
        options.MessageQueue?.Validate();
        options.ServerHosting?.Validate();

        DiscordBot bot = new(
            options.Token,
            options.Intents,
            options.JsonOptions,
            new NativeLogger(options.MinimumLogLevel, options.LogSink),
            options.TimeProvider,
            options.PreloadGuilds,
            options.PreloadChannels,
            options.PreloadMembers,
            options.AutoLoadFullGuildData,
            options.ShardMode,
            options.ShardId,
            options.TotalShards,
            options.CoordinatorUrl,
            options.WorkerListenUrl,
            options.WorkerId,
            options.SynchronizationContext,
            options.EnableGatewayDebug,
            DiscordAddresses.Resolve(options.ApiBaseUrl, options.GatewayUrl, options.UseProxy, options.HostCertificatePin, options.HostCertificateFile, options.EncryptPlainConnections),
            options.RunAllShards && options.ShardMode == ShardMode.SingleProcess,
            options.RawMode,
            options.HeavyServers,
            options.MessageQueue,
            options.ServerHosting,
            options.Services,
            options.MinimumClusterSize,
            options.WorkerMaxShards);

        bot._homeServer = options.Server ?? 0;
        bot._registration = options.CommandRegistration;
        bot.RegisterGeneratedProviders();
        bot.WireOwnerHandlers(options.TrustedAssemblies);
        return bot;
    }

    /// <summary>
    /// Registers any manifests provided by source-generated initializers.
    /// </summary>
    private void RegisterGeneratedProviders()
    {
        // Code that registers later (loaded while running) is picked up too
        _onProviderAdded = provider =>
        {
            // Runs on the thread that registered the provider: its failure is this bot's to report, and doesn't reach that caller
            try
            {
                AddProvider(provider, resync: true);
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Warning, $"Couldn't add the commands of a generated provider that registered later: {LogText.Body(ex.Message)}", ex);
            }
        };
        GeneratedRegistry.ProviderAdded += _onProviderAdded;
        foreach (IGeneratedManifestProvider provider in GeneratedRegistry.Providers)
            AddProvider(provider, resync: false);
    }

    private bool AddProvider(IGeneratedManifestProvider provider, bool resync)
    {
        IGeneratedManifest manifest;
        try
        {
            manifest = provider.CreateManifest();
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Warning, $"Failed to register generated manifest: {ex.Message}");
            return false;
        }
        lock (_manifestGate)
        {
            if (!_providerManifests.TryAdd(provider, manifest)) return false;
        }
        RegisterGeneratedHandlers(manifest);
        // RemoveCommands may have taken the provider off between the two steps above, and then found nothing of it to
        // unregister: what was registered since would stay, unknown to the bot, so it is taken off again
        bool kept;
        lock (_manifestGate) kept = _providerManifests.TryGetValue(provider, out IGeneratedManifest? current) && ReferenceEquals(current, manifest);
        if (!kept)
        {
            UnregisterManifestHandlers(manifest);
            return false;
        }
        if (resync) CommandsChanged();
        return true;
    }

    /// <summary>Takes a manifest's handlers off the bot's command, autocomplete and component services, and off its definitions.</summary>
    private void UnregisterManifestHandlers(IGeneratedManifest manifest)
    {
        lock (_manifestGate)
        {
            _generatedManifests.Remove(manifest);
            _definitionsForGuild = null;
            _globalDefinitions = null;
        }
        _slashCommands.UnregisterGeneratedManifest(manifest);
        _autocomplete.UnregisterGenerated(manifest);
        _components.UnregisterGenerated(manifest.Components);
    }

    /// <summary>
    /// Adds the attribute commands, buttons, modals and autocomplete in an assembly loaded while the bot runs, such as a
    /// plugin, and registers its commands in the bot's servers (its one server with ForServer). Code that registers by
    /// itself when first used is picked up without this call; this makes sure, for an assembly nothing has touched yet.
    /// Returns how many sets of handlers were added (0 if they already were). On a stopped bot nothing is sent to Discord.
    /// Example: bot.AddCommands(pluginAssembly);
    /// </summary>
    public int AddCommands(System.Reflection.Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        // Runs the assembly's generated registration if it hasn't run yet; the handler above picks it up
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        int added = 0;
        foreach (IGeneratedManifestProvider provider in GeneratedRegistry.Providers)
        {
            if (provider.GetType().Assembly == assembly && AddProvider(provider, resync: false)) added++;
        }
        CommandsChanged();
        return added;
    }

    /// <summary>
    /// Removes the attribute handlers of an assembly, such as a plugin being unloaded, and takes its commands out of the
    /// bot's servers. This bot's instances of its handler classes are released. Its owner-only handlers ([OnRawEvent] and
    /// the rest) come off too, and if it was trusted (TrustAssembly) it no longer is. Its [On...] event handlers, its modal
    /// forms and its [OnCommandError] handler are removed too. The library's registries forget the assembly for every bot in the process, so
    /// call this on each bot that uses it. Nothing in this bot keeps the assembly alive afterwards, so it can be
    /// unloaded once nothing else does. Load it again to add it back: a new load is a new assembly, so call
    /// <see cref="TrustAssembly"/> with it if its owner-only handlers should run, and <see cref="AddCommands"/>.
    /// Returns how many sets of handlers were removed. On a stopped bot the handlers are still removed (so the assembly
    /// can be unloaded) and nothing is sent to Discord.
    /// Example: bot.RemoveCommands(pluginAssembly);
    /// </summary>
    public int RemoveCommands(System.Reflection.Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        DetachOwnerHandlers(assembly);
        OwnerEventRegistry.Forget(assembly);
        // Its [On...] handlers come off DiscordEvents before its class instances are released below, so no event
        // creates them again; its forms and its [OnCommandError] handler go too
        GeneratedEvents.Forget(assembly);
        ModalFormRegistry.Forget(assembly);
        CommandErrorHandlers.Forget(assembly);
        List<IGeneratedManifest> removed = [];
        lock (_manifestGate)
        {
            foreach (IGeneratedManifestProvider provider in _providerManifests.Keys.Where(p => p.GetType().Assembly == assembly).ToArray())
            {
                IGeneratedManifest manifest = _providerManifests[provider];
                _providerManifests.Remove(provider);
                _generatedManifests.Remove(manifest);
                removed.Add(manifest);
            }
            _definitionsForGuild = null;
            _globalDefinitions = null;
        }
        foreach (IGeneratedManifest manifest in removed) UnregisterManifestHandlers(manifest);
        GeneratedRegistry.Forget(assembly);
        _handlers.Forget(assembly);
        HandlerScope.Unbound.Forget(assembly);
        if (removed.Count > 0) CommandsChanged();
        return removed.Count;
    }

    /// <summary>
    /// Lets the owner-only handlers ([OnRawEvent], [OnShardConnected] and the rest) of an assembly loaded while the bot
    /// runs, such as a plugin (or a plugin loaded again after <see cref="RemoveCommands"/>), run on this bot, as
    /// Builder.TrustAssembly does at build time. Its handlers already registered are connected now, and the ones it
    /// registers later (when its code first runs, or through <see cref="AddCommands"/>) as they arrive. Returns how many
    /// handlers were connected now. Trusting an assembly already trusted connects nothing new. A stopped bot throws
    /// ObjectDisposedException.
    /// Example: bot.TrustAssembly(pluginAssembly); bot.AddCommands(pluginAssembly);
    /// </summary>
    public int TrustAssembly(System.Reflection.Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ObjectDisposedException.ThrowIf(_disposedState != 0, this);
        int connected = 0;
        // One step under the gate (it is re-entrant, and AttachOwnerHandler takes it too), so a handler the assembly
        // registers meanwhile is connected once, here or by the registry's Added event
        lock (_ownerGate)
        {
            if (Array.IndexOf(_ownerAssemblies, assembly) < 0) _ownerAssemblies = [.. _ownerAssemblies, assembly];
            foreach (OwnerEventHandler handler in OwnerEventRegistry.Handlers)
            {
                if (handler.Assembly != assembly || handler.Forgotten || _ownerAttached.ContainsKey(handler)) continue;
                AttachOwnerHandler(handler);
                if (_ownerAttached.ContainsKey(handler)) connected++;
            }
        }
        return connected;
    }

    public sealed class Builder
    {
        private string? _token;
        private DiscordIntents _intents = DiscordIntents.Guilds | DiscordIntents.GuildMessages | DiscordIntents.DirectMessages | DiscordIntents.MessageContent;
        private JsonSerializerOptions _json = new(Serialization.DiscordJsonContext.Default.Options)
        {
            // Preserve prior behavior on top of source-generated options
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = true,
            TypeInfoResolver = Serialization.DiscordJsonContext.Default
        };
        private NativeLogger _logger = new();
        private TimeProvider? _timeProvider;
        private bool _preloadGuilds;
        private bool _preloadChannels;
        private bool _preloadMembers;
        private bool _autoLoadFullGuildData = true; // Default enabled
        private CommandRegistration _registration;
        private ShardMode _shardMode = ShardMode.SingleProcess;
        private int? _shardId;
        private int? _totalShards;
        private string? _coordinatorUrl;
        private string? _workerListenUrl;
        private string? _workerId;
        private SynchronizationContext? _synchronizationContext;
        private bool _enableGatewayDebug;
        private string? _apiBaseUrl;
        private string? _gatewayUrl;
        private bool _useProxy = true;
        private string? _hostCertificatePin;
        private string? _hostCertificateFile;
        private bool _encryptPlainConnections;
        private IServiceProvider? _services;
        private int _minimumClusterSize;
        private int? _workerMaxShards;
        private bool _allShards;
        private bool _rawMode;
        private HeavyServerSettings? _heavyServers;
        private MessageQueueSettings? _messageQueueDefaults;
        private ServerHostingOptions? _serverHosting;
        private readonly List<System.Reflection.Assembly> _trustedAssemblies = [];

        /// <summary>
        /// Lets owner-only handlers ([OnRawEvent], [OnShardConnected] and the rest) in another assembly run, such as a
        /// library of your own. The app's own assembly is always trusted; nothing else is unless named here.
        /// Example: builder.TrustAssembly(typeof(MyMonitoring).Assembly)
        /// </summary>
        public Builder TrustAssembly(System.Reflection.Assembly assembly)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            if (!_trustedAssemblies.Contains(assembly)) _trustedAssemblies.Add(assembly);
            return this;
        }

        /// <summary>
        /// Turns on the built-in host, so other bots (clients) can run through this one, each seeing only its own server.
        /// Add clients with bot.Hosting!.AddClient after building. See <see cref="ServerHosting"/>.
        /// Example: builder.WithServerHosting(new ServerHostingOptions { ListenAddress = "https://+:9443/", PublicAddress = "https://bots.example.com:9443", CertificatePath = "fullchain.pem", CertificateKeyPath = "privkey.pem" })
        /// </summary>
        public Builder WithServerHosting(ServerHostingOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            _serverHosting = options;
            return this;
        }

        /// <summary>
        /// Default settings for channel message queues (see bot.EnqueueMessage). A channel's own settings, from
        /// bot.ConfigureMessageQueue, win. Defaults apply when this isn't called.
        /// Example: builder.WithMessageQueueDefaults(new MessageQueueSettings { FlushAfter = TimeSpan.FromSeconds(1) })
        /// </summary>
        public Builder WithMessageQueueDefaults(MessageQueueSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            settings.Validate();
            _messageQueueDefaults = settings;
            return this;
        }

        /// <summary>
        /// When a server counts as heavy and what is done about it (see bot.Traffic). Defaults apply when this isn't called.
        /// Example: builder.WithHeavyServers(new HeavyServerSettings { HoldBackAt = 8, SlowModeEnabled = true })
        /// </summary>
        public Builder WithHeavyServers(HeavyServerSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            settings.Validate(nameof(settings));
            _heavyServers = settings;
            return this;
        }

        /// <summary>
        /// Raw mode, for a bot that forwards Discord's events rather than handling them, such as a proxy.
        /// Every dispatch arrives through bot.RawEventReceived as Discord sent it. Interactions are still parsed, so
        /// attribute and mapped command, autocomplete, button and modal handlers run, DiscordEvents.InteractionCreated
        /// is raised, and so are the connection events (Connected, Disconnected, SessionResumed, Error and the bot's
        /// shard events). Every other typed event, the cache (including writes from REST calls), startup preloads
        /// and DiscordContext are off, so handlers find nothing cached. Send with SendRawAsync, SendRawToShardAsync,
        /// SendRawToAllShardsAsync and SendRawRestAsync.
        /// Example: builder.WithShards().WithRawMode()
        /// </summary>
        public Builder WithRawMode()
        {
            _rawMode = true;
            return this;
        }

        /// <summary>
        /// Runs every shard in this process. Leave <paramref name="totalShards"/> out to use the count Discord
        /// recommends when the bot starts, which is 1 for a small bot. Change it later without restarting the bot
        /// with RestartWithShardCountAsync. Shards log in one after another, paced by Discord's max_concurrency.
        /// Example: builder.WithShards(); // Discord's recommended count
        /// </summary>
        public Builder WithShards(int? totalShards = null)
        {
            if (totalShards is { } total) ArgumentOutOfRangeException.ThrowIfLessThan(total, 1);
            SetShardMode(ShardMode.SingleProcess, allShards: true, shardId: null, totalShards);
            return this;
        }

        /// <summary>
        /// Sets the whole shard mode at once, so the last of WithShards, WithSharding, WithDistributedCoordinator and
        /// WithDistributedWorker wins completely: nothing an earlier call set (a shard ID, a shard count, a coordinator
        /// address, a worker ID) is left to change what the last one means.
        /// </summary>
        private void SetShardMode(ShardMode mode, bool allShards, int? shardId, int? totalShards, string? coordinatorUrl = null, string? listenUrl = null, string? workerId = null)
        {
            _shardMode = mode;
            _allShards = allShards;
            _shardId = shardId;
            _totalShards = totalShards;
            _coordinatorUrl = coordinatorUrl;
            _workerListenUrl = listenUrl;
            _workerId = workerId;
        }

        /// <summary>
        /// Lets handler classes receive services through their constructors. Each bot has its own instance of each
        /// handler class, built from that bot's services the first time the bot uses the class.
        /// The bot itself is always available as DiscordBot or IDiscordBot, without this.
        /// Example: builder.WithServices(serviceProvider);
        /// </summary>
        public Builder WithServices(IServiceProvider services)
        {
            _services = services;
            return this;
        }

        /// <summary>
        /// Sets the bot token used for authentication.
        /// Example: builder.WithToken("your_bot_token_here");
        /// </summary>
        public Builder WithToken(string token)
        {
            _token = token ?? throw new ArgumentNullException(nameof(token));
            return this;
        }

        /// <summary>
        /// Sets the Discord gateway intents for the bot.
        /// Example: builder.WithIntents(DiscordIntents.Guilds | DiscordIntents.GuildMessages);
        /// </summary>
        public Builder WithIntents(DiscordIntents intents)
        {
            _intents = intents;
            return this;
        }

        /// <summary>
        /// Sets the logger instance used by the bot.
        /// Example: builder.WithLogger(new NativeLogger());
        /// </summary>
        public Builder WithLogger(NativeLogger logger)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            return this;
        }

        /// <summary>
        /// Sets JSON serialization options used for REST and gateway payloads.
        /// Example: builder.WithJsonOptions(new JsonSerializerOptions { ... });
        /// </summary>
        public Builder WithJsonOptions(JsonSerializerOptions options)
        {
            _json = options ?? throw new ArgumentNullException(nameof(options));
            return this;
        }

        /// <summary>
        /// Sets the time provider used for timing and rate limiting operations.
        /// Example: builder.WithTimeProvider(TimeProvider.System);
        /// </summary>
        public Builder WithTimeProvider(TimeProvider provider)
        {
            _timeProvider = provider ?? throw new ArgumentNullException(nameof(provider));
            return this;
        }

        /// <summary>
        /// Preload caches on Start using REST. Members require the GuildMembers intent and can be heavy.
        /// Off unless this is called (DiscordBotOptions has the same defaults); the cache fills from Discord's server
        /// events either way. Ignored in raw mode. It keeps only the servers whose events reach this process, so it is
        /// ignored on a distributed coordinator (which runs no shard), and a distributed worker runs it once, when its
        /// first shard exists, for the servers of the shards it runs by then: the servers of a shard it is given later
        /// are filled by their GUILD_CREATE, and their members are not preloaded.
        /// Example: builder.WithPreloadOnStart(guilds: true, channels: true, members: false);
        /// </summary>
        public Builder WithPreloadOnStart(bool guilds = true, bool channels = true, bool members = false)
        {
            _preloadGuilds = guilds;
            _preloadChannels = channels;
            _preloadMembers = members;
            return this;
        }

        /// <summary>
        /// Sets the synchronization context for marshaling observable collection change notifications to a specific thread (typically the UI thread).
        /// This is essential for UI frameworks like WPF, MAUI, and Avalonia that require collection changes to occur on the UI thread.
        /// Example: builder.WithSynchronizationContext(SynchronizationContext.Current);
        /// </summary>
        public Builder WithSynchronizationContext(SynchronizationContext? synchronizationContext)
        {
            _synchronizationContext = synchronizationContext;
            return this;
        }

        /// <summary>
        /// Says which one Discord server this bot is for, such as a bot running through a host (Nebula's, the built-in
        /// one or a developer's own) for its own server. Its attribute commands are registered in that server, by its
        /// ID, as soon as it starts, and nowhere else: it has no global list, so [Global] and WithCommandRegistration
        /// have no effect, and SyncGlobalCommandsAsync throws. Handlers work as usual, raw mode included. 0 is refused.
        /// Example: builder.ForServer(guildId)
        /// </summary>
        public Builder ForServer(ulong guildId)
        {
            if (guildId == 0) throw new ArgumentOutOfRangeException(nameof(guildId), "A server ID can't be 0.");
            _homeServer = guildId;
            return this;
        }

        private ulong _homeServer;

        /// <summary>
        /// Where the bot registers its attribute commands. Global (the default): one global list, sent once at start,
        /// which Discord can take up to an hour to show; each server also gets its own list as it arrives at every start
        /// (its server-only [ServerList] commands, or an empty list when it has none, which removes server commands left
        /// from an earlier version or setting), so it costs one low-priority call per server at start. PerServer: each
        /// server gets its own list with the bot's attribute commands as it arrives at every start, which shows changes at
        /// once, at the same cost of one low-priority call per server at start. [Global] or [UserInstallable] on a command
        /// makes it global either way, and [ServerList] keeps a command in its listed servers either way. A bot for one
        /// server (ForServer) ignores this. Commands can't be used in DMs unless marked [Global(AllowDMs = true)].
        /// Example: builder.WithCommandRegistration(CommandRegistration.PerServer)
        /// </summary>
        public Builder WithCommandRegistration(CommandRegistration registration)
        {
            if (!Enum.IsDefined(registration)) throw new ArgumentOutOfRangeException(nameof(registration));
            _registration = registration;
            return this;
        }

        /// <summary>
        /// Controls whether the bot automatically loads complete guild data after GUILD_CREATE.
        /// When enabled (default), fires GuildReady event when guild is fully loaded with all members, channels, roles, etc.
        /// Example: builder.WithAutoLoadFullGuildData(enabled: true);
        /// </summary>
        public Builder WithAutoLoadFullGuildData(bool enabled = true)
        {
            _autoLoadFullGuildData = enabled;
            return this;
        }

        /// <summary>
        /// Configures single-process sharding with explicit shard ID and total.
        /// Example: builder.WithSharding(shardId: 0, totalShards: 4)
        /// </summary>
        public Builder WithSharding(int shardId, int totalShards)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(shardId);
            ArgumentOutOfRangeException.ThrowIfLessThan(totalShards, 1);
            if (shardId >= totalShards) throw new ArgumentException($"ShardId {shardId} must be less than TotalShards {totalShards}");

            SetShardMode(ShardMode.SingleProcess, allShards: false, shardId, totalShards);
            return this;
        }

        /// <summary>
        /// Configures distributed sharding as the cluster's coordinator. Run one coordinator process;
        /// if it is lost, a worker takes over until it is back. The address is http:// (cluster traffic is signed and
        /// encrypted by the cluster itself, so no certificate is needed).
        /// Example: builder.WithDistributedCoordinator(listenUrl: "http://+:8443/")
        /// </summary>
        public Builder WithDistributedCoordinator(string listenUrl)
        {
            if (string.IsNullOrWhiteSpace(listenUrl)) throw new ArgumentNullException(nameof(listenUrl));

            SetShardMode(ShardMode.Distributed, allShards: false, shardId: null, totalShards: null, listenUrl: listenUrl);
            return this;
        }

        /// <summary>
        /// For the distributed coordinator: the smallest number of members (the coordinator and its workers) the cluster
        /// has. A coordinator renews leases only after hearing from more than half of the members it knows, or of this
        /// number when it is larger. Set it to the number of machines the cluster normally runs, so a coordinator that
        /// restarts where it can't reach most of them can't start shards that a worker's temporary coordinator already
        /// runs. 0 (the default) means no minimum. Set it too high and no shard starts (this is logged).
        /// Example: builder.WithDistributedCoordinator("http://+:8443/").WithMinimumClusterSize(4)
        /// </summary>
        public Builder WithMinimumClusterSize(int members)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(members);
            _minimumClusterSize = members;
            return this;
        }

        /// <summary>
        /// For a distributed worker: the most shards the coordinator gives this worker. Shards no worker has room for
        /// don't run, so the workers' limits together must cover the shard count. Without it the worker has no limit.
        /// Example: builder.WithDistributedWorker("http://192.168.1.100:8443/", "http://+:8080/", "worker-1").WithWorkerShardLimit(16)
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxShards"/> is less than 1.</exception>
        public Builder WithWorkerShardLimit(int maxShards)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxShards, 1);
            _workerMaxShards = maxShards;
            return this;
        }

        /// <summary>
        /// Configures distributed sharding as a coordinator. <paramref name="isOriginalCoordinator"/> is no longer used:
        /// a coordinator process is always the original, and workers start temporary coordinators themselves.
        /// </summary>
        [Obsolete("Use WithDistributedCoordinator(listenUrl). Workers now start a temporary coordinator themselves when the coordinator is lost.")]
        public Builder WithDistributedCoordinator(string listenUrl, bool isOriginalCoordinator)
        {
            if (string.IsNullOrWhiteSpace(listenUrl)) throw new ArgumentNullException(nameof(listenUrl));

            SetShardMode(ShardMode.Distributed, allShards: false, shardId: null, totalShards: null, listenUrl: listenUrl);
            return this;
        }

        /// <summary>
        /// Configures distributed sharding as a worker node. The worker ID is 1 to 128 characters with no spaces, control
        /// characters or invisible formatting characters, and isn't "coordinator" (the coordinator's own ID). Without
        /// one, the machine name and the listen address's port are used (for example "BUILD01-8080"), so a worker that
        /// crashes and is started again on the same machine and port comes back as the same member. An ID you give must
        /// be stable in the same way: the same on every start of the same worker. An ID that changes with each start
        /// (a random part, a container ID) makes every restart a new member, and the crashed one stays on the
        /// coordinator's member list, counted toward the majority it needs to renew any lease, until it is dropped, which
        /// the coordinator only does while it has that majority. Two machines that have the same name and listen on the
        /// same port get the same default ID: give each its own ID there, or the one that started earlier is refused
        /// (the coordinator answers 409 and logs it) and runs no shard.
        /// Example: builder.WithDistributedWorker(coordinatorUrl: "http://192.168.1.100:8080/", listenUrl: "http://+:8080/", workerId: "worker-1")
        /// </summary>
        /// <exception cref="ArgumentException">The worker ID breaks one of those rules.</exception>
        public Builder WithDistributedWorker(string coordinatorUrl, string listenUrl, string? workerId = null)
        {
            if (string.IsNullOrWhiteSpace(coordinatorUrl)) throw new ArgumentNullException(nameof(coordinatorUrl));
            if (string.IsNullOrWhiteSpace(listenUrl)) throw new ArgumentNullException(nameof(listenUrl));
            if (workerId is not null && !ClusterId.IsValidId(workerId))
                throw new ArgumentException($"A worker ID must be 1 to {ClusterId.MaxIdLength} characters with no spaces, control characters or invisible formatting characters.", nameof(workerId));
            if (string.Equals(workerId, ShardCoordinator.OriginalCoordinatorId, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"'{ShardCoordinator.OriginalCoordinatorId}' is the coordinator's own ID; give the worker another one.", nameof(workerId));

            SetShardMode(ShardMode.Distributed, allShards: false, shardId: null, totalShards: null, coordinatorUrl, listenUrl, workerId ?? ClusterId.DefaultWorkerId(listenUrl));
            return this;
        }

        /// <summary>
        /// Enables logging of outgoing gateway payloads at Debug level. Identify and Resume payloads
        /// are hidden because they carry the bot token.
        /// Default is false. Useful for diagnosing Discord 4002 or other gateway issues.
        /// Example: builder.WithGatewayDebug()
        /// </summary>
        public Builder WithGatewayDebug()
        {
            _enableGatewayDebug = true;
            return this;
        }

        /// <summary>
        /// Sends REST calls to this address instead of Discord, for example a proxy, a host (ServerHosting) or a test
        /// server that speaks Discord's API. Give the full prefix the routes follow, API version included. http:// or
        /// https://; every call carries the bot token, so use https:// unless the server is on this machine or a
        /// private network you trust. Checked when the bot is built. Distributed sharding uses it too.
        /// Example: builder.WithApiBaseUrl("https://bot.example.com/api/v10")
        /// </summary>
        public Builder WithApiBaseUrl(string apiBaseUrl)
        {
            _apiBaseUrl = apiBaseUrl ?? throw new ArgumentNullException(nameof(apiBaseUrl));
            return this;
        }

        /// <summary>
        /// Opens gateway connections to this address instead of Discord, for example a proxy, a host or a test server.
        /// ws:// or wss:// (the login carries the bot token, so prefer wss://). The library adds ?v=10&amp;encoding=json,
        /// and reconnects come back here rather than to the resume address Discord suggests. Checked when the bot is
        /// built. Distributed sharding uses it too.
        /// Example: builder.WithGatewayUrl("wss://bot.example.com/gateway")
        /// </summary>
        public Builder WithGatewayUrl(string gatewayUrl)
        {
            _gatewayUrl = gatewayUrl ?? throw new ArgumentNullException(nameof(gatewayUrl));
            return this;
        }

        /// <summary>
        /// Chooses whether calls to Discord (or the addresses above) go through the system proxy
        /// (HttpClient.DefaultProxy): REST, the gateway and the coordinator's shard count lookup. On by default. Calls
        /// between the nodes of a cluster never use a proxy, whatever this is set to: a node is called at the address it
        /// advertises, which a proxy would not reach.
        /// Example: builder.WithProxy(false)
        /// </summary>
        public Builder WithProxy(bool useProxy)
        {
            _useProxy = useProxy;
            return this;
        }

        /// <summary>
        /// Trusts the server at the addresses set with WithApiBaseUrl and WithGatewayUrl, such as a host
        /// (ServerHosting) with a self-signed certificate, by the SHA-256 fingerprint of its certificate: 64 hex digits,
        /// any case, colons between the pairs allowed. The host logs it at start and shows it as
        /// ServerHosting.CertificateFingerprint. The certificate must match it exactly and be in date; its name and issuer
        /// aren't checked. Applies to REST calls and gateway connections to those https:// and wss:// addresses only,
        /// never to Discord's. When the host's certificate is replaced, its fingerprint changes and this must be
        /// updated. Use this or WithHostCertificateFile. Checked when the bot is built.
        /// Example: builder.WithApiBaseUrl("https://bots.example.com:9443/api/v10").WithGatewayUrl("wss://bots.example.com:9443/gateway").WithHostCertificatePin("3A:F1:...")
        /// </summary>
        public Builder WithHostCertificatePin(string sha256Fingerprint)
        {
            _hostCertificatePin = sha256Fingerprint ?? throw new ArgumentNullException(nameof(sha256Fingerprint));
            return this;
        }

        /// <summary>
        /// Trusts the server at the addresses set with WithApiBaseUrl and WithGatewayUrl by a certificate file, PEM or
        /// DER (.crt, .cer, .pem): the certificates in it are the only trusted roots for those addresses, and nothing is
        /// added to the system's certificate store. Give it the host's own certificate (ServerHosting.ExportCertificatePem)
        /// or the root of your own certificate authority. The server's certificate must chain to it, be in date (an ended
        /// one is refused) and name the address's host; the name isn't checked when the server's certificate is the one in
        /// the file. Revocation isn't checked. Applies to REST calls and gateway connections to those https:// and wss://
        /// addresses only, never to Discord's. The file is read when the bot is built. Use this or WithHostCertificatePin.
        /// Example: builder.WithApiBaseUrl("https://bots.example.com:9443/api/v10").WithGatewayUrl("wss://bots.example.com:9443/gateway").WithHostCertificateFile("host.crt")
        /// </summary>
        public Builder WithHostCertificateFile(string certificatePath)
        {
            _hostCertificateFile = certificatePath ?? throw new ArgumentNullException(nameof(certificatePath));
            return this;
        }

        /// <summary>
        /// Encrypts everything sent to and from a host (ServerHosting) at a plain http:// address set with WithApiBaseUrl
        /// or ws:// address set with WithGatewayUrl, with this library's own encryption: REST calls (method, path, query,
        /// headers and body) and their replies, and every gateway message both ways. The client key never travels in the
        /// clear: both sides prove they know it with a signature, and agree new keys for each session (ECDH P-256,
        /// AES-256-GCM, one key per direction). Someone on the way sees only the host's address, sizes and timing, and
        /// can't read, change, replay or take part.
        /// <para>
        /// Off by default (plain addresses stay plain). When on, the bot refuses to connect to a host that doesn't offer
        /// it, or doesn't know its key: REST calls throw HttpRequestException, and starting fails; nothing is ever sent
        /// unencrypted instead. Only for those custom http:// and ws:// addresses: https://, wss:// and Discord's
        /// addresses are already encrypted and stay as they are. The host needs no setting for it; with
        /// ServerHostingOptions.RequireEncryption it takes only such clients.
        /// </para>
        /// Example: builder.WithApiBaseUrl("http://bots.example.com:9080/api/v10").WithGatewayUrl("ws://bots.example.com:9080/gateway").WithEncryptedPlainConnections()
        /// </summary>
        public Builder WithEncryptedPlainConnections(bool enabled = true)
        {
            _encryptPlainConnections = enabled;
            return this;
        }

        /// <summary>
        /// Builds a configured <see cref="DiscordBot"/> instance.
        /// Example: var bot = builder.Build();
        /// </summary>
        public DiscordBot Build()
        {
            if (string.IsNullOrWhiteSpace(_token))
                throw new InvalidOperationException("Token is required");

            DiscordBot bot = new(_token!, _intents, _json, _logger, _timeProvider, _preloadGuilds, _preloadChannels, _preloadMembers, _autoLoadFullGuildData,
                _shardMode, _shardId, _totalShards, _coordinatorUrl, _workerListenUrl, _workerId, _synchronizationContext, _enableGatewayDebug,
                DiscordAddresses.Resolve(_apiBaseUrl, _gatewayUrl, _useProxy, _hostCertificatePin, _hostCertificateFile, _encryptPlainConnections), _allShards, _rawMode, _heavyServers, _messageQueueDefaults, _serverHosting, _services, _minimumClusterSize, _workerMaxShards);

            bot._homeServer = _homeServer;
            bot._registration = _registration;
            bot.RegisterGeneratedProviders();
            bot.WireOwnerHandlers(_trustedAssemblies);
            return bot;
        }
    }

    /// <summary>
    /// Registers generated handlers and definitions emitted by the source generator.
    /// </summary>
    public void RegisterGeneratedHandlers(IGeneratedManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        lock (_manifestGate)
        {
            _generatedManifests.Add(manifest);
            _definitionsForGuild = null;
            _globalDefinitions = null;
        }
        _slashCommands.RegisterGeneratedManifest(manifest);
        _autocomplete.RegisterGenerated(manifest);
        foreach (ComponentHandler ch in manifest.Components)
            _components.RegisterGenerated(ch);
    }

    /// <summary>The most pages of the bot's servers read at start: 500,000 pages of 200, 100 million servers.</summary>
    internal const int MaxGuildPages = 500_000;

    /// <summary>The most pages of one server's members read at start: 100,000 pages of 1000, 100 million members.</summary>
    internal const int MaxMemberPages = 100_000;

    /// <summary>
    /// Every server the bot is in, page by page. Reading stops at a page whose last ID is the cursor it was asked with
    /// (a well-behaved server always moves on), and after <see cref="MaxGuildPages"/> pages; what was read is returned.
    /// </summary>
    internal async Task<DiscordGuild[]> GetAllCurrentUserGuildsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        List<DiscordGuild> all = new(pageSize);
        ulong? after = null;
        for (int pages = 0; pages < MaxGuildPages; pages++)
        {
            string route = $"/users/@me/guilds?limit={pageSize}" + (after is null ? string.Empty : $"&after={after}");
            DiscordGuild[] page = await _rest.GetAsync<DiscordGuild[]>(route, ct).ConfigureAwait(false) ?? [];
            if (page.Length > 0 && after is { } cursor && page[^1].Id == cursor)
            {
                _logger.Log(LogLevel.Warning, "Reading the bot's servers stopped: a page didn't move on from the one before.");
                return all.ToArray();
            }
            all.AddRange(page);
            if (page.Length < pageSize) return all.ToArray();
            after = page[^1].Id;
        }
        _logger.Log(LogLevel.Warning, $"Reading the bot's servers stopped after {MaxGuildPages} pages.");
        return all.ToArray();
    }

    private async Task PreloadAsync(CancellationToken ct)
    {
        try
        {
            if (_preloadGuilds || _preloadChannels || _preloadMembers)
            {
                long removals = _cache.RemovalStamp;
                DiscordGuild[] listed = await GetAllCurrentUserGuildsAsync(ct).ConfigureAwait(false);

                // Only the servers this process runs: no event of another process's servers would keep a copy current, and
                // the member and channel reads for them would be wasted calls and memory
                DiscordGuild[] guilds = listed.Where(g => RunsShardOf(g.Id)).ToArray();

                // These are partial guild objects, so they must not overwrite fuller data from GUILD_CREATE: they are added
                // only where the cache has no server, in one step (a GUILD_CREATE between a check and a write would be overwritten).
                // A server that was removed while the list was read (its answer may be older than its removal) stays out, and the
                // channel and member reads below skip it; the removal of another server doesn't matter.
                List<DiscordGuild> kept = new(guilds.Length);
                int removed = 0;
                foreach (DiscordGuild g in guilds)
                {
                    if (_cache.TryAddGuild(g, removals) || !_cache.WasRemovedSince(g.Id, removals)) kept.Add(g);
                    else removed++;
                }
                if (removed > 0)
                    _logger.Log(LogLevel.Information, $"Cache preload left out {removed} server(s) that were removed while the server list was read.");
                guilds = kept.ToArray();

                // One server that Discord refuses (403, 404, a 5xx) doesn't stop the servers after it
                if (_preloadChannels)
                {
                    foreach (DiscordGuild g in guilds)
                    {
                        try
                        {
                            // Stores them itself, when no event changed the server's channels during the read
                            await GetGuildChannelsAsync(g.Id.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                        {
                            _logger.Log(LogLevel.Warning, $"Cache preload of the channels of server {g.Id} failed: {LogText.Body(ex.Message)}");
                        }
                    }
                }

                if (_preloadMembers)
                {
                    foreach (DiscordGuild g in guilds)
                    {
                        try
                        {
                            await PreloadMembersAsync(g.Id, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                        {
                            _logger.Log(LogLevel.Warning, $"Cache preload of the members of server {g.Id} failed: {LogText.Body(ex.Message)}");
                        }
                    }
                }
            }
        }
        // A preload cut short by stopping isn't caught here: it ends quietly as tracked background work
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Log(LogLevel.Error, $"Cache preload failed: {LogText.Body(ex.Message)}", ex);
        }
    }

    /// <summary>
    /// The nonce the library puts on its own member request number <paramref name="request"/> (see <see cref="AwaitMemberChunks"/>).
    /// The request number is unique for the bot, so it names that one request. The nonce is "sdn-", 16 random hex digits
    /// made once when the process starts, "-" and the request number: nobody who doesn't hold the library's own value (a hosted
    /// client, say) can guess a nonce that ends a wait. At most 32 characters, Discord's limit ("Nonce can only be up to 32
    /// bytes"; a longer one is ignored and its chunks carry no nonce): 4 + 16 + 1 + up to 11 for the number.
    /// </summary>
    internal static string MemberRequestNonce(int request) => MemberNoncePrefix + request.ToString(CultureInfo.InvariantCulture);

    /// <summary>"sdn-" and the random part, made once. The random part is the library's own secret, so it isn't sent to anyone but Discord.</summary>
    private static readonly string MemberNoncePrefix = SimpleDiscordNet.Hosting.ServerHosting.LibraryNoncePrefix + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant() + "-";

    /// <summary>
    /// Notes that the member chunks of a server are awaited, and returns the number of this request. A request made
    /// while an older one still waits takes its place.
    /// </summary>
    internal int AwaitMemberChunks(ulong guildId)
    {
        int request = Interlocked.Increment(ref _memberChunkRequests);
        _pendingMemberChunks[guildId] = request;
        return request;
    }

    /// <summary>
    /// Ends the wait for a request's chunks after 30 seconds of the bot's clock and fires GuildReady then. It ends only
    /// that request: a later one for the same server (a new GUILD_CREATE) has its own timeout. Tracked, and ended by stopping.
    /// </summary>
    internal void StartMemberChunkTimeout(ulong guildId, int request)
    {
        TrackBackgroundTask(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), _time, StopToken).ConfigureAwait(false);
            if (_pendingMemberChunks.TryRemove(new KeyValuePair<ulong, int>(guildId, request)))
            {
                _logger.Log(LogLevel.Warning, $"Timeout waiting for member chunks for guild {guildId}, firing GuildReady anyway");
                if (_cache.TryGetGuild(guildId, out DiscordGuild guild))
                {
                    DiscordEvents.RaiseGuildReady(this, new GuildEvent { Guild = guild });
                }
            }
        }, "member chunk timeout");
    }

    /// <summary>
    /// Reads every member of one server, page by page, and adds the ones the cache doesn't have. The pages are a snapshot
    /// that is out of date by the time the last one arrives, so the cache isn't replaced by it: a member that joined
    /// meanwhile (a gateway event) stays, and one that left meanwhile isn't brought back.
    /// </summary>
    private async Task PreloadMembersAsync(ulong guildId, CancellationToken ct)
    {
        List<DiscordMember> all = new(1024);
        string? after = null;
        ulong cursor = 0;
        _cache.BeginMemberLoad(guildId);
        try
        {
            // Stops at a page that ends on the cursor it was asked with, and after MaxMemberPages pages
            for (int pages = 0; pages < MaxMemberPages; pages++)
            {
                var page = (await ListGuildMembersAsync(guildId.ToString(CultureInfo.InvariantCulture), 1000, after, ct).ConfigureAwait(false)).ToArray();
                if (page.Length == 0) break;
                ulong last = page[^1].User.Id;
                if (after is not null && last == cursor)
                {
                    _logger.Log(LogLevel.Warning, $"Reading the members of server {guildId} stopped: a page didn't move on from the one before.");
                    break;
                }
                all.AddRange(page);
                cursor = last;
                after = last.ToString(CultureInfo.InvariantCulture);
                if (page.Length < 1000) break;
            }
            _cache.MergeMembers(guildId, all);
        }
        finally
        {
            _cache.EndMemberLoad(guildId);
        }
    }

    /// <summary>
    /// Loads complete guild data after GUILD_CREATE, ensuring all channels and members are cached.
    /// Fires GuildReady event when complete.
    /// </summary>
    private async Task LoadCompleteGuildDataAsync(ulong guildId, DiscordChannel[]? guildCreateChannels, DiscordMember[]? guildCreateMembers, GatewayClient? gateway)
    {
        await Task.Delay(100, StopToken).ConfigureAwait(false); // Small delay to let connection stabilize

        bool needsMembers = false;
        bool needsChannels = false;

        // Check if we need to load channels via REST (if not provided in GUILD_CREATE)
        if (guildCreateChannels is null || guildCreateChannels.Length == 0)
        {
            _logger.Log(LogLevel.Debug, $"Loading channels for guild {guildId} via REST");
            try
            {
                // Stores them itself, when no event changed the server's channels during the read
                await GetGuildChannelsAsync(guildId.ToString(CultureInfo.InvariantCulture), StopToken).ConfigureAwait(false);
                needsChannels = true;
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Warning, $"Failed to load channels for guild {guildId}: {LogText.Body(ex.Message)}");
            }
        }

        // Check if we need to load full member list via gateway chunking
        if ((_intents & DiscordIntents.GuildMembers) == DiscordIntents.GuildMembers)
        {
            // Check if we already have all members from GUILD_CREATE
            bool allMembersProvided = false;
            if (_cache.TryGetGuild(guildId, out DiscordGuild? guildForCheck) &&
                guildForCheck.Member_Count.HasValue &&
                guildCreateMembers is not null)
            {
                int providedMemberCount = guildCreateMembers.Length;
                int totalMemberCount = guildForCheck.Member_Count.Value;

                if (providedMemberCount >= totalMemberCount)
                {
                    allMembersProvided = true;
                    _logger.Log(LogLevel.Debug, $"Guild {guildId} already has all {providedMemberCount}/{totalMemberCount} members from GUILD_CREATE, skipping chunk request");
                }
            }

            // Only request chunks if we don't have all members
            if (!allMembersProvided)
            {
                _logger.Log(LogLevel.Debug, $"Requesting full member list for guild {guildId}");
                try
                {
                    // Register that we're waiting for member chunks
                    int request = AwaitMemberChunks(guildId);
                    if (gateway is null)
                    {
                        _logger.Log(LogLevel.Warning, $"Cannot request guild members for guild {guildId}: no gateway available");
                        _pendingMemberChunks.TryRemove(guildId, out _);
                        return;
                    }
                    // Counted once it went out: a request the connection couldn't send isn't a send
                    if (await gateway.RequestGuildMembersAsync(guildId.ToString(CultureInfo.InvariantCulture), MemberRequestNonce(request), StopToken).ConfigureAwait(false))
                        _stats.OnGatewaySend(guildId);
                    needsMembers = true;

                    // Set up a timeout to prevent waiting forever; tracked, and ended by stopping
                    StartMemberChunkTimeout(guildId, request);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Log(LogLevel.Warning, $"Failed to request members for guild {guildId}: {LogText.Body(ex.Message)}");
                    _pendingMemberChunks.TryRemove(guildId, out _);
                }
            }
        }

        // If we didn't need to load anything asynchronously, fire GuildReady immediately
        if (!needsMembers && !needsChannels)
        {
            if (_cache.TryGetGuild(guildId, out DiscordGuild guild))
            {
                _logger.Log(LogLevel.Information, $"Guild {LogText.Body(guild.Name)} ({guildId}) is fully loaded");
                DiscordEvents.RaiseGuildReady(this, new GuildEvent { Guild = guild });
            }
        }
        else if (!needsMembers)
        {
            // We loaded channels but don't need members (no GuildMembers intent)
            // Fire GuildReady after a small delay to ensure channels are cached
            await Task.Delay(50, StopToken).ConfigureAwait(false);
            if (_cache.TryGetGuild(guildId, out DiscordGuild guild))
            {
                _logger.Log(LogLevel.Information, $"Guild {LogText.Body(guild.Name)} ({guildId}) is fully loaded");
                DiscordEvents.RaiseGuildReady(this, new GuildEvent { Guild = guild });
            }
        }
        // If we need members, GuildReady will fire when the last chunk arrives (handled in GuildMembersChunk event)
    }
}

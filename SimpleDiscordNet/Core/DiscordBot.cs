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
    private readonly RestClient _rest;
    private readonly GatewayClient? _gateway; // For non-sharded mode
    private readonly TimeProvider _time;
    private readonly Shard? _singleShard; // Status and rates of the non-sharded gateway, shown as shard 0 of 1
    private ShardManager? _shardManager; // For SingleProcess sharding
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
    private int _globalHash;
    private bool _globalSent;
    private readonly NamedIdLists _serverLists;
    private readonly NamedIdLists _userLists = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly EntityCache _cache = new();
    private readonly SessionStartTracker _sessionStarts = new();
    private readonly bool _allShards; // WithShards: this process runs every shard
    private int _runningTotal; // The shard count the shards run with, in WithShards mode
    private readonly SemaphoreSlim _reshardLock = new(1, 1);
    private readonly bool _rawMode; // WithRawMode: raw events only, no typed events or cache
    private readonly System.Threading.Channels.Channel<RawGatewayEvent> _rawEvents =
        System.Threading.Channels.Channel.CreateUnbounded<RawGatewayEvent>(new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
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
    private Action<OwnerEventHandler>? _onOwnerHandlerAdded;
    private ulong _homeServer; // ForServer: the one server this bot is for, or 0
    private int _homeLogins;   // fresh logins (READY) seen by a bot for one server

    private readonly ShardMode _shardMode;
    private readonly int? _shardId;
    private readonly int? _totalShards;
    private readonly string? _coordinatorUrl;
    private readonly string? _workerListenUrl;
    private readonly string? _workerId;

    private int _started;
    private volatile int _disposedState;

    // Track pending member chunk requests to know when the guild is fully loaded
    private readonly ConcurrentDictionary<ulong, int> _pendingMemberChunks = new();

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
        ServerHostingOptions? serverHosting = null)
    {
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
        _coordinatorUrl = coordinatorUrl;
        _workerListenUrl = workerListenUrl;
        _workerId = workerId;

        Action<string>? gatewayDebugLog = enableGatewayDebug ? message => logger.Log(LogLevel.Debug, message) : null;

        HttpClient httpClient = new(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
            EnableMultipleHttp2Connections = true,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            UseProxy = addresses.UseProxy
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        _time = timeProvider ?? TimeProvider.System;
        RateLimiter rateLimiter = new(_time);
        RateLimitMonitor = rateLimiter;
        _rest = new RestClient(httpClient, protectedToken, json, logger, rateLimiter, addresses.Rest);
        _stats = new StatisticsCollector(ChannelGuild, rawMode);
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
                _coordinator = new ShardCoordinator(protectedToken, workerListenUrl ?? "https://+:8443/", logger, addresses);
                break;

            case ShardMode.Distributed:
                // Distributed worker
                workerId ??= $"{Environment.MachineName}-{Guid.NewGuid():N}";
                _workerShards = new ShardManager(protectedToken, intents, json, logger, gatewayDebugLog, addresses, rawMode) { HostUrl = ShardUrl.ToAdvertised(workerListenUrl ?? "http://+:8080/") };
                _workerShards.ShardCreated += WireShard;
                _workerShards.ShardStopped += ForgetShardGuilds;
                _worker = new DistributedWorker(ClusterAuth.DeriveSecret(token), logger, workerId, workerListenUrl ?? "http://+:8080/", coordinatorUrl,
                    _workerShards, ownsHost: true, ClusterTimings.Default);
                break;

            default:
                // Default: Single gateway (no sharding)
                _gateway = new GatewayClient(protectedToken, intents, json, debugLog: gatewayDebugLog, gatewayUri: addresses.Gateway, followResumeUrl: !addresses.CustomGateway, rawMode: rawMode, useProxy: addresses.UseProxy);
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
        _autocomplete = new AutocompleteService(logger, _runtimeCommands);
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
    }

    /// <summary>
    /// The bot's own user object. Available after connection.
    /// Use this to identify if a message/event was triggered by the bot itself.
    /// Example: if (msg.Author.Id == bot.BotUser?.Id) return; // Ignore self
    /// </summary>
    public DiscordUser? BotUser => _botUser;

    /// <summary>
    /// Manage custom per-guild command permissions at runtime.
    /// Allows registering permission checks that are evaluated before command execution.
    /// Example: bot.Permissions.RegisterGuildRule("123456789", "ban", ctx => ctx.Member?.Roles.Any(r => r.Id == "mod_role") ?? false);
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

    private int CurrentTotalShards
        => _singleShard is not null ? 1
         : _allShards ? Volatile.Read(ref _runningTotal)
         : _totalShards ?? Shards.FirstOrDefault()?.Total ?? 0;

    /// <summary>
    /// How many fresh gateway logins the bot token has left, from Discord's last figure minus the logins
    /// this process made since. Null until it has been read (at start). Every shard that logs in fresh uses one.
    /// Example: SessionStartLimit? logins = bot.SessionStarts;
    /// </summary>
    public SessionStartLimit? SessionStarts => _sessionStarts.Snapshot(_time.GetUtcNow());

    // ----- Statistics -----
    // On the bot object only, so code that doesn't hold the bot (handlers, plugins) can't read them.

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
        int total = CurrentTotalShards;
        Dictionary<int, (long Calls, long RateLimited)> restByShard = [];
        if (total > 0)
        {
            foreach ((ulong guildId, ServerCounters counters) in _stats.Servers)
            {
                int shard = ShardCalculator.CalculateShardId(guildId, total);
                restByShard.TryGetValue(shard, out (long Calls, long RateLimited) sum);
                restByShard[shard] = (sum.Calls + Interlocked.Read(ref counters.RestCalls), sum.RateLimited + Interlocked.Read(ref counters.Rest429s));
            }
        }

        List<ShardStatistics> shards = [];
        foreach (Shard shard in RunningShards())
        {
            GatewayClient gateway = shard.Gateway;
            (int used, int limit) = gateway.GetSendWindow();
            restByShard.TryGetValue(shard.Id, out (long Calls, long RateLimited) rest);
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
                RestCalls = rest.Calls,
                Rest429s = rest.RateLimited,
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
    /// Figures for one server: events, REST calls, 429s, response times and command replies. Null until the bot has seen the server.
    /// Example: ServerStatistics? s = bot.GetServerStatistics(guildId); Console.WriteLine($"{s?.InteractionReplyMs} ms to reply");
    /// </summary>
    public ServerStatistics? GetServerStatistics(ulong guildId)
        => _stats.GetServer(guildId, ShardOf(guildId), _pendingMemberChunks.ContainsKey(guildId) ? 1 : 0);

    /// <summary>
    /// Figures for every server the bot has seen. For 10,000 servers this builds 10,000 records, so don't call it many times a second.
    /// Example: var busiest = bot.GetAllServerStatistics().OrderByDescending(s => s.EventsPerSecond).Take(10);
    /// </summary>
    public IReadOnlyList<ServerStatistics> GetAllServerStatistics()
    {
        List<ServerStatistics> all = new(_stats.ServerCount);
        foreach ((ulong guildId, ServerCounters counters) in _stats.Servers)
            all.Add(counters.ToStatistics(guildId, ShardOf(guildId), _pendingMemberChunks.ContainsKey(guildId) ? 1 : 0));
        return all;
    }

    private int ShardOf(ulong guildId)
    {
        int total = CurrentTotalShards;
        return total > 0 ? ShardCalculator.CalculateShardId(guildId, total) : 0;
    }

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

    /// <summary>Runs a server's handler with that server set, so its REST calls count for it in the statistics.</summary>
    // Calls a handler makes are what a person is waiting for, so they go first when Discord's global limit is reached
    private static async Task ForServer(string? guildId, Func<Task> handler)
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
    /// works in raw mode too. Null if the bot hasn't seen the server and it has no label.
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
    /// Returns false if the queue is full and refuses, or the bot is stopping. Everything waiting is sent when the bot stops.
    /// Give guildId when the cache may not know the channel (raw mode), so a heavy server's queue can slow down.
    /// Example: bot.EnqueueMessage(logChannelId, $"{user} joined");
    /// </summary>
    public bool EnqueueMessage(ulong channelId, string text, ulong? guildId = null)
        => _messageQueues.Enqueue(channelId, text, guildId);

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

    /// <summary>Raised when a channel's queue stops because Discord refused it: the bot may not post there, or the channel is gone.</summary>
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
    /// rebuilt from the guilds Discord sends again.
    /// Example: await bot.RestartWithShardCountAsync(8);
    /// </summary>
    public async Task RestartWithShardCountAsync(int totalShards, bool force = false, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(totalShards, 1);
        if (!_allShards || _shardManager is null)
            throw new InvalidOperationException("RestartWithShardCountAsync needs a bot built with WithShards, which runs every shard in this process.");
        if (Volatile.Read(ref _started) == 0)
            throw new InvalidOperationException("Start the bot before changing its shard count.");

        await _reshardLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ShardManager manager = _shardManager ?? throw new ObjectDisposedException(nameof(DiscordBot));
            GatewayBotResponse info = await ReadGatewayBotAsync(ct).ConfigureAwait(false);
            SessionStartLimit? logins = SessionStarts;
            if (!force && logins is not null && logins.Remaining < totalShards)
                throw new InvalidOperationException($"Restarting {totalShards} shards needs {totalShards} gateway logins, and only {logins.Remaining} are left until {logins.ResetsAt:u}. Pass force: true to restart anyway.");

            _logger.Log(LogLevel.Information, $"Restarting with {totalShards} shards (was {Volatile.Read(ref _runningTotal)}; Discord recommends {info.Shards})");
            await manager.StopAllAsync().ConfigureAwait(false);
            _cache.ResetAll();
            await StartShardsAsync(manager, totalShards, ct).ConfigureAwait(false);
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
    /// </summary>
    private async Task StartShardsAsync(ShardManager manager, int totalShards, CancellationToken ct)
    {
        Volatile.Write(ref _runningTotal, totalShards);
        for (int shardId = 0; shardId < totalShards; shardId++)
            await manager.StartShardAsync(shardId, totalShards, ct).ConfigureAwait(false);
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
        // A bot for one server (a host's client) sends its list again after a fresh login (not the first), since the
        // host may have restarted and is waiting for it to claim its commands
        if (name == "READY" && _homeServer != 0 && Interlocked.Increment(ref _homeLogins) > 1 && HasAttributeCommands)
            _commandRegistry.SendAgain(_homeServer);
        if (RawEventReceived is null && !WantsOwnerRaw(name)) return;
        _rawEvents.Writer.TryWrite(new RawGatewayEvent { Name = name, Data = data.Clone(), Sequence = sequence, ShardId = shardId });
    }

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
        // Sent on every arrival, even when empty, so commands left from an earlier version or setting are removed
        if (!outage && HasAttributeCommands && RegistersIn(guildId)) _commandRegistry.Enqueue(guildId);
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
            HashCode hash = new();
            hash.AddBytes(buffer.WrittenSpan);
            int value = hash.ToHashCode();
            if (!force && _globalSent && value == _globalHash) return null;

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
        _commandRegistry.EnqueueKnown();
        if (Volatile.Read(ref _started) == 1) QueueGlobalList();
    }

    /// <summary>Sends the global list in the background, at low priority, logging a refusal.</summary>
    private void QueueGlobalList()
    {
        if (_homeServer != 0 || !HasAttributeCommands) return;
        TrackBackgroundTask(async () =>
        {
            using IDisposable priority = Traffic.UsePriority(RestPriority.Low);
            if (await SyncGlobalListAsync(force: false, _cts.Token).ConfigureAwait(false) is { StatusCode: not 200 } reply)
                _logger.Log(LogLevel.Warning, $"Couldn't register the global commands ({reply.StatusCode}): {LogText.Body(System.Text.Encoding.UTF8.GetString(reply.Body))}");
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

    private async Task PumpRawEventsAsync(CancellationToken ct)
    {
        try
        {
            await foreach (RawGatewayEvent e in _rawEvents.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                RaiseOwnerEvent(RawEventReceived, e);
                await RunOwnerRawAsync(e).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping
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
    /// The library picks the shard with Discord's formula. Login, resume and heartbeat (opcodes 1, 2, 6) are
    /// refused. Waits for a slot in Discord's limit of 120 sends per connection per 60 seconds.
    /// Throws if this process doesn't run that guild's shard or its connection isn't open.
    /// Example: await bot.SendRawAsync(guildId, 8, Encoding.UTF8.GetBytes(memberRequestJson));
    /// </summary>
    /// <param name="data">The "d" value as UTF-8 JSON.</param>
    public Task SendRawAsync(ulong guildId, int opcode, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        int total = CurrentTotalShards;
        if (total <= 0) throw new InvalidOperationException("The shard count isn't known yet. Start the bot first.");
        _stats.OnGatewaySend(guildId);
        return SendRawToShardAsync(ShardCalculator.CalculateShardId(guildId, total), opcode, data, ct);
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
    /// See <see cref="SendRawAsync"/>. Every connection is tried; failures are collected into one AggregateException.
    /// Example: await bot.SendRawToAllShardsAsync(3, presenceJson);
    /// </summary>
    public async Task SendRawToAllShardsAsync(int opcode, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        List<Exception> errors = [];
        foreach (GatewayClient gateway in AllGateways())
        {
            try { await gateway.SendRawAsync(opcode, data, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { errors.Add(ex); }
        }
        if (errors.Count > 0) throw new AggregateException("Sending to some shards failed.", errors);
    }

    /// <summary>
    /// Sets the bot's presence on one shard's connection only. A bot's status is per connection, so every guild on
    /// that shard sees it. Like SetPresenceAsync, a fresh login resets it.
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
    /// for example /channels/123/messages. Pass guildId so the call counts toward that guild's statistics.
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
    /// Starts the bot, connects to the gateway, and begins processing events.
    /// Example: await bot.StartAsync();
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;

        // Diagnostics: surface missing DM intent early
        if ((_intents & DiscordIntents.DirectMessages) == 0)
        {
            _logger.Log(LogLevel.Warning, "DirectMessages intent is not enabled; MessageCreate will not fire for direct messages (DMs). Enable DiscordIntents.DirectMessages to receive DM events.");
        }

        _rawEventPump = Task.Run(() => PumpRawEventsAsync(_cts.Token), CancellationToken.None);
        _commandLoop = Task.Run(() => _commandRegistry.RunAsync(_cts.Token), CancellationToken.None);
        // A bot for one named server registers there at once, without waiting for the gateway to list the server
        if (_homeServer != 0 && HasAttributeCommands) _commandRegistry.Enqueue(_homeServer);
        _statsLoop = Task.Run(() => _stats.RunAsync(StatisticsShards, _cts.Token), CancellationToken.None);

        // Register ambient provider so consumers can access cached data (both snapshots and live collections).
        // Raw mode keeps no cache, so there is nothing to provide.
        if (!_rawMode)
            DiscordContext.SetProvider(this, _botUser, _cache);

        // Optionally preload caches using REST (runs in background)
        if (!_rawMode && (_preloadGuilds || _preloadChannels || _preloadMembers))
        {
            _ = Task.Run(() => PreloadAsync(_cts.Token), cancellationToken);
        }

        // Generated handlers (if any) are registered during Build() via GeneratedRegistry providers.

        // Commands are registered per server as servers arrive (OnServerArrivedOrLeft); the global list once, here
        QueueGlobalList();

        // Start appropriate component based on shard mode
        switch (_shardMode)
        {
            case ShardMode.SingleProcess when _shardManager != null && _allShards:
            {
                // Every shard here: the count is the caller's, or Discord's recommendation
                GatewayBotResponse info = await ReadGatewayBotAsync(cancellationToken).ConfigureAwait(false);
                int total = _totalShards ?? Math.Max(1, info.Shards);
                if (SessionStarts is { } logins && logins.Remaining < total)
                    _logger.Log(LogLevel.Warning, $"Starting {total} shards needs {total} gateway logins, and only {logins.Remaining} are left until {logins.ResetsAt:u}. Shards past that won't log in until then.");
                await StartShardsAsync(_shardManager, total, cancellationToken).ConfigureAwait(false);
                break;
            }

            case ShardMode.SingleProcess when _shardManager != null && _shardId.HasValue && _totalShards.HasValue:
                _ = RefreshSessionStartsAsync(_cts.Token);
                // Start specific shard via ShardManager
                await _shardManager.StartShardAsync(_shardId.Value, _totalShards.Value, cancellationToken).ConfigureAwait(false);
                break;

            case ShardMode.Distributed when _coordinator != null:
                // Start coordinator
                await _coordinator.StartAsync(cancellationToken).ConfigureAwait(false);
                break;

            case ShardMode.Distributed when _worker != null:
                // Start worker
                _ = RefreshSessionStartsAsync(_cts.Token);
                await _worker.StartAsync(cancellationToken).ConfigureAwait(false);
                break;

            default:
                // Start single gateway
                _ = RefreshSessionStartsAsync(_cts.Token);
                if (_singleShard != null)
                    await _singleShard.ConnectAsync(cancellationToken).ConfigureAwait(false);
                break;
        }

        if (Hosting is not null) await Hosting.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The built-in host for client bots, or null when it isn't turned on (builder.WithServerHosting). Each client runs
    /// in one server and sees only that server; see <see cref="ServerHosting"/>.
    /// </summary>
    public ServerHosting? Hosting { get; }

    /// <summary>The host's way into this bot: every call is counted for the client's server.</summary>
    private sealed class HostBackend(DiscordBot bot) : IHostBackend
    {
        public async Task<RawRestResponse> RestAsync(ulong guildId, HttpMethod method, string route, ReadOnlyMemory<byte> body, string? contentType, string? reason, CancellationToken ct)
        {
            if (guildId != 0) StatisticsCollector.CurrentGuild.Value = guildId;
            return await bot._rest.SendRawAsync(method, route, body, contentType, reason, ct).ConfigureAwait(false);
        }

        public Task GatewayAsync(ulong guildId, int opcode, ReadOnlyMemory<byte> data, CancellationToken ct) => bot.SendRawAsync(guildId, opcode, data, ct);

        public Task<string> ApplicationIdAsync(CancellationToken ct) => bot.GetApplicationIdAsync(ct);

        public GuildCommandRegistry Commands => bot._commandRegistry;

        public bool OwnerHandlesComponent(ulong guildId, string customId) => bot._components.Handles(guildId.ToString(CultureInfo.InvariantCulture), customId);
    }

    /// <summary>
    /// A worker's shard stopped, for example because it moved to another worker: its guilds no longer get
    /// events on this process, so they leave the cache rather than going stale. Not used in single-process
    /// mode, where shards only stop when the bot does.
    /// </summary>
    private void ForgetShardGuilds(Shard shard) => _cache.RemoveGuildsForShard(shard.Id, shard.Total);

    /// <summary>
    /// Connects a shard's gateway events to this bot. ShardManager calls this before the shard
    /// connects, which also covers shards a coordinator assigns after startup.
    /// </summary>
    private void WireShard(Shard shard)
    {
        shard.Gateway.Identifying += OnIdentifying;
        WireShardConnectionEvents(shard.Gateway, shard.Id);
        int rawShardId = shard.Id;
        shard.Gateway.RawDispatch += (name, data, seq) => OnRawDispatch(rawShardId, name, data, seq);
        if (_rawMode)
        {
            // Raw mode: connection lifecycle and interactions only, so handlers run. No other typed events, so nothing reaches the cache.
            shard.Gateway.InteractionCreate += OnInteractionCreate;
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
            (_, _) => _cache.RemoveGuildsForShard(shard.Id, shard.Total));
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
    /// Stops the bot and disposes of resources.
    /// Example: await bot.StopAsync();
    /// </summary>
    public async Task StopAsync()
    {
        try
        {
            // Close hosted clients first, so they stop sending, then send what is queued and put back
            // any slow mode the library turned on, while REST still works
            if (Hosting is not null)
            {
                try { await Hosting.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { _logger.Log(LogLevel.Error, "Couldn't stop the host cleanly.", ex); }
            }
            try { await _messageQueues.StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (Exception ex) { _logger.Log(LogLevel.Error, "Couldn't send every queued message.", ex); }
            try { await Traffic.RestoreAllAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.Log(LogLevel.Error, "Couldn't put back slow mode in every channel.", ex); }

            await _cts.CancelAsync();
            if (_rawEventPump is { } pump)
                await pump.ConfigureAwait(false); // ends on cancellation; queued raw events are dropped
            if (_statsLoop is { } statsLoop)
                await statsLoop.ConfigureAwait(false);
            if (_commandLoop is { } commandLoop)
                await commandLoop.ConfigureAwait(false);

            if (_gateway != null)
                await _gateway.DisconnectAsync().ConfigureAwait(false);

            if (_shardManager != null)
            {
                // Close every shard cleanly, like the single gateway above, so Discord ends the sessions now
                await _shardManager.StopAllAsync().ConfigureAwait(false);
                _shardManager.Dispose();
                _shardManager = null;
            }

            if (_coordinator != null)
                await _coordinator.StopAsync().ConfigureAwait(false);

            if (_worker != null)
                await _worker.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiscordEvents.RaiseError(this, ex);
        }
        finally
        {
            await DisposeAsync();
        }
    }

    /// <summary>
    /// Sends these servers' command lists now, the commands registered per server (PerServer, [ServerList], ForServer).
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
    /// Example: await bot.SyncGlobalCommandsAsync();
    /// </summary>
    public async Task SyncGlobalCommandsAsync(CancellationToken ct = default)
    {
        if (_homeServer != 0)
            throw new InvalidOperationException($"This bot is for server {_homeServer} only (ForServer), so it has no global commands.");
        if (ManifestSnapshot().Length == 0)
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
    /// Runs a handler for a user-menu or message-menu command (right-click menu) in every server, found by its name.
    /// The clicked user or message is in ctx.
    /// </summary>
    public IDisposable MapMenuCommand(string name, Func<InteractionContext, CancellationToken, ValueTask> handler, bool autoDefer = true, bool ephemeral = false, IReadOnlyList<CommandCheck>? checks = null)
        => _runtimeCommands.MapMenu(0, name, ToCommandHandler(handler, autoDefer, ephemeral, checks));

    /// <summary>Runs a handler for a user-menu or message-menu command in one server only. See <see cref="MapMenuCommand"/>.</summary>
    public IDisposable MapGuildMenuCommand(ulong guildId, string name, Func<InteractionContext, CancellationToken, ValueTask> handler, bool autoDefer = true, bool ephemeral = false, IReadOnlyList<CommandCheck>? checks = null)
        => _runtimeCommands.MapMenu(RealGuild(guildId), name, ToCommandHandler(handler, autoDefer, ephemeral, checks));

    /// <summary>
    /// Suggests values while the user types in an option marked for autocomplete, in every server.
    /// Return up to 25 choices; Discord ignores the rest.
    /// Example: bot.MapAutocomplete("color", "name", (ctx, ct) => ValueTask.FromResult&lt;IEnumerable&lt;CommandChoice&gt;&gt;([CommandChoice.Create("Red", "red")]));
    /// </summary>
    public IDisposable MapAutocomplete(string path, string option, Func<InteractionContext, CancellationToken, ValueTask<IEnumerable<CommandChoice>>> handler)
        => _runtimeCommands.MapAutocomplete(0, path, option, ToAutocompleteHandler(handler));

    /// <summary>Suggests values for an autocomplete option in one server only. See <see cref="MapAutocomplete"/>.</summary>
    public IDisposable MapGuildAutocomplete(ulong guildId, string path, string option, Func<InteractionContext, CancellationToken, ValueTask<IEnumerable<CommandChoice>>> handler)
        => _runtimeCommands.MapAutocomplete(RealGuild(guildId), path, option, ToAutocompleteHandler(handler));

    /// <summary>
    /// Runs a handler for buttons, select menus and modals whose custom ID starts with the prefix, in every server.
    /// The longest matching prefix wins. Buttons are acknowledged first unless autoDefer is false.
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
    /// Example: var guild = await bot.GetGuildAsync(guildId);
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the guild from cache first (default: true). If false, always fetches from Discord API.</param>
    public async ValueTask<DiscordGuild?> GetGuildAsync(string guildId, CancellationToken ct = default, bool useCache = true)
    {
        if (useCache && ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && _cache.TryGetGuild(id, out DiscordGuild cachedGuild))
            return cachedGuild;
        var guild = await _rest.GetAsync<DiscordGuild>($"/guilds/{guildId}", ct).ConfigureAwait(false);
        return guild is null ? null : _cache.UpsertGuild(guild);
    }

    /// <summary>
    /// Gets a guild by id.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the guild from cache first (default: true). If false, always fetches from Discord API.</param>
    public ValueTask<DiscordGuild?> GetGuildAsync(ulong guildId, CancellationToken ct = default, bool useCache = true)
        => GetGuildAsync(guildId.ToString(CultureInfo.InvariantCulture), ct, useCache);

    /// <summary>
    /// Gets channels of a guild.
    /// Example: var channels = await bot.GetGuildChannelsAsync(guildId);
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve channels from cache first (default: true). If false, always fetches from Discord API.</param>
    public async ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(string guildId, CancellationToken ct = default, bool useCache = true)
    {
        if (useCache && ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id))
        {
            var cached = _cache.GetLiveChannels(id);
            if (cached != null && cached.Count > 0)
                return cached;
        }

        var result = await _rest.GetAsync<DiscordChannel[]>($"/guilds/{guildId}/channels", ct);
        if (result != null)
        {
            // Update cache with fresh data
            if (ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong guildIdUlong))
                _cache.SetChannels(guildIdUlong, result);
        }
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
    /// Example: var roles = await bot.GetGuildRolesAsync(guildId);
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve roles from cache first (default: true). If false, always fetches from Discord API.</param>
    public async ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(string guildId, CancellationToken ct = default, bool useCache = true)
    {
        if (useCache && ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && _cache.TryGetGuild(id, out DiscordGuild guild) && guild.Roles != null && guild.Roles.Length > 0)
        {
            return guild.Roles;
        }

        var result = await _rest.GetAsync<DiscordRole[]>($"/guilds/{guildId}/roles", ct);
        if (result != null)
        {
            foreach (var role in result)
            {
                AttachRoleToGuild(role, guildId);
            }
        }
        return result ?? [];
    }

    /// <summary>
    /// Discord's role payloads don't name their guild, so set it here and refresh the cache.
    /// </summary>
    private DiscordRole? AttachRoleToGuild(DiscordRole? role, string guildId)
    {
        if (role is null || !ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id))
            return role;

        role.Guild = _cache.TryGetGuild(id, out DiscordGuild guild) ? guild : new DiscordGuild { Id = id, Name = string.Empty };
        _cache.UpsertRole(id, role);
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
    /// Lists members of a guild with pagination support.
    /// Example: var members = await bot.ListGuildMembersAsync(guildId, limit: 100);
    /// </summary>
    public async Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(string guildId, int limit = 1000, string? after = null, CancellationToken ct = default)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        string route = $"/guilds/{guildId}/members?limit={limit}" + (after is null ? string.Empty : $"&after={after}");
        var result = await _rest.GetAsync<DiscordMember[]>(route, ct);

        if (result is null || result.Length == 0) return [];

        // Get guild from cache or API to populate Guild property on members
        DiscordGuild? guild = null;
        if (_cache is not null && _cache.TryGetGuild(ulong.Parse(guildId, CultureInfo.InvariantCulture), out var cachedGuild))
        {
            guild = cachedGuild;
        }
        else
        {
            guild = await GetGuildAsync(guildId, ct);
        }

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
        DiscordRole? role = await _rest.PostGuildRoleAsync<DiscordRole>(guildId, payload, ct).ConfigureAwait(false);
        return AttachRoleToGuild(role, guildId);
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
        DiscordRole? role = await _rest.PatchGuildRoleAsync<DiscordRole>(guildId, roleId, payload, ct).ConfigureAwait(false);
        return AttachRoleToGuild(role, guildId);
    }

    /// <summary>
    /// Modifies a role in a guild.
    /// Example: await bot.ModifyRoleAsync(guildId, roleId, name: "Admin");
    /// </summary>
    public Task<DiscordRole?> ModifyRoleAsync(ulong guildId, ulong roleId, string? name = null, ulong? permissions = null, int? color = null, bool? hoist = null, bool? mentionable = null, CancellationToken ct = default)
        => ModifyRoleAsync(guildId.ToString(CultureInfo.InvariantCulture), roleId.ToString(CultureInfo.InvariantCulture), name, permissions, color, hoist, mentionable, ct);

    /// <summary>
    /// Moves several channels in one request. Requires the Manage Channels permission.
    /// Discord allows only one entry per request to move a channel into another category.
    /// Example: await bot.ModifyChannelPositionsAsync(guildId, [new ChannelPosition(rulesId, Position: 0), new ChannelPosition(chatId, Position: 1)]);
    /// </summary>
    public Task ModifyChannelPositionsAsync(ulong guildId, IEnumerable<ChannelPosition> positions, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ChannelPositionRequest[] payload = positions.Select(static p => new ChannelPositionRequest
        {
            id = p.ChannelId.ToString(CultureInfo.InvariantCulture),
            position = p.Position,
            lock_permissions = p.LockPermissions,
            parent_id = p.ParentId?.ToString(CultureInfo.InvariantCulture)
        }).ToArray();

        if (payload.Length == 0)
            throw new ArgumentException("Provide at least one channel.", nameof(positions));
        if (payload.Count(static p => p.parent_id is not null) > 1)
            throw new ArgumentException("Discord allows only one channel per request to move into another category.", nameof(positions));

        return _rest.PatchAsync($"/guilds/{guildId.ToString(CultureInfo.InvariantCulture)}/channels", payload, ct);
    }

    /// <summary>
    /// Moves several roles in one request and returns all of the guild's roles. Requires the Manage Roles permission.
    /// Example: var roles = await bot.ModifyRolePositionsAsync(guildId, [new RolePosition(modId, 5), new RolePosition(memberId, 4)]);
    /// </summary>
    public async Task<IReadOnlyList<DiscordRole>> ModifyRolePositionsAsync(ulong guildId, IEnumerable<RolePosition> positions, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(positions);
        RolePositionRequest[] payload = positions.Select(static p => new RolePositionRequest
        {
            id = p.RoleId.ToString(CultureInfo.InvariantCulture),
            position = p.Position
        }).ToArray();

        if (payload.Length == 0)
            throw new ArgumentException("Provide at least one role.", nameof(positions));

        string id = guildId.ToString(CultureInfo.InvariantCulture);
        DiscordRole[]? roles = await _rest.PatchAsync<DiscordRole[]>($"/guilds/{id}/roles", payload, ct).ConfigureAwait(false);
        if (roles is null) return [];
        foreach (DiscordRole role in roles)
            AttachRoleToGuild(role, id);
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

        var result = await _rest.GetChannelMessagesAsync<DiscordMessage[]>(channelId, limit, before, after, ct);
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
                attachments = payload.attachments
            };
            return await _rest.PatchMultipartAsync<DiscordMessage>(
                $"/channels/{channelId}/messages/{messageId}", request, files!, ct).ConfigureAwait(false);
        }

        var editPayload = new EditMessageRequest
        {
            content = payload.content,
            embeds = payload.embeds,
            components = payload.components,
            attachments = payload.attachments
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
    /// deleted and which weren't tried.
    /// Example: BulkDeleteResult result = await bot.BulkDeleteMessagesAsync(channelId, new[] { msgId1, msgId2, msgId3 });
    /// </summary>
    public async Task<BulkDeleteResult> BulkDeleteMessagesAsync(string channelId, string[] messageIds, CancellationToken ct = default)
    {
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
        var result = await _rest.GetReactionsAsync<DiscordUser[]>(channelId, messageId, encoded, limit, ct);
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

    /// <summary>
    /// Timeouts a guild member for a specified duration.
    /// Example: await bot.TimeoutMemberAsync(guildId, userId, TimeSpan.FromHours(1));
    /// </summary>
    /// <param name="reason">Shown in the guild's audit log</param>
    public Task<DiscordMember?> TimeoutMemberAsync(string guildId, string userId, TimeSpan duration, CancellationToken ct = default, string? reason = null)
    {
        var request = new ModifyGuildMemberRequest { communication_disabled_until = (DateTimeOffset.UtcNow + duration).ToString("o") };
        return _rest.PatchGuildMemberAsync<DiscordMember>(guildId, userId, request, ct, reason);
    }

    /// <summary>
    /// Timeouts a guild member for a specified duration.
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
    /// Example: var member = await bot.GetMemberAsync(guildId, userId);
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the member from cache first (default: true). If false, always fetches from Discord API.</param>
    public async ValueTask<DiscordMember?> GetMemberAsync(string guildId, string userId, CancellationToken ct = default, bool useCache = true)
    {
        // Try cache first if enabled
        if (useCache && ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong guildIdUlong) && ulong.TryParse(userId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong userIdUlong))
        {
            if (_cache.TryGetMember(guildIdUlong, userIdUlong, out DiscordMember cachedMember))
            {
                return cachedMember;
            }
        }

        var member = await _rest.GetAsync<DiscordMember>($"/guilds/{guildId}/members/{userId}", ct);

        if (member is not null)
        {
            // Get guild from cache or API to populate Guild property
            DiscordGuild? guild = null;
            if (_cache is not null && _cache.TryGetGuild(ulong.Parse(guildId, CultureInfo.InvariantCulture), out var cachedGuild))
            {
                guild = cachedGuild;
            }
            else
            {
                guild = await GetGuildAsync(guildId, ct);
            }

            if (guild is not null)
            {
                member.Guild = guild;
            }

            // Update cache with fetched member
            if (_cache is not null && ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong gid) && ulong.TryParse(userId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong uid))
            {
                _cache.UpsertMember(gid, member);
            }
        }
        return member;
    }

/// <summary>
/// Gets a user by ID.
/// Example: var user = await bot.GetUserAsync(userId);
/// </summary>
/// <param name="useCache">Whether to attempt to retrieve the user from cache first (default: true). If false, always fetches from Discord API.</param>
public async ValueTask<DiscordUser?> GetUserAsync(string userId, CancellationToken ct = default, bool useCache = true)
{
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
/// <param name="useCache">Whether to attempt to retrieve the user from cache first (default: true). If false, always fetches from Discord API.</param>
public ValueTask<DiscordUser?> GetUserAsync(ulong userId, CancellationToken ct = default, bool useCache = true)
    => GetUserAsync(userId.ToString(CultureInfo.InvariantCulture), ct, useCache);
/// <summary>
/// Gets a guild member by ID.
/// Example: var member = await bot.GetGuildMemberAsync(guildId, userId);
/// </summary>
/// <param name="useCache">Whether to attempt to retrieve the member from cache first (default: true). If false, always fetches from Discord API.</param>
public ValueTask<DiscordMember?> GetGuildMemberAsync(string guildId, string userId, CancellationToken ct = default, bool useCache = true)
    => GetMemberAsync(guildId, userId, ct, useCache);

/// <summary>
/// Gets a guild member by ID.
/// Example: var member = await bot.GetGuildMemberAsync(guildId, userId);
/// </summary>
/// <param name="useCache">Whether to attempt to retrieve the member from cache first (default: true). If false, always fetches from Discord API.</param>
public ValueTask<DiscordMember?> GetGuildMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default, bool useCache = true)
    => GetGuildMemberAsync(guildId.ToString(CultureInfo.InvariantCulture), userId.ToString(CultureInfo.InvariantCulture), ct, useCache);


/// <summary>
/// Modifies a guild member.
/// Example: await bot.ModifyGuildMemberAsync(guildId, userId, new ModifyGuildMemberRequest { CommunicationDisabledUntil = DateTimeOffset.UtcNow.AddHours(1) });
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
        if (useCache && ulong.TryParse(channelId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && _cache.TryGetChannel(id, out DiscordChannel cachedChannel))
            return cachedChannel;
        var channel = await _rest.GetAsync<DiscordChannel>($"/channels/{channelId}", ct).ConfigureAwait(false);
        if (channel is null) return null;

        if (channel.Guild_Id is { } guildId)
        {
            _cache.UpsertChannel(guildId, channel);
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
        DiscordGuild? guild = await _rest.PatchGuildAsync<DiscordGuild>(guildId, payload, ct).ConfigureAwait(false);
        return guild is null ? null : _cache.UpsertGuild(guild);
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
    /// <returns>Number of members pruned, or null on failure</returns>
    public async Task<int?> PruneMembersAsync(string guildId, int days = 7, string[]? includeRoles = null, CancellationToken ct = default)
    {
        if (days < 1 || days > 30) throw new ArgumentOutOfRangeException(nameof(days), "Days must be between 1 and 30");
        var payload = new PruneMembersRequest { days = days, include_roles = includeRoles };
        return await _rest.PostGuildPruneAsync<int?>(guildId, payload, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the number of members that would be pruned.
    /// Example: int count = await bot.GetPruneCountAsync(guildId, days: 30);
    /// </summary>
    public Task<int?> GetPruneCountAsync(string guildId, int days = 7, string[]? includeRoles = null, CancellationToken ct = default)
    {
        if (days < 1 || days > 30) throw new ArgumentOutOfRangeException(nameof(days), "Days must be between 1 and 30");
        return _rest.GetGuildPruneCountAsync<int?>(guildId, days, includeRoles, ct);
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
    public async Task<DiscordWebhook?> CreateWebhookAsync(string channelId, string name, string? avatarUrl = null, CancellationToken ct = default)
    {
        var payload = new WebhookRequest { name = name, avatar = avatarUrl };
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
    public Task ModifyWebhookAsync(string webhookId, string? name = null, string? avatarUrl = null, CancellationToken ct = default)
    {
        var payload = new WebhookRequest { name = name, avatar = avatarUrl };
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
    public async Task<DiscordEmoji?> CreateEmojiAsync(string guildId, string name, string imageBase64, string[]? roles = null, CancellationToken ct = default)
    {
        var payload = new CreateEmojiRequest { name = name, image = imageBase64, roles = roles };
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
    /// Creates a sticker in a guild.
    /// </summary>
    public async Task<DiscordSticker?> CreateStickerAsync(string guildId, string name, string description, string tags, string fileData, CancellationToken ct = default)
    {
        var payload = new CreateStickerRequest { name = name, description = description, tags = tags, file = fileData };
        return await _rest.PostGuildStickerAsync<DiscordSticker>(guildId, payload, ct).ConfigureAwait(false);
    }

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
    /// Creates an auto moderation rule.
    /// </summary>
    public async Task<DiscordAutoModerationRule?> CreateAutoModerationRuleAsync(string guildId, object rulePayload, CancellationToken ct = default)
        => await _rest.PostGuildAutoModerationRuleAsync<DiscordAutoModerationRule>(guildId, rulePayload, ct).ConfigureAwait(false);

    /// <summary>
    /// Modifies an auto moderation rule.
    /// </summary>
    public async Task<DiscordAutoModerationRule?> ModifyAutoModerationRuleAsync(string guildId, string ruleId, object rulePayload, CancellationToken ct = default)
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
    /// Creates a guild scheduled event.
    /// </summary>
    public async Task<DiscordScheduledEvent?> CreateScheduledEventAsync(string guildId, object eventPayload, CancellationToken ct = default)
        => await _rest.PostGuildScheduledEventAsync<DiscordScheduledEvent>(guildId, eventPayload, ct).ConfigureAwait(false);

    /// <summary>
    /// Modifies a guild scheduled event.
    /// </summary>
    public async Task<DiscordScheduledEvent?> ModifyScheduledEventAsync(string guildId, string eventId, object eventPayload, CancellationToken ct = default)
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
    public Task<DiscordUser?> ModifyCurrentUserAsync(string? username = null, string? avatarBase64 = null, CancellationToken ct = default)
    {
        var payload = new ModifyCurrentUserRequest { username = username, avatar = avatarBase64 };
        return _rest.PatchCurrentUserAsync<DiscordUser>(payload, ct);
    }

    /// <summary>
    /// Sets the bot's online status (online, idle, dnd, invisible).
    /// Example: await bot.SetStatusAsync(PresenceStatus.DoNotDisturb);
    /// </summary>
    public async Task SetStatusAsync(PresenceStatus status)
    {
        string statusStr = GetStatusString(status);
        if (_gateway != null) await _gateway.UpdatePresenceAsync(statusStr, null).ConfigureAwait(false);
        if (_shardManager != null)
            foreach (int sid in _shardManager.GetShardIds())
            {
                Shard? s = _shardManager.GetShard(sid);
                if (s != null) await s.Gateway.UpdatePresenceAsync(statusStr, null).ConfigureAwait(false);
            }
        if (_workerShards != null)
            foreach (int wid in _workerShards.GetShardIds())
            {
                Shard? s = _workerShards.GetShard(wid);
                if (s != null) await s.Gateway.UpdatePresenceAsync(statusStr, null).ConfigureAwait(false);
            }
    }

    /// <summary>
    /// Sets the bot's online status using a raw string.
    /// Example: await bot.SetStatusAsync("dnd");
    /// </summary>
    public async Task SetStatusAsync(string status)
    {
        if (_gateway != null) await _gateway.UpdatePresenceAsync(status, null).ConfigureAwait(false);
        if (_shardManager != null)
            foreach (int sid in _shardManager.GetShardIds())
            {
                Shard? s = _shardManager.GetShard(sid);
                if (s != null) await s.Gateway.UpdatePresenceAsync(status, null).ConfigureAwait(false);
            }
        if (_workerShards != null)
            foreach (int wid in _workerShards.GetShardIds())
            {
                Shard? s = _workerShards.GetShard(wid);
                if (s != null) await s.Gateway.UpdatePresenceAsync(status, null).ConfigureAwait(false);
            }
    }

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
    /// Full presence control. Sets status and activities across all gateway connections.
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

    private async Task BroadcastPresenceAsync(string status, BotActivity[]? activities, long? since = null, bool afk = false)
    {
        if (_gateway != null)
            await _gateway.UpdatePresenceAsync(status, activities, since, afk).ConfigureAwait(false);
        if (_shardManager != null)
            foreach (int sid in _shardManager.GetShardIds())
            {
                Shard? s = _shardManager.GetShard(sid);
                if (s != null) await s.Gateway.UpdatePresenceAsync(status, activities, since, afk).ConfigureAwait(false);
            }
        if (_workerShards != null)
            foreach (int wid in _workerShards.GetShardIds())
            {
                Shard? s = _workerShards.GetShard(wid);
                if (s != null) await s.Gateway.UpdatePresenceAsync(status, activities, since, afk).ConfigureAwait(false);
            }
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
        return _rest.PatchAsync($"/guilds/{guildId}/members/@me", payload, ct);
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
    /// Checks if a member has a specific role.
    /// Example: bool hasRole = await bot.MemberHasRoleAsync(guildId, userId, roleId);
    /// </summary>
    public async Task<bool> MemberHasRoleAsync(string guildId, string userId, string roleId, CancellationToken ct = default)
    {
        DiscordMember? member = await GetMemberAsync(guildId, userId, ct).ConfigureAwait(false);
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
        CreateDMChannelRequest dmPayload = new() { recipient_id = userId };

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
    private void OnDisconnected(object? sender, Exception? ex)
    {
        DiscordEvents.RaiseDisconnected(this, ex);
        if (ex is WebSocketException wsEx &&
            (wsEx.Message.Contains("4003") || wsEx.Message.Contains("4004")))
        {
            _logger.Log(LogLevel.Error, $"Authentication rejected ({wsEx.Message}). Verify your bot token in the Discord Developer Portal.");
        }
    }
    private void OnError(object? sender, Exception ex) => DiscordEvents.RaiseError(this, ex);

    /// <summary>
    /// Lets [ShardContext] parameters look up the receiving shard, filtered to what the owner shares for the server. An unsharded gateway has no shard ID and is shard 0.
    /// </summary>
    internal InteractionCreateEvent WithShardLookup(InteractionCreateEvent e)
    {
        int shardId = e.ShardId ?? 0;
        ulong guildId = e.GuildId is not null && ulong.TryParse(e.GuildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong g) ? g : 0;
        return e with { ShardLookup = () => GetShard(shardId)?.SharedWith(GetShardSharing(guildId)), ServerLists = _serverLists, UserLists = _userLists };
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

        switch (handler.Kind)
        {
            case OwnerEventKind.RawEvent:
                lock (_ownerGate) _ownerRaw = [.. _ownerRaw, handler];
                break;
            case OwnerEventKind.ShardConnected: ShardConnected += (_, e) => FireOwner(handler, e); break;
            case OwnerEventKind.ShardDisconnected: ShardDisconnected += (_, e) => FireOwner(handler, e); break;
            case OwnerEventKind.ShardResumed: ShardResumed += (_, e) => FireOwner(handler, e); break;
            case OwnerEventKind.SessionStartsLow: SessionStartsLow += (_, e) => FireOwner(handler, e); break;
            case OwnerEventKind.StatisticsWarning: StatisticsWarning += (_, e) => FireOwner(handler, e); break;
            case OwnerEventKind.ServerStageChanged: Traffic.StageChanged += (_, e) => FireOwner(handler, e); break;
            case OwnerEventKind.MessageQueueStopped: MessageQueueStopped += (_, e) => FireOwner(handler, e); break;
        }
    }

    /// <summary>Starts the handler off the raising thread; a failure is reported through DiscordEvents.Error.</summary>
    private void FireOwner(OwnerEventHandler handler, object e) => GeneratedEvents.Run(() => handler.Invoke(this, e));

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
                DiscordEvents.RaiseError(this, ex);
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
                DiscordEvents.RaiseError(this, ex);
            }
        }
    }

    private void OnInteractionCreate(object? sender, InteractionCreateEvent e)
    {
        // In a hosted server, the client's own commands and buttons go to the client, not to this bot's handlers
        if (Hosting is { } hosting && e.GuildId is not null && ulong.TryParse(e.GuildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong hostedGuild)
            && hosting.IsClientInteraction(hostedGuild, (int)e.Type, e.Data?.CommandId ?? 0, e.Component?.CustomId ?? e.Modal?.CustomId))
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
        }

        DiscordEvents.RaiseInteractionCreated(this, enriched);

        switch (enriched)
        {
            case { Type: InteractionType.ApplicationCommand, Data: not null }:
                TrackBackgroundTask(() => ForServer(enriched.GuildId, () => _slashCommands.HandleAsync(enriched, _rest, _cts.Token)), "slash command handler");
                break;
            case { Type: InteractionType.ApplicationCommandAutocomplete, Data: not null }:
                TrackBackgroundTask(() => ForServer(enriched.GuildId, () => _autocomplete.HandleAsync(enriched, _rest, _cts.Token)), "autocomplete handler");
                break;
            case { Type: InteractionType.MessageComponent, Component: not null } or { Type: InteractionType.ModalSubmit, Modal: not null }:
                TrackBackgroundTask(() => ForServer(enriched.GuildId, () => _components.HandleAsync(enriched, _rest, _cts.Token)), "component/modal handler");
                break;
        }
    }

    /// <summary>
    /// Replaces the placeholder guild on the interaction's member and resolved entities with the cached one.
    /// </summary>
    private static void AttachGuildToInteraction(InteractionCreateEvent e, DiscordGuild guild)
    {
        if (e.Member is { } member)
        {
            member.Guild = guild;
        }

        if ((e.Data?.Resolved ?? e.Component?.Resolved) is not { } resolved) return;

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
            _logger.Log(LogLevel.Warning, $"Failed to process MESSAGE_CREATE event: {ex.Message}");
        }
    }

    /// <summary>
    /// Builds a stand-in for a channel the cache doesn't know, so its messages still reach handlers.
    /// DM channels are cached from here. A guild channel's real type is unknown, so it isn't cached.
    /// </summary>
    private DiscordChannel CreateUncachedChannel(ulong channelId, ulong? guildId, DiscordGuild? guild)
    {
        if (guildId is null)
        {
            DiscordChannel dm = new() { Id = channelId, Type = (int)ChannelType.DM };
            _cache.UpsertDmChannel(dm);
            return dm;
        }

        return new DiscordChannel { Id = channelId, Type = (int)ChannelType.GuildText, Guild_Id = guildId, Guild = guild };
    }

    private void OnGuildCreate(object? sender, GuildCreateEvent evt)
    {
        DiscordGuild guild = _cache.UpsertGuild(evt.Guild);

        // Cache channels from GUILD_CREATE
        if (evt.Channels is not null && evt.Channels.Length > 0)
        {
            _cache.SetChannels(evt.Guild.Id, evt.Channels);
        }

        // Cache members from GUILD_CREATE (partial list)
        if (evt.Members is not null && evt.Members.Length > 0)
        {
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
            _ = Task.Run(async () =>
            {
                try
                {
                    await LoadCompleteGuildDataAsync(evt.Guild.Id, evt.Channels, evt.Members, sendingGateway);
                }
                catch (Exception ex)
                {
                    _logger.Log(LogLevel.Warning, $"Failed to load complete guild data for {evt.Guild.Id}: {ex.Message}");
                }
            });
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

    private void OnChannelCreate(object? sender, DiscordChannel ch)
    {
        ulong? gid = ch.Guild_Id;
        if (gid is null)
        {
            _logger.Log(LogLevel.Information, $"DM channel created (id={ch.Id}, type={ch.Type}).");
            return; // do not cache DM channels
        }
        _cache.UpsertChannel(gid.Value, ch);
        DiscordGuild guild = _cache.TryGetGuild(gid.Value, out DiscordGuild g) ? g : new DiscordGuild { Id = gid.Value, Name = string.Empty };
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
        DiscordGuild guild = _cache.TryGetGuild(gid.Value, out DiscordGuild g) ? g : new DiscordGuild { Id = gid.Value, Name = string.Empty };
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
        DiscordGuild guild = _cache.TryGetGuild(gid.Value, out DiscordGuild g) ? g : new DiscordGuild { Id = gid.Value, Name = string.Empty };
        DiscordEvents.RaiseChannelDeleted(this, new ChannelEvent { Channel = ch, Guild = guild });
    }

    private void OnGuildRoleCreate(object? sender, GatewayRoleEvent e)
    {
        _cache.UpsertRole(e.GuildId, e.Role);
        DiscordGuild guild = _cache.TryGetGuild(e.GuildId, out DiscordGuild g) ? g : new DiscordGuild { Id = e.GuildId, Name = string.Empty };
        DiscordEvents.RaiseRoleCreated(this, new RoleEvent { Role = e.Role, Guild = guild });
    }

    private void OnGuildRoleUpdate(object? sender, GatewayRoleEvent e)
    {
        _cache.UpsertRole(e.GuildId, e.Role);
        DiscordGuild guild = _cache.TryGetGuild(e.GuildId, out DiscordGuild g) ? g : new DiscordGuild { Id = e.GuildId, Name = string.Empty };
        DiscordEvents.RaiseRoleUpdated(this, new RoleEvent { Role = e.Role, Guild = guild });
    }

    private void OnGuildRoleDelete(object? sender, GatewayRoleEvent e)
    {
        _cache.RemoveRole(e.GuildId, e.Role.Id);
        DiscordGuild guild = _cache.TryGetGuild(e.GuildId, out DiscordGuild g) ? g : new DiscordGuild { Id = e.GuildId, Name = string.Empty };
        DiscordEvents.RaiseRoleDeleted(this, new RoleEvent { Role = e.Role, Guild = guild });
    }

    private void OnThreadCreate(object? sender, DiscordChannel thread)
    {
        ulong? gid = thread.Guild_Id;
        if (gid is null) return;
        _cache.UpsertChannel(gid.Value, thread);
        DiscordGuild guild = _cache.TryGetGuild(gid.Value, out DiscordGuild g) ? g : new DiscordGuild { Id = gid.Value, Name = string.Empty };
        DiscordEvents.RaiseThreadCreated(this, new ThreadEvent { Thread = thread, Guild = guild });
    }

    private void OnThreadUpdate(object? sender, DiscordChannel thread)
    {
        ulong? gid = thread.Guild_Id;
        if (gid is null) return;
        _cache.UpsertChannel(gid.Value, thread);
        DiscordGuild guild = _cache.TryGetGuild(gid.Value, out DiscordGuild g) ? g : new DiscordGuild { Id = gid.Value, Name = string.Empty };
        DiscordEvents.RaiseThreadUpdated(this, new ThreadEvent { Thread = thread, Guild = guild });
    }

    private void OnThreadDelete(object? sender, DiscordChannel thread)
    {
        ulong? gid = thread.Guild_Id;
        if (gid is null) return;
        _cache.RemoveChannel(gid.Value, thread.Id);
        DiscordGuild guild = _cache.TryGetGuild(gid.Value, out DiscordGuild g) ? g : new DiscordGuild { Id = gid.Value, Name = string.Empty };
        DiscordEvents.RaiseThreadDeleted(this, new ThreadEvent { Thread = thread, Guild = guild });
    }

    private void OnGuildMemberAdd(object? sender, GatewayMemberEvent e)
    {
        _cache.UpsertMember(e.GuildId, e.Member);
        DiscordGuild guild = _cache.TryGetGuild(e.GuildId, out DiscordGuild g) ? g : new DiscordGuild { Id = e.GuildId, Name = string.Empty };
        DiscordEvents.RaiseMemberJoined(this, new MemberEvent { Member = e.Member, User = e.Member.User, Guild = guild });
    }

    private void OnGuildMemberUpdate(object? sender, GatewayMemberEvent e)
    {
        _cache.UpsertMember(e.GuildId, e.Member);
        DiscordGuild guild = _cache.TryGetGuild(e.GuildId, out DiscordGuild g) ? g : new DiscordGuild { Id = e.GuildId, Name = string.Empty };
        DiscordEvents.RaiseMemberUpdated(this, new MemberEvent { Member = e.Member, User = e.Member.User, Guild = guild });
    }

    private void OnGuildMemberRemove(object? sender, GatewayMemberEvent e)
    {
        _cache.RemoveMember(e.GuildId, e.Member.User.Id);
        DiscordGuild guild = _cache.TryGetGuild(e.GuildId, out DiscordGuild g) ? g : new DiscordGuild { Id = e.GuildId, Name = string.Empty };
        DiscordEvents.RaiseMemberLeft(this, new MemberEvent { Member = e.Member, User = e.Member.User, Guild = guild });
    }

    private void OnGuildMembersChunk(object? sender, GuildMembersChunkEvent e)
    {
        // Raise public event
        DiscordEvents.RaiseGuildMembersChunk(this, e);

        // Accumulate members from all chunks
        _cache.UpsertMembers(e.GuildId, e.Members);

        _logger.Log(LogLevel.Debug, $"Received member chunk {e.ChunkIndex + 1}/{e.ChunkCount} for guild {e.GuildId} ({e.Members.Length} members)");

        // Check if this was the last chunk
        if (e.ChunkIndex == e.ChunkCount - 1 && _pendingMemberChunks.TryRemove(e.GuildId, out int _) && _cache.TryGetGuild(e.GuildId, out DiscordGuild guild))
        {
            _logger.Log(LogLevel.Information, $"Guild {guild.Name} ({e.GuildId}) is fully loaded");
            DiscordEvents.RaiseGuildReady(this, new GuildEvent { Guild = guild });
        }
    }

    private void OnGuildBanAdd(object? sender, GatewayUserEvent e)
    {
        _cache.RemoveMember(e.GuildId, e.User.Id);
        DiscordGuild guild = _cache.TryGetGuild(e.GuildId, out DiscordGuild g) ? g : new DiscordGuild { Id = e.GuildId, Name = string.Empty };
        DiscordEvents.RaiseBanAdded(this, new BanEvent { User = e.User, Guild = guild, Member = null });
    }

    private void OnGuildBanRemove(object? sender, GatewayUserEvent e)
    {
        DiscordGuild guild = _cache.TryGetGuild(e.GuildId, out DiscordGuild g) ? g : new DiscordGuild { Id = e.GuildId, Name = string.Empty };
        DiscordEvents.RaiseBanRemoved(this, new BanEvent { User = e.User, Guild = guild, Member = null });
    }

    private void OnUserUpdate(object? sender, DiscordUser u)
    {
        _botUser = u; // Store bot's own user
        _cache.UpsertUser(u); // Cache bot user so it's accessible via DiscordContext

        // Update DiscordContext.BotUser reference
        DiscordContext.SetProvider(this, u, _cache);

        DiscordEvents.RaiseBotUserUpdated(this, new BotUserEvent { User = u });
    }

    private void OnGuildAuditLogEntryCreate(object? sender, GatewayAuditLogEvent e)
    {
        DiscordGuild guild = _cache.TryGetGuild(e.GuildId, out DiscordGuild g) ? g : new DiscordGuild { Id = e.GuildId, Name = string.Empty };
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
            _gateway.InteractionCreate += OnInteractionCreate;
            _gateway.SessionResumed += OnSessionResumed;
            _gateway.Disconnected += OnDisconnected;
            _gateway.Error += OnError;
            return;
        }
        _gateway.SessionResumed += OnSessionResumed;
        _gateway.Disconnected += OnDisconnected;
        _gateway.Error += OnError;
        _gateway.SessionReset += (_, _) => _cache.ResetAll();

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

    /// <summary>
    /// Disposes managed resources asynchronously.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedState, 1) != 0) return;
        _logger.Logged -= _onLoggerLogged;
        if (_onProviderAdded is not null) GeneratedRegistry.ProviderAdded -= _onProviderAdded;
        if (_onOwnerHandlerAdded is not null) OwnerEventRegistry.Added -= _onOwnerHandlerAdded;
        _cts.Cancel();

        Task[] pending = _fireAndForgetTasks.Keys.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
            catch
            {
                // Best effort shutdown
            }
        }

        if (Hosting is not null) await Hosting.DisposeAsync().ConfigureAwait(false);
        _singleShard?.Dispose();
        _gateway?.Dispose();
        _shardManager?.Dispose();
        _coordinator?.Dispose();
        _worker?.Dispose();
        _rest.Dispose();
        _cts.Dispose();
        DiscordContext.ClearProvider();
    }

    /// <summary>
    /// Disposes of managed resources. Prefer <see cref="DisposeAsync"/> when possible.
    /// </summary>
    public void Dispose()
    {
        DisposeAsync().GetAwaiter().GetResult();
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
            DiscordAddresses.Resolve(options.ApiBaseUrl, options.GatewayUrl, options.UseProxy),
            options.RunAllShards && options.ShardMode == ShardMode.SingleProcess,
            options.RawMode,
            options.HeavyServers,
            options.MessageQueue,
            options.ServerHosting);

        bot._homeServer = options.Server ?? 0;
        bot._registration = Enum.IsDefined(options.CommandRegistration) ? options.CommandRegistration
            : throw new ArgumentOutOfRangeException(nameof(options), "CommandRegistration isn't a known value.");
        bot.RegisterGeneratedProviders();
        bot.WireOwnerHandlers(options.TrustedAssemblies);
        HandlerServices.Configure(options.Services, bot);
        return bot;
    }

    /// <summary>
    /// Registers any manifests provided by source-generated initializers.
    /// </summary>
    private void RegisterGeneratedProviders()
    {
        // Code that registers later (loaded while running) is picked up too
        _onProviderAdded = provider => AddProvider(provider, resync: true);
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
        if (resync) CommandsChanged();
        return true;
    }

    /// <summary>
    /// Adds the attribute commands, buttons, modals and autocomplete in an assembly loaded while the bot runs, such as a
    /// plugin, and registers its commands in the bot's servers (its one server with ForServer). Code that registers by
    /// itself when first used is picked up without this call; this makes sure, for an assembly nothing has touched yet.
    /// Returns how many sets of handlers were added (0 if they already were).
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
    /// bot's servers. Nothing in the library keeps the assembly alive afterwards, so it can be unloaded. Load it again
    /// (a new load) to add it back. Returns how many sets of handlers were removed.
    /// Example: bot.RemoveCommands(pluginAssembly);
    /// </summary>
    public int RemoveCommands(System.Reflection.Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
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
        foreach (IGeneratedManifest manifest in removed)
        {
            _slashCommands.UnregisterGeneratedManifest(manifest);
            _autocomplete.UnregisterGenerated(manifest);
            _components.UnregisterGenerated(manifest.Components);
        }
        GeneratedRegistry.Forget(assembly);
        if (removed.Count > 0) CommandsChanged();
        return removed.Count;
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
        private IServiceProvider? _services;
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
        /// Example: builder.WithServerHosting(new ServerHostingOptions { ListenAddress = "https://+:9443/" })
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
            settings.Validate();
            _heavyServers = settings;
            return this;
        }

        /// <summary>
        /// Raw mode, for a bot that forwards Discord's events rather than handling them, such as a proxy.
        /// Every dispatch arrives through bot.RawEventReceived as Discord sent it. Typed events,
        /// command and component handlers, the cache (including writes from REST calls), startup preloads and
        /// DiscordContext are all off. Send with SendRawAsync, SendRawToShardAsync, SendRawToAllShardsAsync
        /// and SendRawRestAsync.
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
            _shardMode = ShardMode.SingleProcess;
            _allShards = true;
            _shardId = null;
            _totalShards = totalShards;
            return this;
        }

        /// <summary>
        /// Lets handler classes receive services through their constructors.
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
        /// ID, as soon as it starts, and nowhere else; handlers work as usual, raw mode included.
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
        /// Where the bot registers its attribute commands: Global (the default), one list for every server, sent once
        /// at start, which Discord can take up to an hour to show; or PerServer, each server's own list, sent as it
        /// arrives, which shows changes at once. [Global] on a command makes it global either way, and [ServerList]
        /// keeps a command in its listed servers either way. A bot for one server (ForServer) ignores this.
        /// Commands can't be used in DMs unless marked [Global(AllowDMs = true)].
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

            _shardMode = ShardMode.SingleProcess;
            _allShards = false;
            _shardId = shardId;
            _totalShards = totalShards;
            return this;
        }

        /// <summary>
        /// Configures distributed sharding as the cluster's coordinator. Run one coordinator process;
        /// if it is lost, a worker takes over until it is back.
        /// Example: builder.WithDistributedCoordinator(listenUrl: "http://+:8443/")
        /// </summary>
        public Builder WithDistributedCoordinator(string listenUrl)
        {
            if (string.IsNullOrWhiteSpace(listenUrl)) throw new ArgumentNullException(nameof(listenUrl));

            _shardMode = ShardMode.Distributed;
            _workerListenUrl = listenUrl;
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

            _shardMode = ShardMode.Distributed;
            _workerListenUrl = listenUrl;
            return this;
        }

        /// <summary>
        /// Configures distributed sharding as a worker node.
        /// Example: builder.WithDistributedWorker(coordinatorUrl: "http://192.168.1.100:8080/", listenUrl: "http://+:8080/", workerId: "worker-1")
        /// </summary>
        public Builder WithDistributedWorker(string coordinatorUrl, string listenUrl, string? workerId = null)
        {
            if (string.IsNullOrWhiteSpace(coordinatorUrl)) throw new ArgumentNullException(nameof(coordinatorUrl));
            if (string.IsNullOrWhiteSpace(listenUrl)) throw new ArgumentNullException(nameof(listenUrl));

            _shardMode = ShardMode.Distributed;
            _coordinatorUrl = coordinatorUrl;
            _workerListenUrl = listenUrl;
            _workerId = workerId ?? $"{Environment.MachineName}-{Guid.NewGuid():N}";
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
        /// between the nodes of a cluster always use the system proxy.
        /// Example: builder.WithProxy(false)
        /// </summary>
        public Builder WithProxy(bool useProxy)
        {
            _useProxy = useProxy;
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
                DiscordAddresses.Resolve(_apiBaseUrl, _gatewayUrl, _useProxy), _allShards, _rawMode, _heavyServers, _messageQueueDefaults, _serverHosting);

            bot._homeServer = _homeServer;
            bot._registration = _registration;
            bot.RegisterGeneratedProviders();
            bot.WireOwnerHandlers(_trustedAssemblies);
            HandlerServices.Configure(_services, bot);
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

    private async Task<DiscordGuild[]> GetAllCurrentUserGuildsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        List<DiscordGuild> all = new(pageSize);
        ulong? after = null;
        while (true)
        {
            string route = $"/users/@me/guilds?limit={pageSize}" + (after is null ? string.Empty : $"&after={after}");
            DiscordGuild[] page = await _rest.GetAsync<DiscordGuild[]>(route, ct).ConfigureAwait(false) ?? [];
            all.AddRange(page);
            if (page.Length < pageSize) return all.ToArray();
            after = page[^1].Id;
        }
    }

    private async Task PreloadAsync(CancellationToken ct)
    {
        try
        {
            if (_preloadGuilds || _preloadChannels || _preloadMembers)
            {
                DiscordGuild[] guilds = await GetAllCurrentUserGuildsAsync(ct).ConfigureAwait(false);

                // These are partial guild objects, so they must not overwrite fuller data from GUILD_CREATE
                foreach (DiscordGuild g in guilds)
                {
                    if (!_cache.TryGetGuild(g.Id, out _))
                    {
                        _cache.UpsertGuild(g);
                    }
                }

                if (_preloadChannels)
                {
                    foreach (DiscordGuild g in guilds)
                    {
                        var ch = await GetGuildChannelsAsync(g.Id.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                        _cache.SetChannels(g.Id, ch);
                    }
                }

                if (_preloadMembers)
                {
                    foreach (DiscordGuild g in guilds)
                    {
                        List<DiscordMember> all = new(1024);
                        string? after = null;
                        while (true)
                        {
                            var page = (await ListGuildMembersAsync(g.Id.ToString(CultureInfo.InvariantCulture), 1000, after, ct).ConfigureAwait(false)).ToArray();
                            if (page.Length == 0) break;
                            all.AddRange(page);
                            after = page[^1].User.Id.ToString(CultureInfo.InvariantCulture);
                            if (page.Length < 1000) break;
                        }
                        _cache.SetMembers(g.Id, all);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, $"Cache preload failed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Loads complete guild data after GUILD_CREATE, ensuring all channels and members are cached.
    /// Fires GuildReady event when complete.
    /// </summary>
    private async Task LoadCompleteGuildDataAsync(ulong guildId, DiscordChannel[]? guildCreateChannels, DiscordMember[]? guildCreateMembers, GatewayClient? gateway)
    {
        await Task.Delay(100); // Small delay to let connection stabilize

        bool needsMembers = false;
        bool needsChannels = false;

        // Check if we need to load channels via REST (if not provided in GUILD_CREATE)
        if (guildCreateChannels is null || guildCreateChannels.Length == 0)
        {
            _logger.Log(LogLevel.Debug, $"Loading channels for guild {guildId} via REST");
            try
            {
                var channels = await GetGuildChannelsAsync(guildId.ToString(CultureInfo.InvariantCulture), _cts.Token).ConfigureAwait(false);
                _cache.SetChannels(guildId, channels);
                needsChannels = true;
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Warning, $"Failed to load channels for guild {guildId}: {ex.Message}");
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
                    _pendingMemberChunks.TryAdd(guildId, 1);
                    if (gateway is null)
                    {
                        _logger.Log(LogLevel.Warning, $"Cannot request guild members for guild {guildId}: no gateway available");
                        _pendingMemberChunks.TryRemove(guildId, out _);
                        return;
                    }
                    _stats.OnGatewaySend(guildId);
                    await gateway.RequestGuildMembersAsync(guildId.ToString(CultureInfo.InvariantCulture));
                    needsMembers = true;

                    // Set up a timeout to prevent waiting forever
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30));
                        if (_pendingMemberChunks.TryRemove(guildId, out _))
                        {
                            _logger.Log(LogLevel.Warning, $"Timeout waiting for member chunks for guild {guildId}, firing GuildReady anyway");
                            if (_cache.TryGetGuild(guildId, out DiscordGuild guild))
                            {
                                DiscordEvents.RaiseGuildReady(this, new GuildEvent { Guild = guild });
                            }
                        }
                    });
                }
                catch (Exception ex)
                {
                    _logger.Log(LogLevel.Warning, $"Failed to request members for guild {guildId}: {ex.Message}");
                    _pendingMemberChunks.TryRemove(guildId, out _);
                }
            }
        }

        // If we didn't need to load anything asynchronously, fire GuildReady immediately
        if (!needsMembers && !needsChannels)
        {
            if (_cache.TryGetGuild(guildId, out DiscordGuild guild))
            {
                _logger.Log(LogLevel.Information, $"Guild {guild.Name} ({guildId}) is fully loaded");
                DiscordEvents.RaiseGuildReady(this, new GuildEvent { Guild = guild });
            }
        }
        else if (!needsMembers)
        {
            // We loaded channels but don't need members (no GuildMembers intent)
            // Fire GuildReady after a small delay to ensure channels are cached
            await Task.Delay(50);
            if (_cache.TryGetGuild(guildId, out DiscordGuild guild))
            {
                _logger.Log(LogLevel.Information, $"Guild {guild.Name} ({guildId}) is fully loaded");
                DiscordEvents.RaiseGuildReady(this, new GuildEvent { Guild = guild });
            }
        }
        // If we need members, GuildReady will fire when the last chunk arrives (handled in GuildMembersChunk event)
    }
}
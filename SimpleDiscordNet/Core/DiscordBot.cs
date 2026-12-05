using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using SimpleDiscordNet.Context;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Models.Requests;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Primitives;
using SimpleDiscordNet.Sharding;

namespace SimpleDiscordNet;

/// <summary>
/// Entry point for creating and running a Discord bot. Use <see cref="Builder"/> to configure.
/// </summary>
public sealed partial class DiscordBot : IDiscordBot
{
    private readonly string _token;
    private readonly DiscordIntents _intents;
    private readonly JsonSerializerOptions _json;
    private readonly NativeLogger _logger;
    private readonly RestClient _rest;
    private readonly GatewayClient? _gateway; // For non-sharded mode
    private ShardManager? _shardManager; // For SingleProcess sharding
    private readonly ShardCoordinator? _coordinator; // For Distributed coordinator
    private readonly DistributedWorker? _worker; // For Distributed worker
    private readonly CommandPermissionService _permissionService;
    private readonly SlashCommandService _slashCommands;
    private readonly ComponentService _components;
    private readonly AutocompleteService _autocomplete;
    private readonly CancellationTokenSource _cts = new();
    private readonly EntityCache _cache = new();

    private volatile DiscordUser? _botUser; // Bot's own user object

    private readonly bool _preloadGuilds;
    private readonly bool _preloadChannels;
    private readonly bool _preloadMembers;
    private readonly bool _autoLoadFullGuildData;

    private readonly bool _developmentMode;
    private readonly string[] _developmentGuildIds;

    private readonly List<IGeneratedManifest> _generatedManifests = [];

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
        bool developmentMode,
        IEnumerable<string>? developmentGuildIds,
        ShardMode shardMode,
        int? shardId,
        int? totalShards,
        string? coordinatorUrl,
        string? workerListenUrl,
        string? workerId,
        bool isOriginalCoordinator,
        SynchronizationContext? synchronizationContext,
        bool enableGatewayDebug,
        string? apiBaseUrl,
        string? gatewayUrl,
        bool useProxy)
    {
        if (apiBaseUrl is not null && !(Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out Uri? api) && api.Scheme is "https" or "http"))
            throw new ArgumentException("The API base URL must be an absolute http or https URL.", nameof(apiBaseUrl));
        if (gatewayUrl is not null && !(Uri.TryCreate(gatewayUrl, UriKind.Absolute, out Uri? gateway) && gateway.Scheme is "wss" or "ws"))
            throw new ArgumentException("The gateway URL must be an absolute ws or wss URL.", nameof(gatewayUrl));
        Uri? gatewayUri = gatewayUrl is null ? null : GatewayClient.CreateGatewayUri(gatewayUrl);

        _token = token;
        _intents = intents;
        _json = json;
        _logger = logger;
        _preloadGuilds = preloadGuilds;
        _preloadChannels = preloadChannels;
        _preloadMembers = preloadMembers;
        _autoLoadFullGuildData = autoLoadFullGuildData;
        _developmentMode = developmentMode;
        _developmentGuildIds = developmentGuildIds?.Where(static s => !string.IsNullOrWhiteSpace(s))
                                                  .Select(static s => s.Trim())
                                                  .Distinct(StringComparer.Ordinal)
                                                  .ToArray() ?? [];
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
            UseProxy = useProxy
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        RateLimiter rateLimiter = new(timeProvider ?? TimeProvider.System);
        RateLimitMonitor = rateLimiter;
        _rest = new RestClient(httpClient, token, json, logger, rateLimiter, apiBaseUrl);

        // Initialize based on shard mode
        switch (shardMode)
        {
            case ShardMode.SingleProcess when shardId.HasValue && totalShards.HasValue:
                // Single process with explicit sharding
                _shardManager = new ShardManager(token, intents, json, logger, gatewayDebugLog, gatewayUri, useProxy);
                _shardManager.ShardCreated += WireShard;
                break;

            case ShardMode.Distributed when coordinatorUrl is null:
                // Only workers are given a coordinator URL, so without one this node is a coordinator
                _coordinator = new ShardCoordinator(token, workerListenUrl ?? "https://+:8443/", logger, isOriginalCoordinator);
                break;

            case ShardMode.Distributed:
                // Distributed worker
                workerId ??= $"{Environment.MachineName}-{Guid.NewGuid():N}";
                _worker = new DistributedWorker(token, intents, json, logger, workerId, workerListenUrl ?? "http://+:8080/", coordinatorUrl, gatewayDebugLog);
                _worker.ShardManager.ShardCreated += WireShard;
                break;

            default:
                // Default: Single gateway (no sharding)
                _gateway = new GatewayClient(token, intents, json, debugLog: gatewayDebugLog, gatewayUri: gatewayUri, useProxy: useProxy);
                break;
        }

        _permissionService = new CommandPermissionService(logger);
        _slashCommands = new SlashCommandService(logger, _permissionService);
        _components = new ComponentService(logger);
        _autocomplete = new AutocompleteService(logger);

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

        // Register ambient provider so consumers can access cached data (both snapshots and live collections).
        DiscordContext.SetProvider(this, _botUser, _cache);

        // Optionally preload caches using REST (runs in background)
        if (_preloadGuilds || _preloadChannels || _preloadMembers)
        {
            _ = Task.Run(() => PreloadAsync(_cts.Token), cancellationToken);
        }

        // Generated handlers (if any) are registered during Build() via GeneratedRegistry providers.

        // In development mode, immediately sync all current slash commands to configured guilds
        if (_developmentMode)
        {
            try
            {
                if (_developmentGuildIds.Length == 0)
                {
                    _logger.Log(LogLevel.Warning, "DevelopmentMode is enabled but no DevelopmentGuildIds were provided. Skipping command sync.");
                }
                else
                {
                    await SyncSlashCommandsAsync(_developmentGuildIds, cancellationToken).ConfigureAwait(false);
                    _logger.Log(LogLevel.Information, $"Development sync complete for { _developmentGuildIds.Length } guild(s).");
                }
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"Development command sync failed: {ex.Message}", ex);
            }
        }

        // Start appropriate component based on shard mode
        switch (_shardMode)
        {
            case ShardMode.SingleProcess when _shardManager != null && _shardId.HasValue && _totalShards.HasValue:
                // Start specific shard via ShardManager
                await _shardManager.StartShardAsync(_shardId.Value, _totalShards.Value, cancellationToken).ConfigureAwait(false);
                break;

            case ShardMode.Distributed when _coordinator != null:
                // Start coordinator
                await _coordinator.StartAsync(cancellationToken).ConfigureAwait(false);
                break;

            case ShardMode.Distributed when _worker != null:
                // Start worker
                await _worker.StartAsync(cancellationToken).ConfigureAwait(false);
                break;

            default:
                // Start single gateway
                if (_gateway != null)
                    await _gateway.ConnectAsync(cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// Connects a shard's gateway events to this bot. ShardManager calls this before the shard
    /// connects, which also covers shards a coordinator assigns after startup.
    /// </summary>
    private void WireShard(Shard shard)
    {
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
            (_, _) => _cache.ResetAll());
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
            await _cts.CancelAsync();

            if (_gateway != null)
                await _gateway.DisconnectAsync().ConfigureAwait(false);

            if (_shardManager != null)
            {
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
    /// Synchronizes all registered slash commands to the specified guild ids.
    /// Example: await bot.SyncSlashCommandsAsync(new[] { "123456789012345678" });
    /// </summary>
    public async Task SyncSlashCommandsAsync(IEnumerable<string> guildIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(guildIds);
        IEnumerable<string> enumerable = guildIds.ToList();
        if (!enumerable.Any())
            throw new ArgumentException("At least one guild id must be provided for development mode.", nameof(guildIds));
        if (enumerable.First().Equals("0", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Guild id '0' is reserved for global commands and cannot be used for development mode.", nameof(guildIds));
        ApplicationInfo app = await _rest.GetApplicationAsync(ct).ConfigureAwait(false)
                  ?? throw new InvalidOperationException("Failed to fetch application info");
        if (_generatedManifests.Count == 0)
            throw new InvalidOperationException("No generated command manifests were found. Ensure the source generator is referenced in the application project.");

        ApplicationCommandDefinition[] typed = _generatedManifests.SelectMany(m => m.Definitions).Select(static d => d.ForGuild()).ToArray();
        foreach (string gid in enumerable)
        {
            await _rest.PutGuildCommandsAsync(app.Id, gid, typed, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Synchronizes all registered slash commands globally (available in all guilds).
    /// Global commands may take up to 1 hour to propagate.
    /// Example: await bot.SyncGlobalCommandsAsync();
    /// </summary>
    public async Task SyncGlobalCommandsAsync(CancellationToken ct = default)
    {
        ApplicationInfo app = await _rest.GetApplicationAsync(ct).ConfigureAwait(false)
                  ?? throw new InvalidOperationException("Failed to fetch application info");
        if (_generatedManifests.Count == 0)
            throw new InvalidOperationException("No generated command manifests were found. Ensure the source generator is referenced in the application project.");

        ApplicationCommandDefinition[] typed = _generatedManifests.SelectMany(m => m.Definitions).ToArray();
        await _rest.PutGlobalCommandsAsync(app.Id, typed, ct).ConfigureAwait(false);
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
    public async Task<DiscordGuild?> GetGuildAsync(string guildId, CancellationToken ct = default, bool useCache = true)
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
    public Task<DiscordGuild?> GetGuildAsync(ulong guildId, CancellationToken ct = default, bool useCache = true)
        => GetGuildAsync(guildId.ToString(CultureInfo.InvariantCulture), ct, useCache);

    /// <summary>
    /// Gets channels of a guild.
    /// Example: var channels = await bot.GetGuildChannelsAsync(guildId);
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve channels from cache first (default: true). If false, always fetches from Discord API.</param>
    public async Task<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(string guildId, CancellationToken ct = default, bool useCache = true)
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
    public Task<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(ulong guildId, CancellationToken ct = default, bool useCache = true)
        => GetGuildChannelsAsync(guildId.ToString(CultureInfo.InvariantCulture), ct, useCache);

    /// <summary>
    /// Gets channels of a guild.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve channels from cache first (default: true). If false, always fetches from Discord API.</param>
    public Task<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(DiscordGuild guild, CancellationToken ct = default, bool useCache = true)
        => GetGuildChannelsAsync(guild.Id, ct, useCache);

    /// <summary>
    /// Gets roles of a guild.
    /// Example: var roles = await bot.GetGuildRolesAsync(guildId);
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve roles from cache first (default: true). If false, always fetches from Discord API.</param>
    public async Task<IEnumerable<DiscordRole>> GetGuildRolesAsync(string guildId, CancellationToken ct = default, bool useCache = true)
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
    public Task<IEnumerable<DiscordRole>> GetGuildRolesAsync(ulong guildId, CancellationToken ct = default, bool useCache = true)
        => GetGuildRolesAsync(guildId.ToString(CultureInfo.InvariantCulture), ct, useCache);

    /// <summary>
    /// Gets roles of a guild.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve roles from cache first (default: true). If false, always fetches from Discord API.</param>
    public Task<IEnumerable<DiscordRole>> GetGuildRolesAsync(DiscordGuild guild, CancellationToken ct = default, bool useCache = true)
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
    /// Bulk deletes multiple messages (2-100 messages, must be less than 14 days old).
    /// Example: await bot.BulkDeleteMessagesAsync(channelId, new[] { msgId1, msgId2, msgId3 });
    /// </summary>
    public Task BulkDeleteMessagesAsync(string channelId, string[] messageIds, CancellationToken ct = default)
    {
        if (messageIds.Length < 2 || messageIds.Length > 100)
            throw new ArgumentException("Must provide between 2 and 100 message IDs", nameof(messageIds));
        return _rest.BulkDeleteMessagesAsync(channelId, messageIds, ct);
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
    public async Task<DiscordMember?> GetMemberAsync(string guildId, string userId, CancellationToken ct = default, bool useCache = true)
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
public async Task<DiscordUser?> GetUserAsync(string userId, CancellationToken ct = default, bool useCache = true)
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
public Task<DiscordUser?> GetUserAsync(ulong userId, CancellationToken ct = default, bool useCache = true)
    => GetUserAsync(userId.ToString(CultureInfo.InvariantCulture), ct, useCache);
/// <summary>
/// Gets a guild member by ID.
/// Example: var member = await bot.GetGuildMemberAsync(guildId, userId);
/// </summary>
/// <param name="useCache">Whether to attempt to retrieve the member from cache first (default: true). If false, always fetches from Discord API.</param>
public Task<DiscordMember?> GetGuildMemberAsync(string guildId, string userId, CancellationToken ct = default, bool useCache = true)
    => GetMemberAsync(guildId, userId, ct, useCache);

/// <summary>
/// Gets a guild member by ID.
/// Example: var member = await bot.GetGuildMemberAsync(guildId, userId);
/// </summary>
/// <param name="useCache">Whether to attempt to retrieve the member from cache first (default: true). If false, always fetches from Discord API.</param>
public Task<DiscordMember?> GetGuildMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default, bool useCache = true)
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
    public async Task<DiscordChannel?> GetChannelAsync(string channelId, CancellationToken ct = default, bool useCache = true)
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
    public Task<DiscordChannel?> GetChannelAsync(ulong channelId, CancellationToken ct = default, bool useCache = true)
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
    /// Creates a webhook in a channel.
    /// Example: await bot.CreateWebhookAsync(channelId, "My Webhook", avatarUrl: "...");
    /// </summary>
    public async Task<DiscordChannel?> CreateWebhookAsync(string channelId, string name, string? avatarUrl = null, CancellationToken ct = default)
    {
        var payload = new WebhookRequest { name = name, avatar = avatarUrl };
        return await _rest.PostChannelWebhookAsync<DiscordChannel>(channelId, payload, ct).ConfigureAwait(false);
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
        if (_worker != null)
            foreach (int wid in _worker.ShardManager.GetShardIds())
            {
                Shard? s = _worker.ShardManager.GetShard(wid);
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
        if (_worker != null)
            foreach (int wid in _worker.ShardManager.GetShardIds())
            {
                Shard? s = _worker.ShardManager.GetShard(wid);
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
        if (_worker != null)
            foreach (int wid in _worker.ShardManager.GetShardIds())
            {
                Shard? s = _worker.ShardManager.GetShard(wid);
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

    private void OnInteractionCreate(object? sender, InteractionCreateEvent e)
    {
        // Populate Guild from cache if this is a guild interaction
        InteractionCreateEvent enriched = e;
        if (e.GuildId is not null && ulong.TryParse(e.GuildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong guildId))
        {
            if (_cache.TryGetGuild(guildId, out DiscordGuild? guild))
            {
                enriched = e with { Guild = guild };
                AttachGuildToInteraction(enriched, guild);
            }
        }

        DiscordEvents.RaiseInteractionCreated(this, enriched);

        switch (enriched)
        {
            case { Type: InteractionType.ApplicationCommand, Data: not null }:
                TrackBackgroundTask(() => _slashCommands.HandleAsync(enriched, _rest, _cts.Token), "slash command handler");
                break;
            case { Type: InteractionType.ApplicationCommandAutocomplete, Data: not null }:
                TrackBackgroundTask(() => _autocomplete.HandleAsync(enriched, _rest, _cts.Token), "autocomplete handler");
                break;
            case { Type: InteractionType.MessageComponent, Component: not null } or { Type: InteractionType.ModalSubmit, Modal: not null }:
                TrackBackgroundTask(() => _components.HandleAsync(enriched, _rest, _cts.Token), "component/modal handler");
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

        // Only wire single gateway (sharded gateways are wired in StartAsync)
        if (_gateway == null) return;

        // Basic lifecycle and message routing
        _gateway.Connected += OnConnected;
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
            options.DevelopmentMode,
            options.DevelopmentGuildIds,
            options.ShardMode,
            options.ShardId,
            options.TotalShards,
            options.CoordinatorUrl,
            options.WorkerListenUrl,
            options.WorkerId,
            options.IsOriginalCoordinator,
            options.SynchronizationContext,
            options.EnableGatewayDebug,
            options.ApiBaseUrl,
            options.GatewayUrl,
            options.UseProxy);

        bot.RegisterGeneratedProviders();
        HandlerServices.Configure(options.Services, bot);
        return bot;
    }

    /// <summary>
    /// Registers any manifests provided by source-generated initializers.
    /// </summary>
    private void RegisterGeneratedProviders()
    {
        foreach (IGeneratedManifestProvider provider in GeneratedRegistry.Providers)
        {
            try
            {
                RegisterGeneratedHandlers(provider.CreateManifest());
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Warning, $"Failed to register generated manifest: {ex.Message}");
            }
        }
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
        private bool _developmentMode;
        private readonly List<string> _developmentGuildIds = [];
        private ShardMode _shardMode = ShardMode.SingleProcess;
        private int? _shardId;
        private int? _totalShards;
        private string? _coordinatorUrl;
        private string? _workerListenUrl;
        private string? _workerId;
        private bool _isOriginalCoordinator;
        private SynchronizationContext? _synchronizationContext;
        private bool _enableGatewayDebug;
        private string? _apiBaseUrl;
        private string? _gatewayUrl;
        private bool _useProxy = true;
        private IServiceProvider? _services;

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
        /// Enables or disables development mode. When enabled, all registered slash commands
        /// are synchronized immediately to the configured development guilds on Start.
        /// Example: builder.WithDevelopmentMode(enabled: true);
        /// </summary>
        public Builder WithDevelopmentMode(bool enabled = true)
        {
            _developmentMode = enabled;
            return this;
        }

        /// <summary>
        /// Adds a single development guild id for immediate slash command synchronization.
        /// Example: builder.WithDevelopmentGuild("123456789012345678");
        /// </summary>
        public Builder WithDevelopmentGuild(string guildId)
        {
            if (!string.IsNullOrWhiteSpace(guildId))
                _developmentGuildIds.Add(guildId.Trim());
            return this;
        }

        /// <summary>
        /// Adds multiple development guild ids for immediate slash command synchronization.
        /// Example: builder.WithDevelopmentGuilds(new[] { "123456789012345678", "987654321098765432" });
        /// </summary>
        public Builder WithDevelopmentGuilds(IEnumerable<string> guildIds)
        {
            ArgumentNullException.ThrowIfNull(guildIds);
            foreach (string id in guildIds)
            {
                if (!string.IsNullOrWhiteSpace(id)) _developmentGuildIds.Add(id.Trim());
            }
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
            _shardId = shardId;
            _totalShards = totalShards;
            return this;
        }

        /// <summary>
        /// Configures distributed sharding as a coordinator.
        /// Example: builder.WithDistributedCoordinator(listenUrl: "http://+:8080/", isOriginal: true)
        /// </summary>
        public Builder WithDistributedCoordinator(string listenUrl, bool isOriginalCoordinator = true)
        {
            if (string.IsNullOrWhiteSpace(listenUrl)) throw new ArgumentNullException(nameof(listenUrl));

            _shardMode = ShardMode.Distributed;
            _workerListenUrl = listenUrl;
            _isOriginalCoordinator = isOriginalCoordinator;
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
        /// Sends REST requests to a proxy or test server that speaks Discord's API instead of https://discord.com/api/v10.
        /// Example: builder.WithApiBaseUrl("https://bot.example.com/api/v10")
        /// </summary>
        public Builder WithApiBaseUrl(string apiBaseUrl)
        {
            _apiBaseUrl = apiBaseUrl ?? throw new ArgumentNullException(nameof(apiBaseUrl));
            return this;
        }

        /// <summary>
        /// Connects to a proxy or test server that speaks Discord's gateway instead of wss://gateway.discord.gg.
        /// Distributed sharding still connects its shards to Discord's gateway.
        /// Example: builder.WithGatewayUrl("wss://bot.example.com/gateway")
        /// </summary>
        public Builder WithGatewayUrl(string gatewayUrl)
        {
            _gatewayUrl = gatewayUrl ?? throw new ArgumentNullException(nameof(gatewayUrl));
            return this;
        }

        /// <summary>
        /// Chooses whether REST and the gateway go through the system proxy (HttpClient.DefaultProxy). On by default.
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

            DiscordBot bot = new(_token!, _intents, _json, _logger, _timeProvider, _preloadGuilds, _preloadChannels, _preloadMembers, _autoLoadFullGuildData, _developmentMode, _developmentGuildIds,
                _shardMode, _shardId, _totalShards, _coordinatorUrl, _workerListenUrl, _workerId, _isOriginalCoordinator, _synchronizationContext, _enableGatewayDebug,
                _apiBaseUrl, _gatewayUrl, _useProxy);

            bot.RegisterGeneratedProviders();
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
        _generatedManifests.Add(manifest);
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
using System.Collections.Concurrent;
using System.Text.Json;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Models;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Manages lifecycle of all local shards in both SingleProcess and Distributed modes.
/// Handles connection, reconnection, and metrics collection for shards running on this machine.
/// Example: var manager = new ShardManager(token, intents, json, logger); await manager.StartShardAsync(0, 4, ct); // Shard 0 of 4
/// </summary>
internal sealed class ShardManager : IShardHost, IDisposable
{
    private readonly ProtectedToken _token;
    private readonly DiscordIntents _intents;
    private readonly JsonSerializerOptions _json;
    private readonly NativeLogger _logger;
    private readonly Action<string>? _gatewayDebugLog;
    private readonly ConcurrentDictionary<int, Shard> _shards = new();
    private volatile IdentifyRateLimiter _identifyLimiter = new(maxConcurrency: 1);
    private volatile bool _disposed;

    /// <summary>
    /// Raised for each new shard before it connects, so subscribers can't miss its first events.
    /// </summary>
    public event Action<Shard>? ShardCreated;

    /// <summary>
    /// Raised after a shard stops and is removed, including one that failed to start.
    /// </summary>
    public event Action<Shard>? ShardStopped;

    /// <summary>
    /// The address other nodes reach this process at, shown in <see cref="ShardInfo.HostUrl"/>. Set for distributed workers.
    /// </summary>
    public string? HostUrl { get; set; }

    private readonly DiscordAddresses _addresses;
    private readonly bool _rawMode;

    /// <summary>
    /// The cluster's login permit, set by a distributed worker. Each fresh login waits for this worker's own turn first
    /// (the local limiter, unchanged) and then for the coordinator's permit, so no two workers log in a bucket closer
    /// than the cluster's spacing. Null (the default, and in every single-process mode) means local spacing only.
    /// </summary>
    internal volatile IIdentifyPermit? Permit;

    /// <param name="identifyInterval">The spacing of this process's own login turns per bucket; Discord's 5 seconds when null. Tests give a shorter one.</param>
    public ShardManager(ProtectedToken token, DiscordIntents intents, JsonSerializerOptions json, NativeLogger logger, Action<string>? gatewayDebugLog = null, DiscordAddresses? addresses = null, bool rawMode = false, TimeSpan? identifyInterval = null)
    {
        if (identifyInterval is { } interval) _identifyLimiter = new IdentifyRateLimiter(1, TimeProvider.System, TimeSpan.Zero, interval);
        _rawMode = rawMode;
        _addresses = addresses ?? DiscordAddresses.Default;
        _token = token;
        _intents = intents;
        _json = json;
        _logger = logger;
        _gatewayDebugLog = gatewayDebugLog;
    }

    /// <summary>
    /// Applies Discord's max_concurrency value to shards identifying from this process.
    /// </summary>
    public void SetMaxConcurrency(int maxConcurrency)
    {
        IdentifyRateLimiter current = _identifyLimiter;
        if (current.MaxConcurrency == Math.Max(1, maxConcurrency)) return;

        // Identifies already sent through the old limiter still count toward Discord's 5 second window: the new one
        // starts with the old one's remaining wait, on the monotonic clock
        _identifyLimiter = current.Replace(maxConcurrency);
    }

    /// <summary>
    /// Creates and starts a shard with the given ID and total shard count.
    /// Example: await manager.StartShardAsync(0, 4, ct); // Start shard 0 of 4
    /// </summary>
    public async Task<Shard> StartShardAsync(int shardId, int totalShards, CancellationToken ct = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ShardManager));

        // Each turn is spaced from the one before and from when that login really went out, through the current limiter,
        // then the cluster's permit (when this is a distributed worker's manager) is asked for
        var shard = new Shard(shardId, totalShards, _token, _intents, _json, _logger, _gatewayDebugLog, WaitForLoginTurnAsync, _addresses, _rawMode,
            identifySent: LoginSent);
        if (!_shards.TryAdd(shardId, shard))
        {
            shard.Dispose();
            throw new InvalidOperationException($"Shard {shardId} is already running");
        }

        // Dispose may have run between the check above and the add, and would have missed this shard
        if (_disposed)
        {
            _shards.TryRemove(KeyValuePair.Create(shardId, shard));
            shard.Dispose();
            throw new ObjectDisposedException(nameof(ShardManager));
        }

        try
        {
            ShardCreated?.Invoke(shard);
            await shard.ConnectAsync(ct).ConfigureAwait(false);
            _logger.Log(LogLevel.Information, $"Shard {shardId}/{totalShards} connected successfully");
            return shard;
        }
        catch
        {
            // Only this instance: if it was stopped while connecting, a new one may have the same ID by now.
            // A shard StopShardAsync already removed has had ShardStopped raised there, so it isn't raised twice.
            bool removedHere = _shards.TryRemove(KeyValuePair.Create(shardId, shard));
            shard.Dispose();
            if (removedHere) RaiseStopped(shard);
            throw;
        }
    }

    private async Task WaitForLoginTurnAsync(int shardId, CancellationToken ct)
    {
        await _identifyLimiter.WaitAsync(shardId, ct).ConfigureAwait(false);
        if (Permit is { } permit) await permit.WaitAsync(shardId, ct).ConfigureAwait(false);
    }

    private void LoginSent(int shardId)
    {
        _identifyLimiter.RecordSent(shardId);
        Permit?.ReportSent(shardId);
    }

    Task IShardHost.StartAsync(int shardId, int totalShards, CancellationToken ct) => StartShardAsync(shardId, totalShards, ct);

    /// <summary>
    /// Stops and removes a shard by ID.
    /// Example: await manager.StopShardAsync(0); // Stop shard 0
    /// </summary>
    public async Task StopShardAsync(int shardId)
    {
        if (_shards.TryRemove(shardId, out Shard? shard))
        {
            try
            {
                await shard.DisconnectAsync().ConfigureAwait(false);
                _logger.Log(LogLevel.Information, $"Shard {shardId} stopped successfully");
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"Error stopping shard {shardId}: {ex.Message}", ex);
            }
            finally
            {
                shard.Dispose();
                RaiseStopped(shard);
            }
        }
    }

    private void RaiseStopped(Shard shard)
    {
        try
        {
            ShardStopped?.Invoke(shard);
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, $"ShardStopped handler failed for shard {shard.Id}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Closes every shard's connection cleanly, all at once, and removes them.
    /// Discord ends each session immediately instead of waiting for the heartbeat to time out.
    /// </summary>
    public Task StopAllAsync()
    {
        return Task.WhenAll(_shards.Keys.ToArray().Select(StopShardAsync));
    }

    /// <summary>
    /// Gets a shard by ID, or null if not found.
    /// Example: var shard = manager.GetShard(0);
    /// </summary>
    public Shard? GetShard(int shardId)
    {
        _shards.TryGetValue(shardId, out var shard);
        return shard;
    }

    /// <summary>
    /// Gets a snapshot of one shard, or null if it isn't running here.
    /// </summary>
    public ShardInfo? GetShardInfo(int shardId) => GetShard(shardId)?.ToInfo(HostUrl);

    /// <summary>
    /// Gets information about all running shards.
    /// Example: var infos = manager.GetAllShardInfos(); // Returns ShardInfo array
    /// </summary>
    public ShardInfo[] GetAllShardInfos()
    {
        // Values is a snapshot, so shards starting or stopping meanwhile can't break the copy
        string? hostUrl = HostUrl;
        return _shards.Values.Select(s => s.ToInfo(hostUrl)).OrderBy(static s => s.Id).ToArray();
    }

    /// <summary>
    /// Gets the total number of shards running on this machine.
    /// Example: int count = manager.ShardCount;
    /// </summary>
    public int ShardCount => _shards.Count;

    /// <summary>
    /// Gets all shard IDs running on this machine.
    /// Example: var ids = manager.GetShardIds(); // Returns [0, 1, 2]
    /// </summary>
    public int[] GetShardIds()
    {
        return _shards.Keys.ToArray();
    }

    /// <summary>
    /// Stops all shards and releases resources.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (KeyValuePair<int, Shard> kvp in _shards)
        {
            try
            {
                kvp.Value.Dispose();
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"Error disposing shard {kvp.Key}: {ex.Message}", ex);
            }
        }
        _shards.Clear();
    }

    /// <summary>
    /// Wires gateway events from a shard to provided handlers.
    /// Example: manager.WireShardEvents(shard, OnMessageCreate, OnInteractionCreate, ...);
    /// </summary>
    internal static void WireShardEvents(
        Shard shard,
        EventHandler? onConnected,
        EventHandler<Exception?>? onDisconnected,
        EventHandler<Exception>? onError,
        EventHandler<MessageCreateEventRaw>? onMessageCreate,
        EventHandler<InteractionCreateEvent>? onInteractionCreate,
        EventHandler<Events.GuildCreateEvent>? onGuildCreate,
        EventHandler<Entities.DiscordGuild>? onGuildUpdate,
        EventHandler<ulong>? onGuildDelete,
        EventHandler<Events.GuildEmojisUpdateEvent>? onGuildEmojisUpdate,
        EventHandler<Events.VoiceStateUpdateEvent>? onVoiceStateUpdate,
        EventHandler<Events.PresenceUpdateEvent>? onPresenceUpdate,
        EventHandler<Events.TypingStartEvent>? onTypingStart,
        EventHandler<Events.WebhooksUpdateEvent>? onWebhooksUpdate,
        EventHandler<Events.InviteCreateEvent>? onInviteCreate,
        EventHandler<Events.InviteDeleteEvent>? onInviteDelete,
        EventHandler<Events.GuildIntegrationsUpdateEvent>? onGuildIntegrationsUpdate,
        EventHandler<Events.AutoModerationRuleCreatedEvent>? onAutoModerationRuleCreated,
        EventHandler<Events.AutoModerationRuleUpdatedEvent>? onAutoModerationRuleUpdated,
        EventHandler<Events.AutoModerationRuleDeletedEvent>? onAutoModerationRuleDeleted,
        EventHandler<Events.AutoModerationActionExecutionEvent>? onAutoModerationActionExecution,
        EventHandler<Events.StageInstanceCreatedEvent>? onStageInstanceCreated,
        EventHandler<Events.StageInstanceUpdatedEvent>? onStageInstanceUpdated,
        EventHandler<Events.StageInstanceDeletedEvent>? onStageInstanceDeleted,
        EventHandler<Events.GuildScheduledEventCreatedEvent>? onGuildScheduledEventCreated,
        EventHandler<Events.GuildScheduledEventUpdatedEvent>? onGuildScheduledEventUpdated,
        EventHandler<Events.GuildScheduledEventDeletedEvent>? onGuildScheduledEventDeleted,
        EventHandler<Events.GuildScheduledEventUserAddedEvent>? onGuildScheduledEventUserAdded,
        EventHandler<Events.GuildScheduledEventUserRemovedEvent>? onGuildScheduledEventUserRemoved,
        EventHandler<Events.IntegrationCreatedEvent>? onIntegrationCreated,
        EventHandler<Events.IntegrationUpdatedEvent>? onIntegrationUpdated,
        EventHandler<Events.IntegrationDeletedEvent>? onIntegrationDeleted,
        EventHandler<Events.VoiceServerUpdateEvent>? onVoiceServerUpdate,
        EventHandler<Events.GuildJoinRequestCreatedEvent>? onGuildJoinRequestCreated,
        EventHandler<Events.GuildJoinRequestUpdatedEvent>? onGuildJoinRequestUpdated,
        EventHandler<Events.GuildJoinRequestDeletedEvent>? onGuildJoinRequestDeleted,
        EventHandler<Events.PollVoteAddedEvent>? onPollVoteAdded,
        EventHandler<Events.PollVoteRemovedEvent>? onPollVoteRemoved,
        EventHandler<Entities.DiscordChannel>? onChannelCreate,
        EventHandler<Entities.DiscordChannel>? onChannelUpdate,
        EventHandler<Entities.DiscordChannel>? onChannelDelete,
        EventHandler<Events.GatewayRoleEvent>? onGuildRoleCreate,
        EventHandler<Events.GatewayRoleEvent>? onGuildRoleUpdate,
        EventHandler<Events.GatewayRoleEvent>? onGuildRoleDelete,
        EventHandler<Entities.DiscordChannel>? onThreadCreate,
        EventHandler<Entities.DiscordChannel>? onThreadUpdate,
        EventHandler<Entities.DiscordChannel>? onThreadDelete,
        EventHandler<Events.GatewayMemberEvent>? onGuildMemberAdd,
        EventHandler<Events.GatewayMemberEvent>? onGuildMemberUpdate,
        EventHandler<Events.GatewayMemberEvent>? onGuildMemberRemove,
        EventHandler<Events.GuildMembersChunkEvent>? onGuildMembersChunk,
        EventHandler<Events.GatewayUserEvent>? onGuildBanAdd,
        EventHandler<Events.GatewayUserEvent>? onGuildBanRemove,
        EventHandler<Entities.DiscordUser>? onUserUpdate,
        EventHandler<Events.GatewayAuditLogEvent>? onGuildAuditLogEntryCreate,
        EventHandler<Events.MessageUpdateEvent>? onMessageUpdate,
        EventHandler<Events.MessageEvent>? onMessageDelete,
        EventHandler<Events.MessageEvent>? onMessageDeleteBulk,
        EventHandler<Events.ReactionEvent>? onMessageReactionAdd,
        EventHandler<Events.ReactionEvent>? onMessageReactionRemove,
        EventHandler<Events.MessageEvent>? onMessageReactionRemoveAll,
        EventHandler<Events.ReactionEvent>? onMessageReactionRemoveEmoji,
        EventHandler? onSessionResumed = null,
        EventHandler? onSessionReset = null)
    {
        var gateway = shard.Gateway;
        if (onConnected != null) gateway.Connected += onConnected;
        if (onSessionResumed != null) gateway.SessionResumed += onSessionResumed;
        if (onDisconnected != null) gateway.Disconnected += onDisconnected;
        if (onError != null) gateway.Error += onError;
        if (onSessionReset != null) gateway.SessionReset += onSessionReset;
        if (onMessageCreate != null) gateway.MessageCreate += onMessageCreate;
        if (onInteractionCreate != null) gateway.InteractionCreate += onInteractionCreate;
        if (onGuildCreate != null) gateway.GuildCreate += onGuildCreate;
        if (onGuildUpdate != null) gateway.GuildUpdate += onGuildUpdate;
        if (onGuildDelete != null) gateway.GuildDelete += onGuildDelete;
        if (onGuildEmojisUpdate != null) gateway.GuildEmojisUpdate += onGuildEmojisUpdate;
        if (onVoiceStateUpdate != null) gateway.VoiceStateUpdate += onVoiceStateUpdate;
        if (onPresenceUpdate != null) gateway.PresenceUpdate += onPresenceUpdate;
        if (onTypingStart != null) gateway.TypingStart += onTypingStart;
        if (onWebhooksUpdate != null) gateway.WebhooksUpdate += onWebhooksUpdate;
        if (onInviteCreate != null) gateway.InviteCreate += onInviteCreate;
        if (onInviteDelete != null) gateway.InviteDelete += onInviteDelete;
        if (onGuildIntegrationsUpdate != null) gateway.GuildIntegrationsUpdate += onGuildIntegrationsUpdate;
        if (onAutoModerationRuleCreated != null) gateway.AutoModerationRuleCreated += onAutoModerationRuleCreated;
        if (onAutoModerationRuleUpdated != null) gateway.AutoModerationRuleUpdated += onAutoModerationRuleUpdated;
        if (onAutoModerationRuleDeleted != null) gateway.AutoModerationRuleDeleted += onAutoModerationRuleDeleted;
        if (onAutoModerationActionExecution != null) gateway.AutoModerationActionExecution += onAutoModerationActionExecution;
        if (onStageInstanceCreated != null) gateway.StageInstanceCreated += onStageInstanceCreated;
        if (onStageInstanceUpdated != null) gateway.StageInstanceUpdated += onStageInstanceUpdated;
        if (onStageInstanceDeleted != null) gateway.StageInstanceDeleted += onStageInstanceDeleted;
        if (onGuildScheduledEventCreated != null) gateway.GuildScheduledEventCreated += onGuildScheduledEventCreated;
        if (onGuildScheduledEventUpdated != null) gateway.GuildScheduledEventUpdated += onGuildScheduledEventUpdated;
        if (onGuildScheduledEventDeleted != null) gateway.GuildScheduledEventDeleted += onGuildScheduledEventDeleted;
        if (onGuildScheduledEventUserAdded != null) gateway.GuildScheduledEventUserAdded += onGuildScheduledEventUserAdded;
        if (onGuildScheduledEventUserRemoved != null) gateway.GuildScheduledEventUserRemoved += onGuildScheduledEventUserRemoved;
        if (onIntegrationCreated != null) gateway.IntegrationCreated += onIntegrationCreated;
        if (onIntegrationUpdated != null) gateway.IntegrationUpdated += onIntegrationUpdated;
        if (onIntegrationDeleted != null) gateway.IntegrationDeleted += onIntegrationDeleted;
        if (onVoiceServerUpdate != null) gateway.VoiceServerUpdate += onVoiceServerUpdate;
        if (onGuildJoinRequestCreated != null) gateway.GuildJoinRequestCreated += onGuildJoinRequestCreated;
        if (onGuildJoinRequestUpdated != null) gateway.GuildJoinRequestUpdated += onGuildJoinRequestUpdated;
        if (onGuildJoinRequestDeleted != null) gateway.GuildJoinRequestDeleted += onGuildJoinRequestDeleted;
        if (onPollVoteAdded != null) gateway.PollVoteAdded += onPollVoteAdded;
        if (onPollVoteRemoved != null) gateway.PollVoteRemoved += onPollVoteRemoved;
        if (onChannelCreate != null) gateway.ChannelCreate += onChannelCreate;
        if (onChannelUpdate != null) gateway.ChannelUpdate += onChannelUpdate;
        if (onChannelDelete != null) gateway.ChannelDelete += onChannelDelete;
        if (onGuildRoleCreate != null) gateway.GuildRoleCreate += onGuildRoleCreate;
        if (onGuildRoleUpdate != null) gateway.GuildRoleUpdate += onGuildRoleUpdate;
        if (onGuildRoleDelete != null) gateway.GuildRoleDelete += onGuildRoleDelete;
        if (onThreadCreate != null) gateway.ThreadCreate += onThreadCreate;
        if (onThreadUpdate != null) gateway.ThreadUpdate += onThreadUpdate;
        if (onThreadDelete != null) gateway.ThreadDelete += onThreadDelete;
        if (onGuildMemberAdd != null) gateway.GuildMemberAdd += onGuildMemberAdd;
        if (onGuildMemberUpdate != null) gateway.GuildMemberUpdate += onGuildMemberUpdate;
        if (onGuildMemberRemove != null) gateway.GuildMemberRemove += onGuildMemberRemove;
        if (onGuildMembersChunk != null) gateway.GuildMembersChunk += onGuildMembersChunk;
        if (onGuildBanAdd != null) gateway.GuildBanAdd += onGuildBanAdd;
        if (onGuildBanRemove != null) gateway.GuildBanRemove += onGuildBanRemove;
        if (onUserUpdate != null) gateway.UserUpdate += onUserUpdate;
        if (onGuildAuditLogEntryCreate != null) gateway.GuildAuditLogEntryCreate += onGuildAuditLogEntryCreate;
        if (onMessageUpdate != null) gateway.MessageUpdate += onMessageUpdate;
        if (onMessageDelete != null) gateway.MessageDelete += onMessageDelete;
        if (onMessageDeleteBulk != null) gateway.MessageDeleteBulk += onMessageDeleteBulk;
        if (onMessageReactionAdd != null) gateway.MessageReactionAdd += onMessageReactionAdd;
        if (onMessageReactionRemove != null) gateway.MessageReactionRemove += onMessageReactionRemove;
        if (onMessageReactionRemoveAll != null) gateway.MessageReactionRemoveAll += onMessageReactionRemoveAll;
        if (onMessageReactionRemoveEmoji != null) gateway.MessageReactionRemoveEmoji += onMessageReactionRemoveEmoji;
    }
}

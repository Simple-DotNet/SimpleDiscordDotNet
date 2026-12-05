using System.Text.Json.Serialization;

namespace SimpleDiscordNet.Sharding.Models;

/// <summary>
/// A member of the cluster, in succession order. Position 1 is the original coordinator, the
/// workers follow in the order they joined. When the coordinator is lost, the first worker in this
/// order that can still reach more than half of the members takes over.
/// </summary>
[method: JsonConstructor]
internal sealed record SuccessionEntry(
    [property: JsonPropertyName("position")] int Position,
    [property: JsonPropertyName("process_id")] string ProcessId,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("is_original_coordinator")] bool IsOriginalCoordinator
);

/// <summary>
/// Sent by every worker every few seconds. The first one registers the worker. It says which shards
/// the worker is running, so the coordinator never starts a shard somewhere else while it still runs here.
/// </summary>
[method: JsonConstructor]
internal sealed record WorkerHeartbeat(
    [property: JsonPropertyName("process_id")] string ProcessId,
    [property: JsonPropertyName("listen_url")] string ListenUrl,
    [property: JsonPropertyName("term")] long Term,
    [property: JsonPropertyName("max_shards")] int? MaxShards,
    [property: JsonPropertyName("running_shards")] List<int> RunningShards,
    [property: JsonPropertyName("total_shards")] int TotalShards,
    [property: JsonPropertyName("known_members")] List<SuccessionEntry> KnownMembers,
    [property: JsonPropertyName("metrics")] WorkerMetrics Metrics
);

/// <summary>
/// The coordinator's answer to a heartbeat.
/// When <see cref="LeaseGranted"/> is true the worker may keep running shards for another lease period,
/// and should run exactly <see cref="Shards"/>. When it is false nothing is renewed: the coordinator
/// can't currently reach more than half of the cluster.
/// <see cref="MovedTo"/> is set when this coordinator handed over to another one.
/// </summary>
[method: JsonConstructor]
internal sealed record HeartbeatReply(
    [property: JsonPropertyName("term")] long Term,
    [property: JsonPropertyName("coordinator_id")] string CoordinatorId,
    [property: JsonPropertyName("lease_granted")] bool LeaseGranted,
    [property: JsonPropertyName("shards")] List<int> Shards,
    [property: JsonPropertyName("total_shards")] int TotalShards,
    [property: JsonPropertyName("max_concurrency")] int MaxConcurrency,
    [property: JsonPropertyName("members")] List<SuccessionEntry> Members,
    [property: JsonPropertyName("moved_to")] string? MovedTo
);

/// <summary>
/// Sent by a worker that is shutting down, so its shards move at once.
/// </summary>
[method: JsonConstructor]
internal sealed record UnregisterRequest(
    [property: JsonPropertyName("process_id")] string ProcessId
);

/// <summary>
/// Resource use and shard statistics, sent inside every heartbeat.
/// </summary>
[method: JsonConstructor]
internal sealed record WorkerMetrics(
    [property: JsonPropertyName("cpu_usage")] double CpuUsage,
    [property: JsonPropertyName("memory_usage_mb")] long MemoryUsageMb,
    [property: JsonPropertyName("shards")] List<ShardMetrics> Shards
);

/// <summary>
/// Metrics for a single shard. A latency of -1 means none has been measured yet.
/// </summary>
[method: JsonConstructor]
internal sealed record ShardMetrics(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("guild_count")] int GuildCount,
    [property: JsonPropertyName("gateway_latency")] int GatewayLatency,
    [property: JsonPropertyName("events_per_second")] int EventsPerSecond,
    [property: JsonPropertyName("commands_per_second")] int CommandsPerSecond
);

/// <summary>
/// Health of a node. Workers use it to find the current coordinator and to see which members are reachable.
/// HasCoordinator is false on a worker that has had no accepted heartbeat for a while; only such workers
/// count as votes for a takeover.
/// </summary>
[method: JsonConstructor]
internal sealed record HealthCheckResponse(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("process_id")] string ProcessId,
    [property: JsonPropertyName("is_coordinator")] bool IsCoordinator,
    [property: JsonPropertyName("is_active_coordinator")] bool IsActiveCoordinator,
    [property: JsonPropertyName("has_coordinator")] bool HasCoordinator,
    [property: JsonPropertyName("term")] long Term,
    [property: JsonPropertyName("shards")] List<int> Shards,
    [property: JsonPropertyName("timestamp")] long Timestamp
);

/// <summary>
/// Moving one shard from one worker to another. Internal to the coordinator, never sent.
/// </summary>
internal sealed record ShardMigrationRequest(
    int ShardId,
    string FromNode,
    string ToNode,
    string Reason,
    long Timestamp
);

/// <summary>
/// State of a worker as the coordinator sees it.
/// </summary>
[method: JsonConstructor]
internal sealed record PeerNodeState(
    [property: JsonPropertyName("process_id")] string ProcessId,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("shards")] List<int> Shards,
    [property: JsonPropertyName("running_shards")] List<int> RunningShards,
    [property: JsonPropertyName("max_shards")] int? MaxShards,
    [property: JsonPropertyName("ms_since_heartbeat")] long MillisSinceHeartbeat,
    [property: JsonPropertyName("metrics")] WorkerMetrics? Metrics
);

/// <summary>
/// Overall cluster state, from GET /cluster on the coordinator.
/// </summary>
[method: JsonConstructor]
internal sealed record ClusterState(
    [property: JsonPropertyName("total_shards")] int TotalShards,
    [property: JsonPropertyName("healthy_shards")] int HealthyShards,
    [property: JsonPropertyName("total_guilds")] int TotalGuilds,
    [property: JsonPropertyName("nodes")] List<PeerNodeState> Nodes,
    [property: JsonPropertyName("coordinator_id")] string CoordinatorId,
    [property: JsonPropertyName("term")] long Term,
    [property: JsonPropertyName("timestamp")] long Timestamp
);

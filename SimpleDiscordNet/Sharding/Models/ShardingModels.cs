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
/// the worker is running, so the coordinator doesn't start a shard somewhere else while it still runs here.
/// <see cref="Instance"/> is random for each worker process and <see cref="Sequence"/> goes up by one with every
/// heartbeat or unregister it sends. Both are required: the coordinator applies a heartbeat only when it is newer than
/// the last one it applied from that instance, so a heartbeat held back on the way and delivered later can't replace
/// newer state.
/// <see cref="StartedAt"/> is when the worker process started (Unix milliseconds, its own clock; required). It orders two
/// processes with the same worker ID: the one that started later is the newer, so a message of an older process that the
/// coordinator never heard from, held back on the way until after the live process's, can't replace it.
/// <see cref="Echo"/> is the <see cref="HeartbeatReply.Token"/> of the latest reply the worker received, or null before
/// any. The coordinator counts the worker as heard from at the time it issued that token, on its own clock, so a
/// heartbeat held back on the way can't make the worker look heard from more recently than it was.
/// <see cref="EchoCoordinator"/> and <see cref="EchoTerm"/> are the <see cref="HeartbeatReply.CoordinatorId"/> and
/// <see cref="HeartbeatReply.Term"/> of that reply, so a coordinator can tell a worker that comes from another
/// coordinator (it then waits the startup time again before handing out shards nobody reported running).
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
    [property: JsonPropertyName("metrics")] WorkerMetrics Metrics,
    [property: JsonPropertyName("instance")] string? Instance = null,
    [property: JsonPropertyName("sequence")] long Sequence = 0,
    [property: JsonPropertyName("echo")] long? Echo = null,
    [property: JsonPropertyName("echo_coordinator")] string? EchoCoordinator = null,
    [property: JsonPropertyName("echo_term")] long? EchoTerm = null,
    [property: JsonPropertyName("started_at")] long StartedAt = 0
);

/// <summary>
/// The coordinator's answer to a heartbeat.
/// When <see cref="LeaseGranted"/> is true the worker may keep running shards for another lease period,
/// and should run exactly <see cref="Shards"/>. When it is false nothing is renewed: the coordinator
/// can't currently reach more than half of the cluster.
/// <see cref="MovedTo"/> is set when this coordinator handed over to another one.
/// <see cref="NextHeartbeatMs"/> is set when a shard of this worker waits only for the login spacing, or when the
/// coordinator doesn't count the worker toward its majority until it echoes <see cref="Token"/>: the worker then
/// sends its next heartbeat after that many milliseconds, if that is sooner than its usual interval.
/// <see cref="MinimumClusterSize"/> is the coordinator's minimum cluster size (0 for none); a worker that takes over
/// counts its votes, and its temporary coordinator the majority, against it.
/// <see cref="GlobalShare"/> is the part (0 to 1) of Discord's per-bot global REST limit this worker may use, set on a
/// granted reply.
/// <see cref="Token"/> is a number the coordinator made for this reply and remembers with the time it made it; the worker
/// sends it back as <see cref="WorkerHeartbeat.Echo"/> in its next heartbeat. Set on every reply to an applied heartbeat,
/// granted or not.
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
    [property: JsonPropertyName("moved_to")] string? MovedTo,
    [property: JsonPropertyName("next_heartbeat_ms")] int? NextHeartbeatMs = null,
    [property: JsonPropertyName("minimum_cluster_size")] int MinimumClusterSize = 0,
    [property: JsonPropertyName("global_share")] double? GlobalShare = null,
    [property: JsonPropertyName("token")] long? Token = null
);

/// <summary>
/// A worker's ask for permission to send a fresh login (IDENTIFY) for one of its shards. <see cref="Instance"/> is the
/// worker process's instance (as in <see cref="WorkerHeartbeat"/>); <see cref="TotalShards"/> and
/// <see cref="MaxConcurrency"/> are the values the worker runs the shard with, and must match the coordinator's.
/// </summary>
[method: JsonConstructor]
internal sealed record IdentifyPermitRequest(
    [property: JsonPropertyName("process_id")] string ProcessId,
    [property: JsonPropertyName("instance")] string? Instance,
    [property: JsonPropertyName("shard")] int Shard,
    [property: JsonPropertyName("total_shards")] int TotalShards,
    [property: JsonPropertyName("max_concurrency")] int MaxConcurrency
);

/// <summary>
/// The coordinator's answer to an <see cref="IdentifyPermitRequest"/>: <see cref="Granted"/>, which reserves the shard's
/// bucket until the worker reports the login sent, or not granted, and <see cref="WaitMs"/> is how long to wait before
/// asking again.
/// </summary>
[method: JsonConstructor]
internal sealed record IdentifyPermitReply(
    [property: JsonPropertyName("granted")] bool Granted,
    [property: JsonPropertyName("wait_ms")] int WaitMs = 0
);

/// <summary>
/// A worker's report that the login of a shard it had a permit for was written to the gateway just now. The
/// coordinator spaces the bucket's next permit from the time it receives this.
/// </summary>
[method: JsonConstructor]
internal sealed record IdentifySentRequest(
    [property: JsonPropertyName("process_id")] string ProcessId,
    [property: JsonPropertyName("instance")] string? Instance,
    [property: JsonPropertyName("shard")] int Shard
);

/// <summary>
/// Sent by a worker that is shutting down, so its shards move at once. <see cref="Instance"/> and
/// <see cref="Sequence"/> are the same as in <see cref="WorkerHeartbeat"/> and required: the coordinator removes the
/// worker only when the request comes from the instance it last heard from and is newer than its last heartbeat.
/// </summary>
[method: JsonConstructor]
internal sealed record UnregisterRequest(
    [property: JsonPropertyName("process_id")] string ProcessId,
    [property: JsonPropertyName("instance")] string? Instance = null,
    [property: JsonPropertyName("sequence")] long Sequence = 0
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
/// State of a worker as the coordinator sees it. <see cref="GrantedShards"/> are the shards its latest reply let it
/// run, while <see cref="ClusterTimings.DropAfter"/> hasn't passed since that reply: it may have started them before any
/// heartbeat listed them as running, and stops them only some time after its lease ends.
/// <see cref="Instance"/>, <see cref="Sequence"/> and <see cref="StartedAt"/> are those of the last heartbeat applied, so
/// the coordinator that receives this state in a handoff can tell whether it is newer than what it heard itself and keeps
/// ordering later heartbeats against the process's start time (0 when unknown).
/// <see cref="Replaced"/> lists earlier processes with this worker's ID that a newer one replaced and that may still run
/// shards (null or empty for none), so the coordinator that receives this state in a handoff keeps holding those shards
/// for them until their lease has ended or they unregister.
/// </summary>
[method: JsonConstructor]
internal sealed record PeerNodeState(
    [property: JsonPropertyName("process_id")] string ProcessId,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("shards")] List<int> Shards,
    [property: JsonPropertyName("running_shards")] List<int> RunningShards,
    [property: JsonPropertyName("max_shards")] int? MaxShards,
    [property: JsonPropertyName("ms_since_heartbeat")] long MillisSinceHeartbeat,
    [property: JsonPropertyName("metrics")] WorkerMetrics? Metrics,
    [property: JsonPropertyName("granted_shards")] List<int>? GrantedShards = null,
    [property: JsonPropertyName("instance")] string? Instance = null,
    [property: JsonPropertyName("sequence")] long Sequence = 0,
    [property: JsonPropertyName("replaced")] List<ReplacedProcessState>? Replaced = null,
    [property: JsonPropertyName("started_at")] long StartedAt = 0
);

/// <summary>
/// An earlier process with a worker's ID, replaced by a newer one, as a handoff carries it: the shards it may still run,
/// held for it for <see cref="MillisLeft"/> more milliseconds from when the state was made (measured on the sender's
/// clock; the receiver holds them at most a lease), or until its unregister arrives. <see cref="Instance"/> is null for
/// entries merged together, which no unregister ends. <see cref="Sequence"/> is that of its last message applied: only
/// an unregister newer than it ends the hold. <see cref="ProcessId"/> is the worker ID, set only in
/// <see cref="CoordinatorHandoffData.Held"/> (inside a <see cref="PeerNodeState"/> the peer's ID applies).
/// </summary>
[method: JsonConstructor]
internal sealed record ReplacedProcessState(
    [property: JsonPropertyName("instance")] string? Instance,
    [property: JsonPropertyName("sequence")] long Sequence,
    [property: JsonPropertyName("shards")] List<int> Shards,
    [property: JsonPropertyName("ms_left")] long MillisLeft,
    [property: JsonPropertyName("process_id")] string? ProcessId = null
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

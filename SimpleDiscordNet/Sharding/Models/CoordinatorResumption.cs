using System.Text.Json.Serialization;

namespace SimpleDiscordNet.Sharding.Models;

/// <summary>
/// Sent by a temporary coordinator to the original coordinator once it is reachable again, so the
/// original takes back control with the whole cluster's state: members, assignments and running shards.
/// <see cref="FromInstance"/> is random for each temporary coordinator and <see cref="Sequence"/> goes up with every
/// handoff it sends; both are required, and the original refuses a handoff that isn't newer than one it already took
/// from that instance. Each peer's state carries the instance and sequence of its last heartbeat, so a handoff held
/// back on the way can't replace what the original heard from that worker since.
/// <see cref="Held"/> lists shards still held for earlier processes of workers that are no longer in
/// <see cref="Peers"/> (the worker that replaced them unregistered or was removed), each with its
/// <see cref="ReplacedProcessState.ProcessId"/>; null or empty for none.
/// </summary>
[method: JsonConstructor]
internal sealed record CoordinatorHandoffData(
    [property: JsonPropertyName("term")] long Term,
    [property: JsonPropertyName("from_coordinator_id")] string FromCoordinatorId,
    [property: JsonPropertyName("total_shards")] int TotalShards,
    [property: JsonPropertyName("max_concurrency")] int MaxConcurrency,
    [property: JsonPropertyName("members")] List<SuccessionEntry> Members,
    [property: JsonPropertyName("peers")] List<PeerNodeState> Peers,
    [property: JsonPropertyName("from_instance")] string? FromInstance = null,
    [property: JsonPropertyName("sequence")] long Sequence = 0,
    [property: JsonPropertyName("held")] List<ReplacedProcessState>? Held = null
);

/// <summary>
/// The original coordinator's answer to a handoff: the term it now runs with.
/// </summary>
[method: JsonConstructor]
internal sealed record CoordinatorHandoffReply(
    [property: JsonPropertyName("accepted")] bool Accepted,
    [property: JsonPropertyName("term")] long Term
);

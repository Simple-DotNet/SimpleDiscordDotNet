using System.Text.Json.Serialization;

namespace SimpleDiscordNet.Sharding.Models;

/// <summary>
/// Sent by a temporary coordinator to the original coordinator once it is reachable again, so the
/// original takes back control with the whole cluster's state: members, assignments and running shards.
/// </summary>
[method: JsonConstructor]
internal sealed record CoordinatorHandoffData(
    [property: JsonPropertyName("term")] long Term,
    [property: JsonPropertyName("from_coordinator_id")] string FromCoordinatorId,
    [property: JsonPropertyName("total_shards")] int TotalShards,
    [property: JsonPropertyName("max_concurrency")] int MaxConcurrency,
    [property: JsonPropertyName("members")] List<SuccessionEntry> Members,
    [property: JsonPropertyName("peers")] List<PeerNodeState> Peers
);

/// <summary>
/// The original coordinator's answer to a handoff: the term it now runs with.
/// </summary>
[method: JsonConstructor]
internal sealed record CoordinatorHandoffReply(
    [property: JsonPropertyName("accepted")] bool Accepted,
    [property: JsonPropertyName("term")] long Term
);

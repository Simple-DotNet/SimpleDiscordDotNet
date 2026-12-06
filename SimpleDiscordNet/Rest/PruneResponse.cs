namespace SimpleDiscordNet.Rest;

/// <summary>
/// The reply to Get Guild Prune Count and Begin Guild Prune: an object with one "pruned" key. It is null when the prune was
/// started without counting (Discord's compute_prune_count option), so a missing or null value is a valid answer.
/// </summary>
internal sealed class PruneResponse
{
    public int? pruned { get; init; }
}

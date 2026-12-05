namespace SimpleDiscordNet.Entities;

/// <summary>
/// What a bulk delete did. Discord can't bulk delete messages older than 2 weeks, so those are
/// listed here instead of deleted. Delete them one at a time with DeleteMessageAsync if needed.
/// </summary>
public sealed record BulkDeleteResult
{
    /// <summary>Messages that were deleted.</summary>
    public IReadOnlyList<ulong> Deleted { get; init; } = [];

    /// <summary>Messages older than 2 weeks, which were not deleted.</summary>
    public IReadOnlyList<ulong> TooOld { get; init; } = [];
}

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// The cluster-wide permit for a fresh login (IDENTIFY) of a shard. A distributed worker gives its
/// <see cref="ShardManager"/> one, so the gateway's login gate asks the coordinator after the worker's own spacing.
/// </summary>
internal interface IIdentifyPermit
{
    /// <summary>
    /// Returns when the shard may log in. Goes ahead on this worker's own spacing alone when no coordinator answers.
    /// Throws <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled or the worker stops.
    /// </summary>
    Task WaitAsync(int shardId, CancellationToken ct);

    /// <summary>Tells the coordinator the shard's login was written just now. Doesn't wait; a failure is only logged.</summary>
    void ReportSent(int shardId);
}

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// The timings that keep a shard from ever running on two workers at once.
///
/// A worker holds a lease on its shards. Each heartbeat the coordinator accepts renews it. A worker
/// that goes <see cref="Lease"/> without an accepted heartbeat stops all its shards by itself.
/// The coordinator gives a silent worker's shards to someone else only after <see cref="DropAfter"/>,
/// which is longer than the lease, so by then the silent worker has stopped them, even if it is still
/// alive and only cut off. Both durations are measured on each machine's own monotonic clock.
///
/// A coordinator only renews leases while it has heard from more than half of the cluster's members
/// within <see cref="QuorumWindow"/>, so two coordinators on either side of a network split can't both do
/// so for long. It only removes silent members while it has that majority.
///
/// A new coordinator (a restart, a worker taking over, or the original taking back the cluster) knows
/// nothing about shards running on workers it hasn't heard from yet. It waits <see cref="StartupGrace"/>
/// before handing out a shard no worker has reported running. That is longer than the quorum window plus
/// the lease, so any lease an older coordinator could still have granted has ended by then.
/// </summary>
internal sealed record ClusterTimings
{
    public static ClusterTimings Default { get; } = new();

    /// <summary>How often a worker sends a heartbeat.</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long one call between nodes may take.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>A worker starts looking for another coordinator after this long without an accepted heartbeat.</summary>
    public TimeSpan SearchAfter { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How often a worker that is looking for a coordinator tries again.</summary>
    public TimeSpan SearchInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>A member counts as heard from for this long after its last heartbeat, when counting the majority.</summary>
    public TimeSpan QuorumWindow { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>A worker stops all its shards after this long without an accepted heartbeat.</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The coordinator removes a worker, and frees its shards, after this long without a heartbeat.</summary>
    public TimeSpan DropAfter { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>A new coordinator waits this long before handing out shards no worker reported running.</summary>
    public TimeSpan StartupGrace { get; init; } = TimeSpan.FromSeconds(50);

    /// <summary>How often a temporary coordinator checks whether the original coordinator is back.</summary>
    public TimeSpan OriginalProbeInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How often the load balancer runs.</summary>
    public TimeSpan BalanceInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The load balancer moves at most one shard off a worker per this period.</summary>
    public TimeSpan BalanceCooldown { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>A coordinator that handed over keeps pointing workers to its successor for this long.</summary>
    public TimeSpan StepDownLinger { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Throws if the timings could let a shard run twice.
    /// </summary>
    public void Validate()
    {
        if (SearchAfter >= Lease)
            throw new ArgumentException("SearchAfter must be shorter than Lease, so a new coordinator can be found before shards stop.");
        if (DropAfter <= Lease)
            throw new ArgumentException("DropAfter must be longer than Lease, so a silent worker has stopped its shards before they move.");
        if (StartupGrace <= QuorumWindow + Lease + RequestTimeout)
            throw new ArgumentException("StartupGrace must be longer than QuorumWindow + Lease + RequestTimeout, so leases an older coordinator granted have ended.");
        if (QuorumWindow <= HeartbeatInterval * 2)
            throw new ArgumentException("QuorumWindow must be longer than two heartbeats, so one late heartbeat doesn't lose the majority.");
        if (QuorumWindow > Lease)
            throw new ArgumentException("QuorumWindow must not be longer than Lease.");
        if (HeartbeatInterval >= SearchAfter)
            throw new ArgumentException("HeartbeatInterval must be shorter than SearchAfter.");
    }
}

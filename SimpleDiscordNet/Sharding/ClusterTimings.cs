namespace SimpleDiscordNet.Sharding;

/// <summary>
/// The timings that keep a shard from running on two workers at once. This holds while the machines' monotonic
/// clocks run at about the same rate, no process is paused for longer than the gaps between these durations, and
/// the minimum cluster size (<see cref="CoordinatorSetup.MinimumClusterSize"/>) is set when an original coordinator
/// may restart where it can't reach most of the members. It is a guard made of time limits, not a proof.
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
/// "Heard from" is measured on the coordinator's own clock: each reply carries a token, the worker echoes the latest one
/// in its next heartbeat, and the coordinator counts the worker as heard from at the time it issued that token. A
/// heartbeat held back on the way (a signed message stays fresh for <see cref="ClusterAuth.MaxClockDifference"/>)
/// echoes an old token, so it can't stretch the majority past the quorum window, and a worker whose first heartbeat
/// has just arrived counts only once it echoes a token. Because the echoed token was issued about one heartbeat before
/// the heartbeat that echoes it, a member that sends every heartbeat on time is counted with an age of up to two
/// heartbeat intervals plus the reply time. <see cref="Validate"/> requires <see cref="QuorumWindow"/> to be longer than
/// two intervals; leave room for the reply time as well, as the defaults do (15 s against two 5 s intervals). A member
/// that misses that briefly isn't counted for a moment; nothing stops, as leases are longer.
/// A worker is removed <see cref="DropAfter"/> after the later of that time and its last grant, because a grant renews
/// its lease even when the heartbeat it answered echoed an older token.
/// When a new process uses a running worker's ID (a restart), the shards the old process ran or was let run are held
/// for it for <see cref="DropAfter"/> after its last grant or heartbeat, the same margin as for a silent worker: the old
/// process stops them about a lease after it sent its last granted heartbeat, plus one check of its lease guard and the
/// time stopping takes, and DropAfter is longer than that. The shards a worker was granted in its latest reply and has
/// not reported yet are held for the same time, counted from that reply, for the same reason: a worker cut off right
/// after a grant stops them only after its lease ends, at its next lease-guard check, and stopping takes time.
///
/// A new coordinator (a restart, a worker taking over, or the original taking back the cluster) knows
/// nothing about shards running on workers it hasn't heard from yet. It waits <see cref="StartupGrace"/>
/// before handing out a shard no worker has reported running. That is longer than the quorum window plus
/// the lease and one call's time, so any lease an older coordinator could still have granted has ended by then.
/// A running coordinator waits again in the same way, granting each worker only the shards it reports running until the
/// wait ends, when it may have missed such leases: it has a majority after going without one for at
/// least <see cref="QuorumWindow"/> (counted from its start until its first majority), or a worker arrives whose last reply came from another coordinator.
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

    /// <summary>
    /// A member counts as heard from for this long after the coordinator issued the token its latest heartbeat echoed,
    /// when counting the majority.
    /// </summary>
    public TimeSpan QuorumWindow { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>A worker stops all its shards after this long without an accepted heartbeat.</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The coordinator removes a worker, and frees its shards, after this long without hearing from it (the later of the
    /// issue time of the token it last echoed and its last grant). A replaced worker process's shards are held for this
    /// long after its last grant or heartbeat.
    /// </summary>
    public TimeSpan DropAfter { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>A new coordinator waits this long before handing out shards no worker reported running.</summary>
    public TimeSpan StartupGrace { get; init; } = TimeSpan.FromSeconds(50);

    /// <summary>How often a temporary coordinator checks whether the original coordinator is back.</summary>
    public TimeSpan OriginalProbeInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How often the load balancer runs.</summary>
    public TimeSpan BalanceInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The load balancer moves at most one shard off a worker per this period, and doesn't move a shard it moved again within it.</summary>
    public TimeSpan BalanceCooldown { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>A coordinator that handed over keeps pointing workers to its successor for this long.</summary>
    public TimeSpan StepDownLinger { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The coordinator lets at most one shard per max_concurrency bucket start (and log in to Discord) per this period,
    /// across every worker. Discord allows one login per bucket every 5 seconds for the whole bot; the extra half second
    /// covers the time a reply takes to reach the worker. Each worker also spaces out its own logins. The same spacing
    /// applies to the logins themselves: a worker asks the coordinator for a permit before each fresh login of a shard,
    /// and the coordinator gives one only <see cref="IdentifySpacing"/> after the previous permit or reported login
    /// of that bucket, anywhere in the cluster.
    /// </summary>
    public TimeSpan IdentifySpacing { get; init; } = TimeSpan.FromSeconds(5.5);

    /// <summary>
    /// How long the coordinator keeps a max_concurrency bucket reserved for a worker it gave a login permit
    /// (see <see cref="ShardCoordinator"/>) while it waits for the worker to report the login sent. A worker that died
    /// holding a permit then doesn't block the bucket for good: the hold ends after this, or when the worker is
    /// removed or replaced. The default is the call time (<see cref="RequestTimeout"/>, 4 s) plus the 30 s a gateway
    /// connection may wait for HELLO before it is dropped; the login is sent right after HELLO. The bucket is still
    /// spaced <see cref="IdentifySpacing"/> from the permit whatever this is. Zero keeps no hold.
    /// </summary>
    public TimeSpan IdentifyHold { get; init; } = TimeSpan.FromSeconds(34);

    /// <summary>
    /// Throws if the timings could let a shard run twice.
    /// </summary>
    public void Validate()
    {
        if (SearchAfter >= Lease)
            throw new ArgumentException("SearchAfter must be shorter than Lease, so a new coordinator can be found before shards stop.");
        if (DropAfter <= Lease + LeaseGuardInterval(Lease))
            throw new ArgumentException("DropAfter must be longer than Lease plus one check of a worker's lease guard (Lease / 30, 10 ms to 1 s), so a silent or replaced worker has stopped its shards before they move.");
        if (StartupGrace <= QuorumWindow + Lease + RequestTimeout)
            throw new ArgumentException("StartupGrace must be longer than QuorumWindow + Lease + RequestTimeout, so leases an older coordinator granted have ended.");
        if (QuorumWindow <= HeartbeatInterval * 2)
            throw new ArgumentException("QuorumWindow must be longer than two heartbeats: a member is counted from the token its heartbeat echoes, issued about one heartbeat earlier, so it must stay counted until its next heartbeat.");
        if (QuorumWindow > Lease)
            throw new ArgumentException("QuorumWindow must not be longer than Lease.");
        if (HeartbeatInterval >= SearchAfter)
            throw new ArgumentException("HeartbeatInterval must be shorter than SearchAfter.");
        if (IdentifySpacing < TimeSpan.Zero)
            throw new ArgumentException("IdentifySpacing must not be negative.");
        if (IdentifyHold < TimeSpan.Zero)
            throw new ArgumentException("IdentifyHold must not be negative.");
    }

    /// <summary>
    /// How often a worker checks whether its lease has run out: a thirtieth of the lease, between 10 ms and 1 s. A worker
    /// stops its shards at most this long after its lease ended (plus the time stopping takes).
    /// </summary>
    internal static TimeSpan LeaseGuardInterval(TimeSpan lease)
        => TimeSpan.FromTicks(Math.Clamp(lease.Ticks / 30, TimeSpan.TicksPerMillisecond * 10, TimeSpan.TicksPerSecond));
}

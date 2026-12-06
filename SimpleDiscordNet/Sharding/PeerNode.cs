using System.Diagnostics;
using SimpleDiscordNet.Sharding.Models;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// A worker as the coordinator sees it: the shards assigned to it, the shards it last reported
/// running, the shards the coordinator last let it run, its metrics and when it was last heard from.
///
/// When it was last heard from is measured on the coordinator's own clock: each reply carries a token
/// (<see cref="IssueToken"/>), and a heartbeat counts the worker as heard from at the time the token it echoes was
/// issued (<see cref="RecordEcho"/>), never at the time the heartbeat arrived. A heartbeat held back on the way echoes an
/// old token, so it can't make the worker look heard from more recently than it was.
/// Token, echo and instance members are used under the coordinator's lock.
/// Example: var peer = new PeerNode("worker-1", "http://192.168.1.10:8080");
/// </summary>
internal sealed class PeerNode
{
    private long _lastReport; // Stopwatch timestamp of the last heartbeat applied, when it arrived
    private long _heardAt; // Stopwatch timestamp at which the newest token this process echoed was issued; 0 before any
    private long _firstHeard; // when this process was first heard from or adopted, so a new one isn't dropped at once
    private readonly Queue<(long Token, long IssuedAt)> _tokens = new(); // tokens issued to this process, newest last
    private readonly List<Replaced> _replaced = []; // earlier processes with this ID that may still run shards
    private volatile int[] _runningShards = [];
    private volatile int[] _grantedShards = [];
    private long _grantedAt; // Stopwatch timestamp of the reply that granted them; 0 before any
    private volatile WorkerMetrics? _latestMetrics;
    private volatile string _url;
    private long _lastMovedAway;
    private volatile int _reportedTotalShards;

    /// <summary>Tokens remembered per worker. A worker echoes the latest it received, so a few are plenty.</summary>
    internal const int MaxTokens = 16;

    /// <summary>Earlier processes remembered per worker; past this the oldest two are merged.</summary>
    private const int MaxReplaced = 8;

    /// <summary>
    /// An earlier process with this worker's ID, replaced by a newer one: the shards it may still run, and when its lease
    /// has surely ended (a Stopwatch timestamp). <see cref="Instance"/> is null for merged entries, which no unregister ends.
    /// </summary>
    private sealed record Replaced(string? Instance, long Sequence, int[] Shards, long Until);

    /// <summary>Guards <see cref="AssignedShards"/>.</summary>
    internal readonly object ShardsLock = new();

    public string ProcessId { get; }
    public string Url { get => _url; set => _url = value; }

    /// <summary>The shards the coordinator wants this worker to run. Lock <see cref="ShardsLock"/> to use it.</summary>
    public List<int> AssignedShards { get; } = [];

    public int? MaxShards { get; set; }

    /// <summary>The shard count the worker last reported running with. 0 before it runs any.</summary>
    public int ReportedTotalShards => _reportedTotalShards;

    /// <summary>
    /// The worker process (its random instance) whose last message was applied, or null before any. Set and read under
    /// the coordinator's lock.
    /// </summary>
    public string? Instance { get; private set; }

    /// <summary>The sequence number of the last message applied from <see cref="Instance"/>.</summary>
    public long Sequence { get; private set; }

    /// <summary>
    /// When <see cref="Instance"/> started (Unix milliseconds, from its own heartbeats), or 0 when not known. A process
    /// with this worker's ID that started later is the newer one.
    /// </summary>
    public long Started { get; private set; }

    /// <summary>Records the instance, sequence and start time of a message just applied.</summary>
    public void RecordSequence(string instance, long sequence, long started = 0)
    {
        Instance = instance;
        Sequence = sequence;
        Started = started;
    }

    public PeerNode(string processId, string url)
    {
        ProcessId = processId;
        _url = url;
        _lastReport = Stopwatch.GetTimestamp();
        _firstHeard = _lastReport;
    }

    /// <summary>
    /// Records a heartbeat: what the worker is running and its metrics. It doesn't count the worker as heard from; only
    /// the token it echoes does (<see cref="RecordEcho"/>).
    /// </summary>
    public void RecordHeartbeat(int[] runningShards, int totalShards, WorkerMetrics? metrics)
    {
        _runningShards = runningShards;
        _reportedTotalShards = totalShards;
        _latestMetrics = Clean(metrics);
        Interlocked.Exchange(ref _lastReport, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Makes a token for a reply to this worker and remembers when it was made. The worker sends it back in its next
    /// heartbeat. Only the latest <see cref="MaxTokens"/> are remembered.
    /// </summary>
    public long IssueToken()
    {
        long token = Random.Shared.NextInt64(1, long.MaxValue);
        if (_tokens.Count >= MaxTokens) _tokens.Dequeue();
        _tokens.Enqueue((token, Stopwatch.GetTimestamp()));
        return token;
    }

    /// <summary>
    /// Counts the worker as heard from at the time the echoed token was issued, if this coordinator issued it to this
    /// process and it is newer than the one counted so far. An unknown, missing or older token changes nothing.
    /// </summary>
    public void RecordEcho(long? token)
    {
        if (token is not { } echoed) return;
        foreach ((long issued, long at) in _tokens)
        {
            if (issued != echoed) continue;
            if (at > _heardAt) _heardAt = at;
            return;
        }
    }

    /// <summary>
    /// True when the worker echoed a token issued within <paramref name="window"/>: the test for counting it toward the
    /// majority. A worker that hasn't echoed one yet (its first heartbeat) isn't counted.
    /// </summary>
    public bool HeardWithin(TimeSpan window) => _heardAt != 0 && Stopwatch.GetElapsedTime(_heardAt) < window;

    /// <summary>
    /// True when this process was first heard from within <paramref name="window"/> and hasn't echoed a token since: its
    /// echo is due, and the majority may depend on it.
    /// </summary>
    public bool AwaitingFirstEcho(TimeSpan window) => _heardAt < _firstHeard && Stopwatch.GetElapsedTime(_firstHeard) < window;

    /// <summary>
    /// Records that a new process now uses this worker's ID. The previous process's running shards and the shards its
    /// latest reply let it run are held for it until <paramref name="hold"/> has passed since its last grant or its last
    /// report, whichever is later, or until its unregister arrives (<see cref="ReleaseReplaced"/>). The
    /// coordinator passes <see cref="ClusterTimings.DropAfter"/>: the old process stops its shards about a lease after it
    /// sent its last granted heartbeat, plus up to one check of its lease guard and the time stopping takes, and the
    /// margin between the lease and DropAfter covers that, as it does for a silent worker.
    /// The new process starts unheard from, with no grant.
    /// </summary>
    public void ReplaceInstance(TimeSpan hold)
    {
        if (Instance is { } previous) AddReplaced(new Replaced(previous, Sequence, CurrentShards(), HoldEnd(hold)));
        _tokens.Clear();
        _heardAt = 0;
        _firstHeard = Stopwatch.GetTimestamp();
        _grantedShards = [];
        Interlocked.Exchange(ref _grantedAt, 0);
        _runningShards = [];
    }

    /// <summary>
    /// Takes over what <paramref name="previous"/> (the same worker ID) still holds for processes it replaced, and, when
    /// it was another process than this one, its own shards for <paramref name="hold"/> after its last grant or report
    /// (see <see cref="ReplaceInstance"/>). Used when a handoff replaces a worker's state.
    /// </summary>
    public void InheritReplaced(PeerNode previous, TimeSpan hold)
    {
        foreach (Replaced old in previous._replaced) AddReplaced(old);
        if (previous.Instance is { } instance && Instance is not null && instance != Instance)
            AddReplaced(new Replaced(instance, previous.Sequence, previous.CurrentShards(), previous.HoldEnd(hold)));
    }

    /// <summary>
    /// Shards earlier processes with this ID may still run: held until their hold has ended or they unregistered.
    /// </summary>
    public int[] HeldByReplaced()
    {
        if (_replaced.Count == 0) return [];
        long now = Stopwatch.GetTimestamp();
        _replaced.RemoveAll(r => now >= r.Until);
        return _replaced.SelectMany(r => r.Shards).Distinct().ToArray();
    }

    /// <summary>
    /// The holds still running for earlier processes with this ID, as handoff entries with the time each has left. Used
    /// when this peer leaves the coordinator's list (it unregistered or was removed), so the coordinator keeps holding
    /// those shards: the earlier processes may still run them whatever this one did.
    /// </summary>
    public List<ReplacedProcessState> TakeReplaced() => ReplacedStates() ?? [];

    /// <summary>
    /// An earlier process with this ID unregistered: it stopped its shards first, so they are no longer held for it.
    /// True when <paramref name="instance"/> is such a process and the unregister is newer than its last heartbeat.
    /// </summary>
    public bool ReleaseReplaced(string instance, long sequence)
        => _replaced.RemoveAll(r => r.Instance == instance && sequence > r.Sequence) > 0;

    /// <summary>
    /// Holds the shards of earlier processes a handoff says this ID replaced (<see cref="PeerNodeState.Replaced"/>), for
    /// the time each hold had left there and never more than <paramref name="hold"/> from now (the coordinator passes
    /// <see cref="ClusterTimings.DropAfter"/>, the longest hold it sets itself, see <see cref="ReplaceInstance"/>). An
    /// entry for the process this peer now is is skipped, so it isn't held off its own shards; an instance that isn't
    /// valid is kept as a merged entry, which no unregister ends. Shard IDs outside 0 to <paramref name="totalShards"/> - 1
    /// are left out.
    /// </summary>
    public void AdoptReplaced(List<ReplacedProcessState>? replaced, TimeSpan hold, int totalShards)
    {
        if (replaced is null) return;
        long now = Stopwatch.GetTimestamp();
        foreach (ReplacedProcessState old in replaced)
        {
            if (old?.Shards is not { Count: > 0 } || old.MillisLeft <= 0) continue;
            int[] shards = InRange(old.Shards, totalShards);
            if (shards.Length == 0) continue;
            string? instance = ClusterId.IsValidInstance(old.Instance) ? old.Instance : null;
            if (instance is not null && instance == Instance) continue;
            double seconds = Math.Min(old.MillisLeft / 1000.0, hold.TotalSeconds);
            AddReplaced(new Replaced(instance, old.Sequence, shards, now + (long)(seconds * Stopwatch.Frequency)));
        }
    }

    /// <summary>The distinct shard IDs from 0 to <paramref name="totalShards"/> - 1 in <paramref name="shards"/>.</summary>
    internal static int[] InRange(IEnumerable<int>? shards, int totalShards)
        => shards is null ? [] : shards.Where(s => s >= 0 && s < totalShards).Distinct().ToArray();

    /// <summary>The earlier processes still held for, with the time each hold has left, for <see cref="ToState"/>.</summary>
    private List<ReplacedProcessState>? ReplacedStates()
    {
        if (_replaced.Count == 0) return null;
        long now = Stopwatch.GetTimestamp();
        _replaced.RemoveAll(r => now >= r.Until);
        if (_replaced.Count == 0) return null;
        // Rounded up, so the receiver never holds them for less time than is left here
        return _replaced.Select(r => new ReplacedProcessState(r.Instance, r.Sequence, r.Shards.ToList(),
            (long)Math.Ceiling(Stopwatch.GetElapsedTime(now, r.Until).TotalMilliseconds))).ToList();
    }

    private int[] CurrentShards()
    {
        int[] running = _runningShards;
        return Interlocked.Read(ref _grantedAt) != 0 ? running.Union(_grantedShards).ToArray() : running;
    }

    /// <summary>
    /// When a hold of this process's shards ends: <paramref name="hold"/> after its last grant, or after its last heartbeat
    /// if later.
    /// </summary>
    private long HoldEnd(TimeSpan hold)
        => Math.Max(Interlocked.Read(ref _grantedAt), Interlocked.Read(ref _lastReport)) + (long)(hold.TotalSeconds * Stopwatch.Frequency);

    private void AddReplaced(Replaced entry)
    {
        if (entry.Shards.Length == 0) return;
        if (_replaced.Count >= MaxReplaced)
        {
            Replaced a = _replaced[0], b = _replaced[1];
            _replaced.RemoveRange(0, 2);
            _replaced.Insert(0, new Replaced(null, 0, a.Shards.Union(b.Shards).ToArray(), Math.Max(a.Until, b.Until)));
        }
        _replaced.Add(entry);
    }

    /// <summary>
    /// Metrics with a shard list and no empty entries, whatever the worker sent, so the load balancer can read them.
    /// </summary>
    private static WorkerMetrics? Clean(WorkerMetrics? metrics)
    {
        if (metrics is null) return null;
        List<ShardMetrics>? shards = metrics.Shards;
        if (shards is not null && !shards.Exists(static s => s is null)) return metrics;
        return metrics with { Shards = shards?.Where(static s => s is not null).ToList() ?? [] };
    }

    /// <summary>
    /// Records the shards a reply just let this worker run, with a renewed lease. Called once per granted reply.
    /// The worker may start them as soon as the reply arrives, before any heartbeat lists them as running.
    /// </summary>
    public void RecordGrant(int[] shards)
    {
        _grantedShards = shards;
        Interlocked.Exchange(ref _grantedAt, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// The shards this worker may still be running because of its latest granted reply: none once <paramref name="hold"/>
    /// has passed since that grant. The coordinator passes <see cref="ClusterTimings.DropAfter"/>, not the lease. The
    /// worker's lease starts when it sends its heartbeat, before the reply is made, so the lease ends before the lease
    /// time has passed since the grant, but the worker stops its shards only when its lease guard next checks (up to
    /// <see cref="ClusterTimings.LeaseGuardInterval"/> later) and stopping takes time, so a shard is held for the same
    /// margin as one a silent worker reported (see <see cref="ReplaceInstance"/>).
    /// </summary>
    public int[] GrantedWithin(TimeSpan hold)
    {
        long at = Interlocked.Read(ref _grantedAt);
        return at != 0 && Stopwatch.GetElapsedTime(at) < hold ? _grantedShards : [];
    }

    /// <summary>
    /// Time since the worker was last known to be in touch, on this machine's monotonic clock: since the issue time of the
    /// newest token it echoed, or its last grant, whichever is later (a grant renews its lease, and the heartbeat it
    /// answered may echo a token issued about a heartbeat earlier), and never more than since this process was first heard
    /// from. Used to drop silent workers (<see cref="ClusterTimings.DropAfter"/>) and to tell which are alive; the majority
    /// uses <see cref="HeardWithin"/>.
    /// </summary>
    public TimeSpan SinceHeartbeat
        => Stopwatch.GetElapsedTime(Math.Max(Math.Max(_heardAt, Interlocked.Read(ref _grantedAt)), _firstHeard));

    /// <summary>Time since this process was first heard from or adopted (a replaced process starts again), on this machine's monotonic clock.</summary>
    public TimeSpan SinceFirstHeard => Stopwatch.GetElapsedTime(_firstHeard);

    /// <summary>The shards the worker reported running in its last heartbeat.</summary>
    public int[] RunningShards => _runningShards;

    /// <summary>The latest metrics from this worker, or null if none received.</summary>
    public WorkerMetrics? LatestMetrics => _latestMetrics;

    /// <summary>Time since the load balancer last moved a shard off this worker. Null if it never did.</summary>
    public TimeSpan? SinceMovedAway
    {
        get
        {
            long at = Interlocked.Read(ref _lastMovedAway);
            return at == 0 ? null : Stopwatch.GetElapsedTime(at);
        }
    }

    public void RecordMovedAway() => Interlocked.Exchange(ref _lastMovedAway, Stopwatch.GetTimestamp());

    public int[] GetShardsSnapshot()
    {
        lock (ShardsLock)
        {
            return AssignedShards.ToArray();
        }
    }

    public int ShardCount
    {
        get
        {
            lock (ShardsLock)
            {
                return AssignedShards.Count;
            }
        }
    }

    /// <summary>
    /// Converts this peer to a PeerNodeState for serialization, with the shards granted within <paramref name="hold"/>
    /// (the coordinator passes <see cref="ClusterTimings.DropAfter"/>, as <see cref="GrantedWithin"/> is used there) and
    /// the earlier processes with this ID whose shards are still held (<see cref="PeerNodeState.Replaced"/>).
    /// Call with the coordinator's lock held.
    /// </summary>
    public PeerNodeState ToState(TimeSpan hold) => new(
        ProcessId: ProcessId,
        Url: Url,
        Shards: GetShardsSnapshot().ToList(),
        RunningShards: RunningShards.ToList(),
        MaxShards: MaxShards,
        MillisSinceHeartbeat: (long)SinceHeartbeat.TotalMilliseconds,
        Metrics: LatestMetrics,
        GrantedShards: GrantedWithin(hold).ToList(),
        Instance: Instance,
        Sequence: Sequence,
        Replaced: ReplacedStates(),
        StartedAt: Started);

    /// <summary>
    /// Creates a PeerNode from a serialized PeerNodeState. When it was last heard from is set to the state's age (as the
    /// coordinator that sent it measured it, on its own clock), and so is its grant: a grant is made in the reply to a
    /// heartbeat, so it is no newer than that heartbeat. The instance and sequence are kept, so later heartbeats are still
    /// ordered against the one the state came from. Tokens aren't carried over: the worker's next echo is of a token
    /// another coordinator issued, so it counts again once it echoes one of this coordinator's.
    /// The shards held for earlier processes with this ID stay held for the time they had left, at most
    /// <paramref name="hold"/> (see <see cref="AdoptReplaced"/>). Shard IDs outside 0 to <paramref name="totalShards"/> - 1
    /// (the receiving coordinator's shard count) are left out of every list: a worker told to run one would be closed by
    /// Discord for good.
    /// </summary>
    public static PeerNode FromState(PeerNodeState state, TimeSpan hold, int totalShards)
    {
        PeerNode peer = new(state.ProcessId, state.Url) { MaxShards = state.MaxShards };
        if (ClusterId.IsValidInstance(state.Instance)) peer.RecordSequence(state.Instance, state.Sequence, Math.Max(0, state.StartedAt));
        peer.AdoptReplaced(state.Replaced, hold, totalShards);
        peer._runningShards = InRange(state.RunningShards, totalShards);
        peer._latestMetrics = Clean(state.Metrics);
        long ageTicks = (long)(Math.Max(0, state.MillisSinceHeartbeat) / 1000.0 * Stopwatch.Frequency);
        peer._lastReport = Stopwatch.GetTimestamp() - ageTicks;
        peer._heardAt = peer._lastReport;
        peer._firstHeard = peer._lastReport;
        if (InRange(state.GrantedShards, totalShards) is { Length: > 0 } granted)
        {
            peer._grantedShards = granted;
            peer._grantedAt = peer._lastReport;
        }
        lock (peer.ShardsLock)
        {
            peer.AssignedShards.AddRange(InRange(state.Shards, totalShards));
        }
        return peer;
    }
}

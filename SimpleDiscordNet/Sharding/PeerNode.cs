using System.Diagnostics;
using SimpleDiscordNet.Sharding.Models;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// A worker as the coordinator sees it: the shards assigned to it, the shards it last reported
/// running, its metrics and when it was last heard from.
/// Example: var peer = new PeerNode("worker-1", "http://192.168.1.10:8080");
/// </summary>
internal sealed class PeerNode
{
    private long _lastHeartbeat;
    private volatile int[] _runningShards = [];
    private volatile WorkerMetrics? _latestMetrics;
    private volatile string _url;
    private long _lastMovedAway;
    private volatile int _reportedTotalShards;

    /// <summary>Guards <see cref="AssignedShards"/>.</summary>
    internal readonly object ShardsLock = new();

    public string ProcessId { get; }
    public string Url { get => _url; set => _url = value; }

    /// <summary>The shards the coordinator wants this worker to run. Lock <see cref="ShardsLock"/> to use it.</summary>
    public List<int> AssignedShards { get; } = [];

    public int? MaxShards { get; set; }

    /// <summary>The shard count the worker last reported running with. 0 before it runs any.</summary>
    public int ReportedTotalShards => _reportedTotalShards;

    public PeerNode(string processId, string url)
    {
        ProcessId = processId;
        _url = url;
        _lastHeartbeat = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Records a heartbeat: what the worker is running and its metrics.
    /// </summary>
    public void RecordHeartbeat(int[] runningShards, int totalShards, WorkerMetrics? metrics)
    {
        _runningShards = runningShards;
        _reportedTotalShards = totalShards;
        _latestMetrics = metrics;
        Interlocked.Exchange(ref _lastHeartbeat, Stopwatch.GetTimestamp());
    }

    /// <summary>Time since the last heartbeat, on this machine's monotonic clock.</summary>
    public TimeSpan SinceHeartbeat => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastHeartbeat));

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
    /// Converts this peer to a PeerNodeState for serialization.
    /// </summary>
    public PeerNodeState ToState() => new(
        ProcessId: ProcessId,
        Url: Url,
        Shards: GetShardsSnapshot().ToList(),
        RunningShards: RunningShards.ToList(),
        MaxShards: MaxShards,
        MillisSinceHeartbeat: (long)SinceHeartbeat.TotalMilliseconds,
        Metrics: LatestMetrics);

    /// <summary>
    /// Creates a PeerNode from a serialized PeerNodeState. Its last heartbeat is set to the state's age.
    /// </summary>
    public static PeerNode FromState(PeerNodeState state)
    {
        PeerNode peer = new(state.ProcessId, state.Url) { MaxShards = state.MaxShards };
        peer._runningShards = (state.RunningShards ?? []).ToArray();
        peer._latestMetrics = state.Metrics;
        long ageTicks = (long)(Math.Max(0, state.MillisSinceHeartbeat) / 1000.0 * Stopwatch.Frequency);
        peer._lastHeartbeat = Stopwatch.GetTimestamp() - ageTicks;
        lock (peer.ShardsLock)
        {
            peer.AssignedShards.AddRange(state.Shards ?? []);
        }
        return peer;
    }
}

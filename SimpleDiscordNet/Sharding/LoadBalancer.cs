using SimpleDiscordNet.Sharding.Models;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Finds shards to move off overloaded workers. A worker is overloaded when its CPU is above 80%, or
/// a shard's gateway latency is above 500 ms. It only suggests moves: the coordinator changes its
/// assignments, and a shard starts on its new worker only after the old one reports it stopped.
/// Example: var moves = LoadBalancer.FindMoves(workers, totalShards, cooldown);
/// </summary>
internal static class LoadBalancer
{
    private const double HighCpuThreshold = 0.80;
    private const double TargetCpuThreshold = 0.60;
    private const int HighLatencyThreshold = 500; // ms

    /// <summary>
    /// The most shards a worker may take on as a target: an even share, rounded up, plus one.
    /// Example: 32 shards on 2 workers gives 17.
    /// </summary>
    public static int MaxShardsPerWorker(int totalShards, int workers)
        => workers <= 1 ? int.MaxValue : (totalShards + workers - 1) / workers + 1;

    /// <summary>
    /// Suggests at most one move per overloaded worker. A worker a shard was moved off within
    /// <paramref name="cooldown"/> is left alone, so one busy worker isn't emptied in a few seconds, and a shard moved
    /// within <paramref name="cooldown"/> (<paramref name="movedWithin"/> says which) isn't moved again, so a slow shard
    /// doesn't bounce between workers it makes busy in turn.
    /// No target is given more shards than its free room (the even-share cap and the worker's own limit, <see cref="PeerNode.MaxShards"/>) in one pass.
    /// </summary>
    public static List<ShardMigrationRequest> FindMoves(IReadOnlyCollection<PeerNode> workers, int totalShards, TimeSpan cooldown,
        Func<int, TimeSpan, bool>? movedWithin = null)
    {
        List<ShardMigrationRequest> moves = [];
        if (workers.Count < 2) return moves;

        // One snapshot per worker, so the decision doesn't see lists change while other threads edit them
        var load = workers.Select(w => (Worker: w, Shards: w.GetShardsSnapshot(), Metrics: w.LatestMetrics)).ToList();
        int cap = MaxShardsPerWorker(totalShards, workers.Count);

        var overloaded = load.Where(l =>
            l.Metrics is not null
            && l.Shards.Length > 1
            && (l.Metrics.CpuUsage > HighCpuThreshold || l.Metrics.Shards.Any(s => s.GatewayLatency > HighLatencyThreshold))
            && (l.Worker.SinceMovedAway is not { } since || since >= cooldown)).ToList();
        if (overloaded.Count == 0) return moves;

        // Each target's free slots: the cap and the worker's own limit, less the shards it has now. Every planned
        // move takes one, so a target is never given more than it can run.
        var targets = load
            .Where(l => !overloaded.Contains(l))
            .Where(l => l.Metrics is not null && l.Metrics.CpuUsage < TargetCpuThreshold)
            .Select(l => (Load: l, Room: Math.Min(cap, l.Worker.MaxShards ?? int.MaxValue) - l.Shards.Length))
            .Where(t => t.Room > 0)
            .OrderBy(t => t.Load.Metrics!.CpuUsage)
            .ToList();
        if (targets.Count == 0) return moves;

        int targetIndex = 0;
        foreach (var source in overloaded)
        {
            int[] movable = source.Shards.Where(s => movedWithin is null || !movedWithin(s, cooldown)).ToArray();
            if (movable.Length == 0) continue;

            // The movable assigned shard with the worst measured latency; -1 means not measured yet
            int shardId = source.Metrics!.Shards
                .Where(s => s.GatewayLatency >= 0 && movable.Contains(s.Id))
                .OrderByDescending(s => s.GatewayLatency)
                .Select(s => (int?)s.Id)
                .FirstOrDefault() ?? movable[0];

            if (targets.Count == 0) break; // every target is full; the rest follow on the next pass
            int at = targetIndex++ % targets.Count;
            var target = targets[at];
            if (target.Room == 1) targets.RemoveAt(at);
            else targets[at] = (target.Load, target.Room - 1);
            moves.Add(new ShardMigrationRequest(
                ShardId: shardId,
                FromNode: source.Worker.ProcessId,
                ToNode: target.Load.Worker.ProcessId,
                Reason: $"Load balancing: {source.Worker.ProcessId} at {source.Metrics.CpuUsage:P0} CPU",
                Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }

        return moves;
    }

    /// <summary>
    /// Gets a load distribution summary for the given workers.
    /// Example: string summary = LoadBalancer.GetLoadSummary(workers);
    /// </summary>
    public static string GetLoadSummary(IEnumerable<PeerNode> workers)
    {
        List<string> lines = ["Load Distribution:"];
        foreach (PeerNode worker in workers.OrderBy(w => w.ProcessId))
        {
            WorkerMetrics? metrics = worker.LatestMetrics;
            int[] measured = metrics?.Shards.Where(s => s.GatewayLatency >= 0).Select(s => s.GatewayLatency).ToArray() ?? [];
            string latency = measured.Length == 0 ? "n/a" : $"{measured.Average():F0}ms";
            lines.Add($"  {worker.ProcessId}: {worker.ShardCount} shards, CPU: {metrics?.CpuUsage ?? 0:P0}, Avg Latency: {latency}");
        }

        return lines.Count == 1 ? "No workers" : string.Join(Environment.NewLine, lines);
    }
}

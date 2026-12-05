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
    /// <paramref name="cooldown"/> is left alone, so one busy worker isn't emptied in a few seconds.
    /// </summary>
    public static List<ShardMigrationRequest> FindMoves(IReadOnlyCollection<PeerNode> workers, int totalShards, TimeSpan cooldown)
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

        var targets = load
            .Where(l => !overloaded.Contains(l))
            .Where(l => l.Metrics is not null && l.Metrics.CpuUsage < TargetCpuThreshold)
            .Where(l => l.Shards.Length < cap && (l.Worker.MaxShards is not { } max || l.Shards.Length < max))
            .OrderBy(l => l.Metrics!.CpuUsage)
            .ToList();
        if (targets.Count == 0) return moves;

        int targetIndex = 0;
        foreach (var source in overloaded)
        {
            // The assigned shard with the worst measured latency; -1 means not measured yet
            int shardId = source.Metrics!.Shards
                .Where(s => s.GatewayLatency >= 0 && source.Shards.Contains(s.Id))
                .OrderByDescending(s => s.GatewayLatency)
                .Select(s => (int?)s.Id)
                .FirstOrDefault() ?? source.Shards[0];

            var target = targets[targetIndex++ % targets.Count];
            moves.Add(new ShardMigrationRequest(
                ShardId: shardId,
                FromNode: source.Worker.ProcessId,
                ToNode: target.Worker.ProcessId,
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

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Runs shards for a distributed worker. <see cref="ShardManager"/> is the real one; tests use a stand-in
/// that doesn't connect to Discord.
/// </summary>
internal interface IShardHost
{
    /// <summary>The shards running here, including ones still connecting.</summary>
    int[] GetShardIds();

    ShardInfo[] GetAllShardInfos();

    Task StartAsync(int shardId, int totalShards, CancellationToken ct);

    Task StopShardAsync(int shardId);

    Task StopAllAsync();

    void SetMaxConcurrency(int maxConcurrency);
}

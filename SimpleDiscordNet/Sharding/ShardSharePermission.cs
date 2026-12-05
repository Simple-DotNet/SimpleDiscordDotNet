namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Which shard data handler code may see for a server, through a [ShardContext] parameter. Nothing by default:
/// handlers (and plugins running inside them) don't learn that the bot is sharded. The program that owns the bot
/// grants it with bot.ShareShardData. Combine values with |.
/// The guild IDs on a shard and the machine running it are never shared, because they reveal other servers and the setup.
/// Example: bot.ShareShardData(guildId, ShardSharePermission.Id | ShardSharePermission.Status);
/// </summary>
[Flags]
public enum ShardSharePermission
{
    /// <summary>Nothing: [ShardContext] parameters get null. The default.</summary>
    None = 0,

    /// <summary>The shard's ID and the total number of shards.</summary>
    Id = 1,

    /// <summary>Whether the shard is connected.</summary>
    Status = 2,

    /// <summary>The shard's gateway latency.</summary>
    Latency = 4,

    /// <summary>How many servers the shard carries (not which).</summary>
    GuildCount = 8,

    /// <summary>The shard's events and commands per second.</summary>
    EventRates = 16,

    /// <summary>All of the above.</summary>
    All = Id | Status | Latency | GuildCount | EventRates,
}

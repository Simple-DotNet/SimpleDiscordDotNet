using System;
using System.Globalization;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Utility for calculating which shard a guild belongs to using Discord's formula.
/// Uses span-based operations for zero-allocation calculations.
/// </summary>
public static class ShardCalculator
{
    /// <summary>
    /// Calculates which shard a guild belongs to using Discord's formula: (guild_id >> 22) % num_shards.
    /// Example: CalculateShardId(81384788765712384UL, 4) → 2, CalculateShardId(81384788765712384UL, 3) → 1
    /// </summary>
    /// <param name="guildId">Guild ID</param>
    /// <param name="totalShards">Total number of shards</param>
    /// <returns>Shard ID (0-indexed)</returns>
    public static int CalculateShardId(ulong guildId, int totalShards)
    {
        if (totalShards <= 0)
            throw new ArgumentOutOfRangeException(nameof(totalShards), "Total shards must be greater than 0");

        return (int)((guildId >> 22) % (ulong)totalShards);
    }

    /// <summary>
    /// Calculates which shard a guild belongs to, parsing the ID from text without allocating.
    /// Example: CalculateShardId("81384788765712384", 3) → 1
    /// </summary>
    /// <param name="guildId">Guild ID as a span of characters</param>
    /// <param name="totalShards">Total number of shards</param>
    /// <returns>Shard ID (0-indexed)</returns>
    public static int CalculateShardId(ReadOnlySpan<char> guildId, int totalShards)
    {
        if (!ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id))
            throw new ArgumentException($"Invalid guild ID: {guildId.ToString()}", nameof(guildId));

        return CalculateShardId(id, totalShards);
    }

    /// <summary>
    /// Calculates which shard a guild belongs to (string overload).
    /// Example: CalculateShardId("81384788765712384", 3) → 1
    /// </summary>
    public static int CalculateShardId(string guildId, int totalShards)
        => CalculateShardId(guildId.AsSpan(), totalShards);
}

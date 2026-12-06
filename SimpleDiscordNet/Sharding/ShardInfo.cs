namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Provides information about a single shard connection. The bot's owner gets all of it from bot.Shards and
/// bot.GetShard. Handler code gets it only through a [ShardContext] parameter, with only what the owner shares
/// for the server (see <see cref="ShardSharePermission"/>); everything else is null.
/// Example:
/// <code>
/// [SlashCommand("info", "Get shard info")]
/// public async Task InfoAsync(InteractionContext ctx, [ShardContext] ShardInfo? shard)
/// {
///     await ctx.RespondAsync(shard?.Id is int id ? $"Shard {id} of {shard.Total}" : "No shard data shared here.");
/// }
/// </code>
/// </summary>
public sealed class ShardInfo
{
    /// <summary>
    /// This shard's unique ID (0-indexed).
    /// Example: In a 4-shard setup, IDs are 0, 1, 2, 3.
    /// </summary>
    public int? Id { get; init; }

    /// <summary>
    /// Total number of shards across all processes.
    /// Example: 4 (shards 0-3)
    /// </summary>
    public int? Total { get; init; }

    /// <summary>
    /// Current connection status of this shard.
    /// </summary>
    public ShardStatus? Status { get; init; }

    /// <summary>
    /// Number of guilds (servers) this shard currently handles.
    /// </summary>
    public int? GuildCount { get; init; }

    /// <summary>
    /// Discord gateway latency in milliseconds: the time between the last heartbeat and Discord's
    /// acknowledgement. -1 until the first acknowledgement arrives. Lower is better.
    /// </summary>
    public int? Latency { get; init; }

    private IReadOnlyList<ulong>? _guildIds;
    private Func<IReadOnlyList<ulong>>? _readGuildIds;

    /// <summary>
    /// IDs of the guilds Discord has placed on this shard. For bot.Shards and bot.GetShard they are copied from the shard
    /// the first time this is read, and kept from then on, so a lookup that doesn't need them doesn't copy them.
    /// </summary>
    public IReadOnlyList<ulong>? GuildIds
    {
        get
        {
            if (_guildIds is null && _readGuildIds is { } read)
                Interlocked.CompareExchange(ref _guildIds, read(), null);
            return _guildIds;
        }
        init => _guildIds = value;
    }

    /// <summary>Where <see cref="GuildIds"/> is read from on first use.</summary>
    internal Func<IReadOnlyList<ulong>>? GuildIdSource { init => _readGuildIds = value; }

    /// <summary>
    /// Gateway events (dispatches) this shard received per second, measured over the last second.
    /// Includes message creates, updates, reactions, etc.
    /// </summary>
    public int? EventsPerSecond { get; init; }

    /// <summary>
    /// Interactions (slash commands, buttons, menus, modals) this shard received per second,
    /// measured over the last second.
    /// </summary>
    public int? CommandsPerSecond { get; init; }

    /// <summary>
    /// URL of the process/machine hosting this shard (distributed mode only).
    /// Null in single-process mode.
    /// Example: "http://192.168.1.10:5000"
    /// </summary>
    public string? HostUrl { get; init; }

    /// <summary>
    /// A copy with only what <paramref name="permission"/> allows, or null when it allows nothing. Guild IDs and the
    /// host address are never included.
    /// </summary>
    internal ShardInfo? SharedWith(ShardSharePermission permission)
    {
        if (permission == ShardSharePermission.None) return null;
        bool id = permission.HasFlag(ShardSharePermission.Id), rates = permission.HasFlag(ShardSharePermission.EventRates);
        return new ShardInfo
        {
            Id = id ? Id : null,
            Total = id ? Total : null,
            Status = permission.HasFlag(ShardSharePermission.Status) ? Status : null,
            Latency = permission.HasFlag(ShardSharePermission.Latency) ? Latency : null,
            GuildCount = permission.HasFlag(ShardSharePermission.GuildCount) ? GuildCount : null,
            EventsPerSecond = rates ? EventsPerSecond : null,
            CommandsPerSecond = rates ? CommandsPerSecond : null,
        };
    }
}

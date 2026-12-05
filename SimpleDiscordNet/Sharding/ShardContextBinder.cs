using System.ComponentModel;
using SimpleDiscordNet.Commands;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Fills [ShardContext] parameters for the code the source generator writes. It returns only what the bot's owner
/// shares for the interaction's server (see bot.ShareShardData), or null, so calling it directly reveals nothing more.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ShardContextBinder
{
    /// <summary>The shared shard data for this interaction's server, or null.</summary>
    public static ShardInfo? Get(InteractionContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return ctx.SharedShard;
    }
}

/// <summary>A shard's connection changed. Raised on the bot object (bot.ShardConnected and the like) and to owner-only handlers ([OnShardConnected] and the like) in the app's own or trusted assemblies, never to others.</summary>
public sealed record ShardConnectionEvent
{
    /// <summary>The shard.</summary>
    public required int ShardId { get; init; }

    /// <summary>Why it disconnected, if known. Null for connects and resumes.</summary>
    public Exception? Error { get; init; }
}

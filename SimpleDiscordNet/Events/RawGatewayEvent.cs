using System.Text.Json;

namespace SimpleDiscordNet.Events;

/// <summary>
/// One gateway dispatch exactly as Discord sent it: its name, its data, its sequence number and the shard
/// that received it. Raised for every dispatch, in raw mode and in normal mode.
/// Raised on the bot object only (bot.RawEventReceived), because it carries the shard ID; handler code can't subscribe.
/// Example: bot.RawEventReceived += (_, e) => Console.WriteLine($"{e.ShardId}: {e.Name}");
/// </summary>
public sealed record RawGatewayEvent
{
    /// <summary>The dispatch name, for example MESSAGE_CREATE.</summary>
    public required string Name { get; init; }

    /// <summary>The "d" value. It is a copy, so it stays valid after the handler returns.</summary>
    public required JsonElement Data { get; init; }

    /// <summary>The "s" value, Discord's sequence number for this connection.</summary>
    public long? Sequence { get; init; }

    /// <summary>The shard that received it. 0 for an unsharded bot.</summary>
    public required int ShardId { get; init; }
}

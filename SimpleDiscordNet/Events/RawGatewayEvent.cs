using System.Text.Json;

namespace SimpleDiscordNet.Events;

/// <summary>
/// One gateway dispatch exactly as Discord sent it: its name, its data, its sequence number and the shard
/// that received it. Raised for every dispatch, in raw mode and in normal mode, in three places:
/// bot.RawEventReceived on the bot object; methods marked [OnRawEvent] in the app's own assembly or one it
/// trusts (owner-only, so a hosted client's plugin never gets them); and a hosted server's
/// HostedServer.EventReceived, which carries only that server's events, with ShardId 0 and no Sequence.
/// Example: bot.RawEventReceived += (_, e) => Console.WriteLine($"{e.ShardId}: {e.Name}");
/// </summary>
public sealed record RawGatewayEvent
{
    /// <summary>The dispatch name, for example MESSAGE_CREATE.</summary>
    public required string Name { get; init; }

    /// <summary>The "d" value. It is a copy, so it stays valid after the handler returns.</summary>
    public required JsonElement Data { get; init; }

    /// <summary>The "s" value, Discord's sequence number for this connection. Null from HostedServer.EventReceived.</summary>
    public long? Sequence { get; init; }

    /// <summary>The shard that received it. 0 for an unsharded bot, and always 0 from HostedServer.EventReceived.</summary>
    public required int ShardId { get; init; }
}

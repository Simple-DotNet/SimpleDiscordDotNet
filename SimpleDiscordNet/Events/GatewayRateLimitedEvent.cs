namespace SimpleDiscordNet.Events;

/// <summary>
/// Raised when Discord rejects a gateway request for being too frequent.
/// The library sends its own member request again (the full member list it asks for when a guild arrives); a member
/// request sent with SendRawAsync or by a hosted client is only reported here.
/// </summary>
public sealed record GatewayRateLimitedEvent
{
    /// <summary>The gateway opcode that was limited. 8 is a member request.</summary>
    public required int Opcode { get; init; }

    /// <summary>
    /// How long Discord asked to wait before trying again, between zero and an hour. Zero when Discord's value is
    /// missing, negative or not a number; a longer value is cut to an hour.
    /// </summary>
    public required TimeSpan RetryAfter { get; init; }

    /// <summary>The guild, for member requests.</summary>
    public ulong? GuildId { get; init; }
}

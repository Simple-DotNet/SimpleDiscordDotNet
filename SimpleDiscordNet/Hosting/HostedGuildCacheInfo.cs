namespace SimpleDiscordNet.Hosting;

/// <summary>
/// A diagnostic snapshot of what a host's guild cache holds for one served server, and how its logins and member
/// answers were produced. Intended for tests, status tools and raw-mode development; it is not a hot-path or
/// production monitoring API.
/// </summary>
public sealed record HostedGuildCacheInfo
{
    /// <summary>The served server.</summary>
    public required ulong GuildId { get; init; }

    /// <summary>True while the host keeps data for the server.</summary>
    public required bool StorePresent { get; init; }

    /// <summary>True while Discord says the server is unavailable; its data is kept but not served as current.</summary>
    public required bool Unavailable { get; init; }

    /// <summary>True when every member page has been read and the member list is complete.</summary>
    public required bool MembersComplete { get; init; }

    /// <summary>Members in the stored blocks.</summary>
    public required int MemberCount { get; init; }

    public required int Channels { get; init; }

    public required int Threads { get; init; }

    public required int Roles { get; init; }

    public required int Emojis { get; init; }

    public required int Stickers { get; init; }

    public required int ScheduledEvents { get; init; }

    public required int SoundboardSounds { get; init; }

    public required int StageInstances { get; init; }

    /// <summary>The store's generation; it changes when a new GUILD_CREATE rebuilds it.</summary>
    public required long Generation { get; init; }

    /// <summary>Logins whose GUILD_CREATE came from the store.</summary>
    public required long LoginStoreHits { get; init; }

    /// <summary>Logins that had to build the guild with Discord REST calls.</summary>
    public required long LoginRestBuilds { get; init; }

    /// <summary>Whole-server member requests the host saw (op 8).</summary>
    public required long Op8Requests { get; init; }

    /// <summary>Whole-server member requests answered from the store.</summary>
    public required long Op8StoreAnswers { get; init; }

    /// <summary>Whole-server member requests passed to Discord instead.</summary>
    public required long Op8Forwarded { get; init; }

    /// <summary>Full member reads started to complete the store.</summary>
    public required long MemberReadAttempts { get; init; }

    /// <summary>Full member reads that failed and left the store incomplete.</summary>
    public required long MemberReadFailures { get; init; }

    /// <summary>Dispatches applied to the stored guild data.</summary>
    public required long EventsApplied { get; init; }

    /// <summary>When the last full member read finished successfully.</summary>
    public DateTimeOffset? LastMemberReadUtc { get; init; }

    /// <summary>When the last dispatch was applied to the stored guild data.</summary>
    public DateTimeOffset? LastEventUtc { get; init; }
}

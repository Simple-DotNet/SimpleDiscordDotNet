namespace SimpleDiscordNet.Models;

// Minimal subset used for command registration, followups and owner checks
public sealed record ApplicationInfo
{
    public required string Id { get; init; }

    /// <summary>The app's owner. Check <see cref="Team"/> first, because a team-owned app reports a placeholder here.</summary>
    public ApplicationUser? Owner { get; init; }

    /// <summary>The team that owns the app, if any.</summary>
    public ApplicationTeam? Team { get; init; }

    /// <summary>The app's public flags, such as which privileged intents the Developer Portal enables.</summary>
    public ApplicationFlags Flags { get; init; }
}

/// <summary>Public application flags. Only the gateway intent flags are listed.</summary>
[Flags]
public enum ApplicationFlags
{
    None = 0,
    /// <summary>Presence intent, approved for a verified bot.</summary>
    GatewayPresence = 1 << 12,
    /// <summary>Presence intent, turned on for a bot in fewer than 100 servers.</summary>
    GatewayPresenceLimited = 1 << 13,
    /// <summary>Server Members intent, approved for a verified bot.</summary>
    GatewayGuildMembers = 1 << 14,
    /// <summary>Server Members intent, turned on for a bot in fewer than 100 servers.</summary>
    GatewayGuildMembersLimited = 1 << 15,
    /// <summary>Message Content intent, approved for a verified bot.</summary>
    GatewayMessageContent = 1 << 18,
    /// <summary>Message Content intent, turned on for a bot in fewer than 100 servers.</summary>
    GatewayMessageContentLimited = 1 << 19,
}

public sealed record ApplicationUser
{
    public required ulong Id { get; init; }
}

public sealed record ApplicationTeam
{
    public ulong Owner_User_Id { get; init; }
    public ApplicationTeamMember[] Members { get; init; } = [];
}

public sealed record ApplicationTeamMember
{
    public required ApplicationUser User { get; init; }

    /// <summary>
    /// The member's membership state: 1 (INVITED) or 2 (ACCEPTED), as Discord's Team Member Object lists it.
    /// 0 means Discord didn't send it.
    /// </summary>
    public int Membership_State { get; init; }

    /// <summary>admin, developer or read_only. Discord doesn't list the team's owner here as a role.</summary>
    public string? Role { get; init; }
}

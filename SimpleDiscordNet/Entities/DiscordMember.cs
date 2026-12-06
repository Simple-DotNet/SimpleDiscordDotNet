using System.Globalization;
using System.Text.Json.Serialization;

namespace SimpleDiscordNet.Entities;

public sealed class DiscordMember
{
    public required DiscordUser User { get; init; }

    /// <summary>
    /// The guild this member belongs to.
    /// Note: Populated after deserialization as Discord's member API doesn't include guild in JSON.
    /// In raw mode the members an interaction carries (its own member and the resolved ones) have an empty server with only
    /// its ID set, not bound to any bot: there is no server entity there, so use its ID only. (A member's helpers still act
    /// through the bot that received the interaction.)
    /// </summary>
    [JsonIgnore]
    public DiscordGuild Guild { get; internal set; } = null!;

    [JsonInclude]
    public string? Nick { get; internal set; }

    [JsonInclude]
    public ulong[] Roles { get; internal set; } = [];

    /// <summary>Guild-specific avatar hash</summary>
    [JsonInclude]
    public string? Avatar { get; internal set; }

    /// <summary>When the user joined the guild (ISO8601 timestamp)</summary>
    [JsonInclude]
    public string? Joined_At { get; internal set; }

    /// <summary>When the user started boosting the guild (ISO8601 timestamp)</summary>
    [JsonInclude]
    public string? Premium_Since { get; internal set; }

    /// <summary>Whether the user is deafened in voice channels</summary>
    [JsonInclude]
    public bool? Deaf { get; internal set; }

    /// <summary>Whether the user is muted in voice channels</summary>
    [JsonInclude]
    public bool? Mute { get; internal set; }

    /// <summary>Member flags (bit set)</summary>
    [JsonInclude]
    public int? Flags { get; internal set; }

    /// <summary>Whether the user has not yet passed the guild's Membership Screening requirements</summary>
    [JsonInclude]
    public bool? Pending { get; internal set; }

    /// <summary>Total permissions of the member in the channel (for interaction contexts)</summary>
    [JsonInclude]
    public ulong? Permissions { get; internal set; }

    /// <summary>When the user's timeout will expire (ISO8601 timestamp). Null if not timed out.</summary>
    [JsonInclude]
    public string? Communication_Disabled_Until { get; internal set; }

    /// <summary>
    /// Gets the member's display name (nickname if set, otherwise user's display name).
    /// </summary>
    public string DisplayName => Nick ?? User.DisplayName;

    /// <summary>
    /// Gets the member's guild-specific avatar URL. Returns null if no guild avatar.
    /// </summary>
    /// <param name="size">Image size (power of 2, between 16 and 4096)</param>
    /// <param name="format">Image format (png, jpg, webp, gif)</param>
    public string? GetGuildAvatarUrl(int size = 256, string format = "png")
    {
        return string.IsNullOrEmpty(Avatar) ? null : $"https://cdn.discordapp.com/guilds/{Guild.Id.ToString(CultureInfo.InvariantCulture)}/users/{User.Id.ToString(CultureInfo.InvariantCulture)}/avatars/{Avatar}.{format}?size={size.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Gets the effective avatar URL (guild avatar if available, otherwise user avatar).
    /// </summary>
    public string? GetEffectiveAvatarUrl(int size = 256, string format = "png")
        => GetGuildAvatarUrl(size, format) ?? User.GetAvatarUrl(size, format) ?? User.GetDefaultAvatarUrl();

    /// <summary>
    /// Checks if this member has a specific role.
    /// </summary>
    public bool HasRole(ulong roleId) => Roles.Contains(roleId);

    /// <summary>The bot that produced this member, or null for one the app built itself.</summary>
    internal Context.DiscordContextOperations? Origin;

    /// <summary>
    /// The operations the helpers below use: the bot that produced this member (or its guild or user), and only for
    /// a member the app built itself, DiscordContext.Operations.
    /// </summary>
    private Context.IDiscordContextOperations Operations
        => Origin ?? Guild?.Origin ?? User?.Origin ?? Context.DiscordContext.Operations;

    /// <summary>
    /// Adds a role to this member.
    /// Example: await member.AddRoleAsync(roleId);
    /// </summary>
    public Task AddRoleAsync(ulong roleId, CancellationToken ct = default)
        => Operations.AddRoleToMemberAsync(Guild.Id.ToString(CultureInfo.InvariantCulture), User.Id.ToString(CultureInfo.InvariantCulture), roleId.ToString(CultureInfo.InvariantCulture), ct);

    /// <summary>
    /// Removes a role from this member.
    /// Example: await member.RemoveRoleAsync(roleId);
    /// </summary>
    public Task RemoveRoleAsync(ulong roleId, CancellationToken ct = default)
        => Operations.RemoveRoleFromMemberAsync(Guild.Id.ToString(CultureInfo.InvariantCulture), User.Id.ToString(CultureInfo.InvariantCulture), roleId.ToString(CultureInfo.InvariantCulture), ct);

    /// <summary>
    /// Kicks this member from the guild.
    /// Example: await member.KickAsync(reason: "Spam");
    /// </summary>
    public Task KickAsync(CancellationToken ct = default, string? reason = null)
        => Operations.KickMemberAsync(Guild.Id, User.Id, ct, reason);

    /// <summary>
    /// Bans this member from the guild.
    /// Example: await member.BanAsync(deleteMessageDays: 1, reason: "Spam");
    /// </summary>
    public Task BanAsync(int? deleteMessageDays = null, CancellationToken ct = default, string? reason = null)
        => Operations.BanMemberAsync(Guild.Id.ToString(CultureInfo.InvariantCulture), User.Id.ToString(CultureInfo.InvariantCulture), deleteMessageDays, ct, reason);

    /// <summary>
    /// Times out this member for a duration.
    /// Example: await member.TimeoutAsync(TimeSpan.FromHours(1));
    /// </summary>
    public Task TimeoutAsync(TimeSpan duration, CancellationToken ct = default)
        => Operations.TimeoutMemberAsync(Guild.Id, User.Id, duration, ct);

    /// <summary>
    /// Removes the timeout from this member.
    /// Example: await member.RemoveTimeoutAsync();
    /// </summary>
    public Task RemoveTimeoutAsync(CancellationToken ct = default)
        => Operations.RemoveTimeoutMemberAsync(Guild.Id, User.Id, ct);

    /// <summary>
    /// Mutes this member in voice channels.
    /// Example: await member.MuteAsync();
    /// </summary>
    public Task MuteAsync(CancellationToken ct = default)
        => Operations.MuteMemberAsync(Guild.Id, User.Id, ct);

    /// <summary>
    /// Unmutes this member in voice channels.
    /// Example: await member.UnmuteAsync();
    /// </summary>
    public Task UnmuteAsync(CancellationToken ct = default)
        => Operations.UnmuteMemberAsync(Guild.Id, User.Id, ct);

    /// <summary>
    /// Checks if the member is currently timed out.
    /// </summary>
    public bool IsTimedOut
    {
        get
        {
            if (string.IsNullOrEmpty(Communication_Disabled_Until)) return false;
            if (DateTimeOffset.TryParse(Communication_Disabled_Until, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset until))
                return until > DateTimeOffset.UtcNow;
            return false;
        }
    }

    /// <summary>
    /// Checks if the member has a specific permission (for interaction contexts).
    /// </summary>
    public bool HasPermission(PermissionFlags permission) => Permissions.HasValue && (Permissions.Value & (ulong)permission) != 0;

    /// <summary>
    /// Returns true if this member's user is a bot account.
    /// </summary>
    public bool IsBot => User.IsBot;

    /// <summary>
    /// Returns true if this member is the bot that produced it (the same check as <see cref="DiscordUser.IsCurrentBot"/>
    /// on its user: for a member the app built itself, the bot in DiscordContext.BotUser).
    /// Use this to ignore the bot's own actions/events.
    /// Example: if (member.IsCurrentBot) return; // Ignore self
    /// </summary>
    public bool IsCurrentBot => User.IsCurrentBot;

    /// <summary>
    /// Adds a channel permission for this member.
    /// Example: await member.AddChannelPermissionAsync(channel, PermissionFlags.AttachFiles);
    /// </summary>
    public Task AddChannelPermissionAsync(DiscordChannel channel, PermissionFlags permission, CancellationToken ct = default)
        => channel.AddPermissionAsync(User.Id, permission, isRole: false, ct);

    /// <summary>
    /// Removes a channel permission for this member.
    /// Example: await member.RemoveChannelPermissionAsync(channel, PermissionFlags.AttachFiles);
    /// </summary>
    public Task RemoveChannelPermissionAsync(DiscordChannel channel, PermissionFlags permission, CancellationToken ct = default)
        => channel.RemovePermissionAsync(User.Id, permission, isRole: false, ct);

    /// <summary>
    /// Denies a channel permission for this member.
    /// Example: await member.DenyChannelPermissionAsync(channel, PermissionFlags.SendMessages);
    /// </summary>
    public Task DenyChannelPermissionAsync(DiscordChannel channel, PermissionFlags permission, CancellationToken ct = default)
        => channel.DenyPermissionAsync(User.Id, permission, isRole: false, ct);

    /// <summary>
    /// Modifies channel permissions for this member.
    /// Example: await member.ModifyChannelPermissionsAsync(channel, allow: PermissionFlags.SendMessages | PermissionFlags.ViewChannel);
    /// </summary>
    public Task ModifyChannelPermissionsAsync(DiscordChannel channel, PermissionFlags? allow = null, PermissionFlags? deny = null, CancellationToken ct = default)
        => channel.ModifyPermissionsAsync(User.Id, allow, deny, isRole: false, ct);

    /// <summary>
    /// Deletes all channel permission overwrites for this member.
    /// Example: await member.DeleteChannelPermissionOverwriteAsync(channel);
    /// </summary>
    public Task DeleteChannelPermissionOverwriteAsync(DiscordChannel channel, CancellationToken ct = default)
        => channel.DeletePermissionOverwriteAsync(User.Id, ct);
}

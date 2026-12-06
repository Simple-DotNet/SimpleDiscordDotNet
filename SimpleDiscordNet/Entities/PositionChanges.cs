namespace SimpleDiscordNet.Entities;

/// <summary>
/// One channel's new place, for ModifyChannelPositionsAsync. Leave a value null to keep it.
/// Example: new ChannelPosition(channelId, Position: 0)
/// Example: new ChannelPosition(channelId, ParentId: ChannelPosition.NoCategory) // out of its category
/// </summary>
/// <param name="ChannelId">The channel to move.</param>
/// <param name="Position">Its new position, sorted from 0 within its category.</param>
/// <param name="LockPermissions">True to copy the permissions of the category it moves into.</param>
/// <param name="ParentId">
/// The category to move it into, or <see cref="NoCategory"/> (0) to take it out of its category. Null keeps its category.
/// Discord allows only one category change per request.
/// </param>
public sealed record ChannelPosition(ulong ChannelId, int? Position = null, bool? LockPermissions = null, ulong? ParentId = null)
{
    /// <summary>A <see cref="ParentId"/> that takes the channel out of its category (Discord's parent_id null).</summary>
    public const ulong NoCategory = 0;
}

/// <summary>
/// One role's new position, for ModifyRolePositionsAsync. Higher positions are shown above lower ones.
/// Example: new RolePosition(roleId, 5)
/// </summary>
/// <param name="RoleId">The role to move.</param>
/// <param name="Position">Its new position.</param>
public sealed record RolePosition(ulong RoleId, int Position);

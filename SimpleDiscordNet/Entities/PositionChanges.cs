namespace SimpleDiscordNet.Entities;

/// <summary>
/// One channel's new place, for ModifyChannelPositionsAsync. Leave a value null to keep it.
/// Example: new ChannelPosition(channelId, Position: 0)
/// </summary>
/// <param name="ChannelId">The channel to move.</param>
/// <param name="Position">Its new position, sorted from 0 within its category.</param>
/// <param name="LockPermissions">True to copy the permissions of the category it moves into.</param>
/// <param name="ParentId">The category to move it into. Discord allows only one category change per request.</param>
public sealed record ChannelPosition(ulong ChannelId, int? Position = null, bool? LockPermissions = null, ulong? ParentId = null);

/// <summary>
/// One role's new position, for ModifyRolePositionsAsync. Higher positions are shown above lower ones.
/// Example: new RolePosition(roleId, 5)
/// </summary>
/// <param name="RoleId">The role to move.</param>
/// <param name="Position">Its new position.</param>
public sealed record RolePosition(ulong RoleId, int Position);

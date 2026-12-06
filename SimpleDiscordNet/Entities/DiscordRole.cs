using System.Text.Json.Serialization;

namespace SimpleDiscordNet.Entities;

public sealed class DiscordRole
{
    public required ulong Id { get; init; }
    public required string Name { get; init; }

    /// <summary>
    /// The guild this role belongs to.
    /// Note: Populated after deserialization as Discord's role API doesn't include guild in JSON. It is the bot's cached
    /// server, or, when that server isn't cached, an empty stand-in server (only its ID set) bound to the bot that read the
    /// role. A role of a server that a read returned without keeping it (a server this process doesn't run) has that
    /// returned server, bound to the bot, as its Guild. In raw mode it is null: there is no server entity there, as for
    /// other entities.
    /// </summary>
    [JsonIgnore]
    public DiscordGuild Guild { get; internal set; } = null!;

    [JsonInclude] public int Color { get; internal set; }
    [JsonInclude] public int Position { get; internal set; }
    [JsonInclude] public ulong Permissions { get; internal set; }

    /// <summary>Checks if this role has a specific permission</summary>
    public bool HasPermission(PermissionFlags permission) => (Permissions & (ulong)permission) != 0;

    /// <summary>Returns true if this role has Administrator permission (grants all permissions)</summary>
    public bool IsAdministrator => HasPermission(PermissionFlags.Administrator);

    /// <summary>
    /// Adds a channel permission for this role.
    /// Example: await role.AddChannelPermissionAsync(channel, PermissionFlags.AttachFiles);
    /// </summary>
    public Task AddChannelPermissionAsync(DiscordChannel channel, PermissionFlags permission, CancellationToken ct = default)
        => channel.AddPermissionAsync(Id, permission, isRole: true, ct);

    /// <summary>
    /// Removes a channel permission for this role.
    /// Example: await role.RemoveChannelPermissionAsync(channel, PermissionFlags.AttachFiles);
    /// </summary>
    public Task RemoveChannelPermissionAsync(DiscordChannel channel, PermissionFlags permission, CancellationToken ct = default)
        => channel.RemovePermissionAsync(Id, permission, isRole: true, ct);

    /// <summary>
    /// Denies a channel permission for this role.
    /// Example: await role.DenyChannelPermissionAsync(channel, PermissionFlags.SendMessages);
    /// </summary>
    public Task DenyChannelPermissionAsync(DiscordChannel channel, PermissionFlags permission, CancellationToken ct = default)
        => channel.DenyPermissionAsync(Id, permission, isRole: true, ct);

    /// <summary>
    /// Modifies channel permissions for this role.
    /// Example: await role.ModifyChannelPermissionsAsync(channel, allow: PermissionFlags.SendMessages | PermissionFlags.ViewChannel);
    /// </summary>
    public Task ModifyChannelPermissionsAsync(DiscordChannel channel, PermissionFlags? allow = null, PermissionFlags? deny = null, CancellationToken ct = default)
        => channel.ModifyPermissionsAsync(Id, allow, deny, isRole: true, ct);

    /// <summary>
    /// Deletes all channel permission overwrites for this role.
    /// Example: await role.DeleteChannelPermissionOverwriteAsync(channel);
    /// </summary>
    public Task DeleteChannelPermissionOverwriteAsync(DiscordChannel channel, CancellationToken ct = default)
        => channel.DeletePermissionOverwriteAsync(Id, ct);
}

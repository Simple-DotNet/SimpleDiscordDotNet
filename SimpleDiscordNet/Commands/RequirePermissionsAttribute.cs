using SimpleDiscordNet.Primitives;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// Specifies the Discord permissions a member needs to use a slash command, menu command, button, select menu, modal
/// or autocomplete handler. Handlers with this attribute are only for members who have ALL of the specified permissions.
/// <para>
/// Discord hides a command by its top-level default_member_permissions only. On a plain command or menu, this
/// attribute sets that field. In a [SlashCommandGroup], Discord has one field for the whole group, so the group gets the
/// permissions that every one of its subcommands asks for (none when a subcommand has no [RequirePermissions] or the
/// subcommands have none in common), and each subcommand's own permissions are checked when it runs.
/// </para>
/// <para>
/// Every command with this attribute is also checked when it runs, from the member's permissions that Discord sends
/// with the interaction: a member without them gets a private message naming the missing permissions, and the handler
/// doesn't run. Administrator passes. In DMs there are no member permissions, so the check passes there.
/// Server administrators can change who sees a command in the server's settings (Integrations), but the check when it
/// runs still asks for these permissions.
/// </para>
/// <para>
/// A button, select menu, modal or autocomplete handler has no Discord-side field that hides it, so this check is
/// all there is: anyone can click a button in a public message, and the member who does needs these permissions (the
/// clicker's, not the member who sent the message). On a method that is not an interaction handler (an event handler
/// or an error handler) there is no member to check, so the generator reports the attribute as an error (SDN032).
/// </para>
/// Example: [RequirePermissions(PermissionFlags.BanMembers | PermissionFlags.KickMembers)]
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class RequirePermissionsAttribute : Attribute
{
    /// <summary>
    /// The Discord permissions required to use this command (bitwise OR combination).
    /// </summary>
    public PermissionFlags Permissions { get; }

    /// <summary>
    /// Creates a new RequirePermissionsAttribute with the specified permission flags.
    /// </summary>
    /// <param name="permissions">The Discord permissions required (can use bitwise OR: PermissionFlags.BanMembers | PermissionFlags.KickMembers)</param>
    public RequirePermissionsAttribute(PermissionFlags permissions)
    {
        Permissions = permissions;
    }
}

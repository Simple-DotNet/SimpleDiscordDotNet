namespace SimpleDiscordNet.Commands;

/// <summary>
/// Who shares a <see cref="CooldownAttribute"/>.
/// </summary>
public enum CooldownScope
{
    /// <summary>Each user has their own cooldown.</summary>
    User,

    /// <summary>Everyone in a channel shares one cooldown.</summary>
    Channel,

    /// <summary>Everyone in a server shares one cooldown.</summary>
    Guild,

    /// <summary>Everyone shares one cooldown.</summary>
    Global
}

/// <summary>
/// Base class for checks that run before a handler. If a check fails, the handler doesn't run and
/// the user gets a private message saying why. Use <see cref="Message"/> to change that text.
/// Only the checks in this library exist: the source generator reads them by name, so a check of your own would never
/// run, and this class can't be derived from outside the library (to limit who may use a handler by your own rule, use
/// <see cref="RequireUserListAttribute"/> and fill the list, or <see cref="ICommandPermissions"/>).
/// A check on a class applies to the commands in that class and in the classes derived from it, and to the commands of a
/// class nested inside it. The nearest one counts: a method's own, then its class's and that class's base classes', then
/// the class it is nested in and that class's base classes', and so on outwards. A check of the same kind nearer the
/// method replaces one further away: with [RequireRole("Admin")] on the class and [RequireRole("Moderator")] on one
/// method, Moderators can use that method. Checks of different kinds all apply.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public abstract class CheckAttribute : Attribute
{
    private protected CheckAttribute()
    {
    }

    /// <summary>The message to show when this check fails. Leave unset for the default.</summary>
    public string? Message { get; set; }
}

/// <summary>
/// Limits how often a command, button or other handler can be used.
/// A cooldown lasts from 0 up to <see cref="CommandChecks.MaxCooldownSeconds"/> (100 years); a negative number, infinity, NaN or more is a
/// compile error (SDN034).
/// Example: [Cooldown(30)] or [Cooldown(60, Scope = CooldownScope.Guild)]
/// </summary>
public sealed class CooldownAttribute(double seconds) : CheckAttribute
{
    public double Seconds { get; } = seconds;

    /// <summary>Who shares the cooldown. Defaults to each user having their own.</summary>
    public CooldownScope Scope { get; set; } = CooldownScope.User;
}

/// <summary>
/// Requires the user to have at least one of these roles, given by name or ID.
/// A name is looked up in the server's cached roles only, never in roles the interaction carries (a role picked in a
/// role option is the caller's choice). So names need the cache: in raw mode, or for a server not cached yet, a name
/// never matches (a Warning says so once per server and name) and everyone is refused; give role IDs there, which always work.
/// Role names are not unique: a server can have two roles with the same name, and a member who can create roles can
/// make one with any name. When more than one role has the name, nobody passes by that name, and a Warning naming it is
/// logged once. Use role IDs for any check that guards something that matters; they are always safe.
/// Example: [RequireRole("Moderator", "Admin")] or [RequireRole("123456789012345678")]
/// </summary>
public sealed class RequireRoleAttribute(params string[] roles) : CheckAttribute
{
    public string[] Roles { get; } = roles;
}

/// <summary>
/// Requires the bot to have these permissions where the handler is used.
/// Example: [RequireBotPermissions(PermissionFlags.BanMembers)]
/// </summary>
public sealed class RequireBotPermissionsAttribute(PermissionFlags permissions) : CheckAttribute
{
    public PermissionFlags Permissions { get; } = permissions;
}

/// <summary>
/// Limits a handler to the bot's owner. For an app owned by a team, this means the team's owner,
/// admins and developers. Read-only team members aren't included.
/// The owners are read from Discord and kept for 10 minutes (<see cref="CommandChecks.OwnerListLifetime"/>), so a
/// change to the team shows within that time; if a read fails, the last list read is kept. Call
/// <see cref="CommandChecks.ClearOwnerCache"/> to read them again at once.
/// [GenerateHelp] leaves commands with this check out of its list.
/// </summary>
public sealed class RequireOwnerAttribute : CheckAttribute;

/// <summary>
/// Limits a command, right-click menu, button, select menu or modal (or a whole class of them) to the servers in one or
/// more named lists that the app fills while running, for example the servers that paid for a feature. Commands and menus
/// are registered only in those servers and appear or disappear there at once when the list changes; buttons, select
/// menus and modals refuse use elsewhere with a private message. A list with no servers means nowhere. The attribute
/// itself needs at least one list name that isn't blank: without one it would limit nothing, so the build fails (SDN033).
/// On a class it counts for the classes derived from it and nested in it too (the nearest one counts).
/// This is the only way to limit a command to certain servers. For a fixed few, fill a list at start:
/// bot.SetServerList("admin", [111, 222]).
/// Example: [ServerList("music")], then bot.AddToServerList("music", guildId).
/// </summary>
public sealed class ServerListAttribute(params string[] lists) : CheckAttribute
{
    public string[] Lists { get; } = lists;
}

/// <summary>
/// Limits a handler to these Discord users, with no roles to set up. Others still see a command in the list (Discord
/// doesn't let a bot hide commands per user) but are refused with a private message.
/// Example: [RequireUserId(123456789012345678)]
/// </summary>
public sealed class RequireUserIdAttribute(params ulong[] users) : CheckAttribute
{
    public ulong[] Users { get; } = users;
}

/// <summary>
/// Limits a handler to the users in one or more named lists that the app fills while running, so who is allowed can
/// change without a rebuild. Example: [RequireUserList("staff")], then bot.AddToUserList("staff", userId).
/// </summary>
public sealed class RequireUserListAttribute(params string[] lists) : CheckAttribute
{
    public string[] Lists { get; } = lists;
}

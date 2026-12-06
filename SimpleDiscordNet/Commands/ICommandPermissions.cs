namespace SimpleDiscordNet.Commands;

/// <summary>
/// Interface for managing custom per-guild command permissions at runtime.
/// Allows registering custom permission rules that are checked before command execution.
/// Works alongside Discord-level default permissions ([RequirePermissions] attribute).
/// Rules are kept per command type, like the commands: a slash command's rules don't apply to a user or message menu
/// command of the same name, which has its own rules (the overloads that take a <see cref="MenuCommandType"/>).
/// Rules belong to a guild, so they apply only to interactions in a guild: a command used in a direct message, a group
/// chat or by a user-installed app outside a guild has no guild ID, and no rule is run for it (it always passes).
/// </summary>
public interface ICommandPermissions
{
    /// <summary>
    /// Registers a custom permission check for a specific slash command in a specific guild.
    /// The callback will be invoked before the command executes to determine if the user has permission.
    /// Multiple rules can be registered for the same command (all must pass).
    /// Example: bot.Permissions.RegisterGuildRule("123456789", "ban", ctx => ctx.Member?.HasRole(123456789012345678UL) ?? false);
    /// </summary>
    /// <param name="guildId">The guild ID where this rule applies</param>
    /// <param name="commandName">The slash command name (top-level command, not subcommand). Case and spaces around it don't matter: Discord sends slash names in lowercase, so "Ban " is the same as "ban"</param>
    /// <param name="permissionCheck">A callback that returns true if the user has permission, false otherwise</param>
    void RegisterGuildRule(string guildId, string commandName, Func<InteractionContext, bool> permissionCheck);

    /// <summary>
    /// Registers a custom permission check for a user or message menu command in a specific guild. Multiple rules can
    /// be registered for the same command (all must pass).
    /// Example: bot.Permissions.RegisterGuildRule("123456789", MenuCommandType.User, "Report User", ctx => ctx.GuildId is not null);
    /// </summary>
    /// <param name="guildId">The guild ID where this rule applies</param>
    /// <param name="type">Which menu the command is in</param>
    /// <param name="commandName">The menu command's name, as registered (case and spaces kept)</param>
    /// <param name="permissionCheck">A callback that returns true if the user has permission, false otherwise</param>
    void RegisterGuildRule(string guildId, MenuCommandType type, string commandName, Func<InteractionContext, bool> permissionCheck);

    /// <summary>
    /// Removes all custom permission rules for a specific slash command in a specific guild.
    /// Example: bot.Permissions.ClearGuildRule("123456789", "ban");
    /// </summary>
    /// <param name="guildId">The guild ID</param>
    /// <param name="commandName">The slash command name. Case and spaces around it don't matter: "Ban " is the same as "ban"</param>
    void ClearGuildRule(string guildId, string commandName);

    /// <summary>
    /// Removes all custom permission rules for a user or message menu command in a specific guild.
    /// Example: bot.Permissions.ClearGuildRule("123456789", MenuCommandType.User, "Report User");
    /// </summary>
    /// <param name="guildId">The guild ID</param>
    /// <param name="type">Which menu the command is in</param>
    /// <param name="commandName">The menu command's name, as registered (case and spaces kept)</param>
    void ClearGuildRule(string guildId, MenuCommandType type, string commandName);

    /// <summary>
    /// Removes all custom permission rules for all commands (slash and menu) in a specific guild.
    /// Example: bot.Permissions.ClearAllGuildRules("123456789");
    /// </summary>
    /// <param name="guildId">The guild ID</param>
    void ClearAllGuildRules(string guildId);

    /// <summary>
    /// Checks if a user has permission to execute a slash command based on registered rules.
    /// Returns true if no rules are registered or all rules pass.
    /// This is called automatically by the framework before command execution.
    /// </summary>
    /// <param name="guildId">The guild ID. Null when the command wasn't used in a guild (a direct message, group chat or
    /// user-installed app): no rule is run then, and the result is always true.</param>
    /// <param name="commandName">The slash command name. Case and spaces around it don't matter: "Ban " is the same as "ban"</param>
    /// <param name="context">The interaction context containing user and member information</param>
    /// <returns>True if the user has permission, false otherwise</returns>
    bool CheckPermission(string? guildId, string commandName, InteractionContext context);

    /// <summary>
    /// Checks if a user has permission to execute a user or message menu command based on registered rules.
    /// Returns true if no rules are registered or all rules pass.
    /// This is called automatically by the framework before command execution.
    /// </summary>
    /// <param name="guildId">The guild ID. Null when the command wasn't used in a guild (a direct message, group chat or
    /// user-installed app): no rule is run then, and the result is always true.</param>
    /// <param name="type">Which menu the command is in</param>
    /// <param name="commandName">The menu command's name, as registered (case and spaces kept)</param>
    /// <param name="context">The interaction context containing user and member information</param>
    /// <returns>True if the user has permission, false otherwise</returns>
    bool CheckPermission(string? guildId, MenuCommandType type, string commandName, InteractionContext context);
}

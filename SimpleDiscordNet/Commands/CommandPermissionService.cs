using System.Collections.Concurrent;
using SimpleDiscordNet.Logging;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// Thread-safe service for managing and checking custom per-guild command permissions.
/// Stores permission rules in memory and evaluates them before command execution. Rules are kept per command type
/// (Discord's: 1 slash, 2 user menu, 3 message menu) and name, as the commands are.
/// </summary>
internal sealed class CommandPermissionService : ICommandPermissions
{
    /// <summary>Discord's command type of a slash command (CHAT_INPUT).</summary>
    private const int SlashType = 1;

    private readonly NativeLogger _logger;

    // guildId -> (command type, commandName) -> permission checks. A command's array is never changed: adding a rule
    // stores a new one, so a check reads a fixed list while rules are added, and the rules run outside any lock.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<(int Type, string Name), Func<InteractionContext, bool>[]>> _guildRules = new(StringComparer.Ordinal);

    public CommandPermissionService(NativeLogger logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public void RegisterGuildRule(string guildId, string commandName, Func<InteractionContext, bool> permissionCheck)
        => Register(guildId, SlashType, commandName, permissionCheck);

    /// <inheritdoc />
    public void RegisterGuildRule(string guildId, MenuCommandType type, string commandName, Func<InteractionContext, bool> permissionCheck)
        => Register(guildId, MenuTypeValue(type), commandName, permissionCheck);

    /// <inheritdoc />
    public void ClearGuildRule(string guildId, string commandName) => Clear(guildId, SlashType, commandName);

    /// <inheritdoc />
    public void ClearGuildRule(string guildId, MenuCommandType type, string commandName) => Clear(guildId, MenuTypeValue(type), commandName);

    /// <inheritdoc />
    public void ClearAllGuildRules(string guildId)
    {
        ArgumentNullException.ThrowIfNull(guildId);

        _guildRules.TryRemove(guildId, out _);
        _logger.Log(LogLevel.Debug, $"Cleared all custom permission rules for guild {guildId}");
    }

    /// <inheritdoc />
    public bool CheckPermission(string? guildId, string commandName, InteractionContext context)
        => Check(guildId, SlashType, commandName, context);

    /// <inheritdoc />
    public bool CheckPermission(string? guildId, MenuCommandType type, string commandName, InteractionContext context)
        => Check(guildId, MenuTypeValue(type), commandName, context);

    private static int MenuTypeValue(MenuCommandType type) => type is MenuCommandType.User or MenuCommandType.Message
        ? (int)type
        : throw new ArgumentOutOfRangeException(nameof(type), "A menu command is a user menu or a message menu.");

    /// <summary>
    /// The table key of a rule. Discord sends a slash command's name lowercase and trimmed, so a slash rule is kept
    /// under that form (a rule registered as "Ban " applies to /ban); a menu command's name is sent as registered, with
    /// its case and spaces, so it is kept as given.
    /// </summary>
    private static (int Type, string Name) Key(int type, string commandName)
        => type == SlashType ? (type, commandName.Trim().ToLowerInvariant()) : (type, commandName);

    private void Register(string guildId, int type, string commandName, Func<InteractionContext, bool> permissionCheck)
    {
        ArgumentNullException.ThrowIfNull(guildId);
        ArgumentNullException.ThrowIfNull(commandName);
        ArgumentNullException.ThrowIfNull(permissionCheck);

        var key = Key(type, commandName);

        while (true)
        {
            var commandRules = _guildRules.GetOrAdd(guildId, _ => new ConcurrentDictionary<(int Type, string Name), Func<InteractionContext, bool>[]>());

            // One lock per server for every change to its rules, so two rules added at once are both kept
            lock (commandRules)
            {
                commandRules[key] = commandRules.TryGetValue(key, out Func<InteractionContext, bool>[]? rules)
                    ? [.. rules, permissionCheck]
                    : [permissionCheck];
            }

            // ClearAllGuildRules removed this server's table meanwhile: add the rule to the new one instead
            if (_guildRules.TryGetValue(guildId, out var current) && ReferenceEquals(current, commandRules))
                break;
        }

        _logger.Log(LogLevel.Debug, $"Registered custom permission rule for command '{commandName}' (type {type}) in guild {guildId}");
    }

    private void Clear(string guildId, int type, string commandName)
    {
        ArgumentNullException.ThrowIfNull(guildId);
        ArgumentNullException.ThrowIfNull(commandName);

        var key = Key(type, commandName);

        if (_guildRules.TryGetValue(guildId, out var commandRules))
        {
            lock (commandRules)
            {
                commandRules.TryRemove(key, out _);
            }
            _logger.Log(LogLevel.Debug, $"Cleared custom permission rules for command '{commandName}' (type {type}) in guild {guildId}");
        }
    }

    private bool Check(string? guildId, int type, string commandName, InteractionContext context)
    {
        // Rules are per guild: an interaction outside a guild (DM, group chat, user-installed app) always passes
        if (guildId is null)
            return true;

        // No rules registered = allow
        if (!_guildRules.TryGetValue(guildId, out var commandRules))
            return true;

        // No rules for this command = allow. The array read here is never changed, so no lock is needed
        if (!commandRules.TryGetValue(Key(type, commandName), out Func<InteractionContext, bool>[]? rules))
            return true;

        // All rules must pass
        foreach (var rule in rules)
        {
            try
            {
                if (!rule(context))
                {
                    _logger.Log(LogLevel.Debug, $"Permission denied for command '{commandName}' (type {type}) in guild {guildId} for user {context.User?.Id}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"Error evaluating permission rule for command '{commandName}' (type {type}) in guild {guildId}: {ex.Message}", ex);
                // On error, deny permission for safety
                return false;
            }
        }

        return true;
    }
}

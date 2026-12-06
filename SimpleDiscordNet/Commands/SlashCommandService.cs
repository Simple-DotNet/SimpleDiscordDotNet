using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Rest;

namespace SimpleDiscordNet.Commands;

internal sealed class SlashCommandService(NativeLogger logger, CommandPermissionService? permissionService = null, RuntimeCommands? runtime = null)
{
    // New delegate-based storage populated by source generator at runtime
    private readonly Dictionary<string, CommandHandler> _ungrouped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, CommandHandler>> _grouped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, CommandHandler>>> _subGrouped = new(StringComparer.Ordinal);
    // Menu commands by kind and name, apart from slash commands: Discord keeps names per command type
    private readonly Dictionary<(MenuCommandType Type, string Name), CommandHandler> _menus = [];
    private readonly CommandPermissionService? _permissionService = permissionService;
    // Commands can be added while running (an app that loads more attribute code later), so the tables are guarded
    private readonly Lock _gate = new();

    public void RegisterGenerated(string? group, string name, CommandHandler handler)
    {
        lock (_gate) RegisterLocked(group, name, handler);
    }

    private void RegisterLocked(string? group, string name, CommandHandler handler)
    {
        if (string.IsNullOrWhiteSpace(group))
        {
            _ungrouped[name] = handler;
        }
        else
        {
            ref Dictionary<string, CommandHandler>? dict = ref CollectionsMarshal.GetValueRefOrAddDefault(_grouped, group, out _);
            dict ??= new Dictionary<string, CommandHandler>(StringComparer.Ordinal);
            dict[name] = handler;
        }
    }

    public void RegisterGenerated(string? group, string? subGroup, string name, CommandHandler handler)
    {
        lock (_gate) RegisterLocked(group, subGroup, name, handler);
    }

    private void RegisterLocked(string? group, string? subGroup, string name, CommandHandler handler)
    {
        if (string.IsNullOrWhiteSpace(subGroup))
        {
            RegisterLocked(group, name, handler);
            return;
        }

        if (string.IsNullOrWhiteSpace(group))
        {
            _ungrouped[name] = handler;
            return;
        }

        ref Dictionary<string, Dictionary<string, CommandHandler>>? groupDict = ref CollectionsMarshal.GetValueRefOrAddDefault(_subGrouped, group, out _);
        groupDict ??= new Dictionary<string, Dictionary<string, CommandHandler>>(StringComparer.Ordinal);
        if (!groupDict.TryGetValue(subGroup, out Dictionary<string, CommandHandler>? subDict))
        {
            subDict = new Dictionary<string, CommandHandler>(StringComparer.Ordinal);
            groupDict[subGroup] = subDict;
        }
        subDict[name] = handler;
    }

    /// <summary>Removes a manifest's handlers (a plugin was unloaded). Only entries that are still that manifest's are removed.</summary>
    public void UnregisterGeneratedManifest(IGeneratedManifest manifest)
    {
        lock (_gate)
        {
            RemoveSame(_ungrouped, manifest.Ungrouped);
            foreach (((MenuCommandType Type, string Name) key, CommandHandler handler) in manifest.Menus)
            {
                if (_menus.TryGetValue(key, out CommandHandler? current) && ReferenceEquals(current, handler)) _menus.Remove(key);
            }
            foreach ((string group, IReadOnlyDictionary<string, CommandHandler> subs) in manifest.Grouped)
            {
                if (!_grouped.TryGetValue(group, out Dictionary<string, CommandHandler>? inner)) continue;
                RemoveSame(inner, subs);
                if (inner.Count == 0) _grouped.Remove(group);
            }
            foreach ((string group, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>> subGroups) in manifest.SubGrouped)
            {
                if (!_subGrouped.TryGetValue(group, out Dictionary<string, Dictionary<string, CommandHandler>>? groupDict)) continue;
                foreach ((string subGroup, IReadOnlyDictionary<string, CommandHandler> subs) in subGroups)
                {
                    if (!groupDict.TryGetValue(subGroup, out Dictionary<string, CommandHandler>? inner)) continue;
                    RemoveSame(inner, subs);
                    if (inner.Count == 0) groupDict.Remove(subGroup);
                }
                if (groupDict.Count == 0) _subGrouped.Remove(group);
            }
        }
    }

    /// <summary>Removes entries that are still the very same handler, so a newer load with the same names stays.</summary>
    private static void RemoveSame(Dictionary<string, CommandHandler> table, IReadOnlyDictionary<string, CommandHandler> removed)
    {
        foreach ((string key, CommandHandler handler) in removed)
        {
            if (table.TryGetValue(key, out CommandHandler? current) && ReferenceEquals(current, handler)) table.Remove(key);
        }
    }

    /// <summary>True if a top-level command without a group has a handler.</summary>
    internal bool HasUngrouped(string name)
    {
        lock (_gate) return _ungrouped.ContainsKey(name);
    }

    public void RegisterGeneratedManifest(IGeneratedManifest manifest)
    {
        lock (_gate) RegisterManifestLocked(manifest);
    }

    private void RegisterManifestLocked(IGeneratedManifest manifest)
    {
        foreach (var kv in manifest.Ungrouped)
            _ungrouped[kv.Key] = kv.Value;
        foreach (var kv in manifest.Menus)
            _menus[kv.Key] = kv.Value;
        foreach (var grp in manifest.Grouped)
        {
            if (!_grouped.TryGetValue(grp.Key, out Dictionary<string, CommandHandler>? inner))
            {
                inner = new Dictionary<string, CommandHandler>(StringComparer.Ordinal);
                _grouped[grp.Key] = inner;
            }
            foreach ((string key, CommandHandler value) in grp.Value)
                inner[key] = value;
        }
        foreach (var grp in manifest.SubGrouped)
        {
            if (!_subGrouped.TryGetValue(grp.Key, out Dictionary<string, Dictionary<string, CommandHandler>>? groupDict))
            {
                groupDict = new Dictionary<string, Dictionary<string, CommandHandler>>(StringComparer.Ordinal);
                _subGrouped[grp.Key] = groupDict;
            }

            foreach (var subGroup in grp.Value)
            {
                if (!groupDict.TryGetValue(subGroup.Key, out Dictionary<string, CommandHandler>? subDict))
                {
                    subDict = new Dictionary<string, CommandHandler>(StringComparer.Ordinal);
                    groupDict[subGroup.Key] = subDict;
                }

                foreach ((string key, CommandHandler value) in subGroup.Value)
                    subDict[key] = value;
            }
        }
    }

    public static ApplicationCommandDefinition[] GetDefinitions(ApplicationCommandDefinition[]? fromGenerator) => fromGenerator ?? [];

    /// <summary>The private reply when no handler is found. It doesn't repeat what the user sent.</summary>
    internal const string NotFoundMessage = "❌ This command isn't available right now.";

    /// <summary>
    /// The handler that runs for the interaction's command, found by the command's type and path: handlers added while
    /// running first (the server's own, then those for every server), then attribute handlers. Autocomplete uses this
    /// to run the same command's checks, however the command was registered.
    /// </summary>
    internal bool TryFind(string? guildId, ApplicationCommandData data, [MaybeNullWhen(false)] out CommandHandler handler)
    {
        if (runtime is not null && !runtime.IsEmpty && runtime.TryGetCommand(guildId, data, out handler))
            return true;

        string top = data.Name;
        string? group = data.SubcommandGroup;
        string? sub = data.Subcommand;
        CommandHandler? found = null;
        lock (_gate)
        {
            if (RuntimeCommands.MenuType(data) is { } menu)
            {
                _menus.TryGetValue((menu, top), out found);
            }
            else if (group is not null && sub is not null)
            {
                if (_subGrouped.TryGetValue(top, out Dictionary<string, Dictionary<string, CommandHandler>>? groupDict) &&
                    groupDict.TryGetValue(group, out Dictionary<string, CommandHandler>? subDict))
                    subDict.TryGetValue(sub, out found);
            }
            else if (sub is not null)
            {
                if (_grouped.TryGetValue(top, out Dictionary<string, CommandHandler>? dict)) dict.TryGetValue(sub, out found);
            }
            else
            {
                _ungrouped.TryGetValue(top, out found);
            }
        }
        handler = found;
        return found is not null;
    }

    public async Task HandleAsync(InteractionCreateEvent e, RestClient rest, CancellationToken ct)
    {
        if (e.Data is not { } data)
        {
            logger.Log(LogLevel.Warning, "Interaction missing command data.");
            return;
        }

        string top = data.Name;
        string? group = data.SubcommandGroup;
        string? sub = data.Subcommand;

        if (TryFind(e.GuildId, data, out CommandHandler? found))
        {
            await InvokeGeneratedAsync(found, e, rest, ct, top, sub, sub is null ? null : group).ConfigureAwait(false);
            return;
        }

        string path = group is null
            ? (sub is null ? top : $"{top}/{sub}")
            : $"{top}/{group}/{sub}";
        logger.Log(LogLevel.Warning, $"No generated handler found for command '{LogText.Body(path)}' (type {data.CommandType.ToString(System.Globalization.CultureInfo.InvariantCulture)}). Ensure the source generator is referenced and attributes are correct.");

        // Send error response to Discord so it doesn't timeout. The reply doesn't repeat the command's name: the log has it
        try
        {
            InteractionContext ctx = new InteractionContext(rest, e);
            await ctx.RespondAsync(NotFoundMessage, null, true, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Log(LogLevel.Error, $"Failed to send error response for missing handler: {ex.Message}", ex);
        }
    }

    private async Task InvokeGeneratedAsync(CommandHandler handler, InteractionCreateEvent e, RestClient rest, CancellationToken ct, string top, string? sub, string? group)
    {
        InteractionContext? ctx = null;
        bool deferred = false;
        try
        {
            ctx = new InteractionContext(rest, e) { Logger = logger };

            // Check custom runtime permissions before execution. Rules are kept per command type, like the commands
            // themselves: a slash command's rules don't apply to a menu command of the same name
            if (_permissionService is not null)
            {
                bool hasPermission = e.Data?.CommandType is 2 or 3
                    ? _permissionService.CheckPermission(e.GuildId, (MenuCommandType)e.Data.CommandType, top, ctx)
                    : _permissionService.CheckPermission(e.GuildId, top, ctx);
                if (!hasPermission)
                {
                    logger.Log(LogLevel.Debug, $"User {e.Member?.User?.Id ?? e.Author?.Id} denied permission for command '{top}' in guild {e.GuildId}");
                    await ctx.RespondAsync("❌ You don't have permission to use this command in this server.", null, true, ct: ct).ConfigureAwait(false);
                    return;
                }
            }

            // A check that has to wait (one that calls Discord) defers first, so the interaction keeps within Discord's
            // 3 seconds for a first answer; a failure message then replaces the "thinking" message
            InteractionContext deferring = ctx;
            Func<Task>? deferFirst = handler.AutoDefer ? () => deferring.DeferAsync(ephemeral: handler.DeferEphemeral, ct) : null;
            if (!await CommandChecks.PassAsync(handler.Checks, ctx, ct, deferFirst).ConfigureAwait(false))
                return;

            if (handler.AutoDefer)
            {
                await ctx.DeferAsync(ephemeral: handler.DeferEphemeral, ct).ConfigureAwait(false);
                deferred = true;
            }
            await handler.Invoke(ctx, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            string path = group is null
                ? (sub is null ? top : $"{top}/{sub}")
                : $"{top}/{group}/{sub}";
            logger.Log(LogLevel.Error, $"Error executing slash command '{path}': {ex.Message}", ex);

            // Send error response to Discord so user knows something went wrong
            if (ctx is not null && !await CommandErrorHandlers.TryHandleAsync(ctx, ex, logger, handler.Owner).ConfigureAwait(false))
            {
                try
                {
                    if (deferred || ctx.Acknowledged)
                    {
                        // Deferred, or the handler already answered: the message replaces a "thinking" message that has
                        // no answer yet (deleted and sent privately after a public deferral), otherwise it is a followup
                        await ctx.FollowupAsync($"❌ An error occurred while executing the command.", null, true, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // Send immediate error response
                        await ctx.RespondAsync($"❌ An error occurred while executing the command.", null, true, ct: ct).ConfigureAwait(false);
                    }
                }
                catch (Exception responseEx)
                {
                    logger.Log(LogLevel.Error, $"Failed to send error response to user: {responseEx.Message}", responseEx);
                }
            }
        }
    }

    // All reflection-based utilities removed for pure source-generator mode
}

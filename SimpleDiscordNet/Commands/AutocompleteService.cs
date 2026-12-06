using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Rest;

namespace SimpleDiscordNet.Commands;

/// <param name="logger">Where failures are logged.</param>
/// <param name="runtime">Autocomplete handlers added while running.</param>
/// <param name="commands">The bot's commands, so suggestions follow the checks of the command that would run, however it
/// was registered (attributes or Map*, in any assembly).</param>
/// <param name="permissionService">The bot's runtime permission rules (bot.Permissions), which suggestions follow too.</param>
internal sealed class AutocompleteService(NativeLogger logger, RuntimeCommands? runtime = null, SlashCommandService? commands = null, CommandPermissionService? permissionService = null)
{
    // Concurrent: handlers can be added while running
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AutocompleteHandler> _handlers = new(StringComparer.Ordinal);

    public void UnregisterGenerated(IGeneratedManifest manifest)
    {
        foreach ((string key, AutocompleteHandler handler) in manifest.AutocompleteHandlers)
            _handlers.TryRemove(new KeyValuePair<string, AutocompleteHandler>(key, handler));
    }

    public void RegisterGenerated(IGeneratedManifest manifest)
    {
        foreach ((string key, AutocompleteHandler handler) in manifest.AutocompleteHandlers)
            _handlers[key] = handler;
    }

    public async Task HandleAsync(InteractionCreateEvent e, RestClient rest, CancellationToken ct)
    {
        if (e.Data is not { } data || data.Name is null)
        {
            logger.Log(LogLevel.Warning, "Autocomplete interaction missing command data.");
            return;
        }

        string? focusedOption = FindFocusedOption(data.Options);
        if (focusedOption is null)
        {
            logger.Log(LogLevel.Debug, "Could not determine focused option for autocomplete.");
            await SendEmptyChoicesAsync(e, rest, ct).ConfigureAwait(false);
            return;
        }

        string key = data.SubcommandGroup is not null && data.Subcommand is not null
            ? $"{data.Name}:{data.SubcommandGroup}:{data.Subcommand}:{focusedOption}"
            : data.SubcommandGroup is not null
                ? $"{data.Name}:{data.SubcommandGroup}:{focusedOption}"
                : data.Subcommand is not null
                    ? $"{data.Name}:{data.Subcommand}:{focusedOption}"
                    : $"{data.Name}:{focusedOption}";
        AutocompleteHandler? handler = null;
        if (runtime is not null && !runtime.IsEmpty && runtime.TryGetAutocomplete(e.GuildId, key, out AutocompleteHandler? mapped))
            handler = mapped;
        if (handler is null && !_handlers.TryGetValue(key, out handler))
        {
            logger.Log(LogLevel.Debug, $"No autocomplete handler found for '{LogText.Body(key)}'");
            await SendEmptyChoicesAsync(e, rest, ct).ConfigureAwait(false);
            return;
        }

        // The checks of the command that would run for this interaction, found the way the command itself is: a
        // command mapped while running or one from attributes, in this assembly or another
        IReadOnlyList<CommandCheck>? commandChecks = null;
        if (commands is not null)
        {
            if (commands.TryFind(e.GuildId, data, out CommandHandler? command)) commandChecks = command.Checks;
        }
        else if (runtime is not null && runtime.TryGetCommand(e.GuildId, data, out CommandHandler? command))
        {
            commandChecks = command.Checks;
        }

        try
        {
            InteractionContext ctx = new(rest, e) { Logger = logger };
            // Suggestions only for those who may use the command; a refusal sends none, without a message. The runtime
            // permission rules for the command come first, as they do when the command runs
            if ((permissionService is not null && !permissionService.CheckPermission(e.GuildId, data.Name, ctx))
                || !await CommandChecks.PassQuietlyAsync(handler.Checks, ctx, ct, skipCooldowns: true).ConfigureAwait(false)
                || !await CommandChecks.PassQuietlyAsync(commandChecks, ctx, ct, skipCooldowns: true).ConfigureAwait(false))
            {
                await SendEmptyChoicesAsync(e, rest, ct).ConfigureAwait(false);
                return;
            }
            var choices = await handler.Invoke(ctx, ct).ConfigureAwait(false);
            await SendChoicesAsync(e, choices, rest, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Log(LogLevel.Error, $"Error executing autocomplete handler for '{key}': {ex.Message}", ex);
            try { await SendEmptyChoicesAsync(e, rest, ct).ConfigureAwait(false); }
            catch { /* ignore send failures */ }
        }
    }

    /// <summary>Discord's limit for an autocomplete reply: "max of 25 choices".</summary>
    internal const int MaxChoices = 25;

    /// <summary>The first 25 choices, without reading further than that from a long or endless sequence.</summary>
    internal static CommandChoice[] Limit(IEnumerable<CommandChoice> choices) => choices.Take(MaxChoices).ToArray();

    private static async Task SendChoicesAsync(InteractionCreateEvent e, IEnumerable<CommandChoice> choices, RestClient rest, CancellationToken ct)
    {
        var payload = new AutocompleteResponsePayload(Limit(choices));
        await rest.PostInteractionCallbackAsync(e.Id, e.Token, payload, ct).ConfigureAwait(false);
    }

    private static async Task SendEmptyChoicesAsync(InteractionCreateEvent e, RestClient rest, CancellationToken ct)
    {
        var payload = new AutocompleteResponsePayload([]);
        await rest.PostInteractionCallbackAsync(e.Id, e.Token, payload, ct).ConfigureAwait(false);
    }

    private static string? FindFocusedOption(IReadOnlyList<InteractionOption>? options)
    {
        if (options is not { Count: > 0 })
            return null;

        foreach (InteractionOption opt in options)
        {
            if (opt.Focused is true)
                return opt.Name;

            if (opt.Options is { Count: > 0 })
            {
                string? nested = FindFocusedOption(opt.Options);
                if (nested is not null)
                    return nested;
            }
        }

        return null;
    }
}

internal sealed class AutocompleteResponsePayload
{
    public int type { get; } = 8;
    public AutocompleteResponseData data { get; }
    public AutocompleteResponsePayload(CommandChoice[] choices) { data = new AutocompleteResponseData { choices = choices }; }
}

internal sealed class AutocompleteResponseData
{
    public CommandChoice[] choices { get; init; } = [];
}

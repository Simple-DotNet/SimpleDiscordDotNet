using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Rest;

namespace SimpleDiscordNet.Commands;

internal sealed class ComponentService
{
    private readonly NativeLogger _logger;
    // Delegate-based handlers populated by generator
    // Replaced whole when handlers are added while running, so a lookup never sees it half changed
    private ComponentHandler[] _generated = [];
    private readonly Lock _gate = new();

    private readonly RuntimeCommands? _runtime;

    public ComponentService(NativeLogger logger, RuntimeCommands? runtime = null)
    {
        _logger = logger;
        _runtime = runtime;
    }

    public void UnregisterGenerated(IReadOnlyList<ComponentHandler> handlers)
    {
        lock (_gate) Volatile.Write(ref _generated, [.. _generated.Where(h => !handlers.Contains(h))]);
    }

    public void RegisterGenerated(ComponentHandler handler)
    {
        lock (_gate) Volatile.Write(ref _generated, [.. _generated, handler]);
    }

    /// <summary>
    /// True if this bot handles the custom ID in that server: a button of a session this bot (<paramref name="rest"/>,
    /// its REST client) has open, a mapped handler or an attribute handler. A session button of another bot, such as
    /// a hosted client's, isn't claimed.
    /// </summary>
    public bool Handles(string? guildId, string customId, RestClient rest)
        => InteractiveSessions.IsOpenFor(rest, customId) || Find(guildId, customId, modal: false, componentType: null, out _) is not null;

    /// <summary>
    /// The handler for a custom ID. Handlers added while running come first (the server's own, then those for every
    /// server); then an exact attribute ID wins, otherwise the match with the most fixed text. Attribute handlers
    /// only match the kind of interaction they are for (<see cref="ComponentHandler.Takes"/>): a [ButtonHandler] only a
    /// button, a [ModalHandler] only a submitted modal. With neither <paramref name="modal"/> nor
    /// <paramref name="componentType"/>, any kind matches.
    /// </summary>
    private ComponentHandler? Find(string? guildId, string customId, bool modal, int? componentType, out Dictionary<string, string>? idValues)
    {
        // An exact ID wins. Otherwise the match with the most fixed text wins, to avoid ambiguity
        ComponentHandler? gmatch = null;
        idValues = null;
        int bestLength = -1;
        // Handlers added while running come first: the server's own, then those for every server
        if (_runtime is not null && !_runtime.IsEmpty && _runtime.TryGetComponent(guildId, customId, out ComponentHandler? mapped))
            gmatch = mapped;
        foreach (ComponentHandler h in gmatch is null ? Volatile.Read(ref _generated) : [])
        {
            if (!h.Takes(modal, componentType)) continue;
            if (h.Template is { } template)
            {
                if (template.LiteralLength > bestLength && template.Match(customId) is { } values)
                {
                    gmatch = h;
                    idValues = values;
                    bestLength = template.LiteralLength;
                }
                continue;
            }

            if (!h.Prefix && string.Equals(h.Id, customId, StringComparison.Ordinal))
            {
                gmatch = h;
                idValues = null;
                break;
            }
            if (h.Prefix && customId.StartsWith(h.Id, StringComparison.Ordinal) && h.Id.Length > bestLength)
            {
                gmatch = h;
                idValues = null;
                bestLength = h.Id.Length;
            }
        }
        return gmatch;
    }

    /// <summary>
    /// The automatic deferral for a component or submitted modal. A button or menu defers as an update of its message
    /// (type 6), or with a private "thinking" reply (type 5) for an [Ephemeral] handler. A form opened from a message's
    /// button or menu defers like that button (type 6), so UpdateMessageAsync still edits the message; a form opened
    /// from a command, or an [Ephemeral] handler, gets a "thinking" reply (type 5). Calling it again does nothing.
    /// </summary>
    private static Task DeferAsync(InteractionCreateEvent e, ComponentHandler handler, InteractionContext ctx, CancellationToken ct)
    {
        bool update = e.Type == InteractionType.MessageComponent ? !handler.DeferEphemeral : e.Modal?.MessageId is not null && !handler.DeferEphemeral;
        return update ? ctx.DeferUpdateAsync(ct) : ctx.DeferAsync(ephemeral: handler.DeferEphemeral, ct);
    }

    /// <summary>The private reply when no handler is found. It doesn't repeat the custom ID the client sent.</summary>
    internal const string NotFoundMessage = "❌ This isn't available any more.";

    public async Task HandleAsync(InteractionCreateEvent e, RestClient rest, CancellationToken ct)
    {
        // Determine custom_id based on interaction type
        string? customId = e.Type switch
        {
            InteractionType.MessageComponent => e.Component?.CustomId,
            InteractionType.ModalSubmit => e.Modal?.CustomId,
            _ => null
        };
        if (string.IsNullOrEmpty(customId))
            return;

        // Buttons from ConfirmAsync, ChooseAsync and PaginateAsync go to the code waiting for them
        if (InteractiveSessions.IsSessionButton(customId))
        {
            InteractionContext click = new(rest, e);
            if (!InteractiveSessions.TryDeliver(rest, customId, click))
            {
                await click.RespondAsync(InteractiveSessions.ExpiredMessage, null, true, ct: ct).ConfigureAwait(false);
            }
            return;
        }

        bool modal = e.Type == InteractionType.ModalSubmit;
        ComponentHandler? gmatch = Find(e.GuildId, customId, modal, modal ? null : e.Component?.ComponentType, out Dictionary<string, string>? idValues);
        if (gmatch is not null)
        {
            InteractionContext? ctx = null;
            bool deferred = false;
            try
            {
                ctx = new InteractionContext(rest, e) { IdValues = idValues, Logger = _logger };
                InteractionContext deferring = ctx;
                ComponentHandler matched = gmatch;

                // A check that has to wait (one that calls Discord) defers first, to keep within Discord's 3 seconds
                Func<Task>? deferFirst = gmatch.AutoDefer ? () => DeferAsync(e, matched, deferring, ct) : null;
                if (!await CommandChecks.PassAsync(gmatch.Checks, ctx, ct, deferFirst).ConfigureAwait(false))
                    return;

                if (gmatch.AutoDefer && e.Type is InteractionType.MessageComponent or InteractionType.ModalSubmit)
                {
                    await DeferAsync(e, gmatch, ctx, ct).ConfigureAwait(false);
                    deferred = true;
                }
                await gmatch.Invoke(ctx, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"Error executing component handler for '{LogText.Body(customId)}': {ex.Message}", ex);

                // Send error response to Discord so user knows something went wrong
                if (ctx is not null && !await CommandErrorHandlers.TryHandleAsync(ctx, ex, _logger, gmatch.Owner).ConfigureAwait(false))
                {
                    try
                    {
                        if (deferred || ctx.Acknowledged)
                        {
                            // Deferred, or the handler already answered: a second answer goes as a followup
                            await ctx.FollowupAsync($"❌ An error occurred while handling this interaction.", null, true, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            // Send immediate error response
                            await ctx.RespondAsync($"❌ An error occurred while handling this interaction.", null, true, ct: ct).ConfigureAwait(false);
                        }
                    }
                    catch (Exception responseEx)
                    {
                        _logger.Log(LogLevel.Error, $"Failed to send error response to user: {responseEx.Message}", responseEx);
                    }
                }
            }
            return;
        }

        _logger.Log(LogLevel.Debug, $"No generated component handler found for custom_id '{LogText.Body(customId)}'. Ensure the source generator is referenced and attributes are correct.");

        // Send error response to Discord so it doesn't timeout. The reply doesn't repeat the custom ID: the log has it
        try
        {
            InteractionContext ctx = new InteractionContext(rest, e);
            await ctx.RespondAsync(NotFoundMessage, null, true, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, $"Failed to send error response for missing component handler: {ex.Message}", ex);
        }
    }
}

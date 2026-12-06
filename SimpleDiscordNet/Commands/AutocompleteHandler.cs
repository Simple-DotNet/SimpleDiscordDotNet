using SimpleDiscordNet.Models;

namespace SimpleDiscordNet.Commands;

/// <param name="Invoke">Returns the suggestions</param>
/// <param name="Checks">Checks of the autocomplete method itself that must pass first. A failed check sends no suggestions
/// and no message. A cooldown check among them is left out, so typing doesn't use up a cooldown. The command's own checks
/// (such as its [RequireOwner] or [RequirePermissions]) and the bot's runtime permission rules for the command are run
/// as well, also without [Cooldown]: the bot finds the command that would run for the interaction, however it was
/// registered.</param>
public sealed record AutocompleteHandler(Func<InteractionContext, CancellationToken, ValueTask<IEnumerable<CommandChoice>>> Invoke, IReadOnlyList<CommandCheck>? Checks = null);

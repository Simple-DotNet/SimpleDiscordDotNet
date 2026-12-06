namespace SimpleDiscordNet.Commands;

/// <summary>
/// Disables automatic deferral for the interaction handler.
/// Apply to slash command, menu command, component and [ModalHandler] methods, or classes to take manual control of the interaction response.
///
/// When applied to a class (e.g., SlashCommandGroup), all methods in that class will not auto-defer.
///
/// Default behavior (without this attribute): automatic deferral is ENABLED. Commands, and modals opened from a command,
/// get a "thinking" reply (private with [Ephemeral]). Buttons, select menus, and modals opened from a message's button
/// or select menu get a deferred update of that message (a private "thinking" reply with [Ephemeral]).
/// Use [NoDefer] to disable auto-defer and manually control responses using:
/// - <see cref="InteractionContext.DeferResponseAsync(bool, System.Threading.CancellationToken)"/> for slash commands and modals
/// - <see cref="InteractionContext.DeferUpdateAsync(System.Threading.CancellationToken)"/> for components
/// - <see cref="InteractionContext.RespondAsync(string, EmbedBuilder?, bool, string?, ReadOnlyMemory{byte}?, System.Threading.CancellationToken)"/> for immediate responses
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class NoDeferAttribute : Attribute
{
}

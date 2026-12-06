namespace SimpleDiscordNet.Commands;

/// <summary>
/// Marks a command handler to use ephemeral (private) responses.
/// When auto-defer is enabled, the defer will use ephemeral: true (for commands, buttons, select menus and submitted
/// modals alike).
/// After that private deferral, RespondAsync always answers privately. The first answer, from RespondAsync or
/// FollowupAsync, replaces the private "thinking" message, so it stays private too. Later FollowupAsync calls are
/// private by default; pass ephemeral: false to send one publicly.
///
/// Can be applied to individual methods or entire classes.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class EphemeralAttribute : Attribute
{
}

namespace SimpleDiscordNet.Commands;

/// <param name="Id">The custom_id to match, exactly, by prefix, or as a template such as "vote:{pollId}"</param>
/// <param name="Prefix">Whether <paramref name="Id"/> is a prefix</param>
/// <param name="HasContext">Whether the handler takes an InteractionContext</param>
/// <param name="AutoDefer">Whether to defer before running the handler</param>
/// <param name="DeferEphemeral">Whether the deferred reply is private</param>
/// <param name="Invoke">Runs the handler</param>
/// <param name="Checks">Checks that must pass first, from attributes such as [Cooldown]</param>
/// <param name="Template">The template <paramref name="Id"/> is, if it has named parts</param>
/// <param name="ComponentType">Only interactions from this kind of component match ([ButtonHandler] and the like); null for any</param>
/// <param name="ModalOnly">True for a [ModalHandler]: only a submitted modal matches, never a button or menu with the same ID</param>
public sealed record ComponentHandler(
    string Id,
    bool Prefix,
    bool HasContext,
    bool AutoDefer,
    bool DeferEphemeral,
    Func<InteractionContext, CancellationToken, ValueTask> Invoke,
    IReadOnlyList<CommandCheck>? Checks = null,
    ComponentIdTemplate? Template = null,
    Primitives.ComponentType? ComponentType = null,
    bool ModalOnly = false)
{
    /// <summary>
    /// The assembly the handler's code is in; generated code sets it. Its own [OnCommandError] handler may handle
    /// this handler's errors even when the bot doesn't trust the assembly. Null for handlers mapped in code.
    /// </summary>
    public System.Reflection.Assembly? Owner { get; init; }

    /// <summary>
    /// True if the handler takes an interaction of this kind: a submitted modal (<paramref name="modal"/>), or a
    /// component of <paramref name="componentType"/>. Null for both, as when only the ID is known, matches any handler.
    /// </summary>
    internal bool Takes(bool modal, int? componentType)
    {
        if (modal) return ComponentType is null;
        if (componentType is null) return true;
        return !ModalOnly && (ComponentType is null || (int)ComponentType.Value == componentType.Value);
    }
}

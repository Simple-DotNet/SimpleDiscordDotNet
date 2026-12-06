using System.Reflection;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// Base for attributes on events only the app that owns the bot may see: raw gateway events, shard connections,
/// session-start limits, statistics warnings, server traffic stages and message queue stops. A method with one of
/// these runs only if it is in the app's own assembly (the entry assembly) or one the app trusts with
/// builder.TrustAssembly(...). Anywhere else, such as a plugin loaded by a hosted client, it never runs.
/// The method may take the bot (DiscordBot), the event's data, both in that order, or nothing.
/// Only the library defines these attributes: the source generator knows each one's event.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public abstract class OwnerEventAttribute : Attribute
{
    private protected OwnerEventAttribute() { }
}

/// <summary>
/// Runs for every gateway event as Discord sent it, or only for one name. Handlers run one at a time, in order.
/// Example: [OnRawEvent("MESSAGE_CREATE")] static void Seen(RawGatewayEvent e) { ... }
/// </summary>
public sealed class OnRawEventAttribute(string? name = null) : OwnerEventAttribute
{
    /// <summary>The dispatch name to run for, for example MESSAGE_CREATE; null for all.</summary>
    public string? Name { get; } = name;
}

/// <summary>Runs when a shard connects (READY). Data: ShardConnectionEvent.</summary>
public sealed class OnShardConnectedAttribute : OwnerEventAttribute;

/// <summary>Runs when a shard loses its connection; the library reconnects by itself. Data: ShardConnectionEvent.</summary>
public sealed class OnShardDisconnectedAttribute : OwnerEventAttribute;

/// <summary>Runs when a shard picks up its session again after a brief disconnect. Data: ShardConnectionEvent.</summary>
public sealed class OnShardResumedAttribute : OwnerEventAttribute;

/// <summary>Runs when the bot token's fresh gateway logins run low. Data: SessionStartsLowEvent.</summary>
public sealed class OnSessionStartsLowAttribute : OwnerEventAttribute;

/// <summary>Runs when a statistics warning is raised. Data: StatisticsWarning.</summary>
public sealed class OnStatisticsWarningAttribute : OwnerEventAttribute;

/// <summary>Runs when a busy server's traffic stage changes. Data: ServerStageChangedEvent.</summary>
public sealed class OnServerStageChangedAttribute : OwnerEventAttribute;

/// <summary>Runs when a message queue stops. Data: MessageQueueStoppedEvent.</summary>
public sealed class OnMessageQueueStoppedAttribute : OwnerEventAttribute;

/// <summary>The owner-only events attribute code can handle.</summary>
public enum OwnerEventKind
{
    RawEvent,
    ShardConnected,
    ShardDisconnected,
    ShardResumed,
    SessionStartsLow,
    StatisticsWarning,
    ServerStageChanged,
    MessageQueueStopped
}

/// <summary>One owner-only handler in an <see cref="IOwnerEventProvider"/>: its event, the dispatch name for raw events, and the code.</summary>
public sealed class OwnerEventDefinition(OwnerEventKind kind, string? filter, Func<DiscordBot, object, ValueTask> invoke)
{
    public OwnerEventKind Kind { get; } = kind;

    /// <summary>For RawEvent: the dispatch name to run for, such as MESSAGE_CREATE; null for all.</summary>
    public string? Filter { get; } = filter;

    public Func<DiscordBot, object, ValueTask> Invoke { get; } = invoke ?? throw new ArgumentNullException(nameof(invoke));
}

/// <summary>
/// The owner-only handlers of one assembly. The source generator writes one, as an internal sealed class, in each
/// assembly with owner-only attributes and registers it with <see cref="OwnerEventRegistry.Register"/>.
/// </summary>
public interface IOwnerEventProvider
{
    IReadOnlyList<OwnerEventDefinition> OwnerEvents { get; }
}

/// <summary>One owner-only handler, as registered. Forgotten when its assembly's commands are removed.</summary>
internal sealed class OwnerEventHandler(Assembly assembly, OwnerEventKind kind, string? filter, Func<DiscordBot, object, ValueTask> invoke)
{
    private Func<DiscordBot, object, ValueTask>? _invoke = invoke;

    /// <summary>The assembly the handler's code is in, which decides whether a bot runs it.</summary>
    public Assembly Assembly { get; } = assembly;

    public OwnerEventKind Kind { get; } = kind;

    public string? Filter { get; } = filter;

    /// <summary>True once its assembly was removed (OwnerEventRegistry.Forget): it no longer runs.</summary>
    public bool Forgotten => Volatile.Read(ref _invoke) is null;

    /// <summary>Runs the handler; does nothing once forgotten.</summary>
    public ValueTask Invoke(DiscordBot bot, object e) => Volatile.Read(ref _invoke) is { } invoke ? invoke(bot, e) : ValueTask.CompletedTask;

    /// <summary>Stops it running and lets go of its code.</summary>
    internal void Forget() => Volatile.Write(ref _invoke, null);
}

/// <summary>
/// Where generated code lists owner-only handlers. It holds code only, never event data: each bot decides which
/// handlers it runs (only those from its owner's assemblies) and passes them its own events.
/// A handler's assembly is the assembly of the provider object's own type, which ordinary code can't fake: an object
/// whose type is in the app's assembly runs the app's code. A provider type is registered once. This is a guard for
/// ordinary code, not a sandbox: code in the same process can reach anything through reflection.
/// </summary>
public static class OwnerEventRegistry
{
    private static readonly Lock Gate = new();
    private static OwnerEventHandler[] s_handlers = [];
    private static readonly HashSet<Type> s_providers = [];
    private static Action<OwnerEventHandler>? s_added;

    /// <summary>
    /// Raised outside the lock for each handler registered after the subscriber subscribed (code loaded while
    /// running). Prefer <see cref="Subscribe"/>, which also returns the handlers registered before, with none missed
    /// and none given twice.
    /// </summary>
    internal static event Action<OwnerEventHandler>? Added
    {
        add { lock (Gate) s_added += value; }
        remove { lock (Gate) s_added -= value; }
    }

    /// <summary>
    /// Registers the provider's handlers, with the provider's own assembly. Called by generated code. A provider type
    /// already registered is skipped, so passing another assembly's provider again only repeats nothing.
    /// </summary>
    public static void Register(IOwnerEventProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Type type = provider.GetType();
        Assembly assembly = type.Assembly;
        List<OwnerEventHandler> added = [];
        foreach (OwnerEventDefinition definition in provider.OwnerEvents ?? [])
        {
            if (definition is not null) added.Add(new OwnerEventHandler(assembly, definition.Kind, definition.Filter, definition.Invoke));
        }

        Action<OwnerEventHandler>? subscribers;
        lock (Gate)
        {
            if (!s_providers.Add(type)) return;
            s_handlers = [.. s_handlers, .. added];
            // Taken with the list: a bot that subscribes after this sees these handlers in its snapshot, and one that
            // subscribed before gets them here; never both
            subscribers = s_added;
        }
        if (subscribers is null) return;
        foreach (OwnerEventHandler handler in added) subscribers(handler);
    }

    internal static OwnerEventHandler[] Handlers => Volatile.Read(ref s_handlers);

    /// <summary>
    /// Subscribes to handlers registered from now on and returns those registered before, in one step, so a handler
    /// registered meanwhile is in exactly one of the two.
    /// </summary>
    internal static OwnerEventHandler[] Subscribe(Action<OwnerEventHandler> added)
    {
        ArgumentNullException.ThrowIfNull(added);
        lock (Gate)
        {
            s_added += added;
            return s_handlers;
        }
    }

    internal static void Unsubscribe(Action<OwnerEventHandler> added)
    {
        lock (Gate) s_added -= added;
    }

    /// <summary>
    /// Removes the handlers one assembly registered, such as a plugin being unloaded (bot.RemoveCommands): they stop
    /// running on every bot, even where a bot attached them, and the registry no longer holds the assembly's code.
    /// Returns how many were removed.
    /// </summary>
    internal static int Forget(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        OwnerEventHandler[] removed;
        lock (Gate)
        {
            removed = Array.FindAll(s_handlers, h => h.Assembly == assembly);
            if (removed.Length > 0) s_handlers = Array.FindAll(s_handlers, h => h.Assembly != assembly);
            s_providers.RemoveWhere(t => t.Assembly == assembly);
        }
        foreach (OwnerEventHandler handler in removed) handler.Forget();
        return removed.Length;
    }
}

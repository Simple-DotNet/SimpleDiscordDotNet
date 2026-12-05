using System.Reflection;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// Base for attributes on events only the app that owns the bot may see: raw gateway events, shard connections,
/// session-start limits, statistics warnings, server traffic stages and message queue stops. A method with one of
/// these runs only if it is in the app's own assembly (the entry assembly) or one the app trusts with
/// builder.TrustAssembly(...). Anywhere else, such as a plugin loaded by a hosted client, it never runs.
/// The method may take the bot (DiscordBot), the event's data, both in that order, or nothing.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public abstract class OwnerEventAttribute : Attribute;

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

/// <summary>One owner-only handler, as generated code registered it.</summary>
internal sealed record OwnerEventHandler(Assembly Assembly, OwnerEventKind Kind, string? Filter, Func<DiscordBot, object, ValueTask> Invoke);

/// <summary>
/// Where generated code lists owner-only handlers. It holds code only, never event data: each bot decides which
/// handlers it runs (only those from its owner's assemblies) and passes them its own events. This is a guard for
/// ordinary code, not a sandbox: code in the same process can reach anything through reflection.
/// </summary>
public static class OwnerEventRegistry
{
    private static readonly Lock Gate = new();
    private static OwnerEventHandler[] s_handlers = [];

    /// <summary>Raised outside the lock when a handler is registered after bots were built (code loaded while running).</summary>
    internal static event Action<OwnerEventHandler>? Added;

    /// <summary>Called by generated code. The assembly is the one the handler is compiled into.</summary>
    public static void Register(Assembly assembly, OwnerEventKind kind, string? filter, Func<DiscordBot, object, ValueTask> invoke)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(invoke);
        OwnerEventHandler handler = new(assembly, kind, filter, invoke);
        lock (Gate) s_handlers = [.. s_handlers, handler];
        Added?.Invoke(handler);
    }

    internal static OwnerEventHandler[] Handlers => Volatile.Read(ref s_handlers);

    /// <summary>For tests: removes the handlers one assembly registered.</summary>
    internal static void Forget(Assembly assembly)
    {
        lock (Gate) s_handlers = Array.FindAll(s_handlers, h => h.Assembly != assembly);
    }
}

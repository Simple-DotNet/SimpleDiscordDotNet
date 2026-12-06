using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Primitives;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// One bot's services for handler class constructors: those set with DiscordBot.Builder.WithServices (or
/// DiscordBotOptions.Services), and the bot itself. Generated code passes it to the code that creates a handler class.
/// </summary>
public sealed class HandlerServices
{
    private readonly IServiceProvider? _provider;
    private readonly DiscordBot? _bot;

    internal HandlerServices(IServiceProvider? provider, DiscordBot? bot)
    {
        _provider = provider;
        _bot = bot;
    }

    /// <summary>
    /// Gets a service for a handler's constructor, from this bot's services. The bot itself is always available
    /// as DiscordBot or IDiscordBot.
    /// </summary>
    public T Get<T>() where T : class
    {
        if (_provider?.GetService(typeof(T)) is T service) return service;
        if (_bot is T bot) return bot;

        throw new InvalidOperationException(_bot is null
            ? $"A handler needs {typeof(T).Name}, but it was called without a bot, so no services are available. Handlers called by a bot get that bot's services from DiscordBot.Builder.WithServices."
            : $"A handler needs {typeof(T).Name}, but it isn't available. Register it in your services and pass them to DiscordBot.Builder.WithServices.");
    }
}

/// <summary>
/// How generated code reaches a handler class's instance: each bot has its own, created from that bot and its
/// services the first time the bot calls one of the class's handlers, and released when the bot is disposed.
/// The source generator keeps one of these per handler class; it holds no instances itself.
/// </summary>
public sealed class HandlerInstances<T> where T : class
{
    private readonly Func<HandlerServices, T> _create;

    /// <param name="create">Creates the class for one bot, with that bot's services.</param>
    public HandlerInstances(Func<HandlerServices, T> create)
    {
        _create = create ?? throw new ArgumentNullException(nameof(create));
    }

    /// <summary>The instance for the bot that received this interaction.</summary>
    public T For(InteractionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return HandlerScope.Of(context.Bot).Get(_create);
    }

    /// <summary>The instance for this bot.</summary>
    public T For(DiscordBot bot)
    {
        ArgumentNullException.ThrowIfNull(bot);
        return bot.HandlerScope.Get(_create);
    }

    /// <summary>The instance for the bot that raised a DiscordEvents event (its sender).</summary>
    public T ForEvent(object? sender) => HandlerScope.Of(sender as DiscordBot).Get(_create);
}

/// <summary>
/// The handler class instances of one bot, one per class. A call made without a bot (an interaction context or an
/// event that didn't come from a bot) uses <see cref="Unbound"/>, which has no services and holds no bot.
/// </summary>
internal sealed class HandlerScope(HandlerServices services)
{
    private readonly ConcurrentDictionary<Type, Lazy<object>> _instances = new();
    private volatile bool _closed;

    internal static HandlerScope Unbound { get; } = new(new HandlerServices(null, null));

    internal static HandlerScope Of(DiscordBot? bot) => bot?.HandlerScope ?? Unbound;

    /// <summary>For tests: how many classes have an instance here.</summary>
    internal int Count => _instances.Count;

    /// <summary>
    /// The class's instance, created on first use. Callers that arrive together share one creation. A creation that
    /// throws isn't kept, so the next call tries again. Once the bot is disposed, each call gets a new instance that
    /// isn't kept, so nothing holds on to it.
    /// </summary>
    internal T Get<T>(Func<HandlerServices, T> create) where T : class
    {
        if (_closed) return create(services);

        Type key = typeof(T);
        if (!_instances.TryGetValue(key, out Lazy<object>? lazy))
        {
            lazy = _instances.GetOrAdd(key, static (_, state) => new Lazy<object>(() => state.Create(state.Services)), (Create: create, Services: services));
        }

        T instance;
        try
        {
            instance = (T)lazy.Value;
        }
        catch
        {
            _instances.TryRemove(new KeyValuePair<Type, Lazy<object>>(key, lazy));
            throw;
        }

        // Closed while this was being created: don't keep it
        if (_closed) _instances.TryRemove(new KeyValuePair<Type, Lazy<object>>(key, lazy));
        return instance;
    }

    /// <summary>Drops the instances of an assembly's classes, so an unloaded plugin isn't kept alive by them.</summary>
    internal void Forget(Assembly assembly)
    {
        foreach (Type type in _instances.Keys)
        {
            if (type.Assembly == assembly) _instances.TryRemove(type, out _);
        }
    }

    /// <summary>Releases every instance; called when the bot is disposed.</summary>
    internal void Close()
    {
        _closed = true;
        _instances.Clear();
    }
}

/// <summary>
/// Runs [OnMemberJoined]-style event handlers. Generated code calls this.
/// </summary>
public static class GeneratedEvents
{
    /// <summary>One handler's connection: the assembly whose code it runs, and how to connect and disconnect it.</summary>
    private sealed record Subscription(Assembly? Assembly, Action Connect, Action? Disconnect);

    private static readonly Lock Gate = new();
    private static readonly List<Subscription> Subscriptions = [];

    /// <summary>
    /// Connects an attribute-based handler to its event. A handler connected this way can't be disconnected, so
    /// bot.RemoveCommands can't take it off; generated code uses the overload with an owner type.
    /// </summary>
    public static void Subscribe(Action subscribe)
    {
        ArgumentNullException.ThrowIfNull(subscribe);
        lock (Gate)
        {
            Subscriptions.Add(new Subscription(null, subscribe, null));
            subscribe();
        }
    }

    /// <summary>
    /// Connects an attribute-based handler to its event. <paramref name="owner"/> is a type of the assembly the
    /// handler is in: bot.RemoveCommands for that assembly runs <paramref name="unsubscribe"/>, so the handler stops
    /// and nothing keeps the assembly's code. Generated code calls this.
    /// </summary>
    public static void Subscribe(Type owner, Action subscribe, Action unsubscribe)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(subscribe);
        ArgumentNullException.ThrowIfNull(unsubscribe);
        // Connected under the lock, so a Forget for the assembly can't run between the two and miss it
        lock (Gate)
        {
            Subscriptions.Add(new Subscription(owner.Assembly, subscribe, unsubscribe));
            subscribe();
        }
    }

    /// <summary>
    /// Disconnects the handlers of one assembly (bot.RemoveCommands) and forgets them, so they no longer run and
    /// DiscordEvents.UnsubscribeAll doesn't connect them again. Returns how many were removed.
    /// </summary>
    internal static int Forget(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        int removed = 0;
        lock (Gate)
        {
            for (int i = Subscriptions.Count - 1; i >= 0; i--)
            {
                Subscription subscription = Subscriptions[i];
                if (subscription.Assembly != assembly || subscription.Disconnect is not { } disconnect) continue;
                Subscriptions.RemoveAt(i);
                disconnect();
                removed++;
            }
        }
        return removed;
    }

    /// <summary>
    /// Reconnects attribute-based handlers after DiscordEvents.UnsubscribeAll. They're part of
    /// the app rather than temporary subscribers, and nothing else would reconnect them.
    /// </summary>
    internal static void Restore()
    {
        lock (Gate)
        {
            foreach (Subscription subscription in Subscriptions) subscription.Connect();
        }
    }

    /// <summary>
    /// Starts a handler off the gateway's receive loop, so a slow one can't stall the connection.
    /// Exceptions are raised through DiscordEvents.Error, with <paramref name="sender"/> (the bot whose event
    /// it was) as the sender.
    /// </summary>
    public static void Run(object? sender, Func<ValueTask> handler) => _ = RunCoreAsync(sender, handler, reportErrors: true);

    /// <summary>
    /// <see cref="Run"/>, with the task that ends once the handler is done and its failure, if any, has been raised
    /// through DiscordEvents.Error, so tests can tell exactly what was raised.
    /// </summary>
    internal static Task RunAsync(object? sender, Func<ValueTask> handler) => RunCoreAsync(sender, handler, reportErrors: true);

    /// <summary>
    /// Starts an [OnError] handler. If it fails, the failure isn't raised through DiscordEvents.Error,
    /// because that would run the same handler again and loop forever.
    /// </summary>
    public static void RunErrorHandler(Func<ValueTask> handler) => _ = RunErrorHandlerAsync(handler);

    /// <summary>
    /// <see cref="RunErrorHandler"/>, with the task that ends once the handler and the handling of its failure are
    /// done, so tests can tell that nothing was raised.
    /// </summary>
    internal static Task RunErrorHandlerAsync(Func<ValueTask> handler) => RunCoreAsync(null, handler, reportErrors: false);

    private static async Task RunCoreAsync(object? sender, Func<ValueTask> handler, bool reportErrors)
    {
        await Task.Yield();
        try
        {
            await handler().ConfigureAwait(false);
        }
        catch (Exception ex) when (reportErrors)
        {
            DiscordEvents.RaiseError(sender, ex);
        }
        catch (Exception)
        {
            // Nowhere safe to report this
        }
    }
}

/// <summary>
/// Holds the methods marked [OnCommandError], one per assembly. Generated code registers them. For a failed handler,
/// the newest registration that may see the bot's errors is used: one from the app's own assembly or one the bot
/// trusts (builder.TrustAssembly), one from the failed handler's own assembly, or one registered without an owner
/// type. So code loaded later, such as a hosted client's plugin, gets only its own handlers' errors, never the owner
/// bot's. Without a bot (an interaction context made outside one), any registration may be used.
/// </summary>
public static class CommandErrorHandlers
{
    /// <summary>One registered handler and the assembly whose code it runs (null when registered without an owner).</summary>
    private sealed record Registration(Assembly? Assembly, Func<InteractionContext, Exception, ValueTask> Handler);

    private static readonly Lock Gate = new();
    /// <summary>Every registration, newest last. Replaced whole on each change, so a lookup reads it without the lock.</summary>
    private static Registration[] s_registrations = [];

    /// <summary>
    /// Adds a handler that every bot may use, for any handler's errors. It can't be removed by bot.RemoveCommands;
    /// generated code uses the overload with an owner type. Because it has no owner, it is used for the errors of every
    /// bot in the process, including handlers from code that bot does not trust (a hosted client's plugin, for example),
    /// so only code that owns the whole process should register one this way.
    /// </summary>
    public static void Register(Func<InteractionContext, Exception, ValueTask> handler) => Add(null, handler);

    /// <summary>
    /// Adds a handler. <paramref name="owner"/> is a type of the assembly the handler is in. A bot uses it for its
    /// handlers' errors if that assembly is the app's own or trusted, and otherwise only for errors of handlers from
    /// that same assembly. bot.RemoveCommands for that assembly removes it, and the one registered before it (if any)
    /// is used again. Generated code calls this.
    /// </summary>
    public static void Register(Type owner, Func<InteractionContext, Exception, ValueTask> handler)
    {
        ArgumentNullException.ThrowIfNull(owner);
        Add(owner.Assembly, handler);
    }

    private static void Add(Assembly? assembly, Func<InteractionContext, Exception, ValueTask> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (Gate)
        {
            Volatile.Write(ref s_registrations, [.. s_registrations, new Registration(assembly, handler)]);
        }
    }

    /// <summary>Removes the handlers one assembly registered (bot.RemoveCommands). Returns how many were removed.</summary>
    internal static int Forget(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        lock (Gate)
        {
            Registration[] kept = Array.FindAll(s_registrations, r => r.Assembly != assembly);
            int removed = s_registrations.Length - kept.Length;
            Volatile.Write(ref s_registrations, kept);
            return removed;
        }
    }

    /// <summary>
    /// The handler for an error of a handler from <paramref name="owner"/> (null when not known, as for handlers mapped
    /// in code), received by the context's bot: the newest registration that may see it.
    /// </summary>
    internal static Func<InteractionContext, Exception, ValueTask>? Find(InteractionContext ctx, Assembly? owner)
    {
        Registration[] registrations = Volatile.Read(ref s_registrations);
        for (int i = registrations.Length - 1; i >= 0; i--)
        {
            Registration registration = registrations[i];
            if (registration.Assembly is not { } assembly || ctx.Bot is not { } bot || assembly == owner || bot.IsOwnerAssembly(assembly))
                return registration.Handler;
        }
        return null;
    }

    /// <summary>
    /// Gives the error to the app's handler: the newest one that may see this bot's errors (see the class summary).
    /// </summary>
    /// <param name="ctx">The failed handler's interaction</param>
    /// <param name="error">What it threw</param>
    /// <param name="logger">Where a failure of the error handler itself is logged</param>
    /// <param name="owner">The failed handler's assembly, or null when not known</param>
    /// <returns>False if there's no handler or it failed, so the default message should be sent.</returns>
    internal static async ValueTask<bool> TryHandleAsync(InteractionContext ctx, Exception error, NativeLogger logger, Assembly? owner = null)
    {
        if (Find(ctx, owner) is not { } handler) return false;

        try
        {
            await handler(ctx, error).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            logger.Log(LogLevel.Error, $"[OnCommandError] handler failed: {ex.Message}", ex);
            return false;
        }
    }

    internal static void ClearForTests()
    {
        lock (Gate)
        {
            Volatile.Write(ref s_registrations, []);
        }
    }
}

/// <summary>
/// One command in the list of the command added by [assembly: GenerateHelp]. Generated code creates these.
/// </summary>
/// <param name="Path">The command as typed, such as "/mod ban"</param>
/// <param name="Description">The command's description</param>
/// <param name="OwnerOnly">True for a [RequireOwner] command, which the list leaves out</param>
/// <param name="ServerLists">The named server lists the command is limited to ([ServerList]), or null for none</param>
public sealed record HelpEntry(string Path, string Description, bool OwnerOnly = false, string[]? ServerLists = null);

/// <summary>
/// Builds the reply for the command added by [assembly: GenerateHelp].
/// </summary>
public static class HelpFormatter
{
    private const int MaxPageLength = 3800;

    public static Task SendAsync(InteractionContext ctx, IReadOnlyDictionary<string, string> commands, string title, CancellationToken ct)
        => ctx.PaginateAsync(BuildPages(commands, title), ct: ct);

    /// <summary>
    /// Sends the list of the commands this user may see here: owner-only commands are left out, and so are commands
    /// limited to named server lists that don't hold this server (all of them in DMs). Generated code calls this.
    /// </summary>
    public static Task SendAsync(InteractionContext ctx, IReadOnlyList<HelpEntry> commands, string title, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(commands);
        return ctx.PaginateAsync(BuildPages(Visible(ctx, commands), title), ct: ct);
    }

    /// <summary>The entries shown in this interaction, by path.</summary>
    internal static Dictionary<string, string> Visible(InteractionContext ctx, IReadOnlyList<HelpEntry> commands)
    {
        ulong guildId = ctx.GuildId is not null && ulong.TryParse(ctx.GuildId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong g) ? g : 0;
        Dictionary<string, string> shown = new(StringComparer.Ordinal);
        foreach (HelpEntry entry in commands)
        {
            if (entry.OwnerOnly) continue;
            if (entry.ServerLists is { Length: > 0 } lists && (guildId == 0 || ctx.ServerLists?.ContainsAny(lists, guildId) != true)) continue;
            shown[entry.Path] = entry.Description;
        }
        return shown;
    }

    internal static List<EmbedBuilder> BuildPages(IReadOnlyDictionary<string, string> commands, string title)
    {
        List<EmbedBuilder> pages = [];
        StringBuilder page = new();

        foreach (KeyValuePair<string, string> command in commands.OrderBy(static c => c.Key, StringComparer.Ordinal))
        {
            string line = $"`{command.Key}` - {command.Value}\n";
            if (page.Length + line.Length > MaxPageLength)
            {
                pages.Add(new EmbedBuilder().WithTitle(title).WithDescription(page.ToString()));
                page.Clear();
            }
            page.Append(line);
        }

        pages.Add(new EmbedBuilder().WithTitle(title).WithDescription(page.Length > 0 ? page.ToString() : "No commands yet."));
        return pages;
    }
}

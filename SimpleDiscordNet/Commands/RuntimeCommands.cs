using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using SimpleDiscordNet.Models;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// Handlers added while the bot runs, for every server or for one server.
/// They are checked before the handlers the source generator made from attributes:
/// first the server's own, then those for every server.
/// </summary>
internal sealed class RuntimeCommands
{
    // Server 0 means every server, since no real server has ID 0.
    private const ulong AnyServer = 0;

    /// <summary>
    /// One mapping. Its own object, so removing it compares by reference: handlers are records, and a newer mapping
    /// with an equal handler must not be removed when the older one is disposed.
    /// </summary>
    private sealed class Entry<T>(T handler) where T : class
    {
        public readonly T Handler = handler;
    }

    /// <summary>
    /// One server's component prefixes, and the distinct prefix lengths, longest first. A lookup tries only those
    /// lengths of the custom ID, so it costs one hash lookup per length, not a scan of every prefix mapped.
    /// </summary>
    private sealed class PrefixTable
    {
        public readonly ConcurrentDictionary<string, Entry<ComponentHandler>> Map = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, Entry<ComponentHandler>>.AlternateLookup<ReadOnlySpan<char>> Lookup;
        public readonly Lock Gate = new();
        public int[] Lengths = [];

        public PrefixTable() => Lookup = Map.GetAlternateLookup<ReadOnlySpan<char>>();

        /// <summary>Rebuilt after every change, under the lock, so the last rebuild sees every change made before it.</summary>
        public void RebuildLengths()
        {
            lock (Gate)
            {
                SortedSet<int> lengths = [];
                foreach (string prefix in Map.Keys) lengths.Add(prefix.Length);
                Volatile.Write(ref Lengths, [.. lengths.Reverse()]);
            }
        }

        public ComponentHandler? Longest(string customId)
        {
            ReadOnlySpan<char> id = customId;
            foreach (int length in Volatile.Read(ref Lengths))
            {
                if (length <= id.Length && Lookup.TryGetValue(id[..length], out Entry<ComponentHandler>? entry))
                    return entry.Handler;
            }
            return null;
        }
    }

    private readonly ConcurrentDictionary<(ulong Guild, string Path), Entry<CommandHandler>> _commands = new();
    /// <summary>Menu commands by server, kind and name: a user menu and a message menu may share a name.</summary>
    private readonly ConcurrentDictionary<(ulong Guild, MenuCommandType Type, string Name), Entry<CommandHandler>> _menus = new();
    private readonly ConcurrentDictionary<(ulong Guild, string Key), Entry<AutocompleteHandler>> _autocomplete = new();
    private readonly ConcurrentDictionary<ulong, PrefixTable> _components = new();
    /// <summary>Held while a server's component table gets an entry, or is emptied and dropped.</summary>
    private readonly Lock _componentsGate = new();

    /// <summary>How many handlers are mapped, kept as they are added and removed.</summary>
    private int _count;

    /// <summary>
    /// True when nothing is mapped, so lookups can be skipped. A counter: ConcurrentDictionary.IsEmpty takes every
    /// lock of the dictionary when it is empty, which is the usual case, on every interaction.
    /// </summary>
    public bool IsEmpty => Volatile.Read(ref _count) == 0;

    /// <summary>
    /// Turns "Mod  Ban" into "mod ban". A slash command path has 1 to 3 names: command, group, subcommand.
    /// Slash command names can't contain spaces, so a space separates them. Discord's slash command names use the
    /// lowercase form of every letter that has one, and interactions carry them that way, so the path is lowercased.
    /// </summary>
    internal static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string[] parts = path.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > 3)
            throw new ArgumentException("A command path has at most 3 names: command, group and subcommand, for example \"mod user ban\".", nameof(path));
        return string.Join(' ', parts).ToLowerInvariant();
    }

    public IDisposable MapCommand(ulong guildId, string path, CommandHandler handler)
        => Add(_commands, (guildId, NormalizePath(path)), handler);

    /// <summary>
    /// Maps a user-menu or message-menu command. Names keep their case and spaces: Discord allows both for user and
    /// message commands.
    /// </summary>
    public IDisposable MapMenu(ulong guildId, MenuCommandType type, string name, CommandHandler handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (type is not (MenuCommandType.User or MenuCommandType.Message))
            throw new ArgumentOutOfRangeException(nameof(type), "A menu command is a user menu or a message menu.");
        return Add(_menus, (guildId, type, name), handler);
    }

    /// <summary>Maps the same handler for a user menu and a message menu of this name; disposing removes both.</summary>
    public IDisposable MapMenu(ulong guildId, string name, CommandHandler handler)
    {
        IDisposable user = MapMenu(guildId, MenuCommandType.User, name, handler);
        IDisposable message = MapMenu(guildId, MenuCommandType.Message, name, handler);
        return new Mapping(() =>
        {
            user.Dispose();
            message.Dispose();
        });
    }

    public IDisposable MapAutocomplete(ulong guildId, string path, string option, AutocompleteHandler handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(option);
        // Same key shape as the generated handlers: name[:group]:sub:option. Option names are lowercase like command names.
        string key = NormalizePath(path).Replace(' ', ':') + ":" + option.Trim().ToLowerInvariant();
        return Add(_autocomplete, (guildId, key), handler);
    }

    /// <summary>The longest custom ID Discord sends: "1-100 characters" (components reference).</summary>
    private const int MaxCustomIdLength = 100;

    /// <summary>
    /// Maps a component handler by custom ID prefix, up to 100 characters. A prefix can't start with "sdn~": the
    /// library's own buttons (ConfirmAsync, ChooseAsync and PaginateAsync) use those IDs, and they are routed before
    /// any handler.
    /// </summary>
    public IDisposable MapComponent(ulong guildId, string customIdPrefix, ComponentHandler handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(customIdPrefix);
        ArgumentNullException.ThrowIfNull(handler);
        if (InteractiveSessions.IsSessionButton(customIdPrefix))
            throw new ArgumentException("A custom ID can't start with \"sdn~\": the library's own buttons use those.", nameof(customIdPrefix));
        // Discord's custom IDs are "1-100 characters" (components reference), so a longer prefix would never match
        if (customIdPrefix.Length > MaxCustomIdLength)
            throw new ArgumentException($"A custom ID prefix can't be longer than {MaxCustomIdLength} characters, Discord's longest custom ID.", nameof(customIdPrefix));
        Entry<ComponentHandler> entry = new(handler);
        PrefixTable table;
        // Under the lock, so a server's table emptied and dropped at the same moment isn't the one this goes into
        lock (_componentsGate)
        {
            table = _components.GetOrAdd(guildId, static _ => new PrefixTable());
            Put(table.Map, customIdPrefix, entry);
        }
        table.RebuildLengths();
        return new Mapping(() =>
        {
            bool removed;
            lock (_componentsGate)
            {
                removed = table.Map.TryRemove(new KeyValuePair<string, Entry<ComponentHandler>>(customIdPrefix, entry));
                // A server whose last prefix is gone doesn't keep an empty table
                if (removed && table.Map.IsEmpty) _components.TryRemove(new KeyValuePair<ulong, PrefixTable>(guildId, table));
            }
            if (removed)
            {
                Interlocked.Decrement(ref _count);
                table.RebuildLengths();
            }
        });
    }

    /// <summary>Removes every handler mapped for one server. Handlers for every server stay.</summary>
    public int RemoveServer(ulong guildId)
    {
        int removed = 0;
        removed += RemoveWhere(_commands, k => k.Guild == guildId);
        removed += RemoveWhere(_menus, k => k.Guild == guildId);
        removed += RemoveWhere(_autocomplete, k => k.Guild == guildId);
        PrefixTable? table;
        lock (_componentsGate)
        {
            if (_components.TryRemove(guildId, out table))
                removed += RemoveWhere(table.Map, static _ => true);
        }
        table?.RebuildLengths();
        return removed;
    }

    /// <summary>
    /// The handler for the interaction's command, found by the command's type (<see cref="ApplicationCommandData.CommandType"/>):
    /// a menu by its kind and name, a slash command by its path.
    /// </summary>
    public bool TryGetCommand(string? guildId, ApplicationCommandData data, [MaybeNullWhen(false)] out CommandHandler handler)
    {
        ulong guild = ParseGuild(guildId);
        if (MenuType(data) is { } menu)
        {
            if ((guild != AnyServer && _menus.TryGetValue((guild, menu, data.Name), out Entry<CommandHandler>? own)) || _menus.TryGetValue((AnyServer, menu, data.Name), out own))
            {
                handler = own.Handler;
                return true;
            }
            handler = null;
            return false;
        }

        string path = data.SubcommandGroup is not null && data.Subcommand is not null
            ? $"{data.Name} {data.SubcommandGroup} {data.Subcommand}"
            : data.Subcommand is not null ? $"{data.Name} {data.Subcommand}" : data.Name;
        return TryGet(_commands, guild, path, out handler);
    }

    /// <summary>The menu kind of a user-menu or message-menu command; null for a slash command.</summary>
    internal static MenuCommandType? MenuType(ApplicationCommandData data) => data.CommandType switch
    {
        2 => MenuCommandType.User,
        3 => MenuCommandType.Message,
        _ => null
    };

    public bool TryGetAutocomplete(string? guildId, string key, [MaybeNullWhen(false)] out AutocompleteHandler handler)
        => TryGet(_autocomplete, ParseGuild(guildId), key, out handler);

    /// <summary>
    /// The server's own handler with the longest matching prefix wins, then the longest for every server.
    /// </summary>
    public bool TryGetComponent(string? guildId, string customId, [MaybeNullWhen(false)] out ComponentHandler handler)
    {
        ulong guild = ParseGuild(guildId);
        if (guild != AnyServer && _components.TryGetValue(guild, out PrefixTable? own) && own.Longest(customId) is { } found)
        {
            handler = found;
            return true;
        }
        handler = _components.TryGetValue(AnyServer, out PrefixTable? any) ? any.Longest(customId) : null;
        return handler is not null;
    }

    private static bool TryGet<T>(ConcurrentDictionary<(ulong, string), Entry<T>> map, ulong guild, string key, [MaybeNullWhen(false)] out T value) where T : class
    {
        if ((guild != AnyServer && map.TryGetValue((guild, key), out Entry<T>? entry)) || map.TryGetValue((AnyServer, key), out entry))
        {
            value = entry.Handler;
            return true;
        }
        value = null;
        return false;
    }

    private static ulong ParseGuild(string? guildId)
        => guildId is not null && ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? id : AnyServer;

    private IDisposable Add<TKey, T>(ConcurrentDictionary<TKey, Entry<T>> map, TKey key, T handler) where TKey : notnull where T : class
    {
        ArgumentNullException.ThrowIfNull(handler);
        Entry<T> entry = new(handler);
        Put(map, key, entry);
        return new Mapping(() =>
        {
            // Only this mapping's own entry: a newer one for the same key stays, even with an equal handler
            if (map.TryRemove(new KeyValuePair<TKey, Entry<T>>(key, entry))) Interlocked.Decrement(ref _count);
        });
    }

    /// <summary>Adds or replaces the key's entry, counting it only when the key is new.</summary>
    private void Put<TKey, T>(ConcurrentDictionary<TKey, Entry<T>> map, TKey key, Entry<T> entry) where TKey : notnull where T : class
    {
        while (true)
        {
            if (map.TryAdd(key, entry))
            {
                Interlocked.Increment(ref _count);
                return;
            }
            if (map.TryGetValue(key, out Entry<T>? old) && map.TryUpdate(key, entry, old)) return;
        }
    }

    private int RemoveWhere<TKey, T>(ConcurrentDictionary<TKey, T> map, Func<TKey, bool> match) where TKey : notnull
    {
        int removed = 0;
        foreach (TKey key in map.Keys)
        {
            if (match(key) && map.TryRemove(key, out _))
            {
                Interlocked.Decrement(ref _count);
                removed++;
            }
        }
        return removed;
    }

    /// <summary>Removes the handler when disposed, unless it was replaced since. Disposing twice does nothing.</summary>
    private sealed class Mapping(Action remove) : IDisposable
    {
        private Action? _remove = remove;

        public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke();
    }
}

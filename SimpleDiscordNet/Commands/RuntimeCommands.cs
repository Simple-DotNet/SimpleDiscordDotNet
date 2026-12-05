using System.Collections.Concurrent;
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

    private readonly ConcurrentDictionary<(ulong Guild, string Path), CommandHandler> _commands = new();
    private readonly ConcurrentDictionary<(ulong Guild, string Name), CommandHandler> _menus = new();
    private readonly ConcurrentDictionary<(ulong Guild, string Key), AutocompleteHandler> _autocomplete = new();
    private readonly ConcurrentDictionary<(ulong Guild, string Prefix), ComponentHandler> _components = new();

    /// <summary>True when nothing is mapped, so lookups can be skipped.</summary>
    public bool IsEmpty => _commands.IsEmpty && _menus.IsEmpty && _autocomplete.IsEmpty && _components.IsEmpty;

    /// <summary>
    /// Turns "mod  ban" into "mod ban". A slash command path has 1 to 3 names: command, group, subcommand.
    /// Slash command names can't contain spaces, so a space separates them.
    /// </summary>
    internal static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string[] parts = path.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > 3)
            throw new ArgumentException("A command path has at most 3 names: command, group and subcommand, for example \"mod user ban\".", nameof(path));
        return string.Join(' ', parts);
    }

    public IDisposable MapCommand(ulong guildId, string path, CommandHandler handler)
        => Add(_commands, (guildId, NormalizePath(path)), handler);

    public IDisposable MapMenu(ulong guildId, string name, CommandHandler handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Add(_menus, (guildId, name), handler);
    }

    public IDisposable MapAutocomplete(ulong guildId, string path, string option, AutocompleteHandler handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(option);
        // Same key shape as the generated handlers: name[:group]:sub:option
        string key = NormalizePath(path).Replace(' ', ':') + ":" + option;
        return Add(_autocomplete, (guildId, key), handler);
    }

    public IDisposable MapComponent(ulong guildId, string customIdPrefix, ComponentHandler handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(customIdPrefix);
        return Add(_components, (guildId, customIdPrefix), handler);
    }

    /// <summary>Removes every handler mapped for one server. Handlers for every server stay.</summary>
    public int RemoveServer(ulong guildId)
    {
        int removed = 0;
        removed += RemoveWhere(_commands, k => k.Guild == guildId);
        removed += RemoveWhere(_menus, k => k.Guild == guildId);
        removed += RemoveWhere(_autocomplete, k => k.Guild == guildId);
        removed += RemoveWhere(_components, k => k.Guild == guildId);
        return removed;
    }

    public bool TryGetCommand(string? guildId, ApplicationCommandData data, out CommandHandler handler)
    {
        ulong guild = ParseGuild(guildId);
        if (data.TargetId is not null)
            return TryGet(_menus, guild, data.Name, out handler);

        string path = data.SubcommandGroup is not null && data.Subcommand is not null
            ? $"{data.Name} {data.SubcommandGroup} {data.Subcommand}"
            : data.Subcommand is not null ? $"{data.Name} {data.Subcommand}" : data.Name;
        return TryGet(_commands, guild, path, out handler);
    }

    public bool TryGetAutocomplete(string? guildId, string key, out AutocompleteHandler handler)
        => TryGet(_autocomplete, ParseGuild(guildId), key, out handler);

    /// <summary>
    /// The server's own handler with the longest matching prefix wins, then the longest for every server.
    /// </summary>
    public bool TryGetComponent(string? guildId, string customId, out ComponentHandler handler)
    {
        ulong guild = ParseGuild(guildId);
        if (guild != AnyServer && Longest(guild, customId) is { } own)
        {
            handler = own;
            return true;
        }
        handler = Longest(AnyServer, customId)!;
        return handler is not null;
    }

    private ComponentHandler? Longest(ulong guild, string customId)
    {
        ComponentHandler? best = null;
        int bestLength = -1;
        foreach (KeyValuePair<(ulong Guild, string Prefix), ComponentHandler> entry in _components)
        {
            if (entry.Key.Guild == guild && entry.Key.Prefix.Length > bestLength && customId.StartsWith(entry.Key.Prefix, StringComparison.Ordinal))
            {
                best = entry.Value;
                bestLength = entry.Key.Prefix.Length;
            }
        }
        return best;
    }

    private static bool TryGet<T>(ConcurrentDictionary<(ulong, string), T> map, ulong guild, string key, out T value)
    {
        if (guild != AnyServer && map.TryGetValue((guild, key), out value!))
            return true;
        return map.TryGetValue((AnyServer, key), out value!);
    }

    private static ulong ParseGuild(string? guildId)
        => guildId is not null && ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? id : AnyServer;

    private static IDisposable Add<TKey, T>(ConcurrentDictionary<TKey, T> map, TKey key, T handler) where TKey : notnull where T : class
    {
        ArgumentNullException.ThrowIfNull(handler);
        map[key] = handler;
        return new Mapping<TKey, T>(map, key, handler);
    }

    private static int RemoveWhere<TKey, T>(ConcurrentDictionary<TKey, T> map, Func<TKey, bool> match) where TKey : notnull
    {
        int removed = 0;
        foreach (TKey key in map.Keys)
        {
            if (match(key) && map.TryRemove(key, out _))
                removed++;
        }
        return removed;
    }

    /// <summary>Removes the handler when disposed, unless it was replaced since.</summary>
    private sealed class Mapping<TKey, T>(ConcurrentDictionary<TKey, T> map, TKey key, T handler) : IDisposable where TKey : notnull where T : class
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                map.TryRemove(new KeyValuePair<TKey, T>(key, handler));
        }
    }
}

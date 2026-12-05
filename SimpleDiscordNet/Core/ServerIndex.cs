using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace SimpleDiscordNet;

/// <summary>One server in the bot's server index.</summary>
/// <param name="GuildId">The server's ID, the only thing about it that never changes.</param>
/// <param name="Name">Its name as Discord last sent it; empty until Discord sends it. Names repeat and change.</param>
/// <param name="ShardId">The shard it is on.</param>
/// <param name="Label">The label the program gave it, or null.</param>
public sealed record IndexedServer(ulong GuildId, string Name, int ShardId, string? Label);

/// <summary>
/// Every server's ID, name and label, kept from Discord's server events, so it works in raw mode too.
/// Labels are set by the program and are unique; they live in memory only.
/// </summary>
internal sealed class ServerIndex
{
    private readonly ConcurrentDictionary<ulong, Entry> _servers = new();
    private readonly Dictionary<string, ulong> _labels = new(StringComparer.Ordinal);
    private readonly object _labelLock = new();

    public int Count => _servers.Count;

    /// <summary>Reads server events. Called on the receive loop, so it only reads a few fields.</summary>
    public void OnDispatch(string name, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !name.StartsWith("GUILD_", StringComparison.Ordinal)) return;
        if (name is not ("GUILD_CREATE" or "GUILD_UPDATE" or "GUILD_DELETE")) return;
        ulong id = Serialization.JsonIds.Read(data, "id"u8);
        if (id == 0) return;

        if (name == "GUILD_DELETE")
        {
            // Unavailable means an outage, not that the bot left
            if (data.TryGetProperty("unavailable", out JsonElement unavailable) && unavailable.ValueKind == JsonValueKind.True) return;
            Forget(id);
            return;
        }

        string? serverName = data.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        Entry entry = _servers.GetOrAdd(id, static _ => new Entry());
        if (serverName is not null) entry.Name = serverName;
    }

    public IndexedServer? Get(ulong guildId, Func<ulong, int> shardOf)
        => _servers.TryGetValue(guildId, out Entry? entry) ? entry.ToPublic(guildId, shardOf) : null;

    public IReadOnlyList<IndexedServer> FindByName(string name, bool ignoreCase, Func<ulong, int> shardOf)
    {
        ArgumentNullException.ThrowIfNull(name);
        StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        List<IndexedServer> found = [];
        foreach ((ulong id, Entry entry) in _servers)
        {
            if (string.Equals(entry.Name, name, comparison))
                found.Add(entry.ToPublic(id, shardOf));
        }
        return found;
    }

    public IndexedServer? FindByLabel(string label, Func<ulong, int> shardOf)
    {
        ArgumentNullException.ThrowIfNull(label);
        ulong id;
        lock (_labelLock)
        {
            if (!_labels.TryGetValue(label, out id)) return null;
        }
        return Get(id, shardOf);
    }

    /// <summary>Gives a server a label, replacing its old one; null removes it. Throws if another server has the label.</summary>
    public void SetLabel(ulong guildId, string? label)
    {
        if (label is not null && string.IsNullOrWhiteSpace(label))
            throw new ArgumentException("A label can't be empty; use null to remove it.", nameof(label));
        lock (_labelLock)
        {
            if (label is not null && _labels.TryGetValue(label, out ulong owner) && owner != guildId)
                throw new InvalidOperationException($"The label '{label}' is already used by server {owner}. Labels must be unique.");

            // A label may be set before Discord has sent the server, so the program can label servers up front
            Entry entry = _servers.GetOrAdd(guildId, static _ => new Entry());
            if (entry.Label is { } old) _labels.Remove(old);
            entry.Label = label;
            if (label is not null) _labels[label] = guildId;
        }
    }

    private void Forget(ulong guildId)
    {
        lock (_labelLock)
        {
            if (_servers.TryRemove(guildId, out Entry? entry) && entry.Label is { } label)
                _labels.Remove(label);
        }
    }

    private sealed class Entry
    {
        private volatile string _name = string.Empty;
        private volatile string? _label;
        public string Name { get => _name; set => _name = value; }
        public string? Label { get => _label; set => _label = value; }
        public IndexedServer ToPublic(ulong id, Func<ulong, int> shardOf) => new(id, Name, shardOf(id), Label);
    }
}

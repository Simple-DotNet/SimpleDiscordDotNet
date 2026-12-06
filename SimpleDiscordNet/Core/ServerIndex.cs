using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace SimpleDiscordNet;

/// <summary>One server in the bot's server index.</summary>
/// <param name="GuildId">The server's ID, the only thing about it that never changes.</param>
/// <param name="Name">Its name as Discord last sent it; empty until Discord sends it. Names repeat and change.</param>
/// <param name="ShardId">The shard it is on, or -1 while the bot doesn't know the shard count yet (<c>GetShardForGuild</c> then gives null).</param>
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
        // Added or updated in one step: an entry removed at the same moment (a label taken off a server only the
        // program had named, or a shard forgotten) is added again, so a server Discord sent is never left out
        _servers.AddOrUpdate(id,
            static (_, name) => new Entry { Name = name ?? string.Empty, FromDiscord = true },
            static (_, entry, name) =>
            {
                entry.FromDiscord = true;
                if (name is not null) entry.Name = name;
                return entry;
            },
            serverName);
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

    /// <summary>
    /// Gives a server a label, replacing its old one; null removes it. Throws if another server has the label.
    /// Removing the label of a server Discord hasn't sent here (labelled up front, or on a shard no longer run here)
    /// takes it out of the index; removing a label from a server not in the index does nothing.
    /// </summary>
    public void SetLabel(ulong guildId, string? label)
    {
        if (label is not null && string.IsNullOrWhiteSpace(label))
            throw new ArgumentException("A label can't be empty; use null to remove it.", nameof(label));
        lock (_labelLock)
        {
            if (label is not null && _labels.TryGetValue(label, out ulong owner) && owner != guildId)
                throw new InvalidOperationException($"The label '{label}' is already used by server {owner}. Labels must be unique.");

            if (label is null)
            {
                if (!_servers.TryGetValue(guildId, out Entry? labelled)) return;
                if (labelled.Label is { } removed) _labels.Remove(removed);
                labelled.Label = null;
                // Only the label kept it here: it goes, rather than staying as a server with no name. Discord sending
                // the server at the same moment marks the entry first, so it is put back; marked later, its update
                // finds the entry gone and adds it again.
                if (!labelled.FromDiscord && _servers.TryRemove(KeyValuePair.Create(guildId, labelled)) && labelled.FromDiscord)
                    _servers.TryAdd(guildId, labelled);
                return;
            }

            // A label may be set before Discord has sent the server, so the program can label servers up front
            Entry entry = _servers.GetOrAdd(guildId, static _ => new Entry());
            if (entry.Label is { } old) _labels.Remove(old);
            entry.Label = label;
            _labels[label] = guildId;
        }
    }

    /// <summary>The IDs of the indexed servers that belong to a shard, read before <see cref="ForgetShard"/> removes them.</summary>
    public List<ulong> GuildsOfShard(int shardId, int totalShards)
    {
        List<ulong> ids = [];
        if (totalShards <= 0) return ids;
        foreach (ulong id in _servers.Keys)
        {
            if (Sharding.ShardCalculator.CalculateShardId(id, totalShards) == shardId) ids.Add(id);
        }
        return ids;
    }

    /// <summary>
    /// A shard stopped here (on a distributed worker, it moved to another process): its servers no longer send this
    /// process events, so their names would go stale. Servers without a label leave the index; a labelled server keeps
    /// its label, since the program set it, but its name is cleared until Discord sends the server again.
    /// </summary>
    public void ForgetShard(int shardId, int totalShards)
    {
        if (totalShards <= 0) return;
        lock (_labelLock)
        {
            foreach ((ulong id, Entry entry) in _servers)
            {
                if (Sharding.ShardCalculator.CalculateShardId(id, totalShards) != shardId) continue;
                if (entry.Label is null)
                {
                    _servers.TryRemove(KeyValuePair.Create(id, entry));
                }
                else
                {
                    entry.Name = string.Empty;
                    entry.FromDiscord = false;
                }
            }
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
        private volatile bool _fromDiscord;
        public string Name { get => _name; set => _name = value; }
        public string? Label { get => _label; set => _label = value; }

        /// <summary>True while Discord has sent the server here (a server event); false for one only the program labelled.</summary>
        public bool FromDiscord { get => _fromDiscord; set => _fromDiscord = value; }
        public IndexedServer ToPublic(ulong id, Func<ulong, int> shardOf) => new(id, Name, shardOf(id), Label);
    }
}

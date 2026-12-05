using System.Collections.Concurrent;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// Named lists of Discord IDs (servers or users) that the app creates and changes while the bot runs. Any number of
/// lists, any size. Reads never lock, so checks on every interaction cost one or two dictionary lookups; writes take a
/// short lock so two changes to one list can't lose each other. List names ignore case.
/// </summary>
internal sealed class NamedIdLists
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<ulong, byte>> _lists = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _writeGate = new();
    private readonly Action<string, IReadOnlyList<ulong>>? _changed;

    /// <param name="changed">Called after a change, outside the lock, with the list's name and the IDs added or removed.</param>
    public NamedIdLists(Action<string, IReadOnlyList<ulong>>? changed = null) => _changed = changed;

    public bool Contains(string name, ulong id)
        => id != 0 && _lists.TryGetValue(name, out ConcurrentDictionary<ulong, byte>? list) && list.ContainsKey(id);

    /// <summary>True if the ID is in at least one of the lists.</summary>
    public bool ContainsAny(string[] names, ulong id)
    {
        foreach (string name in names)
        {
            if (Contains(name, id)) return true;
        }
        return false;
    }

    /// <summary>Replaces a list's contents, creating it if needed.</summary>
    public void Set(string name, IEnumerable<ulong> ids)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(ids);
        ConcurrentDictionary<ulong, byte> fresh = new();
        foreach (ulong id in ids)
        {
            ValidateId(id);
            fresh.TryAdd(id, 0);
        }

        List<ulong> changed = [];
        lock (_writeGate)
        {
            if (_lists.TryGetValue(name, out ConcurrentDictionary<ulong, byte>? old))
            {
                foreach (ulong id in old.Keys)
                {
                    if (!fresh.ContainsKey(id)) changed.Add(id);
                }
                foreach (ulong id in fresh.Keys)
                {
                    if (!old.ContainsKey(id)) changed.Add(id);
                }
            }
            else
            {
                changed.AddRange(fresh.Keys);
            }
            _lists[name] = fresh;
        }
        Raise(name, changed);
    }

    /// <summary>Adds an ID, creating the list if needed. False if it was already there.</summary>
    public bool Add(string name, ulong id)
    {
        ValidateName(name);
        ValidateId(id);
        bool added;
        lock (_writeGate)
            added = _lists.GetOrAdd(name, static _ => new ConcurrentDictionary<ulong, byte>()).TryAdd(id, 0);
        if (added) Raise(name, [id]);
        return added;
    }

    /// <summary>Removes an ID. False if the list or the ID wasn't there. An emptied list still exists.</summary>
    public bool Remove(string name, ulong id)
    {
        ValidateName(name);
        bool removed;
        lock (_writeGate)
            removed = _lists.TryGetValue(name, out ConcurrentDictionary<ulong, byte>? list) && list.TryRemove(id, out _);
        if (removed) Raise(name, [id]);
        return removed;
    }

    /// <summary>Removes a whole list. False if there was no such list.</summary>
    public bool Delete(string name)
    {
        ValidateName(name);
        ConcurrentDictionary<ulong, byte>? old;
        lock (_writeGate)
        {
            if (!_lists.TryRemove(name, out old)) return false;
        }
        Raise(name, [.. old.Keys]);
        return true;
    }

    /// <summary>A copy of a list's IDs; empty if there is no such list.</summary>
    public ulong[] Get(string name)
    {
        ValidateName(name);
        return _lists.TryGetValue(name, out ConcurrentDictionary<ulong, byte>? list) ? [.. list.Keys] : [];
    }

    /// <summary>The names of the lists that hold this ID.</summary>
    public string[] ListsContaining(ulong id)
    {
        List<string> names = [];
        foreach (KeyValuePair<string, ConcurrentDictionary<ulong, byte>> list in _lists)
        {
            if (list.Value.ContainsKey(id)) names.Add(list.Key);
        }
        return [.. names];
    }

    /// <summary>The names of every list.</summary>
    public string[] Names => [.. _lists.Keys];

    private void Raise(string name, List<ulong> changed)
    {
        if (changed.Count > 0) _changed?.Invoke(name, changed);
    }

    private static void ValidateName(string name) => ArgumentException.ThrowIfNullOrWhiteSpace(name);

    private static void ValidateId(ulong id)
    {
        if (id == 0) throw new ArgumentOutOfRangeException(nameof(id), "0 is not a Discord ID.");
    }
}

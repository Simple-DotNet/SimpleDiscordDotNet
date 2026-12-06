using SimpleDiscordNet.Sharding.Models;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// The cluster's members in succession order. The original coordinator is always position 1, and the
/// workers follow in the order they joined. Positions are renumbered on every change, so they are
/// always 1, 2, 3 and so on with no gaps or repeats.
/// Example: var members = new SuccessionManager(); members.SetOriginal("coordinator", url); members.AddWorker("worker-1", url);
/// </summary>
internal sealed class SuccessionManager
{
    private readonly List<SuccessionEntry> _entries = [];
    private readonly object _lock = new();

    /// <summary>
    /// Puts the original coordinator at position 1, replacing any earlier entry for it.
    /// </summary>
    public void SetOriginal(string processId, string url)
    {
        lock (_lock)
        {
            _entries.RemoveAll(e => e.IsOriginalCoordinator || e.ProcessId == processId);
            _entries.Insert(0, new SuccessionEntry(0, processId, url, true));
            Renumber();
        }
    }

    /// <summary>
    /// Adds a worker at the end. A worker already listed keeps its place, with its address updated.
    /// Returns its position.
    /// </summary>
    public int AddWorker(string processId, string url)
    {
        lock (_lock)
        {
            int index = _entries.FindIndex(e => e.ProcessId == processId);
            if (index >= 0)
                _entries[index] = _entries[index] with { Url = url };
            else
                _entries.Add(new SuccessionEntry(0, processId, url, false));
            Renumber();
            return _entries.FindIndex(e => e.ProcessId == processId) + 1;
        }
    }

    /// <summary>
    /// Removes a member. True if it was listed.
    /// </summary>
    public bool Remove(string processId)
    {
        lock (_lock)
        {
            bool removed = _entries.RemoveAll(e => e.ProcessId == processId) > 0;
            if (removed) Renumber();
            return removed;
        }
    }

    public bool Contains(string processId)
    {
        lock (_lock)
        {
            return _entries.Exists(e => e.ProcessId == processId);
        }
    }

    /// <summary>
    /// Gets the position of a member (1-based), or -1 if it isn't listed.
    /// </summary>
    public int GetPosition(string processId)
    {
        lock (_lock)
        {
            int index = _entries.FindIndex(e => e.ProcessId == processId);
            return index < 0 ? -1 : index + 1;
        }
    }

    public List<SuccessionEntry> GetAll()
    {
        lock (_lock)
        {
            return _entries.ToList();
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Replaces the list, in the given positions' order. Entries whose ID or address <see cref="ClusterId"/> refuses
    /// (missing, too long, with a control, space or invisible formatting character, or an address that isn't plain http
    /// or https) are skipped, so a list from another node can't put such values in this node's log or probes.
    /// </summary>
    public void LoadFrom(IEnumerable<SuccessionEntry>? entries)
    {
        lock (_lock)
        {
            _entries.Clear();
            foreach (SuccessionEntry entry in (entries ?? []).Where(static e => e is not null).OrderBy(e => e.Position))
            {
                if (!ClusterId.IsValidId(entry.ProcessId) || !ClusterId.IsValidUrl(entry.Url)) continue;
                if (_entries.Exists(e => e.ProcessId == entry.ProcessId)) continue;
                _entries.Add(entry);
            }

            // The original coordinator always comes first
            int original = _entries.FindIndex(e => e.IsOriginalCoordinator);
            if (original > 0)
            {
                SuccessionEntry entry = _entries[original];
                _entries.RemoveAt(original);
                _entries.Insert(0, entry);
            }
            Renumber();
        }
    }

    private void Renumber()
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            _entries[i] = _entries[i] with { Position = i + 1 };
        }
    }
}

namespace SimpleDiscordNet.Hosting;

/// <summary>Who a button, menu or modal click in a hosted server goes to.</summary>
internal enum ComponentOwner
{
    /// <summary>The record doesn't cover the message: the custom_id decides (a client's unless the bot handles it).</summary>
    Unknown,
    Client,
    Bot,
}

/// <summary>
/// One hosted server's record of what its clients made through the host: the messages the host created or edited for
/// them (from Discord's replies, and from MESSAGE_CREATE events of their interactions' replies) and the interactions it
/// passed to them. A click on a message tells which of these it is by the message's ID or by the interaction the message
/// answered (message.interaction_metadata.id). The record is complete from a point in time on (the host's start, then
/// moved forward by what is dropped for space or age), so a message newer than that and not in it is the bot's own; an
/// older one is unknown. What a removed client made stays in it as nobody's (see <see cref="ReleaseClient"/>), which is
/// unknown too: it isn't the next client's, but it isn't the bot's own either.
/// <list type="bullet">
/// <item>Messages: the last <see cref="MaxMessages"/> per server, for <see cref="MessageWindow"/>.</item>
/// <item>Interactions: the last <see cref="MaxInteractions"/> per server, for <see cref="InteractionWindow"/>. Discord's
/// interaction tokens last 15 minutes, but the messages that answer an interaction keep its ID for good, so a click
/// hours later still names it.</item>
/// </list>
/// </summary>
internal sealed class HostComponentRecord
{
    public const int MaxMessages = 2_000;
    public const int MaxInteractions = 1_000;
    public static readonly TimeSpan MessageWindow = TimeSpan.FromDays(7);
    public static readonly TimeSpan InteractionWindow = TimeSpan.FromDays(1);

    /// <summary>Clock difference allowed between Discord's IDs and this machine at start.</summary>
    private static readonly long StartMarginMs = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
    private const long DiscordEpochMs = 1_420_070_400_000;

    private readonly Lock _gate = new();
    private readonly Ids _messages;
    private readonly Ids _interactions;

    /// <param name="startedMs">When the host started recording, in Unix milliseconds.</param>
    public HostComponentRecord(long startedMs)
    {
        _messages = new Ids(MaxMessages, (long)MessageWindow.TotalMilliseconds, startedMs + StartMarginMs);
        _interactions = new Ids(MaxInteractions, (long)InteractionWindow.TotalMilliseconds, startedMs + StartMarginMs);
    }

    /// <param name="released">True when the client that made the message was removed meanwhile (see <see cref="ReleaseClient"/>).</param>
    public void AddMessage(ulong id, long nowMs, bool released = false)
    {
        lock (_gate) _messages.Add(id, released, nowMs);
    }

    public void AddInteraction(ulong id, long nowMs)
    {
        lock (_gate) _interactions.Add(id, released: false, nowMs);
    }

    /// <summary>Records a message that answers an interaction, for whoever the interaction is recorded for; nothing when it isn't.</summary>
    public void AddReply(ulong answered, ulong message, long nowMs)
    {
        lock (_gate)
        {
            if (_interactions.Find(answered) is { } released) _messages.Add(message, released, nowMs);
        }
    }

    /// <summary>
    /// The server's client was removed: what it made is nobody's from now on. A client added later (the same one with a
    /// new key, say) may edit those messages, and a click on them goes by its custom_id.
    /// </summary>
    public void ReleaseClient()
    {
        lock (_gate)
        {
            _messages.Release();
            _interactions.Release();
        }
    }

    /// <summary>
    /// Who a click on a message goes to. <paramref name="answered"/> is the interaction the message answers (0 when
    /// none); <paramref name="webhook"/> is true for a webhook's message that doesn't answer an interaction, which the
    /// record can't cover (a webhook call without wait=true doesn't say which message it made).
    /// </summary>
    public ComponentOwner OwnerOf(ulong message, ulong answered, bool webhook, long nowMs)
    {
        lock (_gate)
        {
            if (_messages.Find(message) == false || _interactions.Find(answered) == false) return ComponentOwner.Client;
            if (answered != 0) return _interactions.Covers(answered, nowMs) ? ComponentOwner.Bot : ComponentOwner.Unknown;
            if (webhook || message == 0) return ComponentOwner.Unknown;
            return _messages.Covers(message, nowMs) ? ComponentOwner.Bot : ComponentOwner.Unknown;
        }
    }

    /// <summary>Drops what is too old. True when nothing is left: a new record would then answer the same.</summary>
    public bool Prune(long nowMs)
    {
        lock (_gate)
        {
            _messages.Prune(nowMs);
            _interactions.Prune(nowMs);
            return _messages.IsEmpty && _interactions.IsEmpty;
        }
    }

    /// <summary>When a Discord ID (snowflake) was made, in Unix milliseconds.</summary>
    internal static long TimeOf(ulong id) => (long)(id >> 22) + DiscordEpochMs;

    /// <summary>IDs kept in the order added, at most a number of them and for a time, and the point the set is complete from.</summary>
    private sealed class Ids(int max, long windowMs, long completeFromMs)
    {
        private readonly Dictionary<ulong, bool> _released = [];
        private readonly Queue<ulong> _order = new();
        private long _completeFrom = completeFromMs;

        public bool IsEmpty => _released.Count == 0;

        public void Add(ulong id, bool released, long nowMs)
        {
            if (id == 0 || !_released.TryAdd(id, released)) return;
            _order.Enqueue(id);
            while (_order.Count > max) Drop(_order.Dequeue());
            Prune(nowMs);
        }

        /// <summary>False for an ID of the server's client, true for one of a client removed since, null when it isn't here.</summary>
        public bool? Find(ulong id) => _released.TryGetValue(id, out bool released) ? released : null;

        public void Release()
        {
            foreach (ulong id in _order) _released[id] = true;
        }

        /// <summary>True for an ID that isn't here but would be if a client had made it: it was made after the point the set is complete from.</summary>
        public bool Covers(ulong id, long nowMs) => !_released.ContainsKey(id) && TimeOf(id) > Math.Max(_completeFrom, nowMs - windowMs);

        public void Prune(long nowMs)
        {
            long cutoff = nowMs - windowMs;
            while (_order.Count > 0 && TimeOf(_order.Peek()) < cutoff) Drop(_order.Dequeue());
        }

        private void Drop(ulong id)
        {
            _released.Remove(id);
            // Anything made up to the dropped one may have been dropped too
            _completeFrom = Math.Max(_completeFrom, TimeOf(id));
        }
    }
}

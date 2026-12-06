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
/// older one is unknown.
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

    public void AddMessage(ulong id, long nowMs)
    {
        lock (_gate) _messages.Add(id, nowMs);
    }

    public void AddInteraction(ulong id, long nowMs)
    {
        lock (_gate) _interactions.Add(id, nowMs);
    }

    public bool HasInteraction(ulong id)
    {
        lock (_gate) return _interactions.Contains(id);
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
            if ((message != 0 && _messages.Contains(message)) || (answered != 0 && _interactions.Contains(answered))) return ComponentOwner.Client;
            if (answered != 0) return _interactions.Covers(answered, nowMs) ? ComponentOwner.Bot : ComponentOwner.Unknown;
            if (webhook || message == 0) return ComponentOwner.Unknown;
            return _messages.Covers(message, nowMs) ? ComponentOwner.Bot : ComponentOwner.Unknown;
        }
    }

    public void Prune(long nowMs)
    {
        lock (_gate)
        {
            _messages.Prune(nowMs);
            _interactions.Prune(nowMs);
        }
    }

    /// <summary>When a Discord ID (snowflake) was made, in Unix milliseconds.</summary>
    internal static long TimeOf(ulong id) => (long)(id >> 22) + DiscordEpochMs;

    /// <summary>IDs kept in the order added, at most a number of them and for a time, and the point the set is complete from.</summary>
    private sealed class Ids(int max, long windowMs, long completeFromMs)
    {
        private readonly HashSet<ulong> _set = [];
        private readonly Queue<ulong> _order = new();
        private long _completeFrom = completeFromMs;

        public void Add(ulong id, long nowMs)
        {
            if (id == 0 || !_set.Add(id)) return;
            _order.Enqueue(id);
            while (_order.Count > max) Drop(_order.Dequeue());
            Prune(nowMs);
        }

        public bool Contains(ulong id) => _set.Contains(id);

        /// <summary>True when the set would hold the ID if it had been added: it was made after the point the set is complete from.</summary>
        public bool Covers(ulong id, long nowMs) => TimeOf(id) > Math.Max(_completeFrom, nowMs - windowMs);

        public void Prune(long nowMs)
        {
            long cutoff = nowMs - windowMs;
            while (_order.Count > 0 && TimeOf(_order.Peek()) < cutoff) Drop(_order.Dequeue());
        }

        private void Drop(ulong id)
        {
            _set.Remove(id);
            // Anything made up to the dropped one may have been dropped too
            _completeFrom = Math.Max(_completeFrom, TimeOf(id));
        }
    }
}

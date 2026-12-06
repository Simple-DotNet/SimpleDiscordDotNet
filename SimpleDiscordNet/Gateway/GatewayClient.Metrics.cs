using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace SimpleDiscordNet.Gateway;

/// <summary>
/// What this connection knows about itself: the guilds Discord placed on it, how many events it has
/// received, and how long Discord takes to answer a heartbeat.
/// </summary>
internal sealed partial class GatewayClient
{
    private readonly ConcurrentDictionary<ulong, byte> _guildIds = new();
    private long _dispatchCount;
    private long _interactionCount;
    private long _heartbeatSentAt;
    private volatile int _latencyMs = -1;
    private long _reconnects;
    private long _resumes;
    private volatile int _lastCloseCode;
    private long _lastCloseAtMs;
    // Discord has about 80 event names; each count is one atomic add. The names come from the server, so the map is
    // bounded: past MaxEventTypes names, or for a name longer than MaxEventNameLength, the event counts under OtherEvents
    private readonly ConcurrentDictionary<string, StrongBox<long>> _eventsByType = new(StringComparer.Ordinal);

    /// <summary>The most event names counted on their own; about three times the names Discord has.</summary>
    internal const int MaxEventTypes = 256;

    /// <summary>The longest event name counted on its own; Discord's event names are far shorter.</summary>
    internal const int MaxEventNameLength = 64;

    /// <summary>The name events are counted under once <see cref="MaxEventTypes"/> is reached, or when their name is too long.</summary>
    internal const string OtherEvents = "(other)";

    /// <summary>
    /// False once this connection has stopped for good: after a clean disconnect, after Dispose, or
    /// after a close code Discord says must not be retried (bad token, invalid shard, sharding required).
    /// </summary>
    internal bool WillReconnect => _autoReconnect;

    /// <summary>
    /// Time between the oldest unanswered heartbeat and Discord's acknowledgement, in milliseconds. -1 until the
    /// current connection's first acknowledgement, so a reconnect doesn't keep showing the old connection's value.
    /// </summary>
    internal int LatencyMs => _latencyMs;

    /// <summary>Gateway dispatches received since the connection was created.</summary>
    internal long DispatchCount => Interlocked.Read(ref _dispatchCount);

    /// <summary>INTERACTION_CREATE dispatches received since the connection was created.</summary>
    internal long InteractionCount => Interlocked.Read(ref _interactionCount);

    /// <summary>Times the connection was opened again after it dropped. Failed attempts aren't counted.</summary>
    internal long Reconnects => Interlocked.Read(ref _reconnects);

    /// <summary>Times Discord accepted a resume, picking up the old session without a new login.</summary>
    internal long Resumes => Interlocked.Read(ref _resumes);

    /// <summary>The last close code Discord sent, or 0 if none yet.</summary>
    internal int LastCloseCode => _lastCloseCode;

    /// <summary>When the last close code arrived, or null if none yet.</summary>
    internal DateTimeOffset? LastCloseAt => Interlocked.Read(ref _lastCloseAtMs) is var ms and > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    /// <summary>Sends waiting for room under the per-connection send limit.</summary>
    internal int SendsWaiting => _sendBudget.Waiting;

    /// <summary>
    /// Events received since the connection was created, by event name. Names past the first <see cref="MaxEventTypes"/>,
    /// and names longer than <see cref="MaxEventNameLength"/>, are counted together under <see cref="OtherEvents"/>.
    /// </summary>
    internal Dictionary<string, long> GetEventsByType()
    {
        Dictionary<string, long> counts = new(_eventsByType.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, StrongBox<long>> entry in _eventsByType)
            counts[entry.Key] = Interlocked.Read(ref entry.Value.Value);
        return counts;
    }

    /// <summary>Number of guilds Discord has placed on this connection.</summary>
    internal int GuildCount => _guildIds.Count;

    /// <summary>The guilds Discord has placed on this connection.</summary>
    internal ulong[] GetGuildIds() => _guildIds.Keys.ToArray();

    /// <summary>True when Discord has placed this guild on this connection.</summary>
    internal bool HasGuild(ulong guildId) => _guildIds.ContainsKey(guildId);

    private void CountDispatch(string? eventName)
    {
        Interlocked.Increment(ref _dispatchCount);
        if (eventName is null) return;
        if (eventName == "INTERACTION_CREATE")
            Interlocked.Increment(ref _interactionCount);
        if (!_eventsByType.TryGetValue(eventName, out StrongBox<long>? box))
        {
            // Names added at the same moment may each pass the count check, and OtherEvents comes on top, so the map
            // can end a few entries past the cap, but it can't keep growing
            string key = eventName.Length <= MaxEventNameLength && _eventsByType.Count < MaxEventTypes ? eventName : OtherEvents;
            box = _eventsByType.GetOrAdd(key, static _ => new StrongBox<long>());
        }
        Interlocked.Increment(ref box.Value);
    }

    private void RecordReconnect() => Interlocked.Increment(ref _reconnects);

    private void RecordResume() => Interlocked.Increment(ref _resumes);

    private void RecordClose(int closeCode)
    {
        _lastCloseCode = closeCode;
        Interlocked.Exchange(ref _lastCloseAtMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// A new session starts from READY, which lists every guild on this connection (as unavailable
    /// until its GUILD_CREATE arrives), so the list is rebuilt from it.
    /// </summary>
    private void TrackReadyGuilds(JsonElement data)
    {
        _guildIds.Clear();
        if (!data.TryGetProperty("guilds", out JsonElement guilds) || guilds.ValueKind != JsonValueKind.Array) return;

        foreach (JsonElement guild in guilds.EnumerateArray())
        {
            if (guild.TryGetProperty("id", out JsonElement id))
                _guildIds.TryAdd(id.GetDiscordId(), 0);
        }
    }

    private void TrackGuildAdded(JsonElement data)
    {
        if (data.TryGetProperty("id", out JsonElement id))
            _guildIds.TryAdd(id.GetDiscordId(), 0);
    }

    // Only called when the bot really left the guild. An "unavailable" GUILD_DELETE is an outage, and the guild stays.
    private void TrackGuildRemoved(ulong guildId) => _guildIds.TryRemove(guildId, out _);

    // Keeps the time of the oldest heartbeat not yet acknowledged: a second heartbeat sent before the ack (Discord
    // asked for one, or one ack was missed) must not move it, or the latency would read too low
    private void RecordHeartbeatSent() => Interlocked.CompareExchange(ref _heartbeatSentAt, Stopwatch.GetTimestamp(), 0);

    private void RecordHeartbeatAck()
    {
        // Taken, so an ack for a later heartbeat doesn't measure from the one already answered
        long sentAt = Interlocked.Exchange(ref _heartbeatSentAt, 0);
        if (sentAt != 0)
            _latencyMs = (int)Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds;
    }

    /// <summary>A new connection: its latency is unknown until its first acknowledgement.</summary>
    private void ResetHeartbeatLatency()
    {
        Interlocked.Exchange(ref _heartbeatSentAt, 0);
        _latencyMs = -1;
    }
}

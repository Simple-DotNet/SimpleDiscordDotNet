using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Rest;

namespace SimpleDiscordNet.Statistics;

/// <summary>
/// Counts what happens per server and for the token. Every count is one atomic add on the thread where it happens;
/// a loop once a second turns the counts into rates and recent averages, drops replies that never came, and raises warnings.
/// </summary>
internal sealed class StatisticsCollector : IRestObserver
{
    // Discord's first snowflake time: 2015-01-01 UTC, in Unix milliseconds
    private const long DiscordEpochMs = 1420070400000;
    private const double SlowReplyMs = 2500;
    private static readonly double ReplyDeadlineMs = DiscordLimits.InteractionReplyDeadline.TotalMilliseconds;
    private const int InvalidRequestWarning = DiscordLimits.InvalidRequestsPerWindow / 2;
    private static readonly TimeSpan WarningGap = TimeSpan.FromMinutes(1);

    /// <summary>The server whose work is running on this flow, set while a server's handler runs or by a raw REST call.</summary>
    internal static readonly AsyncLocal<ulong> CurrentGuild = new();

    private readonly ConcurrentDictionary<ulong, ServerCounters> _servers = new();
    // Interaction ID -> when it arrived and its server, until the first reply
    private readonly ConcurrentDictionary<ulong, (long ReceivedAt, ulong GuildId)> _waitingReplies = new();
    private readonly ConcurrentQueue<StatisticsWarning> _warnings = new();
    // Only the loop reads and writes this
    private readonly Dictionary<(StatisticsWarningKind, long), DateTimeOffset> _lastWarned = [];
    private readonly Func<ulong, ulong?> _channelToGuild;
    private readonly bool _rawMode;

    // 10 one-minute buckets of 401, 403 and 429 replies, and the minute each holds. The lock keeps a count made at the
    // turn of a minute from being wiped by the reset of its bucket
    private readonly long[] _invalidByMinute = new long[10];
    private readonly long[] _invalidMinuteStamp = new long[10];
    private readonly Lock _invalidLock = new();

    /// <summary>
    /// A server's statistics are dropped when nothing was counted for it for this long and no connection in this
    /// process has it. A server on one of this process's connections keeps its statistics however quiet it is.
    /// Checked every <see cref="IdleCheckSeconds"/> seconds.
    /// </summary>
    internal static readonly TimeSpan IdleServerLimit = TimeSpan.FromMinutes(10);
    internal const double IdleCheckSeconds = 60;

    // Only the loop reads and writes this
    private double _sinceIdleCheck;

    private long _restCalls;
    private long _rest429s;

    // REST calls and 429s per shard since the bot started. Unlike the per-server counts they are never dropped, so a
    // shard's totals don't fall when one of its servers' statistics are
    private readonly ConcurrentDictionary<int, ShardRestCounters> _restByShard = new();

    /// <summary>
    /// The shard a server is on, under the shard count of the moment, or null while the count isn't known. Set by the
    /// bot; a call made while it (or its answer) is null isn't counted for any shard.
    /// </summary>
    internal Func<ulong, int?>? ShardOf { get; set; }

    /// <summary>
    /// REST calls about a shard's servers, and how many Discord answered with 429, since the bot started. A call is
    /// counted for the shard its server was on when it was made.
    /// </summary>
    public (long Calls, long RateLimited) GetShardRest(int shardId)
        => _restByShard.TryGetValue(shardId, out ShardRestCounters? counters)
            ? (Interlocked.Read(ref counters.Calls), Interlocked.Read(ref counters.RateLimited))
            : (0, 0);

    private ShardRestCounters? ShardCounters(ulong guildId)
    {
        if (ShardOf?.Invoke(guildId) is not { } shard) return null;
        return _restByShard.TryGetValue(shard, out ShardRestCounters? found) ? found : _restByShard.GetOrAdd(shard, static _ => new ShardRestCounters());
    }

    // Times the waits for interaction replies, stamps warnings and spaces the traffic-control failure log
    private readonly TimeProvider _time;

    // When a failure of traffic control's check was last logged, or null before the first
    private DateTimeOffset? _trafficErrorLoggedAt;

    /// <param name="channelToGuild">Finds a channel's server, from the cache; returns null when not known.</param>
    /// <param name="rawMode">In raw mode another program may answer interactions, so missing replies aren't counted.</param>
    /// <param name="time">The clock; tests pass one they move themselves.</param>
    public StatisticsCollector(Func<ulong, ulong?> channelToGuild, bool rawMode, TimeProvider? time = null)
    {
        _channelToGuild = channelToGuild;
        _rawMode = rawMode;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Moves heavy servers between stages once a second. Set by the bot.</summary>
    internal TrafficControl? Traffic { get; set; }

    /// <summary>Raised from the statistics loop. Handlers must not block it for long.</summary>
    public event Action<StatisticsWarning>? Warning;

    public long RestCalls => Interlocked.Read(ref _restCalls);
    public long Rest429s => Interlocked.Read(ref _rest429s);
    public int ServerCount => _servers.Count;

    public int InvalidRequestsLast10Minutes
    {
        get
        {
            long minute = Environment.TickCount64 / 60_000;
            long total = 0;
            lock (_invalidLock)
            {
                for (int i = 0; i < _invalidByMinute.Length; i++)
                {
                    if (minute - _invalidMinuteStamp[i] < _invalidByMinute.Length)
                        total += _invalidByMinute[i];
                }
            }
            return (int)Math.Min(int.MaxValue, total);
        }
    }

    /// <summary>Counts one gateway event. Called on the receive loop, so it only reads a few fields.</summary>
    public void OnDispatch(string name, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return;

        // Events about a server carry guild_id; the server's own events carry it as id
        ulong guildId = ReadId(data, "guild_id"u8);
        if (guildId == 0 && name.StartsWith("GUILD_", StringComparison.Ordinal) && !data.TryGetProperty("guild_id"u8, out _))
            guildId = ReadId(data, "id"u8);

        if (name == "GUILD_DELETE")
        {
            // Unavailable means an outage, not that the bot left
            if (guildId != 0 && !(data.TryGetProperty("unavailable", out JsonElement unavailable) && unavailable.ValueKind == JsonValueKind.True))
                _servers.TryRemove(guildId, out _);
            return;
        }
        if (guildId == 0) return;

        ServerCounters counters = For(guildId);
        Interlocked.Increment(ref counters.Events);
        if (name == "MESSAGE_CREATE")
            counters.CountMessage(ReadId(data, "channel_id"u8));

        if (name is "MESSAGE_CREATE" or "INTERACTION_CREATE" && ReadId(data, "id"u8) is var id and > 0)
        {
            long delayMs = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ((long)(id >> 22) + DiscordEpochMs));
            Interlocked.Add(ref counters.DelayMsTotal, delayMs);
            Interlocked.Increment(ref counters.DelayCount);

            if (name == "INTERACTION_CREATE")
                _waitingReplies[id] = (_time.GetTimestamp(), guildId);
        }
    }

    /// <summary>Counts a gateway message the bot sent for a server.</summary>
    public void OnGatewaySend(ulong guildId)
    {
        if (guildId != 0)
            Interlocked.Increment(ref For(guildId).GatewaySends);
    }

    public void Completed(string route, int status, long startedAt)
    {
        long elapsedMs = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        Interlocked.Increment(ref _restCalls);
        if (status is 401 or 403)
            CountInvalid();

        // The first reply to an interaction is a POST to /interactions/{id}/{token}/callback. Only one Discord accepted
        // answers it: a refused one (404 once the token expired, 400 for a bad reply, or no answer at all) leaves the
        // interaction waiting, so a later reply that is accepted in time still counts, and the loop counts it as
        // missed once its 3 seconds are over.
        if (status is >= 200 and < 300
            && route.StartsWith("/interactions/", StringComparison.Ordinal) && ReadSegmentId(route, "/interactions/".Length) is var interactionId and > 0
            && _waitingReplies.TryRemove(interactionId, out var waiting))
        {
            // Measured when Discord's answer arrived, so it includes the reply's own round trip
            double replyMs = _time.GetElapsedTime(waiting.ReceivedAt).TotalMilliseconds;
            ServerCounters server = For(waiting.GuildId);
            Interlocked.Add(ref server.ReplyMsTotal, (long)replyMs);
            Interlocked.Increment(ref server.Replies);
            if (replyMs > SlowReplyMs)
            {
                Interlocked.Increment(ref server.SlowReplies);
                Warn(StatisticsWarningKind.SlowInteractionReply, null, waiting.GuildId, replyMs, ReplyDeadlineMs,
                    $"A reply in server {waiting.GuildId} took {replyMs:F0} ms; Discord allows 3000 ms.");
            }
        }

        ulong guildId = GuildOf(route);
        if (guildId == 0) return;

        ServerCounters counters = For(guildId);
        Interlocked.Increment(ref counters.RestCalls);
        Interlocked.Add(ref counters.RestMsTotal, elapsedMs);
        if (status == 0 || (status >= 400 && status != 429))
            Interlocked.Increment(ref counters.RestErrors);
        if (ShardCounters(guildId) is { } shard)
            Interlocked.Increment(ref shard.Calls);
    }

    public void RateLimited(string route, bool shared)
    {
        Interlocked.Increment(ref _rest429s);
        // Discord doesn't count a shared-scope 429 towards the IP block
        if (!shared) CountInvalid();
        ulong guildId = GuildOf(route);
        if (guildId == 0) return;

        Interlocked.Increment(ref For(guildId).Rest429s);
        if (ShardCounters(guildId) is { } shard)
            Interlocked.Increment(ref shard.RateLimited);
        Warn(StatisticsWarningKind.RestRateLimited, null, guildId, 1, 0,
            $"Discord rate-limited a REST call for server {guildId} ({RestRoute.Redact(route)}).");
    }

    /// <summary>Queues a warning for the loop, which raises it unless the same one was raised in the last minute.</summary>
    public void Warn(StatisticsWarningKind kind, int? shardId, ulong? guildId, double value, double limit, string message)
    {
        if (Warning is null) return;
        _warnings.Enqueue(new StatisticsWarning
        {
            Kind = kind, ShardId = shardId, GuildId = guildId, Value = value, Limit = limit, Message = message, Timestamp = _time.GetUtcNow()
        });
    }

    public ServerStatistics? GetServer(ulong guildId, int shardId, int memberRequestsWaiting)
        => _servers.TryGetValue(guildId, out ServerCounters? counters) ? counters.ToStatistics(guildId, shardId, memberRequestsWaiting) : null;

    public IEnumerable<KeyValuePair<ulong, ServerCounters>> Servers => _servers;

    public void Forget(ulong guildId) => _servers.TryRemove(guildId, out _);

    /// <summary>Runs until cancelled: once a second, updates rates and averages, drops replies that never came, and raises warnings.</summary>
    public async Task RunAsync(Func<IEnumerable<(int ShardId, GatewayClient Gateway)>> shards, CancellationToken ct)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        long last = Stopwatch.GetTimestamp();
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                double seconds = Stopwatch.GetElapsedTime(last).TotalSeconds;
                last = Stopwatch.GetTimestamp();
                Tick(seconds, shards());
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping
        }
    }

    internal void Tick(double seconds, IEnumerable<(int ShardId, GatewayClient Gateway)> shards)
    {
        List<(int ShardId, GatewayClient Gateway)> connections = [.. shards];
        foreach (ServerCounters counters in _servers.Values)
            counters.Sample(seconds);

        _sinceIdleCheck += Math.Max(0, seconds);
        if (_sinceIdleCheck >= IdleCheckSeconds)
        {
            _sinceIdleCheck = 0;
            DropIdleServers(connections);
        }

        long now = _time.GetTimestamp();
        foreach ((ulong id, (long receivedAt, ulong guildId)) in _waitingReplies)
        {
            double waitedMs = _time.GetElapsedTime(receivedAt, now).TotalMilliseconds;
            if (waitedMs <= ReplyDeadlineMs || !_waitingReplies.TryRemove(id, out _)) continue;
            if (_rawMode) continue;

            Interlocked.Increment(ref For(guildId).MissedInteractions);
            Warn(StatisticsWarningKind.MissedInteraction, null, guildId, waitedMs, ReplyDeadlineMs,
                $"A command in server {guildId} got no reply within 3 seconds.");
        }

        foreach ((int shardId, GatewayClient gateway) in connections)
        {
            (int used, int limit) = gateway.GetSendWindow();
            if (used >= limit * 0.9)
                Warn(StatisticsWarningKind.GatewaySendsNearLimit, shardId, null, used, limit,
                    $"Shard {shardId} sent {used} of {limit} gateway messages this minute; more will wait.");
        }

        int invalid = InvalidRequestsLast10Minutes;
        if (invalid >= InvalidRequestWarning)
            Warn(StatisticsWarningKind.InvalidRequestsHigh, null, null, invalid, 10_000,
                $"{invalid} replies of 401, 403 or 429 in 10 minutes; Discord blocks the IP address at 10,000.");

        if (Traffic is { } traffic)
        {
            try
            {
                traffic.Evaluate(_servers, invalid, _time.GetUtcNow());
            }
            catch (Exception ex)
            {
                // A failure here must not stop the statistics; the next second tries again. It is logged, at most
                // once a minute, so traffic control failing every second is seen without flooding the log
                ReportTrafficError(traffic, ex);
            }
        }

        RaiseWarnings();
    }

    /// <summary>Logs a failure of traffic control's check through its log, unless one was logged in the last minute.</summary>
    private void ReportTrafficError(TrafficControl traffic, Exception ex)
    {
        DateTimeOffset now = _time.GetUtcNow();
        if (_trafficErrorLoggedAt is { } last && now - last < WarningGap) return;
        _trafficErrorLoggedAt = now;
        try
        {
            traffic.Log?.Invoke($"Traffic control's check of the servers failed: {ex.Message} It is tried again every second; this is logged at most once a minute.", ex);
        }
        catch (Exception)
        {
            // A log that fails has nowhere left to report to, and must not stop the statistics
        }
    }

    /// <summary>
    /// Drops the statistics of servers with nothing counted for <see cref="IdleServerLimit"/> that no connection here
    /// has, so servers the bot left without a GUILD_DELETE being seen here, or that were only named in REST calls,
    /// don't stay for the life of the bot. A count made while a server is dropped may be lost.
    /// </summary>
    private void DropIdleServers(List<(int ShardId, GatewayClient Gateway)> connections)
    {
        double limit = IdleServerLimit.TotalSeconds;
        foreach ((ulong guildId, ServerCounters counters) in _servers)
        {
            if (counters.IdleSeconds < limit) continue;
            bool onConnection = false;
            foreach ((_, GatewayClient gateway) in connections)
            {
                if (!gateway.HasGuild(guildId)) continue;
                onConnection = true;
                break;
            }
            // Only this entry: a new one made meanwhile for the same server stays
            if (!onConnection) _servers.TryRemove(KeyValuePair.Create(guildId, counters));
        }
    }

    private void RaiseWarnings()
    {
        Action<StatisticsWarning>? handlers = Warning;
        while (_warnings.TryDequeue(out StatisticsWarning? warning))
        {
            (StatisticsWarningKind, long) key = (warning.Kind, warning.ShardId ?? (long)(warning.GuildId ?? 0));
            if (_lastWarned.TryGetValue(key, out DateTimeOffset at) && warning.Timestamp - at < WarningGap) continue;
            _lastWarned[key] = warning.Timestamp;
            if (handlers is null) continue;

            foreach (Action<StatisticsWarning> handler in handlers.GetInvocationList().Cast<Action<StatisticsWarning>>())
            {
                try { handler(warning); }
                catch (Exception) { /* A broken handler must not stop the statistics or the other handlers */ }
            }
        }

        // Forget old entries so a bot in many servers doesn't keep one per server for ever
        if (_lastWarned.Count > 1000)
        {
            DateTimeOffset cutoff = _time.GetUtcNow() - WarningGap;
            foreach (var entry in _lastWarned.Where(e => e.Value < cutoff).ToList())
                _lastWarned.Remove(entry.Key);
        }
    }

    /// <summary>
    /// Counts one refused call in this minute's bucket. The bucket is reset and its minute set in one step under the
    /// lock, so a count made by another thread at the turn of the minute can't land between them and be wiped. Only
    /// 401, 403 and 429 replies get here, so the lock is rarely taken.
    /// </summary>
    private void CountInvalid()
    {
        long minute = Environment.TickCount64 / 60_000;
        int slot = (int)(minute % _invalidByMinute.Length);
        lock (_invalidLock)
        {
            if (_invalidMinuteStamp[slot] != minute)
            {
                _invalidMinuteStamp[slot] = minute;
                _invalidByMinute[slot] = 0;
            }
            _invalidByMinute[slot]++;
        }
    }

    private ServerCounters For(ulong guildId)
        => _servers.TryGetValue(guildId, out ServerCounters? found) ? found : _servers.GetOrAdd(guildId, static _ => new ServerCounters());

    /// <summary>
    /// The server a REST call is about: the server whose handler made it, else the server in the route,
    /// else the server of the channel in the route. 0 when none is known.
    /// </summary>
    internal ulong GuildOf(string route)
    {
        if (CurrentGuild.Value is var current and not 0) return current;
        if (route.StartsWith("/guilds/", StringComparison.Ordinal))
            return ReadSegmentId(route, "/guilds/".Length);
        if (route.StartsWith("/channels/", StringComparison.Ordinal) && ReadSegmentId(route, "/channels/".Length) is var channelId and > 0)
            return _channelToGuild(channelId) ?? 0;
        return 0;
    }

    private static ulong ReadSegmentId(string route, int start)
    {
        int end = route.IndexOfAny(['/', '?'], start);
        ReadOnlySpan<char> segment = end < 0 ? route.AsSpan(start) : route.AsSpan(start, end - start);
        return ulong.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? id : 0;
    }

    private static ulong ReadId(JsonElement data, ReadOnlySpan<byte> property) => Serialization.JsonIds.Read(data, property);
}

/// <summary>One shard's REST totals, added to with Interlocked on any thread.</summary>
internal sealed class ShardRestCounters
{
    public long Calls, RateLimited;
}

/// <summary>
/// One server's counts. The fields are added to with Interlocked on any thread; the Recent and Previous
/// fields belong to the statistics loop.
/// </summary>
internal sealed class ServerCounters
{
    public long Events, GatewaySends, RestCalls, Rest429s, RestErrors, RestMsTotal;
    public long DelayMsTotal, DelayCount, Replies, ReplyMsTotal, SlowReplies, MissedInteractions, Messages;

    private long _prevEvents, _prevRestCalls, _prevRestMs, _prevDelayMs, _prevDelayCount, _prevReplies, _prevReplyMs, _prevRestCount, _prevMessages, _prevActivity;
    private int _eventsPerSecond;

    /// <summary>Seconds since anything was counted for the server, as of the last <see cref="Sample"/>. Only the statistics loop uses it.</summary>
    public double IdleSeconds { get; private set; }
    private double _restMs, _delayMs, _replyMs, _restRateShort, _restRateLong, _messageRate;
    // Messages per channel, kept only while the server is held back, to find its busiest channels for slow mode
    private ConcurrentDictionary<ulong, long>? _channelMessages;

    private const double ShortAlpha = 0.1;    // about the last 10 seconds
    private const double LongAlpha = 1.0 / 60; // about the last minute

    /// <summary>REST calls a second, averaged over about 10 seconds.</summary>
    public double RestRateShort => Volatile.Read(ref _restRateShort);

    /// <summary>REST calls a second, averaged over about 1 minute.</summary>
    public double RestRateLong => Volatile.Read(ref _restRateLong);

    /// <summary>Messages a second from the server's members, averaged over about 10 seconds.</summary>
    public double MessageRate => Volatile.Read(ref _messageRate);

    public void CountMessage(ulong channelId)
    {
        Interlocked.Increment(ref Messages);
        if (channelId != 0 && Volatile.Read(ref _channelMessages) is { } channels)
            channels.AddOrUpdate(channelId, 1, static (_, n) => n + 1);
    }

    /// <summary>Starts or stops counting messages per channel.</summary>
    public void CountChannels(bool on)
    {
        if (on) Interlocked.CompareExchange(ref _channelMessages, new ConcurrentDictionary<ulong, long>(), null);
        else Volatile.Write(ref _channelMessages, null);
    }

    /// <summary>The channels with the most messages since counting started, busiest first.</summary>
    public ulong[] BusiestChannels(int count)
        => Volatile.Read(ref _channelMessages) is { } channels
            ? channels.OrderByDescending(c => c.Value).Take(count).Select(c => c.Key).ToArray()
            : [];

    // Recent averages move a fifth of the way to each second's figure, so they follow the last few seconds
    private const double Smoothing = 0.2;

    public void Sample(double seconds)
    {
        long activity = Interlocked.Read(ref Events) + Interlocked.Read(ref GatewaySends) + Interlocked.Read(ref RestCalls)
            + Interlocked.Read(ref Rest429s) + Interlocked.Read(ref Replies) + Interlocked.Read(ref MissedInteractions);
        if (activity != _prevActivity)
        {
            _prevActivity = activity;
            IdleSeconds = 0;
        }
        else if (seconds > 0)
        {
            IdleSeconds += seconds;
        }

        long events = Interlocked.Read(ref Events);
        if (seconds > 0)
            Volatile.Write(ref _eventsPerSecond, (int)Math.Round((events - _prevEvents) / seconds));
        _prevEvents = events;

        Volatile.Write(ref _restMs, Blend(_restMs, ref _prevRestCalls, ref _prevRestMs, Interlocked.Read(ref RestCalls), Interlocked.Read(ref RestMsTotal)));
        Volatile.Write(ref _delayMs, Blend(_delayMs, ref _prevDelayCount, ref _prevDelayMs, Interlocked.Read(ref DelayCount), Interlocked.Read(ref DelayMsTotal)));
        Volatile.Write(ref _replyMs, Blend(_replyMs, ref _prevReplies, ref _prevReplyMs, Interlocked.Read(ref Replies), Interlocked.Read(ref ReplyMsTotal)));

        if (seconds <= 0) return;
        long calls = Interlocked.Read(ref RestCalls);
        double callRate = (calls - _prevRestCount) / seconds;
        _prevRestCount = calls;
        Volatile.Write(ref _restRateShort, _restRateShort + (callRate - _restRateShort) * ShortAlpha);
        Volatile.Write(ref _restRateLong, _restRateLong + (callRate - _restRateLong) * LongAlpha);

        long messages = Interlocked.Read(ref Messages);
        double messageRate = (messages - _prevMessages) / seconds;
        _prevMessages = messages;
        Volatile.Write(ref _messageRate, _messageRate + (messageRate - _messageRate) * ShortAlpha);
    }

    // Average of this second's items, blended into the recent figure. Seconds without items leave it as it was.
    private static double Blend(double recent, ref long prevCount, ref long prevTotal, long count, long total)
    {
        long newItems = count - prevCount;
        long newTotal = total - prevTotal;
        prevCount = count;
        prevTotal = total;
        if (newItems <= 0) return recent;
        double average = (double)newTotal / newItems;
        return recent == 0 ? average : recent + (average - recent) * Smoothing;
    }

    public ServerStatistics ToStatistics(ulong guildId, int shardId, int memberRequestsWaiting) => new()
    {
        GuildId = guildId,
        ShardId = shardId,
        EventsPerSecond = Volatile.Read(ref _eventsPerSecond),
        Events = Interlocked.Read(ref Events),
        GatewaySends = Interlocked.Read(ref GatewaySends),
        RestCalls = Interlocked.Read(ref RestCalls),
        Rest429s = Interlocked.Read(ref Rest429s),
        RestErrors = Interlocked.Read(ref RestErrors),
        RestResponseMs = Math.Round(Volatile.Read(ref _restMs), 1),
        EventDelayMs = Math.Round(Volatile.Read(ref _delayMs), 1),
        InteractionReplyMs = Math.Round(Volatile.Read(ref _replyMs), 1),
        InteractionsAnswered = Interlocked.Read(ref Replies),
        SlowReplies = Interlocked.Read(ref SlowReplies),
        MissedInteractions = Interlocked.Read(ref MissedInteractions),
        MemberRequestsWaiting = memberRequestsWaiting,
    };
}

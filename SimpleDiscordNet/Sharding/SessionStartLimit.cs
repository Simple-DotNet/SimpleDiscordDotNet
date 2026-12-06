using System.Text.Json.Serialization;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// How many fresh gateway logins the bot token has left. Every shard that logs in fresh (not a resume)
/// uses one. When none are left, Discord refuses new logins until <see cref="ResetsAt"/>, so a shard
/// that drops stays offline until then.
/// Example: if (bot.SessionStarts is { Remaining: &lt; 10 } s) Console.WriteLine($"Only {s.Remaining} logins left until {s.ResetsAt}");
/// </summary>
public sealed record SessionStartLimit
{
    /// <summary>Logins allowed per period, as Discord last reported.</summary>
    public required int Total { get; init; }

    /// <summary>Logins left: Discord's last figure minus the fresh logins this process made since.</summary>
    public required int Remaining { get; init; }

    /// <summary>When Discord resets the count, worked out from its reset_after (at most 7 days from when it was read, whatever the figure).</summary>
    public required DateTimeOffset ResetsAt { get; init; }

    /// <summary>How many shards may log in at the same time, every 5 seconds.</summary>
    public required int MaxConcurrency { get; init; }

    /// <summary>When this process last read the figures from Discord.</summary>
    public required DateTimeOffset ReadAt { get; init; }
}

/// <summary>Raised when the bot token's fresh logins run low.</summary>
public sealed record SessionStartsLowEvent
{
    public required SessionStartLimit Limit { get; init; }
}

/// <summary>GET /gateway/bot.</summary>
internal sealed record GatewayBotResponse
{
    [JsonPropertyName("url")] public string? Url { get; init; }
    [JsonPropertyName("shards")] public int Shards { get; init; }
    [JsonPropertyName("session_start_limit")] public SessionStartLimitResponse? SessionStartLimit { get; init; }
}

internal sealed record SessionStartLimitResponse
{
    [JsonPropertyName("total")] public int Total { get; init; }
    [JsonPropertyName("remaining")] public int Remaining { get; init; }
    [JsonPropertyName("reset_after")] public long ResetAfter { get; init; }
    [JsonPropertyName("max_concurrency")] public int MaxConcurrency { get; init; } = 1;
}

/// <summary>
/// Keeps the session-start figures between reads from Discord: each fresh login takes one off.
/// Raises <see cref="Low"/> once per reset period when the logins left fall to the warning level.
/// </summary>
internal sealed class SessionStartTracker
{
    private readonly object _lock = new();
    private SessionStartLimit? _limit;
    private bool _warned;

    public event Action<SessionStartLimit>? Low;

    /// <summary>Warns at 5% of the total, and at least at 5 logins left.</summary>
    public static int WarningLevel(int total) => Math.Max(5, total / 20);

    public SessionStartLimit? Snapshot(DateTimeOffset now)
    {
        lock (_lock)
        {
            // After the reset Discord's count is full again, but its exact figure is only known on the next read
            if (_limit is { } limit && now >= limit.ResetsAt) return limit with { Remaining = limit.Total };
            return _limit;
        }
    }

    /// <summary>The longest wait until the reset that is believed: 7 days. Discord's is at most a day (the limit counts per 24 hours), so anything above is a bad figure and is cut rather than overflowing the time it is added to.</summary>
    internal const long MaxResetAfterMs = 7L * 24 * 60 * 60 * 1000;

    public void Update(SessionStartLimitResponse response, DateTimeOffset now)
    {
        SessionStartLimit limit = new()
        {
            Total = response.Total,
            Remaining = response.Remaining,
            ResetsAt = now + TimeSpan.FromMilliseconds(Math.Clamp(response.ResetAfter, 0, MaxResetAfterMs)),
            MaxConcurrency = Math.Max(1, response.MaxConcurrency),
            ReadAt = now
        };
        lock (_lock)
        {
            if (_limit is null || limit.ResetsAt > _limit.ResetsAt.AddSeconds(5)) _warned = false;
            _limit = limit;
        }
        CheckLow(limit);
    }

    /// <summary>A shard sent a fresh login.</summary>
    public void RecordLogin(DateTimeOffset now)
    {
        SessionStartLimit? limit;
        lock (_lock)
        {
            if (_limit is null) return;
            if (now >= _limit.ResetsAt)
            {
                // The period this count belonged to is over; wait for Discord's next figure
                return;
            }
            _limit = _limit with { Remaining = Math.Max(0, _limit.Remaining - 1) };
            limit = _limit;
        }
        CheckLow(limit);
    }

    private void CheckLow(SessionStartLimit limit)
    {
        if (limit.Remaining > WarningLevel(limit.Total)) return;
        lock (_lock)
        {
            if (_warned) return;
            _warned = true;
        }
        Low?.Invoke(limit);
    }
}

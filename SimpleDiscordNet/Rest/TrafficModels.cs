namespace SimpleDiscordNet.Rest;

/// <summary>
/// How urgent a REST call is. When the global limit is reached (Discord's 50 calls a second per bot, or this
/// process's part of it with distributed sharding), waiting calls go out in this order, and within one level the
/// servers take turns.
/// </summary>
public enum RestPriority
{
    /// <summary>Things a person is waiting for, such as replies to commands. Command replies get this by default.</summary>
    High = 0,

    /// <summary>Everything else, by default.</summary>
    Normal = 1,

    /// <summary>Background work that can wait, such as bulk jobs and member lists.</summary>
    Low = 2,
}

/// <summary>What happens to a call when its server's or channel's cap is reached.</summary>
public enum AtCapAction
{
    /// <summary>Wait until the cap allows another call. The default.</summary>
    Wait,

    /// <summary>
    /// For messages sent through a channel's message queue: the message waits at the cap, and the lines that came in
    /// meanwhile are joined as soon as it goes out, as many as fit in 2,000 characters per message, ignoring MaxLines.
    /// Other calls wait, as with <see cref="Wait"/>.
    /// </summary>
    Merge,

    /// <summary>Don't send it: the call throws <see cref="RestCallDroppedException"/>.</summary>
    Drop,
}

/// <summary>
/// Limits and priority for one server's or one channel's REST calls. A channel's rule wins over its server's.
/// Example: bot.Traffic.SetServerRule(guildId, new TrafficRule { CallsPerMinute = 120, Priority = RestPriority.Low });
/// </summary>
public sealed record TrafficRule
{
    /// <summary>
    /// Most calls a minute, or null for no cap. Command replies (interaction replies and their follow-ups) are never
    /// capped, so users always get an answer. Calls with another webhook's token are capped like any other call.
    /// </summary>
    public int? CallsPerMinute { get; init; }

    /// <summary>The priority for calls that aren't command replies, or null to keep the default.</summary>
    public RestPriority? Priority { get; init; }

    /// <summary>What to do with a call over the cap.</summary>
    public AtCapAction AtCap { get; init; } = AtCapAction.Wait;

    /// <summary>Never treat this server as heavy. Its own cap still applies.</summary>
    public bool Exempt { get; init; }

    /// <summary>Always treat this server as held back, as if it were heavy.</summary>
    public bool AlwaysHeldBack { get; init; }
}

/// <summary>How heavy a server's use is, from its REST calls compared with its fair share.</summary>
public enum ServerStage
{
    /// <summary>Within its share.</summary>
    Normal,

    /// <summary>Well over its share for a short while. Only reported.</summary>
    Watched,

    /// <summary>Over its share for a longer while. Its calls (not command replies) get low priority and a cap.</summary>
    HeldBack,

    /// <summary>Held back, and its members flood messages: Discord's slow mode is on in its busiest channels. Only when turned on in the settings.</summary>
    SlowMode,
}

/// <summary>
/// When a server counts as heavy, and what is done about it. Set at start in DiscordBotOptions.HeavyServers or with
/// the builder, and change it any time with bot.Traffic.HeavyServers. Each server's fair share is the global limit
/// this process uses divided by the servers making calls in it: Discord's whole limit, or with distributed sharding
/// this process's part of it (the limit is per bot, so the processes split it).
/// Example: bot.Traffic.HeavyServers = bot.Traffic.HeavyServers with { HoldBackAt = 8 };
/// </summary>
public sealed record HeavyServerSettings
{
    /// <summary>False turns the tracking off; every server stays Normal unless its rule says AlwaysHeldBack.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Watched at this many times the fair share, averaged over about 10 seconds.</summary>
    public double WatchAt { get; init; } = 3;

    /// <summary>Held back at this many times the fair share, averaged over about 1 minute.</summary>
    public double HoldBackAt { get; init; } = 5;

    /// <summary>A server below this many calls a second is never heavy, however small the fair share is.</summary>
    public double MinimumCallsPerSecond { get; init; } = 1;

    /// <summary>Calls a minute a held-back server may make, not counting command replies.</summary>
    public int HeldBackCallsPerMinute { get; init; } = 60;

    /// <summary>Time below the Watched level before a server moves down one stage.</summary>
    public TimeSpan CalmPeriod { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Turn on Discord's slow mode in a held-back server's busiest channels while its members flood messages.
    /// Off by default. It changes the server's channel settings, needs the Manage Channels permission, and the old
    /// settings are put back when the server calms down or the bot stops.
    /// </summary>
    public bool SlowModeEnabled { get; init; }

    /// <summary>Messages a second from a held-back server's members that turn slow mode on.</summary>
    public double SlowModeMessagesPerSecond { get; init; } = 5;

    /// <summary>Seconds each member must wait between messages while slow mode is on. Discord allows 0 to 21600.</summary>
    public int SlowModeSeconds { get; init; } = 10;

    /// <summary>How many of the server's busiest channels get slow mode.</summary>
    public int SlowModeChannels { get; init; } = 3;

    /// <summary>
    /// Checks the settings. Throws ArgumentOutOfRangeException (ArgumentException when HoldBackAt is below WatchAt) for
    /// <paramref name="paramName"/>, the caller's parameter that holds them; the message names the setting. Levels and
    /// rates must be finite numbers: NaN or infinity would make every comparison false, so no server would change stage.
    /// </summary>
    internal void Validate(string paramName)
    {
        if (!double.IsFinite(WatchAt) || WatchAt <= 0) throw new ArgumentOutOfRangeException(paramName, WatchAt, "WatchAt must be a number above 0.");
        if (!double.IsFinite(HoldBackAt) || HoldBackAt <= 0) throw new ArgumentOutOfRangeException(paramName, HoldBackAt, "HoldBackAt must be a number above 0.");
        if (HoldBackAt < WatchAt) throw new ArgumentException("HoldBackAt must be at least WatchAt.", paramName);
        if (!double.IsFinite(MinimumCallsPerSecond) || MinimumCallsPerSecond < 0) throw new ArgumentOutOfRangeException(paramName, MinimumCallsPerSecond, "MinimumCallsPerSecond must be a number, 0 or more.");
        if (HeldBackCallsPerMinute < 1) throw new ArgumentOutOfRangeException(paramName, HeldBackCallsPerMinute, "HeldBackCallsPerMinute must be at least 1.");
        if (CalmPeriod <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(paramName, CalmPeriod, "CalmPeriod must be more than zero.");
        if (SlowModeSeconds < 1 || SlowModeSeconds > DiscordLimits.MaxSlowModeSeconds) throw new ArgumentOutOfRangeException(paramName, SlowModeSeconds, "SlowModeSeconds: Discord allows 1 to 21600 seconds.");
        if (SlowModeChannels < 1) throw new ArgumentOutOfRangeException(paramName, SlowModeChannels, "SlowModeChannels must be at least 1.");
        if (!double.IsFinite(SlowModeMessagesPerSecond) || SlowModeMessagesPerSecond <= 0) throw new ArgumentOutOfRangeException(paramName, SlowModeMessagesPerSecond, "SlowModeMessagesPerSecond must be a number above 0.");
    }
}

/// <summary>A server moved to another stage. Raised on bot.Traffic.StageChanged.</summary>
public sealed record ServerStageChangedEvent
{
    /// <summary>The server.</summary>
    public ulong GuildId { get; init; }

    /// <summary>The stage it left.</summary>
    public ServerStage From { get; init; }

    /// <summary>The stage it is in now.</summary>
    public ServerStage To { get; init; }

    /// <summary>Its REST calls a second, averaged over about 10 seconds.</summary>
    public double CallsPerSecond { get; init; }

    /// <summary>Its REST calls a second, averaged over about 1 minute.</summary>
    public double CallsPerSecondLong { get; init; }

    /// <summary>Each server's fair share at the time, in calls a second.</summary>
    public double FairShare { get; init; }

    /// <summary>Messages a second from its members.</summary>
    public double MessagesPerSecond { get; init; }

    /// <summary>Channels whose slow mode was turned on or put back, if any.</summary>
    public IReadOnlyList<ulong> SlowModeChannels { get; init; } = [];

    /// <summary>A sentence to log.</summary>
    public required string Message { get; init; }
}

/// <summary>
/// A REST call was not sent because its server's or channel's cap was reached and its rule says Drop.
/// </summary>
public sealed class RestCallDroppedException(string message, TimeSpan? retryAfter = null) : Exception(message)
{
    /// <summary>How long until the cap has room again, when known.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Discord kept answering 429 (rate limited) until the REST client's retries ran out. StatusCode is TooManyRequests.
/// </summary>
public sealed class RestRateLimitedException(string message, TimeSpan retryAfter)
    : HttpRequestException(message, null, System.Net.HttpStatusCode.TooManyRequests)
{
    /// <summary>The wait Discord gave in its last 429.</summary>
    public TimeSpan RetryAfter { get; } = retryAfter;
}

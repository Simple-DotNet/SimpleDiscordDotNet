using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Sharding;

namespace SimpleDiscordNet.Statistics;

/// <summary>
/// Figures for one shard that this process runs. Read with bot.GetStatistics().
/// </summary>
public sealed record ShardStatistics
{
    /// <summary>The shard's ID.</summary>
    public int Id { get; init; }

    /// <summary>How many shards the bot runs in all.</summary>
    public int Total { get; init; }

    /// <summary>Whether the shard is connected.</summary>
    public ShardStatus Status { get; init; }

    /// <summary>
    /// Time for Discord to answer a heartbeat, in milliseconds; -1 until the first answer on the current connection
    /// (also right after a reconnect). All servers on the shard share it.
    /// </summary>
    public int LatencyMs { get; init; }

    /// <summary>Events received in the last second.</summary>
    public int EventsPerSecond { get; init; }

    /// <summary>Commands and other interactions received in the last second.</summary>
    public int CommandsPerSecond { get; init; }

    /// <summary>
    /// Events received since the shard started, by Discord's event name, such as MESSAGE_CREATE. Up to 256 names are
    /// counted on their own; any more, and names over 64 characters, are counted together under "(other)".
    /// </summary>
    public IReadOnlyDictionary<string, long> EventsByType { get; init; } = new Dictionary<string, long>();

    /// <summary>
    /// Messages the bot sent on this connection in the last 60 seconds, such as status changes and member requests,
    /// counting sends given room that are waiting for the connection to log in.
    /// </summary>
    public int GatewaySendsLastMinute { get; init; }

    /// <summary>
    /// The most the library sends per 60 seconds on one connection. Discord allows 120; the library keeps 10 spare for heartbeats.
    /// </summary>
    public int GatewaySendLimit { get; init; }

    /// <summary>Sends waiting because the limit above was reached.</summary>
    public int SendsWaiting { get; init; }

    /// <summary>Times the connection was opened again after it dropped. Failed attempts aren't counted.</summary>
    public long Reconnects { get; init; }

    /// <summary>Times Discord let the shard pick up its old session after a drop, without a new login.</summary>
    public long Resumes { get; init; }

    /// <summary>The last close code Discord sent, or 0 if none. Codes are listed in Discord's gateway documentation.</summary>
    public int LastCloseCode { get; init; }

    /// <summary>When the last close code came, or null if none.</summary>
    public DateTimeOffset? LastCloseAt { get; init; }

    /// <summary>Servers on this shard.</summary>
    public int GuildCount { get; init; }

    /// <summary>
    /// REST calls about this shard's servers since the bot started. A running total: it doesn't fall when a server's
    /// own statistics are dropped. A call is counted for the shard its server was on when the call was made.
    /// </summary>
    public long RestCalls { get; init; }

    /// <summary>Of those, how many Discord answered with 429, too many requests.</summary>
    public long Rest429s { get; init; }
}

/// <summary>
/// Figures for one server. Read with bot.GetServerStatistics(guildId). Counts run from when the bot first saw the server.
/// </summary>
public sealed record ServerStatistics
{
    /// <summary>The server's ID.</summary>
    public ulong GuildId { get; init; }

    /// <summary>The shard the server is on, or -1 while the bot doesn't know the shard count yet (GetShardForGuild then gives null).</summary>
    public int ShardId { get; init; }

    /// <summary>Events from this server in the last second.</summary>
    public int EventsPerSecond { get; init; }

    /// <summary>Events from this server in all.</summary>
    public long Events { get; init; }

    /// <summary>Gateway messages the bot sent for this server, such as member requests.</summary>
    public long GatewaySends { get; init; }

    /// <summary>REST calls about this server: its channels, members, roles, and replies to its commands.</summary>
    public long RestCalls { get; init; }

    /// <summary>Of those, how many Discord answered with 429, too many requests.</summary>
    public long Rest429s { get; init; }

    /// <summary>Of those, how many failed with another error, or got no answer.</summary>
    public long RestErrors { get; init; }

    /// <summary>Recent REST response time in milliseconds, including waits for rate limits; 0 before the first call.</summary>
    public double RestResponseMs { get; init; }

    /// <summary>
    /// Recent time in milliseconds from Discord creating a message or command to the bot receiving it; 0 before the first.
    /// Read from the item's ID, so it depends on this machine's clock being right.
    /// </summary>
    public double EventDelayMs { get; init; }

    /// <summary>
    /// Recent time in milliseconds from receiving a command to Discord's answer to the bot's first reply that Discord
    /// accepted. It includes that reply's own round trip, so it reads a little higher than when Discord got the
    /// reply; Discord allows 3000 for the reply to reach it.
    /// </summary>
    public double InteractionReplyMs { get; init; }

    /// <summary>Commands and other interactions whose first reply Discord accepted (a 2xx answer).</summary>
    public long InteractionsAnswered { get; init; }

    /// <summary>Of those, replies that took more than 2.5 seconds, close to Discord's 3-second limit.</summary>
    public long SlowReplies { get; init; }

    /// <summary>
    /// Interactions with no reply Discord accepted within 3 seconds: none was sent, or each one was refused (for
    /// example 404 once the token expired), so the user saw "The application did not respond". Not counted in raw mode.
    /// </summary>
    public long MissedInteractions { get; init; }

    /// <summary>Member list requests for this server still waiting for Discord's answer.</summary>
    public int MemberRequestsWaiting { get; init; }
}

/// <summary>
/// Figures for the whole bot and its token. Read with bot.GetStatistics().
/// </summary>
public sealed record BotStatistics
{
    /// <summary>The shards this process runs.</summary>
    public IReadOnlyList<ShardStatistics> Shards { get; init; } = [];

    /// <summary>
    /// Servers the statistics are kept for. A server that no connection in this process has, with nothing counted for
    /// it for 10 minutes, is dropped (checked once a minute).
    /// </summary>
    public int ServerCount { get; init; }

    /// <summary>REST calls since the bot started.</summary>
    public long RestCalls { get; init; }

    /// <summary>Of those, how many Discord answered with 429.</summary>
    public long Rest429s { get; init; }

    /// <summary>
    /// Replies of 401, 403 or 429 in the last 10 minutes. Discord blocks an IP address for a while after
    /// 10,000 of these in 10 minutes, so this should stay far below that.
    /// </summary>
    public int InvalidRequestsLast10Minutes { get; init; }

    /// <summary>REST rate-limit groups that are used up right now.</summary>
    public IReadOnlyList<RateLimitBucketInfo> RateLimitedBuckets { get; init; } = [];

    /// <summary>Fresh logins left today, from Discord, or null if not read yet.</summary>
    public SessionStartLimit? SessionStarts { get; init; }

    /// <summary>When these figures were read.</summary>
    public DateTimeOffset Timestamp { get; init; }
}

/// <summary>What a statistics warning is about.</summary>
public enum StatisticsWarningKind
{
    /// <summary>A shard used 90% of its gateway sends for the minute; more sends will wait.</summary>
    GatewaySendsNearLimit,

    /// <summary>A reply to a command took more than 2.5 seconds; Discord allows 3.</summary>
    SlowInteractionReply,

    /// <summary>A command got no reply within 3 seconds.</summary>
    MissedInteraction,

    /// <summary>Discord answered a REST call with 429, too many requests.</summary>
    RestRateLimited,

    /// <summary>401, 403 and 429 replies passed 5,000 in 10 minutes, half of the 10,000 at which Discord blocks the IP address.</summary>
    InvalidRequestsHigh,
}

/// <summary>
/// A warning from the statistics. Each kind is raised at most once a minute for the same shard or server.
/// </summary>
public sealed record StatisticsWarning
{
    /// <summary>What it is about.</summary>
    public StatisticsWarningKind Kind { get; init; }

    /// <summary>The shard, when it is about one.</summary>
    public int? ShardId { get; init; }

    /// <summary>The server, when it is about one.</summary>
    public ulong? GuildId { get; init; }

    /// <summary>The figure that set it off, such as milliseconds or a count.</summary>
    public double Value { get; init; }

    /// <summary>The level it is compared with.</summary>
    public double Limit { get; init; }

    /// <summary>A sentence to log.</summary>
    public required string Message { get; init; }

    /// <summary>When it happened.</summary>
    public DateTimeOffset Timestamp { get; init; }
}

namespace SimpleDiscordNet;

/// <summary>
/// Discord's limits in one place, each with what it limits and what happens when it's reached.
/// Every value was checked against Discord's API documentation (github.com/discord/discord-api-docs, main branch)
/// on 2026-12-05; the file each comes from is named. Discord can change them; the library reads the session-start
/// figures and per-route REST limits from Discord at run time instead of trusting these.
/// </summary>
public static class DiscordLimits
{
    // ---- Gateway (developers/events/gateway.mdx) ----

    /// <summary>
    /// Servers one shard can carry. A bot in 2,500 or more servers must shard; Discord closes the connection with 4011
    /// (sharding required) otherwise. Discord's recommended shard count (GET /gateway/bot) stays well under this.
    /// </summary>
    public const int GuildsPerShard = 2500;

    /// <summary>
    /// Events a bot may send per connection every 60 seconds (status changes, member requests and the like).
    /// A bot that goes over is disconnected at once, and repeat offenders lose API access. The library sends at most
    /// <see cref="GatewaySendsUsedPerMinute"/>, keeping room for heartbeats.
    /// </summary>
    public const int GatewaySendsPerMinute = 120;

    /// <summary>The most the library itself sends per connection every 60 seconds: 10 under Discord's limit, kept for heartbeats.</summary>
    public const int GatewaySendsUsedPerMinute = 110;

    /// <summary>
    /// Fresh logins (IDENTIFY) a bot token may make in 24 hours, across all shards; resumes don't count. At the limit,
    /// Discord ends every session, resets the bot token and emails the owner. The real figure for a bot comes from
    /// GET /gateway/bot (bot.SessionStarts).
    /// </summary>
    public const int DailySessionStarts = 1000;

    /// <summary>
    /// The window for max_concurrency: a bot may start that many logins every 5 seconds (one per bucket,
    /// shard_id % max_concurrency). Too many gets Invalid Session (opcode 9). max_concurrency comes from GET /gateway/bot.
    /// </summary>
    public static readonly TimeSpan LoginConcurrencyWindow = TimeSpan.FromSeconds(5);

    // ---- REST (developers/topics/rate-limits.mdx) ----

    /// <summary>
    /// REST calls per second for one bot (one token), across all routes and every process that runs it. Interaction
    /// endpoints (command replies) don't count. Going over gets 429 replies with X-RateLimit-Global. With distributed
    /// sharding the coordinator splits it between the processes by the shards each runs, so together they stay under it.
    /// </summary>
    public const int GlobalRequestsPerSecond = 50;

    /// <summary>
    /// Replies of 401, 403 or 429 an IP address may get in <see cref="InvalidRequestWindow"/> before Discord blocks it
    /// for a while. 429s with X-RateLimit-Scope "shared" don't count.
    /// </summary>
    public const int InvalidRequestsPerWindow = 10_000;

    /// <summary>The window for <see cref="InvalidRequestsPerWindow"/>.</summary>
    public static readonly TimeSpan InvalidRequestWindow = TimeSpan.FromMinutes(10);

    // ---- Messages (developers/resources/message.mdx) ----

    /// <summary>Characters in a message's text. Longer is refused with 400 Bad Request.</summary>
    public const int MessageLength = 2000;

    /// <summary>Embeds in one message.</summary>
    public const int EmbedsPerMessage = 10;

    /// <summary>Characters across all embeds of a message (titles, descriptions, field names and values, footers, author names).</summary>
    public const int EmbedCharacters = 6000;

    /// <summary>Message IDs in one bulk delete call; at least 2. Messages older than <see cref="BulkDeleteMaxAge"/> can't be bulk deleted.</summary>
    public const int BulkDeleteMessages = 100;

    /// <summary>The age past which a message can't be bulk deleted; one older message fails the whole call.</summary>
    public static readonly TimeSpan BulkDeleteMaxAge = TimeSpan.FromDays(14);

    // ---- Commands (developers/interactions/application-commands.mdx) ----

    /// <summary>Slash commands, globally and again for each server.</summary>
    public const int SlashCommands = 100;

    /// <summary>User-menu commands, globally and again for each server.</summary>
    public const int UserMenuCommands = 15;

    /// <summary>Message-menu commands, globally and again for each server.</summary>
    public const int MessageMenuCommands = 15;

    /// <summary>Options in one command or subcommand, and subcommands in one group.</summary>
    public const int CommandOptions = 25;

    /// <summary>Choices in one option, and choices one autocomplete reply may return.</summary>
    public const int CommandChoices = 25;

    /// <summary>Characters in a command or option name.</summary>
    public const int CommandNameLength = 32;

    /// <summary>Characters in a slash command or option description.</summary>
    public const int CommandDescriptionLength = 100;

    /// <summary>Command creations per server per day.</summary>
    public const int CommandCreatesPerServerPerDay = 200;

    // ---- Interactions (developers/interactions/receiving-and-responding.mdx) ----

    /// <summary>Time to send the first reply to a command or component; after it the user sees that the app didn't respond.</summary>
    public static readonly TimeSpan InteractionReplyDeadline = TimeSpan.FromSeconds(3);

    /// <summary>How long an interaction token works for follow-up messages.</summary>
    public static readonly TimeSpan InteractionTokenLifetime = TimeSpan.FromMinutes(15);

    // ---- Channels (developers/resources/channel.mdx) ----

    /// <summary>Longest slow mode, in seconds: how long a member waits between messages. 0 turns it off.</summary>
    public const int MaxSlowModeSeconds = 21600;
}
